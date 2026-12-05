using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Game.Inventory;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.Control;
using FFXIVClientStructs.FFXIV.Client.Game.Object;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Component.GUI;
using System;
using System.Linq;
using System.Numerics;

namespace LaLaCraft;

/// <summary>
/// 天穹街振兴票商店单次购买测试。
/// 只买 1 个当前选中的配置物品。
/// </summary>
internal sealed unsafe class FirmamentShopping
{
    private const uint FirmamentTerritoryId = 886;
    private const uint SkybuildersScripItemId = 28063;
    private const float InteractDistance = 15.0f;

    private static readonly uint[] AnnieNpcIds = [1031680, 1031691, 1035537];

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

    private ShopItem? item;
    private IGameObject? npc;
    private Phase phase;
    private DateTime phaseStartedAt;
    private DateTime nextActionAt;
    private DateTime flowStartedAt;
    private bool vnavStarted;
    private bool quantitySent;
    private int confirmAttempts;
    private DateTime nextConfirmAt;
    private int dialogAttempts;
    private DateTime nextDialogAt;
    private bool categorySelected;
    private uint scripBefore;
    private int itemCountBefore;
    private int selectedIndex = -1;

    public FirmamentShopping(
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

    public string Status { get; private set; }

    public void Start(ShopItem shopItem)
    {
        this.item = shopItem;
        this.npc = null;
        this.vnavStarted = false;
        this.quantitySent = false;
        this.confirmAttempts = 0;
        this.nextConfirmAt = DateTime.MinValue;
        this.dialogAttempts = 0;
        this.nextDialogAt = DateTime.MinValue;
        this.categorySelected = false;
        this.selectedIndex = -1;
        this.Succeeded = false;
        this.IsRunning = true;
        this.flowStartedAt = DateTime.UtcNow;
        this.SetPhase(Phase.CheckTerritory, "检查天穹街地图", 0);
        this.log.Information($"LaLaCraft: 开始购物测试 {shopItem.Name}");
    }

    public void Cancel()
    {
        if (!this.IsRunning)
            return;

        this.StopMovement();
        this.IsRunning = false;
        this.phase = Phase.Idle;
        this.Succeeded = false;
        this.Status = "购物已取消";
    }

    public void Tick()
    {
        if (!this.IsRunning)
            return;

        if (DateTime.UtcNow - this.flowStartedAt > TimeSpan.FromSeconds(60))
        {
            this.Fail("购物流程总超时");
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
            case Phase.Interact:
                this.DriveInteract();
                break;
            case Phase.WaitShop:
                this.DriveWaitShop();
                break;
            case Phase.Buy:
                this.DriveBuy();
                break;
            case Phase.Confirm:
                this.DriveConfirm();
                break;
            case Phase.Verify:
                this.DriveVerify();
                break;
            case Phase.Close:
                this.DriveClose();
                break;
        }
    }

    private void DriveCheckTerritory()
    {
        if (this.clientState.TerritoryType != FirmamentTerritoryId)
        {
            this.Fail("当前不在天穹街（区域 886）");
            return;
        }

        if (this.objectTable.LocalPlayer is null)
        {
            this.Fail("角色未加载");
            return;
        }

        this.SetPhase(Phase.FindNpc, "正在寻找艾妮", 200);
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
            .Where(o => o.IsTargetable && AnnieNpcIds.Contains(o.BaseId))
            .OrderBy(o => Vector3.DistanceSquared(o.Position, player.Position))
            .FirstOrDefault();

        if (found is null)
        {
            if (this.PhaseTimedOut(15))
                this.Fail("未找到艾妮");
            else
                this.nextActionAt = DateTime.UtcNow.AddMilliseconds(300);

            return;
        }

        this.npc = found;
        var distance = Vector3.Distance(found.Position, player.Position);
        if (distance > InteractDistance)
        {
            this.vnavStarted = false;
            this.SetPhase(Phase.MoveToNpc, $"正在接近艾妮（{distance:F1} 米）", 100);
            return;
        }

        this.SetPhase(Phase.Interact, "正在与艾妮交互", 100);
    }

    private void DriveMoveToNpc()
    {
        var player = this.objectTable.LocalPlayer;
        if (player is null || this.npc is null || !this.npc.IsTargetable)
        {
            this.SetPhase(Phase.FindNpc, "重新寻找艾妮", 300);
            return;
        }

        var distance = Vector3.Distance(this.npc.Position, player.Position);
        if (distance <= InteractDistance)
        {
            this.StopMovement();
            this.SetPhase(Phase.Interact, "已到达艾妮", 100);
            return;
        }

        if (!this.vnavStarted)
        {
            if (!this.vnavmesh.MoveTo(this.npc.Position))
            {
                this.Fail("vnavmesh 无法导航到艾妮");
                return;
            }

            this.vnavStarted = true;
        }

        this.Status = $"正在接近艾妮（{distance:F1} 米）";
        if (this.PhaseTimedOut(30))
            this.Fail("接近艾妮超时");
        else
            this.nextActionAt = DateTime.UtcNow.AddMilliseconds(500);
    }

    private void DriveInteract()
    {
        if (this.npc is null || !this.npc.IsTargetable)
        {
            this.SetPhase(Phase.FindNpc, "重新寻找艾妮", 300);
            return;
        }

        this.targetManager.Target = this.npc;
        TargetSystem.Instance()->InteractWithObject((GameObject*)this.npc.Address, false);
        this.SetPhase(Phase.WaitShop, "已交互艾妮，等待商店菜单", 600);
    }

    private void DriveWaitShop()
    {
        if (this.item is null)
        {
            this.Fail("未选择购买物品");
            return;
        }

        // 分类菜单在不同客户端可能是 SelectIconString 或 SelectString。
        var selectString = this.GetAddon("SelectIconString");
        if (selectString is null)
            selectString = this.GetAddon("SelectString");

        if (selectString is not null)
        {
            if (!this.categorySelected)
            {
                this.categorySelected = true;
                FireCallback(selectString, this.item.CategoryIndex);
                this.Status = $"正在选择分类：{this.item.Category}";
                this.nextActionAt = DateTime.UtcNow.AddMilliseconds(600);
            }
            else
            {
                this.nextActionAt = DateTime.UtcNow.AddMilliseconds(300);
            }

            return;
        }

        var agent = AgentShop.Instance();
        if (agent is not null && agent->IsAgentActive() && agent->ItemReceive is not null)
        {
            this.SetPhase(Phase.Buy, "已打开振兴票商店", 500);
            return;
        }

        var talk = this.GetAddon("Talk");
        if (talk is not null)
        {
            FireCallback(talk, 0);
            this.nextActionAt = DateTime.UtcNow.AddMilliseconds(600);
            return;
        }

        var yesNo = this.dialogTracker.IsYesNoVisible;
        if (yesNo)
        {
            var now = DateTime.UtcNow;
            if (now >= this.nextDialogAt)
            {
                this.dialogAttempts++;
                this.dialogTracker.SelectYesNo(true);
                this.nextDialogAt = now.AddMilliseconds(700);
                this.Status = $"已发送 NPC 对话确认（第 {this.dialogAttempts} 次）";
            }

            this.nextActionAt = now.AddMilliseconds(200);
            if (this.dialogAttempts >= 10)
                this.Fail("NPC 对话确认连续 10 次未消失");
            else if (this.PhaseTimedOut(15))
                this.Fail("NPC 对话确认超时");

            return;
        }

        if (this.PhaseTimedOut(15))
            this.Fail("交互后未出现 SelectIconString/SelectString 或商店界面");
        else
            this.nextActionAt = DateTime.UtcNow.AddMilliseconds(500);
    }

    private void DriveBuy()
    {
        if (this.item is null)
        {
            this.Fail("未选择购买物品");
            return;
        }

        var agent = AgentShop.Instance();
        if (agent is null || !agent->IsAgentActive() || agent->ItemReceive is null)
        {
            this.Fail("振兴票商店意外关闭");
            return;
        }

        if (this.selectedIndex < 0)
        {
            for (var i = 0; i < agent->ItemReceiveSpan.Length; i++)
            {
                if (agent->ItemReceiveSpan[i].ItemId == this.item.ItemId)
                {
                    this.selectedIndex = i;
                    break;
                }
            }
        }

        if (this.selectedIndex < 0)
        {
            if (this.PhaseTimedOut(10))
                this.Fail($"商店中未找到 {this.item.Name}");
            else
                this.nextActionAt = DateTime.UtcNow.AddMilliseconds(300);

            return;
        }

        this.scripBefore = ReadSkybuildersScrips();
        this.itemCountBefore = this.CountItem(this.item.ItemId);
        this.confirmAttempts = 0;
        this.nextConfirmAt = DateTime.UtcNow.AddMilliseconds(500);
        SendShopBuyEvent(agent, this.selectedIndex, 1);
        this.SetPhase(Phase.Confirm, $"正在购买 {this.item.Name} × 1", 400);
    }

    private static unsafe void SendShopBuyEvent(AgentShop* agent, int index, int quantity)
    {
        var values = stackalloc AtkValue[4];
        values[0].Type = AtkValueType.Int;
        values[0].Int = 0;
        values[1].Type = AtkValueType.Int;
        values[1].Int = index;
        values[2].Type = AtkValueType.Int;
        values[2].Int = quantity;
        values[3].Type = AtkValueType.Int;
        values[3].Int = 0;

        var result = default(AtkValue);
        agent->AgentInterface.ReceiveEvent(&result, values, 4, 1);
    }

    private void DriveConfirm()
    {
        if (this.PurchaseApplied())
        {
            this.SetPhase(Phase.Verify, "购买已生效，等待界面刷新", 100);
            return;
        }

        var dialog = this.GetAddon("ShopExchangeCurrencyDialog");
        if (!this.quantitySent && dialog is not null && dialog->IsReady)
        {
            this.quantitySent = true;
            FireCallback(dialog, 0, 1);
            this.nextActionAt = DateTime.UtcNow.AddMilliseconds(400);
            return;
        }

        var yesNo = this.dialogTracker.IsYesNoVisible;
        if (yesNo)
        {
            if (this.dialogTracker.YesNoKind == "好运票上限")
            {
                this.Fail("购物确认阶段出现好运票上限提示");
                return;
            }

            if (!this.dialogTracker.IsReady("SelectYesno"))
            {
                this.Status = "等待购买确认框就绪";
                this.nextActionAt = DateTime.UtcNow.AddMilliseconds(200);
                return;
            }

            var now = DateTime.UtcNow;
            if (now >= this.nextConfirmAt)
            {
                this.confirmAttempts++;
                this.dialogTracker.SelectYesNo(true);
                this.nextConfirmAt = now.AddMilliseconds(1000);
                this.Status = $"已发送购买确认（第 {this.confirmAttempts} 次）";
                this.nextActionAt = now.AddMilliseconds(250);
            }
            else
            {
                this.nextActionAt = now.AddMilliseconds(150);
            }

            if (this.confirmAttempts >= 10)
                this.Fail("购买确认连续 10 次未生效");
            else if (this.PhaseTimedOut(15))
                this.Fail("购买确认超时");

            return;
        }

        // 确认框已关闭，交给 Verify 检查物品和振兴票是否变化。
        this.SetPhase(Phase.Verify, "确认框已关闭，等待购买结果", 300);
    }

    private bool PurchaseApplied()
    {
        if (this.item is null)
            return false;

        return this.CountItem(this.item.ItemId) > this.itemCountBefore &&
               ReadSkybuildersScrips() < this.scripBefore;
    }

    private void DriveVerify()
    {
        if (this.item is null)
        {
            this.Fail("未选择购买物品");
            return;
        }

        var itemCount = this.CountItem(this.item.ItemId);
        var scripCount = ReadSkybuildersScrips();
        if (itemCount > this.itemCountBefore && scripCount < this.scripBefore)
        {
            this.SetPhase(
                Phase.Close,
                $"已购买 {this.item.Name} × 1，振兴票 {scripCount}",
                300);
            return;
        }

        if (this.PhaseTimedOut(10))
            this.Fail("购买后物品数量或振兴票未变化");
        else
            this.nextActionAt = DateTime.UtcNow.AddMilliseconds(300);
    }

    private void DriveClose()
    {
        CloseAddon("ShopExchangeCurrencyDialog");
        CloseAddon("ShopExchangeCurrency");

        this.StopMovement();
        this.IsRunning = false;
        this.phase = Phase.Done;
        this.Succeeded = true;
        this.Status = $"已购买 {this.item?.Name} × 1";
        this.log.Information($"LaLaCraft: {this.Status}");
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

    private void Fail(string status)
    {
        this.StopMovement();
        this.IsRunning = false;
        this.phase = Phase.Failed;
        this.Succeeded = false;
        this.Status = status;
        this.log.Warning($"LaLaCraft: 购物失败：{status}");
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

    private void CloseAddon(string name)
    {
        var addon = this.GetAddon(name);
        if (addon is not null)
            addon->Close(true);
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

    private static unsafe uint ReadSkybuildersScrips()
    {
        var manager = CurrencyManager.Instance();
        return manager == null ? 0 : manager->GetItemCount(SkybuildersScripItemId);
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
        Interact,
        WaitShop,
        Buy,
        Confirm,
        Verify,
        Close,
        Done,
        Failed,
    }
}
