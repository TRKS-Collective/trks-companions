using System;
using System.Collections.Generic;
using System.Linq;
using Vintagestory.API.Datastructures;

namespace TrksCompanions;

/// <summary>What an animal is like by nature. It never changes. Saved as a number, so only add new ones at the end. The names are also the ends of their text keys.</summary>
public enum Temperament
{
    /// <summary>Nobody fed it yet.</summary>
    Unknown = 0,
    Loyal = 1,
    Curious = 2,
    Playful = 3,
    Cautious = 4,
    Brave = 5,
    Social = 6,
    Independent = 7,
    Cheeky = 8
}

/// <summary>How a temperament changes what an animal does. Each one has a good and a bad side, none is better than the others.</summary>
public sealed record Character
{
    private static readonly Character None = new();

    private static readonly Dictionary<Temperament, Character> All = new()
    {
        [Temperament.Loyal] = new() { Taming = 1.15, FollowDistance = 3, StrollRadius = 0.6, FindsAlone = 0.6, Learns = Trait.Trust },
        [Temperament.Curious] = new() { Taming = 1.1, StrollRadius = 1.2, FindsAlone = 2, Refuses = 0.04, Bores = 1.3, Learns = Trait.Sense },
        [Temperament.Playful] = new() { Taming = 1.1, Visits = 0.25, Tires = 1.15, Bores = 1.4, Learns = Trait.Agility, GainsFromGames = 2 },
        [Temperament.Cautious] = new() { Taming = 0.8, AlertRadius = 6, GivesUpBelow = 0.5, Dodges = 0.05, Bores = 0.8 },
        [Temperament.Brave] = new() { Taming = 0.9, GivesUpBelow = 0.15, Damage = 1.1f, Learns = Trait.Strength, LearnsSlowly = Trait.Obedience },
        [Temperament.Social] = new() { Taming = 1.15, Visits = 0.35, LearnsAlone = 0.75, Learns = Trait.Social },
        [Temperament.Independent] = new() { Taming = 0.8, FollowDistance = 6, StrollRadius = 1.5, Tires = 0.85, Bores = 0.6, LearnsSlowly = Trait.Trust },
        [Temperament.Cheeky] = new() { Refuses = 0.08, Steals = 0.3, Bores = 1.2, DigLuck = 0.12 }
    };

    /// <summary>1.2 means that each meal counts 20 % more while it is being tamed.</summary>
    public double Taming { get; private init; } = 1;

    /// <summary>How near it stays when it follows, in blocks.</summary>
    public double FollowDistance { get; private init; } = CompanionMind.FollowDistance;

    /// <summary>How far it walks around when nothing happens, compared with others.</summary>
    public double StrollRadius { get; private init; } = 1;

    /// <summary>How much more often it goes to other companions.</summary>
    public double Visits { get; private init; }

    /// <summary>How often it notices something on its own, compared with others.</summary>
    public double FindsAlone { get; private init; } = 1;

    /// <summary>It notices threats from that many blocks farther away.</summary>
    public double AlertRadius { get; private init; }

    /// <summary>It stops fighting when it has less than this share of its health.</summary>
    public double GivesUpBelow { get; private init; } = 0.3;

    public float Damage { get; private init; } = 1;

    public double Dodges { get; private init; }

    /// <summary>How fast it gets tired, compared with others.</summary>
    public double Tires { get; private init; } = 1;

    /// <summary>How fast it gets bored without anything to do, compared with others.</summary>
    public double Bores { get; private init; } = 1;

    /// <summary>How much more often it does not listen.</summary>
    public double Refuses { get; private init; }

    /// <summary>How much more often it takes food that is not meant for it. Above 0 it does so even when it is not really hungry.</summary>
    public double Steals { get; private init; }

    public double DigLuck { get; private init; }

    public double GainsFromGames { get; private init; } = 1;

    /// <summary>How fast it learns with neither its owner nor another companion nearby.</summary>
    public double LearnsAlone { get; private init; } = 1;

    /// <summary>Learns this a quarter faster.</summary>
    public Trait? Learns { get; private init; }

    /// <summary>Learns this a fifth slower.</summary>
    public Trait? LearnsSlowly { get; private init; }

    public double LearningSpeed(Trait trait) => trait == Learns ? 1.25 : trait == LearnsSlowly ? 0.8 : 1;

    public static Character Of(Temperament temperament) => All.GetValueOrDefault(temperament, None);

    /// <summary>Every kind can have every temperament, but some are more common. That stands in the patch, as in "temperaments: { loyal: 3 }". Everything that is not named there counts 1.</summary>
    public static Temperament Roll(JsonObject weights, Random random)
    {
        var all = All.Keys.Select(one => (Temperament: one, Weight: Math.Max(0, weights[one.ToString().ToLowerInvariant()].AsInt(1)))).ToList();
        int pick = random.Next(Math.Max(1, all.Sum(one => one.Weight)));
        foreach (var (temperament, weight) in all)
        {
            if ((pick -= weight) < 0) return temperament;
        }
        return Temperament.Loyal;
    }
}

/// <summary>How hard it is to tame a kind of animal. The names are also the ends of their text keys.</summary>
public enum TamingLevel
{
    Easy,
    Moderate,
    Demanding,
    Hard,
    VeryHard
}

public static class TamingLevels
{
    /// <summary>Meals from the hand until an adult animal is tame, and the hours in the game between two of them that count. Pups need half.</summary>
    public static (int Meals, double Hours) Of(TamingLevel level, bool isYoung)
    {
        var (meals, hours) = level switch
        {
            TamingLevel.Easy => (6, 4.0),
            TamingLevel.Moderate => (8, 5.0),
            TamingLevel.Demanding => (10, 6.0),
            TamingLevel.Hard => (14, 8.0),
            _ => (18, 10.0)
        };
        return isYoung ? ((meals + 1) / 2, hours / 2) : (meals, hours);
    }
}
