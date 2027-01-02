using System;
using System.Collections.Generic;
using System.Linq;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.Config;
using Vintagestory.API.MathTools;
using Vintagestory.API.Util;
using Vintagestory.GameContent;

namespace TrksCompanions;

/// <summary>What a companion can look for. Saved as a number, so only add new ones at the end.</summary>
public enum FindKind
{
    Anything = 0,
    Food = 1,
    Animals = 2,
    Danger = 3,
    Resin = 4,
    Ore = 5,

    // From here on only for kinds that have it under "seeks" in config/hunting.json.
    /// <summary>Earthworms in the ground, grubs in rotten logs and termites.</summary>
    Worms = 6,
    /// <summary>Only wild ones, never the skeps of players.</summary>
    Hives = 7,
    Eggs = 8,
    /// <summary>Near enough to the shore.</summary>
    Fish = 9,
    /// <summary>Dead animals that nobody has harvested yet.</summary>
    Carcasses = 10
}

public static class FindKinds
{
    /// <summary>Not every kind of animal can look for these.</summary>
    public static bool IsSpecial(this FindKind kind) => kind >= FindKind.Worms;
}

/// <summary>Something a companion noticed: a creature, an item on the ground or a block.</summary>
public sealed record Find(FindKind Kind, Entity? Entity, BlockPos? Block, string NameKey)
{
    /// <summary>Where it can stand next to it.</summary>
    public Vec3d? Ground { get; init; }

    public Vec3d Place => Ground ?? Entity?.Pos.XYZ ?? Block!.ToVec3d().Add(0.5, 0, 0.5);

    public string NameIn(string language) => Lang.GetMatchingL(language, NameKey);

    public static string NameKeyOf(CollectibleObject thing) => $"{thing.Code.Domain}:{(thing.ItemClass == EnumItemClass.Block ? "block" : "item")}-{thing.Code.Path}";

    public static string NameKeyOf(Entity creature) => $"{creature.Code.Domain}:item-creature-{creature.Code.Path}";
}

/// <summary>Finds things around a companion. Only runs on the server.</summary>
public class CompanionSenses
{
    private enum BlockGroup : byte { None, Mushroom, Bush, Resin, Ore, Loose, Hive, Egg, Grubs }

    /// <summary>How deep an animal can smell ore.</summary>
    private const int OreDepth = 8;

    private const int Below = 9, Above = 8;

    /// <summary>Hives hang high in the trees.</summary>
    private const int HiveAbove = 20;

    /// <summary>Two finds of one kind nearer than this are the same one.</summary>
    private const double SamePlace = 7;

    /// <summary>It does not tell about the same place again for 30 minutes.</summary>
    private const int RememberMs = 30 * 60 * 1000;

    private readonly CompanionBehavior companion;
    private readonly EntityAgent animal;
    private readonly IWorldAccessor world;
    private readonly List<(FindKind Kind, Vec3d Place, long UntilMs)> known = new();

    public CompanionSenses(CompanionBehavior companion, EntityAgent animal)
    {
        this.companion = companion;
        this.animal = animal;
        world = animal.World;
    }

    /// <summary>From 10 to 32 blocks.</summary>
    public int Radius => 10 + (int)(companion.Data[Trait.Sense] * 0.22);

    /// <summary>Farther away from every player the game lets animals stand still, so nobody could hunt there.</summary>
    public const int FarthestFromPlayers = 115;

    /// <summary>
    /// How far it smells and hears animals, their trails and dead ones: much farther than it notices things on the ground. Depends on
    /// its kind, its sense, the perk PredatorsScent and the setting ScentRange.
    /// </summary>
    public int ScentRange
    {
        get
        {
            double range = companion.Species.Scent * (0.5 + companion.Data[Trait.Sense] / 200) * companion.Module!.Config.ScentRange / 100;
            if (companion.Has(PerkId.PredatorsScent)) range *= 1.5;
            return Math.Max(Radius, (int)Math.Min(range, FarthestFromPlayers));
        }
    }

    /// <summary>The nearest thing of this kind that it did not tell about yet.</summary>
    public Find? Nearest(FindKind kind, int radius)
    {
        if (animal.Pos.Dimension != 0) return null;
        long now = world.ElapsedMilliseconds;
        known.RemoveAll(place => place.UntilMs < now);
        int noseRadius = companion.Has(PerkId.PredatorsScent) ? radius * 3 / 2 : radius, foodRadius = companion.Has(PerkId.NaturalForager) ? radius * 3 / 2 : radius;
        bool IsNew(FindKind found, Vec3d place) => !known.Exists(old => old.Kind == found && old.Place.DistanceTo(place) < SamePlace);
        // Worms and fish are nearly everywhere, so it only tells about them when it is asked for them.
        bool Wants(FindKind wanted) => (kind == wanted || (kind == FindKind.Anything && wanted is not (FindKind.Worms or FindKind.Fish or FindKind.Carcasses))) && companion.Species.CanSeek(wanted);

        // Asked for animals it smells far into the land. On its own it only tells about those nearby, or it would never stop.
        if (kind is FindKind.Danger or FindKind.Animals or FindKind.Carcasses) noseRadius = Math.Max(noseRadius, ScentRange);

        var finds = new List<Find?>();
        if (Wants(FindKind.Food)) finds.Add(NearestEntity(foodRadius, FindKind.Food, other => other is EntityItem item && IsFood(item) && IsNew(FindKind.Food, other.Pos.XYZ)));
        if (Wants(FindKind.Danger)) finds.Add(NearestEntity(noseRadius, FindKind.Danger, other => CompanionMind.IsHostileKind(other) && IsWild(other) && IsNew(FindKind.Danger, other.Pos.XYZ)));
        if (Wants(FindKind.Animals)) finds.Add(NearestEntity(noseRadius, FindKind.Animals, other => IsAnimal(other) && !CompanionMind.IsHostileKind(other) && IsWild(other) && IsNew(FindKind.Animals, other.Pos.XYZ)));
        if (Wants(FindKind.Worms)) finds.Add(WormGround(radius, place => IsNew(FindKind.Worms, place)));
        if (Wants(FindKind.Fish)) finds.Add(FishNearShore(radius, place => IsNew(FindKind.Fish, place)));
        if (Wants(FindKind.Carcasses)) finds.Add(Carcass(noseRadius, other => IsNew(FindKind.Carcasses, other.Pos.XYZ)));
        if (Wants(FindKind.Food) || Wants(FindKind.Resin) || Wants(FindKind.Hives) || Wants(FindKind.Eggs) || Wants(FindKind.Worms) || (Wants(FindKind.Ore) && companion.Module!.Config.FindOres))
        {
            finds.Add(NearestBlock(Wants(FindKind.Food) ? foodRadius : radius, group => group switch
            {
                BlockGroup.Mushroom or BlockGroup.Bush => Wants(FindKind.Food),
                BlockGroup.Resin => Wants(FindKind.Resin),
                BlockGroup.Ore => Wants(FindKind.Ore) && companion.Module!.Config.FindOres,
                BlockGroup.Hive => Wants(FindKind.Hives),
                BlockGroup.Egg => Wants(FindKind.Eggs),
                BlockGroup.Grubs => Wants(FindKind.Worms),
                _ => false
            }, place => IsNew(KindOf(place), place.ToVec3d().Add(0.5, 0, 0.5))));
        }
        return finds.Where(find => find != null).MinBy(find => find!.Place.SquareDistanceTo(animal.Pos.XYZ));
    }

    /// <summary>The nearest thing it can pick up for its owner.</summary>
    /// <param name="like">Only more of this, because it already has some in its mouth.</param>
    /// <param name="only">Only things of this kind.</param>
    public Find? NearestToCarry(int radius, IPlayer owner, ItemStack? like, FindKind only, System.Func<Vec3d, bool> isPossible)
    {
        if (companion.Has(PerkId.NaturalForager)) radius = radius * 3 / 2;
        bool IsWantedItem(ItemStack? stack) => only switch
        {
            FindKind.Food => stack?.Collectible.NutritionProps != null || companion.Species.Eats(stack),
            FindKind.Resin => stack?.Collectible.Code.Path == "resin",
            FindKind.Ore => stack?.Collectible.Code.Path is { } path && (path.StartsWith("nugget-") || path.StartsWith("ore-")),
            FindKind.Worms => stack?.Collectible.Code.Path is { } path && (path.StartsWith("creature-earthworm") || path.StartsWith("insect-")),
            FindKind.Hives => stack?.Collectible.Code.Path == "honeycomb",
            FindKind.Eggs => stack?.Collectible.Code.Path.StartsWith("egg-") == true,
            FindKind.Fish => stack?.Collectible.Code.Path.StartsWith("fishraw-") == true,
            FindKind.Carcasses => false,
            _ => true
        };
        bool IsWantedGroup(BlockGroup group) => only switch
        {
            FindKind.Food => group is BlockGroup.Mushroom or BlockGroup.Bush,
            FindKind.Resin => group == BlockGroup.Resin,
            FindKind.Ore => group == BlockGroup.Loose,
            FindKind.Worms => group == BlockGroup.Grubs,
            FindKind.Hives => group == BlockGroup.Hive,
            FindKind.Eggs => group == BlockGroup.Egg,
            FindKind.Fish or FindKind.Carcasses => false,
            _ => group is BlockGroup.Mushroom or BlockGroup.Bush or BlockGroup.Loose
        };
        if (animal.Pos.Dimension != 0) return null;
        bool Fits(ItemStack? stack) => stack != null && (like == null || like.Equals(world, stack, GlobalConstants.IgnoredStackAttributes));
        bool IsNearPlayer(Entity item) => world.AllOnlinePlayers.Any(player => player.Entity is { } entity && entity.Pos.Dimension == item.Pos.Dimension && entity.Pos.DistanceTo(item.Pos) < 4);

        var item = NearestEntity(radius, FindKind.Anything, other => other is EntityItem { Alive: true } lying && Fits(lying.Itemstack) && IsWantedItem(lying.Itemstack) && !IsNearPlayer(other) && isPossible(other.Pos.XYZ) && MayTake(owner, other.Pos.AsBlockPos, EnumBlockAccessFlags.Use));
        var block = NearestBlock(radius, IsWantedGroup, place => isPossible(place.ToVec3d().Add(0.5, 0, 0.5))
            && (only != FindKind.Ore || world.BlockAccessor.GetBlock(place).Code.Path.StartsWith("looseores-"))
            && (only != FindKind.Hives || companion.Module!.HasHoney(place))
            && MayTake(owner, place, GroupOf(place) is BlockGroup.Bush or BlockGroup.Resin or BlockGroup.Hive or BlockGroup.Egg ? EnumBlockAccessFlags.Use : EnumBlockAccessFlags.BuildOrBreak)
            && (like == null || Fits(DropOf(place))));
        var other = only switch
        {
            FindKind.Worms when Fits(WormStack(1)) => WormGround(radius, place => isPossible(place) && MayTake(owner, place.AsBlockPos, EnumBlockAccessFlags.Use)),
            FindKind.Fish => FishNearShore(radius, place => isPossible(place) && MayTake(owner, place.AsBlockPos, EnumBlockAccessFlags.Use), fish => Fits(FishStack(fish))),
            FindKind.Carcasses when like == null => Carcass(Math.Max(radius, ScentRange / 2), dead => companion.Module!.CanBring(dead) && !IsNearPlayer(dead) && isPossible(dead.Pos.XYZ) && MayTake(owner, dead.Pos.AsBlockPos, EnumBlockAccessFlags.Use)),
            _ => null
        };
        return new[] { item, block, other }.Where(find => find != null).MinBy(find => find!.Place.SquareDistanceTo(animal.Pos.XYZ));
    }

    /// <summary>For a ping: what can be fetched from exactly this place.</summary>
    public Find? ToCarryAt(Vec3d place, IPlayer owner)
    {
        if (world.GetNearestEntity(place, 1.5f, 1.5f, other => other is EntityItem { Alive: true }) is { } item) return Of(FindKind.Anything, item);
        foreach (var block in new[] { place.AsBlockPos, place.AddCopy(0, -0.1, 0).AsBlockPos })
        {
            var group = GroupOf(block);
            if (group is not (BlockGroup.Mushroom or BlockGroup.Bush or BlockGroup.Loose) || (group == BlockGroup.Bush && RipeBush(block) == null)) continue;
            if (MayTake(owner, block, group == BlockGroup.Bush ? EnumBlockAccessFlags.Use : EnumBlockAccessFlags.BuildOrBreak)) return Of(block, group);
        }
        return null;
    }

    public void Remember(Find find) => known.Add((find.Kind, find.Entity?.Pos.XYZ ?? find.Block!.ToVec3d().Add(0.5, 0, 0.5), world.ElapsedMilliseconds + RememberMs));

    /// <summary>In hills the prey is often far above or below.</summary>
    private static float HeightOf(float radius) => Math.Max(24, radius / 2);

    /// <summary>A small wild animal for itself, not bred by players and not on a claim.</summary>
    public Entity? NearestPrey(float radius) => PreyAround(radius, onOrder: false).FirstOrDefault();

    /// <summary>The animals it may hunt. Hurt ones come first, dangerous ones last, otherwise the nearest.</summary>
    public IEnumerable<Entity> PreyAround(float radius, bool onOrder)
    {
        if (!onOrder && companion.Has(PerkId.PredatorsScent)) radius *= 1.5f;
        return world.GetEntitiesAround(animal.Pos.XYZ, radius, HeightOf(radius), other => other is EntityAgent { Alive: true } && IsLivingAnimal(other) && companion.Species.Hunts(other.Code, onOrder) && MayHunt(other) && IsNearPlayers(other))
            .OrderBy(other => other.Pos.DistanceTo(animal.Pos) > Close).ThenByDescending(other => onOrder && Trails.IsHurt(other)).ThenBy(IsDangerous).ThenBy(other => other.Pos.SquareDistanceTo(animal.Pos));
    }

    /// <summary>It looks here first, and only then farther away.</summary>
    private const double Close = 32;

    public bool IsNearPlayers(Entity other) => world.NearestPlayer(other.Pos.X, other.Pos.Y, other.Pos.Z)?.Entity is { } player && player.Pos.HorDistanceTo(other.Pos) < FarthestFromPlayers;

    /// <summary>More than this many times its own weight is hard for a companion: elks, moose and musk oxen.</summary>
    private const float HeavyPrey = 2.5f;

    private bool IsDangerous(Entity other) => CompanionMind.IsHostileKind(other) || other.Properties.Weight > animal.Properties.Weight * HeavyPrey;

    /// <summary>Animals to ride belong to somebody, and so does one that a player is taming right now.</summary>
    private static bool IsSomebodys(Entity other) => other.HasBehavior("ownable") || other.HasBehavior("rideable") || other.GetBehavior<CompanionBehavior>() is { Data.Taming: > 0 };

    public bool MayHunt(Entity other) => IsWild(other) && !IsSomebodys(other) && (CompanionMind.IsHostileKind(other) || world.Claims.Get(other.Pos.AsBlockPos) is not { Length: > 0 });

    public static bool IsAnimal(Entity other) => other is EntityAgent { Alive: true } and not EntityPlayer && (other.Properties.Attributes?["creatureDiet"].Exists == true || CompanionMind.IsHostileKind(other));

    /// <summary>Animals of nature, no drifters and no machines.</summary>
    public static bool IsLivingAnimal(Entity other) => other is not EntityPlayer && other.Properties.Attributes?["creatureDiet"].Exists == true;

    public static bool IsWild(Entity other) => other is EntityAgent { Alive: true } and not EntityPlayer && other.WatchedAttributes.GetInt("generation") == 0 && other.GetBehavior<CompanionBehavior>()?.Data.IsTame != true;

    private bool IsFood(EntityItem item) => item is { Alive: true, Itemstack: { } stack } && (stack.Collectible.NutritionProps != null || companion.Species.Eats(stack));

    private bool MayTake(IPlayer owner, BlockPos place, EnumBlockAccessFlags access) => world.Claims.TestAccess(owner, place, access) == EnumWorldAccessResponse.Granted;

    // ---- Memory ----

    /// <summary>With the perk ResourceMemory it keeps places in mind where something grows again or is left.</summary>
    public void Memorize(Find find)
    {
        if (find.Block is not { } place || !companion.Has(PerkId.ResourceMemory)) return;
        CompanionMemory.Add(companion.Data, find.Kind, place, find.NameKey, world.Calendar.TotalHours, world.Calendar.HoursPerDay);
    }

    /// <summary>The nearest place it remembers where there is probably something again.</summary>
    public Find? Recall(FindKind wanted, double radius)
    {
        if (!companion.Has(PerkId.ResourceMemory) || animal.Pos.Dimension != 0) return null;
        foreach (var old in CompanionMemory.Read(companion.Data, world.Calendar.TotalHours).Where(old => wanted == FindKind.Anything || old.Kind == wanted).OrderBy(old => old.Place.DistanceTo(animal.Pos.AsBlockPos)))
        {
            if (old.Place.DistanceTo(animal.Pos.AsBlockPos) > radius) break;
            var found = new Find(old.Kind, null, old.Place, old.NameKey);
            if (known.Exists(told => told.Kind == old.Kind && told.Place.DistanceTo(old.Place.ToVec3d()) < SamePlace)) continue;
            if (world.BlockAccessor.GetChunkAtBlockPos(old.Place) == null) return found; // Nobody is there to check, so it goes by its memory.
            var group = GroupOf(old.Place);
            if (group == BlockGroup.Bush && RipeBush(old.Place) == null) continue; // Not ripe yet.
            if (group != BlockGroup.None && KindOf(group) == old.Kind) return found;
            CompanionMemory.Forget(companion.Data, old.Place, world.Calendar.TotalHours);
        }
        return null;
    }

    // ---- Taking it ----

    /// <summary>Takes what lies or grows there. Returns what fits into the mouth, the rest stays on the ground. Null if it is gone.</summary>
    public ItemStack? Take(Find find, int most)
    {
        if (find.Entity is EntityItem item)
        {
            if (!item.Alive || item.Itemstack is not { StackSize: > 0 } lying) return null;
            var part = lying.Clone();
            part.StackSize = Math.Min(most, lying.StackSize);
            lying.StackSize -= part.StackSize;
            if (lying.StackSize <= 0) item.Die(EnumDespawnReason.PickedUp);
            else item.WatchedAttributes.MarkPathDirty("itemstack");
            return part;
        }
        if (find is { Kind: FindKind.Carcasses, Entity: { } dead }) return ItemCarcass.IsWhole(dead) && world.GetEntityById(dead.EntityId) != null ? ItemCarcass.PickUp(dead) : null;
        if (find is { Kind: FindKind.Fish, Entity: { } fish }) return Catch(fish);
        if (find.Block is not { } place) return null;
        var group = GroupOf(place);
        if (find.Kind == FindKind.Worms && group == BlockGroup.None) return DigWorms(place, most);

        ItemStack[] drops;
        if (group == BlockGroup.Bush)
        {
            if (RipeBush(place) is not { } bush) return null;
            drops = bush.GetRipeDrops(null) ?? [];

            // The same that happens when a player picks the berries.
            bush.BState.Growthstate = EnumFruitingBushGrowthState.Mature;
            bush.BState.TransitionHoursLeft = bush.GetHoursForNextStage();
            bush.Blockentity.MarkDirty(true);
            world.PlaySoundAt(bush.HarvestableSound, place, 0);
        }
        else if (group == BlockGroup.Resin)
        {
            // Raccoons climb. The tree makes new resin after some days, as when a player takes it.
            var tree = world.BlockAccessor.GetBlock(place);
            if (world.GetItem(new AssetLocation("game:resin")) is not { } resin || world.GetBlock(tree.CodeWithVariant("type", "resinharvested")) is not { } harvested) return null;
            world.BlockAccessor.SetBlock(harvested.Id, place);
            world.PlaySoundAt(new AssetLocation("sounds/block/leafy-picking"), place, 0);
            drops = [new ItemStack(resin)];
        }
        else if (group == BlockGroup.Hive)
        {
            // The hive stays, so the bees can still settle in a skep and there is honey again after some days.
            if (!companion.Module!.HasHoney(place) || world.GetItem(new AssetLocation("game:honeycomb")) is not { } honey) return null;
            companion.Module.TakeHoney(place);
            world.PlaySoundAt(new AssetLocation("game:sounds/creature/beehive-wild"), place, 0);
            drops = [new ItemStack(honey, 1 + world.Rand.Next(3))];
            companion.GetStung();
        }
        else if (group == BlockGroup.Grubs && world.GetBlock(new AssetLocation(world.BlockAccessor.GetBlock(place).Code.ToString().Replace("termitemound-", "termitemound-harvested-"))) is BlockTermiteMound opened)
        {
            // The termites build their mound up again.
            drops = world.BlockAccessor.GetBlock(place).GetDrops(world, place, null) ?? [];
            world.BlockAccessor.SetBlock(opened.Id, place);
            world.PlaySoundAt(new AssetLocation("game:sounds/block/dirt"), place, 0);
        }
        else if (group is BlockGroup.Mushroom or BlockGroup.Loose or BlockGroup.Egg or BlockGroup.Grubs)
        {
            drops = world.BlockAccessor.GetBlock(place).GetDrops(world, place, null) ?? [];
            world.BlockAccessor.SetBlock(0, place);
            world.BlockAccessor.TriggerNeighbourBlockUpdate(place);
        }
        else return null;

        ItemStack? taken = null;
        foreach (var drop in drops.Where(drop => drop is { StackSize: > 0 }))
        {
            if (taken == null)
            {
                taken = drop.Clone();
                taken.StackSize = Math.Min(most, drop.StackSize);
                drop.StackSize -= taken.StackSize;
            }
            if (drop.StackSize > 0) world.SpawnItemEntity(drop, place.ToVec3d().Add(0.5, 0.2, 0.5));
        }
        return taken;
    }

    // ---- Worms, fish and dead animals ----

    /// <summary>The game counts worms for squares of this size.</summary>
    private const int WormSquare = 3;

    private ItemStack? WormStack(int amount) => world.GetItem(new AssetLocation("game:creature-earthworm")) is { } worm ? new ItemStack(worm, amount) : null;

    /// <summary>
    /// The nearest soil with worms. It is the same supply that players get worms from with the worm grunter: none in frozen or poor
    /// ground, and where somebody took them it needs a week to recover.
    /// </summary>
    private Find? WormGround(int radius, System.Func<Vec3d, bool> isPossible)
    {
        if (world.Api.ModLoader.GetModSystem<ModSystemWormGrunting>() is not { } worms) return null;
        var here = animal.Pos.AsBlockPos;
        var squares = new List<BlockPos>();
        for (int x = here.X - radius; x <= here.X + radius; x += WormSquare)
        {
            for (int z = here.Z - radius; z <= here.Z + radius; z += WormSquare)
            {
                var middle = new BlockPos(x / WormSquare * WormSquare + 1, here.Y, z / WormSquare * WormSquare + 1, 0);
                if (middle.DistanceTo(here) <= radius) squares.Add(middle);
            }
        }
        foreach (var ground in squares.OrderBy(square => square.DistanceTo(here)))
        {
            if (world.BlockAccessor.GetMapChunkAtBlockPos(ground) == null) continue;
            ground.Y = world.BlockAccessor.GetRainMapHeightAt(ground);
            if (Math.Abs(ground.Y - here.Y) > Below || world.BlockAccessor.GetBlock(ground) is not { Fertility: > 100 } soil || !CompanionWork.IsSoil(soil)) continue;
            var place = ground.ToVec3d().Add(0.5, 1, 0.5);
            if (isPossible(place) && worms.GetEarthWormAmount(ground) >= 1) return new Find(FindKind.Worms, null, ground, "game:item-creature-earthworm") { Ground = place };
        }
        return null;
    }

    /// <summary>For itself, not on claims.</summary>
    public Find? WormsToEat(int radius) => animal.Pos.Dimension != 0 ? null : WormGround(radius, place => world.Claims.Get(place.AsBlockPos) is not { Length: > 0 });

    public static bool IsGrass(Block block) => block.Variant["tallgrass"] is { } height && height != "eaten" && block.Variant["cover"] == "free";

    /// <summary>The nearest tall grass that it may eat, not on claims of others.</summary>
    public BlockPos? GrassToEat(int radius, System.Func<BlockPos, bool> isAllowed)
    {
        var here = animal.Pos.AsBlockPos;
        var found = new List<BlockPos>();
        world.BlockAccessor.WalkBlocks(here.AddCopy(-radius, -3, -radius), here.AddCopy(radius, 3, radius), (block, x, y, z) =>
        {
            if (IsGrass(block)) found.Add(new BlockPos(x, y, z, here.dimension));
        }, centerOrder: false);
        return found.OrderBy(place => place.DistanceTo(here)).Take(8).FirstOrDefault(isAllowed);
    }

    private ItemStack? DigWorms(BlockPos ground, int most)
    {
        if (world.Api.ModLoader.GetModSystem<ModSystemWormGrunting>() is not { } worms || worms.GetEarthWormAmount(ground) is var there && there < 1) return null;
        int amount = Math.Min(Math.Min(most, (int)there), 1 + world.Rand.Next(3));
        worms.AddHarvest(ground, amount);
        return WormStack(amount);
    }

    /// <summary>How far it reaches into the water.</summary>
    private const int FishingReach = 2;

    private const double FishGetsAway = 4;

    private bool IsFish(Entity other) => other is EntityAgent { Alive: true } && other.Code.Path.StartsWith("fish-") && other.Swimming
        && other.Properties.CollisionBoxSize.X <= (companion.Species.Size switch { AnimalSize.Small => 0.7, AnimalSize.Medium => 1, _ => 10 });

    /// <summary>The nearest fish that swims close to a place where it can stand.</summary>
    private Find? FishNearShore(int radius, System.Func<Vec3d, bool> isPossible, System.Func<Entity, bool>? fits = null)
    {
        foreach (var fish in world.GetEntitiesAround(animal.Pos.XYZ, radius, Below, IsFish).OrderBy(other => other.Pos.SquareDistanceTo(animal.Pos)))
        {
            if (fits?.Invoke(fish) != false && Shore(fish) is { } shore && isPossible(shore)) return Of(FindKind.Fish, fish) with { Ground = shore };
        }
        return null;
    }

    private Vec3d? Shore(Entity fish)
    {
        var blocks = world.BlockAccessor;
        var middle = fish.Pos.AsBlockPos;
        Vec3d? best = null;
        for (int x = -FishingReach; x <= FishingReach; x++)
        {
            for (int z = -FishingReach; z <= FishingReach; z++)
            {
                for (int y = 0; y <= 3; y++)
                {
                    var place = middle.AddCopy(x, y, z);
                    if (blocks.GetBlock(place, BlockLayersAccess.Fluid).IsLiquid() || !blocks.GetBlock(place.DownCopy()).SideSolid[BlockFacing.UP.Index] || blocks.GetBlock(place).GetCollisionBoxes(blocks, place) is { Length: > 0 }) continue;
                    var stand = place.ToVec3d().Add(0.5, 0, 0.5);
                    if (best == null || stand.SquareDistanceTo(fish.Pos.XYZ) < best.SquareDistanceTo(fish.Pos.XYZ)) best = stand;
                }
            }
        }
        return best;
    }

    private ItemStack? FishStack(Entity fish) => fish.Properties.Drops?.FirstOrDefault()?.ResolvedItemstack?.Clone();

    /// <summary>Fish are quick: it catches about every second one, more often with agility.</summary>
    private ItemStack? Catch(Entity fish)
    {
        world.PlaySoundAt(new AssetLocation("game:sounds/environment/smallsplash"), fish, null, true, 16);
        companion.Learn(Trait.Agility, 0.5);
        if (!fish.Alive || fish.Pos.DistanceTo(animal.Pos) > FishGetsAway || world.Rand.NextDouble() > 0.5 + companion.Data[Trait.Agility] * 0.004 || FishStack(fish) is not { } caught) return null;
        fish.Die(EnumDespawnReason.PickedUp);
        caught.StackSize = 1;
        return caught;
    }

    private Find? Carcass(int radius, System.Func<Entity, bool> fits)
        => world.GetEntitiesAround(animal.Pos.XYZ, radius, HeightOf(radius), other => ItemCarcass.IsWhole(other) && fits(other)).MinBy(other => other.Pos.SquareDistanceTo(animal.Pos)) is { } dead ? Of(FindKind.Carcasses, dead) : null;

    // ---- Looking ----

    private Find? NearestEntity(int radius, FindKind kind, ActionConsumable<Entity> matches)
        => world.GetNearestEntity(animal.Pos.XYZ, radius, Math.Min(radius, kind is FindKind.Danger or FindKind.Animals ? HeightOf(radius) : 10), matches) is { } entity ? Of(kind, entity) : null;

    private static Find Of(FindKind kind, Entity entity) => new(kind, entity, null, entity is EntityItem { Itemstack: { } stack } ? Find.NameKeyOf(stack.Collectible) : Find.NameKeyOf(entity));

    private Find? NearestBlock(int radius, System.Func<BlockGroup, bool> wanted, System.Func<BlockPos, bool> isPossible)
    {
        var groups = Groups(world.Api);
        var here = animal.Pos.AsBlockPos;
        var found = new List<(double Distance, BlockPos Place, BlockGroup Group)>();
        world.BlockAccessor.WalkBlocks(here.AddCopy(-radius, -Below, -radius), here.AddCopy(radius, wanted(BlockGroup.Hive) ? HiveAbove : Above, radius), (block, x, y, z) =>
        {
            var group = groups[block.Id];
            if (group == BlockGroup.None || !wanted(group)) return;
            double distance = here.DistanceSqTo(x, y, z);
            if (y > here.Y + Above && group != BlockGroup.Hive) return;
            if (distance <= radius * radius) found.Add((distance, new BlockPos(x, y, z, 0), group));
        });

        // The checks cost more than the distance, so they only run until one fits.
        foreach (var (_, place, group) in found.OrderBy(find => find.Distance).Take(200))
        {
            if ((group == BlockGroup.Bush && RipeBush(place) == null) || !isPossible(place)) continue;
            if (Of(place, group) is { } find) return find;
        }
        return null;
    }

    private Find? Of(BlockPos place, BlockGroup group)
    {
        var block = world.BlockAccessor.GetBlock(place);
        string name = group switch
        {
            BlockGroup.Resin => "game:item-resin",
            BlockGroup.Bush or BlockGroup.Mushroom => Find.NameKeyOf(block),
            BlockGroup.Ore => "game:block-" + block.Code.Path,
            _ => Find.NameKeyOf(block)
        };
        var ground = group switch
        {
            BlockGroup.Ore => SurfaceAbove(place),
            BlockGroup.Resin or BlockGroup.Hive => FootOfTree(place),
            _ => place.ToVec3d().Add(0.5, 0, 0.5)
        };
        return ground == null ? null : new Find(KindOf(group), null, place, name) { Ground = ground };
    }

    /// <summary>Where the animal can stand above ore. Null if it lies too deep.</summary>
    private Vec3d? SurfaceAbove(BlockPos ore)
    {
        var place = ore.UpCopy();
        for (int step = 0; step < OreDepth; step++, place.Up())
        {
            var block = world.BlockAccessor.GetBlock(place);
            if (!block.SideSolid[BlockFacing.UP.Index] && !world.BlockAccessor.GetBlock(place, BlockLayersAccess.Fluid).IsLiquid()) return place.ToVec3d().Add(0.5, 0, 0.5);
        }
        return null;
    }

    private Vec3d FootOfTree(BlockPos resin)
    {
        var place = resin.Copy();
        for (int step = 0; step < HiveAbove + Below && world.BlockAccessor.GetBlock(place.DownCopy()).BlockMaterial is EnumBlockMaterial.Wood or EnumBlockMaterial.Air or EnumBlockMaterial.Leaves or EnumBlockMaterial.Plant or EnumBlockMaterial.Other; step++) place.Down();
        return place.ToVec3d().Add(0.5, 0, 0.5);
    }

    private BEBehaviorFruitingBush? RipeBush(BlockPos place)
        => world.BlockAccessor.GetBlockEntity(place)?.GetBehavior<BEBehaviorFruitingBush>() is { BState.Growthstate: EnumFruitingBushGrowthState.Ripe } bush ? bush : null;

    private ItemStack? DropOf(BlockPos place)
    {
        if (GroupOf(place) == BlockGroup.Resin) return world.GetItem(new AssetLocation("game:resin")) is { } resin ? new ItemStack(resin) : null;
        if (GroupOf(place) == BlockGroup.Hive) return world.GetItem(new AssetLocation("game:honeycomb")) is { } honey ? new ItemStack(honey) : null;
        if (RipeBush(place) != null) return world.BlockAccessor.GetBlock(place).GetBehavior<BlockBehaviorFruitingBush>()?.harvestedStacks?.FirstOrDefault()?.ResolvedItemstack;
        return world.BlockAccessor.GetBlock(place).GetDrops(world, place, null)?.FirstOrDefault();
    }

    private FindKind KindOf(BlockPos place) => KindOf(GroupOf(place));

    private static FindKind KindOf(BlockGroup group) => group switch
    {
        BlockGroup.Mushroom or BlockGroup.Bush => FindKind.Food,
        BlockGroup.Resin => FindKind.Resin,
        BlockGroup.Ore => FindKind.Ore,
        BlockGroup.Hive => FindKind.Hives,
        BlockGroup.Egg => FindKind.Eggs,
        BlockGroup.Grubs => FindKind.Worms,
        _ => FindKind.Anything
    };

    private BlockGroup GroupOf(BlockPos place) => Groups(world.Api)[world.BlockAccessor.GetBlock(place).Id];

    /// <summary>Worked out once for all blocks of the game and of other mods, because a search looks at many thousand of them.</summary>
    private static BlockGroup[] Groups(ICoreAPI api) => ObjectCacheUtil.GetOrCreate(api, "trkscompanions-blockgroups", () =>
    {
        var groups = new BlockGroup[api.World.Blocks.Count];
        foreach (var block in api.World.Blocks.Where(block => block?.Code != null && block.Id < groups.Length)) groups[block.Id] = GroupOf(block);
        return groups;
    });

    private static BlockGroup GroupOf(Block block)
    {
        string path = block.Code.Path;
        if (block is BlockMushroom && path.EndsWith("-normal")) return BlockGroup.Mushroom;
        if (block.HasBehavior<BlockBehaviorFruitingBush>()) return BlockGroup.Bush;
        if (path.StartsWith("log-resin-")) return BlockGroup.Resin;
        if (path.StartsWith("looseores-") || path.StartsWith("looseflints-") || path.StartsWith("loosestick-")) return BlockGroup.Loose;
        if (path.StartsWith("wildbeehive-")) return BlockGroup.Hive; // Skeps and boxes belong to players.
        if (path.StartsWith("egg-") && !path.EndsWith("-broken")) return BlockGroup.Egg; // Lying around. In a henbox they are safe.
        if (path.StartsWith("rottenlog-") || (path.StartsWith("termitemound-") && !path.StartsWith("termitemound-harvested"))) return BlockGroup.Grubs;
        return block.BlockMaterial == EnumBlockMaterial.Ore && path.StartsWith("ore-") && !path.StartsWith("ore-flint") ? BlockGroup.Ore : BlockGroup.None;
    }
}
