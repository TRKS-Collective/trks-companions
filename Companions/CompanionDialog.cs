using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using TrksCore.Internal.Ui;
using Vintagestory.API.Client;
using Vintagestory.API.Config;

namespace TrksCompanions;

/// <summary>The window with everything about one companion: how it feels, what it learned, its name and who may give it orders.</summary>
public class CompanionDialog : UiWindow
{
    private const double Width = 720, Half = 345, Row = 25, Column = 140, TabsHeight = 44, PageHeight = 422;

    // What it needs now on the left, and what it learns over time on the right.
    private static readonly Trait[] Needs = [Trait.Food, Trait.Water, Trait.Energy, Trait.Stability, Trait.Nutrition];
    private static readonly Trait[] Learned = [Trait.Trust, Trait.Obedience, Trait.Social, Trait.Strength, Trait.Instinct, Trait.Endurance, Trait.Agility, Trait.Sense];

    private readonly CompanionHud hud;
    private readonly Action<CompanionRequest> send;
    private CompanionList list = new();
    private string selected = "";
    private string typedName = "";
    private bool isSure;
    private CompanionReply reply = new();

    public CompanionDialog(ICoreClientAPI capi, CompanionHud hud, Action<CompanionRequest> send) : base(capi)
    {
        this.hud = hud;
        this.send = send;
    }

    protected override string WindowId => "trkscompanions-companions";

    protected override string Title => Text("companion-title", Own.Count, list.MaxPerPlayer);

    protected override (double Width, double Height) ContentSize => (Width, Own.Count == 0 ? 130 : Own.Count == 1 ? PageHeight : TabsHeight + PageHeight);

    private List<CompanionInfo> Own => list.Companions.Where(info => info.IsMine).ToList();

    private static string Text(string key, params object[] args) => CompanionClient.Text(key, args);

    public void Open(CompanionList newList, string id)
    {
        list = newList;
        reply = new();
        Select(id);
        TryOpen();
    }

    public void Update(CompanionList newList)
    {
        list = newList;

        // While the player types a name, the window must not lose the cursor. The bars follow a moment later.
        if (IsOpened() && Page?.Get<UiTextInput>("name")?.HasFocus != true) Rebuild();
    }

    public void ShowReply(CompanionReply newReply)
    {
        reply = newReply;
        isSure = false;
        Rebuild();
    }

    private void Select(string id)
    {
        var own = Own;
        selected = own.Exists(info => info.Id == id) ? id : own.FirstOrDefault()?.Id ?? "";
        typedName = own.Find(info => info.Id == selected)?.Name ?? "";
        isSure = false;
        if (IsOpened()) Rebuild();
    }

    protected override void Build(UiPage page)
    {
        var own = Own;
        var info = own.Find(info => info.Id == selected) ?? own.FirstOrDefault();
        if (info == null)
        {
            page.Text(0, 0, Width, Text("companion-window-none"));
            return;
        }
        if (info.Id != selected)
        {
            selected = info.Id;
            typedName = info.Name;
        }

        double y = 0;
        if (own.Count > 1)
        {
            // One button for each companion.
            double width = Math.Min(160, (Width + 8) / own.Count - 8);
            for (int i = 0; i < own.Count; i++)
            {
                string id = own[i].Id;
                page.Button(i * (width + 8), 0, width, own[i].Name, () => Select(id)).IsSelected = id == selected;
            }
            y = TabsHeight;
        }

        string kind = Text((info.IsYoung ? "companion-young-" : "companion-kind-") + info.Kind);
        string state = info.HurtHours > 0 ? Text("companion-window-hurt", info.HurtHours) : Text("companion-state-" + CompanionCommands.StateOf(info));
        page.Text(0, y, Width, Text("companion-window-about", kind, (info.Age / 10.0).ToString("0.#", CultureOf(Lang.CurrentLocale)), state));
        y += 32;

        IEnumerable<(string, int)> Of(Trait[] traits) => traits.Select(trait => (trait.ToString().ToLowerInvariant(), info[trait]));
        BuildBars(page, 0, y, Text("companion-window-needs"), Of(Needs).Prepend(("health", info.Health)), areNeeds: true);
        BuildBars(page, Width - Half, y, Text("companion-window-learned"), Of(Learned), areNeeds: false);
        y += 38 + Learned.Length * Row + 12;

        // What it looks for when it is sent to search, and who else may give orders.
        BuildChoice(page, 0, y, "lookfor", Enum.GetValues<FindKind>(), info.LooksFor, CompanionAction.LookFor, Text("companion-window-lookfor-hint"));
        var sharing = Enum.GetValues<CompanionSharing>().Where(value => value != CompanionSharing.Guild || list.CanShareWithGuild).ToArray();
        BuildChoice(page, Width - Half, y, "share", sharing, info.Sharing, CompanionAction.Share, Text("companion-window-share-hint", CompanionModule.TrustToShare));
        y += 40;

        page.Text(0, y + 6, Column - 8, Text("companion-window-name"));
        page.Input(Column, y, Half - Column, typedName, onTyped: text => typedName = text, key: "name");
        page.Button(Width - Half, y - 1, 150, Text("companion-window-rename"), () => Send(CompanionAction.Rename, text: typedName));
        y += 40;

        page.ChangingText(0, y, Width, 24, "", key: "reply");
        y += 28;
        page.Button(0, y, 270, Text(isSure ? "companion-window-release-sure" : "companion-window-release"), OnRelease);
        page.Button(282, y, 230, Text(hud.Visible ? "companion-window-hud-hide" : "companion-window-hud-show"), OnToggleHud);
        page.Button(Width - 150, y, 150, Text("companion-window-done"), () => TryClose(), UiButtonKind.Primary);
    }

    protected override void OnBuilt(UiPage page) => ShowMessage(reply.Text, !reply.Success, "reply");

    /// <param name="areNeeds">From green to red. Otherwise in the colour of the window, because little is not bad there.</param>
    private static void BuildBars(UiPage page, double x, double y, string title, IEnumerable<(string Key, int Value)> bars, bool areNeeds)
    {
        y += page.Heading(x, y, Half, title);
        foreach (var (key, value) in bars)
        {
            page.Text(x, y, Column - 8, Text("companion-trait-" + key));
            page.Bar(x + Column, y + 3, Half - Column - 54, value / 100.0, areNeeds ? HealthColor(value / 100.0) : null);
            page.Text(x + Half - 50, y, 50, $"{value} %", align: EnumTextOrientation.Right);
            page.Hint(x, y, Half, Row - 1, Text("companion-trait-" + key + "-hint"));
            y += Row;
        }
    }

    private void BuildChoice<T>(UiPage page, double x, double y, string name, T[] values, T value, CompanionAction action, string hint) where T : struct, Enum
    {
        page.Text(x, y + 6, Column - 8, Text("companion-window-" + name));
        page.Hint(x, y, Column - 8, 30, hint);
        page.DropDown(x + Column, y, Half - Column, values.Select(NumberOf).ToArray(), values.Select(one => Text($"companion-{name}-{one.ToString().ToLowerInvariant()}")).ToArray(), NumberOf(value),
            number => Send(action, int.Parse(number)), name);
    }

    private static string NumberOf<T>(T value) where T : struct, Enum => Convert.ToInt32(value).ToString();

    private static double[] HealthColor(double share) => [share > 0.5 ? 1.6 * (1 - share) : 0.8, share > 0.5 ? 0.7 : 1.4 * share, 0.2, 1];

    /// <summary>For the comma or the point in numbers. Not every language code of the game is known to .NET.</summary>
    private static CultureInfo CultureOf(string language)
    {
        try
        {
            return CultureInfo.GetCultureInfo(language);
        }
        catch (CultureNotFoundException)
        {
            return CultureInfo.InvariantCulture;
        }
    }

    private void Send(CompanionAction action, int value = 0, string text = "") => send(new CompanionRequest { Action = action, Id = selected, Value = value, Text = text });

    private void OnToggleHud()
    {
        hud.Visible = !hud.Visible;
        Rebuild();
    }

    /// <summary>The second click counts, because it cannot be taken back.</summary>
    private void OnRelease()
    {
        if (isSure) Send(CompanionAction.Release);
        isSure = !isSure;
        Rebuild();
    }
}
