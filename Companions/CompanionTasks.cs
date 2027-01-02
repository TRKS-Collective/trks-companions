using System;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.Config;
using Vintagestory.API.Datastructures;
using Vintagestory.API.MathTools;
using Vintagestory.API.Util;
using Vintagestory.GameContent;

namespace TrksCompanions;

/// <summary>One thing the companion walks to, and what it does there. CompanionMind decides on them, CompanionWalk carries them out.</summary>
/// <param name="Place">Where to. Asked again and again, because the owner moves. Null when there is no reason to go any more.</param>
/// <param name="Reach">How near is near enough, in blocks.</param>
public record Goal(System.Func<Vec3d?> Place, double Reach)
{
    public bool Fast { get; init; }

    /// <summary>What it plays when it is there.</summary>
    public string? Animation { get; init; }

    public double Seconds { get; init; }

    /// <summary>Stays longer than Seconds as long as this is true.</summary>
    public System.Func<bool>? StayWhile { get; init; }

    /// <summary>Drops the goal, for example because the owner walks away.</summary>
    public System.Func<bool>? StopIf { get; init; }

    /// <summary>As soon as it is there.</summary>
    public Action? Arrived { get; init; }

    /// <summary>Once per second while it stays there.</summary>
    public Action? EverySecond { get; init; }

    /// <summary>After it arrived and stayed there.</summary>
    public Action? Done { get; init; }

    /// <summary>It found no way.</summary>
    public Action? Failed { get; init; }
}

/// <summary>
/// The game runs animals through "tasks": each one says if it wants to start, and the one with the highest priority wins. This task
/// does everything that means walking somewhere: following, going to the bowl, sleeping, strolling.
/// </summary>
public class CompanionWalk : AiTaskBase
{
    public const string Code = "trkscompanionwalk";

    private const int ThinkEveryMs = 500, MaxWalkSeconds = 45;

    /// <summary>The game finds no way to places far away, so it goes there in stages. It tries these one after the other: degrees beside the straight line, and how many blocks.</summary>
    private const double LongestWay = 40;

    private static readonly (int Degrees, double Length)[] Stages = [(0, 26), (35, 26), (-35, 26), (70, 26), (-70, 26), (0, 13), (60, 13), (-60, 13)];
    private Vec3d? stage;
    private int stageTries;

    private readonly CompanionBehavior companion;
    private Goal? goal;
    private Vec3d walkingTo = new();
    private double walked, stayed;
    private int tries;
    private bool isThere, noWay, waitsForTurn;
    private long nextThoughtMs;

    public CompanionWalk(CompanionBehavior companion, EntityAgent entity) : base(entity, JsonObject.FromJson("{ code: '" + Code + "', priority: 1.9 }"), JsonObject.FromJson("{}"))
    {
        this.companion = companion;
        nextThoughtMs = world.ElapsedMilliseconds + rand.Next(ThinkEveryMs);
    }

    /// <summary>It sleeps where it is now.</summary>
    public bool IsAsleep => goal != null && isThere && goal.Animation == companion.Species.SleepAnimation;

    public override bool ShouldExecute()
    {
        if (world.ElapsedMilliseconds < nextThoughtMs) return false;
        nextThoughtMs = world.ElapsedMilliseconds + ThinkEveryMs;
        goal = companion.Mind.NextGoal();
        return goal?.Place() != null;
    }

    public override void StartExecute()
    {
        base.StartExecute();
        walked = stayed = 0;
        tries = 0;
        isThere = noWay = false;
        stage = null;
        stageTries = 0;
        Walk(goal!.Place()!);
    }

    public override bool ContinueExecute(float dt)
    {
        if (goal?.Place() is not { } place || goal.StopIf?.Invoke() == true) return false;
        if (isThere)
        {
            if (goal.EverySecond != null && (int)(stayed + dt) > (int)stayed) goal.EverySecond();
            stayed += dt;
            if (stayed < goal.Seconds || goal.StayWhile?.Invoke() == true) return true;
            goal.Done?.Invoke();
            return false;
        }

        if (IsNear(place))
        {
            Arrive();
            return true;
        }

        if (waitsForTurn)
        {
            Walk(place);
            return true;
        }
        walked += dt;
        if (stage != null && entity.Pos.DistanceTo(stage) < 4)
        {
            // On to the next stage.
            walked = stageTries = tries = 0;
            Walk(place);
            return true;
        }
        if (walked > MaxWalkSeconds) noWay = true;
        if (noWay && stage != null && ++stageTries < Stages.Length)
        {
            walked = 0;
            Walk(place);
            return true;
        }
        if (noWay && ++tries > 2)
        {
            goal.Failed?.Invoke();
            return false;
        }
        if (noWay || walkingTo.SquareDistanceTo(place) > (stage == null ? 4 : 150) || !pathTraverser.Active) Walk(place);
        return true;
    }

    /// <summary>
    /// Counts one step up or down as near, like the game does when it ends a walk. Otherwise the animal would stand below a place on
    /// a slope: the game says it is there, and it would be sent off again and again.
    /// </summary>
    private bool IsNear(Vec3d place)
    {
        double x = entity.Pos.X - place.X, y = entity.Pos.Y - place.Y, z = entity.Pos.Z - place.Z;
        return x * x + z * z + Math.Max(0, y * y - (y > 0 ? 1 : 0.5)) <= goal!.Reach * goal.Reach;
    }

    /// <summary>While the way is still being searched there is nothing to continue. But an animal that still waits for its turn has to ask again.</summary>
    public override bool CanContinueExecute() => waitsForTurn || pathTraverser.Ready;

    public override void FinishExecute(bool cancelled)
    {
        base.FinishExecute(cancelled);
        pathTraverser.Stop();
        if (goal?.Animation is { } animation) entity.AnimManager.StopAnimation(animation);
        goal = null;
        isThere = false;
    }

    private void Walk(Vec3d place)
    {
        // Waits for its turn, its old way goes on until then.
        waitsForTurn = !Searches(world.Api).MayBegin(pathTraverser, world.ElapsedMilliseconds);
        if (waitsForTurn) return;
        noWay = false;
        walkingTo = place.Clone();
        stage = entity.Pos.DistanceTo(place) > LongestWay && stageTries < Stages.Length ? StageTowards(place) : null;
        var gait = companion.GaitFor(goal!.Fast || entity.Pos.DistanceTo(place) > 8);
        pathTraverser.NavigateTo_Async((stage ?? place).Clone(), gait?.MoveSpeed ?? 0.02f, stage != null ? 2.5f : (float)goal.Reach * 0.8f, () => { }, () => noWay = true, () => noWay = true, 6000, 1, null, gait);
    }

    private static WaySearches Searches(ICoreAPI api) => ObjectCacheUtil.GetOrCreate(api, "trkscompanions-waysearches", () => new WaySearches());

    /// <summary>
    /// The game searches one way at a time in the background. Everything that has to wait it searches at once in the next tick, which
    /// stops the whole server for a moment. So companions ask for their ways one after the other.
    /// </summary>
    private sealed class WaySearches
    {
        private const int LongestSearchMs = 1000;
        private PathTraverserBase? searching;
        private long sinceMs;

        public bool MayBegin(PathTraverserBase traverser, long now)
        {
            if (searching is { Ready: false } && searching != traverser && now - sinceMs < LongestSearchMs) return false;
            (searching, sinceMs) = (traverser, now);
            return true;
        }
    }

    /// <summary>A place on the surface on the way there, or null if there is only water or nothing loaded.</summary>
    private Vec3d? StageTowards(Vec3d place)
    {
        for (; stageTries < Stages.Length; stageTries++)
        {
            if (GroundTowards(entity, place, Stages[stageTries].Degrees, Stages[stageTries].Length) is { } ground) return ground;
        }
        return null;
    }

    /// <summary>A place on dry ground so many blocks away in the direction of the goal.</summary>
    public static Vec3d? GroundTowards(Entity animal, Vec3d goal, int degrees, double length)
    {
        double angle = Math.Atan2(goal.Z - animal.Pos.Z, goal.X - animal.Pos.X) + degrees * GameMath.DEG2RAD;
        var ground = new Vec3d(animal.Pos.X + Math.Cos(angle) * length, animal.Pos.Y, animal.Pos.Z + Math.Sin(angle) * length).AsBlockPos;
        var blocks = animal.World.BlockAccessor;
        if (blocks.GetChunkAtBlockPos(ground) == null) return null;
        ground.Y = blocks.GetTerrainMapheightAt(ground) + 1;
        for (int i = 0; i < 4 && blocks.GetBlock(ground).GetCollisionBoxes(blocks, ground) is { Length: > 0 }; i++) ground.Y++;
        return blocks.GetBlock(ground, BlockLayersAccess.Fluid).IsLiquid() ? null : ground.ToVec3d().Add(0.5, 0, 0.5);
    }

    private void Arrive()
    {
        isThere = true;
        pathTraverser.Stop();
        if (goal!.Animation != null) entity.AnimManager.StartAnimation(new AnimationMetaData { Code = goal.Animation, Animation = goal.Animation, Weight = 10, EaseInSpeed = 4, EaseOutSpeed = 4 }.Init());
        goal.Arrived?.Invoke();
    }
}

/// <summary>Runs after the creature that CompanionMind chose. The game already knows how to chase something.</summary>
public class CompanionChase : AiTaskSeekEntity
{
    public const string Code = "trkscompanionchase";

    private readonly CompanionBehavior companion;

    public CompanionChase(CompanionBehavior companion, EntityAgent entity)
        : base(entity, JsonObject.FromJson("{ code: '" + Code + "', entityCodes: ['*'], priority: 2.4, executionChance: 1, searchWaitMs: 300, mincooldown: 200, maxcooldown: 400, seekingRange: 40, leapAtTarget: false }"), JsonObject.FromJson("{}"))
    {
        this.companion = companion;
    }

    public override void AfterInitialize()
    {
        base.AfterInitialize();
        if (companion.GaitFor(fast: true) is not { } gait) return;
        PreferredGait = gait;
        moveSpeed = gait.MoveSpeed;
    }

    public override bool ShouldExecute() => companion.Mind.IsNearEnoughToChase && base.ShouldExecute();

    /// <summary>Gives up as soon as CompanionMind does, for example because the prey ran too far away.</summary>
    public override bool ContinueExecute(float dt) => targetEntity != null && targetEntity == companion.Mind.Target && base.ContinueExecute(dt);

    public override bool CanSense(Entity other, double range) => other == companion.Mind.Target && other.Alive;

    protected override bool GetIsTamed() => false; // The game means animals that were bred for generations. Those never attack.
}

/// <summary>Bites the same creature.</summary>
public class CompanionBite : AiTaskMeleeAttack
{
    public const string Code = "trkscompanionbite";

    private readonly CompanionBehavior companion;

    public CompanionBite(CompanionBehavior companion, EntityAgent entity) : base(entity, JsonObject.FromJson(
        "{ code: '" + Code + "', entityCodes: ['*'], priority: 3, slot: 1, damage: " + companion.Species.Damage.ToString(GlobalConstants.DefaultCultureInfo) + ", damageTier: " + companion.Species.DamageTier
        + ", damageType: 'SlashingAttack', mincooldown: 700, maxcooldown: 1400, attackDurationMs: 800, damagePlayerAtMs: 500, animation: '" + companion.Species.AttackAnimation + "', animationSpeed: 1.5, minVerDist: 2 }"), JsonObject.FromJson("{}"))
    {
        this.companion = companion;
    }

    public override bool ShouldExecute() => companion.Mind.Target != null && base.ShouldExecute();

    public override bool CanSense(Entity other, double range) => other == companion.Mind.Target && other.Alive;

    protected override void attackTarget()
    {
        damage = companion.BiteDamageAt(targetEntity!);
        base.attackTarget();
        companion.OnBite(targetEntity!);
    }
}
