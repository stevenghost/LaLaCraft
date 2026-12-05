using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin.Services;
using Lumina.Excel.Sheets;
using System;
using System.Linq;
using System.Numerics;

namespace LaLaCraft;

internal sealed class BrilliantWindow : Window
{
    private const int FinalMaterialTarget = 60;
    private const int MaterialPerComponent = 2;
    private const int FirstMaterialScripCost = 25;

    private readonly LaLaCraftController controller;
    private readonly IDataManager dataManager;

    private uint cachedJobId = uint.MaxValue;
    private BrilliantItems? cachedItems;
    private string resolveError = string.Empty;
    private int firstRate = 2;
    private int secondRate = 2;
    private int thirdRate = 2;

    public BrilliantWindow(LaLaCraftController controller, IDataManager dataManager)
        : base(
            "辉煌工具###LaLaCraftBrilliant",
            ImGuiWindowFlags.AlwaysAutoResize | ImGuiWindowFlags.NoResize)
    {
        this.controller = controller;
        this.dataManager = dataManager;
    }

    public override void Draw()
    {
        var jobId = this.controller.CurrentJobId;

        if (jobId is < 8 or > 15)
        {
            ImGui.TextUnformatted($"当前职业：{this.controller.CurrentJobName}");
            ImGui.TextDisabled("大地使者辉煌工具通过成就获取，没有加工阶段。");
            return;
        }

        ImGui.TextUnformatted($"辉煌工具 · {this.controller.CurrentJobName}");
        ImGui.TextDisabled("兑换倍率按收藏价值计算");

        ImGui.SetNextItemWidth(42);
        if (ImGui.InputInt("##brilliant-rate-1", ref this.firstRate))
            this.firstRate = Math.Clamp(this.firstRate, 1, 2);
        ImGui.SameLine();
        ImGui.TextDisabled("/");
        ImGui.SameLine();
        ImGui.SetNextItemWidth(42);
        if (ImGui.InputInt("##brilliant-rate-2", ref this.secondRate))
            this.secondRate = Math.Clamp(this.secondRate, 1, 2);
        ImGui.SameLine();
        ImGui.TextDisabled("/");
        ImGui.SameLine();
        ImGui.SetNextItemWidth(42);
        if (ImGui.InputInt("##brilliant-rate-3", ref this.thirdRate))
            this.thirdRate = Math.Clamp(this.thirdRate, 1, 2);
        ImGui.SameLine();
        ImGui.TextDisabled("第一/第二/第三次倍率");

        ImGui.Spacing();

        var items = this.GetItems(jobId);
        if (items is null)
        {
            ImGui.TextWrapped($"辉煌工具物品解析失败：{this.resolveError}");
            return;
        }

        var m1 = this.Count(items.FirstMaterialId);
        var c1 = this.Count(items.FirstComponentId);
        var m2 = this.Count(items.SecondMaterialId);
        var c2 = this.Count(items.SecondComponentId);
        var m3 = this.Count(items.ThirdMaterialId);
        var c3 = this.Count(items.ThirdComponentId);
        var mf = this.Count(items.FinalMaterialId);

        var needFinal = Math.Max(0, FinalMaterialTarget - mf);
        var needC3 = Math.Max(0, CeilDiv(needFinal, this.thirdRate) - c3);
        var needM3 = Math.Max(0, needC3 * MaterialPerComponent - m3);
        var needC2 = Math.Max(0, CeilDiv(needM3, this.secondRate) - c2);
        var needM2 = Math.Max(0, needC2 * MaterialPerComponent - m2);
        var needC1 = Math.Max(0, CeilDiv(needM2, this.firstRate) - c1);
        var needM1 = Math.Max(0, needC1 - m1);
        var needScrips = needM1 * FirstMaterialScripCost;
        var secondMaterialTarget = needC2 * MaterialPerComponent;
        var availableSecondMaterials = m2 + ((m1 + c1) * this.firstRate);
        var secondMaterialGap = Math.Max(0, secondMaterialTarget - availableSecondMaterials);

        this.DrawCompactCard(
            m1,
            c1,
            m2,
            c2,
            m3,
            c3,
            mf,
            needC3,
            needC2,
            needC1,
            needM3,
            needM2,
            needM1,
            needFinal,
            secondMaterialTarget,
            availableSecondMaterials,
            secondMaterialGap,
            needScrips);

        ImGui.Spacing();

        if (ImGui.Button(
                this.controller.IsBrilliantFlowRunning ? "停止主流程" : "开始主流程",
                new Vector2(120, 32)))
        {
            this.controller.ToggleBrilliantFlow();
        }

        ImGui.SameLine();
        var flowText = this.controller.BrilliantFlowStatus;
        if (flowText == "主流程空闲")
            flowText = "第一次 → 第二次 → 第三次 → 最终素材 60";
        ImGui.TextWrapped(flowText);

        if (!this.controller.IsBrilliantFlowRunning)
        {
            if (ImGui.Button("做5次并提交", new Vector2(120, 28)))
                this.controller.ToggleBrilliantQuickTest(5);

            ImGui.SameLine();
            ImGui.TextDisabled("仅第二次部件：最多制作 5 个，然后提交最多 5 个");
        }

        ImGui.Spacing();

        var submitId = 0u;
        var submitName = string.Empty;
        var submitStage = 0;
        if (c1 > 0)
        {
            submitId = items.FirstComponentId;
            submitName = "第一次加工部件";
            submitStage = 1;
        }
        else if (c2 > 0)
        {
            submitId = items.SecondComponentId;
            submitName = "第二次加工部件";
            submitStage = 2;
        }
        else if (c3 > 0)
        {
            submitId = items.ThirdComponentId;
            submitName = "第三次加工部件";
            submitStage = 3;
        }

        if (submitId == 0)
        {
            ImGui.TextDisabled("背包没有可提交的辉煌工具加工部件");
            return;
        }

        if (ImGui.Button(
                this.controller.IsBrilliantSubmitting ? "取消提交" : "提交测试",
                new Vector2(120, 32)))
        {
            this.controller.ToggleBrilliantSubmission(submitId, submitName, submitStage, 1);
        }

        ImGui.SameLine();

        if (ImGui.Button(
                this.controller.IsBrilliantSubmitting ? "取消批量" : "提交5个",
                new Vector2(120, 32)))
        {
            this.controller.ToggleBrilliantSubmission(submitId, submitName, submitStage, 5);
        }

        ImGui.SameLine();
        ImGui.TextWrapped(
            this.controller.IsBrilliantSubmitting
                ? this.controller.BrilliantSubmissionStatus
                : $"单次：{submitName} × 1；批量：× 5");
    }

    private void DrawCompactCard(
        int m1,
        int c1,
        int m2,
        int c2,
        int m3,
        int c3,
        int mf,
        int needC3,
        int needC2,
        int needC1,
        int needM3,
        int needM2,
        int needM1,
        int needFinal,
        int secondMaterialTarget,
        int availableSecondMaterials,
        int secondMaterialGap,
        int needScrips)
    {
        ImGui.BeginChild("##brilliant-card", new Vector2(520, 196), true);

        if (ImGui.BeginTable(
                "##brilliant-table",
                5,
                ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersInnerH))
        {
            ImGui.TableSetupColumn("阶段", ImGuiTableColumnFlags.WidthFixed, 64);
            ImGui.TableSetupColumn("素材", ImGuiTableColumnFlags.WidthFixed, 70);
            ImGui.TableSetupColumn("部件", ImGuiTableColumnFlags.WidthFixed, 60);
            ImGui.TableSetupColumn("还需部件", ImGuiTableColumnFlags.WidthFixed, 80);
            ImGui.TableSetupColumn("素材缺口", ImGuiTableColumnFlags.WidthStretch);
            ImGui.TableHeadersRow();

            DrawRow("最终", $"{mf} / {FinalMaterialTarget}", "-", "-", needFinal.ToString());
            DrawRow("第三次", m3.ToString(), c3.ToString(), needC3.ToString(), needM3.ToString());
            DrawRow("第二次", m2.ToString(), c2.ToString(), needC2.ToString(), needM2.ToString());
            DrawRow("第一次", m1.ToString(), c1.ToString(), needC1.ToString(), needM1.ToString());

            ImGui.EndTable();
        }

        ImGui.Separator();
        ImGui.TextUnformatted(
            $"第二次素材：目标 {secondMaterialTarget}，现有/可转化 {availableSecondMaterials}，缺口 {secondMaterialGap}");
        ImGui.TextUnformatted($"第一次素材折算：{needM1} 个 / 约 {needScrips} 巧手紫票");

        ImGui.EndChild();
    }

    private static void DrawRow(
        string stage,
        string material,
        string component,
        string needComponents,
        string needMaterials)
    {
        ImGui.TableNextRow();
        ImGui.TableNextColumn();
        ImGui.TextUnformatted(stage);
        ImGui.TableNextColumn();
        ImGui.TextUnformatted(material);
        ImGui.TableNextColumn();
        ImGui.TextUnformatted(component);
        ImGui.TableNextColumn();
        ImGui.TextUnformatted(needComponents);
        ImGui.TableNextColumn();
        ImGui.TextUnformatted(needMaterials);
    }

    private int Count(uint itemId) => itemId == 0 ? 0 : this.controller.CountItemInBags(itemId);

    private BrilliantItems? GetItems(uint jobId)
    {
        if (jobId == this.cachedJobId)
            return this.cachedItems;

        this.cachedJobId = jobId;
        var suffix = jobId switch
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

        var sheet = this.dataManager.GetExcelSheet<Item>();        var firstMaterial = FindItem(sheet, $"辉煌工具的第一次加工素材：{suffix}");
        var firstComponent = FindItem(sheet, $"辉煌工具的第一次加工部件：{suffix}");
        var secondMaterial = FindItem(sheet, $"辉煌工具的第二次加工素材：{suffix}");
        var secondComponent = FindItem(sheet, $"辉煌工具的第二次加工部件：{suffix}");
        var thirdMaterial = FindItem(sheet, $"辉煌工具的第三次加工素材：{suffix}");
        var thirdComponent = FindItem(sheet, $"辉煌工具的第三次加工部件：{suffix}");
        var finalMaterial = FindItem(sheet, $"辉煌工具的最终加工素材：{suffix}");

        if (firstMaterial == 0 || firstComponent == 0 ||
            secondMaterial == 0 || secondComponent == 0 ||
            thirdMaterial == 0 || thirdComponent == 0 ||
            finalMaterial == 0)
        {
            this.resolveError = $"未找到 {suffix} 的辉煌工具物品";
            this.cachedItems = null;
            return null;
        }

        this.cachedItems = new BrilliantItems(
            firstMaterial,
            firstComponent,
            secondMaterial,
            secondComponent,
            thirdMaterial,
            thirdComponent,
            finalMaterial);
        return this.cachedItems;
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

    private static int CeilDiv(int value, int divisor) =>
        divisor <= 0 ? 0 : (value + divisor - 1) / divisor;

    private sealed record BrilliantItems(
        uint FirstMaterialId,
        uint FirstComponentId,
        uint SecondMaterialId,
        uint SecondComponentId,
        uint ThirdMaterialId,
        uint ThirdComponentId,
        uint FinalMaterialId);
}
