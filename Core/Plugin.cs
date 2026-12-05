using Dalamud.Game.Command;
using Dalamud.Interface.Windowing;
using Dalamud.IoC;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.Expansion;
using System;

namespace LaLaCraft;

public sealed class Plugin : IDalamudPlugin
{
    private const string CommandName = "/llc";

    [PluginService] internal static IDalamudPluginInterface PluginInterface { get; private set; } = null!;
    [PluginService] internal static ICommandManager CommandManager { get; private set; } = null!;
    [PluginService] internal static IClientState ClientState { get; private set; } = null!;
    [PluginService] internal static IObjectTable ObjectTable { get; private set; } = null!;
    [PluginService] internal static IPlayerState PlayerState { get; private set; } = null!;
    [PluginService] internal static IGameGui GameGui { get; private set; } = null!;
    [PluginService] internal static ITargetManager TargetManager { get; private set; } = null!;
    [PluginService] internal static IGameInventory GameInventory { get; private set; } = null!;
    [PluginService] internal static ICondition Condition { get; private set; } = null!;
    [PluginService] internal static IDataManager DataManager { get; private set; } = null!;
    [PluginService] internal static IFramework Framework { get; private set; } = null!;
    [PluginService] internal static IPluginLog Log { get; private set; } = null!;
    [PluginService] internal static ISigScanner SigScanner { get; private set; } = null!;

    private readonly WindowSystem windowSystem = new("LaLaCraft");
    private readonly ModuleLauncherWindow launcherWindow;
    private readonly MainWindow mainWindow;
    private readonly BrilliantWindow brilliantWindow;
    private readonly LaLaCraftController controller;

    public Plugin()
    {
        // 初始化 FFXIVClientStructs.Expansion 的签名解析器；
        // 否则 AgentCollectablesShop.RebuildSubmitItemsQuiet 等地址会一直是 null。
        ExpansionInterop.Init(SigScanner.SearchBase, out var unresolvedExpansionAddresses);
        if (unresolvedExpansionAddresses.Count > 0)
            Log.Warning(
                $"LaLaCraft: Expansion 未解析地址 {unresolvedExpansionAddresses.Count} 个");

        this.controller = new LaLaCraftController(
            PluginInterface,
            ClientState,
            ObjectTable,
            PlayerState,
            GameGui,
            CommandManager,
            TargetManager,
            GameInventory,
            Condition,
            DataManager,
            Log);

        this.mainWindow = new MainWindow(this.controller);
        this.brilliantWindow = new BrilliantWindow(this.controller, DataManager);
        this.launcherWindow = new ModuleLauncherWindow(
            this.OpenFirmament,
            this.OpenBrilliant);
        this.windowSystem.AddWindow(this.launcherWindow);
        this.windowSystem.AddWindow(this.mainWindow);
        this.windowSystem.AddWindow(this.brilliantWindow);

        PluginInterface.UiBuilder.Draw += this.windowSystem.Draw;
        PluginInterface.UiBuilder.OpenMainUi += this.OpenMainWindow;
        PluginInterface.UiBuilder.OpenConfigUi += this.OpenMainWindow;
        Framework.Update += this.OnFrameworkUpdate;

        CommandManager.AddHandler(CommandName, new CommandInfo(this.OnCommand)
        {
            HelpMessage = "打开 LaLaCraft 模块选择；/llc 天穹街 或 /llc 辉煌",
        });
    }

    private void OpenMainWindow()
    {
        this.launcherWindow.IsOpen = true;
    }

    private void OpenFirmament()
    {
        this.launcherWindow.IsOpen = false;
        this.brilliantWindow.IsOpen = false;
        this.mainWindow.IsOpen = true;
    }

    private void OpenBrilliant()
    {
        this.launcherWindow.IsOpen = false;
        this.mainWindow.IsOpen = false;
        this.brilliantWindow.IsOpen = true;
    }

    private void OnCommand(string command, string args)
    {
        var argument = (args ?? string.Empty).Trim();

        if (argument == "天穹街")
        {
            this.OpenFirmament();
            return;
        }

        if (argument is "辉煌" or "辉煌工具")
        {
            this.OpenBrilliant();
            return;
        }

        this.launcherWindow.Toggle();
    }

    private void OnFrameworkUpdate(IFramework framework)
    {
        this.controller.Tick();
    }

    public void Dispose()
    {
        CommandManager.RemoveHandler(CommandName);
        Framework.Update -= this.OnFrameworkUpdate;
        PluginInterface.UiBuilder.Draw -= this.windowSystem.Draw;
        PluginInterface.UiBuilder.OpenMainUi -= this.OpenMainWindow;
        PluginInterface.UiBuilder.OpenConfigUi -= this.OpenMainWindow;

        this.controller.Stop();
        WindowsNotification.Dispose();
        this.windowSystem.RemoveAllWindows();
    }
}
