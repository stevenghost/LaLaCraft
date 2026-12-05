using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using Lumina.Excel.Sheets;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace LaLaCraft;

internal sealed record CraftProduct(uint ItemId, ushort RecipeId, string Name);

/// <summary>
/// 读取插件目录下的 craft_items.json。
/// 根对象按职业 ID 分组，每个职业对应一个产品数组。
/// </summary>
internal sealed class CraftProductCatalog
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        AllowTrailingCommas = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
    };

    private readonly Dictionary<uint, List<CraftProduct>> products = new();

    private CraftProductCatalog()
    {
    }

    public IReadOnlyList<CraftProduct> Get(uint jobId) =>
        this.products.TryGetValue(jobId, out var list)
            ? list
            : Array.Empty<CraftProduct>();

    public static CraftProductCatalog Load(
        IDalamudPluginInterface pluginInterface,
        IDataManager dataManager,
        IPluginLog log)
    {
        var catalog = new CraftProductCatalog();
        var directory = pluginInterface.AssemblyLocation.DirectoryName;
        if (string.IsNullOrEmpty(directory))
            return catalog;

        var path = Path.Combine(directory, "craft_items.json");
        if (!File.Exists(path))
        {
            log.Warning($"LaLaCraft: 未找到产品配置 {path}");
            return catalog;
        }

        try
        {
            var raw = JsonSerializer.Deserialize<Dictionary<string, List<ConfigProduct>>>(
                File.ReadAllText(path),
                JsonOptions);

            if (raw is null)
                return catalog;

            var itemSheet = dataManager.GetExcelSheet<Item>();
            foreach (var (jobKey, entries) in raw)
            {
                if (!uint.TryParse(jobKey, out var jobId) || entries is null)
                    continue;

                var list = new List<CraftProduct>();
                foreach (var entry in entries)
                {
                    if (entry is null || entry.ItemId == 0 || entry.RecipeId == 0)
                        continue;

                    var name = entry.Name;
                    if (string.IsNullOrWhiteSpace(name))
                    {
                        var item = itemSheet.GetRow(entry.ItemId);
                        name = item.RowId == 0
                            ? $"物品 {entry.ItemId}"
                            : item.Name.ToString();
                    }

                    list.Add(new CraftProduct(entry.ItemId, entry.RecipeId, name));
                }

                if (list.Count > 0)
                    catalog.products[jobId] = list;
            }

            log.Information($"LaLaCraft: 已读取产品配置 {path}");
        }
        catch (Exception ex)
        {
            log.Error(ex, $"LaLaCraft: 读取产品配置失败 {path}");
        }

        return catalog;
    }

    private sealed class ConfigProduct
    {
        public uint ItemId { get; set; }

        public ushort RecipeId { get; set; }

        public string? Name { get; set; }
    }
}
