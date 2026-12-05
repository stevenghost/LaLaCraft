using Dalamud.Game.ClientState.Conditions;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Component.GUI;
using System;

namespace LaLaCraft;

/// <summary>
/// 自身修理测试：打开修理窗口，选择全部装备并确认。
/// 不参与主流程自动触发。
/// </summary>
internal sealed unsafe class FirmamentRepair
{
    private readonly ICondition condition;
    private readonly IGameGui gameGui;
    private readonly NpcDialogTracker dialogTracker;
    private readonly IPluginLog log;

    private Phase phase;
    private DateTime phaseStartedAt;
    private DateTime nextActionAt;
    private DateTime flowStartedAt;
    private bool repairAllSent;
    private int confirmAttempts;
    private DateTime nextConfirmAt;

    public FirmamentRepair(
        ICondition condition,
        IGameGui gameGui,
        NpcDialogTracker dialogTracker,
        IPluginLog log)
    {
        this.condition = condition;
        this.gameGui = gameGui;
        this.dialogTracker = dialogTracker;
        this.log = log;
        this.Status = "空闲";
    }

    public bool IsRunning { get; private set; }

    public bool Succeeded { get; private set; }

    public string Status { get; private set; }

    public void Start()
    {
        this.repairAllSent = false;
        this.confirmAttempts = 0;
        this.nextConfirmAt = DateTime.MinValue;
        this.Succeeded = false;
        this.IsRunning = true;
        this.flowStartedAt = DateTime.UtcNow;
        this.SetPhase(Phase.Dismount, "准备自身修理", 0);
        this.log.Information("LaLaCraft: 开始自身修理测试");
    }

    public void Cancel()
    {
        if (!this.IsRunning)
            return;

        this.IsRunning = false;
        this.phase = Phase.Idle;
        this.Succeeded = false;
        this.Status = "修理已取消";
    }

    public void Tick()
    {
        if (!this.IsRunning)
            return;

        if (DateTime.UtcNow - this.flowStartedAt > TimeSpan.FromSeconds(30))
        {
            this.Fail("修理流程总超时");
            return;
        }

        if (DateTime.UtcNow < this.nextActionAt)
            return;

        switch (this.phase)
        {
            case Phase.Dismount:
                this.DriveDismount();
                break;
            case Phase.OpenRepair:
                this.DriveOpenRepair();
                break;
            case Phase.RequestRepair:
                this.DriveRequestRepair();
                break;
            case Phase.Confirm:
                this.DriveConfirm();
                break;
            case Phase.Finish:
                this.DriveFinish();
                break;
        }
    }

    private void DriveDismount()
    {
        if (this.IsMounted())
        {
            if (DateTime.UtcNow >= this.nextActionAt)
            {
                ActionManager.Instance()->UseAction(ActionType.GeneralAction, 9);
                this.nextActionAt = DateTime.UtcNow.AddMilliseconds(1000);
            }

            if (this.PhaseTimedOut(10))
                this.Fail("卸下坐骑超时");
            return;
        }

        this.SetPhase(Phase.OpenRepair, "正在打开修理窗口", 300);
    }

    private void DriveOpenRepair()
    {
        var repair = this.GetAddon("Repair");
        if (repair is not null && repair->IsReady)
        {
            this.SetPhase(Phase.RequestRepair, "修理窗口已打开", 300);
            return;
        }

        ActionManager.Instance()->UseAction(ActionType.GeneralAction, 6);
        if (this.PhaseTimedOut(10))
            this.Fail("未能打开修理窗口");
        else
            this.nextActionAt = DateTime.UtcNow.AddMilliseconds(1000);
    }

    private void DriveRequestRepair()
    {
        var repair = this.GetAddon("Repair");
        if (repair is null)
        {
            this.Fail("修理窗口意外关闭");
            return;
        }

        if (!this.repairAllSent)
        {
            this.repairAllSent = true;
            // Repair Addon 的 0 号回调只修理当前身上装备，1 号会修全部装备。
            FireCallback(repair, 0);
            this.nextActionAt = DateTime.UtcNow.AddMilliseconds(500);
            this.Status = "已请求修理身上装备";
            return;
        }

        var yesNo = this.dialogTracker.IsYesNoVisible;
        if (yesNo)
        {
            this.SetPhase(Phase.Confirm, "等待确认修理", 300);
            return;
        }

        if (this.PhaseTimedOut(10))
            this.Fail("未出现修理确认窗口");
        else
            this.nextActionAt = DateTime.UtcNow.AddMilliseconds(500);
    }

    private void DriveConfirm()
    {
        var yesNo = this.dialogTracker.IsYesNoVisible;
        if (yesNo)
        {
            if (this.dialogTracker.YesNoKind != "修理确认")
            {
                this.Status = $"等待修理确认框（当前：{this.dialogTracker.YesNoKind}）";
                this.nextActionAt = DateTime.UtcNow.AddMilliseconds(200);
                return;
            }

            var now = DateTime.UtcNow;
            if (now >= this.nextConfirmAt)
            {
                this.confirmAttempts++;
                this.dialogTracker.SelectYesNo(true);
                this.nextConfirmAt = now.AddMilliseconds(700);
                this.Status = $"已发送修理确认（第 {this.confirmAttempts} 次）";
            }

            this.nextActionAt = now.AddMilliseconds(200);
            if (this.confirmAttempts >= 10)
                this.Fail("修理确认连续 10 次未消失");
            else if (this.PhaseTimedOut(15))
                this.Fail("确认修理超时");

            return;
        }

        this.SetPhase(Phase.Finish, "修理确认框已消失，等待完成", 500);
    }

    private void DriveFinish()
    {
        CloseAddon(this.GetAddon("Repair"));
        CloseAddon(this.GetAddon("SelectYesno"));

        this.IsRunning = false;
        this.phase = Phase.Done;
        this.Succeeded = true;
        this.Status = "修理测试完成";
        this.log.Information("LaLaCraft: 自身修理测试完成");
    }

    private bool IsMounted() =>
        this.condition[ConditionFlag.Mounted] ||
        this.condition[ConditionFlag.Mounting] ||
        this.condition[ConditionFlag.MountOrOrnamentTransition];

    private void SetPhase(Phase phase, string status, int delayMs)
    {
        this.phase = phase;
        this.phaseStartedAt = DateTime.UtcNow;
        this.Status = status;
        this.nextActionAt = DateTime.UtcNow.AddMilliseconds(delayMs);
    }

    private bool PhaseTimedOut(int seconds) =>
        DateTime.UtcNow - this.phaseStartedAt > TimeSpan.FromSeconds(seconds);

    private void Fail(string status)
    {
        this.IsRunning = false;
        this.phase = Phase.Failed;
        this.Succeeded = false;
        this.Status = status;
        this.log.Warning($"LaLaCraft: 修理失败：{status}");
    }

    private unsafe AtkUnitBase* GetAddon(string name)
    {
        var addon = this.gameGui.GetAddonByName<AtkUnitBase>(name);
        return addon is not null && addon->IsVisible ? addon : null;
    }

    private static unsafe void CloseAddon(AtkUnitBase* addon)
    {
        if (addon is not null)
            addon->Close(true);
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
        Dismount,
        OpenRepair,
        RequestRepair,
        Confirm,
        Finish,
        Done,
        Failed,
    }
}
