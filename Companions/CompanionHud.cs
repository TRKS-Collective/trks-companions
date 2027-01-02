using System.Collections.Generic;
using System.Linq;
using TrksCore.Internal.Ui;
using Vintagestory.API.Client;

namespace TrksCompanions;

/// <summary>Name and health of the own companions at the edge of the screen. TRKS Core draws and moves it, here is only what it shows.</summary>
public class CompanionHud(ICoreClientAPI capi) : UiHud(capi, "trkscompanions-hud")
{
    public List<CompanionInfo> Companions { get; set; } = new();

    protected override List<UiHudLine> Lines => Companions.Select(info => new UiHudLine(info.Name, info.HurtHours > 0 ? $"{info.HurtHours} h" : $"{info.Health} %", info.Health / 100.0)).ToList();

    protected override List<UiHudLine> SampleLines => [new("Alva", "100 %", 1), new("Rocky", "55 %", 0.55)];

    protected override string Hint => CompanionClient.Text("companion-hud-drag");

    // Below the place where the health display of TRKS Guilds begins, which has room for eight members there.
    protected override int DefaultTop => 280;
}
