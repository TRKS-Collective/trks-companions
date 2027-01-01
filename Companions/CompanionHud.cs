using System;
using System.Collections.Generic;
using System.Linq;
using Cairo;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Config;

namespace TrksCompanions;

/// <summary>Name and health of the own companions at the edge of the screen. The player moves it with the mouse whenever the mouse is free, and switches it off in the companion window.</summary>
public class CompanionHud : HudElement
{
    private const string HiddenSetting = "trkscompanions-hud-hidden", LeftSetting = "trkscompanions-hud-left", TopSetting = "trkscompanions-hud-top";
    private const double Width = 150, Padding = 4, TitleHeight = 18, RowHeight = 19, BarHeight = 16, ValueWidth = 48, TextInset = 5;

    // Below the place where the health display of TRKS Guilds begins, which has room for eight members there.
    private const int DefaultTop = 280;

    private static int DefaultLeft => (int)GuiStyle.DialogToScreenPadding;

    private List<CompanionInfo> companions = new();
    private bool isHovered;

    // Where the player holds the display while moving it, from its corner. Null if they do not.
    private (double X, double Y)? grip;

    public CompanionHud(ICoreClientAPI capi) : base(capi)
    {
        capi.Event.MouseDown += OnGrab;
        capi.Event.MouseMove += OnMove;
        capi.Event.MouseUp += OnRelease;
    }

    public override bool Focusable => false;

    public override bool ShouldReceiveKeyboardEvents() => false;

    public override bool ShouldReceiveMouseEvents() => false; // They come directly, see "Moving it".

    /// <summary>What the player chose. The game saves it with its own settings.</summary>
    public bool Visible
    {
        get => !capi.Settings.Bool[HiddenSetting];
        set
        {
            capi.Settings.Bool[HiddenSetting] = !value;
            Compose();
        }
    }

    public void Update(List<CompanionInfo> newCompanions)
    {
        // The news come each time a companion gets a little hungrier, but only these are visible here.
        bool isSame = newCompanions.Select(LineOf).SequenceEqual(companions.Select(LineOf));
        companions = newCompanions;
        if (!isSame) Compose();
    }

    public override void Dispose()
    {
        capi.Event.MouseDown -= OnGrab;
        capi.Event.MouseMove -= OnMove;
        capi.Event.MouseUp -= OnRelease;
        base.Dispose();
    }

    // ---- Moving it ----

    // These run before any window gets the mouse, so they have to leave alone what belongs to a window above.

    /// <summary>Whether the mouse is free, lies on the display and no window is in between.</summary>
    private bool IsUnderMouse(int x, int y)
    {
        if (!IsOpened() || capi.Input.MouseGrabbed || SingleComposer?.Bounds.PointInside(x, y) != true) return false;
        return !capi.Gui.OpenedGuis.Any(window => window != this && window.DialogType == EnumDialogType.Dialog && window.ShouldReceiveMouseEvents()
            && window.Composers.Values.Any(composer => composer.Bounds.PointInside(x, y)));
    }

    private void OnGrab(MouseEvent args)
    {
        // With an item in the hand of the mouse, the click is about the item.
        if (args.Button != EnumMouseButton.Left || !IsUnderMouse(args.X, args.Y) || capi.World.Player?.InventoryManager?.MouseItemSlot?.Empty == false) return;
        isHovered = true;
        Compose(isHeld: true); // Without the hint, which would cover the view.
        grip = (args.X - SingleComposer.Bounds.absX, args.Y - SingleComposer.Bounds.absY);
        args.Handled = true;
    }

    private void OnMove(MouseEvent args)
    {
        // The mouse went back to looking around, for example because the player closed the last window with a key.
        if (capi.Input.MouseGrabbed) LetGo();

        if (grip is not { } held || SingleComposer?.Bounds is not { } bounds)
        {
            bool isUnderMouse = IsUnderMouse(args.X, args.Y);
            if (isUnderMouse == isHovered) return;
            isHovered = isUnderMouse;
            Compose();
            return;
        }
        double scale = RuntimeEnv.GUIScale;
        var (left, top) = OnScreen((args.X - held.X) / scale, (args.Y - held.Y) / scale, bounds.fixedWidth, bounds.fixedHeight);
        bounds.fixedX = left;
        bounds.fixedY = top;
        bounds.CalcWorldBounds();
    }

    private void OnRelease(MouseEvent args)
    {
        if (grip == null || args.Button != EnumMouseButton.Left) return;
        LetGo();
        args.Handled = true;
    }

    /// <summary>Keeps the place and shows what changed in the meantime.</summary>
    private void LetGo()
    {
        if (grip == null) return;
        grip = null;
        capi.Settings.Int[LeftSetting] = (int)Math.Round(SingleComposer.Bounds.fixedX);
        capi.Settings.Int[TopSetting] = (int)Math.Round(SingleComposer.Bounds.fixedY);
        Compose();
    }

    /// <summary>The nearest place where all of it is visible, also after the player changed the size of the game window.</summary>
    private (double Left, double Top) OnScreen(double left, double top, double width, double height)
    {
        double scale = RuntimeEnv.GUIScale;
        return (Math.Max(0, Math.Min(left, capi.Render.FrameWidth / scale - width)), Math.Max(0, Math.Min(top, capi.Render.FrameHeight / scale - height)));
    }

    // ---- Drawing it ----

    private void Compose(bool isHeld = false)
    {
        // Building it anew would take it out of the hand of the player.
        if (grip != null) return;
        if (!Visible || companions.Count == 0)
        {
            isHovered = false;
            TryClose();
            return;
        }

        double height = TitleHeight + companions.Count * RowHeight + 2 * Padding;
        double textLeft = Padding + TextInset, nameWidth = Width - 2 * textLeft - ValueWidth;

        // Outlined, so it stays readable on every background.
        CairoFont Font() => CairoFont.WhiteDetailText().WithFontSize(12).WithStroke([0, 0, 0, 0.7], 1.5);
        var nameFont = Font();
        var valueFont = Font().WithOrientation(EnumTextOrientation.Right);

        var (left, top) = OnScreen(capi.Settings.Int.Get(LeftSetting, DefaultLeft), capi.Settings.Int.Get(TopSetting, DefaultTop), Width, height);
        SingleComposer?.Dispose();
        var composer = capi.Gui.CreateCompo("trkscompanions-hud", ElementBounds.Fixed(EnumDialogArea.LeftTop, left, top, Width, height))
            .AddStaticCustomDraw(ElementBounds.Fixed(0, 0, Width, height), (context, _, bounds) => DrawBackground(context, bounds))
            .AddStaticText(CompanionClient.Text("companion-hud-title"), nameFont, ElementBounds.Fixed(textLeft, Padding, Width - 2 * textLeft, TitleHeight));
        double y = Padding + TitleHeight;
        foreach (var line in companions.Select(LineOf))
        {
            composer
                .AddStaticCustomDraw(ElementBounds.Fixed(Padding, y, Width - 2 * Padding, BarHeight), (context, _, bounds) => DrawBar(context, bounds, Math.Clamp(line.Share, 0, 1)))
                .AddStaticText(Shorten(line.Name, nameFont, nameWidth), nameFont, ElementBounds.Fixed(textLeft, y + 0.5, nameWidth, 20))
                .AddStaticText(line.Value, valueFont, ElementBounds.Fixed(Width - textLeft - ValueWidth, y + 0.5, ValueWidth, 20));
            y += RowHeight;
        }
        if (isHovered && !isHeld) composer.AddAutoSizeHoverText(CompanionClient.Text("companion-hud-drag"), CairoFont.WhiteDetailText(), 280, ElementBounds.Fixed(0, 0, Width, height), "hint");
        SingleComposer = composer.Compose();
        TryOpen();
    }

    /// <param name="Share">How full the bar is, from 0 to 1.</param>
    private sealed record Line(string Name, string Value, double Share);

    private static Line LineOf(CompanionInfo info) => new(info.Name, info.HurtHours > 0 ? $"{info.HurtHours} h" : $"{info.Health} %", info.Health / 100.0);

    /// <summary>Cut to one line, because a second one would lie on the bar.</summary>
    private static string Shorten(string name, CairoFont font, double width)
    {
        bool Fits(string text) => font.GetTextExtents(text).Width < GuiElement.scaled(width) - 2;

        if (Fits(name)) return name;
        int length = name.Length - 1;
        while (length > 1 && !Fits(name[..length] + "…")) length--;
        return name[..length].TrimEnd() + "…";
    }

    private void DrawBackground(Context context, ElementBounds bounds)
    {
        double radius = GuiElement.scaled(3);
        context.SetSourceRGBA(0.1, 0.08, 0.06, 0.5);
        GuiElement.RoundRectangle(context, bounds.drawX, bounds.drawY, bounds.InnerWidth, bounds.InnerHeight, radius);
        context.Fill();
        if (!isHovered) return;

        // A frame, so the player sees that it can be moved.
        double line = GuiElement.scaled(2);
        context.LineWidth = line;
        context.SetSourceRGBA(0.92, 0.62, 0.2, 0.9);
        GuiElement.RoundRectangle(context, bounds.drawX + line / 2, bounds.drawY + line / 2, bounds.InnerWidth - line, bounds.InnerHeight - line, radius);
        context.Stroke();
    }

    private static void DrawBar(Context context, ElementBounds bounds, double share)
    {
        context.SetSourceRGBA(0, 0, 0, 0.45);
        GuiElement.RoundRectangle(context, bounds.drawX, bounds.drawY, bounds.InnerWidth, bounds.InnerHeight, 2);
        context.Fill();
        if (share <= 0) return;

        // From green over yellow to red.
        context.SetSourceRGBA(share > 0.5 ? 1.6 * (1 - share) : 0.8, share > 0.5 ? 0.7 : 1.4 * share, 0.2, 0.85);
        GuiElement.RoundRectangle(context, bounds.drawX, bounds.drawY, Math.Max(4, bounds.InnerWidth * share), bounds.InnerHeight, 2);
        context.Fill();
    }
}
