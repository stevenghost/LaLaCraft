using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Windowing;
using System;
using System.Numerics;

namespace LaLaCraft;

internal sealed class ModuleLauncherWindow : Window
{
    private readonly Action openFirmament;
    private readonly Action openBrilliant;

    public ModuleLauncherWindow(Action openFirmament, Action openBrilliant)
        : base(
            "LaLaCraft###LaLaCraftLauncher",
            ImGuiWindowFlags.AlwaysAutoResize | ImGuiWindowFlags.NoResize)
    {
        this.openFirmament = openFirmament;
        this.openBrilliant = openBrilliant;
    }

    public override void Draw()
    {
        ImGui.TextUnformatted("LaLaCraft");

        ImGui.Spacing();

        if (ImGui.Button("天穹街模块", new Vector2(180, 40)))
            this.openFirmament();

        ImGui.Spacing();

        if (ImGui.Button("辉煌工具模块", new Vector2(180, 40)))
            this.openBrilliant();
    }
}
