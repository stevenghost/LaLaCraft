using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using System;
using System.Linq;

namespace LaLaCraft;

/// <summary>
/// Artisan 的公开 IPC 封装。
/// 只依赖 Dalamud 自带的 ICallGateSubscriber，不引入 ECommons。
/// </summary>
internal sealed class ArtisanIpc
{
    private readonly IDalamudPluginInterface pluginInterface;
    private readonly ICallGateSubscriber<bool> isBusy;
    private readonly ICallGateSubscriber<bool> isListRunning;
    private readonly ICallGateSubscriber<bool> getStopRequest;
    private readonly ICallGateSubscriber<bool, object> setStopRequest;
    private readonly ICallGateSubscriber<ushort, int, object> craftItem;

    public ArtisanIpc(IDalamudPluginInterface pluginInterface)
    {
        this.pluginInterface = pluginInterface;

        this.isBusy = pluginInterface.GetIpcSubscriber<bool>("Artisan.IsBusy");
        this.isListRunning = pluginInterface.GetIpcSubscriber<bool>("Artisan.IsListRunning");
        this.getStopRequest = pluginInterface.GetIpcSubscriber<bool>("Artisan.GetStopRequest");
        this.setStopRequest = pluginInterface.GetIpcSubscriber<bool, object>("Artisan.SetStopRequest");
        this.craftItem = pluginInterface.GetIpcSubscriber<ushort, int, object>("Artisan.CraftItem");
    }

    public bool IsAvailable =>
        this.pluginInterface.InstalledPlugins.Any(
            plugin => plugin.InternalName == "Artisan" && plugin.IsLoaded);

    public bool IsBusy()
    {
        if (!this.IsAvailable)
            return false;

        try
        {
            return this.isBusy.InvokeFunc();
        }
        catch
        {
            // Artisan 正在加载/卸载时 IPC 可能暂时不可用。
            return false;
        }
    }

    public bool IsListRunning()
    {
        if (!this.IsAvailable)
            return false;

        try
        {
            return this.isListRunning.InvokeFunc();
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 注意：Artisan 的参数是配方 ID（Recipe.RowId），不是物品 ID。
    /// </summary>
    public void Craft(ushort recipeId, int amount)
    {
        if (!this.IsAvailable)
            throw new InvalidOperationException("Artisan 未安装或未启用。");

        this.craftItem.InvokeAction(recipeId, amount);
    }

    public bool IsStopRequested()
    {
        if (!this.IsAvailable)
            return false;

        try
        {
            return this.getStopRequest.InvokeFunc();
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 只供主流程在“已制作 5 个”或用户停止主流程时使用。
    /// 普通“停止”按钮不会调用。
    /// </summary>
    public void SetStopRequest(bool value)
    {
        if (!this.IsAvailable)
            return;

        try
        {
            this.setStopRequest.InvokeAction(value);
        }
        catch
        {
            // Artisan 正在卸载时忽略。
        }
    }
}
