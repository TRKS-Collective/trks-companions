using System;
using System.Collections.Generic;
using System.Linq;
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

/// <summary>
/// A backpack in which a small or medium companion rides on the back of its owner. It works like the live trap: the whole animal is kept
/// inside of the item. It only lies in one of the places for backpacks as long as an animal is inside.
/// </summary>
public class ItemPetBackpack : Item, IAttachableToEntity, IWearableShapeSupplier
{
    private const string AnimalId = "trksCompanionId", AnimalName = "trksCompanionName", AnimalKind = "trksCompanionModel", AnimalLook = "trksCompanionLook";

    /// <summary>Nobody should lose an animal because a pack fell to the ground. So it climbs out after a moment.</summary>
    private const int LyingMilliseconds = 3000;

    public static bool HasAnimal(ItemStack? stack) => stack?.Collectible is ItemPetBackpack && BlockLiveTrap.HasAnimal(stack);

    public static string IdIn(ItemStack stack) => stack.Attributes.GetString(AnimalId, "") ?? "";

    public override EnumItemStorageFlags GetStorageFlags(ItemStack stack) => HasAnimal(stack) ? EnumItemStorageFlags.Backpack : base.GetStorageFlags(stack);

    // ---- In and out ----

    /// <summary>Puts the animal into the pack in this slot.</summary>
    public static void PutIn(ItemSlot slot, CompanionBehavior companion)
    {
        var attributes = slot.Itemstack!.Attributes;
        attributes.SetString(AnimalId, companion.Data.Id);
        attributes.SetString(AnimalName, companion.Data.Name);
        attributes.SetString(AnimalKind, companion.Species.Model);
        attributes.SetInt(AnimalLook, companion.entity.WatchedAttributes.GetInt("textureIndex"));
        BlockBehaviorCreatureContainer.CatchCreature(slot, companion.entity);
        slot.MarkDirty();
    }

    /// <summary>Lets the animal out on the nearest free place.</summary>
    /// <returns>False if there is no room.</returns>
    public static bool LetOut(ItemSlot slot, Entity near, Vec3d middle)
    {
        var world = near.World;

        // The game wants a trap for this. Inside of our pack no time counts, so the animal is always as fresh as when it got in.
        if (world.GetBlock(new AssetLocation("trkscompanions:livetrap")) is not { } trap) return false;
        var box = new DummySlot(new ItemStack(trap) { Attributes = slot.Itemstack!.Attributes.Clone() });
        box.Itemstack!.Attributes.SetDouble("totalDaysCaught", world.Calendar.TotalDays);
        foreach (var (x, y, z) in new[] { (0, 0, 0), (1, 0, 0), (-1, 0, 0), (0, 0, 1), (0, 0, -1), (1, 0, 1), (-1, 0, -1), (1, 0, -1), (-1, 0, 1), (0, 1, 0), (1, 1, 0), (-1, 1, 0), (0, 1, 1), (0, 1, -1) })
        {
            var place = middle.AsBlockPos.AddCopy(x, y, z);
            if (world.BlockAccessor.GetBlock(place, BlockLayersAccess.Fluid).IsLiquid()) continue;
            if (!BlockBehaviorCreatureContainer.ReleaseCreature(box, new BlockSelection { Position = place, Face = BlockFacing.UP, DidOffset = true, HitPosition = new Vec3d(0.5, 0, 0.5) }, near)) continue;
            foreach (string name in new[] { "classname", "creaturecode", "animalSerialized", "totalDaysCaught", AnimalId, AnimalName, AnimalKind, AnimalLook }) slot.Itemstack.Attributes.RemoveAttribute(name);
            slot.MarkDirty();
            return true;
        }
        return false;
    }

    public override void OnHeldInteractStart(ItemSlot slot, EntityAgent byEntity, BlockSelection blockSelection, EntitySelection entitySelection, bool firstEvent, ref EnumHandHandling handling)
    {
        if (firstEvent && byEntity is EntityPlayer { Player: { } player })
        {
            var companions = api.ModLoader.GetModSystem<TrksCompanionsModSystem>()?.Companions;
            if (HasAnimal(slot.Itemstack) && blockSelection != null)
            {
                handling = EnumHandHandling.PreventDefault;
                if (player is IServerPlayer owner) companions?.LetOut(owner, slot, blockSelection.Position.AddCopy(blockSelection.Face).ToVec3d().Add(0.5, 0, 0.5));
                return;
            }
            if (!HasAnimal(slot.Itemstack) && entitySelection?.Entity.GetBehavior<CompanionBehavior>() is { Data.IsTame: true } companion)
            {
                handling = EnumHandHandling.PreventDefault;
                if (player is IServerPlayer owner) companions?.Carry(owner, companion, slot);
                return;
            }
        }
        base.OnHeldInteractStart(slot, byEntity, blockSelection!, entitySelection!, firstEvent, ref handling);
    }

    public override void OnGroundIdle(EntityItem item)
    {
        base.OnGroundIdle(item);
        if (api.Side != EnumAppSide.Server || !item.Alive || !HasAnimal(item.Itemstack) || api.World.ElapsedMilliseconds - item.itemSpawnedMilliseconds < LyingMilliseconds || api.World.Rand.NextDouble() > 0.1) return;
        if (LetOut(new DummySlot(item.Itemstack), item, item.Pos.XYZ)) item.WatchedAttributes.MarkPathDirty("itemstack");
        item.itemSpawnedMilliseconds = api.World.ElapsedMilliseconds; // The empty pack lies as long as anything else, and a full one never rots away.
    }

    public override WorldInteraction[] GetHeldInteractionHelp(ItemSlot slot) => [new()
    {
        ActionLangCode = HasAnimal(slot.Itemstack) ? "trkscompanions:petbackpack-help-out" : "trkscompanions:petbackpack-help-in",
        MouseButton = EnumMouseButton.Right
    }];

    public override void GetHeldItemInfo(ItemSlot slot, System.Text.StringBuilder text, IWorldAccessor world, bool withDebugInfo)
    {
        if (HasAnimal(slot.Itemstack)) text.AppendLine(CompanionClient.Text("petbackpack-inside", slot.Itemstack!.Attributes.GetString(AnimalName, "") ?? ""));
        base.GetHeldItemInfo(slot, text, world, withDebugInfo);
    }

    // ---- How it looks on the back ----

    int IAttachableToEntity.RequiresBehindSlots { get; set; }

    bool IAttachableToEntity.IsAttachable(Entity toEntity, ItemStack stack) => toEntity is EntityHumanoid;

    string? IAttachableToEntity.GetCategoryCode(ItemStack stack) => "backpack";

    string[]? IAttachableToEntity.GetDisableElements(ItemStack stack) => null;

    string[]? IAttachableToEntity.GetKeepElements(ItemStack stack) => null;

    string? IAttachableToEntity.GetTexturePrefixCode(ItemStack stack) => $"trkspetpack-{stack.Attributes.GetString(AnimalKind, "")}-{stack.Attributes.GetInt(AnimalLook)}-";

    CompositeShape? IAttachableToEntity.GetAttachedShape(ItemStack stack, Entity? onEntity, string slotCode) => null; // Comes from GetShape.

    void IAttachableToEntity.CollectTextures(ItemStack stack, Vintagestory.API.Common.Shape shape, string prefix, Dictionary<string, CompositeTexture> into)
    {
        // The shape says itself which textures it needs.
    }

    /// <summary>The pack, and if somebody is inside, the head of the animal looks out of it and back over the shoulder of its owner.</summary>
    public Vintagestory.API.Common.Shape GetShape(ItemStack stack, Entity forEntity, string texturePrefixCode)
    {
        var place = new AssetLocation("trkscompanions:shapes/item/petbackpack-attached.json");
        var shape = Vintagestory.API.Common.Shape.TryGet(api, place);
        if (shape == null) return null!; // The game then leaves the pack out.
        if (HasAnimal(stack)) AddHead(shape, stack);
        shape.SubclassForStepParenting(texturePrefixCode);
        shape.ResolveReferences(api.World.Logger, place.ToString());
        return shape;
    }

    /// <summary>Takes neck and head from the model of the animal in the game, so every kind that can ride in here looks right.</summary>
    private void AddHead(Vintagestory.API.Common.Shape pack, ItemStack stack)
    {
        const double leaning = 72, packMiddle = 3, packBack = 6.3, packRim = 3;
        const string textureName = "animal-";

        var client = api.World.GetEntityType(new AssetLocation(stack.Attributes.GetString("creaturecode", "")))?.Client;
        if (client?.Shape?.Base is not { } model || Vintagestory.API.Common.Shape.TryGet(api, model.Clone().WithPathPrefixOnce("shapes/").WithPathAppendixOnce(".json")) is not { } animal) return;
        if (animal.GetElementByName("neck", StringComparison.OrdinalIgnoreCase) is not { } neck) return;

        // Many animals have a neck of two or three parts. Only the last one looks out of the pack, but the head keeps the slope of all of them.
        static ShapeElement? ToHead(ShapeElement part) => part.Children?.FirstOrDefault(child => child.Name?.StartsWith("head", StringComparison.OrdinalIgnoreCase) == true);
        double slope = neck.RotationZ;
        while (ToHead(neck) == null && neck.Children?.FirstOrDefault(child => child.Name?.StartsWith("neck", StringComparison.OrdinalIgnoreCase) == true) is { } next)
        {
            neck = next;
            slope += neck.RotationZ;
        }
        if (neck is not { From: { } from, To: { } to } || ToHead(neck) is not { } head) return;

        // The neck points up and backwards. A long one goes deeper into the pack. The head stays as level as it was.
        double length = to[0] - from[0], height = to[1] - from[1], width = to[2] - from[2], bottom = packRim - Math.Max(0.5, length * 0.75 - 2);
        head.RotationZ += slope + leaning;
        neck.From = [packBack - length, bottom - height / 2, packMiddle - width / 2];
        neck.To = [packBack, bottom + height / 2, packMiddle + width / 2];
        neck.RotationOrigin = [packBack, bottom, packMiddle];
        (neck.RotationX, neck.RotationY, neck.RotationZ) = (0, 180, -leaning);
        neck.ParentElement = null;
        neck.StepParentName = "UpperTorso";

        neck.WalkRecursive(part =>
        {
            foreach (var face in part.FacesResolved ?? [])
            {
                if (face != null) face.Texture = textureName + face.Texture;
            }
        });
        foreach (var (name, texture) in animal.Textures)
        {
            pack.Textures[textureName + name] = FurOf(client, stack.Attributes.GetInt(AnimalLook)) ?? texture;
            pack.TextureSizes[textureName + name] = animal.TextureSizes.TryGetValue(name, out var size) ? size : [animal.TextureWidth, animal.TextureHeight];
        }
        pack.Elements = [.. pack.Elements, neck];
    }

    /// <summary>The game has several furs for some animals and counts them like this.</summary>
    private static AssetLocation? FurOf(EntityClientProperties client, int look)
    {
        var furs = client.FirstTexture;
        return furs?.Alternates is { Length: > 0 } others && look % (others.Length + 1) is > 0 and var number ? others[number - 1].Base : furs?.Base;
    }
}

/// <summary>
/// The stick of the game can be thrown for a companion. Only if one is near that can play, so the stick behaves as always for everybody
/// else. See assets/trkscompanions/patches/stick.json.
/// </summary>
public class ThrowStickBehavior(CollectibleObject stick) : CollectibleBehavior(stick)
{
    public const string Code = "TrksThrowStick";

    private const float AimSeconds = 0.3f;

    private ICoreAPI? api;

    public override void OnLoaded(ICoreAPI api) => this.api = api;

    private CompanionBehavior? PlayerNear(EntityAgent person)
    {
        if (person is not EntityPlayer { PlayerUID: { } uid } || api?.ModLoader.GetModSystem<TrksCompanionsModSystem>()?.IsPlayOn != true) return null;
        return CompanionBehavior.NearestPlayful(person, uid);
    }

    public override void OnHeldInteractStart(ItemSlot slot, EntityAgent byEntity, BlockSelection blockSelection, EntitySelection entitySelection, bool firstEvent, ref EnumHandHandling handHandling, ref EnumHandling handling)
    {
        // Sneaking lays it on the ground as always, and a click on a creature is for the creature.
        if (!firstEvent || byEntity.Controls.ShiftKey || byEntity.Controls.CtrlKey || entitySelection != null || PlayerNear(byEntity) == null) return;
        handHandling = EnumHandHandling.PreventDefault;
        handling = EnumHandling.PreventSubsequent;
        byEntity.Attributes.SetInt("trksAimingStick", 1);
        byEntity.StartAnimation("aim");
    }

    public override bool OnHeldInteractStep(float seconds, ItemSlot slot, EntityAgent byEntity, BlockSelection blockSelection, EntitySelection entitySelection, ref EnumHandling handling)
    {
        if (byEntity.Attributes.GetInt("trksAimingStick") == 0) return false;
        handling = EnumHandling.PreventSubsequent;
        return true;
    }

    public override bool OnHeldInteractCancel(float seconds, ItemSlot slot, EntityAgent byEntity, BlockSelection blockSelection, EntitySelection entitySelection, EnumItemUseCancelReason reason, ref EnumHandling handled)
    {
        StopAiming(byEntity);
        return true;
    }

    public override void OnHeldInteractStop(float seconds, ItemSlot slot, EntityAgent byEntity, BlockSelection blockSelection, EntitySelection entitySelection, ref EnumHandling handling)
    {
        if (!StopAiming(byEntity)) return;
        handling = EnumHandling.PreventSubsequent;
        if (seconds < AimSeconds || slot.Empty) return;
        byEntity.StartAnimation("throw");
        if (api is not ICoreServerAPI || PlayerNear(byEntity) is not { } companion) return;

        var stick = slot.TakeOut(1);
        slot.MarkDirty();
        var ahead = byEntity.Pos.AheadCopy(1);
        var direction = new Vec3d(ahead.X - byEntity.Pos.X, ahead.Y - byEntity.Pos.Y, ahead.Z - byEntity.Pos.Z);
        var from = byEntity.Pos.XYZ.Add(0, byEntity.LocalEyePos.Y - 0.2, 0).Add(direction.X * 0.4, direction.Y * 0.4, direction.Z * 0.4);
        if (byEntity.World.SpawnItemEntity(stick, from, direction.Mul(0.42).Add(0, 0.09, 0)) is not EntityItem flying) return;
        byEntity.World.PlaySoundAt(new AssetLocation("sounds/player/throw"), byEntity, null, true, 12);
        companion.Work.Play(flying);
    }

    private static bool StopAiming(EntityAgent person)
    {
        bool wasAiming = person.Attributes.GetInt("trksAimingStick") != 0;
        person.Attributes.SetInt("trksAimingStick", 0);
        if (wasAiming) person.StopAnimation("aim");
        return wasAiming;
    }

    public override WorldInteraction[] GetHeldInteractionHelp(ItemSlot slot, ref EnumHandling handling)
        => (api as ICoreClientAPI)?.World.Player?.Entity is { } person && PlayerNear(person) != null ? [new() { ActionLangCode = "trkscompanions:stick-help", MouseButton = EnumMouseButton.Right }] : [];
}
