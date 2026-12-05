using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using Lumina.Excel.Sheets;
using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace LaLaCraft;

internal sealed record ShopItem(
    uint ItemId,
    uint ShopId,
    string Name,
    string Category,
    int CategoryIndex,
    int Price);

internal sealed class ShopItemCatalog
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        AllowTrailingCommas = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
    };

    private readonly List<ShopItem> items = new();

    public IReadOnlyList<ShopItem> Items => this.items;

    public static ShopItemCatalog Load(
        IDalamudPluginInterface pluginInterface,
        IDataManager dataManager,
        IPluginLog log)
    {
        var catalog = new ShopItemCatalog();
        var directory = pluginInterface.AssemblyLocation.DirectoryName;
        if (string.IsNullOrEmpty(directory))
            return catalog;

        var path = Path.Combine(directory, "shop_items.json");
        if (!File.Exists(path))
        {
            log.Warning($"LaLaCraft: 未找到购物配置 {path}");
            return catalog;
        }

        try
        {
            var raw = JsonSerializer.Deserialize<List<ConfigItem>>(File.ReadAllText(path), JsonOptions);
            if (raw is null)
                return catalog;

            var itemSheet = dataManager.GetExcelSheet<Item>();
            foreach (var entry in raw)
            {
                if (entry is null || entry.ItemId == 0 || entry.ShopId == 0)
                    continue;

                var name = entry.Name;
                if (string.IsNullOrWhiteSpace(name))
                {
                    var item = itemSheet.GetRow(entry.ItemId);
                    name = item.RowId == 0
                        ? $"物品 {entry.ItemId}"
                        : item.Name.ToString();
                }

                catalog.items.Add(new ShopItem(
                    entry.ItemId,
                    entry.ShopId,
                    name,
                    entry.Category ?? "未分类",
                    Math.Max(0, entry.CategoryIndex),
                    Math.Max(0, entry.Price)));
            }

            log.Information($"LaLaCraft: 已读取购物配置 {path}");
        }
        catch (Exception ex)
        {
            log.Error(ex, $"LaLaCraft: 读取购物配置失败 {path}");
        }

        return catalog;
    }

    private sealed class ConfigItem
    {
        public uint ItemId { get; set; }

        public uint ShopId { get; set; }

        public string? Name { get; set; }

        public string? Category { get; set; }

        public int CategoryIndex { get; set; }

        public int Price { get; set; }
    }
}
