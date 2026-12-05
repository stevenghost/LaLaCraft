using Dalamud.Plugin.Services;
using Lumina.Excel.Sheets;
using System;
using System.Collections.Generic;
using GameAchievement = FFXIVClientStructs.FFXIV.Client.Game.UI.Achievement;
using SheetAchievement = Lumina.Excel.Sheets.Achievement;

namespace LaLaCraft;

/// <summary>
/// 当前职业对应的天穹街大师成就进度。
/// 只读取，不写入任何游戏数据。
/// </summary>
internal sealed class JobAchievementTracker
{
    private static readonly IReadOnlyDictionary<uint, uint> AchievementIds = new Dictionary<uint, uint>
    {
        [8] = 2491,  // 刻木匠
        [9] = 2494,  // 锻铁匠
        [10] = 2497, // 铸甲匠
        [11] = 2500, // 雕金匠
        [12] = 2503, // 制革匠
        [13] = 2506, // 裁衣匠
        [14] = 2509, // 炼金术士
        [15] = 2512, // 烹调师
        [16] = 2515, // 采矿工
        [17] = 2518, // 园艺工
        [18] = 2521, // 捕鱼人
    };

    private readonly IDataManager dataManager;
    private readonly IPlayerState playerState;
    private readonly IPluginLog log;

    private uint lastJobId = uint.MaxValue;
    private uint achievementId;
    private string jobName = "角色未加载";
    private string achievementName = string.Empty;
    private uint current;
    private uint max;
    private bool loaded;
    private bool hasProgress;

    private DateTime nextRequestAt;
    private DateTime nextRefreshAt;
    private DateTime nextCompletedRequestAt;

    public JobAchievementTracker(IDataManager dataManager, IPlayerState playerState, IPluginLog log)
    {
        this.dataManager = dataManager;
        this.playerState = playerState;
        this.log = log;
        this.Snapshot = JobAchievementSnapshot.Empty;
    }

    public JobAchievementSnapshot Snapshot { get; private set; }

    public uint CurrentJobId =>
        this.playerState.IsLoaded && this.playerState.ClassJob.IsValid
            ? this.playerState.ClassJob.RowId
            : 0;

    public void Update()
    {
        try
        {
            if (!this.playerState.IsLoaded)
            {
                this.Snapshot = new JobAchievementSnapshot("角色未加载", string.Empty, 0, 0, 0, false, false);
                return;
            }

            var classJob = this.playerState.ClassJob;
            if (!classJob.IsValid)
            {
                this.Snapshot = new JobAchievementSnapshot("职业未知", string.Empty, 0, 0, 0, false, false);
                return;
            }

            var jobId = classJob.RowId;
            if (jobId != this.lastJobId)
                this.OnJobChanged(jobId);

            if (this.achievementId == 0)
            {
                this.Snapshot = new JobAchievementSnapshot(
                    this.jobName,
                    string.Empty,
                    0,
                    0,
                    0,
                    false,
                    false);
                return;
            }

            this.UpdateProgress();

            this.Snapshot = new JobAchievementSnapshot(
                this.jobName,
                this.achievementName,
                this.achievementId,
                this.current,
                this.max,
                this.loaded,
                true);
        }
        catch (Exception ex)
        {
            this.log.Error(ex, "读取天穹街成就进度失败");
            this.Snapshot = new JobAchievementSnapshot(
                this.jobName,
                this.achievementName,
                this.achievementId,
                this.current,
                this.max,
                false,
                this.achievementId != 0);
        }
    }

    private void OnJobChanged(uint jobId)
    {
        this.lastJobId = jobId;

        var classJobRow = this.dataManager.GetExcelSheet<ClassJob>().GetRow(jobId);
        this.jobName = classJobRow.RowId == 0
            ? $"未知职业（{jobId}）"
            : classJobRow.Name.ToString();

        this.achievementId = AchievementIds.TryGetValue(jobId, out var id) ? id : 0;
        this.achievementName = string.Empty;

        if (this.achievementId != 0)
        {
            var achievementRow = this.dataManager.GetExcelSheet<SheetAchievement>().GetRow(this.achievementId);
            this.achievementName = achievementRow.RowId == 0
                ? "天穹街大师成就"
                : achievementRow.Name.ToString();
        }

        this.current = 0;
        this.max = 0;
        this.loaded = false;
        this.hasProgress = false;
        this.nextRequestAt = DateTime.MinValue;
        this.nextRefreshAt = DateTime.MinValue;
        this.nextCompletedRequestAt = DateTime.MinValue;
    }

    private unsafe void UpdateProgress()
    {
        var achievement = GameAchievement.Instance();
        if (achievement == null)
        {
            this.loaded = this.hasProgress;
            return;
        }

        if (achievement->ProgressAchievementId == this.achievementId &&
            achievement->ProgressRequestState == GameAchievement.AchievementState.Loaded)
        {
            this.current = achievement->ProgressCurrent;
            this.max = achievement->ProgressMax;
            this.loaded = true;
            this.hasProgress = true;

            // 成就是服务器值，制作/采集过程中会变化；定期重新请求刷新。
            var refreshNow = DateTime.UtcNow;
            if (refreshNow >= this.nextRefreshAt)
            {
                achievement->RequestAchievementProgress(this.achievementId);
                this.nextRefreshAt = refreshNow.AddSeconds(30);
                this.nextRequestAt = refreshNow.AddSeconds(1);
            }

            return;
        }

        // 刷新请求进行中：保留上次进度，避免界面因 Loaded 短暂变 false 而收缩闪烁。
        this.loaded = this.hasProgress;

        var now = DateTime.UtcNow;
        if (now < this.nextRequestAt)
            return;

        // 成就是按需从服务器拉取的；如果 Completion 位图还没加载，
        // 先请求一次，避免某些客户端状态下进度请求没有响应。
        if (!achievement->IsLoaded() && now >= this.nextCompletedRequestAt)
        {
            achievement->RequestCompletedAchievements();
            this.nextCompletedRequestAt = now.AddSeconds(30);
        }

        achievement->RequestAchievementProgress(this.achievementId);
        this.nextRequestAt = now.AddSeconds(1);
        this.nextRefreshAt = now.AddSeconds(30);
    }
}

internal readonly record struct JobAchievementSnapshot(
    string JobName,
    string AchievementName,
    uint AchievementId,
    uint Current,
    uint Max,
    bool Loaded,
    bool Supported)
{
    public static readonly JobAchievementSnapshot Empty =
        new("角色未加载", string.Empty, 0, 0, 0, false, false);

    public float Progress => this.Max == 0
        ? 0f
        : Math.Clamp(this.Current / (float)this.Max, 0f, 1f);
}
