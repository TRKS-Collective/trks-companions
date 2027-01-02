using System;
using System.Collections.Generic;
using System.Linq;
using ProtoBuf;
using Vintagestory.API.MathTools;

namespace TrksCompanions;

public static class CompanionNetwork
{
    public const string ChannelName = "trkscompanions-companions";

    // Order matters, it has to be the same on both sides.
    public static readonly Type[] MessageTypes = [typeof(CompanionRequest), typeof(CompanionList), typeof(CompanionReply)];
}

public enum CompanionAction
{
    // Orders.
    Follow = 1,
    Stay = 2,
    Guard = 3,
    Home = 4,
    /// <summary>Come here once and wait.</summary>
    Come = 5,
    /// <summary>Walk to X, Y, Z and wait there.</summary>
    GoTo = 6,
    Pet = 7,

    // Work. The order stays, the companion goes back to it afterwards.
    /// <summary>Value is one of FindKind, 0 for what the owner chose in the window.</summary>
    Search = 8,
    Dig = 9,
    Hunt = 10,
    /// <summary>Value as for Search.</summary>
    Gather = 11,
    StopWork = 12,
    /// <summary>Into the pet backpack of its owner, or out of it again.</summary>
    Carry = 13,
    /// <summary>Move freely around the place where it is.</summary>
    Roam = 14,
    /// <summary>Work too: follow the trail of a wild animal.</summary>
    Track = 15,

    // Only for the owner.
    /// <summary>Text is the new name.</summary>
    Rename = 20,
    /// <summary>Value is one of CompanionSharing.</summary>
    Share = 21,
    /// <summary>Let it go for good.</summary>
    Release = 22,
    /// <summary>Value is one of FindKind.</summary>
    LookFor = 23
}

[ProtoContract]
public class CompanionRequest
{
    [ProtoMember(1)] public CompanionAction Action { get; set; }

    /// <summary>Empty for all companions of the player that are near enough.</summary>
    [ProtoMember(2)] public string Id { get; set; } = "";
    [ProtoMember(3)] public double X { get; set; }
    [ProtoMember(4)] public double Y { get; set; }
    [ProtoMember(5)] public double Z { get; set; }
    [ProtoMember(6)] public string Text { get; set; } = "";
    [ProtoMember(7)] public int Value { get; set; }
}

public enum CompanionPlace
{
    /// <summary>In the loaded part of the world, so it can hear orders.</summary>
    Near = 0,
    /// <summary>Somewhere nobody is at the moment. The game does not run that place.</summary>
    Away = 1,
    /// <summary>Somebody carries it.</summary>
    InTrap = 2,
    /// <summary>In a pet backpack.</summary>
    InPack = 3
}

/// <summary>What a player knows about one companion.</summary>
[ProtoContract]
public class CompanionInfo
{
    [ProtoMember(1)] public string Id { get; set; } = "";
    [ProtoMember(2)] public string Name { get; set; } = "";
    [ProtoMember(3)] public string Kind { get; set; } = "";
    [ProtoMember(4)] public bool IsYoung { get; set; }
    [ProtoMember(5)] public CompanionOrder Order { get; set; }
    [ProtoMember(6)] public CompanionSharing Sharing { get; set; }
    [ProtoMember(7)] public CompanionPlace Place { get; set; }

    /// <summary>In percent.</summary>
    [ProtoMember(8)] public int Health { get; set; }

    /// <summary>Hours in the game until it is well again. 0 if it is.</summary>
    [ProtoMember(9)] public int HurtHours { get; set; }

    /// <summary>In the order of Trait.</summary>
    [ProtoMember(10)] public List<int> Traits { get; set; } = new();
    [ProtoMember(11)] public bool IsMine { get; set; }
    [ProtoMember(12)] public string OwnerName { get; set; } = "";
    [ProtoMember(13)] public bool HasBed { get; set; }

    /// <summary>In tenths of a year.</summary>
    [ProtoMember(14)] public int Age { get; set; }

    [ProtoMember(15)] public WorkKind Work { get; set; }
    [ProtoMember(16)] public FindKind LooksFor { get; set; }
    [ProtoMember(17)] public bool CanHunt { get; set; }

    /// <summary>To find the animal in the world, for its gear.</summary>
    [ProtoMember(18)] public long EntityId { get; set; }

    /// <summary>Small enough for a pet backpack.</summary>
    [ProtoMember(19)] public bool CanBeCarried { get; set; }

    [ProtoMember(20)] public Temperament Temperament { get; set; }

    /// <summary>All perks of its kind, as numbers of PerkId.</summary>
    [ProtoMember(21)] public List<int> Perks { get; set; } = new();

    /// <summary>One bit for each perk it has.</summary>
    [ProtoMember(22)] public int LearnedPerks { get; set; }

    /// <summary>Where it is, or where it was seen last. 0 and 0 if nobody knows.</summary>
    [ProtoMember(23)] public int X { get; set; }
    [ProtoMember(24)] public int Z { get; set; }
    [ProtoMember(25)] public int Dimension { get; set; }

    /// <summary>What its kind can look for besides what every companion finds.</summary>
    [ProtoMember(26)] public List<FindKind> Seeks { get; set; } = new();

    /// <summary>It follows, but waits outside while its owner is at a trader.</summary>
    [ProtoMember(27)] public bool WaitsOutside { get; set; }

    /// <summary>It is bored.</summary>
    [ProtoMember(28)] public bool IsBored { get; set; }

    /// <summary>All it can look for.</summary>
    public IEnumerable<FindKind> CanFind => Enum.GetValues<FindKind>().Where(kind => !kind.IsSpecial() || Seeks.Contains(kind));

    public int this[Trait trait] => (int)trait < Traits.Count ? Traits[(int)trait] : 0;
}

[ProtoContract]
public class CompanionList
{
    /// <summary>The own ones first.</summary>
    [ProtoMember(1)] public List<CompanionInfo> Companions { get; set; } = new();
    [ProtoMember(2)] public bool IsOn { get; set; }
    [ProtoMember(3)] public int MaxPerPlayer { get; set; }
    [ProtoMember(4)] public bool CanWork { get; set; }

    /// <summary>Only with TRKS Guilds on the server.</summary>
    [ProtoMember(5)] public bool CanShareWithGuild { get; set; }

    /// <summary>Whether companions run after sticks.</summary>
    [ProtoMember(6)] public bool CanPlay { get; set; }

    [ProtoMember(7)] public bool ShowsOnMap { get; set; }

    /// <summary>Whether players can carry dead animals.</summary>
    [ProtoMember(8)] public bool CanCarryDead { get; set; }

    /// <summary>The live traps this player has set up, for the map. Empty if admins switched that off.</summary>
    [ProtoMember(9)] public List<TrapInfo> Traps { get; set; } = new();
}

/// <summary>A live trap that stands in the world.</summary>
[ProtoContract]
public class TrapInfo
{
    [ProtoMember(1)] public string OwnerUid { get; set; } = "";
    [ProtoMember(2)] public int X { get; set; }
    [ProtoMember(3)] public int Y { get; set; }
    [ProtoMember(4)] public int Z { get; set; }

    /// <summary>As we last saw it. Traps far away catch nothing.</summary>
    [ProtoMember(5)] public bool HasAnimal { get; set; }

    public BlockPos Place => new(X, Y, Z, 0);
}

/// <summary>The answer to a click, already in the language of the player.</summary>
[ProtoContract]
public class CompanionReply
{
    [ProtoMember(1)] public bool Success { get; set; }
    [ProtoMember(2)] public string Text { get; set; } = "";
}
