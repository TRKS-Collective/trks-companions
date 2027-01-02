using System;
using System.Collections.Generic;
using System.Linq;
using Vintagestory.API.Common;
using Vintagestory.API.Datastructures;
using Vintagestory.API.MathTools;
using Vintagestory.API.Util;
using Vintagestory.GameContent;

namespace TrksCompanions;

/// <summary>The ground around a sleeping place, as far as an animal can walk.</summary>
/// <param name="Places">Where it can stand. Empty if there is no fence or wall all around.</param>
public sealed record Pen(List<Vec3d> Places, bool HasTrough, bool HasWater, bool HasFood, int Beds, bool IsRoofed)
{
    public static readonly Pen None = new([], false, false, false, 0, false);

    /// <summary>The game wants the same for its own animals before they have young.</summary>
    private const int PlacesPerAnimal = 8;

    /// <summary>Nothing leads out of it.</summary>
    public bool IsEnclosed => Places.Count > 0;

    /// <summary>It has everything that belongs to a pen.</summary>
    public bool IsComplete => IsEnclosed && HasTrough && Beds > 0;

    /// <summary>How many animals can live there without it getting too crowded for young ones.</summary>
    public int Room => Places.Count / PlacesPerAnimal;

    public bool Contains(Vec3d position) => Places.Exists(place => Math.Abs(place.X - position.X) < 0.9 && Math.Abs(place.Z - position.Z) < 0.9 && Math.Abs(place.Y - position.Y) < 1.6);

    /// <summary>For players who look at the sleeping place.</summary>
    public string Describe()
    {
        if (!IsEnclosed) return CompanionClient.Text("pen-none");
        string text = CompanionClient.Text(IsRoofed ? "pen-stable" : "pen-open", Places.Count, Room);
        if (!HasTrough) return text + "\n" + CompanionClient.Text("pen-notrough");
        return HasFood && HasWater ? text : text + "\n" + CompanionClient.Text(HasFood ? "pen-nowater" : HasWater ? "pen-nofood" : "pen-emptytrough");
    }
}

/// <summary>
/// Finds out whether a sleeping place stands in a pen. The game only knows closed rooms, no fences. So this walks from the
/// sleeping place to all sides like an animal would: one step up, a few down, not over fences, not through walls and closed gates.
/// If that ends before the area gets too large, it is a pen. Works on both sides.
/// The same steps show an animal how near it gets to a place behind a closed door.
/// </summary>
public class Pens
{
    /// <summary>24 times 24 blocks.</summary>
    private const int MostPlaces = 576;

    /// <summary>An animal climbs a block, but no fence, which counts as one and a half blocks.</summary>
    private const double HighestStep = 1.13;

    private const double Headroom = 0.9, DeepestStep = 4.5;

    /// <summary>Half the width of what has to be free in the middle of the way.</summary>
    private const double HalfWidth = 0.15;

    private const int ServerKeepsMs = 15000, ClientKeepsMs = 1500, Most = 500;

    private readonly ICoreAPI api;
    private readonly Dictionary<BlockPos, (Pen Pen, long UntilMs)> known = new();

    // Each column is needed several times while one pen is explored.
    private readonly Dictionary<(int, int, int), List<Cuboidd>> columns = new();

    private Pens(ICoreAPI api) => this.api = api;

    public static Pens Of(ICoreAPI api) => ObjectCacheUtil.GetOrCreate(api, "trkscompanions-pens", () => new Pens(api));

    /// <summary>The pen around this sleeping place. It is looked at again after some seconds.</summary>
    public Pen At(BlockPos bed)
    {
        long now = api.World.ElapsedMilliseconds;
        bool isKnown = known.TryGetValue(bed, out var last);
        if (isKnown && now < last.UntilMs) return last.Pen;
        if (known.Count > Most) known.Clear();

        // Nobody is there, so nothing has changed.
        var pen = isKnown && api.World.BlockAccessor.GetChunkAtBlockPos(bed) == null ? last.Pen : Explore(bed);
        known[bed.Copy()] = (pen, now + (api.Side == EnumAppSide.Server ? ServerKeepsMs : ClientKeepsMs));
        return pen;
    }

    private Pen Explore(BlockPos bed)
    {
        var blocks = api.World.BlockAccessor;
        if (bed.dimension != 0 || blocks.GetBlock(bed) is not BlockCompanionBed) return Pen.None;
        columns.Clear();
        var places = new List<Vec3d>();
        var seen = new HashSet<(int, int, int)>();
        var todo = new Queue<Vec3d>();
        bool hasTrough = false, hasFood = false, hasWater = false, isRoofed = true;
        int beds = 0;

        void Add(Vec3d place)
        {
            if (seen.Add(((int)Math.Floor(place.X), (int)Math.Round(place.Y * 2), (int)Math.Floor(place.Z)))) todo.Enqueue(place);
        }

        Add(new Vec3d(bed.X + 0.5, bed.Y + 0.1, bed.Z + 0.5));
        while (todo.Count > 0)
        {
            var place = todo.Dequeue();
            if (places.Count >= MostPlaces) return Pen.None;
            places.Add(place);
            var position = new BlockPos((int)Math.Floor(place.X), 0, (int)Math.Floor(place.Z), 0);
            if (blocks.GetRainMapHeightAt(position) <= place.Y) isRoofed = false;
            foreach (int y in new[] { (int)Math.Floor(place.Y + 0.01), (int)Math.Floor(place.Y - 0.02) }.Distinct())
            {
                position.Y = y;
                var block = blocks.GetBlock(position);
                if (block is BlockCompanionBed) beds++;
                if (block is not BlockBowl { HoldsBoth: true }) continue;
                hasTrough = true;
                string content = block.Variant["content"];
                hasFood |= content is "food" or "both";
                hasWater |= content is "water" or "both";
            }
            foreach (var side in BlockFacing.HORIZONTALS)
            {
                switch (Step(place, side, out var next))
                {
                    case Way.Free: Add(next); break;
                    case Way.Out: return Pen.None;
                }
            }
        }
        return new Pen(places, hasTrough, hasWater, hasFood, beds, isRoofed);
    }

    private const int MostPlacesOnTheWay = 800;

    /// <summary>How much farther it goes to wait in front of a door instead of behind the house.</summary>
    private const double DoorIsWorth = 8;

    private const int SearchEveryMs = 250;
    private long nextSearchMs;

    /// <summary>False right after a search, so that many animals that find no way do not hold up the server together.</summary>
    public bool HasTime => api.World.ElapsedMilliseconds >= nextSearchMs;

    /// <summary>The place an animal can walk to that is nearest to a goal it cannot reach. If there is a door or gate, in front of that.</summary>
    public Vec3d? NearestTo(Vec3d start, Vec3d goal)
    {
        nextSearchMs = api.World.ElapsedMilliseconds + SearchEveryMs;
        columns.Clear();
        var seen = new HashSet<(int, int, int)>();
        var todo = new PriorityQueue<Vec3d, double>();
        Vec3d? best = null, atDoor = null;
        double bestDistance = double.MaxValue, doorDistance = double.MaxValue;

        void Add(Vec3d place)
        {
            if (seen.Add(((int)Math.Floor(place.X), (int)Math.Round(place.Y * 2), (int)Math.Floor(place.Z)))) todo.Enqueue(place, place.DistanceTo(goal));
        }

        Add(new Vec3d(Math.Floor(start.X) + 0.5, start.Y + 0.1, Math.Floor(start.Z) + 0.5));
        while (seen.Count < MostPlacesOnTheWay && todo.TryDequeue(out var place, out double distance))
        {
            if (distance < bestDistance) (best, bestDistance) = (place, distance);
            foreach (var side in BlockFacing.HORIZONTALS)
            {
                var way = Step(place, side, out var next);
                if (way == Way.Free) Add(next);
                else if (way == Way.Blocked && distance < doorDistance && IsDoor(next.AsBlockPos)) (atDoor, doorDistance) = (place, distance);
            }
        }
        return doorDistance < bestDistance + DoorIsWorth ? atDoor : best;
    }

    private bool IsDoor(BlockPos position)
        => api.World.BlockAccessor.GetBlock(position) is BlockBaseDoor || api.World.BlockAccessor.GetBlockEntity(position)?.GetBehavior<BEBehaviorDoor>() != null;

    private enum Way { Blocked, Free, Out }

    /// <summary>One step to the next block.</summary>
    private Way Step(Vec3d from, BlockFacing side, out Vec3d to)
    {
        var goal = to = from.AddCopy(side.Normalf.X, 0, side.Normalf.Z);
        if (api.World.BlockAccessor.GetChunkAtBlockPos(new BlockPos((int)Math.Floor(to.X), (int)from.Y, (int)Math.Floor(to.Z), 0)) == null) return Way.Out;

        // What stands in the middle of the way: from the middle of this block to the middle of the next one.
        var boxes = BoxesIn(from).Concat(BoxesIn(to))
            .Where(box => box.X2 > Math.Min(from.X, goal.X) - HalfWidth && box.X1 < Math.Max(from.X, goal.X) + HalfWidth && box.Z2 > Math.Min(from.Z, goal.Z) - HalfWidth && box.Z1 < Math.Max(from.Z, goal.Z) + HalfWidth).ToList();

        // It climbs onto whatever is in the way, as long as that is low enough and there is room above it.
        double height = from.Y;
        while (boxes.Where(box => box.Y1 < height + Headroom && box.Y2 > height + 0.01).Select(box => box.Y2).DefaultIfEmpty().Max() is > 0 and var top)
        {
            height = top;
            if (height > from.Y + HighestStep) return Way.Blocked;
        }

        // Then it stands on what is below, or swims.
        double x = to.X, z = to.Z, ground = double.MinValue;
        foreach (var box in BoxesIn(to))
        {
            if (box.Y2 <= height + 0.01 && box.Y2 > ground && box.X1 < x + HalfWidth && box.X2 > x - HalfWidth && box.Z1 < z + HalfWidth && box.Z2 > z - HalfWidth) ground = box.Y2;
        }
        for (int y = (int)Math.Floor(height); y > height - DeepestStep && y > ground; y--)
        {
            if (api.World.BlockAccessor.GetBlock(new BlockPos((int)Math.Floor(x), y, (int)Math.Floor(z), 0), BlockLayersAccess.Fluid).IsLiquid()) ground = Math.Max(ground, y + 0.9);
        }
        if (ground < height - DeepestStep) return Way.Blocked; // No animal jumps down there.
        to.Y = ground;
        return Way.Free;
    }

    /// <summary>Everything solid in this column from a few blocks below up to above the head.</summary>
    private List<Cuboidd> BoxesIn(Vec3d column)
    {
        int x = (int)Math.Floor(column.X), z = (int)Math.Floor(column.Z), middle = (int)Math.Floor(column.Y);
        if (columns.TryGetValue((x, middle, z), out var found)) return found;
        columns[(x, middle, z)] = found = new();
        for (int y = middle - 6; y <= middle + 2; y++)
        {
            var position = new BlockPos(x, y, z, 0);
            var block = api.World.BlockAccessor.GetBlock(position);
            if (block.Id == 0 || block.GetCollisionBoxes(api.World.BlockAccessor, position) is not { } boxes) continue;
            found.AddRange(boxes.Select(box => new Cuboidd(x + box.X1, y + box.Y1, z + box.Z1, x + box.X2, y + box.Y2, z + box.Z2)));
        }
        return found;
    }
}
