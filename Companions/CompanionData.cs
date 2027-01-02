using System;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.Datastructures;
using Vintagestory.API.MathTools;

namespace TrksCompanions;

/// <summary>What a companion does until it hears something else. Saved as a number, so only add new ones at the end.</summary>
public enum CompanionOrder
{
    Follow = 0,
    Stay = 1,
    Guard = 2,
    /// <summary>Lives freely around its sleeping place.</summary>
    Home = 3,
    /// <summary>Lives freely around the place where it got the order.</summary>
    Roam = 4
}

/// <summary>Who else may give orders. Saved as a number, so only add new ones at the end.</summary>
public enum CompanionSharing
{
    Nobody = 0,
    /// <summary>Needs TRKS Guilds, without it nobody else is heard.</summary>
    Guild = 1,
    Everybody = 2
}

/// <summary>Everything that has a bar from 0 to 100. The names are also the names under which the values are saved, so do not rename them.</summary>
public enum Trait
{
    Food,
    Water,
    Energy,
    Stability,
    Trust,
    Obedience,
    Social,
    Strength,
    Instinct,
    /// <summary>How good its food was in the last days.</summary>
    Nutrition,
    Endurance,
    Agility,
    /// <summary>How far it notices things.</summary>
    Sense,
    /// <summary>How much it had to do lately. Little means that it is bored, see Boredom.cs.</summary>
    Activity
}

/// <summary>
/// Everything we know about one animal. It is stored in the attributes of the animal itself. So the game saves it with the animal,
/// carries it along in a trap and sends it to all players nearby.
/// </summary>
public class CompanionData
{
    public const string TreeName = "trkscompanion";

    private readonly Entity entity;

    public CompanionData(Entity entity)
    {
        this.entity = entity;
    }

    /// <summary>Empty as long as the animal is wild.</summary>
    public string Id { get => Tree?.GetString("id") ?? ""; set => Set(tree => tree.SetString("id", value)); }

    public bool IsTame => Id != "";

    public string OwnerUid { get => Tree?.GetString("ownerUid") ?? ""; set => Set(tree => tree.SetString("ownerUid", value)); }

    /// <summary>As it was when the animal was tamed.</summary>
    public string OwnerName { get => Tree?.GetString("ownerName") ?? ""; set => Set(tree => tree.SetString("ownerName", value)); }

    public string Name { get => Tree?.GetString("name") ?? ""; set => Set(tree => tree.SetString("name", value)); }

    /// <summary>Unknown until somebody feeds it for the first time.</summary>
    public Temperament Temperament { get => (Temperament)(Tree?.GetInt("temperament") ?? 0); set => Set(tree => tree.SetInt("temperament", (int)value)); }

    /// <summary>One bit for each perk it learned, see Perk.Bit. What it learned once stays, even if it trusts its owner less later.</summary>
    public int Perks { get => Tree?.GetInt("perks") ?? 0; set => Set(tree => tree.SetInt("perks", value)); }

    /// <summary>When it last took food that was not meant for it.</summary>
    public double LastTheft { get => Tree?.GetDouble("lastTheft", -1000) ?? -1000; set => Set(tree => tree.SetDouble("lastTheft", value)); }

    /// <summary>Places with food, resin or ore it found before, see CompanionMemory.</summary>
    public string Remembers { get => Tree?.GetString("remembers") ?? ""; set => Set(tree => tree.SetString("remembers", value)); }

    /// <summary>How tame a wild animal already is, from 0 to 100.</summary>
    public float Taming { get => Tree?.GetFloat("taming") ?? 0; set => Set(tree => tree.SetFloat("taming", value)); }

    public CompanionOrder Order { get => (CompanionOrder)(Tree?.GetInt("order") ?? 0); set => Set(tree => tree.SetInt("order", (int)value)); }

    public CompanionSharing Sharing { get => (CompanionSharing)(Tree?.GetInt("sharing") ?? 0); set => Set(tree => tree.SetInt("sharing", (int)value)); }

    // ---- Times, all in hours of the calendar in the game ----

    /// <summary>A wild animal leaves players alone until then.</summary>
    public double CalmUntil { get => Tree?.GetDouble("calmUntil") ?? 0; set => Set(tree => tree.SetDouble("calmUntil", value)); }

    /// <summary>A companion is its mother, so it knows people from the start. It is not tame, but leaves players alone until one hits it.</summary>
    public bool WasBornWithPeople { get => Tree?.GetBool("bornWithPeople") ?? false; set => Set(tree => tree.SetBool("bornWithPeople", value)); }

    /// <summary>A young animal without parents, and until when it can be found.</summary>
    public double StrayUntil { get => Tree?.GetDouble("strayUntil") ?? 0; set => Set(tree => tree.SetDouble("strayUntil", value)); }

    /// <summary>Meals in the pen that count for having young ones, and how many it needs. 0 for males.</summary>
    public int MealsForYoung { get => Tree?.GetInt("mealsForYoung") ?? 0; set => Set(tree => tree.SetInt("mealsForYoung", value)); }
    public int MealsNeededForYoung { get => Tree?.GetInt("mealsNeededForYoung") ?? 0; set => Set(tree => tree.SetInt("mealsNeededForYoung", value)); }

    /// <summary>It expects young ones, and its owner knows.</summary>
    public bool IsExpecting { get => Tree?.GetBool("expecting") ?? false; set => Set(tree => tree.SetBool("expecting", value)); }

    /// <summary>When it last got food from a hand.</summary>
    public double LastFed { get => Tree?.GetDouble("lastFed", -1000) ?? -1000; set => Set(tree => tree.SetDouble("lastFed", value)); }

    public double LastPetted { get => Tree?.GetDouble("lastPetted", -1000) ?? -1000; set => Set(tree => tree.SetDouble("lastPetted", value)); }

    public double BornAt { get => Tree?.GetDouble("bornAt") ?? 0; set => Set(tree => tree.SetDouble("bornAt", value)); }

    public double TamedAt { get => Tree?.GetDouble("tamedAt") ?? 0; set => Set(tree => tree.SetDouble("tamedAt", value)); }

    /// <summary>Badly hurt until then. 0 if it is fine.</summary>
    public double HurtUntil { get => Tree?.GetDouble("hurtUntil") ?? 0; set => Set(tree => tree.SetDouble("hurtUntil", value)); }

    public bool IsBadlyHurt => HurtUntil > 0;

    /// <summary>Until when the needs are already worked out.</summary>
    public double NeedsAt { get => Tree?.GetDouble("needsAt") ?? 0; set => Set(tree => tree.SetDouble("needsAt", value)); }

    /// <summary>How long its owner had been in the game at that moment, in hours of the game. -1 if nobody knows.</summary>
    public double NeedsOwnerHours { get => Tree?.GetDouble("needsOwnerHours", -1) ?? -1; set => Set(tree => tree.SetDouble("needsOwnerHours", value)); }

    /// <summary>It sleeps until its owner comes back into the game.</summary>
    public bool IsWaitingAsleep { get => Tree?.GetBool("waitingAsleep") ?? false; set => Set(tree => tree.SetBool("waitingAsleep", value)); }

    /// <summary>Where it was before it was brought to its sleeping place. Null if it sleeps where it was.</summary>
    public BlockPos? LeftAt { get => GetPlace("leftAt"); set => SetPlace("leftAt", value); }

    /// <summary>What it ate last, because variety does it good.</summary>
    public string LastMeal { get => Tree?.GetString("lastMeal") ?? ""; set => Set(tree => tree.SetString("lastMeal", value)); }

    /// <summary>How much it ate since it last left dung, in points of the food bar.</summary>
    public float Digesting { get => Tree?.GetFloat("digesting") ?? 0; set => Entry().SetFloat("digesting", value); }

    /// <summary>What it looks for when it is sent to search, and on its own.</summary>
    public FindKind LooksFor { get => (FindKind)(Tree?.GetInt("looksFor") ?? 0); set => Set(tree => tree.SetInt("looksFor", (int)value)); }

    /// <summary>What it has in its mouth for its owner, or null.</summary>
    public ItemStack? Carried
    {
        get => Tree?.GetItemstack("carried") is { } stack && (stack.Collectible != null || stack.ResolveBlockOrItem(entity.World)) ? stack : null;
        set => Set(tree =>
        {
            if (value == null) tree.RemoveAttribute("carried");
            else tree.SetItemstack("carried", value);
        });
    }

    // ---- Places ----

    /// <summary>The sleeping place, or null.</summary>
    public BlockPos? Bed { get => GetPlace("bed"); set => SetPlace("bed", value); }

    /// <summary>The middle of the area where it stays or stands guard.</summary>
    public BlockPos? Post { get => GetPlace("post"); set => SetPlace("post", value); }

    /// <summary>When its owner last gave an order from which it learned obedience.</summary>
    public double LastOrder { get => Tree?.GetDouble("lastOrder", -1000) ?? -1000; set => Set(tree => tree.SetDouble("lastOrder", value)); }

    /// <summary>When it last learned something from fetching a stick.</summary>
    public double LastPlayed { get => Tree?.GetDouble("lastPlayed", -1000) ?? -1000; set => Set(tree => tree.SetDouble("lastPlayed", value)); }

    // ---- Traits ----

    /// <summary>What grows over time. The others are needs.</summary>
    public static readonly Trait[] Learned = [Trait.Trust, Trait.Obedience, Trait.Social, Trait.Strength, Trait.Instinct, Trait.Endurance, Trait.Agility, Trait.Sense];

    /// <summary>From how many points on it has the next level. The names are companion-level-0 to companion-level-5.</summary>
    private static readonly int[] LevelsFrom = [0, 20, 40, 60, 80, 95];

    public static int LevelOf(double points) => Array.FindLastIndex(LevelsFrom, from => points >= from);

    /// <summary>The highest level it ever had in something, so losing and regaining a few points is no new success. Null for animals from before there were levels.</summary>
    public int? BestLevel(Trait trait) => Tree?.TryGetInt("best" + trait);

    public void SetBestLevel(Trait trait, int level) => Entry().SetInt("best" + trait, level);

    public float this[Trait trait]
    {
        get => Tree?.GetFloat(trait.ToString(), trait == Trait.Activity ? 100 : 0) ?? 0; // Animals from before there was boredom start content.
        set
        {
            // The attributes go to all players nearby, so tiny changes are only kept, not sent.
            float old = this[trait], now = Math.Clamp(value, 0, 100);
            if (old == now) return;
            Entry().SetFloat(trait.ToString(), now);
            if ((int)old != (int)now) entity.WatchedAttributes.MarkPathDirty(TreeName);
        }
    }

    /// <summary>For an animal that grows up, because the game makes a new animal out of it.</summary>
    public void CopyTo(Entity other)
    {
        if (Tree == null) return;
        other.WatchedAttributes[TreeName] = Tree.Clone();
        other.WatchedAttributes.MarkPathDirty(TreeName);
    }

    /// <summary>What it can already when it is tamed, or when it comes from a version without levels, is nothing to celebrate.</summary>
    public void RememberLevels(bool onlyMissing)
    {
        foreach (var trait in Learned)
        {
            if (!onlyMissing || BestLevel(trait) == null) SetBestLevel(trait, LevelOf(this[trait]));
        }
    }

    /// <summary>Makes a wild animal of it again.</summary>
    public void Clear()
    {
        entity.WatchedAttributes.RemoveAttribute(TreeName);
        entity.WatchedAttributes.MarkPathDirty(TreeName);
    }

    private ITreeAttribute? Tree => entity.WatchedAttributes.GetTreeAttribute(TreeName);

    private ITreeAttribute Entry()
    {
        if (Tree is { } tree) return tree;
        entity.WatchedAttributes[TreeName] = tree = new TreeAttribute();
        return tree;
    }

    private void Set(Action<ITreeAttribute> change)
    {
        change(Entry());
        entity.WatchedAttributes.MarkPathDirty(TreeName);
    }

    private BlockPos? GetPlace(string name)
        => Tree?.HasAttribute(name + "X") == true ? new(Tree.GetInt(name + "X"), Tree.GetInt(name + "Y"), Tree.GetInt(name + "Z"), Tree.GetInt(name + "Dim")) : null;

    private void SetPlace(string name, BlockPos? place) => Set(tree =>
    {
        if (place == null)
        {
            tree.RemoveAttribute(name + "X");
            return;
        }
        tree.SetInt(name + "X", place.X);
        tree.SetInt(name + "Y", place.Y);
        tree.SetInt(name + "Z", place.Z);
        tree.SetInt(name + "Dim", place.dimension);
    });
}
