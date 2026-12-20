using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace Aumentos;

internal sealed record ShopItemDetails(int? Cost, string? Category, string? Stats, string? Effect, bool HasTrueDamage,
    int[]? Components = null);

internal sealed record ShopItemCatalog(string Patch, Dictionary<int, ShopItemDetails> Items)
{
    internal static ShopItemCatalog Load(string assets, string patch)
    {
        try
        {
            var catalog = Ratings.Read<ShopItemCatalog>(Path.Combine(assets, "shop-items.json"));
            if (catalog.Patch == patch && catalog.Items is { Count: > 0 })
                return catalog;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { }
        return new(patch, []);
    }

    internal ShopItemDetails? Find(int id, Mode mode)
    {
        if (Items.TryGetValue(id, out var exact))
            return exact;
        return mode == Mode.Caos ? Items.GetValueOrDefault(MayhemBuilds.BaseId(id)) : null;
    }

    internal int ComponentGold(int itemId, int[] inventory)
    {
        if (inventory.Length == 0 || Items.GetValueOrDefault(itemId)?.Components is not { Length: > 0 } recipe)
            return 0;

        var unused = new List<int>(inventory);
        var parents = new HashSet<int> { itemId };
        return recipe.Sum(Consume);

        int Consume(int id)
        {
            if (unused.Count == 0 || !Items.TryGetValue(id, out var part))
                return 0;
            if (unused.Remove(id))
                return part.Cost ?? 0;
            if (part.Components is null || !parents.Add(id))
                return 0;
            int gold = part.Components.Sum(Consume);
            parents.Remove(id);
            return gold;
        }
    }
}
