using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Game.Inventory;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.Expansion.FFXIV.Client.UI.Addon;
using FFXIVClientStructs.Expansion.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.Control;
using FFXIVClientStructs.FFXIV.Client.Game.Object;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Lumina.Excel.Sheets;
using System;
using System.Linq;
using System.Numerics;

namespace LaLaCraft;

/// <summary>
/// 辉煌工具部件的一次性提交测试：只提交一个，由用户手动触发。
/// </summary>
internal sealed unsafe class BrilliantSubmission
{
    private const float InteractDistance = 15.0f;
    private const string NpcName = "林贝丝";

    private readonly IClientState clientState;
    private readonly IObjectTable objectTable;
    private readonly IGameGui gameGui;
    private readonly ITargetManager targetManager;
    private readonly IGameInventory gameInventory;
    private readonly VnavmeshIpc vnavmesh;
    private readonly NpcDialogTracker dialogTracker;
    private readonly IDataManager dataManager;
    private readonly IPluginLog log;

    private IGameObject? npc;
    private Phase phase;
    private DateTime phaseStartedAt;
    private DateTime nextActionAt;
    private DateTime flowStartedAt;
    private bool vnavStarted;
    private uint itemId;
    private uint jobId;
    private string itemName = string.Empty;
    private int itemCountBefore;
    private int stage;
    private uint firstMaterialId;
    private uint secondMaterialId;
    private uint thirdMaterialId;
    private uint finalMaterialId;
    private int secondMaterialBefore;
    private int thirdMaterialBefore;
    private int finalMaterialBefore;
    private int maxSubmissions = 1;
    private int submittedCount;
    private DateTime batchStartedAt;
    private int collectablesRowIndex = -1;
    private int exchangeRetryCount;
    private bool collectablesExchangeSent;
    private bool agentSubmitIssued;
    private bool shopLayoutLogged;

    public BrilliantSubmission(
        IClientState clientState,
        IObjectTable objectTable,
        IGameGui gameGui,
        ITargetManager targetManager,
        IGameInventory gameInventory,
        VnavmeshIpc vnavmesh,
        NpcDialogTracker dialogTracker,
        IDataManager dataManager,
        IPluginLog log)
    {
        this.clientState = clientState;
        this.objectTable = objectTable;
        this.gameGui = gameGui;
        this.targetManager = targetManager;
        this.gameInventory = gameInventory;
        this.vnavmesh = vnavmesh;
        this.dialogTracker = dialogTracker;
        this.dataManager = dataManager;
        this.log = log;
        this.Status = "空闲";
    }

    public bool IsRunning { get; private set; }

    public bool Succeeded { get; private set; }

    public int SubmittedStage { get; private set; }

    public string Status { get; private set; }

    public void Start(
        uint targetItemId,
        string targetItemName,
        int targetStage,
        uint jobId,
        int batchCount = 1,
        uint firstMaterial = 0,
        uint secondMaterial = 0,
        uint thirdMaterial = 0,
        uint finalMaterial = 0)
    {
        if (jobId is < 8 or > 15)
        {
            this.Fail("当前职业不是能工巧匠");
            return;
        }

        this.itemId = targetItemId;
        this.jobId = jobId;
        this.itemName = targetItemName;
        this.stage = targetStage;
        this.firstMaterialId = firstMaterial;
        this.secondMaterialId = secondMaterial;
        this.thirdMaterialId = thirdMaterial;
        this.finalMaterialId = finalMaterial;
        this.secondMaterialBefore = this.CountItem(secondMaterial);
        this.thirdMaterialBefore = this.CountItem(thirdMaterial);
        this.finalMaterialBefore = this.CountItem(finalMaterial);
        this.SubmittedStage = 0;
        this.maxSubmissions = Math.Max(1, batchCount);
        this.submittedCount = 0;
        this.batchStartedAt = DateTime.UtcNow;
        this.itemCountBefore = this.CountItem(targetItemId);
        if (this.itemCountBefore <= 0)
        {
            // 顶行模式不按目标物品名称/数量拦截；实际以 Agent 顶行为准。
            this.log.Information(
                $"LaLaCraft: 目标 {targetItemName} 当前为 0，改由 Agent 顶行决定");
        }

        this.npc = null;
        this.vnavStarted = false;
        this.shopLayoutLogged = false;
        this.collectablesRowIndex = -1;
        this.exchangeRetryCount = 0;
        this.collectablesExchangeSent = false;
        this.agentSubmitIssued = false;
        this.shopLayoutLogged = false;
        this.Succeeded = false;
        this.IsRunning = true;
        this.flowStartedAt = DateTime.UtcNow;
        this.log.Information(
            $"LaLaCraft: 开始辉煌工具提交测试 {targetItemName}，阶段 {targetStage}，" +
            $"背包 {this.itemCountBefore} 个，批量 {this.maxSubmissions}");
        this.SetPhase(Phase.CheckTerritory, "检查游末邦地图", 0);
    }

    public void Cancel()
    {
        if (!this.IsRunning)
            return;

        this.StopMovement();
        this.IsRunning = false;
        this.phase = Phase.Idle;
        this.Succeeded = false;
        this.Status = "提交测试已取消";
    }

    public void Tick()
    {
        if (!this.IsRunning)
            return;

        if (DateTime.UtcNow - this.flowStartedAt > TimeSpan.FromSeconds(90))
        {
            this.Fail("提交测试总超时");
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
            case Phase.WaitMenu:
                this.DriveWaitMenu();
                break;
            case Phase.WaitShop:
                this.DriveWaitShop();
                break;
            case Phase.Confirm:
                this.DriveConfirm();
                break;
            case Phase.Verify:
                this.DriveVerify();
                break;
        }
    }

    private void DriveCheckTerritory()
    {
        var territory = this.dataManager
            .GetExcelSheet<TerritoryType>()
            .GetRow(this.clientState.TerritoryType);

        var placeName = territory.PlaceName.Value.Name.ToString();
        if (!placeName.Contains("游末邦", StringComparison.Ordinal))
        {
            this.Fail($"需要先到游末邦，当前区域：{placeName}");
            return;
        }

        this.SetPhase(Phase.FindNpc, "正在寻找林贝丝", 0);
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
                        o.Name.TextValue.Contains(NpcName, StringComparison.Ordinal))
            .OrderBy(o => Vector3.DistanceSquared(o.Position, player.Position))
            .FirstOrDefault();

        if (found is null)
        {
            if (this.PhaseTimedOut(15))
                this.Fail("未找到林贝丝");
            else
                this.nextActionAt = DateTime.UtcNow.AddMilliseconds(300);

            return;
        }

        this.npc = found;
        var distance = Vector3.Distance(found.Position, player.Position);
        if (distance > InteractDistance)
        {
            this.vnavStarted = false;
            this.SetPhase(Phase.MoveToNpc, $"正在接近林贝丝（{distance:F1} 米）", 100);
            return;
        }

        this.SetPhase(Phase.Interact, "正在与林贝丝交互", 100);
    }

    private void DriveMoveToNpc()
    {
        var player = this.objectTable.LocalPlayer;
        if (player is null || this.npc is null || !this.npc.IsTargetable)
        {
            this.SetPhase(Phase.FindNpc, "重新寻找林贝丝", 300);
            return;
        }

        var distance = Vector3.Distance(this.npc.Position, player.Position);
        if (distance <= InteractDistance)
        {
            this.StopMovement();
            this.SetPhase(Phase.Interact, "已到达林贝丝", 100);
            return;
        }

        if (!this.vnavStarted)
        {
            if (!this.vnavmesh.MoveTo(this.npc.Position))
            {
                this.Fail("vnavmesh 无法导航到林贝丝");
                return;
            }

            this.vnavStarted = true;
        }

        this.Status = $"正在接近林贝丝（{distance:F1} 米）";
        if (this.PhaseTimedOut(30))
            this.Fail("接近林贝丝超时");
        else
            this.nextActionAt = DateTime.UtcNow.AddMilliseconds(500);
    }

    private void DriveInteract()
    {
        if (this.npc is null || !this.npc.IsTargetable)
        {
            this.SetPhase(Phase.FindNpc, "重新寻找林贝丝", 300);
            return;
        }

        this.targetManager.Target = this.npc;
        TargetSystem.Instance()->InteractWithObject((GameObject*)this.npc.Address, false);
        this.SetPhase(Phase.WaitMenu, "等待林贝丝对话", 600);
    }

    private void DriveWaitMenu()
    {
        if (this.TrySelectMenu())
            return;

        var talk = this.GetAddon("Talk");
        if (talk is not null)
        {
            FireCallback(talk, 0);
            this.nextActionAt = DateTime.UtcNow.AddMilliseconds(500);
            return;
        }

        if (this.GetAddon("ShopExchangeItem") is not null)
        {
            this.SetPhase(Phase.WaitShop, "已打开辉煌工具交易", 300);
            return;
        }

        if (this.PhaseTimedOut(15))
            this.Fail("未打开辉煌工具交易菜单");
        else
            this.nextActionAt = DateTime.UtcNow.AddMilliseconds(300);
    }

    private void DriveWaitShop()
    {
        // 第三次提交后 Agent 可能先关闭窗口；先按背包数量确认成功。
        if (this.CountItem(this.itemId) < this.itemCountBefore)
        {
            this.Finish();
            return;
        }

        var shop = this.GetAddon("ShopExchangeItem");
        if (shop is null)
        {
            var collectables = this.GetAddon("CollectablesShop");
            if (collectables is not null)
            {
                if (!this.TryAgentSubmit())
                {
                    if (this.PhaseTimedOut(10))
                        this.Fail($"Agent 未找到可提交的 {this.itemName}");
                    return;
                }

                return;
            }

            var visible = string.Empty;
            foreach (var name in new[]
                     {
                         "ShopExchangeItem",
                         "ShopExchangeItemDialog",
                         "ShopExchangeCurrency",
                         "ShopExchangeCurrencyDialog",
                         "CollectablesShop",
                         "Shop",
                     })
            {
                if (this.GetAddon(name) is not null)
                    visible += name + " ";
            }

            this.log.Information($"LaLaCraft: 当前交易相关 Addon：{visible}");
            if (this.GetAddon("ShopExchangeCurrency") is not null)
                this.Fail("打开了货币商店，但不是 ShopExchangeItem 交易窗口");
            else
                this.Fail("辉煌工具交易窗口意外关闭");

            return;
        }

        var row = this.FindShopRow(shop, this.itemId);
        if (row < 0)
        {
            if (!this.shopLayoutLogged)
            {
                this.shopLayoutLogged = true;
                this.LogShopLayout(shop);
            }

            if (this.PhaseTimedOut(10))
                this.Fail($"交易列表中未找到 {this.itemName}");
            else
                this.nextActionAt = DateTime.UtcNow.AddMilliseconds(300);

            return;
        }

        FireCallback(shop, 0, row, 1);
        this.SetPhase(Phase.Confirm, $"已选择提交 {this.itemName}，等待确认", 500);
    }

    private void DriveConfirm()
    {
        if (this.TryConfirmYesNo())
            return;

        if (this.TryConfirmExchangeDialog())
            return;

        if (this.TryConfirmCollectablesExchange())
            return;

        if (this.CountItem(this.itemId) < this.itemCountBefore)
        {
            this.CompleteSubmission();
            return;
        }

        if (this.agentSubmitIssued)
        {
            // Agent 事件只注入一次；重复注入会锁住交换窗口。
            if (this.PhaseTimedOut(20))
                this.Fail("Agent 提交未生效，已停止并关闭窗口");
            else
                this.nextActionAt = DateTime.UtcNow.AddMilliseconds(200);
            return;
        }

        if (this.PhaseTimedOut(3) && this.exchangeRetryCount < 2)
        {
            this.exchangeRetryCount++;
            this.collectablesRowIndex = -1;
            this.collectablesExchangeSent = false;
            this.SetPhase(
                Phase.WaitShop,
                $"交换未生效，重新选行（第 {this.exchangeRetryCount} 次）",
                200);
            return;
        }

        if (this.PhaseTimedOut(20))
            this.Fail("提交确认超时");
        else
            this.nextActionAt = DateTime.UtcNow.AddMilliseconds(200);
    }

    private void CompleteSubmission()
    {
        var currentCount = this.CountItem(this.itemId);
        this.SubmittedStage = this.DetectSubmittedStage();
        this.submittedCount++;
        if (this.submittedCount >= this.maxSubmissions || currentCount <= 0)
        {
            this.Finish();
            return;
        }

        this.itemCountBefore = currentCount;
        this.secondMaterialBefore = this.CountItem(this.secondMaterialId);
        this.thirdMaterialBefore = this.CountItem(this.thirdMaterialId);
        this.finalMaterialBefore = this.CountItem(this.finalMaterialId);
        this.collectablesRowIndex = -1;
        this.collectablesExchangeSent = false;
        this.exchangeRetryCount = 0;
        this.agentSubmitIssued = false;
        this.SetPhase(
            Phase.WaitShop,
            $"已提交 {this.submittedCount}/{this.maxSubmissions}，继续提交",
            150);
    }

    private int DetectSubmittedStage()
    {
        // 默认兑换倍率为 2：提交 n 次部件，会让下一阶段素材增加 2 个。
        if (this.CountItem(this.secondMaterialId) - this.secondMaterialBefore >= 2)
            return 1;
        if (this.CountItem(this.thirdMaterialId) - this.thirdMaterialBefore >= 2)
            return 2;
        if (this.CountItem(this.finalMaterialId) - this.finalMaterialBefore >= 2)
            return 3;
        return 0;
    }

    private bool TryConfirmCollectablesExchange()
    {
        if (this.collectablesExchangeSent || this.collectablesRowIndex < 0)
            return false;

        var shop = this.GetAddon("CollectablesShop");
        if (shop is null)
            return false;

        this.collectablesExchangeSent = true;
        if (!this.TryClickButtonText(shop, "交换"))
        {
            this.Fail("未找到收藏品交换按钮");
            return true;
        }

        this.log.Information("LaLaCraft: CollectablesShop 点击交换按钮");
        this.nextActionAt = DateTime.UtcNow.AddMilliseconds(250);
        return true;
    }

    private bool TryClickButtonText(AtkUnitBase* shop, string text)
    {
        var uld = &shop->UldManager;
        if (uld->NodeList == null)
            return false;

        for (var i = 0; i < uld->NodeListCount; i++)
        {
            var node = uld->NodeList[i];
            if (node == null)
                continue;

            var button = node->GetAsAtkComponentButton();
            if (button == null || button->ButtonTextNode == null)
                continue;

            if (button->ButtonTextNode->NodeText.ToString().Contains(text, StringComparison.Ordinal))
                return ClickButton(shop, button);
        }

        return false;
    }

    private bool TryConfirmExchangeDialog()
    {
        var baseAddon = this.GetAddon("ShopExchangeItemDialog");
        if (baseAddon is null)
            return false;

        var dialog = (AddonShopExchangeItemDialog*)baseAddon;
        if (dialog->ExchangeButton is null || !dialog->ExchangeButton->IsEnabled)
            return false;

        ClickButton(baseAddon, dialog->ExchangeButton);
        this.nextActionAt = DateTime.UtcNow.AddMilliseconds(500);
        return true;
    }

    private void DriveVerify()
    {
        if (this.CountItem(this.itemId) < this.itemCountBefore)
        {
            this.Finish();
            return;
        }

        if (this.PhaseTimedOut(10))
            this.Fail("提交后物品数量未变化");
        else
            this.nextActionAt = DateTime.UtcNow.AddMilliseconds(200);
    }

    private bool TrySelectMenu()
    {
        var select = this.GetAddon("SelectIconString");
        if (select is null)
            select = this.GetAddon("SelectString");
        if (select is null)
            return false;

        // 林贝丝菜单第一项固定为“交换辉煌工具用材料”：
        // 用于提交第一次/第二次/第三次加工部件。最终工具交易不自动选择。
        FireCallback(select, 0);
        this.log.Information("LaLaCraft: 选择林贝丝菜单第 1 项：交换辉煌工具用材料");
        this.SetPhase(Phase.WaitShop, "已选择交换辉煌工具用材料", 700);
        return true;
    }

    private bool TryConfirmYesNo()
    {
        if (!this.dialogTracker.IsYesNoVisible)
            return false;

        if (!this.dialogTracker.IsReady("SelectYesno"))
            return true;

        this.dialogTracker.SelectYesNo(true);
        this.nextActionAt = DateTime.UtcNow.AddMilliseconds(500);
        return true;
    }

    private int FindShopRow(AtkUnitBase* shop, uint targetItemId)
    {
        if (shop->AtkValuesCount <= 3)
            return -1;

        var count = shop->AtkValues[3].UInt;
        for (var i = 0; i < count; i++)
        {
            var itemIndex = 1066 + i;
            var rowIndex = 1310 + i;
            if (itemIndex >= shop->AtkValuesCount || rowIndex >= shop->AtkValuesCount)
                break;

            if (shop->AtkValues[itemIndex].UInt == targetItemId)
                return (int)shop->AtkValues[rowIndex].UInt;
        }

        return -1;
    }

    private void LogShopLayout(AtkUnitBase* shop)
    {
        this.log.Information(
            $"LaLaCraft: CollectablesShop count={shop->AtkValuesCount}, targetItem={this.itemId}, stage={this.stage}");

        for (var i = 0; i < Math.Min((int)shop->AtkValuesCount, 70); i++)
        {
            ref var value = ref shop->AtkValues[i];
            if (value.Type == AtkValueType.String && value.String.Value != null)
            {
                var text = System.Runtime.InteropServices.Marshal.PtrToStringUTF8((nint)value.String.Value);
                this.log.Information($"LaLaCraft: shop[{i}] str={text}");
            }
            else if (value.Type is AtkValueType.Int or AtkValueType.UInt)
            {
                this.log.Information($"LaLaCraft: shop[{i}] uint={value.UInt}");
            }
        }
    }

    private bool TryAgentSubmit()
    {
        var agent = AgentCollectablesShop.Instance();
        if (agent == null || agent->Data == null)
            return false;

        var data = agent->Data;
        var categoryIndex = this.jobId is >= 8 and <= 15
            ? (int)(this.jobId - 8)
            : 0;
        if (categoryIndex >= data->Categories.Length)
        {
            this.Fail($"当前职业 {this.jobId} 没有对应分类");
            return true;
        }

        ref var category = ref data->Categories[categoryIndex];
        this.log.Information(
            $"LaLaCraft: 当前职业 {this.jobId}，使用 Agent 分类 {categoryIndex}");
        if (category.ItemCount <= 0)
        {
            this.Fail("Agent 分类没有可提交物品");
            return true;
        }

        // 可见列表顶行来自 DR 排序；这里选择第一个实际有库存的物品行。
        var index = -1;
        for (var i = 0; i < category.ItemCount; i++)
        {
            var itemId = category.Items[i].ItemID;
            var actualItemId = itemId >= 500000 ? itemId - 500000 : itemId;
            this.log.Information(
                $"LaLaCraft: Agent 分类行 {i} ItemID={itemId}，背包 {this.CountItem(actualItemId)}");
            if (this.CountItem(actualItemId) > 0)
            {
                index = i;
                break;
            }
        }

        if (index < 0)
        {
            this.Fail("列表中没有有库存的部件");
            return true;
        }

        data->SelectedCategoryIndex = (byte)categoryIndex;
        data->SelectedItemIndex = (byte)index;

        var topAgentId = category.Items[index].ItemID;
        var topItemId = topAgentId >= 500000 ? topAgentId - 500000 : topAgentId;
        if (topItemId > 0)
        {
            this.itemId = topItemId;
            this.itemCountBefore = this.CountItem(topItemId);
            this.log.Information(
                $"LaLaCraft: 顶行可用物品 {topItemId}，索引 {index}，背包 {this.itemCountBefore} 个");
        }

        if (data->SubmitItems.Count == 0)
        {
            try
            {
                agent->RebuildSubmitItemsQuiet();
            }
            catch (Exception ex)
            {
                this.Fail($"Agent RebuildSubmitItemsQuiet 不可用：{ex.Message}");
                return true;
            }
        }

        if (data->SubmitItems.Count == 0)
        {
            this.Fail($"Agent 没有可提交的 {this.itemName}");
            return true;
        }

        var values = stackalloc AtkValue[2];
        values[0].Type = AtkValueType.Int;
        values[0].Int = 15;
        values[1].Type = AtkValueType.UInt;
        values[1].UInt = 0;

        try
        {
            agent->HandleEvent(values);
        }
        catch (Exception ex)
        {
            this.Fail($"Agent HandleEvent 不可用：{ex.Message}");
            return true;
        }

        this.collectablesExchangeSent = true;
        this.agentSubmitIssued = true;
        this.SetPhase(Phase.Confirm, "已由 Agent 提交，等待数量变化", 150);
        return true;
    }

    private AtkUnitBase* GetAddon(string name)
    {
        var addon = this.gameGui.GetAddonByName<AtkUnitBase>(name);
        return addon is not null && addon->IsVisible ? addon : null;
    }

    private int CountItem(uint id)
    {
        var count = 0;
        foreach (var type in new[]
                 {
                     GameInventoryType.Inventory1,
                     GameInventoryType.Inventory2,
                     GameInventoryType.Inventory3,
                     GameInventoryType.Inventory4,
                 })
        {
            foreach (ref readonly var item in this.gameInventory.GetInventoryItems(type))
            {
                if (!item.IsEmpty && item.BaseItemId == id)
                    count += item.Quantity;
            }
        }

        return count;
    }

    private void Finish()
    {
        this.StopMovement();
        CloseAddon(this.GetAddon("ShopExchangeItem"));
        CloseAddon(this.GetAddon("CollectablesShop"));
        CloseAddon(this.GetAddon("SelectYesno"));
        this.IsRunning = false;
        this.phase = Phase.Done;
        this.Succeeded = true;
        var detected = this.SubmittedStage > 0
            ? $"，检测为第{this.SubmittedStage}次部件"
            : string.Empty;
        this.Status = $"已提交 {this.submittedCount} 个 {this.itemName}{detected}";
        this.log.Information(
            $"LaLaCraft: {this.Status}，批量耗时 {(DateTime.UtcNow - this.batchStartedAt).TotalSeconds:F1} 秒");
    }

    private void Fail(string status)
    {
        this.StopMovement();
        this.IsRunning = false;
        this.phase = Phase.Failed;
        this.Succeeded = false;
        this.Status = status;
        this.log.Warning($"LaLaCraft: 辉煌工具提交失败：{status}");
        WindowsNotification.TryShow(
            "LaLaCraft 辉煌工具提交失败",
            status,
            out _);
        CloseAddon(this.GetAddon("CollectablesShop"));
        CloseAddon(this.GetAddon("SelectYesno"));
    }

    private void StopMovement()
    {
        if (this.vnavStarted)
        {
            this.vnavmesh.Stop();
            this.vnavStarted = false;
        }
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

    private static unsafe void FireCallback(AtkUnitBase* addon, params int[] args)
    {
        FireCallbackCore(addon, true, args);
    }

    private static unsafe void FireCallbackNoClose(AtkUnitBase* addon, params int[] args)
    {
        FireCallbackCore(addon, false, args);
    }

    private static unsafe void FireCallbackCore(AtkUnitBase* addon, bool close, int[] args)
    {
        var values = stackalloc AtkValue[args.Length];
        for (var i = 0; i < args.Length; i++)
        {
            values[i].Type = AtkValueType.Int;
            values[i].Int = args[i];
        }

        addon->FireCallback((uint)args.Length, values, close);
    }

    private static unsafe void CloseAddon(AtkUnitBase* addon)
    {
        if (addon is not null)
            addon->Close(true);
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
        WaitMenu,
        WaitShop,
        Confirm,
        Verify,
        Done,
        Failed,
    }
}