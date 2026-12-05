using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game.Control;
using FFXIVClientStructs.FFXIV.Client.Game.Object;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Component.GUI;
using System;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace LaLaCraft;

/// <summary>
/// 库啵好运道单次抽奖测试。
/// 一次只抽一张，抽完关闭 HWDLottery。
/// </summary>
internal sealed unsafe class FirmamentLottery
{
    private const uint FirmamentTerritoryId = 886;
    private const uint LotteryNpcId = 1031692;
    private const int RightLotteryEventParam = 22;
    private const float InteractDistance = 15.0f;
    private const float CloseInteractDistance = 5.0f;

    private static readonly Regex CountPattern = new(
        @"(\d+)\s*/\s*(\d+)",
        RegexOptions.Compiled);

    private readonly IClientState clientState;
    private readonly IObjectTable objectTable;
    private readonly IGameGui gameGui;
    private readonly ITargetManager targetManager;
    private readonly VnavmeshIpc vnavmesh;
    private readonly NpcDialogTracker dialogTracker;
    private readonly IPluginLog log;

    private IGameObject? npc;
    private Phase phase;
    private DateTime phaseStartedAt;
    private DateTime nextActionAt;
    private DateTime flowStartedAt;
    private bool vnavStarted;
    private bool ticketCounted;
    private bool countLocked;
    private int remainingDraws = -1;
    private DateTime nextYesNoClickAt;
    private int openAttempts;
    private DateTime nextOpenAttemptAt;

    public FirmamentLottery(
        IClientState clientState,
        IObjectTable objectTable,
        IGameGui gameGui,
        ITargetManager targetManager,
        VnavmeshIpc vnavmesh,
        NpcDialogTracker dialogTracker,
        IPluginLog log)
    {
        this.clientState = clientState;
        this.objectTable = objectTable;
        this.gameGui = gameGui;
        this.targetManager = targetManager;
        this.vnavmesh = vnavmesh;
        this.dialogTracker = dialogTracker;
        this.log = log;
        this.Status = "空闲";
    }

    public bool IsRunning { get; private set; }

    public bool Succeeded { get; private set; }

    public string Status { get; private set; }

    public int RemainingDraws => this.remainingDraws;

    public void StartWithKnownDrawCount(int count)
    {
        this.Start();
        this.remainingDraws = Math.Clamp(count, 0, 10);
        this.countLocked = true;
    }

    public string RemainingDrawsText =>
        this.remainingDraws is >= 0 and <= 10
            ? this.remainingDraws.ToString()
            : "未识别";

    public void Start()
    {
        this.npc = null;
        this.vnavStarted = false;
        this.ticketCounted = false;
        this.countLocked = false;
        this.nextYesNoClickAt = DateTime.MinValue;
        this.openAttempts = 0;
        this.nextOpenAttemptAt = DateTime.MinValue;
        this.Succeeded = false;
        this.RefreshDrawCount();
        this.IsRunning = true;
        this.flowStartedAt = DateTime.UtcNow;
        this.SetPhase(Phase.CheckTerritory, "检查天穹街地图", 0);
        this.log.Information("LaLaCraft: 开始库啵好运道单次测试");
    }

    /// <summary>
    /// 由 Framework.Update 调用；HWDSupply 或 HWDLottery 可见时实时更新票数。
    /// </summary>
    public void RefreshDrawCount()
    {
        if (this.countLocked)
            return;

        // 抽奖次数以收藏品提交界面 HWDSupply 为准。
        var supply = this.GetAddon("HWDSupply");
        if (supply is null)
            return;

        var supplyCount = ReadSupplyCount(supply);
        if (supplyCount is >= 0 and <= 10)
            this.remainingDraws = supplyCount;
    }

    public void Cancel()
    {
        if (!this.IsRunning)
            return;

        this.StopMovement();
        this.IsRunning = false;
        this.phase = Phase.Idle;
        this.Succeeded = false;
        this.countLocked = false;
        this.Status = "抽奖已取消";
    }

    public void Tick()
    {
        if (!this.IsRunning)
            return;

        if (DateTime.UtcNow - this.flowStartedAt > TimeSpan.FromSeconds(180))
        {
            this.Fail("抽奖流程总超时");
            return;
        }

        if (DateTime.UtcNow < this.nextActionAt)
            return;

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
            case Phase.WaitLottery:
                this.DriveWaitLottery();
                break;
            case Phase.Scratch:
                this.DriveScratch();
                break;
            case Phase.CloseResult:
                this.DriveCloseResult();
                break;
            case Phase.NextTicket:
                this.DriveNextTicket();
                break;
            case Phase.CloseUi:
                this.DriveCloseUi();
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

        this.SetPhase(Phase.FindNpc, "正在寻找库啵好运道 NPC", 200);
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
            .Where(o => o.IsTargetable && o.BaseId == LotteryNpcId)
            .OrderBy(o => Vector3.DistanceSquared(o.Position, player.Position))
            .FirstOrDefault();

        if (found is null)
        {
            if (this.PhaseTimedOut(15))
                this.Fail("未找到库啵好运道 NPC");
            else
                this.nextActionAt = DateTime.UtcNow.AddMilliseconds(300);

            return;
        }

        this.npc = found;
        var distance = Vector3.Distance(found.Position, player.Position);
        if (distance > InteractDistance)
        {
            this.vnavStarted = false;
            this.SetPhase(Phase.MoveToNpc, $"正在接近库啵好运道 NPC（{distance:F1} 米）", 100);
            return;
        }

        this.SetPhase(Phase.Interact, "正在与库啵好运道 NPC 交互", 100);
    }

    private void DriveMoveToNpc()
    {
        var player = this.objectTable.LocalPlayer;
        if (player is null || this.npc is null || !this.npc.IsTargetable)
        {
            this.SetPhase(Phase.FindNpc, "重新寻找库啵好运道 NPC", 300);
            return;
        }

        var distance = Vector3.Distance(this.npc.Position, player.Position);
        if (distance <= InteractDistance)
        {
            this.StopMovement();
            this.SetPhase(Phase.Interact, "已到达库啵好运道 NPC", 100);
            return;
        }

        if (!this.vnavStarted)
        {
            if (!this.vnavmesh.MoveTo(this.npc.Position))
            {
                this.Fail("vnavmesh 无法导航到库啵好运道 NPC");
                return;
            }

            this.vnavStarted = true;
        }

        this.Status = $"正在接近库啵好运道 NPC（{distance:F1} 米）";
        if (this.PhaseTimedOut(30))
        {
            this.Fail("接近库啵好运道 NPC 超时");
            return;
        }

        this.nextActionAt = DateTime.UtcNow.AddMilliseconds(500);
    }

    private void DriveMoveCloser()
    {
        var player = this.objectTable.LocalPlayer;
        if (player is null || this.npc is null || !this.npc.IsTargetable)
        {
            this.SetPhase(Phase.FindNpc, "重新寻找库啵好运道 NPC", 300);
            return;
        }

        var distance = Vector3.Distance(this.npc.Position, player.Position);
        if (distance <= CloseInteractDistance)
        {
            this.StopMovement();
            this.SetPhase(Phase.Interact, "已靠近库啵好运道，重新交互", 100);
            return;
        }

        if (!this.vnavStarted)
        {
            if (!this.vnavmesh.MoveTo(this.npc.Position))
            {
                this.Fail("vnavmesh 无法靠近库啵好运道");
                return;
            }

            this.vnavStarted = true;
        }

        this.Status = $"HWDLottery 未打开，正在靠近 NPC（{distance:F1} 米）";
        if (this.PhaseTimedOut(15))
            this.Fail("靠近库啵好运道后仍未能打开抽奖界面");
        else
            this.nextActionAt = DateTime.UtcNow.AddMilliseconds(300);
    }

    private void DriveInteract()
    {
        if (this.npc is null || !this.npc.IsTargetable)
        {
            this.SetPhase(Phase.FindNpc, "重新寻找库啵好运道 NPC", 300);
            return;
        }

        this.targetManager.Target = this.npc;
        TargetSystem.Instance()->InteractWithObject((GameObject*)this.npc.Address, false);
        this.nextOpenAttemptAt = DateTime.UtcNow.AddMilliseconds(1500);
        this.SetPhase(Phase.WaitLottery, "等待 HWDLottery", 600);
    }

    private void DriveWaitLottery()
    {
        var addon = this.GetLotteryAddon();
        if (addon is not null)
        {
            if (!addon->AtkUnitBase.IsReady)
            {
                this.Status = "等待库啵好运道界面初始化";
                return;
            }

            this.RefreshDrawCount();

            if (this.remainingDraws == 0)
            {
                this.SetPhase(Phase.CloseUi, "抽奖次数已用完", 300);
                return;
            }

            this.SetPhase(
                Phase.Scratch,
                $"准备刮开右侧三个格子（剩余 {this.RemainingDrawsText}）",
                800);
            return;
        }

        if (this.TryConfirmSelectYesNo())
            return;

        var talk = this.GetAddon("Talk");
        if (talk is not null)
        {
            FireCallback(talk, 0);
            this.nextActionAt = DateTime.UtcNow.AddMilliseconds(600);
            return;
        }

        var now = DateTime.UtcNow;
        if (this.openAttempts >= 2 && this.npc is not null && this.npc.IsTargetable)
        {
            this.vnavStarted = false;
            this.SetPhase(Phase.MoveCloser, "HWDLottery 未打开，靠近 NPC 后重试", 100);
            return;
        }

        if (this.npc is not null && this.npc.IsTargetable &&
            now >= this.nextOpenAttemptAt)
        {
            this.openAttempts++;
            this.targetManager.Target = this.npc;
            TargetSystem.Instance()->InteractWithObject((GameObject*)this.npc.Address, false);
            this.nextOpenAttemptAt = now.AddMilliseconds(2000);
            this.Status = $"重新与库啵好运道交互（第 {this.openAttempts} 次）";
            this.nextActionAt = now.AddMilliseconds(300);
            return;
        }

        if (this.PhaseTimedOut(15))
            this.Fail("未能打开 HWDLottery 抽奖界面");
        else
            this.nextActionAt = DateTime.UtcNow.AddMilliseconds(300);
    }

    private bool TryConfirmSelectYesNo()
    {
        if (!this.dialogTracker.IsYesNoVisible)
            return false;

        // 上限确认框只能取消并转入抽奖，不能被抽奖流程点“是”。
        if (this.dialogTracker.YesNoKind == "好运票上限")
            return false;

        var now = DateTime.UtcNow;
        if (now < this.nextYesNoClickAt)
            return true;

        this.dialogTracker.SelectYesNo(true);
        this.nextYesNoClickAt = now.AddMilliseconds(700);
        this.Status = "已点击抽奖确认“是”";
        this.nextActionAt = now.AddMilliseconds(700);
        return true;
    }

    private void DriveScratch()
    {
        if (this.TryConfirmSelectYesNo())
            return;

        var addon = this.GetLotteryAddon();
        if (addon is null)
        {
            if (this.ticketCounted)
            {
                this.SetPhase(
                    this.remainingDraws > 0 ? Phase.NextTicket : Phase.CloseUi,
                    this.remainingDraws > 0 ? "准备下一张抽奖" : "抽奖次数已用完",
                    300);
                return;
            }

            if (this.PhaseTimedOut(10))
                this.Fail("抽奖界面在刮奖前关闭");
            else
                this.nextActionAt = DateTime.UtcNow.AddMilliseconds(300);

            return;
        }

        if (!addon->AtkUnitBase.IsReady)
        {
            this.Status = "等待库啵好运道界面准备完成";
            return;
        }

        if (!this.ticketCounted)
        {
            this.ticketCounted = true;
            this.countLocked = true;
            if (this.remainingDraws > 0)
                this.remainingDraws--;
        }

        this.RefreshDrawCount();

        if (addon->Stage >= 3)
        {
            this.SetPhase(Phase.CloseResult, "已揭晓，准备关闭结果", 500);
            return;
        }

        if (addon->Stage >= 2)
        {
            this.Status = "库啵好运道揭晓中";
            return;
        }

        if (DateTime.UtcNow >= this.nextActionAt)
        {
            var evt = new AtkEvent { Param = RightLotteryEventParam };
            var eventData = default(AtkEventData);
            addon->AtkUnitBase.ReceiveEvent(
                AtkEventType.ButtonClick,
                RightLotteryEventParam,
                &evt,
                &eventData);

            this.nextActionAt = DateTime.UtcNow.AddMilliseconds(1500);
            this.Status = "已触发右侧三格按钮，等待揭晓";
        }

        if (this.PhaseTimedOut(30))
            this.Fail("等待库啵好运道揭晓超时");
    }

    private void DriveCloseResult()
    {
        if (this.TryConfirmSelectYesNo())
            return;

        var addon = this.GetLotteryAddon();
        if (addon is null)
        {
            this.SetPostResultPhase("结果已关闭");
            return;
        }

        if (addon->Stage < 3)
        {
            this.SetPostResultPhase("结果已结束");
            return;
        }

        if (addon->CloseButton is not null && addon->CloseButton->IsEnabled)
        {
            ClickButton((AtkUnitBase*)addon, addon->CloseButton);
            this.SetPostResultPhase("已关闭抽奖结果");
            return;
        }

        if (this.PhaseTimedOut(10))
            this.Fail("点击库啵好运道关闭按钮超时");
        else
            this.nextActionAt = DateTime.UtcNow.AddMilliseconds(300);
    }

    private void SetPostResultPhase(string status)
    {
        if (this.remainingDraws > 0)
        {
            this.SetPhase(
                Phase.NextTicket,
                $"{status}，剩余 {this.RemainingDrawsText} 张",
                500);
            return;
        }

        this.SetPhase(Phase.CloseUi, $"{status}，抽奖次数已用完", 300);
    }

    private void DriveNextTicket()
    {
        if (this.TryConfirmSelectYesNo())
            return;

        var addon = this.GetLotteryAddon();
        if (addon is null)
        {
            if (this.remainingDraws > 0)
            {
                this.ticketCounted = false;
                this.SetPhase(Phase.FindNpc, "抽奖界面已关闭，重新打开下一张", 500);
            }
            else
            {
                this.SetPhase(Phase.CloseUi, "抽奖次数已用完", 300);
            }

            return;
        }

        if (!addon->AtkUnitBase.IsReady)
        {
            this.Status = "等待下一张库啵好运道界面";
            return;
        }

        if (addon->Stage >= 3)
        {
            this.SetPhase(Phase.CloseResult, "等待关闭上一张结果", 300);
            return;
        }

        if (addon->Stage >= 2)
        {
            this.Status = "等待下一张结果揭晓";
            return;
        }

        this.ticketCounted = false;
        this.SetPhase(
            Phase.Scratch,
            $"准备刮开下一张（剩余 {this.RemainingDrawsText}）",
            700);
    }

    private void DriveCloseUi()
    {
        var addon = this.GetLotteryAddon();
        if (addon is null)
        {
            this.Finish("抽奖流程已结束，抽奖界面已关闭");
            return;
        }

        addon->AtkUnitBase.Close(true);
        this.Finish("抽奖流程已结束，抽奖界面已关闭");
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
        this.countLocked = false;
        this.Succeeded = true;
        this.Status = status;
        this.log.Information($"LaLaCraft: {status}，剩余抽奖次数 {this.RemainingDrawsText}");
    }

    private void Fail(string status)
    {
        this.StopMovement();
        this.IsRunning = false;
        this.phase = Phase.Failed;
        this.countLocked = false;
        this.Succeeded = false;
        this.Status = status;
        this.log.Warning($"LaLaCraft: 抽奖失败：{status}");
    }

    private void StopMovement()
    {
        if (this.vnavStarted)
        {
            this.vnavmesh.Stop();
            this.vnavStarted = false;
        }
    }

    private unsafe AddonHWDLottery* GetLotteryAddon()
    {
        var addon = this.gameGui.GetAddonByName<AtkUnitBase>("HWDLottery");
        return addon is not null && addon->IsVisible ? (AddonHWDLottery*)addon : null;
    }

    private unsafe AtkUnitBase* GetAddon(string name)
    {
        var addon = this.gameGui.GetAddonByName<AtkUnitBase>(name);
        return addon is not null && addon->IsVisible ? addon : null;
    }

    private static unsafe int ReadSupplyCount(AtkUnitBase* addon)
    {
        var nodeCount = ReadSupplyCountFromNodes(addon);
        if (nodeCount >= 0)
            return nodeCount;

        return ReadSupplyCountFromValues(addon);
    }

    private static unsafe int ReadSupplyCountFromNodes(AtkUnitBase* addon)
    {
        var uld = &addon->UldManager;
        if (uld->NodeList == null)
            return -1;

        for (var i = 0; i < uld->NodeListCount; i++)
        {
            var node = uld->NodeList[i];
            if (node == null || node->Type != NodeType.Text)
                continue;

            var textNode = node->GetAsAtkTextNode();
            if (textNode == null)
                continue;

            if (TryParseSupplyCount(textNode->NodeText.ToString(), out var count))
                return count;
        }

        return -1;
    }

    private static unsafe int ReadSupplyCountFromValues(AtkUnitBase* addon)
    {
        for (var i = 0; i < addon->AtkValuesCount; i++)
        {
            ref var value = ref addon->AtkValues[i];
            if (value.Type != AtkValueType.String || value.String.Value == null)
                continue;

            var text = Marshal.PtrToStringUTF8((nint)value.String.Value);
            if (string.IsNullOrWhiteSpace(text))
                continue;

            if (TryParseSupplyCount(text, out var count))
                return count;
        }

        return -1;
    }

    private static bool TryParseSupplyCount(string text, out int count)
    {
        count = -1;

        var normalized = text.Replace('\r', ' ').Replace('\n', ' ').Trim();
        var isLotteryText =
            normalized.Contains("好运") ||
            normalized.Contains("抽奖") ||
            normalized.Contains("库啵");

        var match = CountPattern.Match(normalized);
        if (!match.Success ||
            !int.TryParse(match.Groups[1].Value, out var parsedCount) ||
            !int.TryParse(match.Groups[2].Value, out var limit))
        {
            return false;
        }

        // 好运票上限固定为 10；10000/1000 之类的振兴票必须拒绝。
        if (limit != 10 || parsedCount is < 0 or > 10)
            return false;

        if (isLotteryText || normalized == $"{parsedCount}/10")
        {
            count = parsedCount;
            return true;
        }

        return false;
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
        WaitLottery,
        Scratch,
        CloseResult,
        NextTicket,
        CloseUi,
        Done,
        Failed,
    }
}
