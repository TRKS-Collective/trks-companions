using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using TrksCore.Internal.Ui;
using Vintagestory.API.Client;
using Vintagestory.API.Config;

namespace TrksCompanions;

/// <summary>The window with everything about one companion: how it feels, what it learned, what it wears and carries, and who may give it orders.</summary>
public class CompanionDialog : UiWindow
{
    private const double Width = 680, Space = 14, RowSpace = 8, FieldHeight = 326, ExplanationHeight = 62, AboutHeight = 30, FooterHeight = 44;

    // The tabs. The names are also the end of their text keys.
    private const string NeedsTopic = "needs", SkillsTopic = "skills", CharacterTopic = "character", SettingsTopic = "settings";
    public const string GearTopic = "gear";

    private static readonly Trait[] Needs = [Trait.Food, Trait.Water, Trait.Energy, Trait.Stability, Trait.Nutrition, Trait.Activity];

    private readonly CompanionHud hud;
    private readonly Action<CompanionRequest> send;
    private readonly Action adjustHud;
    private CompanionList list = new();
    private string selected = "", topic = NeedsTopic, typedName = "";
    private bool isSure;
    private CompanionReply reply = new();

    // The gear the player looks into at the moment, and what was visible of it when the window was built.
    private CompanionBehavior? looksInto;
    private object? shownGear;
    private float secondsToLook;

    public CompanionDialog(ICoreClientAPI capi, CompanionHud hud, Action<CompanionRequest> send, Action adjustHud) : base(capi)
    {
        this.hud = hud;
        this.send = send;
        this.adjustHud = adjustHud;
    }

    protected override string WindowId => "trkscompanions-companions";

    protected override string Title => Text("companion-title", Own.Count, list.MaxPerPlayer);

    // With two or more there is one more row, for choosing.
    protected override (double Width, double Height) ContentSize => (Width, Own.Count == 0 ? 130 : (Own.Count > 1 ? 42 : 0) + 40 + AboutHeight + FieldHeight + 8 + ExplanationHeight + FooterHeight);

    private List<CompanionInfo> Own => list.Companions.Where(info => info.IsMine).ToList();

    private CompanionInfo? Selected => list.Companions.Find(info => info.IsMine && info.Id == selected);

    private static string Text(string key, params object[] args) => CompanionClient.Text(key, args);

    /// <param name="newTopic">Empty for the one that was open last.</param>
    public void Open(CompanionList newList, string id, string newTopic)
    {
        list = newList;
        reply = new();
        if (newTopic != "") topic = newTopic;
        Select(id);
        TryOpen();
    }

    public void Update(CompanionList newList)
    {
        // Small changes come every few seconds. Only what is visible right now is worth a new picture.
        string before = Visible(list);
        list = newList;
        if (!IsOpened() || Visible(newList) == before) return;

        // While the player types a name, the window must not lose the cursor.
        if (Page?.Get<UiTextInput>("name")?.HasFocus != true) Rebuild();
    }

    private string Visible(CompanionList companions)
    {
        var all = companions.Companions.Where(info => info.IsMine).ToList();
        string values = all.Find(info => info.Id == selected) is not { } info ? "" : topic switch
        {
            NeedsTopic => string.Join(",", Needs.Select(trait => info[trait]).Append(info.Health)),
            SkillsTopic => string.Join(",", CompanionData.Learned.Select(trait => info[trait])),
            CharacterTopic => $"{info.Temperament} {info.LearnedPerks} {string.Join(",", CompanionData.Learned.Select(trait => info[trait]))}",
            SettingsTopic => $"{info.LooksFor} {info.Sharing} {companions.CanShareWithGuild}",
            _ => ""
        } + $"{info.Age} {CompanionCommands.StateOf(info)} {info.HurtHours}";
        return $"{companions.MaxPerPlayer} {string.Join(",", all.Select(one => one.Id + one.Name))} {values}";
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
        selected = own.Exists(info => info.Id == id) ? id : Selected?.Id ?? own.FirstOrDefault()?.Id ?? "";
        typedName = Selected?.Name ?? "";
        isSure = false;
        if (IsOpened()) Rebuild();
    }

    private void ShowTopic(string name)
    {
        topic = name;
        isSure = false;
        reply = new();
        Rebuild(toTop: true);
    }

    // ---- Building it ----

    protected override void Build(UiPage page)
    {
        var own = Own;
        if (Selected == null && own.Count > 0)
        {
            selected = own[0].Id;
            typedName = own[0].Name;
        }
        LookInside();
        if (Selected is not { } info)
        {
            page.Text(0, 0, Width, Text("companion-window-none"));
            return;
        }

        double y = 0;
        if (own.Count > 1)
        {
            double width = Math.Min(160, (Width + 8) / own.Count - 8);
            for (int i = 0; i < own.Count; i++)
            {
                string id = own[i].Id;
                page.Button(i * (width + 8), 0, width, own[i].Name, () => Select(id)).IsSelected = id == selected;
            }
            y = 42;
        }

        string kind = Text((info.IsYoung ? "companion-young-" : "companion-kind-") + info.Kind);
        string state = info.HurtHours > 0 ? Text("companion-window-hurt", info.HurtHours) : Text("companion-state-" + CompanionCommands.StateOf(info));
        page.Text(0, y, Width, Text("companion-window-about", kind, (info.Age / 10.0).ToString("0.#", CultureOf(Lang.CurrentLocale)), state));
        y += AboutHeight;
        y += page.Tabs(0, y, Width, new[] { NeedsTopic, SkillsTopic, CharacterTopic, GearTopic, SettingsTopic }.Select(name => (name, Text("companion-window-tab-" + name))).ToList(), topic, ShowTopic);

        page.Inset(0, y, Width, FieldHeight);
        switch (topic)
        {
            case SkillsTopic: BuildSkills(page, y + 4, info); break;
            case CharacterTopic: BuildCharacter(page, y + 4, info); break;
            case GearTopic: BuildGear(page, y + 4, info); break;
            case SettingsTopic: BuildSettings(page, y + 4, info); break;
            default: BuildNeeds(page, y + 4, info); break;
        }
        y += FieldHeight + 8;

        page.Inset(0, y, Width, ExplanationHeight);
        page.ChangingText(Space, y + 7, Width - 2 * Space, ExplanationHeight - 9, "", UiLook.Current.Muted, "explanation");
        y += ExplanationHeight + FooterHeight - 32;
        page.Button(Width - 150, y, 150, Text("companion-window-done"), () => TryClose(), UiButtonKind.Primary);
    }

    protected override void OnBuilt(UiPage page)
    {
        if (reply.Text != "") ShowMessage(reply.Text, !reply.Success, "explanation");
        else Explain(Text("companion-window-explain-" + topic));
    }

    /// <summary>In the field at the bottom.</summary>
    private void Explain(string text)
    {
        if (Page?.Get<GuiElementDynamicText>("explanation") is not { } line) return;
        line.Font.Color = UiLook.Current.MutedColor;
        line.SetNewText(text, forceRedraw: true);
    }

    /// <summary>What it needs now. Little is bad, so the bars go from green to red.</summary>
    private void BuildNeeds(UiPage page, double y, CompanionInfo info)
    {
        const double height = 46;
        foreach (var (key, value) in Needs.Select(trait => (trait.ToString().ToLowerInvariant(), info[trait])).Prepend(("health", info.Health)))
        {
            BuildBar(page, y, height, key, $"{value} %", value / 100.0, UiLook.HealthColor(value / 100.0));
            y += height;
        }
    }

    /// <summary>What it learned, with the name of its level.</summary>
    private void BuildSkills(UiPage page, double y, CompanionInfo info)
    {
        const double height = 39;
        foreach (var trait in CompanionData.Learned)
        {
            int points = info[trait];
            BuildBar(page, y, height, trait.ToString().ToLowerInvariant(), Text("companion-window-level", Text("companion-level-" + CompanionData.LevelOf(points)), points), points / 100.0, null, 170);
            y += height;
        }
    }

    /// <summary>What it is like, and what it can do that other animals cannot.</summary>
    private void BuildCharacter(UiPage page, double y, CompanionInfo info)
    {
        const double top = 52, height = 44, stateWidth = 210;
        string temperament = "companion-temperament-" + info.Temperament.ToString().ToLowerInvariant(), hint = Text(temperament + "-hint");
        page.Row(4, y + 1, Width - 8, top - 2, () => Explain(hint));
        page.Text(Space, y + 7, 180, Text("companion-window-temperament"), UiLook.Current.Name);
        page.Muted(Space, y + 27, Width - 2 * Space, Text(temperament + "-about"));
        page.Text(Width - Space - stateWidth, y + 7, stateWidth, Text(temperament), align: EnumTextOrientation.Right);
        page.Divider(Space, y + top - 1, Width - 2 * Space);
        y += top;

        foreach (var perk in info.Perks.Where(number => Enum.IsDefined((PerkId)number)).Select(number => Perk.Of((PerkId)number)))
        {
            bool hasIt = (info.LearnedPerks & perk.Bit) != 0;
            string explanation = Text($"companion-perk-{perk.Key}-hint");
            page.Row(4, y + 1, Width - 8, height - 2, () => Explain(explanation));
            page.Text(Space, y + 12, Width - 3 * Space - stateWidth, Text("companion-perk-" + perk.Key), hasIt ? UiLook.Current.Name : UiLook.Current.Muted);

            // A pup has to grow up first.
            if (hasIt) page.Text(Width - Space - stateWidth, y + 12, stateWidth, Text(perk.Trait == null ? "companion-perk-native" : "companion-perk-learned"), align: EnumTextOrientation.Right);
            else if (perk.Trait is not { } trait || info.IsYoung) page.Text(Width - Space - stateWidth, y + 12, stateWidth, Text("companion-perk-young"), UiLook.Current.Muted, EnumTextOrientation.Right);
            else
            {
                string key = trait.ToString().ToLowerInvariant();
                page.Text(Width - Space - stateWidth, y + 3, stateWidth, Text("companion-perk-needs", Text("companion-trait-" + key), info[trait], perk.Needed), UiLook.Current.Muted, EnumTextOrientation.Right);
                page.Bar(Width - Space - stateWidth, y + 26, stateWidth, Math.Min(1, info[trait] / (double)perk.Needed), height: 9);
            }
            page.Divider(Space, y + height - 1, Width - 2 * Space);
            y += height;
        }
    }

    private void BuildBar(UiPage page, double y, double height, string key, string value, double share, double[]? color, double valueWidth = 90)
    {
        const double nameWidth = 180;
        double middle = y + height / 2;
        string hint = Text($"companion-trait-{key}-hint");
        page.Row(4, y + 1, Width - 8, height - 2, () => Explain(hint));
        page.Text(Space, middle - 10, nameWidth, Text("companion-trait-" + key), UiLook.Current.Name);
        page.Bar(Space + nameWidth, middle - 7, Width - 2 * Space - nameWidth - valueWidth, share, color);
        page.Text(Width - Space - valueWidth, middle - 10, valueWidth, value, align: EnumTextOrientation.Right);
        page.Divider(Space, y + height - 1, Width - 2 * Space);
    }

    private void BuildSettings(UiPage page, double y, CompanionInfo info)
    {
        const double height = 53, control = 250, right = Width - Space - control;

        // Name on the left with the explanation below, and on the right what the player changes.
        double Row(string key, params object[] args)
        {
            string hint = Text($"companion-window-{key}-hint", args);
            page.Row(4, y + 1, Width - 8, height - 2, () => Explain(hint));
            page.Text(Space, y + 7, right - 2 * Space, Text("companion-window-" + key), UiLook.Current.Name);
            page.Muted(Space, y + 27, right - 2 * Space, Text($"companion-window-{key}-about"));
            page.Divider(Space, y + height - 1, Width - 2 * Space);
            double middle = y + height / 2;
            y += height;
            return middle - 15;
        }

        double top = Row("name");
        page.Input(right, top, control - 132, typedName, onTyped: text => typedName = text, key: "name");
        page.Button(Width - Space - 124, top - 1, 124, Text("companion-window-rename"), () => Send(CompanionAction.Rename, text: typedName));

        top = Row("lookfor");
        AddChoice(page, right, top, control, "lookfor", info.CanFind.ToArray(), info.LooksFor, CompanionAction.LookFor);

        top = Row("share", CompanionModule.TrustToShare);
        var sharing = Enum.GetValues<CompanionSharing>().Where(value => value != CompanionSharing.Guild || list.CanShareWithGuild).ToArray();
        AddChoice(page, right, top, control, "share", sharing, info.Sharing, CompanionAction.Share);

        top = Row("hud");
        page.Button(right, top - 1, control - UiSwitch.Width - 12, Text("companion-window-hud-look"), adjustHud);
        page.Switch(Width - Space - UiSwitch.Width, top + 15 - UiSwitch.Height / 2, hud.Visible, on => hud.Visible = on);

        top = Row("release");
        page.Button(right, top - 1, control, Text(isSure ? "companion-window-release-sure" : "companion-window-release-do"), OnRelease);
    }

    private void AddChoice<T>(UiPage page, double x, double y, double width, string name, T[] values, T value, CompanionAction action) where T : struct, Enum
        => page.DropDown(x, y, width, values.Select(NumberOf).ToArray(), values.Select(one => Text($"companion-{name}-{one.ToString().ToLowerInvariant()}")).ToArray(), NumberOf(value), number => Send(action, int.Parse(number)), name);

    private static string NumberOf<T>(T value) where T : struct, Enum => Convert.ToInt32(value).ToString();

    // ---- Gear ----

    /// <summary>The animal itself, if it is near enough to reach into its bag.</summary>
    private CompanionBehavior? Reachable
        => Selected is { Place: CompanionPlace.Near, EntityId: var id } && capi.World.GetEntityById(id) is { Alive: true } animal && animal.GetBehavior<CompanionBehavior>() is { Data.IsTame: true } companion && companion.Gear.IsInReach(capi.World.Player)
            ? companion : null;

    private object? VisibleGear() => topic != GearTopic ? null : looksInto == null ? "far" : looksInto.Gear.BagPlaces;

    /// <summary>Opens the gear of the animal when the player looks at it, and closes it when not. The server does the same on its side.</summary>
    private void LookInside()
    {
        var wanted = topic == GearTopic ? Reachable : null;
        if (wanted != looksInto)
        {
            CloseGear();
            if (wanted != null)
            {
                looksInto = wanted;
                capi.World.Player.InventoryManager.OpenInventory(wanted.Gear.Inventory);
                capi.Network.SendEntityPacket(wanted.entity.EntityId, CompanionBehavior.OpenGearPacket);
            }
        }
        shownGear = VisibleGear();
    }

    private void CloseGear()
    {
        if (looksInto == null) return;
        foreach (string key in new[] { "collar", "saddle", "bag", "places" }) Page?.Get<GuiElementItemSlotGrid>(key)?.OnGuiClosed(capi);
        ((Vintagestory.Common.PlayerInventoryManager)capi.World.Player.InventoryManager).CloseInventoryAndSync(looksInto.Gear.Inventory);
        looksInto = null;
    }

    public override void OnGuiClosed()
    {
        CloseGear();
        base.OnGuiClosed();
    }

    public override void OnRenderGUI(float dt)
    {
        base.OnRenderGUI(dt);
        if (topic != GearTopic || (secondsToLook -= dt) > 0) return;
        secondsToLook = 0.25f;
        if (Reachable != looksInto || !Equals(shownGear, VisibleGear())) capi.Event.EnqueueMainThreadTask(() => { if (IsOpened()) Rebuild(); }, "trkscompanions-gear");
    }

    private void BuildGear(UiPage page, double y, CompanionInfo info)
    {
        double inner = Width - 2 * Space;
        if (looksInto == null)
        {
            page.Text(Space, y + 12, inner, Text(info.Place == CompanionPlace.InPack ? "companion-gear-inpack" : "companion-gear-far", info.Name));
            return;
        }

        const double height = 60, textLeft = Space + 66;
        int places = looksInto.Gear.BagPlaces;
        void Row(string key, int slot, string about)
        {
            string hint = Text($"companion-gear-{key}-hint");
            page.Row(4, y + 1, Width - 8, height - 2, () => Explain(hint));
            AddSlots(page, Space, y + 4, 1, [slot], key);
            page.Text(textLeft, y + 9, inner - 66, Text("companion-gear-" + key), UiLook.Current.Name);
            page.Muted(textLeft, y + 30, inner - 66, about);
            page.Divider(Space, y + height - 1, inner);
            y += height;
        }

        Row("collar", CompanionGear.CollarSlot, Text("companion-gear-collar-about"));
        var species = looksInto.Species;
        if (species.Mount == MountKind.Own) Row("saddle", CompanionGear.SaddleSlot, Text("companion-gear-saddle-about"));
        Row("bag", CompanionGear.BagSlot, Text(species.IsYoung ? "companion-gear-bag-young" : species.Size == AnimalSize.Small ? "companion-gear-bag-small" : species.Mount == MountKind.Game ? "companion-gear-bag-game" : "companion-gear-bag-about", places));
        if (places == 0) return;
        page.Text(Space, y + 7, inner, Text("companion-gear-content"), UiLook.Current.Name);
        AddSlots(page, Space, y + 30, BagColumns, Enumerable.Range(CompanionGear.FirstBagPlace, places).ToArray(), "places");
    }

    private const int BagColumns = 6;

    private void AddSlots(UiPage page, double x, double y, int columns, int[] slots, string key)
    {
        const double size = 51;
        long animal = looksInto!.entity.EntityId;
        page.Add(new GuiElementItemSlotGrid(capi, looksInto.Gear.Inventory, packet => capi.Network.SendEntityPacketWithOffset(animal, 0, packet), columns, slots, page.At(x, y, columns * size, size * ((slots.Length + columns - 1) / columns))), key, true);
    }

    // ---- What the player does ----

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

    /// <summary>The second click counts, because it cannot be taken back.</summary>
    private void OnRelease()
    {
        if (isSure) Send(CompanionAction.Release);
        isSure = !isSure;
        Rebuild();
    }
}
