using System;
using System.Linq;
using Vintagestory.API.Common;
using Vintagestory.API.Datastructures;
using Vintagestory.API.Util;
using Vintagestory.GameContent;

namespace TrksCompanions;

/// <summary>Whether players can ride it.</summary>
public enum MountKind
{
    None,

    /// <summary>With our saddle, see CompanionMount.</summary>
    Own,

    /// <summary>The game lets players ride it, with its own saddles and bags.</summary>
    Game
}

/// <summary>
/// What is special about one kind of animal. The values stand in assets/trkscompanions/patches/companions.json and config/hunting.json, so a new animal needs
/// only a new entry there and no code.
/// </summary>
public class Species
{
    /// <summary>Attribute of our own food: which animals like it.</summary>
    private const string PetFoodAttribute = "trksPetFood";

    /// <summary>How good our own food is, from 0 to 100.</summary>
    private const string QualityAttribute = "trksPetFoodQuality";

    /// <summary>Raw meat or berries keep an animal alive, but do not make it stronger.</summary>
    private const float PlainQuality = 35;

    /// <summary>The name in our texts, such as "wolf".</summary>
    public string Kind { get; }

    /// <summary>Kinds that hunt and eat alike, such as "bear". The same as the kind if nothing else is said.</summary>
    public string Family { get; }

    public MountKind Mount { get; }

    /// <summary>The tame animal of the game it turns into when it is tamed or grows up. Null if it stays what it is.</summary>
    public AssetLocation? Becomes { get; }

    /// <summary>Our patch lets it have young ones. In nature there are enough of them, so this only counts for animals that know people.</summary>
    public bool OnlyBredByPlayers { get; }

    /// <summary>It can live on grass alone.</summary>
    public bool Grazes { get; }

    public bool IsYoung { get; }

    /// <summary>Decides how many meals it takes and how long the animal wants to be left alone in between.</summary>
    public TamingLevel Taming { get; }

    /// <summary>Meals from the hand until it is tame.</summary>
    public int Meals { get; }

    /// <summary>Hours in the game between two meals that count.</summary>
    public double HoursBetweenMeals { get; }

    /// <summary>Hours until a full stomach is empty.</summary>
    public double FoodHours { get; }

    public double WaterHours { get; }

    /// <summary>How much of the bar one piece of food fills.</summary>
    public float Portion { get; }

    /// <summary>The highest age in nature, in years.</summary>
    public double MaxYears { get; }

    /// <summary>0 if it does not fight.</summary>
    public float Damage { get; }

    public int DamageTier { get; }
    public string AttackAnimation { get; }

    /// <summary>How it lies down to sleep, an animation of its model.</summary>
    public string SleepAnimation { get; }
    public string EatAnimation { get; }

    /// <summary>What it does when somebody pets it.</summary>
    public string PetAnimation { get; }

    /// <summary>How many pieces of one thing fit into its mouth. Goes by the size of the animal.</summary>
    public int Carry { get; }

    public AnimalSize Size { get; }

    /// <summary>How far it notices animals and their trails with the best sense, in blocks.</summary>
    public int Scent { get; }

    /// <summary>What it hunts on its own, as in "hare-*".</summary>
    public string[] Prey { get; }

    /// <summary>What it hunts on order, "*" for every wild animal. Nobody wants a hungry companion to start with a deer on its own.</summary>
    public string[] OrderedPrey { get; }

    /// <summary>What it can look for besides what every companion finds, such as worms for a raccoon.</summary>
    public FindKind[] Seeks { get; }

    /// <summary>What it has or can learn that other kinds cannot.</summary>
    public Perk[] Perks { get; }

    /// <summary>Takes food that is not meant for it when it is hungry and not well trained.</summary>
    public bool Steals { get; }

    private readonly JsonObject temperaments;
    private readonly CreatureDiet diet;
    private readonly CreatureDiet alsoEats;

    /// <param name="config">The entry in the patch.</param>
    /// <param name="animal">The attributes of the animal in the game. They say what it eats.</param>
    public Species(ICoreAPI api, JsonObject config, JsonObject? animal)
    {
        Kind = config["kind"].AsString("wolf")!;
        Family = config["family"].AsString(Kind)!;
        IsYoung = config["young"].AsBool();
        Mount = GearInfo.ParseOr(config["mount"].AsString(""), MountKind.None);
        Becomes = config["becomes"].AsString() is { Length: > 0 } tamed ? new AssetLocation(tamed) : null;
        OnlyBredByPlayers = config["onlyBredByPlayers"].AsBool();
        Grazes = config["grazes"].AsBool();
        Taming = GearInfo.ParseOr(config["taming"].AsString(""), TamingLevel.Demanding);
        (Meals, HoursBetweenMeals) = TamingLevels.Of(Taming, IsYoung);
        Perks = Perk.Named(config["perks"].AsArray<string>([])!);
        Steals = config["steals"].AsBool();
        temperaments = config["temperaments"];
        FoodHours = Math.Max(1, config["foodHours"].AsDouble(48));
        WaterHours = Math.Max(1, config["waterHours"].AsDouble(48));
        Portion = config["portion"].AsFloat(25);
        MaxYears = config["maxYears"].AsDouble(15);
        Damage = config["damage"].AsFloat();
        DamageTier = config["damageTier"].AsInt();
        AttackAnimation = config["attackAnimation"].AsString("attack")!;
        SleepAnimation = config["sleepAnimation"].AsString("sleep")!;
        EatAnimation = config["eatAnimation"].AsString("eat")!;
        PetAnimation = config["petAnimation"].AsString("sit")!;
        Carry = Math.Max(1, config["carry"].AsInt(4));
        Size = GearInfo.ParseOr(config["size"].AsString(""), AnimalSize.Small);
        var hunting = HuntingOf(api, Family);
        Prey = hunting["prey"].AsArray<string>([])!;
        OrderedPrey = hunting["orderedPrey"].AsArray<string>([])!;
        Scent = hunting["scent"].AsInt();
        Seeks = hunting["seeks"].AsArray<string>([])!.Select(name => GearInfo.ParseOr(name, FindKind.Anything)).Where(kind => kind.IsSpecial()).ToArray();
        diet = animal?["creatureDiet"].AsObject<CreatureDiet>() ?? new CreatureDiet();
        alsoEats = config["alsoEats"].AsObject<CreatureDiet>() ?? new CreatureDiet();
    }

    /// <summary>The same for the whole family, old or young. Who is not in the file does not hunt.</summary>
    private static JsonObject HuntingOf(ICoreAPI api, string family)
        => ObjectCacheUtil.GetOrCreate(api, "trkscompanions-hunting", () => new JsonObject(api.Assets.TryGet("trkscompanions:config/hunting.json")?.ToObject<Newtonsoft.Json.Linq.JObject>() ?? new()))[family];

    public Temperament RollTemperament(Random random) => Character.Roll(temperaments, random);

    public bool Eats(ItemStack? stack)
    {
        if (stack == null) return false;
        if (stack.Collectible.Attributes?[PetFoodAttribute].AsArray<string>() is { } families) return families.Contains(Family);
        return diet.Matches(stack) || alsoEats.Matches(stack);
    }

    /// <summary>Our own food fills more than what it finds.</summary>
    public float PortionOf(ItemStack stack) => stack.Collectible.Attributes?[PetFoodAttribute].Exists == true ? Portion * 1.6f : Portion;

    public float QualityOf(ItemStack stack) => stack.Collectible.Attributes?[QualityAttribute].AsFloat(PlainQuality) ?? PlainQuality;

    /// <summary>Animals without prey and pups do not hunt.</summary>
    public bool CanHunt => Damage > 0 && OrderedPrey.Length > 0;

    public bool CanSeek(FindKind kind) => !kind.IsSpecial() || Seeks.Contains(kind);

    /// <summary>Bears and everything else that large stays on its own feet.</summary>
    public bool FitsIntoBackpack => Size != AnimalSize.Large;

    /// <summary>Saddle and bags of the animals that the game lets players ride are the ones of the game.</summary>
    public bool CanWear(GearInfo gear) => Size >= gear.MinSize && gear.Place switch
    {
        GearPlace.Collar => true,
        GearPlace.Bag => Mount != MountKind.Game,
        GearPlace.Saddle => Mount == MountKind.Own,
        _ => false
    };

    /// <summary>The end of the names of the models for its gear, such as "wolf" or "wolf-young".</summary>
    public string Model => IsYoung ? Kind + "-young" : Kind;

    public bool Hunts(AssetLocation code, bool onOrder) => (onOrder ? OrderedPrey : Prey).Any(prey => WildcardUtil.Match(new AssetLocation(prey), code));
}
