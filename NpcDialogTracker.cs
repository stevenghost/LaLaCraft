using Dalamud.Game.Gui;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Component.GUI;
using System;
using System.Collections.Generic;

namespace LaLaCraft;

/// <summary>
/// 统一跟踪 NPC 对话、确认框、提交/抽奖/商店等 Addon 的打开、就绪和关闭状态。
/// 所有 SelectYesno 选择都通过这里发送回调，保证选择被记录。
/// </summary>
internal sealed unsafe class NpcDialogTracker
{
    private static readonly string[] TrackedAddons =
    [
        "Talk",
        "SelectYesno",
        "SelectString",
        "SelectIconString",
        "Request",
        "ContextIconMenu",
        "HWDSupply",
        "HWDLottery",
        "ShopExchangeItem",
        "ShopExchangeItemDialog",
        "CollectablesShop",
        "ShopExchangeCurrencyDialog",
        "ShopExchangeCurrency",
        "Repair",
        "Shop",
    ];

    private readonly IGameGui gameGui;
    private readonly IPluginLog log;
    private readonly Dictionary<string, DialogState> states = new(StringComparer.Ordinal);

    private string yesNoPrompt = string.Empty;
    private string yesNoKind = "无";
    private DateTime yesNoOpenedAt;

    public NpcDialogTracker(IGameGui gameGui, IPluginLog log)
    {
        this.gameGui = gameGui;
        this.log = log;
    }

    public bool IsYesNoVisible => this.IsVisible("SelectYesno");

    public bool IsYesNoClosing =>
        this.states.TryGetValue("SelectYesno", out var state) &&
        !state.Visible &&
        state.LastChangedAt != DateTime.MinValue &&
        DateTime.UtcNow - state.LastChangedAt < TimeSpan.FromMilliseconds(700);

    public string YesNoPrompt => this.yesNoPrompt;

    public string YesNoKind => this.yesNoKind;

    public string LastChoice { get; private set; } = "无";

    public DateTime LastChoiceAt { get; private set; }

    public void Tick()
    {
        foreach (var name in TrackedAddons)
        {
            var addon = this.GetAddon(name);
            var visible = addon is not null && addon->IsVisible;
            var ready = visible && addon->IsReady;

            if (!this.states.TryGetValue(name, out var state))
            {
                state = new DialogState();
                this.states[name] = state;
            }

            if (state.Visible != visible)
            {
                state.Visible = visible;
                state.LastChangedAt = DateTime.UtcNow;
                if (visible)
                {
                    state.OpenedAt = DateTime.UtcNow;
                    this.log.Information($"NPC界面打开：{name}（{this.GetAddonLabel(name)}）");
                }
                else
                {
                    this.log.Information($"NPC界面关闭：{name}（{this.GetAddonLabel(name)}）");
                }
            }

            state.Ready = ready;

            if (name == "SelectYesno" && visible && ready)
                this.UpdateYesNoPrompt(addon);
        }
    }

    public bool IsVisible(string name) =>
        this.states.TryGetValue(name, out var state) && state.Visible;

    public bool IsReady(string name) =>
        this.states.TryGetValue(name, out var state) && state.Ready;

    public bool IsOpenOrClosing(string name)
    {
        if (!this.states.TryGetValue(name, out var state))
            return false;

        if (state.Visible)
            return true;

        return state.LastChangedAt != DateTime.MinValue &&
               DateTime.UtcNow - state.LastChangedAt < TimeSpan.FromMilliseconds(700);
    }

    public bool IsAnyOpenOrClosing(params string[] names)
    {
        foreach (var name in names)
        {
            if (this.IsOpenOrClosing(name))
                return true;
        }

        return false;
    }

    public bool IsAnyVisible(params string[] names)
    {
        foreach (var name in names)
        {
            if (this.IsVisible(name))
                return true;
        }

        return false;
    }

    /// <summary>对当前 SelectYesno 发送是/否回调；返回是否真的发送。</summary>
    public bool SelectYesNo(bool yes)
    {
        var addon = this.GetAddon("SelectYesno");
        if (addon is null || !addon->IsVisible)
            return false;

        FireCallback(addon, yes ? 0 : 1);
        this.LastChoice = yes ? "是" : "否";
        this.LastChoiceAt = DateTime.UtcNow;
        this.log.Information(
            $"NPC对话选择：{this.LastChoice} | 类型={this.yesNoKind} | 文本={this.yesNoPrompt}");
        return true;
    }

    public string Describe()
    {
        var open = new List<string>();
        foreach (var name in TrackedAddons)
        {
            if (this.IsVisible(name) || this.IsOpenOrClosing(name))
                open.Add(name);
        }

        return open.Count == 0
            ? "无"
            : string.Join(" / ", open);
    }

    private void UpdateYesNoPrompt(AtkUnitBase* addon)
    {
        var yesNo = (AddonSelectYesno*)addon;
        var prompt = yesNo->PromptText;
        var text = prompt is null ? string.Empty : prompt->NodeText.ToString();

        if (!string.Equals(text, this.yesNoPrompt, StringComparison.Ordinal))
        {
            this.yesNoPrompt = text;
            this.yesNoOpenedAt = DateTime.UtcNow;
            this.yesNoKind = ClassifyPrompt(text);
            this.log.Information($"NPC确认框：{this.yesNoKind} | {text}");
        }
    }

    private static string ClassifyPrompt(string text)
    {
        if (text.Contains("上限", StringComparison.Ordinal) &&
            (text.Contains("好运", StringComparison.Ordinal) ||
             text.Contains("持有数量", StringComparison.Ordinal)))
        {
            return "好运票上限";
        }

        if (text.Contains("换取", StringComparison.Ordinal) ||
            text.Contains("购买", StringComparison.Ordinal) ||
            text.Contains("振兴票", StringComparison.Ordinal))
        {
            return "购买确认";
        }

        if (text.Contains("修理", StringComparison.Ordinal))
            return "修理确认";

        if (text.Contains("领取", StringComparison.Ordinal) ||
            text.Contains("递交", StringComparison.Ordinal) ||
            text.Contains("交纳", StringComparison.Ordinal))
        {
            return "提交确认";
        }

        return "通用确认";
    }

    private string GetAddonLabel(string name) =>
        name == "SelectYesno"
            ? this.yesNoKind
            : name;

    private AtkUnitBase* GetAddon(string name)
    {
        var addon = this.gameGui.GetAddonByName<AtkUnitBase>(name);
        return addon is not null && addon->IsVisible ? addon : null;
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

    private sealed class DialogState
    {
        public bool Visible;
        public bool Ready;
        public DateTime OpenedAt;
        public DateTime LastChangedAt;
    }
}
