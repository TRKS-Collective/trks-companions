using System.Collections.Generic;
using System.Linq;
using System.Text;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.Config;
using Vintagestory.API.Datastructures;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;
using Vintagestory.API.Util;
using Vintagestory.GameContent;

namespace TrksCompanions;

/// <summary>The kinds of animals that can be tamed. Read once from what the patch added to the animals of the game.</summary>
public static class AllSpecies
{
    public static List<Species> Of(ICoreAPI api) => ObjectCacheUtil.GetOrCreate(api, "trkscompanions-species", () => api.World.EntityTypes
        .Select(type => (Type: type, Config: (api.Side == EnumAppSide.Server ? type.Server?.BehaviorsAsJsonObj : type.Client?.BehaviorsAsJsonObj)?.FirstOrDefault(behavior => behavior["code"].AsString() == CompanionBehavior.Code)))
        .Where(entry => entry.Config != null)
        .Select(entry => new Species(api, entry.Config!, entry.Type.Attributes))
        .ToList());

    public static bool AnyEats(ICoreAPI api, ItemStack? stack) => stack != null && Of(api).Exists(species => species.Eats(stack));
}

/// <summary>
/// Which water an animal drinks. Other mods bring their own kinds, for example "Hydrate or Diedrate" with
/// "waterportion-boiled-rain-clean" and "wellwater-salt-tainted-...". We go by the words in the name, so we do not need those mods.
/// </summary>
public static class DrinkingWater
{
    private static readonly string[] BadWords = ["salt", "tainted", "poisoned"];

    /// <summary>A block of water in the world.</summary>
    public static bool Is(Block block) => block.IsLiquid() && block.LiquidCode == "water" && IsGood(block.Code);

    /// <summary>Water in a bucket, no matter if it is good.</summary>
    public static bool IsWater(ItemStack? content) => content?.Collectible.Code.FirstCodePart() is "waterportion" or "saltwaterportion";

    public static bool IsGood(AssetLocation code) => code.Path != "saltwaterportion" && !code.Path.Split('-').Any(BadWords.Contains);

    public const float LitresPerPortion = 0.25f;

    /// <summary>How much one portion adds to the water of an animal.</summary>
    public const int PointsPerPortion = 25;

    /// <summary>Takes water out of the bucket in this slot.</summary>
    /// <returns>How many portions it were. The last one may be a little smaller.</returns>
    public static int Take(IPlayer player, ItemSlot slot, BlockLiquidContainerBase container, int wanted)
    {
        int portions = System.Math.Min(wanted, (int)System.Math.Ceiling(container.GetCurrentLitres(slot.Itemstack!) / LitresPerPortion));
        if (portions <= 0) return 0;

        // Several full buckets on one stack: only one of them loses water.
        var one = slot.TakeOut(1)!;
        container.TryTakeLiquid(one, portions * LitresPerPortion);
        if (slot.Empty) slot.Itemstack = one;
        else if (!player.InventoryManager.TryGiveItemstack(one)) player.Entity.World.SpawnItemEntity(one, player.Entity.Pos.XYZ);
        slot.MarkDirty();
        return portions;
    }
}

/// <summary>A bowl or a trough for food and water. What is in it stands in BlockEntityBowl, the look is a variant of the block.</summary>
public class BlockBowl : Block
{
    private const string SizeAttribute = "trksBowl";

    /// <summary>How many pieces of each kind of food fit.</summary>
    public int MaxFood { get; private set; } = 8;

    /// <summary>In portions, four are a litre.</summary>
    public int MaxWater { get; private set; } = 8;

    /// <summary>How many different kinds of food fit next to each other.</summary>
    public int MaxKinds { get; private set; } = 1;

    /// <summary>Food and water have compartments of their own, as in the trough.</summary>
    public bool HoldsBoth { get; private set; }

    public override void OnLoaded(ICoreAPI api)
    {
        base.OnLoaded(api);
        if (Attributes?[SizeAttribute] is not { Exists: true } size) return;
        MaxFood = size["food"].AsInt(8);
        MaxWater = size["water"].AsInt(8);
        MaxKinds = size["kinds"].AsInt(1);
        HoldsBoth = size["both"].AsBool();
    }

    /// <summary>The names of rocks and metals come from the game. So one text is enough for all bowls of stone and one for all of metal.</summary>
    private string? NameByMaterial => Attributes?[SizeAttribute]["name"].AsString() switch
    {
        "stone" => CompanionClient.Text("bowl-name-stone", Lang.Get("game:rock-" + Variant["rock"])),
        "metal" => CompanionClient.Text("bowl-name-metal", Lang.GetIfExists("game:material-" + Variant["metal"]) ?? CompanionClient.Text("material-" + Variant["metal"])),
        "clay" => CompanionClient.Text("bowl-name-clay"),
        _ => null
    };

    public override string GetHeldItemName(ItemStack itemStack) => NameByMaterial ?? base.GetHeldItemName(itemStack);

    public override string GetPlacedBlockName(IWorldAccessor world, BlockPos pos) => NameByMaterial ?? base.GetPlacedBlockName(world, pos);

    public override void GetHeldItemInfo(ItemSlot inSlot, StringBuilder dsc, IWorldAccessor world, bool withDebugInfo)
    {
        base.GetHeldItemInfo(inSlot, dsc, world, withDebugInfo);
        dsc.AppendLine(CompanionClient.Text(HoldsBoth ? "bowl-size-both" : "bowl-size", MaxFood * MaxKinds, MaxWater * DrinkingWater.LitresPerPortion));
    }

    /// <summary>What a player gets for it, whatever is inside and however it stands.</summary>
    private ItemStack AsItem(IWorldAccessor world)
    {
        var block = world.GetBlock(CodeWithVariant("content", "empty"));
        return new(Variant["side"] == null ? block : world.GetBlock(block!.CodeWithVariant("side", "ns")));
    }

    public override bool OnBlockInteractStart(IWorldAccessor world, IPlayer player, BlockSelection selection)
    {
        if (!world.Claims.TryAccess(player, selection.Position, EnumBlockAccessFlags.Use)) return false;
        if (world.BlockAccessor.GetBlockEntity<BlockEntityBowl>(selection.Position)?.OnInteract(player) == true) return true;
        return base.OnBlockInteractStart(world, player, selection);
    }

    public override ItemStack[] GetDrops(IWorldAccessor world, BlockPos position, IPlayer player, float dropQuantityMultiplier = 1)
    {
        return [AsItem(world), .. world.BlockAccessor.GetBlockEntity<BlockEntityBowl>(position)?.Foods.Select(food => food.Clone()) ?? []];
    }

    public override ItemStack OnPickBlock(IWorldAccessor world, BlockPos position) => AsItem(world);

    public override WorldInteraction[] GetPlacedBlockInteractionHelp(IWorldAccessor world, BlockSelection selection, IPlayer player)
    {
        var foods = ObjectCacheUtil.GetOrCreate(api, "trkscompanions-bowlfood", () => world.Collectibles.Where(item => item.Code != null && item.CreativeInventoryTabs is { Length: > 0 })
            .Select(item => new ItemStack(item)).Where(stack => AllSpecies.AnyEats(api, stack)).ToArray());
        return
        [
            new() { ActionLangCode = "trkscompanions:bowl-help-food", MouseButton = EnumMouseButton.Right, Itemstacks = foods },
            new() { ActionLangCode = "trkscompanions:bowl-help-water", MouseButton = EnumMouseButton.Right },
            new() { ActionLangCode = "trkscompanions:bowl-help-empty", MouseButton = EnumMouseButton.Right, HotKeyCode = "shift", RequireFreeHand = true }
        ];
    }
}

/// <summary>The content of a bowl. How much fits stands in its block.</summary>
public class BlockEntityBowl : BlockEntity, IPointOfInterest
{
    private int water;

    private BlockBowl? Bowl => Block as BlockBowl;

    private int MaxFood => Bowl?.MaxFood ?? 8;

    private int MaxWater => Bowl?.MaxWater ?? 8;

    /// <summary>One stack for each kind of food. A bowl has one, a trough several.</summary>
    public List<ItemStack> Foods { get; } = new();

    public bool HasWater => water > 0;

    /// <summary>Where the animals of the game look for places. Ours ask for this class, others do not know the type.</summary>
    public virtual string Type => "trkscompanionbowl";

    public Vec3d Position => Pos.ToVec3d().Add(0.5, 0.1, 0.5);

    public override void Initialize(ICoreAPI api)
    {
        base.Initialize(api);
        Foods.ForEach(food => food.ResolveBlockOrItem(api.World));
        if (api.Side == EnumAppSide.Server) api.ModLoader.GetModSystem<POIRegistry>()!.AddPOI(this);
    }

    public override void OnBlockRemoved()
    {
        base.OnBlockRemoved();
        Leave();
    }

    public override void OnBlockUnloaded()
    {
        base.OnBlockUnloaded();
        Leave();
    }

    private void Leave()
    {
        if (Api?.Side == EnumAppSide.Server) Api.ModLoader.GetModSystem<POIRegistry>()!.RemovePOI(this);
    }

    /// <summary>The first food in it that this kind of animal likes.</summary>
    public ItemStack? FoodFor(Species species) => Foods.Find(species.Eats);

    /// <summary>One piece is eaten.</summary>
    public void TakeFood(ItemStack food)
    {
        if (--food.StackSize <= 0) Foods.Remove(food);
        Changed();
    }

    /// <summary>One portion is gone.</summary>
    public bool TakeWater()
    {
        if (water <= 0) return false;
        water--;
        Changed();
        return true;
    }

    /// <summary>False if the click means something else.</summary>
    public bool OnInteract(IPlayer player)
    {
        var slot = player.InventoryManager.ActiveHotbarSlot;
        if (slot == null) return false;
        if (slot.Empty) return player.Entity.Controls.ShiftKey && Empty(player);
        if (slot.Itemstack!.Collectible is BlockLiquidContainerBase container) return FillWater(player, slot, container);
        return AllSpecies.AnyEats(Api, slot.Itemstack) && FillFood(slot);
    }

    private bool FillFood(ItemSlot slot)
    {
        if (water > 0 && Bowl?.HoldsBoth != true) return false;
        var same = Foods.Find(food => food.Equals(Api.World, slot.Itemstack!, GlobalConstants.IgnoredStackAttributes));
        if (same == null && Foods.Count >= (Bowl?.MaxKinds ?? 1)) return false;
        int amount = System.Math.Min(slot.StackSize, MaxFood - (same?.StackSize ?? 0));
        if (amount <= 0) return false;
        if (Api.Side == EnumAppSide.Client) return true;

        var added = slot.TakeOut(amount)!;
        slot.MarkDirty();
        if (same == null) Foods.Add(added);
        else same.StackSize += added.StackSize;
        Api.World.PlaySoundAt(new AssetLocation("sounds/player/build"), Pos, 0, null, true, 16);
        Changed();
        return true;
    }

    private bool FillWater(IPlayer player, ItemSlot slot, BlockLiquidContainerBase container)
    {
        if ((Foods.Count > 0 && Bowl?.HoldsBoth != true) || water >= MaxWater || container.GetContent(slot.Itemstack!) is not { } content || !DrinkingWater.IsWater(content)) return false;
        if (Api.Side == EnumAppSide.Client) return true;
        if (!DrinkingWater.IsGood(content.Collectible.Code))
        {
            if (player is IServerPlayer owner) owner.SendIngameError("trkscompanions-bowl-badwater", owner.Translate("bowl-bad-water"));
            return true;
        }

        int portions = DrinkingWater.Take(player, slot, container, MaxWater - water);
        if (portions == 0) return true;
        water += portions;
        Api.World.PlaySoundAt(new AssetLocation("sounds/effect/water-pour"), Pos, 0, null, true, 16);
        Changed();
        return true;
    }

    private bool Empty(IPlayer player)
    {
        if (Foods.Count == 0 && water == 0) return false;
        if (Api.Side == EnumAppSide.Client) return true;
        if (Foods.Count == 0) water = 0;
        foreach (var food in Foods.Where(food => !player.InventoryManager.TryGiveItemstack(food, true) && food.StackSize > 0)) Api.World.SpawnItemEntity(food, Position);
        Foods.Clear(); // The water stays until the next click if there was food too.
        Changed();
        return true;
    }

    /// <summary>Saves the content and shows the fitting variant of the block.</summary>
    private void Changed()
    {
        string content = water > 0 ? Foods.Count > 0 ? "both" : "water" : Foods.Count > 0 ? "food" : "empty";
        if (Block.Variant["content"] != content && Api.World.GetBlock(Block.CodeWithVariant("content", content)) is { } block)
        {
            Api.World.BlockAccessor.ExchangeBlock(block.Id, Pos);
            Block = block;
        }
        MarkDirty(true);
    }

    public override void ToTreeAttributes(ITreeAttribute tree)
    {
        base.ToTreeAttributes(tree);
        tree.SetInt("water", water);
        for (int i = 0; i < Foods.Count; i++) tree.SetItemstack(FoodKey(i), Foods[i]);
    }

    public override void FromTreeAttributes(ITreeAttribute tree, IWorldAccessor world)
    {
        base.FromTreeAttributes(tree, world);
        water = tree.GetInt("water");
        Foods.Clear();
        for (int i = 0; tree.GetItemstack(FoodKey(i)) is { } food; i++)
        {
            if (food.ResolveBlockOrItem(world)) Foods.Add(food); // Otherwise it is from a mod that is gone.
        }
    }

    /// <summary>Bowls from before there were troughs only have the first one.</summary>
    private static string FoodKey(int index) => index == 0 ? "food" : "food" + index;

    public override void GetBlockInfo(IPlayer player, StringBuilder text)
    {
        base.GetBlockInfo(player, text);
        foreach (var food in Foods) text.AppendLine(CompanionClient.Text("bowl-food", food.StackSize, MaxFood, food.GetName()));
        if (water > 0) text.AppendLine(CompanionClient.Text("bowl-water", water * DrinkingWater.LitresPerPortion, MaxWater * DrinkingWater.LitresPerPortion));
        if (Foods.Count == 0 && water == 0) text.AppendLine(CompanionClient.Text("bowl-empty"));
    }
}

/// <summary>
/// The trough works like a large bowl. Young animals that were born with players, and the adults they become, eat from it too, the
/// way animals of the game eat from its troughs. Wild animals do not.
/// </summary>
public class BlockEntityCompanionTrough : BlockEntityBowl, IAnimalFoodSource
{
    public override string Type => "food";

    private static CompanionBehavior? Guest(Entity entity) => entity.GetBehavior<CompanionBehavior>() is { Data.IsTame: false, IsUsedToPeople: true } guest ? guest : null;

    public bool IsSuitableFor(Entity entity, CreatureDiet diet) => Guest(entity) is { } guest && FoodFor(guest.Species) != null;

    public float ConsumeOnePortion(Entity entity)
    {
        if (Guest(entity) is not { } guest || FoodFor(guest.Species) is not { } food) return 0;
        TakeFood(food);
        return 1;
    }
}

/// <summary>What an hour of sleep brings at a place. Stands in the block of the sleeping place as trksRest.</summary>
/// <param name="Energy">Points of the energy bar.</param>
/// <param name="Health">Share of the full health.</param>
/// <param name="Recovery">How many times longer than the setting says a badly hurt animal needs.</param>
public record Rest(float Energy, float Health, float Recovery)
{
    public static readonly Rest OnGround = new(5, 0.05f, 2.5f);

    private static readonly Rest InBed = new(16, 0.12f, 1);

    public static Rest Of(Block? block)
        => block?.Attributes?["trksRest"] is { Exists: true } rest ? new(rest["energy"].AsFloat(16), rest["health"].AsFloat(0.12f), rest["recovery"].AsFloat(1)) : InBed;
}

/// <summary>A sleeping place. A click gives it to a companion.</summary>
public class BlockCompanionBed : Block
{
    public override bool OnBlockInteractStart(IWorldAccessor world, IPlayer player, BlockSelection selection)
    {
        if (!world.Claims.TryAccess(player, selection.Position, EnumBlockAccessFlags.Use)) return false;
        if (player is IServerPlayer owner) api.ModLoader.GetModSystem<TrksCompanionsModSystem>()?.Companions?.ChooseBed(owner, selection.Position);
        return true;
    }

    public override void OnBlockExploded(IWorldAccessor world, BlockPos pos, BlockPos explosionCenter, EnumBlastType blastType, string ignitedByPlayerUid)
    {
        if (api.ModLoader.GetModSystem<TrksCompanionsModSystem>()?.Companions?.IsSafeFromExplosions(pos) != true) base.OnBlockExploded(world, pos, explosionCenter, blastType, ignitedByPlayerUid);
    }

    public override WorldInteraction[] GetPlacedBlockInteractionHelp(IWorldAccessor world, BlockSelection selection, IPlayer player)
        => [new() { ActionLangCode = "trkscompanions:bed-help", MouseButton = EnumMouseButton.Right }];

    /// <summary>Who looks at it sees whether it stands in a pen and what is missing there.</summary>
    public override string GetPlacedBlockInfo(IWorldAccessor world, BlockPos pos, IPlayer forPlayer)
    {
        var text = new StringBuilder(base.GetPlacedBlockInfo(world, pos, forPlayer));
        if (text.Length > 0 && text[^1] != '\n') text.AppendLine();
        return text.AppendLine(Pens.Of(api).At(pos).Describe()).ToString();
    }
}

/// <summary>
/// The trap of the game gives the animal to the player even if there is no room for it. Then the crate falls to the ground as an
/// item that nobody without a free backpack slot can pick up, and after a while the animal is gone. Here the trap stays closed
/// until there is room, and a crate with an animal that lies around stands itself up again.
/// </summary>
public class BlockLiveTrap : BlockAnimalTrap
{
    /// <summary>Time for a player with room to pick it up first.</summary>
    private const int LyingMilliseconds = 3000;

    private CompanionModule? Companions => api.ModLoader.GetModSystem<TrksCompanionsModSystem>()?.Companions;

    public override bool DoPlaceBlock(IWorldAccessor world, IPlayer byPlayer, BlockSelection blockSel, ItemStack byItemStack)
    {
        if (!base.DoPlaceBlock(world, byPlayer, blockSel, byItemStack)) return false;
        if (byPlayer is IServerPlayer) Companions?.AddTrap(blockSel.Position, byPlayer.PlayerUID);
        return true;
    }

    public static bool HasAnimal(ItemStack? stack) => stack?.Attributes.HasAttribute("animalSerialized") == true;

    public override bool OnBlockInteractStart(IWorldAccessor world, IPlayer player, BlockSelection selection)
    {
        if (GetBlockEntity<BlockEntityAnimalTrap>(selection.Position) is { TrapState: EnumTrapState.Trapped } trap
            && trap.Inventory[0].Itemstack is { } stack && HasAnimal(stack) && !HasRoom(player, stack))
        {
            if (player is IServerPlayer owner) owner.SendIngameError("trkscompanions-trap-full", owner.Translate("trap-needs-backpack"));
            return true;
        }
        return base.OnBlockInteractStart(world, player, selection);
    }

    private static bool HasRoom(IPlayer player, ItemStack stack)
    {
        var carried = new DummySlot(stack);
        return new[] { GlobalConstants.hotBarInvClassName, GlobalConstants.backpackInvClassName }
            .Any(name => player.InventoryManager.GetOwnInventory(name)?.Any(slot => slot.Empty && slot.CanHold(carried)) == true);
    }

    public override void OnGroundIdle(EntityItem item)
    {
        base.OnGroundIdle(item);
        if (api.Side != EnumAppSide.Server || !item.Alive || !HasAnimal(item.Itemstack) || api.World.ElapsedMilliseconds - item.itemSpawnedMilliseconds < LyingMilliseconds) return;

        // Not on every tick, in case there is no place for it.
        if (api.World.Rand.NextDouble() < 0.1) StandUp(item);
    }

    private void StandUp(EntityItem item)
    {
        if (FindPlace(item) is not { } place) return;
        var stack = item.Itemstack;
        api.World.BlockAccessor.SetBlock(Id, place);
        if (GetBlockEntity<BlockEntityAnimalTrap>(place) is not { } trap) return;
        item.Die(EnumDespawnReason.PickedUp);
        trap.Inventory[0].Itemstack = stack;
        trap.TrapState = EnumTrapState.Trapped;
        trap.MarkDirty(true);
    }

    /// <summary>Where it lies, or right next to it. Who throws it onto the land of somebody else cannot build there this way.</summary>
    private BlockPos? FindPlace(EntityItem item)
    {
        var blocks = api.World.BlockAccessor;
        var thrower = item.ByPlayerUid == null ? null : api.World.PlayerByUid(item.ByPlayerUid);
        var middle = item.Pos.AsBlockPos;
        foreach (var (x, y, z) in new[] { (0, 0, 0), (0, 1, 0), (1, 0, 0), (-1, 0, 0), (0, 0, 1), (0, 0, -1), (1, 1, 0), (-1, 1, 0), (0, 1, 1), (0, 1, -1) })
        {
            var place = middle.AddCopy(x, y, z);
            if (blocks.GetBlock(place).Replaceable < 6000 || blocks.GetBlock(place, BlockLayersAccess.Fluid).Id != 0 || !blocks.GetBlock(place.DownCopy()).SideSolid[BlockFacing.UP.Index]) continue;
            if (thrower == null || api.World.Claims.TestAccess(thrower, place, EnumBlockAccessFlags.BuildOrBreak) == EnumWorldAccessResponse.Granted) return place;
        }
        return null;
    }
}

/// <summary>
/// The live trap works like the traps of the game, which bring everything for catching, carrying and letting go. This adds two
/// things: owners can pick up their companion with it, and animals stay alive longer inside.
/// </summary>
public class LiveTrapBehavior : BlockBehavior
{
    public const string Code = "TrksLiveTrap";

    /// <summary>The kind of trap. Every animal gets a chance for it in AllowAllAnimals.</summary>
    private const string TrapType = "trkslive";

    private double survivalDays = 14;

    public LiveTrapBehavior(Block block) : base(block)
    {
    }

    public override void Initialize(JsonObject properties)
    {
        base.Initialize(properties);
        survivalDays = properties["survivalDays"].AsDouble(14);
    }

    public override void OnLoaded(ICoreAPI api)
    {
        base.OnLoaded(api);
        if (block.GetBehavior<BlockBehaviorCreatureContainer>() is { } container) container.CreatureSurvivalDays = survivalDays;
    }

    /// <summary>Every animal that eats something can be lured, also those of other mods.</summary>
    public static void AllowAllAnimals(ICoreAPI api)
    {
        foreach (var type in api.World.EntityTypes)
        {
            if (type.Attributes?["creatureDiet"].Exists != true || type.Attributes.Token is not Newtonsoft.Json.Linq.JObject attributes) continue;
            if (attributes["trappable"] is not Newtonsoft.Json.Linq.JObject trappable) attributes["trappable"] = trappable = new Newtonsoft.Json.Linq.JObject();
            trappable[TrapType] = new Newtonsoft.Json.Linq.JObject { ["trapChance"] = 1, ["trapDestroyChance"] = 0 };
        }
    }

    public override void OnHeldInteractStart(ItemSlot slot, EntityAgent byEntity, BlockSelection blockSelection, EntitySelection entitySelection, bool firstEvent, ref EnumHandHandling handHandling, ref EnumHandling handling)
    {
        if (!firstEvent || byEntity is not EntityPlayer { Player: { } player } || entitySelection?.Entity is not { Alive: true } animal || BlockLiveTrap.HasAnimal(slot.Itemstack)) return;
        if (animal.GetBehavior<CompanionBehavior>()?.Data is not { IsTame: true } data || data.OwnerUid != player.PlayerUID) return;

        // The game would say that the animal is too wild.
        handHandling = EnumHandHandling.PreventDefault;
        handling = EnumHandling.PreventSubsequent;
        if (player is not IServerPlayer owner) return;
        var back = player.InventoryManager.GetOwnInventory(GlobalConstants.backpackInvClassName)?.FirstOrDefault(other => other is ItemSlotBackpack && other.Empty);
        if (back == null)
        {
            owner.SendIngameError("trkscompanions-trap-full", owner.Translate("trap-needs-backpack"));
            return;
        }
        var trap = new DummySlot(slot.TakeOut(1));
        BlockBehaviorCreatureContainer.CatchCreature(trap, animal);
        back.Itemstack = trap.Itemstack;
        slot.MarkDirty();
        back.MarkDirty();
    }
}

/// <summary>
/// Dung on the ground. A single piece is this block. With Shift more pieces go on top, then it becomes a heap of the kind the game
/// uses for stones and bricks. How that looks is set in dung.json, "GroundStorable".
/// </summary>
public class BlockDung : Block
{
    private static bool HasGround(IWorldAccessor world, BlockPos place)
    {
        var below = place.DownCopy();
        return world.BlockAccessor.GetBlock(below).SideIsSolid(world.BlockAccessor, below, BlockFacing.UP.Index);
    }

    public override bool CanPlaceBlock(IWorldAccessor world, IPlayer byPlayer, BlockSelection blockSel, ref string failureCode)
    {
        if (!base.CanPlaceBlock(world, byPlayer, blockSel, ref failureCode)) return false;
        if (HasGround(world, blockSel.Position)) return true;
        failureCode = "requiresolidground";
        return false;
    }

    public override void OnNeighbourBlockChange(IWorldAccessor world, BlockPos pos, BlockPos neibpos)
    {
        if (world.Side == EnumAppSide.Server && !HasGround(world, pos)) world.BlockAccessor.BreakBlock(pos, null);
        else base.OnNeighbourBlockChange(world, pos, neibpos);
    }

    public override void OnHeldInteractStart(ItemSlot itemslot, EntityAgent byEntity, BlockSelection blockSel, EntitySelection entitySel, bool firstEvent, ref EnumHandHandling handHandling)
    {
        if (blockSel == null || !byEntity.Controls.ShiftKey || (byEntity as EntityPlayer)?.Player is not { } player || PieceAt(byEntity.World, blockSel) is not { } place)
        {
            base.OnHeldInteractStart(itemslot, byEntity, blockSel!, entitySel, firstEvent, ref handHandling);
            return;
        }

        // The game would put the new piece into the air above the old one, or a new heap in its place.
        handHandling = EnumHandHandling.PreventDefault;
        if (byEntity.World.Side == EnumAppSide.Server) StackOnto(player, itemslot, blockSel, place);
    }

    /// <summary>The single piece the player means: the one they look at, or the one on the ground they look at.</summary>
    private BlockPos? PieceAt(IWorldAccessor world, BlockSelection looksAt)
    {
        if (world.BlockAccessor.GetBlock(looksAt.Position).Id == Id) return looksAt.Position;
        var above = looksAt.Position.UpCopy();
        return looksAt.Face == BlockFacing.UP && world.BlockAccessor.GetBlock(above).Id == Id ? above : null;
    }

    private void StackOnto(IPlayer player, ItemSlot slot, BlockSelection looksAt, BlockPos place)
    {
        var world = player.Entity.World;
        if (!HasGround(world, place) || !world.Claims.TryAccess(player, place, EnumBlockAccessFlags.BuildOrBreak) || world.GetBlock(new AssetLocation("groundstorage")) is not { } storage)
        {
            slot.MarkDirty();
            return;
        }
        world.BlockAccessor.SetBlock(storage.Id, place);
        if (world.BlockAccessor.GetBlockEntity(place) is not BlockEntityGroundStorage heap) return;
        heap.Inventory[0].Itemstack = new ItemStack(this);
        var onHeap = looksAt.Clone();
        onHeap.Position = place;
        heap.OnPlayerInteractStart(player, onHeap);
        heap.MarkDirty(true);
    }

    public override WorldInteraction[] GetPlacedBlockInteractionHelp(IWorldAccessor world, BlockSelection selection, IPlayer forPlayer)
        => [.. base.GetPlacedBlockInteractionHelp(world, selection, forPlayer), new WorldInteraction { ActionLangCode = "trkscompanions:dung-help-stack", HotKeyCode = "shift", MouseButton = EnumMouseButton.Right, Itemstacks = [new ItemStack(this)] }];
}
