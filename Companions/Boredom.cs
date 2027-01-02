using System;
using System.Collections.Generic;
using System.Linq;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.MathTools;

namespace TrksCompanions;

/// <summary>
/// A companion that has nothing to do gets bored. Then it plays pranks: it races around, digs holes that lead nowhere or runs away with
/// something its owner dropped. It also listens less and is bolder with food. Nothing of it does any damage. Only on the server.
/// </summary>
public class Boredom(CompanionBehavior companion, EntityAgent animal)
{
    /// <summary>It is bored below this activity.</summary>
    public const float BoredBelow = 25;

    /// <summary>How much more often a bored animal does not listen, and how much bolder it is with food.</summary>
    public const double Refuses = 0.15, Steals = 0.2;

    /// <summary>Points per hour in the game. Without anything to do it takes about a day until it is bored.</summary>
    private const double LosesPerHour = 4, GainsByWalking = 20, GainsByWorking = 40;

    private const int FirstPrankMs = 20000, PrankEveryMs = 60000, NoticeEveryMs = 600000;
    private const double PrankRadius = 8, LootRadius = 10, HideDistance = 12;

    private readonly IWorldAccessor world = animal.World;
    private long nextPrankMs, nextNoticeMs;

    // How many runs are left of a race.
    private int runs;

    private CompanionModule Module => companion.Module!;

    private CompanionData Data => companion.Data;

    public bool IsBored => Module.Config.Boredom && Data.IsTame && Data[Trait.Activity] < BoredBelow;

    /// <summary>It runs away with something, so it does not bring it to its owner now.</summary>
    public bool HidesSomething { get; private set; }

    /// <summary>Something nice happened.</summary>
    public void Enjoys(float points) => Data[Trait.Activity] += points;

    /// <summary>The next prank comes at once.</summary>
    public void ActSoon()
    {
        runs = 0;
        nextPrankMs = 1;
        nextNoticeMs = 0;
    }

    public void OnOrder()
    {
        runs = 0;
        HidesSomething = false; // What it has in its mouth it brings back now.
    }

    /// <param name="hours">Since the last time, already with the setting for the speed of needs.</param>
    public void Update(double hours, bool isOnTheMove)
    {
        if (!Module.Config.Boredom)
        {
            Data[Trait.Activity] = 100;
            return;
        }
        double change = companion.Work.IsActive ? GainsByWorking : isOnTheMove ? GainsByWalking : -LosesPerHour * companion.Character.Bores * Dullness;
        Data[Trait.Activity] += (float)(hours * change);
    }

    /// <summary>A guard has something to watch, and whoever roams finds something now and then. Company and a pen of its own help too.</summary>
    private double Dullness => (Data.Order is CompanionOrder.Guard or CompanionOrder.Roam ? 0.5 : 1) * (companion.Mates(12).Any() ? 0.7 : 1) * (companion.PenAround != null ? 0.5 : 1);

    // ---- Pranks ----

    /// <summary>A prank, or null if it is not in the mood. Guards take their job seriously.</summary>
    public Goal? NextGoal()
    {
        if (HidesSomething)
        {
            if (Data.Carried != null) return HideGoal();
            HidesSomething = false; // Its owner took it back.
        }
        if (!IsBored || Data.Order == CompanionOrder.Guard || !companion.Mind.MayLookAfterItself || companion.Mind.IsWaitingOutside)
        {
            runs = 0;
            return null;
        }
        if (runs > 0) return RaceGoal();
        if (nextPrankMs == 0) nextPrankMs = world.ElapsedMilliseconds + world.Rand.Next(FirstPrankMs);
        if (world.ElapsedMilliseconds < nextPrankMs) return null;
        nextPrankMs = world.ElapsedMilliseconds + PrankEveryMs + world.Rand.Next(PrankEveryMs);

        if (world.Rand.NextDouble() < 0.5 && Loot() is { } loot) return SnatchGoal(loot);
        if (world.Rand.NextDouble() < 0.5 && PlaceNearby(mustBeSoil: true) is { } soil) return DigGoal(soil);
        Tell();
        runs = 4;
        return RaceGoal();
    }

    private void Tell()
    {
        if (world.ElapsedMilliseconds < nextNoticeMs) return;
        nextNoticeMs = world.ElapsedMilliseconds + NoticeEveryMs;
        Module.Report(companion, "companion-notice-bored");
    }

    /// <summary>It races from one place to the next without any reason.</summary>
    private Goal? RaceGoal()
    {
        runs--;
        if (PlaceNearby(mustBeSoil: false) is not { } ground) return null;
        var place = Above(ground);
        return new Goal(() => place, 1.5) { Fast = true, StopIf = companion.Mind.OwnerLeaves };
    }

    /// <summary>It digs with a lot of dust and finds nothing. The ground stays as it is.</summary>
    private Goal DigGoal(BlockPos ground)
    {
        Tell();
        var place = Above(ground);
        return new Goal(() => place, 1.2)
        {
            Fast = true,
            Animation = companion.Species.EatAnimation,
            Seconds = 4,
            StopIf = companion.Mind.OwnerLeaves,
            EverySecond = () => CompanionWork.ShowDigging(world, ground)
        };
    }

    /// <summary>One piece of something that its owner dropped. Things of others, and what lies around after a death, are left alone.</summary>
    private EntityItem? Loot()
    {
        if (companion.Species.IsYoung || Data.Carried != null || companion.Mind.Owner is not { } owner || owner.Pos.DistanceTo(animal.Pos) > 20) return null;
        return world.GetNearestEntity(animal.Pos.XYZ, (float)LootRadius, 3, other => other is EntityItem { Alive: true, OnGround: true, Itemstack: { StackSize: > 0 } } item && item.ByPlayerUid == Data.OwnerUid) as EntityItem;
    }

    private Goal SnatchGoal(EntityItem loot) => new(() => loot.Alive ? loot.Pos.XYZ : null, 1.5)
    {
        Fast = true,
        Animation = companion.Species.EatAnimation,
        Seconds = 0.4,
        StopIf = companion.Mind.OwnerLeaves,
        Done = () =>
        {
            if (!loot.Alive || Data.Carried != null || loot.Itemstack is not { StackSize: > 0 } stack) return;
            var taken = stack.Clone();
            taken.StackSize = 1;
            stack.StackSize--;
            if (stack.StackSize <= 0) loot.Die(EnumDespawnReason.PickedUp);
            else loot.WatchedAttributes.MarkPathDirty("itemstack");
            Data.Carried = taken;
            HidesSomething = true;
            hidingPlace = null;
            Module.Report(companion, "companion-snatched", language => [CompanionWork.Name(taken, language)]);
        }
    };

    private Vec3d? hidingPlace;

    /// <summary>It lays its loot down some steps away. Whoever clicks it on the way gets the thing back.</summary>
    private Goal HideGoal()
    {
        hidingPlace ??= PlaceNearby(mustBeSoil: false, HideDistance) is { } ground ? Above(ground) : animal.Pos.XYZ;
        var place = hidingPlace;
        void LayDown()
        {
            HidesSomething = false;
            companion.DropCarried();
            Enjoys(10);
        }
        return new Goal(() => HidesSomething && Data.Carried != null ? place : null, 1.5) { Fast = true, Done = LayDown, Failed = LayDown };
    }

    private static Vec3d Above(BlockPos ground) => new(ground.X + 0.5, ground.InternalY + 1, ground.Z + 0.5);

    /// <summary>A piece of ground around it where it can stand, or null.</summary>
    /// <param name="distance">Exactly this far away, 0 for anywhere near.</param>
    private BlockPos? PlaceNearby(bool mustBeSoil, double distance = 0)
    {
        var blocks = world.BlockAccessor;
        for (int attempt = 0; attempt < 12; attempt++)
        {
            double angle = world.Rand.NextDouble() * Math.PI * 2, far = distance > 0 ? distance : 2 + world.Rand.NextDouble() * (PrankRadius - 2);
            var place = animal.Pos.XYZ.Add(Math.Cos(angle) * far, 0.1, Math.Sin(angle) * far).AsBlockPos;
            for (int step = 0; step < 3 && !IsSolid(place.DownCopy()); step++) place.Down();
            for (int step = 0; step < 3 && IsSolid(place); step++) place.Up();
            var ground = place.DownCopy();
            if (!IsSolid(ground) || blocks.GetBlock(place).GetCollisionBoxes(blocks, place) is { Length: > 0 } || blocks.GetBlock(place, BlockLayersAccess.Fluid).IsLiquid()) continue;
            if (!mustBeSoil || CompanionWork.IsSoil(blocks.GetBlock(ground))) return ground;
        }
        return null;
    }

    private bool IsSolid(BlockPos place) => world.BlockAccessor.GetBlock(place).SideSolid[BlockFacing.UP.Index];
}
