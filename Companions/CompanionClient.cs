using System;
using System.Collections.Generic;
using System.Linq;
using TrksCore.Internal.Ui;
using TrksCore.Internal.Window;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.Config;
using Vintagestory.API.MathTools;

namespace TrksCompanions;

/// <summary>Client part: the key for the menu, the menu itself, the window and what the display at the edge of the screen shows.</summary>
public class CompanionClient : IDisposable
{
    private const string HotkeyCode = "trkscompanions-companions";

    /// <summary>How far a companion can be sent with "Go there".</summary>
    private const float PointDistance = 50;

    private readonly ICoreClientAPI api;
    private IClientNetworkChannel? channel;
    private CompanionList list = new();
    private CompanionHud? hud;
    private RadialMenu? menu;
    private CompanionDialog? dialog;
    private UiHudDialog? hudDialog;
    private CompanionMap? map;

    public CompanionClient(ICoreClientAPI api)
    {
        this.api = api;
    }

    public static string Text(string key, params object[] args) => Lang.Get($"{TrksCompanionsModSystem.LangDomain}:{key}", args);

    /// <summary>Whether companions run after sticks on this server.</summary>
    public bool CanPlay => list.CanPlay;

    public bool IsOn => list.IsOn;

    public bool CanCarryDead => list.CanCarryDead;

    private CompanionHud Hud => hud ??= new CompanionHud(api);

    public void Start()
    {
        channel = api.Network.RegisterChannel(CompanionNetwork.ChannelName);
        foreach (var type in CompanionNetwork.MessageTypes) channel.RegisterMessageType(type);
        channel.SetMessageHandler<CompanionList>(OnList);
        channel.SetMessageHandler<CompanionReply>(OnReply);

        map = new CompanionMap(api);
        map.Start();

        TrksWindow.AddButton(api, TrksCompanionsModSystem.LangDomain, () => Text("companion-window-button"), () => Text("companion-window-button-about"), () => OpenWindow(""), () => channel.Connected && list.IsOn);
        TrksWindow.AddSwitch(api, TrksCompanionsModSystem.LangDomain, () => Text("companion-hud-switch"), () => Hud.Visible, on => Hud.Visible = on, () => channel.Connected && list.IsOn);

        // The numpad is free in the game. 0 to 3 belong to other TRKS windows.
        api.Input.RegisterHotKey(HotkeyCode, Text("companion-hotkey"), GlKeys.Keypad4, HotkeyType.GUIOrOtherControls);
        api.Input.SetHotKeyHandler(HotkeyCode, _ => ToggleMenu());
    }

    public void Dispose()
    {
        map?.Dispose();
        menu?.Dispose();
        dialog?.Dispose();
        hudDialog?.Dispose();
        hud?.Dispose();
    }

    private void OnList(CompanionList newList)
    {
        list = newList;
        Hud.Companions = newList.Companions.Where(info => info.IsMine).ToList();
        Hud.Refresh();
        map?.Update(newList);
        menu?.Update(newList);
        dialog?.Update(newList);
    }

    private void OnReply(CompanionReply reply)
    {
        if (reply.Text == "") return;
        if (dialog?.IsOpened() == true) dialog.ShowReply(reply);
        else if (reply.Success) api.TriggerIngameDiscovery(this, "companion", reply.Text);
        else api.TriggerIngameError(this, "companion", reply.Text);
    }

    private bool ToggleMenu()
    {
        if (channel is not { Connected: true }) return false; // The server does not have the mod.
        if (menu?.IsOpened() == true) return menu.TryClose();
        if (dialog?.IsOpened() == true) return dialog.TryClose();
        if (list.Companions.Count == 0)
        {
            api.TriggerIngameError(this, "companion", Text(list.IsOn ? "companion-menu-none" : "companion-off"));
            return true;
        }

        // Where the player looks right now. When the menu is open, the mouse no longer looks around.
        menu ??= new RadialMenu(api, Send, id => OpenWindow(id));
        menu.Open(list, LookedAtPlace());
        return true;
    }

    private Vec3d? LookedAtPlace()
    {
        var player = api.World.Player.Entity;
        BlockSelection? block = null;
        EntitySelection? entity = null;
        api.World.RayTraceForSelection(player.Pos.XYZ.Add(player.LocalEyePos), player.Pos.Pitch, player.Pos.Yaw, PointDistance, ref block, ref entity, efilter: _ => false);
        if (block == null) return null;
        var place = block.Position.AddCopy(block.Face);
        return new Vec3d(place.X + 0.5, place.Y, place.Z + 0.5);
    }

    /// <summary>The player sneaks and clicks the animal with an empty hand.</summary>
    public void ShowGear(string id)
    {
        if (list.IsOn) OpenWindow(id, CompanionDialog.GearTopic);
    }

    private void OpenWindow(string id, string topic = "")
    {
        dialog ??= new CompanionDialog(api, Hud, Send, AdjustHud);
        dialog.Open(list, id, topic);
    }

    /// <summary>A small window for the size, the background and the place of the display.</summary>
    private void AdjustHud()
    {
        hudDialog ??= new UiHudDialog(api, Hud, "trkscompanions-hudlook", () => Text("companion-hud-look-title"));
        dialog?.TryClose(); // So the display is not hidden behind it.
        hudDialog.TryOpen();
    }

    private void Send(CompanionRequest request) => channel!.SendPacket(request);
}
