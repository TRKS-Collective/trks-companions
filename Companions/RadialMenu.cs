using System;
using System.Collections.Generic;
using System.Linq;
using TrksCore.Internal.Ui;
using Vintagestory.API.Client;
using Vintagestory.API.MathTools;

namespace TrksCompanions;

/// <summary>
/// The wheel with the orders. The middle says for whom they are, a click there or the mouse wheel changes to the next companion or to all.
/// "Work" shows other parts. How it looks and how the mouse works in it comes from TRKS Core.
/// </summary>
public class RadialMenu(ICoreClientAPI capi, Action<CompanionRequest> send, Action<string> openWindow) : UiWheel(capi)
{
    /// <summary>What a part does that is not an order.</summary>
    private enum Opens { Nothing, Window, Work, Orders }

    /// <param name="TextKey">The name. The sentence that explains it has the same key with "-about" at the end.</param>
    private sealed record Part(string TextKey, UiIconKind Icon, CompanionAction? Action, Opens Opens = Opens.Nothing);

    // Clockwise, the first one is at the top.
    private static readonly Part[] OrderParts =
    [
        new("companion-menu-follow", UiIconKind.Paws, CompanionAction.Follow),
        new("companion-menu-come", UiIconKind.Come, CompanionAction.Come),
        new("companion-menu-goto", UiIconKind.Flag, CompanionAction.GoTo),
        new("companion-menu-guard", UiIconKind.Shield, CompanionAction.Guard),
        new("companion-menu-work", UiIconKind.Pick, null, Opens.Work),
        new("companion-menu-window", UiIconKind.Page, null, Opens.Window),
        new("companion-menu-home", UiIconKind.House, CompanionAction.Home),
        new("companion-menu-roam", UiIconKind.Wander, CompanionAction.Roam),
        new("companion-menu-stay", UiIconKind.Stop, CompanionAction.Stay),
        new("companion-menu-pet", UiIconKind.Heart, CompanionAction.Pet),
        new("companion-menu-carry", UiIconKind.Bag, CompanionAction.Carry)
    ];

    // The same place in the wheel while the companion sits in the backpack.
    private static readonly Part SetDown = new("companion-menu-setdown", UiIconKind.Bag, CompanionAction.Carry);

    private static readonly Part[] WorkParts =
    [
        new("companion-menu-search", UiIconKind.Search, CompanionAction.Search),
        new("companion-menu-gather", UiIconKind.Basket, CompanionAction.Gather),
        new("companion-menu-dig", UiIconKind.Shovel, CompanionAction.Dig),
        new("companion-menu-back", UiIconKind.Back, null, Opens.Orders),
        new("companion-menu-stopwork", UiIconKind.Stop, CompanionAction.StopWork),
        new("companion-menu-hunt", UiIconKind.Target, CompanionAction.Hunt),
        new("companion-menu-track", UiIconKind.Paws, CompanionAction.Track)
    ];

    private bool showsWork;
    private CompanionList list = new();
    private Vec3d? place;

    // The companion the menu is for. Empty means all.
    private string selected = "";

    /// <param name="lookedAt">For "Go there". Null if the player looks into the sky.</param>
    public void Open(CompanionList newList, Vec3d? lookedAt)
    {
        list = newList;
        place = lookedAt;
        showsWork = false;
        KeepSelection();
        TryOpen();
    }

    public void Update(CompanionList newList)
    {
        list = newList;
        if (!IsOpened()) return;
        KeepSelection();
        Rebuild();
    }

    // ---- For whom ----

    /// <summary>All ids that can be chosen. "All" only makes sense with two or more own ones.</summary>
    private List<string> Choices
    {
        get
        {
            var ids = list.Companions.Select(info => info.Id).ToList();
            if (list.Companions.Count(info => info.IsMine) > 1) ids.Add("");
            return ids;
        }
    }

    private CompanionInfo? Selected => list.Companions.Find(info => info.Id == selected);

    private void KeepSelection()
    {
        var choices = Choices;
        if (choices.Count > 0 && !choices.Contains(selected)) selected = choices[0];
    }

    protected override void OnNext(int step)
    {
        var choices = Choices;
        if (choices.Count < 2) return;
        selected = choices[GameMath.Mod(choices.IndexOf(selected) + step, choices.Count)];
        capi.Gui.PlaySound("menubutton_press");
        Rebuild();
    }

    // ---- What the wheel shows ----

    protected override string WheelId => "trkscompanions-companionmenu";

    protected override UiWheelMiddle MiddleText
    {
        get
        {
            string hint = Choices.Count > 1 ? CompanionClient.Text("companion-menu-change") : "";
            if (Selected is not { } info) return new UiWheelMiddle(CompanionClient.Text("companion-menu-all"), Hint: hint);
            return new UiWheelMiddle(info.Name, CompanionClient.Text("companion-state-" + CompanionCommands.StateOf(info)), Math.Clamp(info.Health / 100.0, 0, 1),
                CompanionClient.Text("companion-menu-health", info.Health), hint);
        }
    }

    protected override IReadOnlyList<UiWheelPart> Parts => (showsWork ? WorkParts : OrderParts).Select(ToWheelPart).ToList();

    private UiWheelPart ToWheelPart(Part part)
    {
        if (part.Action == CompanionAction.Carry && Selected?.Place == CompanionPlace.InPack) part = SetDown;
        return new UiWheelPart(part.Icon, CompanionClient.Text(part.TextKey), CompanionClient.Text(part.TextKey + "-about"), () => Choose(part), IsPossible(part),
            ClosesWheel: part.Opens is not (Opens.Work or Opens.Orders));
    }

    private bool IsPossible(Part part)
    {
        if (part.Opens == Opens.Work) return list.CanWork && (Selected == null || Selected is { HurtHours: 0, Place: CompanionPlace.Near, IsYoung: false });
        if (part.Action == null) return true;
        if (part.Action == CompanionAction.Carry) return Selected is { IsMine: true, CanBeCarried: true, Place: CompanionPlace.Near or CompanionPlace.InPack };
        if (part.Action == CompanionAction.GoTo && place == null) return false;
        if (Selected is not { } info) return true;
        return info is { HurtHours: 0, Place: CompanionPlace.Near } && (part.Action != CompanionAction.Follow || info.IsMine) && (part.Action != CompanionAction.Home || info.HasBed)
            && (part.Action != CompanionAction.Hunt || info.CanHunt) && (part.Action != CompanionAction.StopWork || info.Work != WorkKind.None);
    }

    private void Choose(Part part)
    {
        if (part.Opens is Opens.Work or Opens.Orders)
        {
            showsWork = part.Opens == Opens.Work;
            Rebuild();
        }
        else if (part.Action is { } action) send(new CompanionRequest { Action = action, Id = selected, X = place?.X ?? 0, Y = place?.Y ?? 0, Z = place?.Z ?? 0 });
        else openWindow(selected);
    }
}
