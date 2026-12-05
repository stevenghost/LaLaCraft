using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using System;
using System.IO;
using System.Text.Json;

namespace LaLaCraft;

internal sealed class PluginSettings
{
    public int SubmitSlotThreshold { get; set; } = 5;

    public int ShoppingScripThreshold { get; set; }

    public int LotteryTriggerThreshold { get; set; } = 1;
}

internal sealed class PluginSettingsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        AllowTrailingCommas = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
    };

    private readonly string path;
    private readonly IPluginLog log;

    public PluginSettingsStore(IDalamudPluginInterface pluginInterface, IPluginLog log)
    {
        this.log = log;
        var directory = pluginInterface.GetPluginConfigDirectory();
        Directory.CreateDirectory(directory);
        this.path = Path.Combine(directory, "settings.json");
        this.TryMigrateLegacySettings(directory);
        this.Settings = this.Load();
    }

    private void TryMigrateLegacySettings(string directory)
    {
        if (File.Exists(this.path))
            return;

        try
        {
            var parent = Directory.GetParent(directory)?.FullName;
            if (parent is null)
                return;

            var legacyPath = Path.Combine(parent, "FirmamentCraft", "settings.json");
            if (!File.Exists(legacyPath))
                return;

            File.Copy(legacyPath, this.path);
            this.log.Information($"LaLaCraft: 已迁移旧版设置 {legacyPath}");
        }
        catch (Exception ex)
        {
            this.log.Warning($"LaLaCraft: 迁移旧版设置失败: {ex.Message}");
        }
    }

    public PluginSettings Settings { get; }

    public void Save()
    {
        try
        {
            File.WriteAllText(this.path, JsonSerializer.Serialize(this.Settings, JsonOptions));
        }
        catch (Exception ex)
        {
            this.log.Warning($"LaLaCraft: 保存设置失败 {this.path}: {ex.Message}");
        }
    }

    private PluginSettings Load()
    {
        if (!File.Exists(this.path))
            return new PluginSettings();

        try
        {
            var settings = JsonSerializer.Deserialize<PluginSettings>(
                File.ReadAllText(this.path),
                JsonOptions) ?? new PluginSettings();

            settings.SubmitSlotThreshold = Math.Clamp(settings.SubmitSlotThreshold, 0, 100);
            settings.ShoppingScripThreshold = Math.Clamp(settings.ShoppingScripThreshold, 0, 10000);
            settings.LotteryTriggerThreshold = Math.Clamp(settings.LotteryTriggerThreshold, 1, 10);
            return settings;
        }
        catch (Exception ex)
        {
            this.log.Warning($"LaLaCraft: 读取设置失败 {this.path}: {ex.Message}");
            return new PluginSettings();
        }
    }
}
