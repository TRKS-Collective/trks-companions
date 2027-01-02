using System;
using System.Collections.Generic;
using System.Linq;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;
using Vintagestory.GameContent;

namespace TrksCompanions;

/// <summary>A place where an animal walked.</summary>
/// <param name="Number">Counts up along the trail. Old points disappear, so the place in the list says nothing.</param>
/// <param name="Hours">When it was there, in hours of the calendar.</param>
public readonly record struct TrailPoint(int Number, Vec3d Place, double Hours);

/// <summary>The way one wild animal took in the last hours.</summary>
public sealed class Trail(long entityId, string nameKey)
{
    public long EntityId { get; } = entityId;

    public string NameKey { get; } = nameKey;

    /// <summary>It lost much health and did not recover yet, or it bled a short time ago, so its trail lasts longer.</summary>
    public bool IsHurt { get; set; }

    /// <summary>When it was last seen bleeding, in hours of the calendar. Only with the mod Blood Trail.</summary>
    public double? BledAt { get; set; }

    public List<TrailPoint> Points { get; } = new();

    public TrailPoint? After(int number)
    {
        foreach (var point in Points)
        {
            if (point.Number > number) return point;
        }
        return null;
    }
}

/// <summary>Where a companion begins to follow a trail.</summary>
/// <param name="Dung">The dung that gave it the scent, if it was that.</param>
public sealed record TrailStart(Trail Trail, TrailPoint Point, BlockEntityDung? Dung, double Distance);

/// <summary>
/// Remembers for a few hours where wild animals walked near players. Nobody sees these trails, only companions can smell them. They are
/// not saved, so after a restart of the server the animals make new ones.
/// </summary>
public sealed class Trails(ICoreServerAPI api)
{
    public const double Hours = 4, HoursIfHurt = 8;

    /// <summary>Below this share of its health an animal counts as hurt.</summary>
    private const float HurtBelow = 0.7f;

    public static bool IsHurt(Entity animal) => animal.GetBehavior<EntityBehaviorHealth>() is { MaxHealth: > 0 } health && health.Health / health.MaxHealth < HurtBelow;

    /// <summary>The mod Blood Trail sets this on an animal for some seconds after a hit. Reading it needs nothing of that mod.</summary>
    private const string BleedingFlag = "isBleeding";

    private readonly bool hasBloodTrail = api.ModLoader.IsModEnabled("bloodtrail");

    private const double NearPlayers = CompanionSenses.FarthestFromPlayers, Step = 4;
    private const int MaxPoints = 80, MaxTrails = 600;

    private readonly Dictionary<long, Trail> all = new();

    private double Now => api.World.Calendar.TotalHours;

    public IEnumerable<Trail> All => all.Values;

    public Trail? Of(long entityId) => all.GetValueOrDefault(entityId);

    /// <summary>Animals that belong to somebody or were bred leave none that matters, their owner knows where they are.</summary>
    private static bool Leaves(Entity entity) => entity is EntityAgent { Alive: true } && entity.Pos.Dimension == 0 && CompanionSenses.IsLivingAnimal(entity) && CompanionSenses.IsWild(entity);

    /// <summary>Every two seconds.</summary>
    public void Update()
    {
        var players = api.World.AllOnlinePlayers.OfType<IServerPlayer>().Where(player => player is { ConnectionState: EnumClientState.Playing, Entity: { } person } && person.Pos.Dimension == 0).Select(player => player.Entity.Pos).ToList();
        if (players.Count > 0)
        {
            foreach (var entity in api.World.LoadedEntities.Values)
            {
                if (!Leaves(entity) || !players.Exists(player => player.SquareDistanceTo(entity.Pos) < NearPlayers * NearPlayers)) continue;
                Add(entity);
            }
        }
        foreach (var trail in all.Values.ToList())
        {
            double oldest = Now - (trail.IsHurt ? HoursIfHurt : Hours);
            trail.Points.RemoveAll(point => point.Hours < oldest);
            if (trail.Points.Count == 0) all.Remove(trail.EntityId);
        }
        while (all.Count > MaxTrails) all.Remove(all.Values.MinBy(trail => trail.Points[^1].Hours)!.EntityId);
    }

    private void Add(Entity entity)
    {
        if (!all.TryGetValue(entity.EntityId, out var trail)) all[entity.EntityId] = trail = new Trail(entity.EntityId, Find.NameKeyOf(entity));
        if (hasBloodTrail && entity.WatchedAttributes.GetBool(BleedingFlag)) trail.BledAt = Now;
        trail.IsHurt = IsHurt(entity) || Now - trail.BledAt < HoursIfHurt;
        if (entity.FeetInLiquid || entity.Swimming) return; // Water takes the scent away.
        var place = entity.Pos.XYZ;
        if (trail.Points.Count > 0)
        {
            // An animal that stays where it is keeps its trail fresh there.
            var last = trail.Points[^1];
            if (last.Place.SquareDistanceTo(place) < Step * Step)
            {
                trail.Points[^1] = last with { Hours = Now };
                return;
            }
        }
        trail.Points.Add(new TrailPoint(trail.Points.Count == 0 ? 1 : trail.Points[^1].Number + 1, place, Now));
        if (trail.Points.Count > MaxPoints) trail.Points.RemoveAt(0);
    }

    /// <summary>The best trail that a companion can smell from where it is: of a hurt animal first, then of one that is not right here, then the nearest.</summary>
    /// <param name="known">The animal it found last, it prefers another one.</param>
    public TrailStart? Best(CompanionBehavior companion, IEnumerable<BlockEntityDung> dung, long known)
    {
        var here = companion.entity.Pos.XYZ;
        bool smellsBlood = companion.Has(PerkId.BloodTracker);
        double radius = companion.Senses.ScentRange, hours = Hours * (0.5 + companion.Data[Trait.Sense] / 200);
        var starts = new List<TrailStart>();
        foreach (var trail in all.Values)
        {
            bool isBlood = smellsBlood && trail.IsHurt;
            double reach = isBlood ? Math.Min(radius * 2, CompanionSenses.FarthestFromPlayers) : radius, oldest = Now - (isBlood ? HoursIfHurt : hours);
            TrailStart? best = null;
            foreach (var point in trail.Points)
            {
                double distance = point.Place.DistanceTo(here);
                if (point.Hours >= oldest && distance <= reach && (best == null || distance < best.Distance)) best = new TrailStart(trail, point, null, distance);
            }
            if (best != null) starts.Add(best);
        }

        // Dung tells more than a footprint, but only while its animal left a trail from there.
        foreach (var heap in dung)
        {
            if (Of(heap.AnimalId) is not { } trail || heap.AgeInHours > hours) continue;
            var place = heap.Pos.ToVec3d().Add(0.5, 0, 0.5);
            double distance = place.DistanceTo(here);
            var point = trail.Points.MinBy(point => point.Place.SquareDistanceTo(place));
            if (distance <= radius && point.Place.DistanceTo(place) < Step * 2) starts.Add(new TrailStart(trail, point with { Place = place }, heap, distance));
        }
        bool IsRightHere(Trail trail) => api.World.GetEntityById(trail.EntityId) is { } animal && animal.Pos.DistanceTo(here) < CompanionWork.FoundDistance;
        return starts.OrderByDescending(start => smellsBlood && start.Trail.IsHurt).ThenBy(start => start.Trail.EntityId == known).ThenBy(start => IsRightHere(start.Trail)).ThenBy(start => start.Distance).FirstOrDefault();
    }
}
