using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using System;
using System.Linq;
using System.Numerics;

namespace LaLaCraft;

/// <summary>
/// vnavmesh 的公开 IPC 封装。
/// 只使用 PathfindAndMoveTo / Stop / 最近可行走点查询，不碰内部卡住处理。
/// </summary>
internal sealed class VnavmeshIpc
{
    private readonly IDalamudPluginInterface pluginInterface;
    private readonly ICallGateSubscriber<Vector3, bool, bool> pathfindAndMoveTo;
    private readonly ICallGateSubscriber<object> stop;
    private readonly ICallGateSubscriber<Vector3, float, float, Vector3?> nearestPoint;

    public VnavmeshIpc(IDalamudPluginInterface pluginInterface)
    {
        this.pluginInterface = pluginInterface;
        this.pathfindAndMoveTo =
            pluginInterface.GetIpcSubscriber<Vector3, bool, bool>(
                "vnavmesh.SimpleMove.PathfindAndMoveTo");
        this.stop = pluginInterface.GetIpcSubscriber<object>("vnavmesh.Path.Stop");
        this.nearestPoint =
            pluginInterface.GetIpcSubscriber<Vector3, float, float, Vector3?>(
                "vnavmesh.Query.Mesh.NearestPoint");
    }

    public bool IsAvailable =>
        this.pluginInterface.InstalledPlugins.Any(
            plugin => plugin.InternalName == "vnavmesh" && plugin.IsLoaded);

    public bool MoveTo(Vector3 destination)
    {
        if (!this.IsAvailable)
            return false;

        try
        {
            return this.pathfindAndMoveTo.InvokeFunc(destination, false);
        }
        catch
        {
            return false;
        }
    }

    public void Stop()
    {
        if (!this.IsAvailable)
            return;

        try
        {
            this.stop.InvokeAction();
        }
        catch
        {
            // vnavmesh 正在加载/卸载时忽略。
        }
    }

    public Vector3? FindNearestWalkablePoint(Vector3 point)
    {
        if (!this.IsAvailable)
            return null;

        try
        {
            return this.nearestPoint.InvokeFunc(point, 8f, 8f);
        }
        catch
        {
            return null;
        }
    }
}
