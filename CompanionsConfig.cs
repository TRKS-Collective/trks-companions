namespace TrksCompanions;

/// <summary>
/// The settings in ModConfig/trkscompanions.json. Each one needs a text "setting-{name}" in both languages. Then admins can change it with
/// "/op-trks companions {name} {value}". [SettingRange] and [SettingChoices] from TrksCore.Api limit the values, [NeedsRestart] marks what is only read at the start.
/// </summary>
public class CompanionsConfig
{
    // For example:
    // [SettingRange(1, 48)]
    // public int Radius { get; set; } = 8;
}
