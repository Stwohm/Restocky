using System;
using System.Collections.Generic;
using System.Linq;
using Restocker.Data;

namespace Restocker.Plan;

public sealed record SlotPlanRow(uint ItemId, bool IsHq, int Slots, int PerListing)
{
    public int[]? Positions { get; init; }
    internal bool Matches(uint id, bool hq) => ItemId == id && IsHq == hq;
}

public sealed class SlotPlans : Dictionary<string, List<SlotPlanRow>>
{
    internal IReadOnlyList<SlotPlanRow> Rows(string key) => TryGetValue(key, out var rows) ? rows : [];

    internal IEnumerable<SlotPlanRow> ForCharacter(ulong cid) => this.Where(p => p.Key.StartsWith($"{cid:X}.", StringComparison.Ordinal))
        .SelectMany(p => p.Value);

    internal int Target(ulong cid, uint id, bool hq) => ForCharacter(cid).Where(r => r.Matches(id, hq))
        .Sum(r => r.Slots * r.PerListing);

    // Null leaves an unplanned watch on its unit threshold. Surplus listings on one
    // retainer cannot occupy another retainer's reservation.
    internal int? MissingSlots(ulong cid, LowStockEntry entry, Func<string, int> listingCount)
    {
        int? missing = null;
        foreach (var (key, rows) in this)
        {
            if (!key.StartsWith($"{cid:X}.", StringComparison.Ordinal)) continue;
            var row = rows.FirstOrDefault(r => r.Matches(entry.ItemId, entry.IsHq));
            if (row != null) missing = (missing ?? 0) + Math.Max(0, row.Slots - listingCount(key));
        }
        return missing;
    }

    internal string TargetHint(ulong cid, LowStockEntry entry, IReadOnlyList<RetainerSnapshot> roster)
    {
        var parts = from pair in this
                    where pair.Key.StartsWith($"{cid:X}.", StringComparison.Ordinal)
                    from row in pair.Value
                    where row.Matches(entry.ItemId, entry.IsHq)
                    let name = roster.FirstOrDefault(r => r.Key == pair.Key)?.RetainerName ?? "unavailable retainer"
                    select $"{row.Slots} {(row.Slots == 1 ? "slot" : "slots")} × {row.PerListing:N0} on {name}";
        var hint = "From Retainer board: " + string.Join(" + ", parts);
        if (entry.Target != Target(cid, entry.ItemId, entry.IsHq))
            hint += $"\nStock tracking value {entry.Target:N0} is not used while the item is planned.";
        return hint;
    }

    internal bool TrySave(string key, List<SlotPlanRow> rows, out string? reason)
    {
        reason = rows.Any(r => r.ItemId == 0 || r.Slots < 1 || r.PerListing < 1
            || r.PerListing > InventoryEntry.ListingLimit(r.ItemId, int.MaxValue)) ? "Enter a valid slot count and listing quantity."
            : rows.Sum(r => (long)r.Slots) > Planner.MaxListingSlots ? "A retainer has only 20 market slots."
            : rows.DistinctBy(r => (r.ItemId, r.IsHq)).Count() != rows.Count ? "This quality is already planned here." : null;
        if (reason != null) return false;
        if (rows.Count == 0) Remove(key);
        else this[key] = rows.ToList();
        return true;
    }

    internal SlotLayout Layout(RetainerSnapshot seller, IEnumerable<PlannedAction>? earlier = null)
    {
        var actual = seller.Listings.ToList();
        foreach (var action in earlier ?? [])
        {
            if (action.Kind != PlannedActionKind.NewListing || action.RetainerKey != seller.Key) continue;
            var index = Enumerable.Range(0, Planner.MaxListingSlots).FirstOrDefault(i => actual.All(l => l.ListingIndex != i), -1);
            if (index < 0) break;
            actual.Add(new() { ListingIndex = index, ItemId = action.ItemId, IsHQ = action.IsHQ });
        }
        return new(Rows(seller.Key), actual);
    }

    internal bool TryEditSlot(RetainerSnapshot seller, int index, SlotPlanRow? selection, out string? reason)
    {
        if (index < 0 || index >= Planner.MaxListingSlots)
        {
            reason = "A retainer has only 20 market slots.";
            return false;
        }
        // The first edit of a legacy plan pins its currently visible reservations too.
        var cells = Layout(seller).DisplaySlots();
        cells[index] = cells[index] with { Plan = selection };
        var rows = new List<SlotPlanRow>();
        // Preserve plan order, which also determines allocation when the market is full.
        foreach (var row in Rows(seller.Key).Concat(selection == null ? [] : new[] { selection })
                     .DistinctBy(r => (r.ItemId, r.IsHq)))
        {
            var positions = cells.Where(s => s.Plan?.Matches(row.ItemId, row.IsHq) == true)
                .Select(s => s.Index).ToArray();
            if (positions.Length == 0) continue;
            var qty = selection?.Matches(row.ItemId, row.IsHq) == true ? selection.PerListing : row.PerListing;
            rows.Add(row with { Slots = positions.Length, Positions = positions, PerListing = qty });
        }
        return TrySave(seller.Key, rows, out reason);
    }
}

internal sealed record BoardSlot(int Index, ListingEntry? Listing, SlotPlanRow? Plan)
{
    internal bool Filled => Listing != null && Plan?.Matches(Listing.ItemId, Listing.IsHQ) == true;
    internal bool Blocking => Listing != null && Plan != null && !Filled;
}

// Match actual listings first. Allocate missing reservations to empty slots in plan order,
// then overlay any unmet reservations on surplus listings.
internal sealed class SlotLayout
{
    internal BoardSlot[] Slots { get; }
    internal int Used => Slots.Count(s => s.Listing != null);
    internal int Reserved => Slots.Count(s => s.Plan != null && s.Listing == null);
    internal int Free => Slots.Length - Used - Reserved;
    internal int Extra => Slots.Count(s => s.Listing != null && !s.Filled);
    internal int Blocking => Slots.Count(s => s.Blocking);
    internal int Missing => Reserved + Blocking;

    internal SlotLayout(IReadOnlyList<SlotPlanRow> rows, IReadOnlyList<ListingEntry> actual)
    {
        Slots = Enumerable.Range(0, Planner.MaxListingSlots)
            .Select(i => new BoardSlot(i, actual.FirstOrDefault(l => l.ListingIndex == i), null)).ToArray();
        var missing = new List<SlotPlanRow>();
        foreach (var row in rows)
        {
            var matches = Slots.Where(s => s.Plan == null && s.Listing is { } l && row.Matches(l.ItemId, l.IsHQ))
                .OrderByDescending(s => row.Positions?.Contains(s.Index) == true)
                .Take(row.Slots).ToArray();
            foreach (var slot in matches) Slots[slot.Index] = slot with { Plan = row };
            missing.AddRange(Enumerable.Repeat(row, row.Slots - matches.Length));
        }
        foreach (var (slot, row) in Slots.Where(s => s.Plan == null).OrderBy(s => s.Listing != null).Zip(missing))
            Slots[slot.Index] = slot with { Plan = row };
    }

    internal int ReservedFor(uint id, bool hq) => Slots.Count(s => s.Listing == null && s.Plan?.Matches(id, hq) == true);

    // Only the board projects physical slots onto display positions. Destination and
    // market lookups keep using the game's actual indices.
    internal BoardSlot[] DisplaySlots()
    {
        var result = new BoardSlot[Slots.Length];
        var placed = new bool[Slots.Length];
        void Place(BoardSlot source, int position)
        {
            result[position] = source with { Index = position };
            placed[source.Index] = true;
        }
        foreach (var group in Slots.Where(s => s.Plan?.Positions != null).GroupBy(s => s.Plan!))
        {
            var positions = group.Key.Positions!;
            if (positions.Length != group.Count() || positions.Distinct().Count() != positions.Length
                || positions.Any(i => i < 0 || i >= Slots.Length || result[i] != null))
                return Slots.ToArray();
            foreach (var slot in group.Where(s => positions.Contains(s.Index))) Place(slot, slot.Index);
            foreach (var (slot, position) in group.Where(s => !placed[s.Index]).Zip(positions.Where(i => result[i] == null)))
                Place(slot, position);
        }
        foreach (var slot in Slots.Where(s => !placed[s.Index] && result[s.Index] == null)) Place(slot, slot.Index);
        foreach (var (slot, position) in Slots.Where(s => !placed[s.Index])
                     .Zip(Enumerable.Range(0, Slots.Length).Where(i => result[i] == null)))
            Place(slot, position);
        return result;
    }
    internal bool Assigned(uint id, bool hq) => Slots.Any(s => s.Plan?.Matches(id, hq) == true);
    internal int OverflowFor(uint id, bool hq) => Assigned(id, hq) ? 0 : Free;
    internal int Destination(uint id, bool hq, bool overflow = false)
    {
        var assigned = !overflow && Assigned(id, hq);
        return Slots.Where(s => s.Listing == null && (assigned ? s.Plan?.Matches(id, hq) == true : s.Plan == null))
            .Select(s => s.Index).FirstOrDefault(-1);
    }
}
