using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.Config;
using Vintagestory.API.Datastructures;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;
using Vintagestory.GameContent;

namespace TrksCompanions;

/// <summary>
/// Dung that lies on the ground. It knows which animal left it and when, but players only read that after a companion with the perk
/// ScentRecognition smelled at it. Picked up it is dung like any other. That it rots away comes from the class of the game.
/// </summary>
public class BlockEntityDung : BlockEntityTransient
{
    private string nameKey = "";
    private double placedAt;

    /// <summary>To find the trail that belongs to it. 0 if nobody knows, for example when a player laid it down.</summary>
    public long AnimalId { get; private set; }

    /// <summary>Everybody can read which animal it was.</summary>
    public bool IsKnown { get; private set; }

    public double AgeInHours => Api.World.Calendar.TotalHours - placedAt;

    private AnimalDung? Keeper => Api.ModLoader.GetModSystem<TrksCompanionsModSystem>()?.Companions?.Dung;

    public override void Initialize(ICoreAPI api)
    {
        base.Initialize(api);
        if (api.Side == EnumAppSide.Server) Keeper?.Lying.Add(this);
    }

    public override void OnBlockRemoved()
    {
        base.OnBlockRemoved();
        Keeper?.Lying.Remove(this);
    }

    public override void OnBlockUnloaded()
    {
        base.OnBlockUnloaded();
        Keeper?.Lying.Remove(this);
    }

    /// <summary>On compost soil it stays, as on a compost heap.</summary>
    private bool IsOnCompost => Api.World.BlockAccessor.GetBlock(Pos.DownCopy()).Code.Path.StartsWith("soil-compost");

    public override void CheckTransition(float dt)
    {
        if (IsOnCompost) return;
        base.CheckTransition(dt);

        // Dung from before this rule has more time left.
        double hours = Block.Attributes!["transientProps"]["inGameHours"].AsDouble(72);
        if (nameKey != "" && AgeInHours > hours && Api.World.BlockAccessor.GetBlock(Pos).Id == Block.Id) Api.World.BlockAccessor.SetBlock(0, Pos);
    }

    public void LeftBy(Entity animal, bool isKnown)
    {
        AnimalId = animal.EntityId;
        nameKey = Find.NameKeyOf(animal);
        placedAt = Api.World.Calendar.TotalHours;
        IsKnown = isKnown;
        MarkDirty();
    }

    /// <summary>A companion smelled at it.</summary>
    public void Identify()
    {
        if (IsKnown || nameKey == "") return;
        IsKnown = true;
        MarkDirty();
    }

    public override void GetBlockInfo(IPlayer forPlayer, StringBuilder text)
    {
        base.GetBlockInfo(forPlayer, text);
        if (IsOnCompost) text.AppendLine(CompanionClient.Text("dung-compost"));
        if (nameKey == "") return;
        text.AppendLine(IsKnown ? CompanionClient.Text("dung-from", Lang.GetMatching(nameKey)) : CompanionClient.Text("dung-unknown"));
        text.AppendLine(CompanionClient.Text(AgeInHours < 4 ? "dung-fresh" : AgeInHours < 48 ? "dung-dry" : "dung-old"));
    }

    public override void ToTreeAttributes(ITreeAttribute tree)
    {
        base.ToTreeAttributes(tree);
        tree.SetString("animal", nameKey);
        tree.SetLong("animalId", AnimalId);
        tree.SetDouble("placedAt", placedAt);
        tree.SetBool("known", IsKnown);
    }

    public override void FromTreeAttributes(ITreeAttribute tree, IWorldAccessor world)
    {
        base.FromTreeAttributes(tree, world);
        nameKey = tree.GetString("animal", "") ?? "";
        AnimalId = tree.GetLong("animalId");
        placedAt = tree.GetDouble("placedAt");
        IsKnown = tree.GetBool("known");
    }
}

/// <summary>All animals of the game leave dung now and then, about once a day. Companions do it after eating.</summary>
public sealed class AnimalDung(ICoreServerAPI api, CompanionsConfig config)
{
    /// <summary>More than this many never lie in an area of 25 by 25 blocks.</summary>
    private const int MaxNearby = 4;

    private const int Area = 12, MostAtOnce = 20;

    /// <summary>When an animal is due the next time, in hours of the calendar. Saved with the animal.</summary>
    private const string DueAt = "trksDungAt";

    /// <summary>What lies in the loaded part of the world.</summary>
    public HashSet<BlockEntityDung> Lying { get; } = new();

    private double Now => api.World.Calendar.TotalHours;

    /// <summary>Every 30 seconds.</summary>
    public void Update()
    {
        if (!config.Enabled || !config.AnimalDung) return;
        var random = api.World.Rand;
        int placed = 0;
        foreach (var animal in api.World.LoadedEntities.Values)
        {
            if (animal is not EntityAgent { Alive: true } || !CompanionSenses.IsLivingAnimal(animal) || animal.GetBehavior<CompanionBehavior>()?.Data.IsTame == true) continue;
            double due = animal.Attributes.GetDouble(DueAt);
            if (due == 0) animal.Attributes.SetDouble(DueAt, Now + random.NextDouble() * 24);
            else if (due <= Now)
            {
                // Where it does not fit, it tries again a little later, but never saves up more than one.
                bool isDone = Place(animal, null, isKnown: false);
                animal.Attributes.SetDouble(DueAt, Now + (isDone ? 18 + random.NextDouble() * 12 : 1 + random.NextDouble() * 2));
                if (isDone && ++placed >= MostAtOnce) return;
            }
        }
    }

    /// <summary>A small heap. Only outside on soil and never too many.</summary>
    /// <param name="owner">It has to be allowed to build there. Without an owner, wild animals leave claims clean and bred ones do not care.</param>
    public bool Place(Entity animal, IPlayer? owner, bool isKnown)
    {
        var place = animal.Pos.AsBlockPos;
        var blocks = api.World.BlockAccessor;
        if (place.dimension != 0 || api.World.GetBlock(new AssetLocation("trkscompanions:dung")) is not { } dung) return false;
        if (blocks.GetBlock(place).Id != 0 || !CompanionWork.IsSoil(blocks.GetBlock(place.DownCopy())) || blocks.GetRainMapHeightAt(place) > place.Y) return false;
        if (owner != null ? api.World.Claims.TestAccess(owner, place, EnumBlockAccessFlags.BuildOrBreak) != EnumWorldAccessResponse.Granted : CompanionSenses.IsWild(animal) && api.World.Claims.Get(place) is { Length: > 0 }) return false;

        int others = 0;
        blocks.WalkBlocks(place.AddCopy(-Area, -4, -Area), place.AddCopy(Area, 4, Area), (block, _, _, _) => { if (block.Id == dung.Id) others++; });
        if (others >= MaxNearby) return false;
        blocks.SetBlock(dung.Id, place);
        blocks.GetBlockEntity<BlockEntityDung>(place)?.LeftBy(animal, isKnown);
        return true;
    }

    /// <summary>A companion with a trained nose smells at everything it walks past.</summary>
    public void SmellAt(CompanionBehavior companion)
    {
        if (!companion.Has(PerkId.ScentRecognition) || companion.Data.IsBadlyHurt || companion.entity.Pos.Dimension != 0) return;
        foreach (var heap in Lying)
        {
            if (!heap.IsKnown && heap.Pos.DistanceTo(companion.entity.Pos.AsBlockPos) < 5) heap.Identify();
        }
    }
}
