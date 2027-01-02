using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Cairo;
using TrksCore.Internal.Ui;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;
using Vintagestory.GameContent;

namespace TrksCompanions;

/// <summary>Client part: the own companions and live traps on the map and the minimap. Animals that are far away stand where they were seen last. The map gets a tab for each of both to switch them off.</summary>
public sealed class CompanionMap : IDisposable
{
    // The tab in the map is called like the text "game:maplayer-" with this code behind it.
    private const string LayerCode = "trkscompanions-companions", TrapLayerCode = "trkscompanions-traps";

    private const double IconSize = 28;
    private const float Depth = 62;

    // The map creates its layers by itself and hands nothing over. There is only one client at a time.
    private static CompanionMap? current;

    private readonly ICoreClientAPI api;
    private readonly Dictionary<MapIcon, LoadedTexture> icons = new();
    private List<CompanionInfo> companions = new();
    private List<TrapInfo> traps = new();

    private enum MapIcon { Near, Hurt, LastSeen, Trap, FullTrap }

    public CompanionMap(ICoreClientAPI api) => this.api = api;

    public void Start()
    {
        current = this;
        api.ModLoader.GetModSystem<WorldMapManager>()?.RegisterMapLayer<Layer>(LayerCode, 0.95);
        api.ModLoader.GetModSystem<WorldMapManager>()?.RegisterMapLayer<TrapLayer>(TrapLayerCode, 0.94);
    }

    public void Dispose()
    {
        foreach (var icon in icons.Values) icon.Dispose();
        icons.Clear();
        if (current == this) current = null;
    }

    /// <summary>Who carries a companion knows where it is, so those are not on the map.</summary>
    public void Update(CompanionList list)
    {
        traps = list.Traps;
        companions = !list.ShowsOnMap ? new() : list.Companions.Where(info => info.IsMine && info.Place is CompanionPlace.Near or CompanionPlace.Away && (info.X, info.Z) != (0, 0)).ToList();
    }

    private IEnumerable<CompanionInfo> Visible => companions.Where(info => info.IsMine && info.Dimension == api.World.Player.Entity.Pos.Dimension);

    private Vec2f PlaceOf(GuiElementMap element, CompanionInfo info)
    {
        var animal = info.Place == CompanionPlace.Near ? api.World.GetEntityById(info.EntityId) : null;
        var place = new Vec2f();
        element.TranslateWorldPosToViewPos(animal?.Pos.XYZ ?? new Vec3d(info.X, 0, info.Z), ref place);
        return place;
    }

    private void Draw(GuiElementMap element)
    {
        float size = (float)GuiElement.scaled(IconSize);
        foreach (var info in Visible)
        {
            var place = PlaceOf(element, info);
            if (place.X < 0 || place.Y < 0 || place.X > element.Bounds.InnerWidth || place.Y > element.Bounds.InnerHeight)
            {
                // The ones nearby wait at the edge, like the other players. An arrow to every old place would only be in the way.
                if (info.Place != CompanionPlace.Near) continue;
                element.ClampButPreserveAngle(ref place, 2);
            }
            var icon = IconFor(info.HurtHours > 0 ? MapIcon.Hurt : info.Place == CompanionPlace.Near ? MapIcon.Near : MapIcon.LastSeen);
            api.Render.Render2DTexture(icon.TextureId, (float)element.Bounds.renderX + place.X - size / 2, (float)element.Bounds.renderY + place.Y - size / 2, size, size, Depth);
        }
    }

    /// <summary>Name and what it does while the mouse is over it.</summary>
    private void OnHover(MouseEvent mouse, GuiElementMap element, StringBuilder text)
    {
        double reach = GuiElement.scaled(IconSize) / 2;
        foreach (var info in Visible)
        {
            var place = PlaceOf(element, info);
            if (Math.Abs(mouse.X - element.Bounds.renderX - place.X) > reach || Math.Abs(mouse.Y - element.Bounds.renderY - place.Y) > reach) continue;
            text.AppendLine(CompanionClient.Text("companion-map-hover", info.Name, CompanionClient.Text("companion-state-" + CompanionCommands.StateOf(info))));
            if (info.Place == CompanionPlace.Away) text.AppendLine(CompanionClient.Text("companion-map-lastseen"));
        }
    }

    private Vec2f PlaceOf(GuiElementMap element, TrapInfo trap)
    {
        var place = new Vec2f();
        element.TranslateWorldPosToViewPos(new Vec3d(trap.X + 0.5, trap.Y, trap.Z + 0.5), ref place);
        return place;
    }

    private IEnumerable<TrapInfo> VisibleTraps => api.World.Player.Entity.Pos.Dimension == 0 ? traps : [];

    private void DrawTraps(GuiElementMap element)
    {
        float size = (float)GuiElement.scaled(IconSize);
        foreach (var trap in VisibleTraps)
        {
            var place = PlaceOf(element, trap);
            if (place.X < 0 || place.Y < 0 || place.X > element.Bounds.InnerWidth || place.Y > element.Bounds.InnerHeight) continue;
            api.Render.Render2DTexture(IconFor(trap.HasAnimal ? MapIcon.FullTrap : MapIcon.Trap).TextureId, (float)element.Bounds.renderX + place.X - size / 2, (float)element.Bounds.renderY + place.Y - size / 2, size, size, Depth - 1);
        }
    }

    private void OnHoverTraps(MouseEvent mouse, GuiElementMap element, StringBuilder text)
    {
        double reach = GuiElement.scaled(IconSize) / 2;
        foreach (var trap in VisibleTraps)
        {
            var place = PlaceOf(element, trap);
            if (Math.Abs(mouse.X - element.Bounds.renderX - place.X) > reach || Math.Abs(mouse.Y - element.Bounds.renderY - place.Y) > reach) continue;
            text.AppendLine(CompanionClient.Text(trap.HasAnimal ? "trap-map-full" : "trap-map"));
        }
    }

    // ---- The picture ----

    private LoadedTexture IconFor(MapIcon kind)
    {
        if (!icons.TryGetValue(kind, out var icon)) icons[kind] = icon = Paint(kind);
        return icon;
    }

    /// <summary>A paw on a round patch of leather. Red if it is hurt, pale if nobody knows if it is still there. A trap is a crate, green if something is in it.</summary>
    private LoadedTexture Paint(MapIcon kind)
    {
        int size = (int)Math.Ceiling(GuiElement.scaled(IconSize));
        double middle = size / 2.0, alpha = kind == MapIcon.LastSeen ? 0.6 : 1;
        using var surface = new ImageSurface(Format.Argb32, size, size);
        using var context = new Context(surface);
        context.Arc(middle, middle, middle * 0.88, 0, Math.PI * 2);
        context.SetSourceRGBA(0.26, 0.16, 0.1, alpha);
        context.FillPreserve();
        context.LineWidth = middle * 0.14;
        double[] edge = kind == MapIcon.Hurt ? [0.9, 0.2, 0.16] : kind == MapIcon.FullTrap ? [0.45, 0.85, 0.4] : [0.95, 0.72, 0.32];
        context.SetSourceRGBA(edge[0], edge[1], edge[2], alpha);
        context.Stroke();
        if (kind is MapIcon.Trap or MapIcon.FullTrap) PaintCrate(context, middle);
        else UiIcon.Draw(context, UiIconKind.Paws, middle, middle, middle * 0.56, [0.98, 0.92, 0.8], alpha);
        return new LoadedTexture(api, api.Gui.LoadCairoTexture(surface, linearMag: true), size, size);
    }

    /// <summary>A wooden crate with bars.</summary>
    private static void PaintCrate(Context context, double middle)
    {
        double half = middle * 0.44;
        context.SetSourceRGBA(0.98, 0.92, 0.8, 1);
        context.LineWidth = middle * 0.13;
        context.LineJoin = LineJoin.Round;
        context.Rectangle(middle - half, middle - half * 0.85, half * 2, half * 1.7);
        foreach (double x in new[] { -half / 3, half / 3 })
        {
            context.MoveTo(middle + x, middle - half * 0.85);
            context.LineTo(middle + x, middle + half * 0.85);
        }
        context.Stroke();
    }

    public sealed class TrapLayer(ICoreAPI api, IWorldMapManager mapSink) : MapLayer(api, mapSink)
    {
        public override string Title => "Traps";
        public override string LayerGroupCode => TrapLayerCode;
        public override EnumMapAppSide DataSide => EnumMapAppSide.Client;

        public override void Render(GuiElementMap mapElem, float dt)
        {
            if (Active) current?.DrawTraps(mapElem);
        }

        public override void OnMouseMoveClient(MouseEvent args, GuiElementMap mapElem, StringBuilder hoverText)
        {
            if (Active) current?.OnHoverTraps(args, mapElem, hoverText);
        }
    }

    public sealed class Layer(ICoreAPI api, IWorldMapManager mapSink) : MapLayer(api, mapSink)
    {
        public override string Title => "Companions";
        public override string LayerGroupCode => LayerCode;
        public override EnumMapAppSide DataSide => EnumMapAppSide.Client;

        public override void Render(GuiElementMap mapElem, float dt)
        {
            if (Active) current?.Draw(mapElem);
        }

        public override void OnMouseMoveClient(MouseEvent args, GuiElementMap mapElem, StringBuilder hoverText)
        {
            if (Active) current?.OnHover(args, mapElem, hoverText);
        }
    }
}
