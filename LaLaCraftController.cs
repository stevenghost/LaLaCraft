using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.Command;
using Dalamud.Game.Inventory;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using Lumina.Excel.Sheets;
using System;
using System.Collections.Generic;
using System.Numerics;

namespace LaLaCraft;

internal sealed class LaLaCraftController
{
    private const int MaxCraftMinutes = 10;
    private const int MinFreeInventorySlots = 3;
    private const ushort RepairConditionThreshold = 15000;

    private const float StationaryThreshold = 5f;
    private const long StationaryNotifySeconds = 10;
    private const long RetryNotifySeconds = 5;
    private const int MaxRetryAttempts = 5;
    private const float AutoMoveDistance = 10f;
    private const long AutoMoveTimeoutMs = 15000;

    private readonly ArtisanIpc artisan;
    private readonly VnavmeshIpc vnavmesh;
    private readonly CraftProductCatalog productCatalog;
    private readonly ShopItemCatalog shopCatalog;
    private readonly IClientState clientState;
    private readonly IObjectTable objectTable;
    private readonly IGameInventory gameInventory;
    private readonly ICondition condition;
    private readonly ICommandManager commandManager;
    private readonly JobAchievementTracker achievementTracker;
    private readonly IDataManager dataManager;
    private readonly IPluginLog log;
    private readonly NpcDialogTracker dialogTracker;
    private readonly FirmamentSubmission submission;
    private readonly FirmamentLottery lottery;
    private readonly FirmamentShopping shopping;
    private readonly FirmamentRepair repair;
    private readonly BrilliantSubmission brilliantSubmission;
    private readonly BrilliantFlow brilliantFlow;
    private readonly PluginSettingsStore settingsStore;

    private int selectedShopItemIndex;
    private int skybuildersScrips;

    private static readonly GameInventoryType[] MainInventories =
    [
        GameInventoryType.Inventory1,
        GameInventoryType.Inventory2,
        GameInventoryType.Inventory3,
        GameInventoryType.Inventory4,
    ];

    private DateTime nextInventoryUpdate;
    private int productCount;
    private int freeInventorySlots;

    private bool mainRunning;
    private MainPhase mainPhase;
    private DateTime mainPhaseStartedAt;
    private DateTime nextMainActionAt;
    private int mainCycleStartCount;
    private bool mainCraftRequested;
    private bool mainLotteryFromCap;
    private bool mainSubmissionOnly;
    private bool lotteryDiscardHandled;
    private bool mainHasSubmitted;
    private bool mainStopPending;
    private bool mainRepairAttempted;
    private int submitSlotThreshold = 5;
    private int shoppingScripThreshold;
    private int lotteryTriggerThreshold = 1;
    private bool achievementStopNotified;
    private bool craftingIdleNotified;
    private long craftingIdleStartTick;
    private DateTime mainCraftProgressAt;
    private int mainLastCraftProgressCount;
    private Vector3? mainStartPosition;
    private bool mainReturnVnavStarted;
    private int mainStopBaseline;
    private DateTime mainStopRequestedAt;
    private string mainStatus = "主流程空闲";

    private readonly List<CraftProduct> currentProducts = new();
    private uint lastProductJobId = uint.MaxValue;
    private int selectedProductIndex;

    private bool running;
    private bool sawBusy;
    private DateTime startedAt;
    private uint lastTerritoryId = uint.MaxValue;
    private bool inStationaryMap;
    private Vector3? stationaryAnchor;
    private long stationaryStartTick;
    private long stationaryShownSecond = -1;
    private long stationaryWindowSeconds = StationaryNotifySeconds;
    private bool stationaryRetry;
    private int stationaryRetryCount;
    private long fisherIdleStartTick;
    private bool fisherIdleNotified;

    private readonly Random random = new();
    private bool autoMoving;
    private long autoMoveStartTick;
    private Vector3 autoMoveStart;
    private bool movementTest;
    private float movementTestDistance;
    private string movementTestText = "移动测试：未开始";

    public LaLaCraftController(
        IDalamudPluginInterface pluginInterface,
        IClientState clientState,
        IObjectTable objectTable,
        IPlayerState playerState,
        IGameGui gameGui,
        ICommandManager commandManager,
        ITargetManager targetManager,
        IGameInventory gameInventory,
        ICondition condition,
        IDataManager dataManager,
        IPluginLog log)
    {
        this.artisan = new ArtisanIpc(pluginInterface);
        this.vnavmesh = new VnavmeshIpc(pluginInterface);
        this.productCatalog = CraftProductCatalog.Load(pluginInterface, dataManager, log);
        this.shopCatalog = ShopItemCatalog.Load(pluginInterface, dataManager, log);
        this.clientState = clientState;
        this.objectTable = objectTable;
        this.gameInventory = gameInventory;
        this.condition = condition;
        this.commandManager = commandManager;
        this.achievementTracker = new JobAchievementTracker(dataManager, playerState, log);
        this.dialogTracker = new NpcDialogTracker(gameGui, log);
        this.submission = new FirmamentSubmission(
            clientState,
            objectTable,
            gameGui,
            targetManager,
            gameInventory,
            this.vnavmesh,
            this.dialogTracker,
            log);
        this.lottery = new FirmamentLottery(
            clientState,
            objectTable,
            gameGui,
            targetManager,
            this.vnavmesh,
            this.dialogTracker,
            log);
        this.shopping = new FirmamentShopping(
            clientState,
            objectTable,
            gameGui,
            targetManager,
            gameInventory,
            this.vnavmesh,
            this.dialogTracker,
            log);
        this.repair = new FirmamentRepair(condition, gameGui, this.dialogTracker, log);
        this.brilliantSubmission = new BrilliantSubmission(
            clientState,
            objectTable,
            gameGui,
            targetManager,
            gameInventory,
            this.vnavmesh,
            this.dialogTracker,
            dataManager,
            log);
        this.dataManager = dataManager;
        this.log = log;
        this.brilliantFlow = new BrilliantFlow(this, this.brilliantSubmission, dataManager, log);
        this.settingsStore = new PluginSettingsStore(pluginInterface, log);
        this.submitSlotThreshold = this.settingsStore.Settings.SubmitSlotThreshold;
        this.shoppingScripThreshold = this.settingsStore.Settings.ShoppingScripThreshold;
        this.lotteryTriggerThreshold = this.settingsStore.Settings.LotteryTriggerThreshold;

        this.RefreshProducts();

        this.Status = "空闲";
    }

    public IReadOnlyList<CraftProduct> Products => this.currentProducts;

    public CraftProduct? SelectedProduct =>
        this.currentProducts.Count == 0
            ? null
            : this.currentProducts[Math.Clamp(this.selectedProductIndex, 0, this.currentProducts.Count - 1)];

    public string ItemName => this.SelectedProduct?.Name ?? "当前职业未配置产品";

    public uint SelectedItemId => this.SelectedProduct?.ItemId ?? 0;

    public ushort SelectedRecipeId => this.SelectedProduct?.RecipeId ?? 0;

    public int SelectedProductIndex => this.selectedProductIndex;

    public int ProductCount => this.productCount;

    public int FreeInventorySlots => this.freeInventorySlots;

    public int SubmitSlotThreshold => this.submitSlotThreshold;

    public void SetSubmitSlotThreshold(int value)
    {
        this.submitSlotThreshold = Math.Clamp(value, 0, 100);
        this.settingsStore.Settings.SubmitSlotThreshold = this.submitSlotThreshold;
        this.settingsStore.Save();
    }

    public int ShoppingScripThreshold => this.shoppingScripThreshold;

    public void SetShoppingScripThreshold(int value)
    {
        this.shoppingScripThreshold = Math.Clamp(value, 0, 10000);
        this.settingsStore.Settings.ShoppingScripThreshold = this.shoppingScripThreshold;
        this.settingsStore.Save();
    }

    public int LotteryTriggerThreshold => this.lotteryTriggerThreshold;

    public void SetLotteryTriggerThreshold(int value)
    {
        this.lotteryTriggerThreshold = Math.Clamp(value, 1, 10);
        this.settingsStore.Settings.LotteryTriggerThreshold = this.lotteryTriggerThreshold;
        this.settingsStore.Save();
    }

    public bool IsMainRunning => this.mainRunning;

    public string MainStatus => this.mainStatus;

    public void SelectProduct(int index)
    {
        if (this.currentProducts.Count == 0)
            return;

        this.selectedProductIndex = Math.Clamp(index, 0, this.currentProducts.Count - 1);
    }

    private void RefreshProducts()
    {
        var jobId = this.achievementTracker.CurrentJobId;
        if (jobId == this.lastProductJobId)
            return;

        this.lastProductJobId = jobId;
        this.currentProducts.Clear();
        this.selectedProductIndex = 0;
        this.fisherIdleStartTick = 0;
        this.fisherIdleNotified = false;

        if (jobId == 0)
            return;

        this.currentProducts.AddRange(this.productCatalog.Get(jobId));
        if (this.currentProducts.Count > 0)
        {
            this.log.Information(
                $"LaLaCraft: 当前职业 {jobId} 已配置 {this.currentProducts.Count} 个产品");
        }
    }

    public bool IsRunning => this.running;

    public bool ArtisanAvailable => this.artisan.IsAvailable;

    public JobAchievementSnapshot Achievement => this.achievementTracker.Snapshot;

    public string CurrentJobName => this.Achievement.JobName;

    public uint CurrentJobId => this.achievementTracker.CurrentJobId;

    public int CountItemInBags(uint itemId)
    {
        if (itemId == 0)
            return 0;

        var count = 0;
        foreach (var type in MainInventories)
        {
            foreach (ref readonly var item in this.gameInventory.GetInventoryItems(type))
            {
                if (!item.IsEmpty && item.BaseItemId == itemId)
                    count += item.Quantity;
            }
        }

        return count;
    }

    public Vector3? PlayerPosition => this.objectTable.LocalPlayer?.Position;

    public string StationaryText { get; private set; } = "静止计时：等待角色";

    private bool IsMountedState =>
        this.condition[ConditionFlag.Mounted] ||
        this.condition[ConditionFlag.Mounting] ||
        this.condition[ConditionFlag.MountOrOrnamentTransition];

    private bool IsStationaryJob =>
        this.achievementTracker.CurrentJobId is 16 or 17;

    private bool IsFisherJob =>
        this.achievementTracker.CurrentJobId == 18;

    public string CharacterStateText
    {
        get
        {
            if (!this.clientState.IsLoggedIn)
                return "未登录";

            if (this.IsMountedState)
                return "坐骑上";

            if (this.IsFisherJob && this.condition[ConditionFlag.Fishing])
                return "捕鱼中";

            if (this.condition[ConditionFlag.Gathering] ||
                this.condition[ConditionFlag.Fishing])
            {
                return "采集中";
            }

            return "空闲";
        }
    }

    public string MovementTestText => this.movementTestText;

    public bool IsMovementTest => this.movementTest;

    public bool IsSubmitting =>
        this.submission.IsRunning || (this.mainSubmissionOnly && this.mainRunning);

    public string SubmissionStatus =>
        this.mainSubmissionOnly && this.mainRunning
            ? this.mainStatus
            : this.submission.Status;

    public bool IsLotteryRunning => this.lottery.IsRunning;

    public string LotteryStatus => this.lottery.Status;

    public string LotteryRemainingText => this.lottery.RemainingDrawsText;

    public IReadOnlyList<ShopItem> ShopItems => this.shopCatalog.Items;

    public ShopItem? SelectedShopItem =>
        this.shopCatalog.Items.Count == 0
            ? null
            : this.shopCatalog.Items[
                Math.Clamp(this.selectedShopItemIndex, 0, this.shopCatalog.Items.Count - 1)];

    public int SelectedShopItemIndex => this.selectedShopItemIndex;

    public bool IsShopping => this.shopping.IsRunning;

    public string ShoppingStatus => this.shopping.Status;

    public bool IsRepairing => this.repair.IsRunning;

    public string RepairStatus => this.repair.Status;

    public bool IsBrilliantSubmitting => this.brilliantSubmission.IsRunning;

    public string BrilliantSubmissionStatus => this.brilliantSubmission.Status;

    public bool IsBrilliantFlowRunning => this.brilliantFlow.IsRunning;

    public string BrilliantFlowStatus => this.brilliantFlow.Status;

    public bool IsArtisanBusy => this.artisan.IsBusy() || this.artisan.IsListRunning();

    public void ToggleBrilliantFlow()
    {
        if (this.brilliantFlow.IsRunning)
        {
            this.brilliantFlow.Cancel();
            return;
        }

        if (this.running || this.mainRunning || this.submission.IsRunning ||
            this.lottery.IsRunning || this.shopping.IsRunning || this.repair.IsRunning ||
            this.brilliantSubmission.IsRunning)
        {
            return;
        }

        this.StopAutoMove();
        this.brilliantFlow.Start();
    }

    public void ToggleBrilliantQuickTest(int maxCrafts)
    {
        if (this.brilliantFlow.IsRunning)
        {
            this.brilliantFlow.Cancel();
            return;
        }

        if (this.running || this.mainRunning || this.submission.IsRunning ||
            this.lottery.IsRunning || this.shopping.IsRunning || this.repair.IsRunning ||
            this.brilliantSubmission.IsRunning)
        {
            return;
        }

        this.StopAutoMove();
        this.brilliantFlow.StartQuickTest(maxCrafts);
    }

    public bool TryStartBrilliantCraft(ushort recipeId, int amount, out string error)
    {
        error = string.Empty;
        if (recipeId == 0 || amount <= 0)
        {
            error = "配方或制作数量无效";
            return false;
        }

        if (!this.artisan.IsAvailable)
        {
            error = "Artisan 未安装或未启用";
            return false;
        }

        if (this.artisan.IsBusy() || this.artisan.IsListRunning())
        {
            error = "Artisan 正在运行其他任务";
            return false;
        }

        this.artisan.Craft(recipeId, amount);
        this.log.Information(
            $"LaLaCraft: 辉煌工具主流程请求制作 recipe={recipeId} x{amount}");
        return true;
    }

    public void ToggleBrilliantSubmission(
        uint itemId,
        string itemName,
        int stage,
        int batchCount = 1,
        uint firstMaterial = 0,
        uint secondMaterial = 0,
        uint thirdMaterial = 0,
        uint finalMaterial = 0)
    {
        if (this.brilliantSubmission.IsRunning)
        {
            this.brilliantSubmission.Cancel();
            return;
        }

        if (this.running || this.mainRunning || this.submission.IsRunning ||
            this.lottery.IsRunning || this.shopping.IsRunning || this.repair.IsRunning ||
            this.brilliantSubmission.IsRunning)
        {
            return;
        }

        this.StopAutoMove();
        this.brilliantSubmission.Start(
            itemId,
            itemName,
            stage,
            this.achievementTracker.CurrentJobId,
            batchCount,
            firstMaterial,
            secondMaterial,
            thirdMaterial,
            finalMaterial);
    }

    public void ToggleRepairTest()
    {
        if (this.repair.IsRunning)
        {
            this.repair.Cancel();
            return;
        }

        if (this.running || this.mainRunning || this.submission.IsRunning ||
            this.lottery.IsRunning || this.shopping.IsRunning)
        {
            return;
        }

        this.StopAutoMove();
        this.repair.Start();
    }

    public int SkybuildersScrips => this.skybuildersScrips;

    public void SelectShopItem(int index)
    {
        if (this.shopCatalog.Items.Count == 0)
            return;

        this.selectedShopItemIndex =
            Math.Clamp(index, 0, this.shopCatalog.Items.Count - 1);
    }

    public void ToggleShoppingTest()
    {
        if (this.shopping.IsRunning)
        {
            this.shopping.Cancel();
            return;
        }

        if (this.mainRunning || this.submission.IsRunning || this.lottery.IsRunning || this.repair.IsRunning)
            return;

        var item = this.SelectedShopItem;
        if (item is null)
            return;

        this.StopAutoMove();
        this.shopping.Start(item);
    }

    public void ToggleLotteryTest()
    {
        if (this.mainRunning || this.shopping.IsRunning || this.repair.IsRunning)
            return;

        if (this.lottery.IsRunning)
        {
            this.lottery.Cancel();
            return;
        }

        if (this.submission.IsRunning)
            return;

        this.StopAutoMove();
        this.lottery.Start();
    }

    public void ToggleMainFlow()
    {
        if (this.mainRunning)
        {
            this.RequestStopMainFlow();
            return;
        }

        this.StartMainFlow();
    }

    /// <summary>
    /// 主流程停止：
    /// 抽奖/提交中立即取消；
    /// Artisan 制作中则等待再完成 1 个后停止 Artisan。
    /// </summary>
    public void RequestStopMainFlow()
    {
        if (!this.mainRunning)
            return;

        if (this.submission.IsRunning || this.lottery.IsRunning)
        {
            this.StopMainFlow("主流程已停止：已直接取消当前提交/抽奖", false);
            return;
        }

        if (this.mainStopPending)
        {
            this.artisan.SetStopRequest(true);
            this.StopMainFlow("主流程已停止：强制停止 Artisan", false);
            return;
        }

        if (this.mainPhase == MainPhase.Crafting && this.artisan.IsBusy())
        {
            this.mainStopPending = true;
            this.mainStopBaseline = this.productCount;
            this.mainStopRequestedAt = DateTime.UtcNow;
            this.mainStatus = "等待 Artisan 完成 1 个后停止";
            this.nextMainActionAt = DateTime.UtcNow.AddMilliseconds(300);
            return;
        }

        this.StopMainFlow("主流程已停止", true);
    }

    public void ToggleSubmissionTest()
    {
        if (this.mainRunning && this.mainSubmissionOnly)
        {
            this.StopMainFlow("一次性提交已停止", true);
            return;
        }

        if (this.mainRunning || this.shopping.IsRunning || this.repair.IsRunning)
            return;

        if (this.submission.IsRunning)
        {
            this.submission.Cancel();
            return;
        }

        if (this.lottery.IsRunning)
            return;

        var product = this.SelectedProduct;
        if (product is null)
        {
            this.submission.SetStatus("当前职业未配置产品");
            return;
        }

        this.UpdateInventory(true);
        if (this.productCount <= 0)
        {
            this.submission.SetStatus("当前职业没有可提交的收藏品");
            return;
        }

        this.StopAutoMove();
        this.mainSubmissionOnly = true;
        this.mainCycleStartCount = this.productCount;
        this.mainCraftRequested = false;
        this.mainHasSubmitted = false;
        this.mainStopPending = false;
        this.mainLotteryFromCap = false;
        this.mainRunning = true;
        this.mainStatus = $"一次性提交：背包中有 {this.productCount} 个 {product.Name}";
        this.SetMainPhase(MainPhase.Submit, this.mainStatus, 0);
        this.log.Information($"LaLaCraft: 开始一次性提交，背包 {this.productCount} 个 {product.Name}");
    }

    public void ToggleMovementTest()
    {
        if (this.movementTest)
        {
            this.StopMovementTest();
            return;
        }

        if (this.autoMoving)
            return;

        var player = this.objectTable.LocalPlayer;
        if (player is null)
        {
            this.movementTestText = "移动测试：角色未加载";
            return;
        }

        this.movementTest = true;
        this.movementTestDistance = 0f;
        this.movementTestText = $"移动测试：0.0 / {AutoMoveDistance:F0}";
        this.StartAutoMove(player.Position, true);
    }

    public string Status { get; private set; }

    public void Start()
    {
        if (this.running || this.mainRunning || this.shopping.IsRunning || this.repair.IsRunning)
            return;

        if (!this.clientState.IsLoggedIn || this.objectTable.LocalPlayer is null)
        {
            this.Status = "未登录";
            return;
        }

        if (!this.artisan.IsAvailable)
        {
            this.Status = "Artisan 未安装或未启用";
            return;
        }

        var product = this.SelectedProduct;
        if (product is null)
        {
            this.Status = "当前职业未配置产品";
            return;
        }

        try
        {
            if (this.artisan.IsBusy())
            {
                this.Status = "Artisan 正在制作中";
                return;
            }

            if (this.artisan.IsListRunning())
            {
                this.Status = "Artisan 制作列表正在运行";
                return;
            }

            var recipe = this.dataManager.GetExcelSheet<Recipe>().GetRow(product.RecipeId);
            if (recipe.RowId == 0 || recipe.ItemResult.RowId != product.ItemId)
            {
                this.Status = $"配方校验失败（{product.RecipeId} / {product.ItemId}）";
                return;
            }

            // 只提交“配方 + 次数”。
            // 不设置 solver、食物、药水、手动书；全部沿用 Artisan 当前配置。
            this.artisan.Craft(product.RecipeId, 1);

            this.running = true;
            this.sawBusy = false;
            this.startedAt = DateTime.UtcNow;
            this.Status = "已提交制作，等待 Artisan...";

            this.log.Information(
                $"LaLaCraft: 已请求 Artisan 制作 {product.Name} " +
                $"(recipe={product.RecipeId}, item={product.ItemId}) x1");
        }
        catch (Exception ex)
        {
            this.log.Error(ex, "启动 Artisan 制作失败");
            this.running = false;
            this.Status = $"启动失败：{ex.Message}";
        }
    }

    /// <summary>
    /// 只停止本插件自己的跟踪状态。
    /// 不调用 Artisan.SetStopRequest / SetEnduranceStatus，也不会中止 Artisan 已开始的制作。
    /// </summary>
    public void Stop()
    {
        if (this.mainRunning)
            this.StopMainFlow("主流程已停止", true);

        this.running = false;
        this.sawBusy = false;
        this.StopAutoMove();
        this.submission.Cancel();
        this.lottery.Cancel();
        this.shopping.Cancel();
        this.repair.Cancel();
        this.brilliantSubmission.Cancel();

        if (this.movementTest)
        {
            this.movementTest = false;
            this.movementTestText =
                $"移动测试：已停止 {this.movementTestDistance:F1} / {AutoMoveDistance:F0}";
        }

        this.Status = "已停止（仅本插件；Artisan 不受影响）";

        this.log.Information("LaLaCraft: 已停止本地跟踪，未向 Artisan 发送停止请求。");
    }

    private void UpdateInventory(bool force = false)
    {
        var now = DateTime.UtcNow;
        if (!force && now < this.nextInventoryUpdate)
            return;

        this.nextInventoryUpdate = now.AddMilliseconds(300);

        var count = 0;
        var free = 0;
        var itemId = this.SelectedItemId;

        try
        {
            foreach (var type in MainInventories)
            {
                var items = this.gameInventory.GetInventoryItems(type);
                foreach (ref readonly var item in items)
                {
                    if (item.IsEmpty)
                    {
                        free++;
                        continue;
                    }

                    if (itemId != 0 && item.BaseItemId == itemId)
                        count += item.Quantity;
                }
            }

            this.productCount = count;
            this.freeInventorySlots = free;
            this.skybuildersScrips = ReadSkybuildersScrips();
        }
        catch (Exception ex)
        {
            this.log.Debug(ex, "LaLaCraft: 更新背包数量失败");
        }
    }

    private bool EquipmentNeedsRepair()
    {
        foreach (ref readonly var item in this.gameInventory.GetInventoryItems(GameInventoryType.EquippedItems))
        {
            if (item.IsEmpty || item.Condition <= 0)
                continue;

            if (item.Condition < RepairConditionThreshold)
                return true;
        }

        return false;
    }

    private static unsafe int ReadSkybuildersScrips()
    {
        var manager = CurrencyManager.Instance();
        return manager == null ? 0 : (int)manager->GetItemCount(28063);
    }

    public void StartMainFlow()
    {
        if (this.mainRunning)
            return;

        if (this.submission.IsRunning || this.lottery.IsRunning ||
            this.shopping.IsRunning || this.repair.IsRunning)
        {
            this.mainStatus = "已有流程正在运行";
            return;
        }

        if (!this.clientState.IsLoggedIn || this.objectTable.LocalPlayer is null)
        {
            this.mainStatus = "未登录";
            return;
        }

        if (this.clientState.TerritoryType != 886)
        {
            this.mainStatus = "主流程需要先进入天穹街（区域 886）";
            return;
        }

        var product = this.SelectedProduct;
        if (product is null)
        {
            this.mainStatus = "当前职业未配置产品";
            return;
        }

        var recipe = this.dataManager.GetExcelSheet<Recipe>().GetRow(product.RecipeId);
        if (recipe.RowId == 0 || recipe.ItemResult.RowId != product.ItemId)
        {
            this.mainStatus = $"配方校验失败（{product.RecipeId} / {product.ItemId}）";
            return;
        }

        this.StopAutoMove();
        this.UpdateInventory(true);
        this.mainStartPosition = this.objectTable.LocalPlayer?.Position;
        this.mainReturnVnavStarted = false;

        // 先判断提交条件，满足时直接提交，不要求 Artisan 可用。
        if (this.freeInventorySlots < MinFreeInventorySlots)
        {
            this.mainCycleStartCount = this.productCount;
            this.mainCraftRequested = false;
            this.mainHasSubmitted = false;
            this.mainStopPending = false;
            this.mainRepairAttempted = false;
            this.mainSubmissionOnly = false;
            this.mainRunning = true;

            if (this.productCount > 0)
            {
                this.SetMainPhase(
                    MainPhase.Submit,
                    $"背包空格 {this.freeInventorySlots} < {MinFreeInventorySlots}，直接提交现有产品",
                    300);
                this.log.Information($"LaLaCraft: 主流程直接提交 {product.Name}");
            }
            else
            {
                this.mainStatus = "背包空格不足 3，但没有可提交产品";
                this.mainRunning = false;
            }

            return;
        }

        if (!this.artisan.IsAvailable)
        {
            this.mainStatus = "Artisan 未安装或未启用";
            return;
        }

        if (this.artisan.IsBusy() || this.artisan.IsListRunning())
        {
            this.mainStatus = "Artisan 正在运行其他任务";
            return;
        }

        this.mainCycleStartCount = this.productCount;
        this.mainCraftRequested = false;
        this.mainHasSubmitted = false;
        this.mainStopPending = false;
        this.mainLotteryFromCap = false;
        this.mainSubmissionOnly = false;
        this.mainRunning = true;
        this.achievementStopNotified = false;
        this.craftingIdleNotified = false;
        this.craftingIdleStartTick = 0;
        this.mainStatus = $"主流程启动：{product.Name}";
        this.SetMainPhase(MainPhase.StartCraft, this.mainStatus, 0);
        this.log.Information($"LaLaCraft: 主流程启动 {product.Name}");
    }

    private void StopMainFlow(string reason, bool stopArtisan)
    {
        if (!this.mainRunning)
            return;

        this.mainRunning = false;
        this.mainPhase = MainPhase.Idle;
        this.mainStopPending = false;
        this.mainRepairAttempted = false;
        this.mainSubmissionOnly = false;
        this.ResetCraftingIdleWatch();
        if (this.mainReturnVnavStarted)
        {
            this.vnavmesh.Stop();
            this.mainReturnVnavStarted = false;
        }

        if (stopArtisan && this.mainCraftRequested)
            this.artisan.SetStopRequest(true);

        this.mainCraftRequested = false;
        this.submission.Cancel();
        this.lottery.Cancel();
        this.shopping.Cancel();
        this.mainStatus = reason;
        this.log.Information($"LaLaCraft: {reason}");
    }

    private void SetMainPhase(MainPhase phase, string status, int delayMs)
    {
        this.mainPhase = phase;
        this.mainStatus = status;
        this.mainPhaseStartedAt = DateTime.UtcNow;
        this.nextMainActionAt = DateTime.UtcNow.AddMilliseconds(delayMs);
    }

    private bool MainPhaseTimedOut(int seconds) =>
        DateTime.UtcNow - this.mainPhaseStartedAt > TimeSpan.FromSeconds(seconds);

    private void FailMain(string reason)
    {
        if (!this.mainRunning)
            return;

        var wasCrafting = this.mainCraftRequested;
        this.mainRunning = false;
        this.mainPhase = MainPhase.Idle;
        this.mainCraftRequested = false;
        this.mainSubmissionOnly = false;
        this.ResetCraftingIdleWatch();
        if (this.mainReturnVnavStarted)
        {
            this.vnavmesh.Stop();
            this.mainReturnVnavStarted = false;
        }

        if (wasCrafting)
            this.artisan.SetStopRequest(true);

        this.submission.Cancel();
        this.lottery.Cancel();
        this.shopping.Cancel();
        this.mainStatus = $"主流程失败：{reason}";
        this.log.Warning($"LaLaCraft: 主流程失败：{reason}");
        this.SendWindowsNotification(
            "LaLaCraft 主流程失败",
            reason);
    }

    private void TickMainFlow()
    {
        if (!this.mainRunning)
            return;

        if (this.mainStopPending)
        {
            this.DriveMainStopPending();
            return;
        }

        if (DateTime.UtcNow < this.nextMainActionAt)
            return;

        switch (this.mainPhase)
        {
            case MainPhase.StartCraft:
                this.DriveMainStartCraft();
                break;
            case MainPhase.ReturnToStart:
                this.DriveMainReturnToStart();
                break;
            case MainPhase.Crafting:
                this.DriveMainCrafting();
                break;
            case MainPhase.WaitArtisanStop:
                this.DriveMainWaitArtisanStop();
                break;
            case MainPhase.Submit:
                this.DriveMainSubmit();
                break;
            case MainPhase.WaitSubmit:
                this.DriveMainWaitSubmit();
                break;
            case MainPhase.CheckShopping:
                this.DriveMainCheckShopping();
                break;
            case MainPhase.PrepareShopping:
                this.DriveMainPrepareShopping();
                break;
            case MainPhase.WaitShopping:
                this.DriveMainWaitShopping();
                break;
            case MainPhase.CheckLottery:
                this.DriveMainCheckLottery();
                break;
            case MainPhase.PrepareLottery:
                this.DriveMainPrepareLottery();
                break;
            case MainPhase.WaitLottery:
                this.DriveMainWaitLottery();
                break;
            case MainPhase.CheckProduct:
                this.DriveMainCheckProduct();
                break;
            case MainPhase.Restart:
                this.DriveMainRestart();
                break;
        }
    }

    private void DriveMainStopPending()
    {
        this.UpdateInventory();

        if (this.productCount > this.mainStopBaseline)
        {
            this.artisan.SetStopRequest(true);
            this.mainCraftRequested = false;
            this.StopMainFlow("主流程已停止：Artisan 完成 1 个后停止", false);
            return;
        }

        if (!this.artisan.IsBusy())
        {
            this.mainCraftRequested = false;
            this.StopMainFlow("主流程已停止：Artisan 已结束", false);
            return;
        }

        if (DateTime.UtcNow - this.mainStopRequestedAt > TimeSpan.FromSeconds(300))
        {
            this.artisan.SetStopRequest(true);
            this.mainCraftRequested = false;
            this.StopMainFlow("主流程已停止：等待 Artisan 单件超时，已请求停止", false);
            return;
        }

        this.mainStatus = "等待 Artisan 完成 1 个后停止";
        this.nextMainActionAt = DateTime.UtcNow.AddMilliseconds(300);
    }

    private void DriveMainReturnToStart()
    {
        if (!this.mainStartPosition.HasValue)
        {
            this.SetMainPhase(MainPhase.StartCraft, "未记录起点，直接开始制作", 300);
            return;
        }

        var player = this.objectTable.LocalPlayer;
        if (player is null)
        {
            this.FailMain("角色未加载，无法返回制作起点");
            return;
        }

        var distance = Vector3.Distance(player.Position, this.mainStartPosition.Value);
        if (distance <= 3f)
        {
            if (this.mainReturnVnavStarted)
            {
                this.vnavmesh.Stop();
                this.mainReturnVnavStarted = false;
            }

            this.SetMainPhase(
                MainPhase.StartCraft,
                $"已返回制作起点（{distance:F1} 米），开始制作",
                300);
            return;
        }

        if (!this.mainReturnVnavStarted)
        {
            if (!this.vnavmesh.MoveTo(this.mainStartPosition.Value))
            {
                this.FailMain("vnavmesh 无法导航回制作起点");
                return;
            }

            this.mainReturnVnavStarted = true;
        }

        this.mainStatus = $"正在返回制作起点（{distance:F1} 米）";
        if (this.MainPhaseTimedOut(60))
            this.FailMain("返回制作起点超时");
        else
            this.nextMainActionAt = DateTime.UtcNow.AddMilliseconds(300);
    }

    private void DriveMainStartCraft()
    {
        var product = this.SelectedProduct;
        this.mainReturnVnavStarted = false;
        if (product is null)
        {
            this.FailMain("当前职业未配置产品");
            return;
        }

        if (this.repair.IsRunning)
            return;

        this.UpdateInventory();

        if (this.EquipmentNeedsRepair())
        {
            if (this.mainRepairAttempted)
            {
                this.FailMain("修理后装备耐久仍低于 50%");
                return;
            }

            this.mainRepairAttempted = true;
            this.repair.Start();
            this.mainStatus = "装备耐久低于 50%，自动修理";
            this.nextMainActionAt = DateTime.UtcNow.AddMilliseconds(300);
            return;
        }

        this.mainRepairAttempted = false;

        if (this.freeInventorySlots < MinFreeInventorySlots)
        {
            this.SetMainPhase(
                MainPhase.Submit,
                $"背包空格 {this.freeInventorySlots} < {MinFreeInventorySlots}，提交全部后重新判断",
                300);
            return;
        }

        if (!this.artisan.IsAvailable)
        {
            this.FailMain("Artisan 已卸载");
            return;
        }

        try
        {
            this.artisan.SetStopRequest(false);
            this.artisan.Craft(product.RecipeId, 9999);
            this.mainCraftRequested = true;
            this.mainCraftProgressAt = DateTime.UtcNow;
            this.mainLastCraftProgressCount = this.productCount;
            this.SetMainPhase(
                MainPhase.Crafting,
                $"已请求制作 9999 个 {product.Name}，等待背包空格降至 {this.submitSlotThreshold}",
                0);
            this.log.Information($"LaLaCraft: 请求 Artisan 制作 9999 个 {product.Name}");
        }
        catch (Exception ex)
        {
            this.FailMain($"启动制作失败：{ex.Message}");
        }
    }

    private void DriveMainCrafting()
    {
        this.UpdateInventory();

        var product = this.SelectedProduct;
        if (product is null)
        {
            this.FailMain("当前职业未配置产品");
            return;
        }

        if (!this.artisan.IsAvailable)
        {
            this.FailMain("Artisan 已卸载");
            return;
        }

        var crafted = Math.Max(0, this.productCount - this.mainCycleStartCount);
        this.mainStatus =
            $"{product.Name}：本轮已制作 {crafted}，背包 {this.productCount}，" +
            $"空格 {this.freeInventorySlots}/{this.submitSlotThreshold}";

        if (this.productCount != this.mainLastCraftProgressCount)
        {
            this.mainLastCraftProgressCount = this.productCount;
            this.mainCraftProgressAt = DateTime.UtcNow;
        }

        if (this.freeInventorySlots < MinFreeInventorySlots)
        {
            this.artisan.SetStopRequest(true);
            this.mainCraftRequested = false;
            this.SetMainPhase(
                MainPhase.WaitArtisanStop,
                $"背包空格 {this.freeInventorySlots} < {MinFreeInventorySlots}，正在停止 Artisan 以提交",
                100);
            return;
        }

        if (this.freeInventorySlots <= 0)
        {
            this.FailMain("背包已满，无法继续制作");
            return;
        }

        if (!this.artisan.IsBusy())
        {
            if (this.MainPhaseTimedOut(10))
                this.FailMain("Artisan 没有开始制作或提前停止");
            else
                this.mainStatus = "等待 Artisan 接管主流程制作...";

            return;
        }

        if (DateTime.UtcNow - this.mainCraftProgressAt > TimeSpan.FromMinutes(5))
            this.FailMain("Artisan 制作中，但连续 5 分钟没有产品数量变化");
        else
            this.nextMainActionAt = DateTime.UtcNow.AddMilliseconds(300);
    }

    private void DriveMainWaitArtisanStop()
    {
        if (!this.artisan.IsBusy())
        {
            this.mainCraftRequested = false;
            this.SetMainPhase(MainPhase.Submit, "Artisan 已停止，准备提交收藏品", 300);
            return;
        }

        if (this.MainPhaseTimedOut(30))
            this.FailMain("等待 Artisan 停止超时");
        else
            this.nextMainActionAt = DateTime.UtcNow.AddMilliseconds(300);
    }

    private void DriveMainSubmit()
    {
        if (this.productCount <= 0)
        {
            this.FailMain("背包中没有可提交产品");
            return;
        }

        this.StartMainSubmission();
    }

    private void DriveMainWaitSubmit()
    {
        if (this.submission.IsRunning)
            return;

        if (this.submission.NeedsLottery)
        {
            this.mainHasSubmitted = false;
            this.mainLotteryFromCap = true;
            this.submission.CloseSupplyUi();
            this.SetMainPhase(
                MainPhase.PrepareLottery,
                "好运票已达上限，取消提交并转入抽奖",
                0);
            return;
        }

        if (this.submission.Succeeded)
        {
            this.mainHasSubmitted = true;
            this.DriveMainAfterSubmit();
            return;
        }

        this.FailMain($"收藏品提交失败：{this.submission.Status}");
    }

    private void DriveMainAfterSubmit()
    {
        this.UpdateInventory(true);
        this.skybuildersScrips = ReadSkybuildersScrips();
        this.lottery.RefreshDrawCount();

        var shopItem = this.SelectedShopItem;
        if (this.shoppingScripThreshold > 0 &&
            this.skybuildersScrips >= this.shoppingScripThreshold &&
            shopItem is not null &&
            this.skybuildersScrips >= shopItem.Price)
        {
            this.submission.CloseSupplyUi();
            this.SetMainPhase(
                MainPhase.PrepareShopping,
                $"振兴票 {this.skybuildersScrips} >= 阈值 {this.shoppingScripThreshold} 且 >= 价格 {shopItem.Price}，准备购物",
                0);
            return;
        }

        if (this.lottery.RemainingDraws >= this.lotteryTriggerThreshold)
        {
            this.submission.CloseSupplyUi();
            this.SetMainPhase(
                MainPhase.PrepareLottery,
                $"好运票 {this.lottery.RemainingDraws} >= 阈值 {this.lotteryTriggerThreshold}，准备抽奖",
                0);
            return;
        }

        if (this.productCount > 0)
        {
            this.StartMainSubmission();
            return;
        }

        if (this.mainSubmissionOnly)
        {
            this.submission.CloseSupplyUi();
            this.StopMainFlow("一次性提交完成，背包收藏品已清空", false);
            return;
        }

        this.SetMainPhase(MainPhase.Restart, "背包产品已清空，回到制作", 200);
    }

    private void StartMainSubmission()
    {
        var product = this.SelectedProduct;
        if (product is null)
        {
            this.FailMain("当前职业未配置产品");
            return;
        }

        // 提交前先检查次数；达到阈值则不提交，直接进入抽奖。
        this.lottery.RefreshDrawCount();
        if (this.lottery.RemainingDraws >= this.lotteryTriggerThreshold)
        {
            this.mainHasSubmitted = false;
            this.submission.CloseSupplyUi();
            this.SetMainPhase(
                MainPhase.PrepareLottery,
                $"提交前检测到好运票 {this.lottery.RemainingDraws} >= {this.lotteryTriggerThreshold}，转入抽奖",
                0);
            return;
        }

        this.mainHasSubmitted = this.submission.IsSupplyUiOpen();
        if (this.mainHasSubmitted)
            this.submission.StartRepeat(product, this.achievementTracker.CurrentJobId);
        else
            this.submission.Start(product, this.achievementTracker.CurrentJobId);

        this.SetMainPhase(MainPhase.WaitSubmit, "正在提交收藏品", 0);
    }

    private void DriveMainCheckShopping()
    {
        this.UpdateInventory(true);
        this.skybuildersScrips = ReadSkybuildersScrips();

        if (this.shoppingScripThreshold <= 0 ||
            this.skybuildersScrips < this.shoppingScripThreshold)
        {
            this.SetMainPhase(MainPhase.CheckLottery, "振兴票未达到购物阈值，检查好运票", 300);
            return;
        }

        if (this.SelectedShopItem is null)
        {
            this.SetMainPhase(MainPhase.CheckLottery, "振兴票达到阈值但未配置购物物品，跳过购物", 300);
            return;
        }

        var shopItem = this.SelectedShopItem;
        if (this.skybuildersScrips < shopItem.Price)
        {
            this.SetMainPhase(
                MainPhase.CheckLottery,
                $"振兴票 {this.skybuildersScrips} < 物品价格 {shopItem.Price}，暂不购物",
                300);
            return;
        }

        this.submission.CloseSupplyUi();
        this.SetMainPhase(
            MainPhase.PrepareShopping,
            $"振兴票 {this.skybuildersScrips} >= 阈值 {this.shoppingScripThreshold} 且 >= 价格 {shopItem.Price}，准备购物",
            500);
    }

    private void DriveMainPrepareShopping()
    {
        if (this.submission.IsSupplyUiOpen())
        {
            if (this.MainPhaseTimedOut(3))
                this.FailMain("关闭提交界面超时，无法开始购物");

            this.nextMainActionAt = DateTime.UtcNow.AddMilliseconds(250);
            return;
        }

        var shopItem = this.SelectedShopItem;
        if (shopItem is null)
        {
            this.SetMainPhase(MainPhase.CheckLottery, "购物物品未配置，跳过购物", 300);
            return;
        }

        this.shopping.Start(shopItem);
        this.SetMainPhase(MainPhase.WaitShopping, $"前往艾妮购买 {shopItem.Name}", 300);
    }

    private void DriveMainWaitShopping()
    {
        if (this.shopping.IsRunning)
            return;

        if (!this.shopping.Succeeded)
        {
            this.FailMain($"购物失败：{this.shopping.Status}");
            return;
        }

        this.mainHasSubmitted = false;
        this.SetMainPhase(MainPhase.CheckLottery, "购物完成，检查好运票", 300);
    }

    private void DriveMainCheckLottery()
    {
        this.UpdateInventory(true);
        this.lottery.RefreshDrawCount();
        var draws = this.lottery.RemainingDraws;

        if (draws >= this.lotteryTriggerThreshold)
        {
            this.submission.CloseSupplyUi();
            this.SetMainPhase(
                MainPhase.PrepareLottery,
                $"好运票 {draws} >= 阈值 {this.lotteryTriggerThreshold}，关闭提交界面后前往抽奖 NPC",
                500);
            return;
        }

        this.SetMainPhase(
            MainPhase.CheckProduct,
            draws < 0
                ? "好运票未识别，检查剩余产品"
                : $"好运票 {draws} < 阈值 {this.lotteryTriggerThreshold}，检查剩余产品",
            300);
    }

    private void DriveMainCheckProduct()
    {
        this.UpdateInventory(true);

        if (this.productCount > 0)
        {
            this.mainHasSubmitted = this.submission.IsSupplyUiOpen();
            this.SetMainPhase(
                MainPhase.Submit,
                $"背包还有 {this.productCount} 个产品，继续提交",
                300);
            return;
        }

        if (this.mainSubmissionOnly)
        {
            this.submission.CloseSupplyUi();
            this.StopMainFlow("一次性提交完成，背包收藏品已清空", false);
            return;
        }

        this.SetMainPhase(MainPhase.Restart, "背包产品已清空，回到制作", 500);
    }

    private void DriveMainPrepareLottery()
    {
        if (this.dialogTracker.IsAnyOpenOrClosing("HWDSupply", "Request", "SelectYesno"))
        {
            if (this.MainPhaseTimedOut(5))
                this.FailMain("关闭提交界面或确认框超时，无法前往抽奖 NPC");

            this.nextMainActionAt = DateTime.UtcNow.AddMilliseconds(250);
            return;
        }

        // 从 CheckTerritory → FindNpc → vnavmesh 接近 → 交互开始。
        if (this.mainLotteryFromCap)
        {
            this.mainLotteryFromCap = false;
            this.lottery.StartWithKnownDrawCount(10);
        }
        else
        {
            this.lottery.Start();
        }

        this.SetMainPhase(MainPhase.WaitLottery, "提交界面已关闭，正在寻找并前往抽奖 NPC", 300);
    }

    private void DriveMainWaitLottery()
    {
        if (this.lottery.IsRunning)
            return;

        if (this.lottery.Succeeded)
        {
            this.mainHasSubmitted = false;
            this.SetMainPhase(MainPhase.CheckProduct, "抽奖完成，检查剩余产品", 300);
            return;
        }

        this.FailMain($"抽奖失败：{this.lottery.Status}");
    }

    private void DriveMainRestart()
    {
        this.submission.CloseSupplyUi();
        this.UpdateInventory(true);
        this.mainCycleStartCount = this.productCount;
        this.mainHasSubmitted = false;

        if (this.freeInventorySlots < MinFreeInventorySlots && this.productCount > 0)
        {
            this.SetMainPhase(
                MainPhase.Submit,
                $"背包空格仍为 {this.freeInventorySlots}，先提交现有产品",
                300);
            return;
        }

        this.mainReturnVnavStarted = false;
        this.SetMainPhase(MainPhase.ReturnToStart, "准备返回制作起点", 500);
    }

    private void CheckLotteryDiscard()
    {
        if (this.lottery.IsRunning)
        {
            this.lotteryDiscardHandled = false;
            return;
        }

        if (!this.lottery.Succeeded ||
            this.lotteryDiscardHandled ||
            this.lottery.RemainingDraws != 0)
        {
            return;
        }

        this.lotteryDiscardHandled = true;
        try
        {
            this.commandManager.ProcessCommand("/pdrdiscard 天穹街辣鸡");
            this.log.Information("LaLaCraft: 抽奖次数归零，已调用 /pdrdiscard 天穹街辣鸡");
        }
        catch (Exception ex)
        {
            this.log.Warning(ex, "LaLaCraft: 调用 /pdrdiscard 失败");
        }
    }

    private void CheckMainAchievementStop()
    {
        if (!this.mainRunning || this.mainSubmissionOnly || this.achievementStopNotified)
            return;

        var achievement = this.Achievement;
        if (!achievement.Loaded || achievement.Current >= 500000)
            return;

        var projected = (long)this.productCount * 1000 + achievement.Current;
        if (projected <= 500000)
            return;

        this.achievementStopNotified = true;
        this.SendWindowsNotification(
            "LaLaCraft 主流程停止",
            $"当前成就 {achievement.Current:N0} + 背包产品 {this.productCount:N0} × 1000 " +
            $"= {projected:N0} > 500000，已停止主流程。");
        this.RequestStopMainFlow();
    }

    private void CheckMainCraftingIdle()
    {
        if (!this.mainRunning)
        {
            this.ResetCraftingIdleWatch();
            return;
        }

        if (this.mainPhase is not (MainPhase.StartCraft or MainPhase.ReturnToStart or MainPhase.Crafting))
        {
            this.ResetCraftingIdleWatch();
            return;
        }

        if (this.condition[ConditionFlag.Crafting] ||
            this.condition[ConditionFlag.ExecutingCraftingAction])
        {
            this.ResetCraftingIdleWatch();
            return;
        }

        var now = Environment.TickCount64;
        if (this.craftingIdleStartTick == 0)
            this.craftingIdleStartTick = now;

        if (this.craftingIdleNotified)
            return;

        if ((now - this.craftingIdleStartTick) / 1000 < 120)
            return;

        this.craftingIdleNotified = true;
        this.SendWindowsNotification(
            "LaLaCraft 制作状态提醒",
            "主流程已连续 2 分钟未进入制作状态。");
    }

    private void ResetCraftingIdleWatch()
    {
        this.craftingIdleStartTick = 0;
        this.craftingIdleNotified = false;
    }

    /// <summary>由 Framework.Update 每帧调用；只用于更新本插件显示状态。</summary>
    public void Tick()
    {
        this.dialogTracker.Tick();
        this.achievementTracker.Update();
        this.RefreshProducts();
        this.UpdateInventory();
        this.lottery.RefreshDrawCount();
        this.CheckLotteryDiscard();
        this.CheckMainAchievementStop();
        this.CheckMainCraftingIdle();

        if (this.mainRunning)
            this.TickMainFlow();

        if (this.submission.IsRunning)
        {
            this.StopAutoMove();
            this.StationaryText = "静止计时：提交中";
            this.submission.Tick();
            return;
        }

        if (this.lottery.IsRunning)
        {
            this.StopAutoMove();
            this.StationaryText = "静止计时：抽奖中";
            this.lottery.Tick();
            return;
        }

        if (this.shopping.IsRunning)
        {
            this.StopAutoMove();
            this.StationaryText = "静止计时：购物中";
            this.shopping.Tick();
            return;
        }

        if (this.repair.IsRunning)
        {
            this.StopAutoMove();
            this.StationaryText = "静止计时：修理中";
            this.repair.Tick();
            return;
        }

        if (this.brilliantFlow.IsRunning)
        {
            this.StopAutoMove();
            this.StationaryText = "静止计时：辉煌工具主流程";
            this.brilliantFlow.Tick();
            return;
        }

        if (this.brilliantSubmission.IsRunning)
        {
            this.StopAutoMove();
            this.StationaryText = "静止计时：辉煌工具提交中";
            this.brilliantSubmission.Tick();
            return;
        }

        if (this.mainRunning)
        {
            this.StopAutoMove();
            this.StationaryText = "静止计时：主流程中";
            return;
        }

        this.UpdateStationaryWatch();

        if (!this.running)
            return;

        try
        {
            if (!this.artisan.IsAvailable)
            {
                this.running = false;
                this.Status = "Artisan 已卸载，已停止跟踪";
                return;
            }

            if (this.artisan.IsBusy())
            {
                this.sawBusy = true;
                this.Status = "Artisan 制作中...";
                return;
            }

            var elapsed = DateTime.UtcNow - this.startedAt;

            if (!this.sawBusy)
            {
                if (elapsed.TotalSeconds < 10)
                {
                    this.Status = "等待 Artisan 接管...";
                    return;
                }

                this.running = false;
                this.Status = "Artisan 没有开始制作，请检查材料/职业/配置";
                return;
            }

            if (elapsed.TotalMinutes >= MaxCraftMinutes)
            {
                this.running = false;
                this.Status = "已停止跟踪（超时）；Artisan 未被打断";
                return;
            }

            this.running = false;
            this.Status = "制作结束";
        }
        catch (Exception ex)
        {
            this.log.Error(ex, "轮询 Artisan 状态失败");
            this.running = false;
            this.Status = $"状态异常：{ex.Message}";
        }
    }

    private void UpdateStationaryWatch()
    {
        this.RefreshStationaryMap();

        if (!this.inStationaryMap)
        {
            if (this.autoMoving && !this.movementTest)
            {
                this.StopAutoMove();
                this.ResetStationaryWatch();
                this.StationaryText = "静止计时：不在群岛";
                return;
            }

            if (!this.autoMoving)
            {
                this.ResetStationaryWatch();
                this.StationaryText = "静止计时：不在群岛";
                return;
            }
        }

        var player = this.objectTable.LocalPlayer;
        if (player is null)
        {
            if (this.autoMoving)
                this.StopAutoMove();
            this.ResetStationaryWatch();
            this.StationaryText = "静止计时：角色未加载";
            return;
        }

        if (!this.movementTest && this.IsFisherJob)
        {
            this.UpdateFisherIdleDetector();
            return;
        }

        if (!this.movementTest && !this.IsStationaryJob)
        {
            if (this.autoMoving)
                this.StopAutoMove();

            this.ResetStationaryWatch();
            this.StationaryText = "静止计时：仅采矿工/园艺工";
            return;
        }

        var position = player.Position;

        if (!this.movementTest && !this.IsMountedState)
        {
            if (this.autoMoving)
                this.StopAutoMove();

            this.ResetStationaryWatch();
            this.StationaryText = "静止计时：未上坐骑";
            return;
        }

        if (this.autoMoving)
        {
            this.UpdateAutoMove(position);
            return;
        }

        var now = Environment.TickCount64;

        if (!this.stationaryAnchor.HasValue)
        {
            this.BeginStationaryWindow(position, StationaryNotifySeconds, false);
            return;
        }

        var delta = position - this.stationaryAnchor.Value;
        if (MathF.Abs(delta.X) > StationaryThreshold ||
            MathF.Abs(delta.Y) > StationaryThreshold ||
            MathF.Abs(delta.Z) > StationaryThreshold)
        {
            // 玩家自己移动或传送：取消 5 秒重试，回到正常 90 秒计时。
            this.BeginStationaryWindow(position, StationaryNotifySeconds, false);
            return;
        }

        var elapsed = (now - this.stationaryStartTick) / 1000;
        if (elapsed >= this.stationaryWindowSeconds)
        {
            elapsed = this.stationaryWindowSeconds;

            if (!this.stationaryRetry)
            {
                // 90 秒首次静止触发：不通知，直接开始随机移动。
                this.stationaryRetryCount = 0;
                this.StartAutoMove(position);
                return;
            }

            if (this.stationaryRetryCount >= MaxRetryAttempts)
            {
                // 初始移动后最多 5 次 5 秒重试；第 5 次后仍超时再通知一次。
                this.SendWindowsNotification(
                    "角色静止提醒",
                    $"角色在 5 秒内 X/Y/Z 变化均未超过 {StationaryThreshold:F0}，已连续重试 {MaxRetryAttempts} 次仍失败。");

                this.BeginStationaryWindow(position, StationaryNotifySeconds, false);
                return;
            }

            this.stationaryRetryCount++;
            this.StartAutoMove(position);
            return;
        }

        if (elapsed != this.stationaryShownSecond)
        {
            this.stationaryShownSecond = elapsed;
            var retrySuffix = this.stationaryRetry
                ? $"（重试 {this.stationaryRetryCount}/{MaxRetryAttempts}）"
                : string.Empty;

            this.StationaryText =
                $"静止计时：{elapsed / 60:00}:{elapsed % 60:00} / " +
                $"{this.stationaryWindowSeconds / 60:00}:{this.stationaryWindowSeconds % 60:00}" +
                retrySuffix;
        }
    }

    private void UpdateFisherIdleDetector()
    {
        if (this.autoMoving)
            this.StopAutoMove();

        if (this.IsMountedState)
        {
            this.fisherIdleStartTick = 0;
            this.fisherIdleNotified = false;
            this.StationaryText = "静止计时：坐骑上";
            return;
        }

        if (this.condition[ConditionFlag.Fishing])
        {
            this.fisherIdleStartTick = 0;
            this.fisherIdleNotified = false;
            this.StationaryText = "静止计时：捕鱼中";
            return;
        }

        var now = Environment.TickCount64;
        if (this.fisherIdleStartTick == 0)
            this.fisherIdleStartTick = now;

        if (this.fisherIdleNotified)
        {
            this.StationaryText = "静止计时：捕鱼空闲（已通知）";
            return;
        }

        var elapsed = (now - this.fisherIdleStartTick) / 1000;
        if (elapsed >= 60)
        {
            this.fisherIdleNotified = true;
            this.SendWindowsNotification(
                "捕鱼空闲提醒",
                "捕鱼人已连续 60 秒未进入捕鱼状态。");
            this.StationaryText = "静止计时：捕鱼空闲超时";
            return;
        }

        this.StationaryText =
            $"静止计时：{elapsed / 60:00}:{elapsed % 60:00} / 01:00（捕鱼空闲）";
    }

    private void UpdateAutoMove(Vector3 position)
    {
        var now = Environment.TickCount64;
        var displacement = position - this.autoMoveStart;
        var horizontalDisplacement = new Vector3(displacement.X, 0f, displacement.Z);
        var distance = horizontalDisplacement.Length();
        this.movementTestDistance = distance;

        if (this.movementTest)
            this.movementTestText = $"移动测试：{distance:F1} / {AutoMoveDistance:F0}";

        var reached = distance >= AutoMoveDistance;
        var timedOut = now - this.autoMoveStartTick >= AutoMoveTimeoutMs;
        if (!reached && !timedOut)
            return;

        if (this.movementTest)
        {
            this.FinishMovementTest(distance, reached, reached ? "完成" : "超时");
            return;
        }

        this.StopAutoMove();
        this.BeginStationaryWindow(position, RetryNotifySeconds, true);
    }

    private void FinishMovementTest(float distance, bool reached, string reason)
    {
        this.StopAutoMove();
        this.movementTest = false;
        this.movementTestDistance = distance;
        this.movementTestText =
            $"移动测试：{distance:F1} / {AutoMoveDistance:F0}（{reason}）";
        this.StationaryText = "静止计时：移动测试结束";
    }

    private void StopMovementTest()
    {
        var distance = this.movementTestDistance;
        this.StopAutoMove();
        this.movementTest = false;
        this.movementTestText =
            $"移动测试：已停止 {distance:F1} / {AutoMoveDistance:F0}";
        this.StationaryText = "静止计时：移动测试结束";
    }

    private void StartAutoMove(Vector3 position, bool test = false)
    {
        this.StopAutoMove();

        try
        {
            var target = this.FindRandomMoveTarget(position);
            if (!target.HasValue || !this.vnavmesh.MoveTo(target.Value))
            {
                this.movementTest = false;
                this.movementTestText = "移动测试：没有可用的可行走目标";
                this.BeginStationaryWindow(position, StationaryNotifySeconds, false);
                this.log.Warning("LaLaCraft: vnavmesh 没有可用的移动目标或寻路请求失败");
                return;
            }

            this.autoMoving = true;
            this.autoMoveStartTick = Environment.TickCount64;
            this.autoMoveStart = position;

            this.stationaryAnchor = null;
            this.stationaryShownSecond = -1;
            this.stationaryWindowSeconds = RetryNotifySeconds;
            this.stationaryRetry = true;
            this.StationaryText = test ? "静止计时：移动测试中" : "静止计时：移动中";

            this.log.Information(
                $"LaLaCraft: vnavmesh 随机移动目标 {target.Value}，目标距离 {AutoMoveDistance}" +
                (test ? "（测试）" : string.Empty));
        }
        catch (Exception ex)
        {
            this.StopAutoMove();
            this.movementTest = false;
            this.BeginStationaryWindow(position, StationaryNotifySeconds, false);
            this.log.Error(ex, "LaLaCraft: 启动 vnavmesh 随机移动失败");
        }
    }

    private Vector3? FindRandomMoveTarget(Vector3 origin)
    {
        Vector3? fallback = null;

        for (var attempt = 0; attempt < 8; attempt++)
        {
            var angle = this.random.NextSingle() * MathF.Tau;
            var candidate = origin + new Vector3(
                MathF.Cos(angle) * AutoMoveDistance,
                0f,
                MathF.Sin(angle) * AutoMoveDistance);

            var nearest = this.vnavmesh.FindNearestWalkablePoint(candidate);
            if (!nearest.HasValue)
                continue;

            fallback ??= nearest;
            var delta = nearest.Value - origin;
            if (new Vector2(delta.X, delta.Z).Length() >= AutoMoveDistance * 0.5f)
                return nearest;
        }

        return fallback;
    }

    private void StopAutoMove()
    {
        if (!this.autoMoving && !this.movementTest)
            return;

        this.vnavmesh.Stop();
        this.autoMoving = false;
    }

    private void BeginStationaryWindow(Vector3 position, long seconds, bool retry)
    {
        this.stationaryAnchor = position;
        this.stationaryStartTick = Environment.TickCount64;
        this.stationaryShownSecond = -1;
        this.stationaryWindowSeconds = seconds;
        this.stationaryRetry = retry;

        if (!retry)
            this.stationaryRetryCount = 0;

        var retrySuffix = retry
            ? $"（重试 {this.stationaryRetryCount}/{MaxRetryAttempts}）"
            : string.Empty;

        this.StationaryText =
            $"静止计时：00:00 / {seconds / 60:00}:{seconds % 60:00}{retrySuffix}";
    }

    private void RefreshStationaryMap()
    {
        var territoryId = this.clientState.TerritoryType;
        if (territoryId == this.lastTerritoryId)
            return;

        this.lastTerritoryId = territoryId;
        this.inStationaryMap = false;

        if (territoryId == 0)
            return;

        var territory = this.dataManager.GetExcelSheet<TerritoryType>().GetRow(territoryId);
        var name = territory.PlaceName.Value.Name.ToString();
        this.inStationaryMap = name.Contains("云冠群岛", StringComparison.Ordinal);
    }

    private void ResetStationaryWatch()
    {
        this.stationaryAnchor = null;
        this.stationaryStartTick = 0;
        this.stationaryShownSecond = -1;
        this.stationaryWindowSeconds = StationaryNotifySeconds;
        this.stationaryRetry = false;
        this.stationaryRetryCount = 0;
        this.fisherIdleStartTick = 0;
        this.fisherIdleNotified = false;
    }

    private void SendWindowsNotification(string title, string content)
    {
        if (WindowsNotification.TryShow(title, content, out var error))
        {
            this.log.Information($"LaLaCraft: 已发送 Windows 通知 [{title}]：{content}");
            return;
        }

        this.log.Warning($"LaLaCraft: 发送 Windows 通知失败：{error}");
    }

    private enum MainPhase
    {
        Idle,
        StartCraft,
        ReturnToStart,
        Crafting,
        WaitArtisanStop,
        Submit,
        WaitSubmit,
        CheckShopping,
        PrepareShopping,
        WaitShopping,
        CheckLottery,
        PrepareLottery,
        WaitLottery,
        CheckProduct,
        Restart,
    }
}
