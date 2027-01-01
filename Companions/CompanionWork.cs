using System;
using System.Collections.Generic;
using System.Linq;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;

namespace TrksCompanions;

public enum WorkKind
{
    None = 0,
    /// <summary>Looks for something and shows where it is.</summary>
    Search = 1,
    /// <summary>Brings things that lie around and ripe berries.</summary>
    Gather = 2,
    Dig = 3,
    /// <summary>Kills a wild animal and leaves it for its owner.</summary>
    Hunt = 4,
    /// <summary>Brings one thing that its owner pointed at.</summary>
    Fetch = 5,
    /// <summary>Runs after a stick that its owner threw.</summary>
    Play = 6
}

/// <summary>
/// A job the owner gave. It goes on beside the order: when it is done, the animal follows, waits or guards again as before. It is not
/// saved, so a restart of the server ends it. What the animal already has in its mouth is saved.
/// </summary>
public class CompanionWork
{
    public const float EnergyNeeded = 15;

    private const int MaxSeconds = 300, WaitAtFindMs = 60000, MaxRounds = 8, MaxStored = 40, MaxPreys = 3, Spots = 3, FlyingMs = 4000;
    private const double DigRadius = 8, HoursUntilDugAgain = 24;
    private const double MemoryRadius = 100;
    private const int PreyRadius = 32, MoreOfTheSameRadius = 10;

    /// <summary>What an animal digs up, and how often compared with the others. What the game does not know is left out.</summary>
    private static readonly (string Code, int Most, int Weight)[] Treasures =
    [
        ("game:flint", 2, 24), ("game:bone", 2, 18), ("game:clay-blue", 3, 14), ("game:clay-fire", 2, 6), ("game:stick", 3, 10), ("game:seeds-flax", 1, 6), ("game:seeds-carrot", 1, 5),
        ("game:seeds-onion", 1, 5), ("game:seeds-turnip", 1, 5), ("game:nugget-nativecopper", 2, 4), ("game:gear-rusty", 1, 3)
    ];

    private readonly CompanionBehavior companion;
    private readonly EntityAgent animal;
    private readonly IWorldAccessor world;
    private readonly HashSet<BlockPos> unreachable = new();

    private Find? find;
    private FindKind lookFor;
    private long startedMs;
    private Vec3d startedAt = new();
    private int rounds, failures, stored;

    public CompanionWork(CompanionBehavior companion, EntityAgent animal)
    {
        this.companion = companion;
        this.animal = animal;
        world = animal.World;
    }

    public WorkKind Kind { get; private set; }

    public bool IsActive => Kind != WorkKind.None;

    /// <summary>What it hunts on order.</summary>
    public Entity? Prey { get; private set; }

    private CompanionModule Module => companion.Module!;

    private CompanionData Data => companion.Data;

    /// <summary>With the perk HiddenTreasures it also finds these, in about every third successful dig.</summary>
    private static readonly (string Code, int Most, int Weight)[] RareTreasures =
    [
        ("game:gear-rusty", 2, 30), ("game:nugget-nativesilver", 2, 20), ("game:clearquartz", 2, 20), ("game:nugget-nativegold", 1, 12), ("game:gem-olivine_peridot-rough", 1, 8), ("game:gem-emerald-rough", 1, 5), ("game:gem-diamond-rough", 1, 3),
        ("game:gear-temporal", 1, 2)
    ];

    // ---- Start and end ----

    public void Search(FindKind kind)
    {
        Begin(WorkKind.Search);
        lookFor = kind;
    }

    public void Gather() => Begin(WorkKind.Gather);

    public void Dig() => Begin(WorkKind.Dig);

    /// <param name="prey">Null for the nearest animal it likes to hunt.</param>
    public void Hunt(Entity? prey)
    {
        Begin(WorkKind.Hunt);
        Prey = prey;
        if (prey == null) return;
        rounds = 1;
        companion.Mind.HuntDown(prey);
    }

    public void Fetch(Find thing)
    {
        Begin(WorkKind.Fetch);
        find = thing;
    }

    public void Play(EntityItem stick)
    {
        Begin(WorkKind.Play);
        find = new Find(FindKind.Anything, stick, null, Find.NameKeyOf(stick.Itemstack!.Collectible));
    }

    private void Begin(WorkKind kind)
    {
        Stop();
        Kind = kind;
        startedMs = world.ElapsedMilliseconds;
        startedAt = animal.Pos.XYZ;
        companion.StopWalking(); // Otherwise it would first finish what it was doing.
    }

    public void Stop()
    {
        if (Kind == WorkKind.Hunt) companion.Mind.Forget();
        Kind = WorkKind.None;
        Prey = null;
        find = null;
        rounds = failures = stored = 0;
        unreachable.Clear();
    }

    private Goal? End(string key, Trait? learned = null)
    {
        Stop();
        if (learned is { } trait) companion.Learn(trait, 0.5);
        Module.Report(companion, key);
        return null;
    }

    // ---- What to do next ----

    /// <summary>Null if there is nothing to walk to, or if the work just ended.</summary>
    public Goal? NextGoal()
    {
        if (companion.Owner is not { Entity: { Alive: true } person } owner || person.Pos.Dimension != animal.Pos.Dimension)
        {
            Stop();
            return null;
        }
        if (Data[Trait.Energy] < 5) return End("companion-work-tired");
        if (Data.Carried != null && !(Kind == WorkKind.Gather && HasRoom)) return null; // First it brings what it has.
        if (world.ElapsedMilliseconds - startedMs > MaxSeconds * 1000 * Persistence) return End("companion-work-done");

        return Kind switch
        {
            WorkKind.Search => SearchGoal(),
            WorkKind.Gather => GatherGoal(owner),
            WorkKind.Dig => DigGoal(),
            WorkKind.Hunt => NextPrey(),
            WorkKind.Fetch or WorkKind.Play => FetchGoal(),
            _ => null
        };
    }

    /// <summary>With the perk FaithfulCollector it gathers twice as long.</summary>
    private int Persistence => Kind == WorkKind.Gather && companion.Has(PerkId.FaithfulCollector) ? 2 : 1;

    private bool HasRoom => Data.Carried is not { } carried || carried.StackSize < Math.Min(companion.Species.Carry, carried.Collectible.MaxStackSize);

    private Goal? SearchGoal()
    {
        if (companion.Senses.Nearest(lookFor, companion.Senses.Radius) is not { } found)
        {
            if (companion.Senses.Recall(lookFor, MemoryRadius) is not { } old) return End("companion-find-nothing", Trait.Sense);
            companion.Senses.Remember(old);
            Show(old, "companion-find-remembers");
            return null;
        }
        companion.Senses.Remember(found);

        // Animals would run away, and danger is better looked at from afar.
        if (found.Entity is not (null or EntityItem))
        {
            Show(found);
            return null;
        }
        return new Goal(() => found.Place, 2.5)
        {
            Fast = true,
            Animation = "sit",
            Seconds = 2,
            Arrived = () => Show(found),

            // It shows the place until its owner is there.
            StayWhile = () => companion.Owner?.Entity is { Alive: true } owner && (owner.Pos.DistanceTo(animal.Pos) is > 4 and < 100) && world.ElapsedMilliseconds < shownMs + WaitAtFindMs,
            Failed = () => { if (++failures >= 4) End("companion-find-nothing"); }
        };
    }

    private long shownMs;

    private void Show(Find found, string key = "companion-find")
    {
        companion.Senses.Memorize(found);
        Stop();
        shownMs = world.ElapsedMilliseconds;
        companion.Learn(Trait.Sense, 2);
        Module.ReportFind(companion, found, isQuiet: false, key);
    }

    private Goal? GatherGoal(IServerPlayer owner)
    {
        bool IsPossible(Vec3d place) => !unreachable.Contains(place.AsBlockPos);
        var carried = Data.Carried;
        if (carried == null && (rounds >= MaxRounds * Persistence || stored >= MaxStored)) return End(stored > 0 ? "companion-work-gathered-bag" : "companion-work-gathered", Trait.Sense);
        var next = companion.Senses.NearestToCarry(carried != null ? MoreOfTheSameRadius : companion.Senses.Radius, owner, carried, companion.Has(PerkId.CuriousPaws) ? Data.LooksFor : FindKind.Anything, IsPossible);
        if (next != null) return PickUpGoal(next, () => unreachable.Add((next.Entity?.Pos.XYZ ?? next.Block!.ToVec3d()).AsBlockPos));
        if (carried != null) return companion.Mind.DeliverGoal();
        return End(stored > 0 ? "companion-work-gathered-bag" : rounds > 0 ? "companion-work-gathered" : "companion-work-nothing", Trait.Sense);
    }

    private Goal? FetchGoal()
    {
        if (find == null) return null;
        if (find.Entity is { Alive: false })
        {
            Stop(); // Somebody else took it.
            return null;
        }
        if (Kind != WorkKind.Play) return PickUpGoal(find, () => End("companion-work-noway"), once: true);

        // It watches the stick fly and runs when it comes down. There is no way to something in the air.
        if (find.Entity is { OnGround: false, Swimming: false } && world.ElapsedMilliseconds - startedMs < FlyingMs) return null;
        return PickUpGoal(find, () => { if (++failures >= 4) End("companion-work-noway"); }, once: true);
    }

    private Goal PickUpGoal(Find thing, Action failed, bool once = false) => new(() => thing.Entity is { Alive: false } ? null : thing.Place, 1.8)
    {
        Fast = true,
        Animation = companion.Species.EatAnimation,
        Seconds = Kind == WorkKind.Play ? 0.4 : 1,
        Done = () =>
        {
            var carried = Data.Carried;
            int room = companion.Species.Carry - (carried?.StackSize ?? 0);
            companion.Senses.Memorize(thing);
            if (companion.Senses.Take(thing, room) is { } taken)
            {
                if (carried == null && Kind == WorkKind.Gather && companion.Gear.Store(taken))
                {
                    stored++;
                }
                else if (carried == null)
                {
                    rounds++;
                    Data.Carried = taken;
                }
                else
                {
                    carried.StackSize += taken.StackSize;
                    Data.Carried = carried;
                }
                companion.Learn(Trait.Endurance, 0.3);
            }
            if (once && !(Kind == WorkKind.Play && Data.Carried != null)) Stop(); // Playing ends when the stick is back.
        },
        Failed = failed
    };

    private Goal? DigGoal()
    {
        if (rounds >= Spots) return End("companion-dig-nothing", Trait.Sense);
        if (DiggingPlace() is not { } ground)
        {
            return ++failures < 6 ? null : End("companion-dig-noground");
        }
        var place = ground.ToVec3d().Add(0.5, 1, 0.5);
        return new Goal(() => place, 1.2)
        {
            Fast = true,
            Animation = companion.Species.EatAnimation, // Nose to the ground. "Sniff" of the wolf looks up into the air.
            Seconds = 4,
            Arrived = () => ShowDigging(ground),
            EverySecond = () => ShowDigging(ground),
            Done = () =>
            {
                rounds++;
                Module.DugAt[ground] = world.Calendar.TotalHours + HoursUntilDugAgain;
                Data[Trait.Energy] -= 2;
                companion.Learn(Trait.Sense, 1);
                companion.Learn(Trait.Strength, 0.3);
                ShowDigging(ground);
                if (Treasure() is not { } treasure) return;
                Stop();
                Data.Carried = treasure;
                Module.Report(companion, "companion-dig-found", language => [Name(treasure, language)]);
            },
            Failed = () =>
            {
                Module.DugAt[ground] = world.Calendar.TotalHours + 1;
                if (++failures >= 3) End("companion-dig-noway");
            }
        };
    }

    public static string Name(ItemStack stack, string language) => $"{stack.StackSize}x {Vintagestory.API.Config.Lang.GetMatchingL(language, Find.NameKeyOf(stack.Collectible))}";

    private void ShowDigging(BlockPos ground)
    {
        world.PlaySoundAt(new AssetLocation("sounds/block/dirt"), ground, 0, null, true, 16);
        world.SpawnCubeParticles(ground, ground.ToVec3d().Add(0.5, 1, 0.5), 0.4f, 12, 0.6f);
    }

    /// <summary>A piece of soft ground around the place where it got the order and where nobody dug today. Grass, ferns and flowers may stand on it. Digging does not change it.</summary>
    private BlockPos? DiggingPlace()
    {
        var blocks = world.BlockAccessor;
        for (int attempt = 0; attempt < 20; attempt++)
        {
            double angle = world.Rand.NextDouble() * Math.PI * 2, distance = 1 + world.Rand.NextDouble() * DigRadius;
            var place = startedAt.AddCopy(Math.Cos(angle) * distance, 0, Math.Sin(angle) * distance).AsBlockPos;
            for (int step = 0; step < 4 && !blocks.GetBlock(place.DownCopy()).SideSolid[BlockFacing.UP.Index]; step++) place.Down();
            for (int step = 0; step < 4 && blocks.GetBlock(place).SideSolid[BlockFacing.UP.Index]; step++) place.Up();
            var ground = place.DownCopy();
            if (!IsSoil(blocks.GetBlock(ground)) || blocks.GetBlock(place).GetCollisionBoxes(blocks, place) is { Length: > 0 } || blocks.GetBlock(place, BlockLayersAccess.Fluid).IsLiquid()) continue;
            if (!Module.DugAt.TryGetValue(ground, out double until) || world.Calendar.TotalHours >= until) return ground;
        }
        return null;
    }

    public static bool IsSoil(Block block)
        => block.BlockMaterial is EnumBlockMaterial.Soil or EnumBlockMaterial.Gravel or EnumBlockMaterial.Sand && block.SideSolid[BlockFacing.UP.Index] && !block.Code.Path.StartsWith("farmland");

    /// <summary>A good nose finds something more often.</summary>
    private ItemStack? Treasure()
    {
        if (world.Rand.NextDouble() > 0.35 + Data[Trait.Sense] * 0.003 + companion.Character.DigLuck) return null;
        var pool = companion.Has(PerkId.HiddenTreasures) && world.Rand.NextDouble() < 0.35 ? RareTreasures : Treasures;
        var known = pool.Select(entry => (Thing: (CollectibleObject?)world.GetItem(new AssetLocation(entry.Code)), entry.Most, entry.Weight)).Where(entry => entry.Thing != null).ToList();
        int pick = world.Rand.Next(known.Sum(entry => entry.Weight));
        foreach (var (thing, most, weight) in known)
        {
            if ((pick -= weight) < 0) return new ItemStack(thing!, Math.Min(companion.Species.Carry, 1 + world.Rand.Next(most)));
        }
        return null;
    }

    // ---- Hunting ----

    /// <summary>The hunt itself runs through CompanionMind like any other fight, here it only chooses.</summary>
    private Goal? NextPrey()
    {
        if (companion.Mind.Target != null) return null;
        if (Prey is not { Alive: true } || rounds >= MaxPreys)
        {
            Prey = rounds < MaxPreys ? companion.Senses.NearestPrey(PreyRadius) : null;
            if (Prey == null) return End(rounds > 0 ? "companion-hunt-lost" : "companion-hunt-nothing");
        }
        rounds++;
        companion.Mind.HuntDown(Prey);
        return null;
    }

    /// <summary>It leaves the animal for its owner.</summary>
    public void OnKill(Entity victim)
    {
        if (victim != Prey) return;
        var found = new Find(FindKind.Animals, victim, null, Find.NameKeyOf(victim));
        Stop();
        companion.Learn(Trait.Agility, 2);
        Module.ReportFind(companion, found, isQuiet: false, "companion-hunt-done");
    }
}
