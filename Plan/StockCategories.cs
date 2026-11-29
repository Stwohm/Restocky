using System;
using System.Collections.Generic;
using System.Linq;

namespace Restocker.Plan;

[Serializable]
public class StockTrackingConfiguration
{
    public List<LowStockEntry> LowStock { get; set; } = new();
    public StockCategories StockCategories { get; set; } = new();
    public Dictionary<string, int> InventoryReserves { get; set; } = new();
    public SlotPlans SlotPlans { get; set; } = new();
    public Dictionary<ulong, List<SlotPlanRow>> Overflow { get; set; } = new();
    internal IReadOnlyList<SlotPlanRow> OverflowRows(ulong cid) => Overflow.TryGetValue(cid, out var rows) ? rows : [];

    internal IEnumerable<LowStockEntry> BoardEntries(ulong cid)
        => SlotPlans.ForCharacter(cid).Concat(OverflowRows(cid)).DistinctBy(r => (r.ItemId, r.IsHq))
            .Select(r => LowStock.Find(e => r.Matches(e.ItemId, e.IsHq)) ?? new() { ItemId = r.ItemId, IsHq = r.IsHq });

    internal bool HasAutoRestock(ulong cid) => LowStock.Concat(BoardEntries(cid)).Any(e => e.AllowsAutoRestock);

    public bool ShowRetainerBoard { get; set; }

    internal int MinimumFor(uint itemId, bool hq)
        => LowStock.Find(e => e.ItemId == itemId && e.IsHq == hq)?.MinPerListing ?? 0;

    internal int MinimumLimit(uint itemId, bool hq, int perListing, string? editingSeller = null)
    {
        var watched = LowStock.Find(e => e.ItemId == itemId && e.IsHq == hq)?.PerListing ?? 0;
        var limit = watched > 0 ? Math.Min(perListing, watched) : perListing;
        return SlotPlans.Where(pair => pair.Key != editingSeller).SelectMany(pair => pair.Value)
            .Concat(Overflow.Values.SelectMany(rows => rows))
            .Where(row => row.Matches(itemId, hq)).Select(row => row.PerListing).Append(limit).Min();
    }

    internal int KeepFor(uint itemId, bool hq)
        => Math.Max(0, InventoryReserves.GetValueOrDefault($"{itemId}:{(hq ? 1 : 0)}"));

    internal void SetKeep(uint itemId, bool hq, int units)
    {
        var key = $"{itemId}:{(hq ? 1 : 0)}";
        if (units > 0) InventoryReserves[key] = units;
        else InventoryReserves.Remove(key);
    }
}

public sealed class StockCategory
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = string.Empty;
    public bool Collapsed { get; set; }
}

public sealed class StockCategories
{
    internal const string Uncategorized = "Uncategorized";
    public List<StockCategory> Ordered { get; set; } = new();
    public bool UncategorizedCollapsed { get; set; }

    internal bool Create(string name)
    {
        if (!ValidName(name)) return false;
        Ordered.Add(new() { Name = name.Trim() });
        return true;
    }

    internal bool Rename(Guid id, string name)
    {
        var category = Ordered.Find(c => c.Id == id);
        if (category == null || !ValidName(name, id)) return false;
        category.Name = name.Trim();
        return true;
    }

    internal void Delete(Guid id, IEnumerable<LowStockEntry> entries)
    {
        if (Ordered.RemoveAll(c => c.Id == id) == 0) return;
        foreach (var e in entries.Where(e => e.CategoryId == id)) e.CategoryId = Guid.Empty;
    }

    private bool ValidName(string name, Guid except = default)
        => !string.IsNullOrWhiteSpace(name) && !name.Contains("##")
        && !string.Equals(name.Trim(), Uncategorized, StringComparison.OrdinalIgnoreCase)
        && !Ordered.Any(c => c.Id != except && string.Equals(c.Name, name.Trim(), StringComparison.OrdinalIgnoreCase));
}
