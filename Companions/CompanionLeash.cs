using System;
using System.Linq;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;
using Vintagestory.GameContent;

namespace TrksCompanions;

/// <summary>
/// A leash is simply the rope of the game. Whoever holds the other end leads the companion, and tied to a fence it stays there.
/// Only on the server, the game draws the rope and sends it to the players.
/// </summary>
public class CompanionLeash(CompanionBehavior companion, EntityAgent animal)
{
    /// <summary>So far it can go around the place where it is tied, or around the one who holds it.</summary>
    public const double Radius = 4.5;

    private readonly ClothManager? ropes = animal.Api.ModLoader.GetModSystem<ClothManager>();

    private static EntityBehaviorRopeTieable? KnotOf(Entity animal) => animal.GetBehavior<EntityBehaviorRopeTieable>();

    public static bool IsOn(Entity animal) => KnotOf(animal)?.ClothIds?.value.Length > 0;

    private ClothSystem? Rope => KnotOf(animal)?.ClothIds?.value.Select(id => ropes?.GetClothSystem(id)).FirstOrDefault(rope => rope != null);

    /// <summary>
    /// When a rope gets tied to a fence, the game makes a new one and only tells the fence. The animal still knows the number of the old
    /// one, could walk away and would never get free again, so it learns the new number here.
    /// </summary>
    private void FindRopeAgain()
    {
        if (Rope != null || KnotOf(animal) is not { ClothIds: { } known } || ropes?.GetClothSystemAttachedToEntity(animal.EntityId) is not { } rope) return;
        known.value = [rope.ClothId];
        animal.WatchedAttributes.MarkPathDirty("clothIds");
    }

    private ClothPoint? OtherEnd => Rope is { } rope ? AiTaskFollowLeadHolder.GetOtherEndOfRope(rope, animal) : null;

    private int lengthenedRope;
    private bool wasTied;

    /// <summary>
    /// A new rope is only as long as the way to the animal and tears soon. This gives it room to walk, a bit more every second, because a
    /// sudden change tears it as well. Afterwards players can change the length as with every rope.
    /// </summary>
    private void MakeLongEnough()
    {
        if (Rope is not { } rope || rope.ClothId == lengthenedRope) return;
        int points = 0;
        rope.WalkPoints(_ => points++);
        if ((points - 1) / rope.Resolution >= Radius + 1 || !rope.ChangeRopeLength(0.5))
        {
            lengthenedRope = rope.ClothId;
            return;
        }
        (animal.Api as ICoreServerAPI)?.Network.GetChannel("clothphysics").BroadcastPacket(new ClothLengthPacket { ClothId = rope.ClothId, LengthChange = 0.5 });
    }

    /// <summary>The player or the animal at the other end. A rope that lies on the ground leads nowhere.</summary>
    public EntityAgent? Leader => OtherEnd?.PinnedToEntity is EntityAgent { Alive: true } leader && leader != animal ? leader : null;

    /// <summary>It is tied to a fence or a post.</summary>
    public bool IsTied => OtherEnd?.PinnedToBlockPos != null;

    /// <summary>The middle of the area it can reach. Null if it is free.</summary>
    public Vec3d? Middle
    {
        get
        {
            if (!IsOn(animal)) return null; // This is asked very often, and hardly any animal is on a leash.
            FindRopeAgain();
            if (OtherEnd is not { } end) return null;
            return end.PinnedToBlockPos is { } post ? new Vec3d(post.X + 0.5, post.InternalY, post.Z + 0.5) : Leader?.Pos.XYZ;
        }
    }

    /// <summary>Walks after whoever holds it, or back to the fence.</summary>
    public Goal? Goal()
    {
        if (!IsOn(animal)) return null;
        if (IsTied && Middle is { } post && post.DistanceTo(animal.Pos.XYZ) > Radius) return new Goal(() => IsTied ? post : null, 2);
        if (Leader is not { } leader || leader.Pos.DistanceTo(animal.Pos) < 3) return null;
        return new Goal(() => IsOn(animal) && Leader == leader ? leader.Pos.XYZ : null, 2) { Fast = leader.Pos.DistanceTo(animal.Pos) > 5 };
    }

    /// <summary>Once per second: strangers cannot lead somebody else's companion away.</summary>
    public void Check()
    {
        if (!IsOn(animal))
        {
            wasTied = false;
            return;
        }
        FindRopeAgain();
        MakeLongEnough();
        if (IsTied && !wasTied) companion.StopWalking(); // It may be on its way to somewhere else.
        wasTied = IsTied;
        if (Leader is not EntityPlayer { Player: IServerPlayer player } || companion.Module!.MayLead(companion, player)) return;
        Untie();
        player.SendIngameError("companion-leash", player.Translate("companion-leash-stranger", companion.Data.Name));
    }

    /// <summary>Takes the rope off. Who held it keeps it, otherwise it falls to the ground.</summary>
    public void Untie()
    {
        if (Rope is not { } rope) return;
        var end = OtherEnd;
        bool isHeld = false;
        (end?.PinnedToEntity as EntityAgent)?.WalkInventory(slot =>
        {
            if (slot.Empty || slot.Itemstack.Attributes.GetInt("clothId") != rope.ClothId) return true;
            slot.Itemstack.Attributes.RemoveAttribute("clothId");
            slot.Itemstack.Attributes.RemoveAttribute("ropeHeldByEntityId");
            slot.MarkDirty();
            isHeld = true;
            return false;
        });
        if (end?.PinnedToEntity is EntityItem { Itemstack: { } lying } item)
        {
            // The other end lies on the ground as an item already.
            lying.Attributes.RemoveAttribute("clothId");
            item.WatchedAttributes.MarkPathDirty("itemstack");
            isHeld = true;
        }
        if (end?.PinnedToEntity is { } other and not EntityItem) KnotOf(other)?.Detach(rope);
        KnotOf(animal)!.Detach(rope);
        ropes!.UnregisterCloth(rope.ClothId);
        if (!isHeld && animal.World.GetItem(new AssetLocation("rope")) is { } item2) animal.World.SpawnItemEntity(new ItemStack(item2), animal.Pos.XYZ.Add(0, 0.3, 0));
    }
}

/// <summary>
/// The game only ties animals that were bred for generations, and it unties them with every click. Companions may be tied at once, and
/// a click with food, gear or a raised hand is not meant for the rope. Runs on both sides, because the client asks first.
/// </summary>
public static class LeashPatch
{
    private const string HarmonyId = "trkscompanions-leash";

    private static int users;

    public static void Start(ILogger logger)
    {
        // In single player both sides live in the same program.
        if (users++ > 0) return;
        try
        {
            var harmony = new Harmony(HarmonyId);
            harmony.Patch(AccessTools.Method(typeof(EntityBehaviorRopeTieable), nameof(EntityBehaviorRopeTieable.CanAttach)), prefix: new HarmonyMethod(typeof(LeashPatch), nameof(BeforeCanAttach)));
            harmony.Patch(AccessTools.Method(typeof(EntityBehaviorRopeTieable), nameof(EntityBehaviorRopeTieable.OnInteract)), prefix: new HarmonyMethod(typeof(LeashPatch), nameof(BeforeInteract)));
        }
        catch (Exception e)
        {
            logger.Warning("Companions cannot be put on a leash, this game version may not be supported: {0}", e.Message);
        }
    }

    public static void Stop()
    {
        if (users > 0 && --users == 0) new Harmony(HarmonyId).UnpatchAll(HarmonyId);
    }

    /// <returns>False to leave out the check of the game.</returns>
    private static bool BeforeCanAttach(EntityBehaviorRopeTieable __instance, ref bool __result)
    {
        if (__instance.entity.GetBehavior<CompanionBehavior>()?.Data.IsTame != true) return true;
        __result = !CompanionLeash.IsOn(__instance.entity);
        return false;
    }

    /// <returns>False to keep the rope on.</returns>
    private static bool BeforeInteract(EntityBehaviorRopeTieable __instance, EntityAgent byEntity, ItemSlot itemslot, EnumInteractMode mode)
    {
        if (__instance.entity.GetBehavior<CompanionBehavior>() is not { Data.IsTame: true } companion || !CompanionLeash.IsOn(__instance.entity)) return true;
        bool isForRope = mode == EnumInteractMode.Interact && byEntity is EntityPlayer && !byEntity.Controls.ShiftKey && itemslot.Empty && companion.Data.Carried == null;
        if (isForRope) companion.WasUntied();
        return isForRope;
    }
}
