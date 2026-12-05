using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Windowing;
using System;
using System.Numerics;

namespace LaLaCraft;

internal sealed class MainWindow : Window
{
    private const float ProgressBarWidth = 460f;

    private readonly LaLaCraftController controller;

    public MainWindow(LaLaCraftController controller)
        : base(
            "LaLaCraft###LaLaCraftMain",
            ImGuiWindowFlags.AlwaysAutoResize | ImGuiWindowFlags.NoResize)
    {
        this.controller = controller;
    }

    public override void Draw()
    {
        var products = this.controller.Products;
        if (products.Count == 0)
        {
            ImGui.TextDisabled("当前职业产品：未配置");
        }
        else
        {
            ImGui.TextUnformatted(this.controller.ItemName);

            if (products.Count > 1)
            {
                ImGui.TextDisabled("当前职业产品：");
                ImGui.SameLine();
                ImGui.SetNextItemWidth(250);
                if (ImGui.BeginCombo("##fcraft-product", this.controller.ItemName))
                {
                    for (var i = 0; i < products.Count; i++)
                    {
                        if (ImGui.Selectable(products[i].Name, i == this.controller.SelectedProductIndex))
                            this.controller.SelectProduct(i);
                    }

                    ImGui.EndCombo();
                }
            }

            ImGui.TextDisabled(
                $"物品 ID {this.controller.SelectedItemId} / 配方 ID {this.controller.SelectedRecipeId}");
            ImGui.TextUnformatted(
                $"背包产品：{this.controller.ProductCount}  剩余背包格：{this.controller.FreeInventorySlots}");
        }

        ImGui.Separator();

        var position = this.controller.PlayerPosition;
        if (position.HasValue)
        {
            var p = position.Value;
            ImGui.TextUnformatted($"当前坐标：X {p.X:F2}  Y {p.Y:F2}  Z {p.Z:F2}");
        }
        else
        {
            ImGui.TextDisabled("当前坐标：角色未加载");
        }

        ImGui.TextDisabled(this.controller.StationaryText);
        ImGui.TextDisabled($"角色状态：{this.controller.CharacterStateText}");

        ImGui.Separator();

        var achievement = this.controller.Achievement;
        ImGui.TextUnformatted($"当前职业：{achievement.JobName}");

        if (!achievement.Supported)
        {
            ImGui.TextDisabled("制作 & 采集：当前职业没有对应的天穹街大师成就");
        }
        else
        {
            ImGui.TextDisabled($"制作 & 采集 · {achievement.AchievementName}");

            if (achievement.Loaded)
            {
                ImGui.ProgressBar(
                    achievement.Progress,
                    new Vector2(ProgressBarWidth, 20),
                    string.Empty);

                var progressText = $"{achievement.Current:N0} / {achievement.Max:N0}";
                var progressTextWidth = ImGui.CalcTextSize(progressText).X;
                ImGui.SetCursorPosX(
                    ImGui.GetCursorPosX() + Math.Max(0f, (ProgressBarWidth - progressTextWidth) * 0.5f));
                ImGui.TextUnformatted(progressText);
            }
            else
            {
                ImGui.TextDisabled("成就进度读取中...");
            }
        }

        ImGui.Separator();

        ImGui.TextUnformatted($"状态：{this.controller.Status}");
        ImGui.TextUnformatted(
            $"Artisan：{(this.controller.ArtisanAvailable ? "已连接" : "未安装或未启用")}");
        ImGui.TextUnformatted(
            $"天穹街振兴票：{this.controller.SkybuildersScrips} / 10000");

        ImGui.Spacing();

        ImGui.BeginDisabled(this.controller.IsMainRunning);
        if (ImGui.Button("开始主流程", new Vector2(120, 32)))
            this.controller.ToggleMainFlow();
        ImGui.EndDisabled();

        ImGui.SameLine();

        ImGui.BeginDisabled(!this.controller.IsMainRunning);
        if (ImGui.Button("停止主流程", new Vector2(120, 32)))
            this.controller.RequestStopMainFlow();
        ImGui.EndDisabled();

        ImGui.SameLine();
        ImGui.TextWrapped(this.controller.MainStatus);

        ImGui.Separator();
        ImGui.TextUnformatted("阈值设置");

        var submitSlots = this.controller.SubmitSlotThreshold;
        ImGui.SetNextItemWidth(100);
        if (ImGui.InputInt("##submit-slot-threshold", ref submitSlots))
            this.controller.SetSubmitSlotThreshold(submitSlots);

        ImGui.SameLine();
        ImGui.TextUnformatted("提交空格阈值");

        var shoppingThreshold = this.controller.ShoppingScripThreshold;
        ImGui.SetNextItemWidth(100);
        if (ImGui.InputInt("##shopping-scrip-threshold", ref shoppingThreshold))
            this.controller.SetShoppingScripThreshold(shoppingThreshold);

        ImGui.SameLine();
        ImGui.TextUnformatted("购物触发振兴票阈值（0=关闭）");

        var lotteryThreshold = this.controller.LotteryTriggerThreshold;
        ImGui.SetNextItemWidth(100);
        if (ImGui.InputInt("##lottery-trigger-threshold", ref lotteryThreshold))
            this.controller.SetLotteryTriggerThreshold(lotteryThreshold);

        ImGui.SameLine();
        ImGui.TextUnformatted("抽奖触发好运票阈值");

        ImGui.Spacing();

        if (ImGui.Button(
                this.controller.IsSubmitting ? "取消提交" : "提交全部",
                new Vector2(120, 32)))
        {
            this.controller.ToggleSubmissionTest();
        }

        ImGui.SameLine();
        ImGui.TextWrapped(this.controller.SubmissionStatus);
    }
}
