using TrksCore.Api;
using TrksCore.Internal;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Server;
using Vintagestory.GameContent;

namespace TrksCompanions;

/// <summary>Starts the companions. Everything that the TRKS mods share comes from TRKS Core. TRKS Guilds and TRKS Essentials only add something if they are there.</summary>
public class TrksCompanionsModSystem : ModSystem
{
    public const string LangDomain = "trkscompanions";

    private const string Name = "companions";
    private const string SettingsFileName = "trkscompanions.json";
    private const string Repository = "https://github.com/TRKS-Collective/trks-companions";

    // Empty until the mod has a page in the ModDB.
    private const string ModDbPage = "";

    private CompanionClient? client;

    /// <summary>Only on the server.</summary>
    public CompanionModule? Companions { get; private set; }

    /// <summary>Whether companions run after sticks. The client hears it from the server.</summary>
    public bool IsPlayOn => Companions is { } server ? server.IsOn && server.Config.Play : client?.CanPlay == true;

    /// <summary>On the client: whether the server has the mod and it is switched on.</summary>
    public bool IsOnForPlayer => client?.IsOn == true;

    /// <summary>On the client: whether the server lets players carry dead animals.</summary>
    public bool CanCarryDead => client?.CanCarryDead == true;

    public void ShowGear(string id) => client?.ShowGear(id);

    /// <summary>Everything the game has to know on both sides before it reads the animals and blocks.</summary>
    public override void Start(ICoreAPI api)
    {
        api.RegisterEntityBehaviorClass(CompanionBehavior.Code, typeof(CompanionBehavior));
        api.RegisterEntityBehaviorClass(CompanionMount.Code, typeof(CompanionMount));
        api.RegisterBlockClass("TrksBowl", typeof(BlockBowl));
        api.RegisterBlockEntityClass("TrksBowl", typeof(BlockEntityBowl));
        api.RegisterBlockEntityClass("TrksTrough", typeof(BlockEntityCompanionTrough));
        api.RegisterBlockClass("TrksDung", typeof(BlockDung));
        api.RegisterBlockEntityClass("TrksDung", typeof(BlockEntityDung));
        api.RegisterBlockClass("TrksCompanionBed", typeof(BlockCompanionBed));
        api.RegisterBlockClass("TrksLiveTrap", typeof(BlockLiveTrap));
        api.RegisterBlockBehaviorClass(LiveTrapBehavior.Code, typeof(LiveTrapBehavior));
        api.RegisterItemClass("TrksPetBackpack", typeof(ItemPetBackpack));
        api.RegisterItemClass("TrksCarcass", typeof(ItemCarcass));
        api.RegisterItemClass("TrksCompanionGear", typeof(ItemCompanionGear));
        api.RegisterCollectibleBehaviorClass(ThrowStickBehavior.Code, typeof(ThrowStickBehavior));
        LeashPatch.Start(Mod.Logger);
        if (api.Side != EnumAppSide.Server) return;

        AiTaskRegistry.Register<CompanionWalk>(CompanionWalk.Code);
        AiTaskRegistry.Register<CompanionChase>(CompanionChase.Code);
        AiTaskRegistry.Register<CompanionBite>(CompanionBite.Code);
        GrowUpPatch.Start(Mod.Logger);
        BreedingPatch.Start(Mod.Logger);
    }

    public override void AssetsFinalize(ICoreAPI api) => LiveTrapBehavior.AllowAllAnimals(api);

    public override void StartServerSide(ICoreServerAPI api)
    {
        TrksMod.Register(api, Mod, Repository, ModDbPage);
        var settings = new SettingsFile<CompanionsConfig>(api, Mod.Logger, SettingsFileName);
        var commands = new ModCommands(api, Mod, PlayerText.Texts, "trks-" + Name, Name);
        Companions = new CompanionModule(api, settings.Current);
        Companions.Start();
        new CompanionCommands(api, Companions).Register(commands, Name);
        commands.UseSettings(settings); // After AddAdmin, so own commands come before settings with the same name.
    }

    public override void StartClientSide(ICoreClientAPI api)
    {
        client = new CompanionClient(api);
        client.Start();
        CarcassPatch.Start(Mod.Logger);
    }

    public override void Dispose()
    {
        Companions?.Dispose();
        GrowUpPatch.Stop();
        BreedingPatch.Stop();
        LeashPatch.Stop();
        if (client == null) return;
        CarcassPatch.Stop();
        client.Dispose();
    }
}
