using System;
using System.Collections.Generic;
using System.Linq;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;
using Vintagestory.API.Util;
using Vintagestory.GameContent;

namespace TrksCompanions;

/// <summary>Decides what an animal wants to do right now. CompanionTasks.cs does it. Only runs on the server.</summary>
public class CompanionMind
{
    public const double FollowDistance = 4;

    private const int FleeMs = 8000;

    /// <summary>It helps its owner up to this distance from them.</summary>
    private const float FightRadius = 24;

    /// <summary>How near its sleeping place or its owner food has to be that it takes without being asked, and the hours until it does that again.</summary>
    private const double TheftArea = 16, HoursBetweenThefts = 8;
    private const int TheftRadius = 9;

    /// <summary>Between these two the companion jumps to its owner, because it will not find a way any more. Farther away it stays behind.</summary>
    private const double CatchUpFrom = 40, CatchUpTo = 100;

    private const double LureRadius = 9, BowlRadius = 24, WaterRadius = 10, BedRadius = 40;
    private const double AlertRadius = 14, HuntingDistance = 45, OrderedHuntingDistance = 150;

    /// <summary>Some tasks of the game fit for a companion too. All others, such as hunting players or fleeing from them, are blocked.</summary>
    private static readonly string[] HarmlessTasks = ["idle", "lookaround", "getoutofwater", "followleadholder"];

    private readonly CompanionBehavior companion;
    private readonly EntityAgent animal;
    private readonly IWorldAccessor world;
    private readonly Random random;

    // Searching for places costs time, so after a search without a result it waits a while.
    private readonly Dictionary<string, long> notBefore = new();
    private long nextStrollMs, nextWatchMs;
    private bool isHunting;
    private long preyRestsUntilMs;

    // Who hurt it last, for a while.
    private Entity? attacker;
    private long attackedMs = -FleeMs;

    // What it hunted for itself and wants to eat now, for a while.
    private Entity? prey;
    private long preyUntilMs;

    public CompanionMind(CompanionBehavior companion, EntityAgent animal)
    {
        this.companion = companion;
        this.animal = animal;
        world = animal.World;
        random = world.Rand;
    }

    /// <summary>What it fights or hunts. Null if there is nothing.</summary>
    public Entity? Target { get; private set; }

    /// <summary>It got a place to go to and is not there yet.</summary>
    public bool IsOnTheWay { get; set; }

    private bool isComingBack;

    public bool IsHunting => Target != null && isHunting;

    private CompanionData Data => companion.Data;

    private CompanionModule Module => companion.Module!;

    /// <summary>The owner, if they are in the game and alive.</summary>
    public EntityPlayer? Owner => companion.Owner is { Entity: { Alive: true } entity } && entity.Pos.Dimension == animal.Pos.Dimension ? entity : null;

    /// <summary>Not while it waits for its owner outside, see "At a trader".</summary>
    private bool IsFollowing => Data.Order == CompanionOrder.Follow && waitingAt == null;

    // ---- Where to go ----

    /// <summary>The most important thing first. Null if there is nothing to do, then the game plays its own small animations such as sitting and sniffing.</summary>
    public Goal? NextGoal()
    {
        if (!Module.IsOn || companion.IsRidden) return null;
        if (!Data.IsTame) return LureGoal();
        if (Data.IsBadlyHurt || Data.IsWaitingAsleep || companion.Gear.IsOpen) return null; // It holds still while its owner looks into the bag.
        if (FleeGoal() is { } flees) return flees;
        if (EnjoyGoal() is { } enjoys) return enjoys;
        if (ApproachGoal() is { } approaches) return approaches;
        if (companion.Leash.Middle != null)
        {
            return companion.Leash.Goal() ?? WithinLeash(DeliverGoal()) ?? WithinLeash(DrinkGoal()) ?? WithinLeash(EatGoal()) ?? WithinLeash(SleepGoal()) ?? WithinLeash(StrollGoal());
        }

        // While it works, only the work counts. A find in its mouth comes first.
        if (companion.Work.IsActive)
        {
            var work = companion.Work.NextGoal() ?? DeliverGoal();
            if (work != null || companion.Work.IsActive) return work;
        }
        return DeliverGoal() ?? PreyGoal() ?? FollowGoal() ?? BackToPostGoal() ?? DrinkGoal() ?? EatGoal() ?? TheftGoal() ?? SleepGoal() ?? companion.Boredom.NextGoal() ?? StrollGoal();
    }

    // ---- On the leash ----

    /// <summary>Only what it can reach without pulling the rope.</summary>
    private Goal? WithinLeash(Goal? goal) => goal?.Place() is { } place && IsInReach(place) ? goal : null;

    private bool IsInReach(Vec3d place) => companion.Leash.Middle is not { } middle || middle.DistanceTo(place) <= CompanionLeash.Radius;

    // ---- Being petted ----

    private long enjoysUntilMs;

    public void EnjoyFor(double seconds)
    {
        enjoysUntilMs = world.ElapsedMilliseconds + (long)(seconds * 1000);
        companion.StopWalking();
    }

    private Goal? EnjoyGoal()
    {
        double seconds = (enjoysUntilMs - world.ElapsedMilliseconds) / 1000.0;
        return seconds <= 0 || Target != null ? null : new Goal(() => animal.Pos.XYZ, 2) { Animation = companion.Species.PetAnimation, Seconds = seconds };
    }

    /// <summary>A wild animal comes for food that lies on the ground.</summary>
    private Goal? LureGoal()
    {
        if (companion.IsSated || FoodOnGround(LureRadius) is not { } food) return null;
        return new Goal(() => food.Alive ? food.Pos.XYZ : null, 1.4)
        {
            Animation = companion.Species.EatAnimation,
            Seconds = 1.5,
            Done = () => companion.EatFromGround(food)
        };
    }

    private Goal? FollowGoal()
    {
        if (!IsFollowing || Owner is not { } owner) return null;
        double distance = animal.Pos.DistanceTo(owner.Pos);
        double near = companion.Character.FollowDistance + PackSpacing;
        if (distance <= near + (IsOwnerResting(owner) ? 3 : 0) || distance > CatchUpTo) return null;
        if (distance > CatchUpFrom)
        {
            companion.JumpTo(owner.Pos.XYZ);
            return null;
        }
        if (IsBlocked(ToOwner)) return GoAsNearAsPossible();
        return new Goal(() => IsFollowing && owner.Alive ? owner.Pos.XYZ : null, near * 0.625)
        {
            Fast = distance > 7 + PackSpacing,
            Failed = () =>
            {
                if (animal.Pos.DistanceTo(owner.Pos) > 12 && owner.OnGround) companion.JumpTo(owner.Pos.XYZ);
                else OnNoWay(ToOwner, owner.Pos.XYZ); // Its owner is up a ladder, flies or closed a door.
            }
        };
    }

    /// <summary>In a pack the leader walks next to the owner and the others behind it, so they do not all push through the same door.</summary>
    private double PackSpacing => companion.Pack is { } pack ? Math.Min(pack.PlaceOf(companion) * 0.8, 5) : 0;

    /// <summary>Brings its owner what it has in its mouth.</summary>
    public Goal? DeliverGoal()
    {
        if (Data.Carried == null || waitingAt != null || companion.Boredom.HidesSomething || Owner is not { } owner || animal.Pos.DistanceTo(owner.Pos) > (companion.Has(PerkId.FaithfulCollector) ? CatchUpTo : CompanionModule.HearingDistance)) return null;
        return new Goal(() => owner.Alive ? owner.Pos.XYZ : null, 2.5) 
        {
            Fast = true,
            Done = () => Module.HandOver(companion),
            Failed = () =>
            {
                // Its owner stands on a roof or a ledge. Otherwise it would wait below for good and take no new work.
                if (animal.Pos.DistanceTo(owner.Pos) < 10) Module.HandOver(companion);
                else if (owner.OnGround) companion.JumpTo(owner.Pos.XYZ);
            }
        };
    }

    /// <summary>Guards and waiting animals return when something led them away, and animals sent home walk there.</summary>
    private Goal? BackToPostGoal()
    {
        if (IsFollowing || Place() is not { } post) return null;
        double distance = animal.Pos.DistanceTo(post);
        if (distance <= (IsOnTheWay ? waitingAt != null ? 1.2 : 2.5 : isComingBack ? StrollRadius * 0.6 : StrollRadius + 4))
        {
            IsOnTheWay = isComingBack = false;
            if (blockedWay == ToPost) blockedWay = null;
            return null;
        }
        if (IsBlocked(ToPost) && blockedGoal.SquareDistanceTo(post) < 4) return GoAsNearAsPossible();

        // Once it turned around it goes well inside, even if something interrupts it.
        isComingBack = true;

        // Far ways are too long to search. It walks out of sight and arrives a little later.
        if (distance > CatchUpFrom)
        {
            if (Data.Order == CompanionOrder.Home) companion.ArriveHomeSoon();
            Vec3d direction = post.SubCopy(animal.Pos.XYZ).Normalize();
            var step = animal.Pos.XYZ.Add(direction.X * 20, 0, direction.Z * 20);
            step.Y = world.BlockAccessor.GetRainMapHeightAt((int)step.X, (int)step.Z) + 1;
            return new Goal(() => step, 3) { Fast = true, Failed = () => OnNoWay(ToPost, post) };
        }
        return new Goal(() => IsFollowing ? null : post, waitingAt != null ? 1 : 2) { Fast = true, Failed = () =>
        {
            // Nobody sent it there, so it stays where it is for a while.
            if (Data.Order == CompanionOrder.Roam && cameAlong)
            {
                IsOnTheWay = false;
                Data.Post = animal.Pos.AsBlockPos;
                Wait("nearer", 30);
                return;
            }
            bool isNew = blockedWay != ToPost;
            OnNoWay(ToPost, post);
            if (isNew && blockedWay == ToPost && IsOnTheWay && waitingAt == null) Module.Report(companion, "companion-notice-noway");
        } };
    }

    // ---- No way ----

    private const string ToOwner = "owner", ToPost = "post", ToPrey = "prey";

    private const int TryAgainSoonMs = 1000, TryAgainMs = 5000, TryAgainLaterMs = 20000, TriesInShortTime = 24;

    // Where it cannot get to at the moment, for example because a door is closed, and the nearest place it can reach.
    private string? blockedWay;
    private Vec3d blockedGoal = new();
    private Vec3d? nearestPlace;
    private long blockedUntilMs;
    private int triesInVain;

    /// <summary>After an order everything is tried anew.</summary>
    public void ForgetNoWay() => blockedWay = null;

    /// <summary>It just found no way there. Searching costs much time, so it waits a little before it tries again.</summary>
    private bool IsBlocked(string way) => blockedWay == way && world.ElapsedMilliseconds < blockedUntilMs;

    private void OnNoWay(string way, Vec3d goal)
    {
        if (blockedWay != way || blockedGoal.SquareDistanceTo(goal) > 9) triesInVain = 0;
        blockedWay = way;
        blockedGoal = goal.Clone();

        // While its owner walks on it simply tries again. The search is only worth its time for a goal that stays where it is, and for one animal after the other.
        var pens = Pens.Of(world.Api);
        if (way == ToPrey || (way == ToOwner && Owner is EntityAgent { Controls.TriesToMove: true }) || !pens.HasTime)
        {
            nearestPlace = null;
            blockedUntilMs = world.ElapsedMilliseconds + (way == ToPrey ? TryAgainMs : TryAgainSoonMs);
            return;
        }
        nearestPlace = pens.NearestTo(animal.Pos.XYZ, goal);
        if (nearestPlace?.DistanceTo(goal) < 1.5)
        {
            // There is a way, it is only too long to search or too narrow: wolves are a little too wide for an open door.
            companion.JumpTo(nearestPlace);
            blockedWay = null;
            return;
        }
        blockedUntilMs = world.ElapsedMilliseconds + (++triesInVain <= TriesInShortTime ? TryAgainMs : TryAgainLaterMs);
    }

    /// <summary>In front of the closed door, below the roof or wherever else it does not get on.</summary>
    private Goal? GoAsNearAsPossible()
        => nearestPlace is not { } place || animal.Pos.DistanceTo(place) < 2.5 ? null : new Goal(() => place, 2.3) { Fast = true, Failed = () => nearestPlace = null };

    private Goal? DrinkGoal()
    {
        if (Data[Trait.Water] > 60 || !MayLookAfterItself || !IsTimeFor("water")) return null;
        var bowl = companion.NearestBowl(BowlRadius, bowl => bowl.HasWater);
        var (water, bucket) = bowl != null ? (null, null) : OpenWater();
        Vec3d? place = bowl?.Position ?? water;
        if (place == null)
        {
            Wait("water", 20);
            return null;
        }
        return new Goal(() => place, bowl == null ? 2.3 : 1.7)
        {
            Animation = companion.Species.EatAnimation,
            Seconds = 2.5,
            StopIf = OwnerLeaves,
            Done = () =>
            {
                if (bucket != null) companion.DrinkFromBucket(bucket);
                else companion.Drink(bowl);
            },
            Failed = () => Wait("water", 60)
        };
    }

    private Goal? EatGoal()
    {
        if (Data[Trait.Food] > 60 || !MayLookAfterItself || !IsTimeFor("food")) return null;
        if (FoodOnGround(12) is { } food)
        {
            return new Goal(() => food.Alive ? food.Pos.XYZ : null, 1.4)
            {
                Animation = companion.Species.EatAnimation,
                Seconds = 1.5,
                StopIf = OwnerLeaves,
                Done = () => companion.EatFromGround(food),
                Failed = () => Wait("food", 60)
            };
        }
        if (companion.NearestBowl(BowlRadius, bowl => bowl.FoodFor(companion.Species) != null) is not { } bowl)
        {
            Wait("food", 20);
            return ForageGoal();
        }
        return new Goal(() => bowl.Position, 1.7)
        {
            Animation = companion.Species.EatAnimation,
            Seconds = 2.5,
            StopIf = OwnerLeaves,
            Done = () => companion.EatFrom(bowl),
            Failed = () => Wait("food", 60)
        };
    }

    /// <summary>Plant eaters graze, and a hungry raccoon digs for worms by itself if there is nothing else.</summary>
    private Goal? ForageGoal()
    {
        if (companion.Species.Grazes && Data.Order != CompanionOrder.Guard && GrazeGoal() is { } grazes) return grazes;
        if (!Module.Config.HuntAlone || companion.Species.IsYoung || Data[Trait.Food] > 50 || Data.Order == CompanionOrder.Guard || !companion.Species.Seeks.Contains(FindKind.Worms)) return null;
        if (companion.Senses.WormsToEat(ForageRadius) is not { } worms) return null;
        return new Goal(() => worms.Place, 1.5)
        {
            Animation = companion.Species.EatAnimation,
            Seconds = 4,
            StopIf = OwnerLeaves,
            Done = () =>
            {
                if (companion.Senses.Take(worms, 3) is { } found) companion.EatFind(found);
            },
            Failed = () => Wait("food", 60)
        };
    }

    private const int ForageRadius = 12, GrazeRadius = 8;

    private Goal? GrazeGoal()
    {
        if (companion.Senses.GrassToEat(GrazeRadius, grass => MayUse(grass) && IsInReach(Middle(grass)!)) is not { } grass) return null;
        return new Goal(() => Middle(grass), 1.3 + companion.entity.CollisionBox.XSize / 2)
        {
            Animation = companion.Species.EatAnimation,
            Seconds = 3,
            StopIf = OwnerLeaves,
            Done = () =>
            {
                companion.Graze(grass);
                Wait("food", 3); // The next tuft is not far.
            },
            Failed = () => Wait("food", 60)
        };
    }

    /// <summary>Sleeps when it is tired, at night also earlier. Guards only sleep when they cannot go on.</summary>
    private Goal? SleepGoal()
    {
        float hour = world.Calendar.HourOfDay / world.Calendar.HoursPerDay * 24;
        bool isNight = hour is < 5 or > 21;
        float tiredBelow = Data.Order == CompanionOrder.Guard || IsFollowing ? 10 : isNight ? 85 : 25;
        var pack = companion.Pack;
        if (pack?.Guard == companion && !IsFollowing) tiredBelow = Math.Min(tiredBelow, 25); // It keeps watch while the others sleep.
        if (Data[Trait.Energy] >= tiredBelow || !MayLookAfterItself) return null;

        Vec3d here = animal.Pos.XYZ;
        Vec3d place = companion.BedPlace is { } bed && bed.DistanceTo(here) < BedRadius && !IsFollowing && IsTimeFor("bed") && IsInReach(bed) ? bed : IsTimeFor("bed") && pack != null && BesideLeader(pack) is { } beside ? beside : here;
        return new Goal(() => place, 1)
        {
            Animation = companion.Species.SleepAnimation,
            Seconds = 5,
            StayWhile = () => Data[Trait.Energy] < 95,
            StopIf = OwnerLeaves,
            Failed = () => Wait("bed", 120)
        };
    }

    /// <summary>Without a bed a pack sleeps close together. Each one has its own side.</summary>
    private Vec3d? BesideLeader(Pack pack)
    {
        if (pack.Leader == companion || companion.Leash.Middle != null || pack.Leader.entity is not { } leader || leader.Pos.DistanceTo(animal.Pos) is < 4 or > 20) return null;
        double angle = pack.PlaceOf(companion) * 2.4, distance = 1.5 + animal.CollisionBox.XSize;
        var place = leader.Pos.XYZ.Add(Math.Cos(angle) * distance, 0, Math.Sin(angle) * distance);
        return IsFreeGround(place.AsBlockPos) ? place : null;
    }

    /// <summary>Animals are never quite still: they walk around a little, and companions visit each other.</summary>
    private Goal? StrollGoal()
    {
        if (world.ElapsedMilliseconds < nextStrollMs || Place() is not { } middle || IsBlocked(ToPost)) return null;
        bool isFree = Data.Order is CompanionOrder.Roam or CompanionOrder.Home && companion.Leash.Middle == null;
        nextStrollMs = world.ElapsedMilliseconds + (isFree ? 2000 + random.Next(6000) : 4000 + random.Next(9000));
        if (IsFollowing && companion.Leash.Middle == null && (Owner == null || !IsOwnerResting(Owner))) return null;

        if (companion.Mates(12).FirstOrDefault(other => other.entity.Pos.DistanceTo(animal.Pos) > 3) is { } mate && random.NextDouble() < 0.2 + Data[Trait.Social] / 200 + companion.Character.Visits)
        {
            return new Goal(() => mate.entity.Alive ? mate.entity.Pos.XYZ : null, 1.8) { Animation = "sit", Seconds = 4, StopIf = OwnerLeaves, Done = () => companion.Visit(mate) };
        }

        // In a pen it walks around in there and does not try to get through the fence.
        if (isFree && companion.PenAround is { } pen)
        {
            var spot = pen.Places[random.Next(pen.Places.Count)];
            return new Goal(() => spot, 0.8) { Fast = random.NextDouble() < 0.2 };
        }

        double angle = random.NextDouble() * Math.PI * 2, distance = Math.Sqrt(random.NextDouble()) * StrollRadius;
        if (distance < 1) distance = 1;
        var place = middle.AddCopy(Math.Cos(angle) * distance, 0, Math.Sin(angle) * distance);

        // On the ground there, but not down a cliff.
        var ground = place.AsBlockPos;
        for (int step = 0; step < 4 && !IsSolid(ground.DownCopy()); step++) ground.Down();
        for (int step = 0; step < 4 && IsSolid(ground); step++) ground.Up();
        if (!IsSolid(ground.DownCopy()) || world.BlockAccessor.GetBlock(ground, BlockLayersAccess.Fluid).IsLiquid()) return null;
        if (waitingAt != null && Module.TraderAt(ground) != null) return null;
        return new Goal(() => new Vec3d(ground.X + 0.5, ground.InternalY, ground.Z + 0.5), 0.8) { Fast = isFree && random.NextDouble() < 0.2, StopIf = OwnerLeaves };
    }

    /// <summary>How far it strolls from the middle of its area.</summary>
    public double StrollRadius => companion.Leash.Middle != null || waitingAt != null ? 2.5 : Data.Order switch
    {
        CompanionOrder.Follow => 5,
        CompanionOrder.Stay => 2.5,
        CompanionOrder.Guard => companion.GuardRadius * 0.6,
        CompanionOrder.Roam => 16 * companion.Character.StrollRadius,
        _ => 12 * companion.Character.StrollRadius
    };

    /// <summary>The middle of the area it lives in at the moment.</summary>
    public Vec3d? Place() => companion.Leash.Middle ?? waitingAt ?? Data.Order switch
    {
        CompanionOrder.Follow => Owner is { } owner && owner.Pos.DistanceTo(animal.Pos) < CatchUpTo ? owner.Pos.XYZ : null,
        CompanionOrder.Home => companion.BedPlace ?? Middle(Data.Post),
        _ => Middle(Data.Post)
    };

    // ---- At a trader ----

    private const int FarthestWayOut = 48;

    // Where it waits, and where it last was outside. Null while nobody is at a trader.
    private Vec3d? waitingAt, lastOutside;

    /// <summary>It still has the order to follow, but its owner is at a trader and it waits outside.</summary>
    public bool IsWaitingOutside => waitingAt != null;

    /// <summary>Once per second. Animals have no business at a trader, and they would get lost on stairs and in cellars there.</summary>
    private void WatchForTraders()
    {
        bool mayWait = Module.IsOn && Module.Config.WaitAtTraders && Data.IsTame && Data.Order == CompanionOrder.Follow && companion.Leash.Middle == null && !companion.IsJumping;
        if (!mayWait || Owner is not { } owner || Module.TraderAt(owner.Pos.AsBlockPos) == null)
        {
            if (waitingAt != null) companion.StopWalking();
            waitingAt = null;
            bool isOutside = mayWait && Module.TraderAt(animal.Pos.AsBlockPos) == null;
            if (isOutside && animal.OnGround) lastOutside = animal.Pos.XYZ;
            return;
        }
        if (waitingAt != null) return;

        // It was at the heels of its owner, so it may be a few steps inside already.
        waitingAt = Module.TraderAt(animal.Pos.AsBlockPos) == null ? animal.Pos.XYZ
            : lastOutside != null && lastOutside.DistanceTo(animal.Pos.XYZ) < FarthestWayOut ? lastOutside : WayOut() ?? animal.Pos.XYZ;
        IsOnTheWay = true;
        companion.StopWalking();
        Module.TellWaitsOutside(companion);
    }

    /// <summary>The nearest free ground that does not belong to the trader.</summary>
    private Vec3d? WayOut()
    {
        for (int distance = 3; distance <= FarthestWayOut; distance += 3)
        {
            for (int direction = 0; direction < 8; direction++)
            {
                double angle = direction * Math.PI / 4;
                var place = animal.Pos.XYZ.Add(Math.Cos(angle) * distance, 0, Math.Sin(angle) * distance).AsBlockPos;
                if (world.BlockAccessor.GetChunkAtBlockPos(place) == null) continue;
                place.Y = world.BlockAccessor.GetRainMapHeightAt(place.X, place.Z) + 1; // Out of a cellar it is best to go up.
                if (IsFreeGround(place) && Module.TraderAt(place) == null) return Middle(place);
            }
        }
        return null;
    }

    // ---- Roaming, but not out of sight ----

    /// <summary>Who does not trust anybody yet has no reason to come along.</summary>
    private const float TrustToComeAlong = 20;

    // It moved its area by itself, nobody sent it there.
    private bool cameAlong;

    /// <summary>How far its owner may be from the middle of its area until it moves the area. 42 blocks with little trust, 20 with full trust, less if it is loyal or has a perk for it, more if it likes to be alone.</summary>
    public double ComfortableDistance
        => Math.Max(10, (45 - 0.25 * Data[Trait.Trust]) * (0.5 + 0.5 * companion.Character.FollowDistance / FollowDistance) * (companion.Has(PerkId.ProtectiveBond) || companion.Has(PerkId.FaithfulCollector) ? 0.75 : 1));

    /// <summary>It notices up to this distance where its owner went: 60 blocks, 100 with the best nose, and 20 more for a predator. Beyond it stays where it is.</summary>
    public double NoticesOwnerWithin => 60 + 0.4 * Data[Trait.Sense] + (companion.Has(PerkId.PredatorsScent) ? 20 : 0);

    /// <summary>Once per second: an animal that roams freely moves its area along with its owner.</summary>
    private void ComeNearer()
    {
        if (!Module.Config.RoamAlong || Data.Order != CompanionOrder.Roam || companion.Leash.Middle != null || companion.Work.IsActive || Target != null || Data[Trait.Trust] < TrustToComeAlong || !IsTimeFor("nearer")) return;
        if (Owner is not { } owner || owner.Controls.IsFlying || Middle(Data.Post) is not { } middle) return;
        double distance = owner.Pos.DistanceTo(middle), comfortable = ComfortableDistance;
        if (distance <= comfortable || animal.Pos.DistanceTo(owner.Pos) > NoticesOwnerWithin || Module.TraderAt(owner.Pos.AsBlockPos) != null) return;

        // Half of that distance away, on this side. In a cave or a house there may be no ground, then where its owner stands. In the air or in a boat it waits for the next second.
        var place = owner.Pos.XYZ.Add(middle.SubCopy(owner.Pos.XYZ).Normalize() * (comfortable / 2)).AsBlockPos;
        place.Y = owner.Pos.AsBlockPos.Y;
        for (int step = 0; step < 6 && !IsSolid(place.DownCopy()); step++) place.Down();
        for (int step = 0; step < 6 && IsSolid(place); step++) place.Up();
        if (!IsFreeGround(place)) place = owner.Pos.AsBlockPos;
        if (!IsFreeGround(place)) return;
        Wait("nearer", 8);
        Data.Post = place;
        cameAlong = true;
    }

    /// <summary>Its owner said something new.</summary>
    public void OnOrder()
    {
        waitingAt = null;
        cameAlong = false;
    }

    private static Vec3d? Middle(BlockPos? place) => place == null ? null : new Vec3d(place.X + 0.5, place.InternalY, place.Z + 0.5);

    private bool IsOwnerResting(EntityPlayer owner) => !owner.Controls.TriesToMove && !owner.Controls.IsFlying;

    /// <summary>Eating, drinking and sleeping wait while the owner is on the move.</summary>
    public bool MayLookAfterItself => !IsFollowing || companion.Leash.IsTied || Owner is not { } owner || IsOwnerResting(owner);

    public bool OwnerLeaves() => IsFollowing && !companion.Leash.IsTied && Owner is { } owner && animal.Pos.DistanceTo(owner.Pos) > 10;

    private bool IsFreeGround(BlockPos place) => IsSolid(place.DownCopy()) && !IsSolid(place) && !world.BlockAccessor.GetBlock(place, BlockLayersAccess.Fluid).IsLiquid();

    private bool IsSolid(BlockPos place) => world.BlockAccessor.GetBlock(place).SideSolid[BlockFacing.UP.Index];

    private bool IsTimeFor(string search) => world.ElapsedMilliseconds >= notBefore.GetValueOrDefault(search);

    private void Wait(string search, int seconds) => notBefore[search] = world.ElapsedMilliseconds + seconds * 1000;

    private EntityItem? FoodOnGround(double radius)
        => world.GetNearestEntity(animal.Pos.XYZ, (float)radius, 4, other => other is EntityItem { Alive: true } item && companion.Species.Eats(item.Itemstack)) as EntityItem;

    /// <summary>The nearest water, in the world or in a bucket that stands around. The place of the bucket comes second.</summary>
    private (Vec3d? Place, BlockPos? Bucket) OpenWater()
    {
        BlockPos? bucket = null;
        var here = animal.Pos.AsBlockPos;
        Vec3d? nearest = null;
        double best = double.MaxValue;
        int radius = (int)WaterRadius;
        world.BlockAccessor.WalkBlocks(here.AddCopy(-radius, -3, -radius), here.AddCopy(radius, 2, radius), (block, x, y, z) =>
        {
            bool isBucket = block is BlockBucket;
            if (!isBucket && !DrinkingWater.Is(block)) return;
            double distance = here.DistanceSqTo(x, y, z);
            if (distance >= best || (isBucket && !IsGoodBucket(new BlockPos(x, y, z, here.dimension)))) return;
            best = distance;
            bucket = isBucket ? new BlockPos(x, y, z, here.dimension) : null;
            nearest = new Vec3d(x + 0.5, isBucket ? y : y + 1, z + 0.5);
        }, centerOrder: false);
        return (nearest, bucket);
    }

    private bool IsGoodBucket(BlockPos place)
        => world.BlockAccessor.GetBlock(place) is BlockLiquidContainerBase bucket && bucket.GetContent(place) is { } content && DrinkingWater.IsWater(content) && DrinkingWater.IsGood(content.Collectible.Code) && MayUse(place);

    /// <summary>Claims count for an animal as for its owner.</summary>
    private bool MayUse(BlockPos place) => world.PlayerByUid(Data.OwnerUid) is { } owner && world.Claims.TestAccess(owner, place, EnumBlockAccessFlags.Use) == EnumWorldAccessResponse.Granted;

    // ---- Its own prey ----

    /// <summary>It killed something because it was hungry.</summary>
    public void GoEat(Entity killed)
    {
        prey = killed;
        preyUntilMs = world.ElapsedMilliseconds + 60000;
    }

    /// <summary>Everybody can see how it eats what it hunted.</summary>
    private Goal? PreyGoal()
    {
        if (prey is not { } meal) return null;
        bool isThere() => world.GetEntityById(meal.EntityId) != null && meal.GetBehavior<EntityBehaviorHarvestable>()?.IsHarvested != true;
        // A hunt often ends far away from the owner. It may stay there as long as its owner does not walk on.
        bool isCalled() => Target != null || (!MayLookAfterItself && OwnerLeaves());
        if (world.ElapsedMilliseconds > preyUntilMs || !isThere() || isCalled())
        {
            prey = null;
            return null;
        }
        return new Goal(() => isThere() ? meal.Pos.XYZ : null, 1.5)
        {
            Animation = companion.Species.EatAnimation,
            Seconds = 7,
            EverySecond = () =>
            {
                // One bite is a short animation, a whole hare takes several.
                companion.PlayEat(PreyCrumbs);
                if (companion.Species.EatAnimation is { Length: > 0 } bite && !animal.AnimManager.IsAnimationActive(bite)) animal.AnimManager.StartAnimation(bite);
            },
            StopIf = isCalled,
            Done = () =>
            {
                prey = null;
                companion.EatPrey(meal);
            },
            Failed = () => prey = null
        };
    }

    private ItemStack? PreyCrumbs => world.GetItem(new AssetLocation("game:bushmeat-raw")) is { } meat ? new ItemStack(meat) : null;

    // ---- Food that is not meant for it ----

    /// <summary>A hungry animal without manners helps itself to food that lies open, one piece at a time. Chests and everything closed are safe.</summary>
    private Goal? TheftGoal()
    {
        double boldness = companion.Character.Steals + (companion.Boredom.IsBored ? Boredom.Steals : 0);
        if (!Module.Config.StealFood || companion.Species.IsYoung || (!companion.Species.Steals && boldness <= 0) || Data.Order == CompanionOrder.Guard || !MayLookAfterItself) return null;
        if (Data[Trait.Food] > (boldness > 0 ? 80 : 45) || world.Calendar.TotalHours - Data.LastTheft < HoursBetweenThefts || !IsTimeFor("theft")) return null;
        Wait("theft", 60);
        Vec3d here = animal.Pos.XYZ;
        bool isAtHome = companion.BedPlace is { } bed && bed.DistanceTo(here) < TheftArea, isWithOwner = Owner is { } owner && owner.Pos.DistanceTo(animal.Pos) < TheftArea;
        if (!isAtHome && !isWithOwner) return null;

        // An animal that listens and trusts its owner leaves things alone.
        double manners = (Data[Trait.Obedience] + Data[Trait.Trust]) / 200;
        if (random.NextDouble() > 0.9 - manners + boldness) return null;
        if (OpenFood() is not { } food) return null;
        return new Goal(() => food.Slot.Empty ? null : food.Place, 1.2)
        {
            Animation = companion.Species.EatAnimation,
            Seconds = 1.5,
            StopIf = OwnerLeaves,
            Done = () => companion.Steal(food.Slot, food.Holder)
        };
    }

    /// <summary>The nearest shelf or pile on the ground with something it likes, and where to stand for it.</summary>
    private (ItemSlot Slot, BlockEntity Holder, Vec3d Place)? OpenFood()
    {
        var here = animal.Pos.AsBlockPos;
        var found = new List<BlockEntity>();
        world.BlockAccessor.WalkBlocks(here.AddCopy(-TheftRadius, -2, -TheftRadius), here.AddCopy(TheftRadius, 3, TheftRadius), (block, x, y, z) =>
        {
            if (block.EntityClass != null && world.BlockAccessor.GetBlockEntity(new BlockPos(x, y, z, here.dimension)) is { } holder and (BlockEntityGroundStorage or BlockEntityShelf)) found.Add(holder);
        });
        foreach (var holder in found.OrderBy(one => one.Pos.DistanceTo(here)))
        {
            var inventory = holder is BlockEntityGroundStorage pile ? pile.Inventory : holder.GetBehavior<BEBehaviorDisplay>()?.Inventory;
            var slot = inventory?.FirstOrDefault(one => one is { Empty: false } && one.Itemstack!.Collectible is not BlockContainer && companion.Species.Eats(one.Itemstack));
            if (slot != null && MayUse(holder.Pos) && PlaceBeside(holder.Pos) is { } place) return (slot, holder, place);
        }
        return null;
    }

    /// <summary>Free ground next to a block, at most two blocks below it.</summary>
    private Vec3d? PlaceBeside(BlockPos block)
    {
        Vec3d? best = null;
        foreach (var side in BlockFacing.HORIZONTALS)
        {
            var place = block.AddCopy(side);
            if (IsSolid(place)) continue;
            for (int step = 0; step < 2 && !IsSolid(place.DownCopy()); step++) place.Down();
            if (!IsSolid(place.DownCopy()) || IsSolid(place)) continue;
            var middle = Middle(place)!;
            if (IsInReach(middle) && (best == null || middle.SquareDistanceTo(animal.Pos) < best.SquareDistanceTo(animal.Pos))) best = middle;
        }
        return best;
    }

    // ---- What to fight ----

    /// <summary>Once per second.</summary>
    public void LookAround()
    {
        if (!Module.IsOn || !Data.IsTame || Data.IsBadlyHurt || Data.IsWaitingAsleep || companion.IsRidden)
        {
            Target = null;
            waitingAt = null;
            return;
        }
        WatchForTraders();
        ComeNearer();

        bool isStrongEnough = companion.Species.Damage > 0 && companion.HealthShare > GivesUpBelow && Data[Trait.Energy] > 5;
        if (Target != null && (!Target.Alive || !isStrongEnough || IsTooFar(Target))) Target = null;
        if (Target != null && !isHunting && !(companion.Has(PerkId.ProtectiveBond) && !ProtectsOwner)) return;

        if (NearestThreat() is { } threat)
        {
            Module.WarnAbout(companion, threat);
            threatMs = world.ElapsedMilliseconds;
            if (isStrongEnough && IsInReach(threat.Pos.XYZ))
            {
                Target = threat;
                isHunting = false;
            }
            return;
        }
        if (Target != null)
        {
            if (isHunting && !IsStuck(Target)) TirePrey(Target);
        }
        else if (isStrongEnough && !companion.Work.IsActive && companion.Leash.Middle == null && !HuntAlong()) LookForPrey();
        KeepWatch();
    }

    /// <summary>Below this share of its health it stops fighting.</summary>
    private double GivesUpBelow => companion.Character.GivesUpBelow + (companion.Has(PerkId.SelfPreservation) ? 0.2 : 0);

    /// <summary>It fights something that is after its owner right now.</summary>
    public bool ProtectsOwner => Target != null && !isHunting && Owner is { } owner && IsAfter(Target, owner);

    /// <summary>With the perk PackCoordination it joins another companion of its owner that hunts on order. In a pack all predators of one family do.</summary>
    private bool HuntAlong()
    {
        if (Data.Order is CompanionOrder.Guard or CompanionOrder.Stay) return false;
        var pack = companion.Has(PerkId.PackCoordination) ? null : companion.Species.CanHunt ? companion.Pack : null;
        if (pack == null && !companion.Has(PerkId.PackCoordination)) return false;
        if (companion.Mates(24).Where(mate => pack == null || mate.Species.Family == companion.Species.Family).FirstOrDefault(mate => mate.Work is { Kind: WorkKind.Hunt, Prey.Alive: true }) is not { } hunter) return false;
        HuntDown(hunter.Work.Prey!);
        return true;
    }

    /// <summary>With the perk GuardiansVigil it tells its owner about dangerous animals before they attack. In a pack the one on watch does that too.</summary>
    private void KeepWatch()
    {
        if ((!companion.Has(PerkId.GuardiansVigil) && companion.Pack?.Guard != companion) || world.ElapsedMilliseconds < nextWatchMs || Owner is not { } owner || owner.Pos.DistanceTo(animal.Pos) > 30) return;
        nextWatchMs = world.ElapsedMilliseconds + 5000;
        const float radius = 28;
        if (world.GetNearestEntity(animal.Pos.XYZ, radius, 10, other => other is EntityAgent { Alive: true } && IsHostileKind(other) && other.GetBehavior<CompanionBehavior>()?.Data.IsTame != true) is { } danger) Module.WarnEarly(companion, danger);
    }

    /// <summary>With the perk SelfPreservation it runs to its owner when it gets hurt badly, or away. In a pack, young and harmless animals run to the strongest one.</summary>
    private Goal? FleeGoal()
    {
        if (HideGoal() is { } hides) return hides;
        if (!companion.Has(PerkId.SelfPreservation) || attacker is not { Alive: true } enemy || world.ElapsedMilliseconds - attackedMs > FleeMs || companion.HealthShare > GivesUpBelow || companion.Leash.Middle != null) return null;
        bool runsToOwner = Owner is { } owner && owner.Pos.DistanceTo(animal.Pos) is > 3 and < CatchUpFrom;
        Vec3d away = animal.Pos.XYZ.SubCopy(enemy.Pos.XYZ);
        away.Y = 0;
        var place = animal.Pos.XYZ.Add(away.Normalize() * 10);
        return new Goal(() => runsToOwner ? Owner?.Pos.XYZ : place, 2) { Fast = true };
    }

    private Goal? HideGoal()
    {
        if (companion.Species.Damage > 0 || companion.Leash.Middle != null || companion.Pack is not { } pack || threatMs == 0 || world.ElapsedMilliseconds - threatMs > FleeMs) return null;
        if (pack.Members.Where(mate => mate.Species.Damage > 0).MaxBy(mate => mate.BiteDamage) is not { } strongest || strongest.entity.Pos.DistanceTo(animal.Pos) is < 3 or > CatchUpFrom) return null;
        return new Goal(() => strongest.entity.Alive ? strongest.entity.Pos.XYZ : null, 2) { Fast = true };
    }

    // When it last noticed a danger.
    private long threatMs;

    public void HurtBy(Entity? other)
    {
        if (other == null || other == animal) return;
        attacker = other;
        attackedMs = world.ElapsedMilliseconds;
    }

    public void Forget() => Target = null;

    private bool IsTooFar(Entity other)
    {
        if (companion.Leash.Middle != null) return !IsInReach(other.Pos.XYZ);
        Vec3d middle = (IsFollowing ? Owner?.Pos.XYZ : waitingAt ?? Middle(Data.Post)) ?? animal.Pos.XYZ;
        double allowed = Data.Order == CompanionOrder.Guard ? companion.GuardRadius : AlertRadius;
        return other.Pos.DistanceTo(middle) > (isHunting ? companion.Work.Kind == WorkKind.Hunt ? OrderedHuntingDistance : HuntingDistance : Math.Max(FightRadius + 6, allowed + 12 + companion.Character.AlertRadius)) && !(companion.Has(PerkId.ProtectiveBond) && ProtectsOwner) && !IsOnGuardedClaim(other);
    }

    private Entity? NearestThreat()
    {
        bool isGuard = Data.Order == CompanionOrder.Guard;
        Vec3d middle = (isGuard ? Middle(Data.Post) : IsFollowing ? Owner?.Pos.XYZ : null) ?? animal.Pos.XYZ;
        double alert = (isGuard ? companion.GuardRadius : AlertRadius) + companion.Character.AlertRadius;
        float radius = (float)(isGuard ? Math.Max(alert, companion.GuardedClaim != null ? CompanionBehavior.MaxClaimDistance : 0) : alert);

        // With the perk ProtectiveBond its owner comes first, even if it was not following.
        if (companion.Has(PerkId.ProtectiveBond) && Data.Order is not (CompanionOrder.Guard or CompanionOrder.Stay) && Owner is { } friend && friend.Pos.DistanceTo(animal.Pos) < 32
            && world.GetNearestEntity(friend.Pos.XYZ, 20, 10, other => other is EntityAgent { Alive: true } and not EntityPlayer && other.GetBehavior<CompanionBehavior>()?.Data.IsTame != true && IsAfter(other, friend)) is { } enemy) return enemy;

        // What its owner hits is often farther away, because of a bow or because it runs.
        if (IsFollowing && world.GetNearestEntity(middle, FightRadius, FightRadius, other => other is EntityAgent { Alive: true } and not EntityPlayer && Module.IsFightOf(Data.OwnerUid, other) && IsThreat(other)) is { } fought) return fought;

        return world.GetEntitiesAround(middle, radius, radius, other => other is EntityAgent { Alive: true } and not EntityPlayer && other != animal && IsThreat(other))
            .Where(other => !isGuard || other.Pos.DistanceTo(middle) <= alert || IsOnGuardedClaim(other))
            .MinBy(other => other.Pos.SquareDistanceTo(animal.Pos));
    }

    private bool IsThreat(Entity other)
    {
        if (other.GetBehavior<CompanionBehavior>()?.Data.IsTame == true) return false;
        if (other == attacker && world.ElapsedMilliseconds - attackedMs < 15000) return true;
        if (Owner is { } owner && (IsAfter(other, owner) || (IsFollowing && Module.IsFightOf(Data.OwnerUid, other)))) return true;
        if (companion.Has(PerkId.PackCoordination) && companion.Mates(24).Any(mate => mate.Mind is { Target: { } target, IsHunting: false } && target == other)) return true;
        if (companion.Pack is { } pack && pack.Members.Exists(mate => mate != companion && (mate.Species.IsYoung || mate.Species.Damage <= 0) && IsAfter(other, mate.entity))) return true; // It protects the weak ones.
        return IsAfter(other, animal) || (Data.Order == CompanionOrder.Guard && IsHostileKind(other));
    }

    /// <summary>Whether the other creature is hunting the victim at the moment.</summary>
    private static bool IsAfter(Entity other, Entity victim)
        => other.GetBehavior<EntityBehaviorTaskAI>()?.TaskManager.ActiveTasksBySlot.Any(task => task is AiTaskBaseTargetable { AggressiveTargeting: true } hunt and not AiTaskFleeEntity && hunt.TargetEntity == victim) == true;

    /// <summary>The game sorts the creatures it spawns. Wolves, bears and drifters are "hostile".</summary>
    public static bool IsHostileKind(Entity other) => other.Properties.Server?.SpawnConditions?.Runtime?.Group == "hostile";

    private bool IsOnGuardedClaim(Entity other) => Data.Order == CompanionOrder.Guard && companion.GuardedClaim?.PositionInside(other.Pos.AsBlockPos) == true;

    /// <summary>Hungry animals sometimes help themselves. Never to animals that were bred by players or that stand on a claim.</summary>
    private void LookForPrey()
    {
        if (!Module.Config.HuntAlone || Data[Trait.Food] > 50 || Data.Order == CompanionOrder.Guard || !MayLookAfterItself || companion.Species.Prey.Length == 0 || !IsTimeFor("prey")) return;
        Wait("prey", 30);
        if (companion.Senses.NearestPrey(16) is { } prey) HuntDown(prey);
    }

    public void HuntDown(Entity prey)
    {
        Target = prey;
        isHunting = true;
        preyRestsUntilMs = 0;
        hops = 0;
        KeepPlace();
        preyAt = prey.Pos.XYZ;
        preyAtMs = world.ElapsedMilliseconds;
        nearestToPrey = prey.Pos.DistanceTo(animal.Pos);
        if (prey.GetBehavior<EntityBehaviorTaskAI>() is { } ai) ai.TaskManager.OnShouldExecuteTask += _ => Target != prey || world.ElapsedMilliseconds > preyRestsUntilMs;
    }

    /// <summary>The chase of the game only finds short ways. Up to this distance the hunter walks there like anywhere else.</summary>
    private const double ChaseWithin = 12;

    public bool IsNearEnoughToChase => Target is { } target && (!isHunting || animal.Pos.DistanceTo(target.Pos) < ChaseWithin);

    private Goal? ApproachGoal()
    {
        if (!isHunting || Target is not { } prey || animal.Pos.DistanceTo(prey.Pos) < ChaseWithin) return null;
        if (IsBlocked(ToPrey)) return GoAsNearAsPossible();
        return new Goal(() => Target == prey && prey.Alive ? prey.Pos.XYZ : null, ChaseWithin * 0.5)
        {
            Fast = true,
            StopIf = () => animal.Pos.DistanceTo(prey.Pos) < ChaseWithin * 0.75,
            Failed = () => OnNoWay(ToPrey, prey.Pos.XYZ)
        };
    }

    private const int StuckMs = 5000, MaxHops = 3;

    /// <summary>If the prey is farther away it only gets over the obstacle and then runs on.</summary>
    private const double HopLength = 30;

    // Where it last got on with the hunt.
    private Vec3d huntedFrom = new();
    private long huntedFromMs;
    private int hops;

    // Where the prey last ran to. If it stays there and still nobody reaches it, there is no way, no matter how much the hunter runs around.
    private const int CircleMs = 15000;
    private Vec3d preyAt = new();
    private long preyAtMs;
    private double nearestToPrey;

    private void KeepPlace()
    {
        huntedFrom = animal.Pos.XYZ;
        huntedFromMs = world.ElapsedMilliseconds;
    }

    /// <summary>
    /// The chase of the game stands still for good when there is no way, for example below a cliff. On order it then gets there the way
    /// it also catches up with its owner. Otherwise, or if that does not help, it leaves this animal alone.
    /// </summary>
    private bool IsStuck(Entity prey)
    {
        double distance = prey.Pos.DistanceTo(animal.Pos);
        if (distance < 4 || animal.Pos.XYZ.DistanceTo(huntedFrom) > 1.5) KeepPlace();

        // It runs out of the part of the world that is alive.
        if (distance > ChaseWithin && !companion.Senses.IsNearPlayers(prey))
        {
            Target = null;
            companion.Work.CannotReach(prey);
            return true;
        }
        if (distance < 2 || distance < nearestToPrey - 3 || prey.Pos.XYZ.DistanceTo(preyAt) > 3)
        {
            nearestToPrey = distance;
            preyAt = prey.Pos.XYZ;
            preyAtMs = world.ElapsedMilliseconds;
        }
        bool circles = world.ElapsedMilliseconds - preyAtMs > CircleMs;
        if (!circles && world.ElapsedMilliseconds - huntedFromMs < StuckMs) return false;
        KeepPlace();
        preyAtMs = world.ElapsedMilliseconds;
        if (companion.Work.Kind == WorkKind.Hunt && hops++ < MaxHops && prey.OnGround && !prey.Swimming
            && (distance < HopLength ? prey.Pos.XYZ : CompanionWalk.GroundTowards(animal, prey.Pos.XYZ, 0, HopLength)) is { } place)
        {
            companion.JumpTo(place);
            ForgetNoWay();
            return false;
        }
        Target = null;
        companion.Work.CannotReach(prey);
        return true;
    }

    /// <summary>Hares and deer run faster than wolves. A hunt only succeeds because the prey gets tired and stops now and then, sooner if it is hurt.</summary>
    private void TirePrey(Entity prey)
    {
        if (world.ElapsedMilliseconds < preyRestsUntilMs || prey.Pos.DistanceTo(animal.Pos) > (companion.Work.Kind == WorkKind.Hunt ? 60 : 24) || random.NextDouble() > 0.3 + Data[Trait.Agility] * 0.003 + (Trails.IsHurt(prey) ? 0.3 : 0)) return;
        preyRestsUntilMs = world.ElapsedMilliseconds + 3500;
        prey.GetBehavior<EntityBehaviorTaskAI>()?.TaskManager.StopTasks();
    }

    // ---- Which tasks of the game may run ----

    /// <summary>The game asks this before each task of the animal starts.</summary>
    public bool Allows(IAiTask task)
    {
        if (task is CompanionWalk or CompanionChase or CompanionBite) return !Data.IsTame || !companion.Gear.IsOpen || task is CompanionBite;
        if (!Data.IsTame)
        {
            // Wild animals live as always, but a calm one leaves players alone.
            return !Module.IsOn || !LeavesPlayersAlone(task) || task is not AiTaskBaseTargetable { TargetEntity: EntityPlayer };
        }
        if (Data.IsBadlyHurt || Data.IsWaitingAsleep) return false;

        string code = AiTaskRegistry.TaskCodes.GetValueOrDefault(task.GetType()) ?? "";

        // Looks for berries and troughs on its own. How much that fills is worked out in CompanionBehavior.
        if (code == "seekfoodandeat") return Data[Trait.Food] < 70 && !IsFollowing && Data.Order != CompanionOrder.Guard;

        // The game lets animals sleep for a whole day. Ours sleep when they are tired.
        bool sleeps = task is AiTaskIdle { animMeta.Code: "sleep" };
        return HarmlessTasks.Contains(code) && !sleeps && Target == null && world.ElapsedMilliseconds > enjoysUntilMs;
    }

    private bool LeavesPlayersAlone(IAiTask task)
    {
        if (companion.IsCalm) return true;

        // Food on the ground is more interesting than the player next to it. Pups and timid animals also trust somebody who crouches and holds out food.
        if (FoodOnGround(LureRadius) != null) return true;
        return task is AiTaskFleeEntity { TargetEntity: EntityPlayer player } && player.Controls.Sneak && companion.Species.Eats(player.RightHandItemSlot?.Itemstack);
    }
}
