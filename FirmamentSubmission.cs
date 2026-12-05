using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Game.Inventory;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.Control;
using FFXIVClientStructs.FFXIV.Client.Game.Object;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Component.GUI;
using System;
using System.Linq;
using System.Numerics;

namespace LaLaCraft;

/// <summary>
/// 天穹街收藏品提交状态机。
/// 第一版只提交当前选中的一件产品。
/// </summary>
internal sealed unsafe class FirmamentSubmission
{
    private const uint FirmamentTerritoryId = 886;
    private const uint AppraiserNpcId1 = 1031690;
    private const uint AppraiserNpcId2 = 1031677;
    private const float InteractDistance = 15.0f;
    private const float CloseInteractDistance = 5.0f;
    private const int SupplyRowIndexOffset = 18;

    private static readonly GameInventoryType[] MainInventories =
    [
        GameInventoryType.Inventory1,
        GameInventoryType.Inventory2,
        GameInventoryType.Inventory3,
        GameInventoryType.Inventory4,
    ];

    private readonly IClientState clientState;
    private readonly IObjectTable objectTable;
    private readonly IGameGui gameGui;
    private readonly ITargetManager targetManager;
    private readonly IGameInventory gameInventory;
    private readonly VnavmeshIpc vnavmesh;
    private readonly NpcDialogTracker dialogTracker;
    private readonly IPluginLog log;

    private CraftProduct? product;
    private uint jobId;
    private IGameObject? npc;
    private Phase phase;
    private DateTime phaseStartedAt;
    private DateTime nextActionAt;
    private DateTime flowStartedAt;
    private bool vnavStarted;
    private int itemCountBefore;
    private bool cancelingLotteryCap;
    private int capCancelAttempts;
    private DateTime nextCapCancelAt;
    private int openAttempts;
    private DateTime nextOpenAttemptAt;

    public FirmamentSubmission(
        IClientState clientState,
        IObjectTable objectTable,
        IGameGui gameGui,
        ITargetManager targetManager,
        IGameInventory gameInventory,
        VnavmeshIpc vnavmesh,
        NpcDialogTracker dialogTracker,
        IPluginLog log)
    {
        this.clientState = clientState;
        this.objectTable = objectTable;
        this.gameGui = gameGui;
        this.targetManager = targetManager;
        this.gameInventory = gameInventory;
        this.vnavmesh = vnavmesh;
        this.dialogTracker = dialogTracker;
        this.log = log;
        this.Status = "空闲";
    }

    public bool IsRunning { get; private set; }

    public bool Succeeded { get; private set; }

    public bool NeedsLottery { get; private set; }

    public string Status { get; private set; }

    public void Start(CraftProduct product, uint jobId)
    {
        if (jobId is < 8 or > 15)
        {
            this.SetStatus("当前职业不是制作职业，无法提交");
            return;
        }

        this.product = product;
        this.jobId = jobId;
        this.npc = null;
        this.vnavStarted = false;
        this.Succeeded = false;
        this.NeedsLottery = false;
        this.cancelingLotteryCap = false;
        this.capCancelAttempts = 0;
        this.nextCapCancelAt = DateTime.MinValue;
        this.openAttempts = 0;
        this.nextOpenAttemptAt = DateTime.MinValue;
        this.IsRunning = true;
        this.flowStartedAt = DateTime.UtcNow;
        this.SetPhase(Phase.CheckTerritory, "检查天穹街地图", 0);
        this.log.Information($"LaLaCraft: 开始提交流程 {product.Name} (item={product.ItemId})");
    }

    /// <summary>
    /// 同一轮内后续提交：不找 NPC、不导航，直接使用仍打开的 HWDSupply。
    /// </summary>
    public void StartRepeat(CraftProduct product, uint jobId)
    {
        if (jobId is < 8 or > 15)
        {
            this.SetStatus("当前职业不是制作职业，无法提交");
            return;
        }

        if (this.GetAddon("HWDSupply") is null)
        {
            this.Succeeded = false;
            this.NeedsLottery = false;
            this.IsRunning = false;
            this.SetStatus("后续提交失败：HWDSupply 未打开");
            return;
        }

        this.product = product;
        this.jobId = jobId;
        this.npc = null;
        this.vnavStarted = false;
        this.Succeeded = false;
        this.NeedsLottery = false;
        this.cancelingLotteryCap = false;
        this.capCancelAttempts = 0;
        this.nextCapCancelAt = DateTime.MinValue;
        this.IsRunning = true;
        this.flowStartedAt = DateTime.UtcNow;
        this.SetPhase(Phase.SelectJob, "继续提交：直接使用已打开的提交界面", 50);
        this.log.Information($"LaLaCraft: 继续提交 {product.Name}（不重新找 NPC）");
    }

    public void SetStatus(string status)
    {
        this.Status = status;
    }

    public void CloseSupplyUi()
    {
        var supply = this.GetAddon("HWDSupply");
        if (supply is not null)
            supply->Close(true);

        var request = this.GetAddon("Request");
        if (request is not null)
            request->Close(true);
    }

    public bool IsSupplyUiOpen() =>
        this.dialogTracker.IsVisible("HWDSupply") || this.dialogTracker.IsVisible("Request");

    public bool IsConfirmationOpen() =>
        this.dialogTracker.IsYesNoVisible;

    public void Cancel()
    {
        if (!this.IsRunning)
            return;

        this.StopMovement();
        this.IsRunning = false;
        this.phase = Phase.Idle;
        this.Succeeded = false;
        this.NeedsLottery = false;
        this.cancelingLotteryCap = false;
        this.Status = "提交已取消";
    }

    public void Tick()
    {
        if (!this.IsRunning)
            return;

        if (DateTime.UtcNow - this.flowStartedAt > TimeSpan.FromSeconds(90))
        {
            this.Fail("提交流程总超时");
            return;
        }

        if (DateTime.UtcNow < this.nextActionAt)
            return;

        this.nextActionAt = DateTime.UtcNow.AddMilliseconds(100);

        switch (this.phase)
        {
            case Phase.CheckTerritory:
                this.DriveCheckTerritory();
                break;
            case Phase.FindNpc:
                this.DriveFindNpc();
                break;
            case Phase.MoveToNpc:
                this.DriveMoveToNpc();
                break;
            case Phase.MoveCloser:
                this.DriveMoveCloser();
                break;
            case Phase.Interact:
                this.DriveInteract();
                break;
            case Phase.WaitSupply:
                this.DriveWaitSupply();
                break;
            case Phase.SelectJob:
                this.DriveSelectJob();
                break;
            case Phase.SelectItem:
                this.DriveSelectItem();
                break;
            case Phase.ConfirmQuantity:
                this.DriveConfirmQuantity();
                break;
        }
    }

    private void DriveCheckTerritory()
    {
        if (this.clientState.TerritoryType != FirmamentTerritoryId)
        {
            this.Fail("当前不在天穹街（区域 886），请先进入天穹街");
            return;
        }

        if (this.objectTable.LocalPlayer is null)
        {
            this.Fail("角色未加载");
            return;
        }

        this.SetPhase(Phase.FindNpc, "正在寻找波特金", 200);
    }

    private void DriveFindNpc()
    {
        var player = this.objectTable.LocalPlayer;
        if (player is null)
        {
            this.Fail("角色未加载");
            return;
        }

        var found = this.objectTable
            .Where(o => o.IsTargetable &&
                        (o.BaseId == AppraiserNpcId1 || o.BaseId == AppraiserNpcId2))
            .OrderBy(o => Vector3.DistanceSquared(o.Position, player.Position))
            .FirstOrDefault();

        if (found is null)
        {
            if (this.PhaseTimedOut(15))
                this.Fail("未找到波特金");
            else
                this.nextActionAt = DateTime.UtcNow.AddMilliseconds(300);

            return;
        }

        this.npc = found;
        var distance = Vector3.Distance(this.npc.Position, player.Position);
        if (distance > InteractDistance)
        {
            this.vnavStarted = false;
            this.SetPhase(Phase.MoveToNpc, $"正在接近波特金（{distance:F1} 米）", 100);
            return;
        }

        this.SetPhase(Phase.Interact, "正在与波特金交互", 100);
    }

    private void DriveMoveToNpc()
    {
        var player = this.objectTable.LocalPlayer;
        if (player is null || this.npc is null || !this.npc.IsTargetable)
        {
            this.SetPhase(Phase.FindNpc, "重新寻找波特金", 300);
            return;
        }

        var distance = Vector3.Distance(this.npc.Position, player.Position);
        if (distance <= InteractDistance)
        {
            this.StopMovement();
            this.SetPhase(Phase.Interact, "已到达波特金", 100);
            return;
        }

        if (!this.vnavStarted)
        {
            if (!this.vnavmesh.MoveTo(this.npc.Position))
            {
                this.Fail("vnavmesh 无法导航到波特金");
                return;
            }

            this.vnavStarted = true;
        }

        this.Status = $"正在接近波特金（{distance:F1} 米）";
        if (this.PhaseTimedOut(30))
        {
            this.Fail("接近波特金超时");
            return;
        }

        this.nextActionAt = DateTime.UtcNow.AddMilliseconds(500);
    }

    private void DriveMoveCloser()
    {
        var player = this.objectTable.LocalPlayer;
        if (player is null || this.npc is null || !this.npc.IsTargetable)
        {
            this.SetPhase(Phase.FindNpc, "重新寻找波特金", 300);
            return;
        }

        var distance = Vector3.Distance(this.npc.Position, player.Position);
        if (distance <= CloseInteractDistance)
        {
            this.StopMovement();
            this.SetPhase(Phase.Interact, "已靠近波特金，重新交互", 100);
            return;
        }

        if (!this.vnavStarted)
        {
            if (!this.vnavmesh.MoveTo(this.npc.Position))
            {
                this.Fail("vnavmesh 无法靠近波特金");
                return;
            }

            this.vnavStarted = true;
        }

        this.Status = $"HWDSupply 未打开，正在靠近波特金（{distance:F1} 米）";
        if (this.PhaseTimedOut(15))
            this.Fail("靠近波特金后仍未能打开 HWDSupply");
        else
            this.nextActionAt = DateTime.UtcNow.AddMilliseconds(300);
    }

    private void DriveInteract()
    {
        if (this.npc is null || !this.npc.IsTargetable)
        {
            this.SetPhase(Phase.FindNpc, "重新寻找波特金", 300);
            return;
        }

        this.targetManager.Target = this.npc;
        TargetSystem.Instance()->InteractWithObject((GameObject*)this.npc.Address, false);
        this.nextOpenAttemptAt = DateTime.UtcNow.AddMilliseconds(1500);
        this.SetPhase(Phase.WaitSupply, "等待 HWDSupply 提交界面", 600);
    }

    private void DriveWaitSupply()
    {
        if (this.GetAddon("HWDSupply") is not null)
        {
            this.SetPhase(Phase.SelectJob, "已打开提交界面", 500);
            return;
        }

        var talk = this.GetAddon("Talk");
        if (talk is not null)
        {
            FireCallback(talk, 0);
            this.nextActionAt = DateTime.UtcNow.AddMilliseconds(700);
            return;
        }

        var now = DateTime.UtcNow;
        if (this.openAttempts >= 2 && this.npc is not null && this.npc.IsTargetable)
        {
            this.vnavStarted = false;
            this.SetPhase(Phase.MoveCloser, "HWDSupply 未打开，靠近波特金后重试", 100);
            return;
        }

        if (this.npc is not null && this.npc.IsTargetable &&
            now >= this.nextOpenAttemptAt)
        {
            this.openAttempts++;
            this.targetManager.Target = this.npc;
            TargetSystem.Instance()->InteractWithObject((GameObject*)this.npc.Address, false);
            this.nextOpenAttemptAt = now.AddMilliseconds(2000);
            this.Status = $"重新与波特金交互（第 {this.openAttempts} 次）";
            this.nextActionAt = now.AddMilliseconds(300);
            return;
        }

        if (this.PhaseTimedOut(15))
            this.Fail("未能打开 HWDSupply 提交界面");
        else
            this.nextActionAt = DateTime.UtcNow.AddMilliseconds(300);
    }

    private void DriveSelectJob()
    {
        var addon = this.GetAddon("HWDSupply");
        if (addon is null)
        {
            this.Fail("HWDSupply 提交界面意外关闭");
            return;
        }

        FireCallback(addon, 0, (int)this.jobId - 8);
        this.SetPhase(Phase.SelectItem, $"已选择职业 {this.jobId}", 250);
    }

    private void DriveSelectItem()
    {
        var addon = this.GetAddon("HWDSupply");
        if (addon is null)
        {
            this.Fail("HWDSupply 提交界面意外关闭");
            return;
        }

        if (this.product is null)
        {
            this.Fail("当前没有选中产品");
            return;
        }

        var row = FindSupplyRow(addon, this.product.ItemId);
        if (row < 0)
        {
            if (this.PhaseTimedOut(10))
                this.Fail($"提交列表中未找到 {this.product.Name}，请确认收藏价值/解锁状态");
            else
                this.nextActionAt = DateTime.UtcNow.AddMilliseconds(500);

            return;
        }

        this.itemCountBefore = this.CountItem(this.product.ItemId);
        FireCallback(addon, 1, row);

        // Request / 放入收藏品 / SelectYesno 由其他插件处理；
        // 这里直接进入数量确认阶段，只观察背包数量变化。
        this.SetPhase(
            Phase.ConfirmQuantity,
            $"已选择 {this.product.Name}，等待其他插件确认数量",
            150);
    }

    private void DriveConfirmQuantity()
    {
        if (this.DriveLotteryCapPrompt())
            return;

        if (this.product is null)
        {
            this.Fail("当前没有选中产品");
            return;
        }

        var current = this.CountItem(this.product.ItemId);
        if (current < this.itemCountBefore)
        {
            this.Finish($"已提交 1 个 {this.product.Name}（剩余 {current}）");
            return;
        }

        if (this.PhaseTimedOut(20))
        {
            this.Fail("等待其他插件确认数量超时");
            return;
        }

        this.nextActionAt = DateTime.UtcNow.AddMilliseconds(100);
    }

    private bool DriveLotteryCapPrompt()
    {
        var isCapPrompt =
            this.dialogTracker.IsYesNoVisible &&
            this.dialogTracker.YesNoKind == "好运票上限";

        if (!isCapPrompt)
        {
            if (!this.cancelingLotteryCap)
                return false;

            this.cancelingLotteryCap = false;
            this.NeedsLottery = true;
            this.Succeeded = false;
            this.IsRunning = false;
            this.phase = Phase.Done;
            this.Status = "好运票上限确认框已关闭，转入抽奖";
            this.log.Information("LaLaCraft: 好运票上限确认框已关闭，转入抽奖");
            return true;
        }

        this.cancelingLotteryCap = true;
        var now = DateTime.UtcNow;
        if (now >= this.nextCapCancelAt)
        {
            this.capCancelAttempts++;
            this.dialogTracker.SelectYesNo(false);
            this.nextCapCancelAt = now.AddMilliseconds(700);
            this.Status = $"正在取消好运票上限提示（第 {this.capCancelAttempts} 次）";
        }

        this.nextActionAt = now.AddMilliseconds(200);
        if (this.capCancelAttempts >= 20)
            this.Fail("取消好运票上限确认框失败");
        else if (this.PhaseTimedOut(20))
            this.Fail("等待好运票上限确认框消失超时");

        return true;
    }

    private void SetPhase(Phase phase, string status, int delayMs)
    {
        this.phase = phase;
        this.phaseStartedAt = DateTime.UtcNow;
        this.Status = status;
        this.nextActionAt = DateTime.UtcNow.AddMilliseconds(delayMs);
    }

    private bool PhaseTimedOut(int seconds) =>
        DateTime.UtcNow - this.phaseStartedAt > TimeSpan.FromSeconds(seconds);

    private void Finish(string status)
    {
        this.StopMovement();
        this.IsRunning = false;
        this.phase = Phase.Done;
        this.Succeeded = true;
        this.Status = status;
        this.log.Information($"LaLaCraft: {status}");
    }

    private void Fail(string status)
    {
        this.StopMovement();
        this.IsRunning = false;
        this.phase = Phase.Failed;
        this.Succeeded = false;
        this.Status = status;
        this.log.Warning($"LaLaCraft: 提交失败：{status}");
    }

    private void StopMovement()
    {
        if (this.vnavStarted)
        {
            this.vnavmesh.Stop();
            this.vnavStarted = false;
        }
    }

    private unsafe AtkUnitBase* GetAddon(string name)
    {
        var addon = this.gameGui.GetAddonByName<AtkUnitBase>(name);
        return addon is not null && addon->IsVisible ? addon : null;
    }

    private int CountItem(uint itemId)
    {
        var count = 0;
        foreach (var type in MainInventories)
        {
            var items = this.gameInventory.GetInventoryItems(type);
            foreach (ref readonly var item in items)
            {
                if (!item.IsEmpty && item.BaseItemId == itemId)
                    count += item.Quantity;
            }
        }

        return count;
    }

    private static unsafe int FindSupplyRow(AtkUnitBase* addon, uint itemId)
    {
        var target = itemId + 500000;
        for (var i = 0; i + SupplyRowIndexOffset < addon->AtkValuesCount; i++)
        {
            ref var value = ref addon->AtkValues[i];
            if (value.Type != AtkValueType.UInt || value.UInt != target)
                continue;

            ref var index = ref addon->AtkValues[i + SupplyRowIndexOffset];
            return index.Type == AtkValueType.UInt ? (int)index.UInt : -1;
        }

        return -1;
    }

    private static unsafe void FireCallback(AtkUnitBase* addon, params int[] args)
    {
        var values = stackalloc AtkValue[args.Length];
        for (var i = 0; i < args.Length; i++)
        {
            values[i].Type = AtkValueType.Int;
            values[i].Int = args[i];
        }

        addon->FireCallback((uint)args.Length, values, true);
    }

    private static unsafe bool ClickButton(AtkUnitBase* addon, AtkComponentButton* button)
    {
        if (addon == null || button == null)
            return false;

        var node = button->AtkComponentBase.OwnerNode;
        if (node == null)
            return false;

        var registered = node->AtkResNode.AtkEventManager.Event;
        if (registered == null)
            return false;

        var evt = default(AtkEvent);
        evt.Target = (AtkEventTarget*)node;
        evt.Listener = (AtkEventListener*)addon;
        var eventData = default(AtkEventData);
        addon->ReceiveEvent(registered->State.EventType, (int)registered->Param, &evt, &eventData);
        return true;
    }

    private enum Phase
    {
        Idle,
        CheckTerritory,
        FindNpc,
        MoveToNpc,
        MoveCloser,
        Interact,
        WaitSupply,
        SelectJob,
        SelectItem,
        ConfirmQuantity,
        Done,
        Failed,
    }
}
