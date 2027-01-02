using System;
using System.Collections.Generic;
using System.Linq;
using TrksCore.Api;
using TrksCore.Internal;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.Server;
using Answer = (bool Success, string Text);

namespace TrksCompanions;

/// <summary>"/companion" does the same as the menu, also for players without a mouse at hand. "/op-trks companions tame" is for tests by admins.</summary>
public class CompanionCommands
{
    public const string Command = "companion";

    private static readonly string[] Orders = ["follow", "stay", "guard", "roam", "home", "come", "go", "pet", "search", "gather", "dig", "hunt", "track", "stop", "carry"];
    private static readonly string[] Words = ["list", .. Orders, "character", "name", "share", "release"];
    private static readonly string[] FindWords = ["anything", "food", "animals", "danger", "resin", "ore", "worms", "hives", "eggs", "fish", "carcasses"]; // In the order of FindKind.
    private static readonly string[] SharingWords = ["nobody", "guild", "everybody"];

    private static readonly string[] AdminWords = ["tame", "teach", "temperament", "activity", "litter", "stray"];
    private static readonly string[] TemperamentWords = Enum.GetValues<Temperament>().Where(one => one != Temperament.Unknown).Select(one => one.ToString().ToLowerInvariant()).ToArray();

    private readonly ICoreServerAPI api;
    private readonly CompanionModule companions;

    public CompanionCommands(ICoreServerAPI api, CompanionModule companions)
    {
        this.api = api;
        this.companions = companions;
    }

    /// <summary>"/trks-companions follow Rex" and "/companion follow Rex" do the same. "/trks-companions" alone lists the commands, "/companion" alone the companions.</summary>
    /// <param name="area">What the admin commands stand behind, "/op-trks companions".</param>
    public void Register(ModCommands commands, string area)
    {
        foreach (string word in Words) AddHandler(commands.Root.BeginSubCommand(word), $"companion-{word}-description", word);
        commands.OwnWords = Suggest;
        commands.AddShortcut(Command, commands.Main, () => AddHandler(api.ChatCommands.Create(Command), "help-companion"), Suggest);
        commands.AddHelp(new(Command, commands.Main, Command, $"{commands.Main} list"));

        if (commands.AddAdmin(area, (player, arguments) => arguments.Length == 0 ? AdminWords.Select(word => KeyValuePair.Create(word, player.Translate($"admin-{word}-description"))) : arguments is ["temperament"] ? TemperamentWords.Select(word => KeyValuePair.Create(word, "")) : []) is not { } admin) return;
        admin.BeginSubCommand("tame")
            .WithDescription(PlayerText.Texts.Local("admin-tame-description"))
            .HandleWith(args => ToResult(TameNearest(args.Caller.Player as IServerPlayer, PlayerText.LanguageOf(args.Caller))))
            .EndSubCommand();
        admin.BeginSubCommand("teach")
            .WithDescription(PlayerText.Texts.Local("admin-teach-description"))
            .WithArgs(api.ChatCommands.Parsers.IntRange("points", 0, 100))
            .HandleWith(args => ToResult(ForNearest(args, (companion, language) =>
            {
                companions.Teach(companion, (int)args[0]);
                return PlayerText.In(language, "admin-teach-done", companion.Data.Name, args[0]);
            })))
            .EndSubCommand();
        admin.BeginSubCommand("temperament")
            .WithDescription(PlayerText.Texts.Local("admin-temperament-description"))
            .WithArgs(api.ChatCommands.Parsers.WordRange("temperament", TemperamentWords))
            .HandleWith(args => ToResult(ForNearest(args, (companion, language) =>
            {
                companion.Data.Temperament = Enum.Parse<Temperament>((string)args[0], ignoreCase: true);
                return PlayerText.In(language, "admin-temperament-done", companion.Data.Name, PlayerText.In(language, "companion-temperament-" + args[0]));
            })))
            .EndSubCommand();
        admin.BeginSubCommand("activity")
            .WithDescription(PlayerText.Texts.Local("admin-activity-description"))
            .WithArgs(api.ChatCommands.Parsers.IntRange("points", 0, 100))
            .HandleWith(args => ToResult(ForNearest(args, (companion, language) =>
            {
                companions.SetActivity(companion, (int)args[0]);
                return PlayerText.In(language, "admin-activity-done", companion.Data.Name, args[0]);
            })))
            .EndSubCommand();
        admin.BeginSubCommand("litter")
            .WithDescription(PlayerText.Texts.Local("admin-litter-description"))
            .HandleWith(args => ToResult(ForNearest(args, (companion, language) => PlayerText.In(language, companion.Breeding.GiveBirthNow() ? "admin-litter-done" : "admin-litter-none", companion.Data.Name))))
            .EndSubCommand();
        admin.BeginSubCommand("stray")
            .WithDescription(PlayerText.Texts.Local("admin-stray-description"))
            .HandleWith(args =>
            {
                string language = PlayerText.LanguageOf(args.Caller);
                if (args.Caller.Player is not IServerPlayer player) return TextCommandResult.Error(PlayerText.In(language, "debug-needs-player"));
                return companions.Strays.Appear(player, anyClimate: true) ? TextCommandResult.Success(PlayerText.In(language, "admin-stray-done")) : TextCommandResult.Error(PlayerText.In(language, "admin-stray-none"));
            })
            .EndSubCommand();
        AdminCommands.ListSubcommands(admin, area, (language, name) => PlayerText.In(language, $"admin-{name}-description"));
    }

    /// <param name="word">What to do. Null if the player types it as the first word.</param>
    private IChatCommand AddHandler(IChatCommand command, string textKey, string? word = null)
    {
        var parsers = api.ChatCommands.Parsers;
        ICommandArgumentParser[] arguments = word == null ? [parsers.OptionalWord("action"), parsers.OptionalAll("name")] : [parsers.OptionalAll("name")];
        return command
            .WithDescription(PlayerText.Texts.Local(textKey))
            .RequiresPrivilege(Privilege.chat)
            .RequiresPlayer()
            .WithArgs(arguments)
            .HandleWith(args =>
            {
                string Typed(int index) => args.Parsers[index].IsMissing ? "" : (args[index] as string ?? "").Trim();
                return ToResult(Run((IServerPlayer)args.Caller.Player!, word ?? Typed(0).ToLowerInvariant(), Typed(arguments.Length - 1)));
            });
    }

    private static TextCommandResult ToResult(Answer answer) => answer.Success ? TextCommandResult.Success(answer.Text) : TextCommandResult.Error(answer.Text);

    /// <param name="arguments">What stands behind "/companion" or "/trks-companions" already.</param>
    public IEnumerable<KeyValuePair<string, string>> Suggest(IServerPlayer player, string[] arguments)
    {
        if (arguments.Length == 0) return Words.Select(word => KeyValuePair.Create(word, player.Translate($"companion-{word}-description")));
        var names = Own(player).Select(info => KeyValuePair.Create(info.Name, ""));
        return arguments switch
        {
            ["search"] or ["gather"] => names.Concat(FindWords.Select(word => KeyValuePair.Create(word, ""))),
            [_] when arguments[0] != "list" => names,
            ["search", _] or ["gather", _] => FindWords.Select(word => KeyValuePair.Create(word, "")),
            ["share", _] => SharingWords.Where(word => word != "guild" || GuildLink.IsThere(api)).Select(word => KeyValuePair.Create(word, "")),
            ["release", _] => [KeyValuePair.Create("confirm", "")],
            _ => []
        };
    }

    private IEnumerable<CompanionInfo> Own(IServerPlayer player) => companions.ListFor(player).Companions.Where(info => info.IsMine);

    private Answer Run(IServerPlayer player, string word, string rest)
    {
        if (word is "" or "list") return List(player);

        // The name comes first and may have spaces, so the longest one that fits counts.
        var found = Own(player).Where(info => rest.StartsWith(info.Name, StringComparison.OrdinalIgnoreCase) && (rest.Length == info.Name.Length || rest[info.Name.Length] == ' ')).MaxBy(info => info.Name.Length);
        string behind = found == null ? "" : rest[found.Name.Length..].Trim();
        if (Orders.Contains(word))
        {
            // Behind "search" and "gather" can stand what to look for, with or without a name before it.
            bool canChoose = word is "search" or "gather";
            int kind = canChoose ? Array.IndexOf(FindWords, (found == null ? rest : behind).ToLowerInvariant()) : -1;
            if (rest != "" && found == null && kind < 0) return (false, player.Translate("companion-unknown", rest));
            if (canChoose && behind != "" && kind < 0) return (false, player.Translate("companion-usage"));
            string name = word switch { "go" => "GoTo", "stop" => "StopWork", _ => word };
            var request = new CompanionRequest { Action = Enum.Parse<CompanionAction>(name, ignoreCase: true), Id = found?.Id ?? "", Value = Math.Max(0, kind) };
            if (word == "go")
            {
                if (player.CurrentBlockSelection?.Position is not { } place) return (false, player.Translate("companion-go-where"));
                (request.X, request.Y, request.Z) = (place.X + 0.5, place.Y + 1, place.Z + 0.5);
            }
            return companions.Run(player, request);
        }

        if (word == "character")
        {
            var shown = Own(player).Where(info => found == null || info.Id == found.Id).ToList();
            if (rest != "" && found == null) return (false, player.Translate("companion-unknown", rest));
            return (true, shown.Count == 0 ? player.Translate("companion-none") : string.Join("\n", shown.Select(info => Describe(player, info))));
        }

        if (word is not ("name" or "share" or "release")) return (false, player.Translate("companion-usage"));
        if (found == null) return (false, player.Translate("companion-unknown", rest));
        switch (word)
        {
            case "name":
                return companions.Run(player, new() { Action = CompanionAction.Rename, Id = found.Id, Text = behind });
            case "share":
                int value = Array.IndexOf(SharingWords, behind.ToLowerInvariant());
                return value < 0 ? (false, player.Translate("companion-usage")) : companions.Run(player, new() { Action = CompanionAction.Share, Id = found.Id, Value = value });
            default:
                return behind.Equals("confirm", StringComparison.OrdinalIgnoreCase)
                    ? companions.Run(player, new() { Action = CompanionAction.Release, Id = found.Id })
                    : (true, player.Translate("companion-release-confirm", found.Name));
        }
    }

    private Answer List(IServerPlayer player)
    {
        var lines = Own(player).Select(info => player.Translate("companion-list-line", info.Name, player.Translate("companion-state-" + StateOf(info)), info.Health, info[Trait.Food], info[Trait.Water], info[Trait.Energy], info[Trait.Trust])).ToList();
        return lines.Count == 0 ? (true, player.Translate("companion-none")) : (true, string.Join("\n", lines));
    }

    private static string Describe(IServerPlayer player, CompanionInfo info)
    {
        string temperament = "companion-temperament-" + info.Temperament.ToString().ToLowerInvariant();
        var perks = info.Perks.Select(number => Perk.Of((PerkId)number)).Select(perk => player.Translate((info.LearnedPerks & perk.Bit) != 0 ? "companion-perk-line" : "companion-perk-line-missing",
            player.Translate("companion-perk-" + perk.Key), player.Translate($"companion-perk-{perk.Key}-hint"), perk.Trait is { } trait ? player.Translate("companion-trait-" + trait.ToString().ToLowerInvariant()) : "", perk.Needed));
        return string.Join("\n", perks.Prepend(player.Translate("companion-character-line", info.Name, player.Translate(temperament), player.Translate(temperament + "-hint"))));
    }

    /// <summary>One word for what it does, the end of the text keys "companion-state-...".</summary>
    public static string StateOf(CompanionInfo info) => info switch
    {
        { HurtHours: > 0 } => "hurt",
        { Place: CompanionPlace.InTrap } => "trap",
        { Place: CompanionPlace.InPack } => "pack",
        { Place: CompanionPlace.Away } => "away",
        { Work: not WorkKind.None } => "work-" + info.Work.ToString().ToLowerInvariant(),
        { WaitsOutside: true } => "outside",
        _ => info.Order.ToString().ToLowerInvariant()
    };

    /// <summary>The companion the admin looks at, or the nearest one, no matter whose it is.</summary>
    private Answer ForNearest(TextCommandCallingArgs args, System.Func<CompanionBehavior, string, string> change)
    {
        string language = PlayerText.LanguageOf(args.Caller);
        if (args.Caller.Player is not IServerPlayer player) return (false, PlayerText.In(language, "debug-needs-player"));
        var target = player.CurrentEntitySelection?.Entity?.GetBehavior<CompanionBehavior>() is { Data.IsTame: true } looked ? looked
            : api.World.GetNearestEntity(player.Entity.Pos.XYZ, 12, 6, entity => entity.Alive && entity.GetBehavior<CompanionBehavior>() is { Data.IsTame: true })?.GetBehavior<CompanionBehavior>();
        return target == null ? (false, PlayerText.In(language, "admin-companion-none")) : (true, change(target, language));
    }

    /// <summary>Tames the animal the admin looks at, or the nearest one.</summary>
    private Answer TameNearest(IServerPlayer? player, string language)
    {
        if (player == null) return (false, PlayerText.In(language, "debug-needs-player"));
        if (!companions.IsOn) return (false, PlayerText.In(language, "companion-off"));
        var target = player.CurrentEntitySelection?.Entity?.GetBehavior<CompanionBehavior>()
            ?? api.World.GetNearestEntity(player.Entity.Pos.XYZ, 12, 6, entity => entity.Alive && entity.GetBehavior<CompanionBehavior>() is { Data.IsTame: false })?.GetBehavior<CompanionBehavior>();
        if (target == null || target.Data.IsTame) return (false, PlayerText.In(language, "admin-tame-none"));
        companions.Tame(player, target);
        return (true, PlayerText.In(language, "admin-tame-done", target.Data.Name));
    }
}
