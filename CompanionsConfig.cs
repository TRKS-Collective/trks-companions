using TrksCore.Api;

namespace TrksCompanions;

/// <summary>The settings in ModConfig/trkscompanions.json. Admins can change them with "/op-trks companions {name} {value}". Each one needs a text "setting-{name}" in both languages.</summary>
public class CompanionsConfig
{
    /// <summary>Off: nobody can tame new animals, and the ones that are tame stay peaceful and wait.</summary>
    [SettingGroup("rules")]
    public bool Enabled { get; set; } = true;

    /// <summary>How many companions a player can have at the same time.</summary>
    [SettingRange(0, 20)]
    [SettingGroup("rules")]
    public int MaxPerPlayer { get; set; } = 2;

    /// <summary>2 means that an animal needs half as many meals until it is tame.</summary>
    [SettingRange(0.1, 10)]
    [SettingGroup("rules")]
    public double TamingSpeed { get; set; } = 1;

    /// <summary>How fast companions get hungry, thirsty and tired. 0 switches it off.</summary>
    [SettingRange(0, 10)]
    [SettingGroup("life")]
    public double NeedsSpeed { get; set; } = 1;

    /// <summary>How fast companions learn. The more they can already, the slower it goes.</summary>
    [SettingRange(0.1, 10)]
    [SettingGroup("life")]
    public double LearningSpeed { get; set; } = 1;

    /// <summary>Off: a companion that would die is badly hurt instead and has to recover.</summary>
    [SettingGroup("danger")]
    public bool CanDie { get; set; } = false;

    /// <summary>Hours in the game until a badly hurt companion is back on its feet.</summary>
    [SettingRange(0, 1000)]
    [SettingGroup("danger")]
    public double RecoveryHours { get; set; } = 24;

    /// <summary>While its owner is not in the game, a companion sleeps, needs nothing and cannot be hurt. Others cannot break its sleeping place.</summary>
    [SettingGroup("danger")]
    public bool OfflineProtection { get; set; } = true;

    /// <summary>Companions die when they reach the highest age of their kind in nature.</summary>
    [SettingGroup("danger")]
    public bool DieOfOldAge { get; set; } = false;

    /// <summary>Whether players can hurt companions.</summary>
    [SettingGroup("danger")]
    public bool PlayersCanHurt { get; set; } = false;

    /// <summary>Hungry companions sometimes hunt small wild animals on their own.</summary>
    [SettingGroup("life")]
    public bool HuntAlone { get; set; } = true;

    /// <summary>Hungry companions that do not listen well take a piece of food from open shelves or piles near their owner or sleeping place. Never from chests or on claims of others.</summary>
    [SettingGroup("life")]
    public bool StealFood { get; set; } = true;

    /// <summary>Companions without anything to do get bored, play pranks and listen less.</summary>
    [SettingGroup("life")]
    public bool Boredom { get; set; } = true;

    /// <summary>Companions that roam freely come nearer when their owner walks away. How soon depends on trust, temperament and perks.</summary>
    [SettingGroup("life")]
    public bool RoamAlong { get; set; } = true;

    /// <summary>Three or more companions of one player that are near each other live as a pack: one leads, one stays awake at night, and they hunt and protect each other together.</summary>
    [SettingGroup("life")]
    public bool PackLife { get; set; } = true;

    /// <summary>Companions that follow wait outside while their owner is at a trader.</summary>
    [SettingGroup("life")]
    public bool WaitAtTraders { get; set; } = true;

    /// <summary>Companions in a pen with a trough can have young ones. They are not tame.</summary>
    [SettingGroup("life")]
    public bool Breeding { get; set; } = true;

    /// <summary>About every so many days in the game a young animal without parents turns up near a companion, which tells its owner. 0 switches it off. Young ones that lost their parents are reported anyway.</summary>
    [SettingRange(0, 1000)]
    [SettingGroup("nature")]
    public double StrayDays { get; set; } = 12;

    /// <summary>Players see their own companions on the map and the minimap.</summary>
    [SettingGroup("rules")]
    public bool ShowOnMap { get; set; } = true;

    /// <summary>Players see the live traps they set up on the map and the minimap.</summary>
    [SettingGroup("rules")]
    public bool ShowTrapsOnMap { get; set; } = true;

    /// <summary>Companions can search, gather, dig and hunt on order.</summary>
    [SettingGroup("work")]
    public bool Work { get; set; } = true;

    /// <summary>How far companions notice prey and trails, in percent of what is normal for their kind.</summary>
    [SettingRange(25, 200)]
    [SettingGroup("work")]
    public int ScentRange { get; set; } = 100;

    /// <summary>Companions bring back a stick that their owner throws.</summary>
    [SettingGroup("work")]
    public bool Play { get; set; } = true;

    /// <summary>Companions sometimes notice something on their own and tell their owner.</summary>
    [SettingGroup("work")]
    public bool FindAlone { get; set; } = true;

    /// <summary>Companions can also smell ore that lies a few blocks deep.</summary>
    [SettingGroup("work")]
    public bool FindOres { get; set; } = true;

    /// <summary>Companions leave dung on the ground, a fertilizer.</summary>
    [SettingGroup("life")]
    public bool Dung { get; set; } = true;

    /// <summary>All animals of the game leave dung now and then, not only companions.</summary>
    [SettingGroup("nature")]
    public bool AnimalDung { get; set; } = true;

    /// <summary>Dead animals up to this weight can be carried, in kilograms. 0 switches it off.</summary>
    [SettingRange(0, 1000)]
    [SettingGroup("nature")]
    public double CarryWeight { get; set; } = 150;

    /// <summary>Two pings at the same place send a companion there. Needs TRKS Essentials.</summary>
    [SettingGroup("work")]
    public bool PingSends { get; set; } = true;

    /// <summary>Companions that follow come along when their owner teleports, for example with /home.</summary>
    [SettingGroup("life")]
    public bool TravelAlong { get; set; } = true;

    /// <summary>How near they have to be for that, in blocks.</summary>
    [SettingRange(1, 100)]
    [SettingGroup("life")]
    public int TravelDistance { get; set; } = 15;
}
