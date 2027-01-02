using System.Collections.Generic;
using System.Linq;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.Config;
using Vintagestory.API.Datastructures;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;
using Vintagestory.GameContent;

namespace TrksCompanions;

/// <summary>What an animal wears and carries: a collar, a saddle, a bag, and what is inside of the bag. Exists on both sides, so the window and the model can show it.</summary>
public class CompanionGear
{
    /// <summary>Its own part of the attributes of the animal. So it goes along into a trap or a pet backpack, and the model is only built anew when something changed here.</summary>
    public const string TreeName = "trkscompaniongear";

    /// <summary>The places in the inventory. They are saved with the animal, so new ones only come at the end.</summary>
    public const int CollarSlot = 0, BagSlot = 1, FirstBagPlace = 2, MaxBagPlaces = 12, SaddleSlot = FirstBagPlace + MaxBagPlaces;

    /// <summary>How far the owner can reach into it.</summary>
    public const double Reach = 6;

    private readonly Entity entity;
    private readonly InventoryGeneric inventory;
    private bool isLoading;

    public CompanionGear(Entity entity, Species species)
    {
        this.entity = entity;
        inventory = new InventoryGeneric(SaddleSlot + 1, TreeName, entity.EntityId.ToString(), entity.Api, (slot, own) => slot switch
        {
            CollarSlot => new GearSlot(own, GearPlace.Collar, species, () => true),
            BagSlot => new GearSlot(own, GearPlace.Bag, species, () => IsBagEmpty),
            SaddleSlot => new GearSlot(own, GearPlace.Saddle, species, () => !CompanionMount.IsRidden(entity)),
            _ => new BagPlaceSlot(own, () => slot - FirstBagPlace < BagPlaces)
        });
        inventory.SlotModified += _ => Save();
        Load();
    }

    public InventoryGeneric Inventory => inventory;

    public ItemStack? Collar => inventory[CollarSlot].Itemstack;

    public ItemStack? Bag => inventory[BagSlot].Itemstack;

    public ItemStack? Saddle => inventory[SaddleSlot].Itemstack;

    /// <summary>Everything that players see on the animal.</summary>
    public IEnumerable<ItemStack> Worn => new[] { Collar, Saddle, Bag }.Where(stack => stack != null)!;

    private IEnumerable<ItemSlot> BagSlots => inventory.Skip(FirstBagPlace).Take(MaxBagPlaces);

    public static int SlotOf(GearPlace place) => place switch { GearPlace.Collar => CollarSlot, GearPlace.Saddle => SaddleSlot, _ => BagSlot };

    /// <summary>How many things fit into the bag it wears.</summary>
    public int BagPlaces => Bag == null ? 0 : System.Math.Clamp(GearInfo.Of(Bag).Places, 0, MaxBagPlaces);

    public bool IsBagEmpty => BagSlots.All(slot => slot.Empty);

    public IEnumerable<ItemStack> BagContent => BagSlots.Where(slot => !slot.Empty).Select(slot => slot.Itemstack!);

    // ---- Saving ----

    public void Load()
    {
        isLoading = true;
        if (entity.WatchedAttributes.GetTreeAttribute(TreeName) is { } tree)
        {
            inventory.FromTreeAttributes(tree);
            inventory.ResolveBlocksOrItems();
        }
        else foreach (var slot in inventory) slot.Itemstack = null;
        isLoading = false;
    }

    private void Save()
    {
        if (isLoading || entity.World.Side != EnumAppSide.Server) return;
        var tree = new TreeAttribute();
        inventory.ToTreeAttributes(tree);
        entity.WatchedAttributes[TreeName] = tree;
        entity.WatchedAttributes.MarkPathDirty(TreeName);
    }

    public void CopyTo(Entity other)
    {
        if (entity.WatchedAttributes.GetTreeAttribute(TreeName) is { } tree) other.WatchedAttributes[TreeName] = tree.Clone();
    }

    // ---- Using it ----

    /// <summary>Lays all of it on the ground, for example because the animal is let go.</summary>
    public void DropAll()
    {
        if (!inventory.Empty) inventory.DropAll(entity.Pos.XYZ.Add(0, 0.3, 0));
    }

    /// <summary>Puts as much as possible into the bag.</summary>
    /// <returns>False if some of it is left. The stack then has the rest.</returns>
    public bool Store(ItemStack stack)
    {
        var source = new DummySlot(stack);

        // First where the same thing lies already.
        foreach (var place in inventory.Skip(FirstBagPlace).Take(BagPlaces).OrderBy(slot => slot.Empty).ToList())
        {
            if (source.Empty) break;
            source.TryPutInto(entity.World, place, source.StackSize);
        }
        if (source.Empty) stack.StackSize = 0;
        return source.Empty;
    }

    public bool HasRoomFor(ItemStack stack)
        => inventory.Skip(FirstBagPlace).Take(BagPlaces).Any(slot => slot.Empty || (slot.StackSize < slot.Itemstack.Collectible.MaxStackSize && slot.Itemstack.Equals(entity.World, stack, GlobalConstants.IgnoredStackAttributes)));

    // ---- Who looks into it ----

    public bool IsOpen => inventory.openedByPlayerGUIds?.Count > 0;

    public bool IsInReach(IPlayer player) => player.Entity is { Alive: true } person && person.Pos.Dimension == entity.Pos.Dimension && person.Pos.DistanceTo(entity.Pos) <= Reach;

    /// <summary>Once per second on the server: closes it for everybody who went away.</summary>
    public void CloseForFarPlayers()
    {
        if (!IsOpen) return;
        foreach (string uid in inventory.openedByPlayerGUIds.ToList())
        {
            if (entity.World.PlayerByUid(uid) is IServerPlayer { ConnectionState: EnumClientState.Playing } player)
            {
                if (!IsInReach(player)) player.InventoryManager.CloseInventory(inventory);
            }
            else inventory.openedByPlayerGUIds.Remove(uid);
        }
    }
}

/// <summary>How big an animal is. That decides what it can carry. By its weight in the game: up to 40 kg, up to 150 kg, and above.</summary>
public enum AnimalSize
{
    Small,
    Medium,
    Large
}

public enum GearPlace
{
    None,
    Collar,
    Bag,
    Saddle
}

/// <summary>What an item is for an animal. Stands under "trksGear" in the attributes of the item.</summary>
/// <param name="Places">For bags: how many things fit in.</param>
/// <param name="MinSize">The smallest animal that can wear it.</param>
public readonly record struct GearInfo(GearPlace Place, int Places, AnimalSize MinSize)
{
    public static GearInfo Of(ItemStack? stack)
    {
        if (stack?.Collectible?.Attributes?["trksGear"] is not { Exists: true } info) return default;
        return new(ParseOr(info["place"].AsString(""), GearPlace.None), info["places"].AsInt(), ParseOr(info["minSize"].AsString(""), AnimalSize.Small));
    }

    public static T ParseOr<T>(string? word, T otherwise) where T : struct, System.Enum => System.Enum.TryParse<T>(word, ignoreCase: true, out var value) ? value : otherwise;
}

/// <summary>Takes one collar, one bag or one saddle.</summary>
internal sealed class GearSlot(InventoryBase inventory, GearPlace place, Species species, System.Func<bool> canTake) : ItemSlot(inventory)
{
    public override int MaxSlotStackSize => 1;

    public override bool CanHold(ItemSlot source) => Fits(source) && base.CanHold(source);

    public override bool CanTakeFrom(ItemSlot source, EnumMergePriority priority = EnumMergePriority.AutoMerge) => Fits(source) && canTake() && base.CanTakeFrom(source, priority);

    public override bool CanTake() => canTake() && base.CanTake();

    private bool Fits(ItemSlot source)
    {
        var info = GearInfo.Of(source.Itemstack);
        return info.Place == place && species.CanWear(info);
    }
}

/// <summary>One place in the bag. Without a bag nothing fits in.</summary>
internal sealed class BagPlaceSlot(InventoryBase inventory, System.Func<bool> isThere) : ItemSlotSurvival(inventory)
{
    public override bool CanHold(ItemSlot source) => isThere() && base.CanHold(source);

    public override bool CanTakeFrom(ItemSlot source, EnumMergePriority priority = EnumMergePriority.AutoMerge) => isThere() && base.CanTakeFrom(source, priority);
}
