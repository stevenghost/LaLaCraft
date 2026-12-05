using Dalamud.Plugin.Services;
using Lumina.Excel.Sheets;
using System;

namespace LaLaCraft;

/// <summary>
/// 辉煌工具主流程：第一次 → 第二次 → 第三次 → 最终素材 60。
/// 每阶段只在缺口存在时制作部件，然后提交该阶段全部部件。
/// </summary>
internal sealed class BrilliantFlow
{
    private const int FinalMaterialTarget = 60;
    private const int MaterialPerComponent = 2;
    private const int MaxCraftMinutes = 5;

    private enum Phase
    {
        Idle,
        CheckStage,
        Crafting,
        Submitting,
        Done,
        Failed,
    }

    private readonly LaLaCraftController controller;
    private readonly BrilliantSubmission submission;
    private readonly IDataManager dataManager;
    private readonly IPluginLog log;

    private Phase phase;
    private DateTime nextActionAt;
    private DateTime phaseStartedAt;
    private int stage;
    private int craftBaseline;
    private int craftTarget;
    private int lastCraftCount;
    private int submitCount;
    private bool quickMode;
    private int quickMaxCrafts;
    private bool cancelPending;
    private bool preSubmitMode;
    private BrilliantItems? items;
    private uint jobId;

    public BrilliantFlow(
        LaLaCraftController controller,
        BrilliantSubmission submission,
        IDataManager dataManager,
        IPluginLog log)
    {
        this.controller = controller;
        this.submission = submission;
        this.dataManager = dataManager;
        this.log = log;
    }

    public bool IsRunning => this.phase is not (Phase.Idle or Phase.Done or Phase.Failed);

    public string Status { get; private set; } = "主流程空闲";

    public void Start()
    {
        if (this.IsRunning)
            return;

        this.jobId = this.controller.CurrentJobId;
        if (this.jobId is < 8 or > 15)
        {
            this.Fail("当前职业不是能工巧匠");
            return;
        }

        this.items = this.ResolveItems(this.jobId);
        if (this.items is null)
        {
            this.Fail("辉煌工具物品或配方解析失败");
            return;
        }

        this.preSubmitMode = false;
        this.quickMode = false;
        this.stage = 1;
        this.cancelPending = false;

        var c1 = Count(this.items.FirstComponentId);
        var c2 = Count(this.items.SecondComponentId);
        var c3 = Count(this.items.ThirdComponentId);
        var total = c1 + c2 + c3;
        if (total > 0)
        {
            var (itemId, itemName, stage) = c1 > 0
                ? (this.items.FirstComponentId, "第一次加工部件", 1)
                : c2 > 0
                    ? (this.items.SecondComponentId, "第二次加工部件", 2)
                    : (this.items.ThirdComponentId, "第三次加工部件", 3);

            this.preSubmitMode = true;
            this.submission.Start(
                itemId,
                itemName,
                stage,
                this.jobId,
                total,
                this.items.FirstMaterialId,
                this.items.SecondMaterialId,
                this.items.ThirdMaterialId,
                this.items.FinalMaterialId);
            this.phase = Phase.Submitting;
            this.nextActionAt = DateTime.UtcNow.AddMilliseconds(150);
            this.Status = $"启动前先提交现有部件：第一次 {c1} / 第二次 {c2} / 第三次 {c3}";
            this.log.Information($"LaLaCraft: {this.Status}");
            return;
        }

        this.phase = Phase.CheckStage;
        this.nextActionAt = DateTime.UtcNow;
        this.Status = "主流程启动，检查第一次部件";
        this.log.Information("LaLaCraft: 辉煌工具主流程启动");
    }

    public void StartQuickTest(int maxCrafts)
    {
        if (this.IsRunning)
            return;

        this.jobId = this.controller.CurrentJobId;
        if (this.jobId is < 8 or > 15)
        {
            this.Fail("当前职业不是能工巧匠");
            return;
        }

        this.items = this.ResolveItems(this.jobId);
        if (this.items is null)
        {
            this.Fail("辉煌工具物品或配方解析失败");
            return;
        }

        this.quickMode = true;
        this.quickMaxCrafts = Math.Max(1, maxCrafts);
        this.cancelPending = false;
        this.preSubmitMode = false;
        this.stage = 3;
        this.phase = Phase.CheckStage;
        this.nextActionAt = DateTime.UtcNow;
        this.Status = $"测试启动：最多制作 {this.quickMaxCrafts} 个第三次部件并提交";
        this.log.Information($"LaLaCraft: {this.Status}");
    }

    public void Cancel()
    {
        if (this.submission.IsRunning)
            this.submission.Cancel();

        // 制作中不打断 Artisan：等它空闲后再真正停止。
        if (this.phase == Phase.Crafting && this.controller.IsArtisanBusy)
        {
            this.cancelPending = true;
            this.Status = "等待 Artisan 完成当前制作后停止";
            this.nextActionAt = DateTime.UtcNow.AddMilliseconds(300);
            return;
        }

        this.cancelPending = false;
        this.phase = Phase.Idle;
        this.Status = "主流程已取消";
    }

    public void Tick()
    {
        if (!this.IsRunning)
            return;

        if (this.cancelPending)
        {
            if (this.controller.IsArtisanBusy)
            {
                this.Status = "等待 Artisan 完成当前制作后停止";
                this.nextActionAt = DateTime.UtcNow.AddMilliseconds(300);
                return;
            }

            this.cancelPending = false;
            this.phase = Phase.Idle;
            this.Status = "主流程已停止（Artisan 已完成）";
            this.log.Information("LaLaCraft: 辉煌工具主流程停止，Artisan 已完成当前制作");
            return;
        }

        if (DateTime.UtcNow < this.nextActionAt)
            return;

        switch (this.phase)
        {
            case Phase.CheckStage:
                this.CheckStage();
                break;
            case Phase.Crafting:
                this.DriveCrafting();
                break;
            case Phase.Submitting:
                this.submission.Tick();
                if (!this.submission.IsRunning)
                    this.CompleteSubmission();
                else
                    this.nextActionAt = DateTime.UtcNow.AddMilliseconds(150);
                break;
        }
    }

    private void CheckStage()
    {
        if (this.items is null)
        {
            this.Fail("辉煌工具物品未解析");
            return;
        }

        if (this.quickMode)
        {
            this.QuickCheck();
            return;
        }

        var mf = Count(this.items.FinalMaterialId);
        if (mf >= FinalMaterialTarget)
        {
            this.phase = Phase.Done;
            this.Status = $"主流程完成：最终素材 {mf}/{FinalMaterialTarget}";
            this.log.Information($"LaLaCraft: {this.Status}");
            WindowsNotification.TryShow(
                "LaLaCraft 辉煌工具完成",
                $"{this.controller.CurrentJobName} 最终素材已达到 {mf}/{FinalMaterialTarget}",
                out _);
            return;
        }

        if (this.stage > 3)
        {
            // 第三阶段提交后最终素材仍不足，回到第一阶段重新计算。
            this.stage = 1;
        }

        var plan = this.BuildPlan();
        var label = StageName(this.stage);
        var need = this.stage switch
        {
            1 => plan.NeedC1,
            2 => plan.NeedC2,
            3 => plan.NeedC3,
            _ => 0,
        };

        if (need <= 0)
        {
            this.StartSubmit($"第{label}次部件已满足，提交全部");
            return;
        }

        var missingMaterial = this.stage switch
        {
            1 => Math.Max(0, need - Count(this.items.FirstMaterialId)),
            2 => Math.Max(0, need * MaterialPerComponent - Count(this.items.SecondMaterialId)),
            3 => Math.Max(0, need * MaterialPerComponent - Count(this.items.ThirdMaterialId)),
            _ => 0,
        };

        if (missingMaterial > 0)
        {
            var materialName = this.stage switch
            {
                1 => "第一次加工素材",
                2 => "第二次加工素材",
                3 => "第三次加工素材",
                _ => "加工素材",
            };
            this.Fail($"第{label}次加工素材不足：还需 {missingMaterial} 个，已停止");
            return;
        }

        var recipe = this.stage switch
        {
            1 => this.items.FirstRecipeId,
            2 => this.items.SecondRecipeId,
            3 => this.items.ThirdRecipeId,
            _ => (ushort)0,
        };
        var componentId = this.stage switch
        {
            1 => this.items.FirstComponentId,
            2 => this.items.SecondComponentId,
            3 => this.items.ThirdComponentId,
            _ => 0u,
        };

        if (recipe == 0 || componentId == 0)
        {
            this.Fail($"第{label}次部件配方未找到");
            return;
        }

        if (!this.controller.TryStartBrilliantCraft(recipe, need, out var craftError))
        {
            this.Fail(craftError);
            return;
        }

        this.craftBaseline = Count(componentId);
        this.craftTarget = this.craftBaseline + need;
        this.lastCraftCount = this.craftBaseline;
        this.phase = Phase.Crafting;
        this.phaseStartedAt = DateTime.UtcNow;
        this.nextActionAt = DateTime.UtcNow.AddMilliseconds(500);
        this.Status =
            $"第{label}次：制作 {need} 个（现有 {this.craftBaseline}），素材已检查";
    }

    private void QuickCheck()
    {
        if (this.items is null)
        {
            this.Fail("辉煌工具物品未解析");
            return;
        }

        var availableMaterial = Count(this.items.ThirdMaterialId);
        var craftCount = Math.Min(this.quickMaxCrafts, availableMaterial / MaterialPerComponent);
        if (craftCount <= 0)
        {
            this.Fail(
                $"第三次加工素材不足：现有 {availableMaterial}，每件需要 {MaterialPerComponent} 个，无法制作测试部件");
            return;
        }

        if (!this.controller.TryStartBrilliantCraft(
                this.items.ThirdRecipeId,
                craftCount,
                out var craftError))
        {
            this.Fail(craftError);
            return;
        }

        this.craftBaseline = Count(this.items.ThirdComponentId);
        this.craftTarget = this.craftBaseline + craftCount;
        this.lastCraftCount = this.craftBaseline;
        this.phase = Phase.Crafting;
        this.phaseStartedAt = DateTime.UtcNow;
        this.nextActionAt = DateTime.UtcNow.AddMilliseconds(500);
        this.Status =
            $"测试：制作 {craftCount} 个第三次部件（素材 {availableMaterial}）";
    }

    private void DriveCrafting()
    {
        if (this.items is null)
        {
            this.Fail("辉煌工具物品未解析");
            return;
        }

        if (!this.controller.ArtisanAvailable)
        {
            this.Fail("Artisan 未安装或未启用");
            return;
        }

        var componentId = this.stage switch
        {
            1 => this.items.FirstComponentId,
            2 => this.items.SecondComponentId,
            3 => this.items.ThirdComponentId,
            _ => 0u,
        };
        var current = Count(componentId);
        if (current > this.lastCraftCount)
        {
            this.lastCraftCount = current;
            this.phaseStartedAt = DateTime.UtcNow;
        }

        var busy = this.controller.IsArtisanBusy;
        this.Status =
            $"第{StageName(this.stage)}次制作中：{current}/{this.craftTarget}，Artisan {(busy ? "忙碌" : "空闲")}";

        if (current >= this.craftTarget && !busy)
        {
            this.StartSubmit($"第{StageName(this.stage)}次部件制作完成，提交全部");
            return;
        }

        if (!busy && current > this.craftBaseline)
        {
            // Artisan 已结束但仍未达到目标，交给提交阶段，避免永久等待。
            this.StartSubmit($"第{StageName(this.stage)}次制作结束，提交现有部件");
            return;
        }

        if (DateTime.UtcNow - this.phaseStartedAt > TimeSpan.FromMinutes(MaxCraftMinutes))
        {
            this.Fail($"第{StageName(this.stage)}次制作连续 {MaxCraftMinutes} 分钟没有新成品");
            return;
        }

        this.nextActionAt = DateTime.UtcNow.AddMilliseconds(500);
    }

    private void StartSubmit(string status)
    {
        if (this.items is null)
        {
            this.Fail("辉煌工具物品未解析");
            return;
        }

        var (itemId, itemName) = this.stage switch
        {
            1 => (this.items.FirstComponentId, "第一次加工部件"),
            2 => (this.items.SecondComponentId, "第二次加工部件"),
            3 => (this.items.ThirdComponentId, "第三次加工部件"),
            _ => (0u, string.Empty),
        };
        this.submitCount = Count(itemId);
        if (this.submitCount <= 0)
        {
            if (this.quickMode)
            {
                this.Fail("测试没有可提交的部件");
                return;
            }

            this.stage++;
            this.phase = Phase.CheckStage;
            this.nextActionAt = DateTime.UtcNow;
            this.Status = "当前阶段没有可提交部件，进入下一阶段";
            return;
        }

        if (this.quickMode)
            this.submitCount = Math.Min(this.submitCount, this.quickMaxCrafts);

        this.submission.Start(
            itemId,
            itemName,
            this.stage,
            this.jobId,
            this.submitCount,
            this.items.FirstMaterialId,
            this.items.SecondMaterialId,
            this.items.ThirdMaterialId,
            this.items.FinalMaterialId);
        this.phase = Phase.Submitting;
        this.phaseStartedAt = DateTime.UtcNow;
        this.nextActionAt = DateTime.UtcNow.AddMilliseconds(150);
        this.Status = $"{status}：{itemName} × {this.submitCount}";
    }

    private void CompleteSubmission()
    {
        if (!this.submission.Succeeded)
        {
            this.Fail(this.submission.Status);
            return;
        }

        if (this.preSubmitMode)
        {
            this.preSubmitMode = false;
            this.stage = 1;
            this.phase = Phase.CheckStage;
            this.nextActionAt = DateTime.UtcNow;
            this.Status = "现有部件提交完成，从头开始主流程";
            this.log.Information($"LaLaCraft: {this.Status}");
            return;
        }

        if (this.quickMode)
        {
            this.phase = Phase.Done;
            var detected = this.submission.SubmittedStage > 0
                ? $"，检测为第{this.submission.SubmittedStage}次部件"
                : string.Empty;
            this.Status =
                $"测试完成：制作 {this.craftTarget - this.craftBaseline} 个，提交 {this.submitCount} 个{detected}";
            this.log.Information($"LaLaCraft: {this.Status}");
            return;
        }

        var submittedStage = this.submission.SubmittedStage;
        if (submittedStage > 0)
            this.log.Information(
                $"LaLaCraft: 本次实际检测为第{submittedStage}次部件");

        // 主流程严格按第一次 → 第二次 → 第三次推进，不按检测结果跳跃。
        this.stage++;
        this.phase = Phase.CheckStage;
        this.nextActionAt = DateTime.UtcNow;
        this.Status = submittedStage > 0
            ? $"第{StageName(this.stage - 1)}阶段提交完成（检测到第{StageName(submittedStage)}次部件），检查下一阶段"
            : $"第{StageName(this.stage - 1)}阶段提交完成，检查下一阶段";
    }

    private Plan BuildPlan()
    {
        if (this.items is null)
            return new Plan(0, 0, 0);

        var mf = Count(this.items.FinalMaterialId);
        var c1 = Count(this.items.FirstComponentId);
        var c2 = Count(this.items.SecondComponentId);
        var c3 = Count(this.items.ThirdComponentId);
        var m2 = Count(this.items.SecondMaterialId);
        var m3 = Count(this.items.ThirdMaterialId);

        var needFinal = Math.Max(0, FinalMaterialTarget - mf);
        var needC3 = Math.Max(0, CeilDiv(needFinal, 2) - c3);
        var needM3 = Math.Max(0, needC3 * MaterialPerComponent - m3);
        var needC2 = Math.Max(0, CeilDiv(needM3, 2) - c2);
        var needM2 = Math.Max(0, needC2 * MaterialPerComponent - m2);
        var needC1 = Math.Max(0, CeilDiv(needM2, 2) - c1);
        return new Plan(needC1, needC2, needC3);
    }

    private BrilliantItems? ResolveItems(uint targetJobId)
    {
        var suffix = targetJobId switch
        {
            8 => "刻木",
            9 => "锻冶",
            10 => "铸甲",
            11 => "雕金",
            12 => "制革",
            13 => "裁缝",
            14 => "炼金",
            15 => "烹调",
            _ => string.Empty,
        };
        if (string.IsNullOrEmpty(suffix))
            return null;

        var items = this.dataManager.GetExcelSheet<Item>();
        var recipes = this.dataManager.GetExcelSheet<Recipe>();
        var firstMaterial = FindItem(items, $"辉煌工具的第一次加工素材：{suffix}");
        var firstComponent = FindItem(items, $"辉煌工具的第一次加工部件：{suffix}");
        var secondMaterial = FindItem(items, $"辉煌工具的第二次加工素材：{suffix}");
        var secondComponent = FindItem(items, $"辉煌工具的第二次加工部件：{suffix}");
        var thirdMaterial = FindItem(items, $"辉煌工具的第三次加工素材：{suffix}");
        var thirdComponent = FindItem(items, $"辉煌工具的第三次加工部件：{suffix}");
        var finalMaterial = FindItem(items, $"辉煌工具的最终加工素材：{suffix}");

        if (firstMaterial == 0 || firstComponent == 0 ||
            secondMaterial == 0 || secondComponent == 0 ||
            thirdMaterial == 0 || thirdComponent == 0 || finalMaterial == 0)
            return null;

        var firstRecipe = FindRecipe(recipes, firstComponent);
        var secondRecipe = FindRecipe(recipes, secondComponent);
        var thirdRecipe = FindRecipe(recipes, thirdComponent);
        if (firstRecipe == 0 || secondRecipe == 0 || thirdRecipe == 0)
            return null;

        return new BrilliantItems(
            firstMaterial,
            firstComponent,
            firstRecipe,
            secondMaterial,
            secondComponent,
            secondRecipe,
            thirdMaterial,
            thirdComponent,
            thirdRecipe,
            finalMaterial);
    }

    private static uint FindItem(Lumina.Excel.ExcelSheet<Item> sheet, string name)
    {
        foreach (var row in sheet)
        {
            if (string.Equals(row.Name.ToString(), name, StringComparison.Ordinal))
                return row.RowId;
        }

        return 0;
    }

    private static ushort FindRecipe(Lumina.Excel.ExcelSheet<Recipe> sheet, uint itemId)
    {
        foreach (var row in sheet)
        {
            if (row.ItemResult.RowId == itemId)
                return (ushort)row.RowId;
        }

        return 0;
    }

    private int Count(uint itemId) => itemId == 0 ? 0 : this.controller.CountItemInBags(itemId);

    private static int CeilDiv(int value, int divisor) =>
        divisor <= 0 ? 0 : (value + divisor - 1) / divisor;

    private static string StageName(int value) => value switch
    {
        1 => "一",
        2 => "二",
        3 => "三",
        _ => value.ToString(),
    };

    private void Fail(string status)
    {
        var fromSubmission = this.phase == Phase.Submitting;
        this.phase = Phase.Failed;
        this.Status = status;
        this.log.Warning($"LaLaCraft: 辉煌工具主流程停止：{status}");
        if (!fromSubmission)
        {
            WindowsNotification.TryShow(
                "LaLaCraft 辉煌工具主流程失败",
                status,
                out _);
        }
    }

    private readonly record struct Plan(int NeedC1, int NeedC2, int NeedC3);

    private sealed record BrilliantItems(
        uint FirstMaterialId,
        uint FirstComponentId,
        ushort FirstRecipeId,
        uint SecondMaterialId,
        uint SecondComponentId,
        ushort SecondRecipeId,
        uint ThirdMaterialId,
        uint ThirdComponentId,
        ushort ThirdRecipeId,
        uint FinalMaterialId);
}
