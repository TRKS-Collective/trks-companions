using System;
using System.Collections.Generic;
using System.Linq;

namespace TrksCompanions;

/// <summary>Something special that one kind of animal is good at. Saved as a number, so only add new ones at the end, at most 31. The names are also the ends of their text keys.</summary>
public enum PerkId
{
    // Wolf.
    PredatorsScent = 0,
    PackCoordination = 1,
    GuardiansVigil = 2,
    ProtectiveBond = 3,

    // Raccoon.
    NaturalForager = 4,
    SelfPreservation = 5,
    CuriousPaws = 6,
    HiddenTreasures = 7,
    ResourceMemory = 8,
    FaithfulCollector = 9,

    // Wolf, for trails.
    ScentRecognition = 10,
    BloodTracker = 11,

    // For large animals, cats and fast runners.
    ThickHide = 12,
    Ambush = 13,
    Fleetfoot = 14
}

/// <summary>What an animal has to be able to do for a perk. Which kind has which perks stands in the patch.</summary>
/// <param name="Trait">Null if every adult has it by nature.</param>
public sealed record Perk(PerkId Id, Trait? Trait = null, int Needed = 0)
{
    /// <summary>In the order in which most animals get them.</summary>
    private static readonly Perk[] All =
    [
        new(PerkId.PredatorsScent),
        new(PerkId.PackCoordination, TrksCompanions.Trait.Social, 40),
        new(PerkId.GuardiansVigil, TrksCompanions.Trait.Instinct, 40),
        new(PerkId.ScentRecognition, TrksCompanions.Trait.Sense, 40),
        new(PerkId.BloodTracker, TrksCompanions.Trait.Sense, 60),
        new(PerkId.ProtectiveBond, TrksCompanions.Trait.Trust, 80),
        new(PerkId.ThickHide, TrksCompanions.Trait.Strength, 40),
        new(PerkId.Ambush, TrksCompanions.Trait.Agility, 40),
        new(PerkId.Fleetfoot, TrksCompanions.Trait.Endurance, 40),
        new(PerkId.NaturalForager),
        new(PerkId.SelfPreservation),
        new(PerkId.CuriousPaws, TrksCompanions.Trait.Sense, 20),
        new(PerkId.HiddenTreasures, TrksCompanions.Trait.Sense, 40),
        new(PerkId.ResourceMemory, TrksCompanions.Trait.Sense, 60),
        new(PerkId.FaithfulCollector, TrksCompanions.Trait.Trust, 80)
    ];

    /// <param name="names">From the patch, upper and lower case do not matter.</param>
    public static Perk[] Named(IEnumerable<string> names) => All.Where(perk => names.Contains(perk.Id.ToString(), StringComparer.OrdinalIgnoreCase)).ToArray();

    public static Perk Of(PerkId id) => All.First(perk => perk.Id == id);

    /// <summary>The end of its text keys.</summary>
    public string Key => Id.ToString().ToLowerInvariant();

    /// <summary>In the number that holds all learned perks.</summary>
    public int Bit => 1 << (int)Id;
}
