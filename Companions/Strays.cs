using System;
using System.Collections.Generic;
using System.Linq;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;
using Vintagestory.GameContent;

namespace TrksCompanions;

/// <summary>
/// Young animals without parents. A companion notices them and tells its owner, who has to go there and take them in. Some lost
/// their parents in the world, and now and then a new one turns up.
/// </summary>
public sealed class Strays
{
    public const int EveryMs = 20000;

    /// <summary>A young one is alone if no adult of its kind is nearer than this.</summary>
    private const float ParentsWithin = 30;

    private const float NoticedWithin = 40, HoursToFind = 72, OnlyOneWithin = 80;

    private const int NearestPlace = 22, FarthestPlace = 34, Tries = 12;

    private readonly ICoreServerAPI api;
    private readonly CompanionModule module;

    // Who already heard about which one.
    private readonly HashSet<(string OwnerUid, long EntityId)> told = new();
    private double lastDays = -1;

    public Strays(ICoreServerAPI api, CompanionModule module)
    {
        this.api = api;
        this.module = module;
    }

    public void Update()
    {
        double now = api.World.Calendar.TotalDays, passed = lastDays < 0 ? 0 : Math.Clamp(now - lastDays, 0, 1);
        lastDays = now;
        if (!module.IsOn) return;
        foreach (var player in api.World.AllOnlinePlayers.OfType<IServerPlayer>().Where(player => player is { ConnectionState: EnumClientState.Playing, Entity.Alive: true }))
        {
            if (Scout(player) is not { } scout) continue;
            if (module.Config.StrayDays > 0 && api.World.Rand.NextDouble() < passed / module.Config.StrayDays) Appear(player, anyClimate: false);
            Report(player, scout);
        }
    }

    /// <summary>The companion that is with its owner and has nothing more important to do.</summary>
    private CompanionBehavior? Scout(IServerPlayer player)
        => module.Of(player.PlayerUID).Where(companion => !companion.Species.IsYoung && !companion.Data.IsBadlyHurt && !companion.Data.IsWaitingAsleep && companion.entity.Pos.Dimension == 0 && companion.entity.Pos.DistanceTo(player.Entity.Pos) < 30)
            .MaxBy(companion => companion.Data[Trait.Sense]);

    private static bool IsYoungAndWild(Entity other) => other is { Alive: true } && other.GetBehavior<CompanionBehavior>() is { Species.IsYoung: true, Data.IsTame: false, IsUsedToPeople: false };

    private bool HasParents(Entity young)
    {
        string kind = young.GetBehavior<CompanionBehavior>()!.Species.Kind;
        return api.World.GetNearestEntity(young.Pos.XYZ, ParentsWithin, 12, other => other.Alive && other.GetBehavior<CompanionBehavior>() is { Species.IsYoung: false, Data.IsTame: false } adult && adult.Species.Kind == kind) != null;
    }

    private void Report(IServerPlayer player, CompanionBehavior scout)
    {
        var young = api.World.GetEntitiesAround(scout.entity.Pos.XYZ, NoticedWithin, 20, other => IsYoungAndWild(other) && !told.Contains((player.PlayerUID, other.EntityId)))
            .Where(other => other.GetBehavior<CompanionBehavior>()!.IsStray || !HasParents(other)).MinBy(other => other.Pos.SquareDistanceTo(scout.entity.Pos));
        if (young == null) return;
        told.Add((player.PlayerUID, young.EntityId));
        var stray = young.GetBehavior<CompanionBehavior>()!;
        if (!stray.IsStray) stray.Data.StrayUntil = api.World.Calendar.TotalHours + HoursToFind;
        module.ReportFind(scout, new Find(FindKind.Animals, young, null, Find.NameKeyOf(young)), isQuiet: false, "companion-notice-stray");
    }

    /// <summary>Lets one turn up near this player.</summary>
    /// <param name="anyClimate">For tests by admins. Otherwise only where its kind lives.</param>
    /// <returns>False if there is no good place.</returns>
    public bool Appear(IServerPlayer player, bool anyClimate)
    {
        var middle = player.Entity.Pos.AsBlockPos;
        if (middle.dimension != 0 || (!anyClimate && api.World.GetNearestEntity(player.Entity.Pos.XYZ, OnlyOneWithin, 40, IsYoungAndWild) != null)) return false;
        for (int i = 0; i < Tries; i++)
        {
            double angle = api.World.Rand.NextDouble() * Math.PI * 2, distance = NearestPlace + api.World.Rand.NextDouble() * (FarthestPlace - NearestPlace);
            var place = middle.AddCopy((int)(Math.Cos(angle) * distance), 0, (int)(Math.Sin(angle) * distance));
            if (api.World.BlockAccessor.GetChunkAtBlockPos(place) == null) continue;
            place.Y = api.World.BlockAccessor.GetRainMapHeightAt(place.X, place.Z) + 1;
            if (Math.Abs(place.Y - middle.Y) > 16 || !IsGoodGround(place) || KindFor(place, anyClimate) is not { } type) continue;
            var young = api.World.ClassRegistry.CreateEntity(type);
            young.Pos.SetPos(place.X + 0.5, place.Y, place.Z + 0.5);
            young.Attributes.SetString("origin", "trkscompanions");
            api.World.SpawnEntity(young);
            if (young.GetBehavior<CompanionBehavior>() is { } stray) stray.Data.StrayUntil = api.World.Calendar.TotalHours + HoursToFind;
            return true;
        }
        return false;
    }

    /// <summary>On the surface, dry and not on anybody's land.</summary>
    private bool IsGoodGround(BlockPos place)
    {
        var blocks = api.World.BlockAccessor;
        return blocks.GetBlock(place.DownCopy()).SideSolid[BlockFacing.UP.Index] && blocks.GetBlock(place).CollisionBoxes is not { Length: > 0 } && !blocks.GetBlock(place, BlockLayersAccess.Fluid).IsLiquid()
            && api.World.Claims.Get(place) is not { Length: > 0 };
    }

    /// <summary>A random kind that lives in this climate. The young have no conditions of their own, so the ones of their parents count.</summary>
    private EntityProperties? KindFor(BlockPos place, bool anyClimate)
    {
        var climate = api.World.BlockAccessor.GetClimateAt(place, EnumGetClimateMode.WorldGenValues);
        BaseSpawnConditions? Climate(EntityProperties? type) => (BaseSpawnConditions?)type?.Server?.SpawnConditions?.Worldgen ?? type?.Server?.SpawnConditions?.Runtime;
        bool LivesHere(EntityProperties young)
        {
            if (anyClimate) return true;
            var adult = new[] { "male", "female" }.Select(gender => api.World.GetEntityType(new AssetLocation(young.Code.Domain, young.Code.Path.Replace("-baby-", "-adult-").Replace("-female", "-" + gender).Replace("-male", "-" + gender)))).FirstOrDefault(type => Climate(type) != null);
            return Climate(adult) is { } lives && climate != null && climate.Temperature >= lives.MinTemp && climate.Temperature <= lives.MaxTemp && climate.Rainfall >= lives.MinRain && climate.Rainfall <= lives.MaxRain
                && climate.ForestDensity >= lives.MinForest && climate.ForestDensity <= lives.MaxForest;
        }
        var kinds = api.World.EntityTypes.Where(type => type.Code.Path.Contains("-baby-") && type.Server?.BehaviorsAsJsonObj?.Any(behavior => behavior["code"].AsString() == CompanionBehavior.Code) == true && LivesHere(type)).ToList();
        return kinds.Count == 0 ? null : kinds[api.World.Rand.Next(kinds.Count)];
    }
}
