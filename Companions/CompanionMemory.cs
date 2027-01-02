using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Vintagestory.API.MathTools;

namespace TrksCompanions;

/// <summary>A place an animal remembers.</summary>
public sealed record RememberedPlace(FindKind Kind, BlockPos Place, double UntilHours, string NameKey);

/// <summary>For the perk ResourceMemory: the last places with food, resin, ore or wild bees. They stand as one line of text in the attributes of the animal.</summary>
public static class CompanionMemory
{
    private const int MaxPlaces = 6;
    private const double DaysRemembered = 30;

    public static List<RememberedPlace> Read(CompanionData data, double nowHours)
    {
        var places = new List<RememberedPlace>();
        foreach (string entry in data.Remembers.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            string[] parts = entry.Split(',');
            if (parts.Length != 6 || !Enum.TryParse<FindKind>(parts[0], out var kind) || !int.TryParse(parts[1], out int x) || !int.TryParse(parts[2], out int y) || !int.TryParse(parts[3], out int z)) continue;
            if (double.TryParse(parts[4], NumberStyles.Float, CultureInfo.InvariantCulture, out double until) && until > nowHours) places.Add(new(kind, new BlockPos(x, y, z, 0), until, parts[5]));
        }
        return places;
    }

    public static void Add(CompanionData data, FindKind kind, BlockPos place, string nameKey, double nowHours, float hoursPerDay)
    {
        if (kind is not (FindKind.Food or FindKind.Resin or FindKind.Ore or FindKind.Hives)) return;
        var places = Read(data, nowHours);
        places.RemoveAll(old => old.Place.DistanceTo(place) < 4);
        places.Add(new(kind, place, nowHours + DaysRemembered * hoursPerDay, nameKey));
        Write(data, places.TakeLast(MaxPlaces));
    }

    public static void Forget(CompanionData data, BlockPos place, double nowHours) => Write(data, Read(data, nowHours).Where(old => !old.Place.Equals(place)));

    private static void Write(CompanionData data, IEnumerable<RememberedPlace> places)
        => data.Remembers = string.Join(";", places.Select(one => string.Create(CultureInfo.InvariantCulture, $"{(int)one.Kind},{one.Place.X},{one.Place.Y},{one.Place.Z},{one.UntilHours:0},{one.NameKey}")));
}
