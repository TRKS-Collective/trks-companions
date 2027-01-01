using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using HarmonyLib;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.Config;
using Vintagestory.API.Datastructures;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;
using Vintagestory.GameContent;

namespace TrksCompanions;

/// <summary>
/// A dead animal that somebody carries. The whole animal is inside, in the same way the live trap of the game keeps one, so it lies there
/// as before when it is put down: with the same meat and the same time until it rots.
/// </summary>
public class ItemCarcass : Item
{
    /// <summary>Up to this weight in kilograms it fits everywhere. Anything heavier only into the hand or one of the places for backpacks.</summary>
    public const float LightUpTo = 20;

    private const string ClassName = "classname", Creature = "creaturecode", Inside = "animalSerialized", Heavy = "heavy", RotsAt = "rotsAt";

    // ---- Picking up and putting down ----

    /// <summary>Whether this is the dead body of an animal that nobody cut up yet.</summary>
    public static bool IsWhole(Entity entity)
        => entity is EntityAgent { Alive: false } and not EntityPlayer && entity.Properties.Attributes?["creatureDiet"].Exists == true && entity.GetBehavior<EntityBehaviorHarvestable>() is { IsHarvested: false } && entity.GetBehavior<CompanionBehavior>()?.Data.IsTame != true;

    /// <summary>Takes it out of the world.</summary>
    public static ItemStack? PickUp(Entity animal)
    {
        var world = animal.World;
        if (world.GetItem(new AssetLocation("trkscompanions:carcass")) is not { } item) return null;
        var stack = new ItemStack(item);
        using (var bytes = new MemoryStream())
        {
            using var writer = new BinaryWriter(bytes);
            animal.ToBytes(writer, forClient: false);
            writer.Flush();
            stack.Attributes.SetBytes(Inside, bytes.ToArray());
        }
        stack.Attributes.SetString(ClassName, world.ClassRegistry.GetEntityClassName(animal.GetType()));
        stack.Attributes.SetString(Creature, animal.Code.ToShortString());
        if (animal.Properties.Weight > LightUpTo) stack.Attributes.SetBool(Heavy, true);
        if (animal.GetBehavior<EntityBehaviorDeadDecay>() is { } decay) stack.Attributes.SetDouble(RotsAt, decay.TotalHoursDead + decay.HoursToDecay);
        animal.DespawnReason = new EntityDespawnData { Reason = EnumDespawnReason.PickedUp }; // Players get this one.
        ((IServerWorldAccessor)world).DespawnEntity(animal, animal.DespawnReason);
        return stack;
    }

    /// <summary>Lays it on the ground. False if there is no room or the animal no longer exists in the game.</summary>
    public static bool PutDown(IWorldAccessor world, ItemStack stack, Vec3d place, float yaw)
    {
        var code = new AssetLocation(stack.Attributes.GetString(Creature, "") ?? "");
        if (world.GetEntityType(code) is not { } type || stack.Attributes.GetBytes(Inside) is not { } bytes || world.Api.ClassRegistry.CreateEntity(stack.Attributes.GetString(ClassName, "")) is not { } animal) return false;
        if (world.CollisionTester.IsColliding(world.BlockAccessor, new Cuboidf(-0.2f, 0.05f, -0.2f, 0.2f, 0.3f, 0.2f), place, false)) return false;
        var reader = new BinarySpanReader(bytes);
        animal.FromBytes(ref reader, isSync: false, (world as IServerWorldAccessor)?.RemappedEntities);
        animal.Pos.SetPos(place);
        animal.Pos.Yaw = yaw;
        animal.Pos.Motion.Set(0, 0, 0);
        animal.PositionBeforeFalling.Set(place);
        world.SpawnEntity(animal);
        return true;
    }

    public override void OnHeldInteractStart(ItemSlot slot, EntityAgent byEntity, BlockSelection blockSelection, EntitySelection entitySelection, bool firstEvent, ref EnumHandHandling handling)
    {
        if (!firstEvent || blockSelection == null || byEntity is not EntityPlayer { Player: { } player } || !slot.Itemstack!.Attributes.HasAttribute(Inside))
        {
            base.OnHeldInteractStart(slot, byEntity, blockSelection!, entitySelection, firstEvent, ref handling);
            return;
        }
        handling = EnumHandHandling.PreventDefault;
        if (player is not IServerPlayer carrier) return;
        var place = blockSelection.Position.ToVec3d().Add(blockSelection.HitPosition);
        if (blockSelection.Face.IsHorizontal) place.Add(blockSelection.Face.Normalf.X * 0.4, 0, blockSelection.Face.Normalf.Z * 0.4);
        place.Y += blockSelection.Face == BlockFacing.DOWN ? -0.5 : 0.02;
        if (!PutDown(api.World, slot.Itemstack, place, byEntity.Pos.Yaw))
        {
            carrier.SendIngameError("carcass-noroom", carrier.Translate("carcass-noroom"));
            return;
        }
        slot.Itemstack = null;
        slot.MarkDirty();
        api.World.PlaySoundAt(new AssetLocation("sounds/player/collect"), byEntity, null, true, 12);
    }

    /// <summary>Thrown away, it is a body on the ground again.</summary>
    public override void OnGroundIdle(EntityItem item)
    {
        base.OnGroundIdle(item);
        if (api.Side == EnumAppSide.Server && item is { Alive: true, OnGround: true, Itemstack: { } stack } && PutDown(api.World, stack, item.Pos.XYZ.Add(0, 0.05, 0), item.Pos.Yaw)) item.Die(EnumDespawnReason.PickedUp);
    }

    // ---- In the inventory ----

    public override EnumItemStorageFlags GetStorageFlags(ItemStack stack) => stack.Attributes.GetBool(Heavy) ? EnumItemStorageFlags.Backpack : EnumItemStorageFlags.General | EnumItemStorageFlags.Backpack;

    public static string NameKeyOf(ItemStack stack)
    {
        var code = new AssetLocation(stack.Attributes.GetString(Creature, "") ?? "");
        return $"{code.Domain}:item-creature-{code.Path}";
    }

    public override string GetHeldItemName(ItemStack stack) => stack.Attributes.HasAttribute(Creature) ? CompanionClient.Text("carcass-of", Lang.GetMatching(NameKeyOf(stack))) : base.GetHeldItemName(stack);

    public override void GetHeldItemInfo(ItemSlot slot, StringBuilder text, IWorldAccessor world, bool withDebugInfo)
    {
        if (slot.Itemstack?.Attributes is not { } data) return;
        if (data.HasAttribute(RotsAt))
        {
            double hours = data.GetDouble(RotsAt) - world.Calendar.TotalHours;
            text.AppendLine(hours > 0 ? CompanionClient.Text("carcass-rots", Math.Ceiling(hours)) : CompanionClient.Text("carcass-rotten"));
        }
        if (data.GetBool(Heavy)) text.AppendLine(CompanionClient.Text("carcass-heavy"));
        base.GetHeldItemInfo(slot, text, world, withDebugInfo);
    }

    public override WorldInteraction[] GetHeldInteractionHelp(ItemSlot slot) => [new() { ActionLangCode = "trkscompanions:carcass-help-down", MouseButton = EnumMouseButton.Right }];

    /// <summary>It looks like the animal. The game has an item for each one in the creative inventory, with a model and how to hold it.</summary>
    public override void OnBeforeRender(ICoreClientAPI client, ItemStack stack, EnumItemRenderTarget target, ref ItemRenderInfo info)
    {
        if (CreatureItem(stack) is { } creature)
        {
            info.ModelRef = client.TesselatorManager.GetDefaultItemMeshRef(creature);
            info.Transform = target switch
            {
                EnumItemRenderTarget.Gui => creature.GuiTransform,
                EnumItemRenderTarget.Ground => creature.GroundTransform,
                EnumItemRenderTarget.HandTpOff => creature.TpOffHandTransform ?? creature.TpHandTransform,
                _ => creature.TpHandTransform
            } ?? info.Transform;
            creature.OnBeforeRender(client, new ItemStack(creature), target, ref info); // Some are put together from several models.
        }
        base.OnBeforeRender(client, stack, target, ref info);
    }

    public override string? GetHeldTpIdleAnimation(ItemSlot slot, Entity forEntity, EnumHand hand)
        => slot.Itemstack != null && CreatureItem(slot.Itemstack) is { } creature ? creature.GetHeldTpIdleAnimation(new DummySlot(new ItemStack(creature)), forEntity, hand) : base.GetHeldTpIdleAnimation(slot, forEntity, hand);

    /// <summary>Some animals, such as arctic hares, have none. They look like their nearest relative.</summary>
    private Item? CreatureItem(ItemStack stack)
    {
        if (stack.Attributes.GetString(Creature, "") is not { Length: > 0 } text) return null;
        if (models.TryGetValue(text, out var known)) return known;
        var code = new AssetLocation(text);
        var parts = code.Path.Split('-');
        return models[text] = api.World.GetItem(new AssetLocation(code.Domain, "creature-" + code.Path))
            ?? api.World.Items.Where(item => item?.Code?.Path.StartsWith($"creature-{parts[0]}-") == true).MaxBy(item => item.Code.Path.Split('-').Count(parts.Contains));
    }

    private readonly Dictionary<string, Item?> models = new();
}

/// <summary>Adds the line about carrying to what the game shows when a player looks at a dead animal.</summary>
public static class CarcassPatch
{
    private const string HarmonyId = "trkscompanions-carcass";

    public static void Start(ILogger logger)
    {
        try
        {
            new Harmony(HarmonyId).Patch(AccessTools.Method(typeof(EntityBehaviorHarvestable), nameof(EntityBehaviorHarvestable.GetInteractionHelp)), postfix: new HarmonyMethod(typeof(CarcassPatch), nameof(AfterHelp)));
        }
        catch (Exception e)
        {
            logger.Warning("The help for carrying dead animals is missing, this game version may not be supported: {0}", e.Message);
        }
    }

    public static void Stop() => new Harmony(HarmonyId).UnpatchAll(HarmonyId);

    private static void AfterHelp(EntityBehaviorHarvestable __instance, IClientWorldAccessor world, ref WorldInteraction[]? __result)
    {
        if (__result == null || !ItemCarcass.IsWhole(__instance.entity) || world.Api.ModLoader.GetModSystem<TrksCompanionsModSystem>()?.CanCarryDead != true) return;
        __result = [.. __result, new() { ActionLangCode = "trkscompanions:carcass-help-up", HotKeyCode = "shift", MouseButton = EnumMouseButton.Right, RequireFreeHand = true }];
    }
}
