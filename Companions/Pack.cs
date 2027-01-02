using System;
using System.Collections.Generic;
using System.Linq;
using Vintagestory.API.Common;

namespace TrksCompanions;

/// <summary>
/// Three or more companions of one owner that are near each other. One leads, the others keep some distance when they follow, they sleep
/// together while one of them stays awake, predators of one family hunt together, and the strong ones protect the young.
/// </summary>
/// <param name="Members">The leader comes first.</param>
public sealed record Pack(List<CompanionBehavior> Members)
{
    public const int Smallest = 3;

    /// <summary>So near to its leader a companion belongs to the pack.</summary>
    private const double Together = 30;

    /// <summary>Who has less energy than this sleeps, and somebody else takes over the watch.</summary>
    private const float TooTiredToWatch = 30;

    public CompanionBehavior Leader => Members[0];

    /// <summary>Who stays awake while the others sleep. Young ones never, and null if all are tired.</summary>
    public CompanionBehavior? Guard { get; private set; }

    public int PlaceOf(CompanionBehavior companion) => Math.Max(0, Members.IndexOf(companion));

    /// <summary>Finds the packs among all companions of one owner.</summary>
    public static List<Pack> Among(IEnumerable<CompanionBehavior> companions)
    {
        var packs = new List<Pack>();
        var alone = companions.Where(one => one is { entity.Alive: true, Data: { IsBadlyHurt: false, IsWaitingAsleep: false } }).OrderByDescending(Rank).ToList();
        while (alone.Count >= Smallest)
        {
            var leader = alone[0];
            var members = alone.Where(one => one.entity.Pos.Dimension == leader.entity.Pos.Dimension && one.entity.Pos.DistanceTo(leader.entity.Pos) <= Together).ToList();
            if (members.Count >= Smallest && !leader.Species.IsYoung) packs.Add(new Pack(members) { Guard = members.Where(MayWatch).MaxBy(one => one.Data[Trait.Instinct]) });
            alone.RemoveAll(members.Contains);
        }
        return packs;
    }

    /// <summary>The one that knows its owner and the world best, and that is strong enough. It does not change with every small difference.</summary>
    private static double Rank(CompanionBehavior companion)
        => (companion.Species.IsYoung ? -1000 : 0) + Math.Floor((companion.Data[Trait.Trust] + companion.Data[Trait.Strength] + companion.Data[Trait.Instinct] + companion.Data[Trait.Obedience]) / 20) + companion.Data.TamedAt * -1e-6;

    private static bool MayWatch(CompanionBehavior companion) => !companion.Species.IsYoung && companion.Data[Trait.Energy] > TooTiredToWatch;
}

/// <summary>Keeps the packs of each player for a moment, because every animal asks for them again and again.</summary>
public sealed class Packs(ICoreAPI api, CompanionModule module)
{
    private const int KeepMs = 1000;

    private readonly Dictionary<string, (List<Pack> Packs, long UntilMs)> known = new();

    public Pack? Of(CompanionBehavior companion)
    {
        if (!module.Config.PackLife || !companion.Data.IsTame) return null;
        string owner = companion.Data.OwnerUid;
        if (!known.TryGetValue(owner, out var packs) || api.World.ElapsedMilliseconds > packs.UntilMs)
        {
            known[owner] = packs = (Pack.Among(module.Of(owner)), api.World.ElapsedMilliseconds + KeepMs);
        }
        return packs.Packs.Find(pack => pack.Members.Contains(companion));
    }
}
