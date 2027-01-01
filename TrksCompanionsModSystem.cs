using TrksCore.Api;
using TrksCore.Internal;
using Vintagestory.API.Common;
using Vintagestory.API.Server;

namespace TrksCompanions;

/// <summary>Starts the mod. Everything that the TRKS mods share comes from TRKS Core.</summary>
public class TrksCompanionsModSystem : ModSystem
{
    public static readonly ModTexts Texts = new("trkscompanions");

    private const string Name = "companions";
    private const string SettingsFileName = "trkscompanions.json";
    private const string Repository = "https://github.com/TRKS-Collective/trks-companions";

    // Empty until the mod has a page in the ModDB.
    private const string ModDbPage = "";

    public override void StartServerSide(ICoreServerAPI api)
    {
        TrksMod.Register(api, Mod, Repository, ModDbPage);
        var settings = new SettingsFile<CompanionsConfig>(api, Mod.Logger, SettingsFileName);
        var commands = new ModCommands(api, Mod, Texts, "trks-" + Name, Name);

        // Own commands start here. commands.Add("example") creates the shortcut /example and the long form behind the main command, and needs the texts
        // help-example and syntax-example in both languages. commands.AddAdmin(Name, ...) adds commands to "/op-trks companions".

        commands.UseSettings(settings); // After AddAdmin, so own commands come before settings with the same name.
    }
}
