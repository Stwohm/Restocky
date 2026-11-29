using System;
using System.Collections.Generic;
using System.Linq;
using Restocker.Data;

namespace Restocker.Plan;

internal static class OverflowPlanner
{
    internal static List<AutoRestockPlan> Plan(IEnumerable<SlotPlanRow> rows, IEnumerable<LowStockEntry> settings,
        IReadOnlyCollection<RetainerSnapshot> roster, CharacterSnapshot? character, SlotPlans reservations,
        IReadOnlyList<PlannedAction> earlier, Func<uint, bool, bool> held, Func<uint, bool, int>? keep,
        Func<uint, bool, RestockPrice> priceFor, bool automatic, string? onlySeller = null)
    {
        var sellers = roster.Where(r => r.LastRefreshedUtc != DateTime.MinValue && (onlySeller == null || r.Key == onlySeller)).ToList();
        var free = sellers.ToDictionary(r => r.Key, r => Math.Min(reservations.Layout(r, earlier).Free,
            Math.Max(0, Planner.MaxListingSlots - r.Listings.Count - earlier.Count(a =>
                a.Kind == PlannedActionKind.NewListing && a.RetainerKey == r.Key))));
        var result = new List<AutoRestockPlan>();
        foreach (var row in rows.DistinctBy(r => (r.ItemId, r.IsHq)))
        {
            if (free.Values.All(n => n == 0)) break;
            var entry = settings.FirstOrDefault(e => row.Matches(e.ItemId, e.IsHq));
            if (row.PerListing <= 0 || held(row.ItemId, row.IsHq) || entry is { Enabled: false }
                || automatic && entry is { AllowsAutoRestock: false }) continue;
            var selling = sellers.Where(r => r.Listings.Any(l => row.Matches(l.ItemId, l.IsHQ)))
                .Select(r => r.Key).Concat(earlier.Where(a => row.Matches(a.ItemId, a.IsHQ)).Select(a => a.RetainerKey)).ToHashSet();
            var partialCrystal = earlier.Any(a => row.Matches(a.ItemId, a.IsHQ) && a.IsPartialCrystal);
            var minimum = entry?.MinPerListing ?? 0;
            var sources = AutoRestockPlanner.Sources(row.ItemId, row.IsHq, roster, character, keep?.Invoke(row.ItemId, row.IsHq) ?? 0);
            var bag = CharacterSnapshot.MakeKey(character?.CharacterContentId ?? 0) + ".bag";
            foreach (var action in earlier.Where(a => row.Matches(a.ItemId, a.IsHQ))) Consume(sources, action, bag);
            var price = priceFor(row.ItemId, row.IsHq);
            if (price.UnitPrice <= 0 && price.Kind != AutoRestockPriceKind.Pending) continue;
            var actions = new List<PlannedAction>();
            while (sources.Any(s => s.Available > 0))
            {
                PlannedAction? next = null;
                foreach (var seller in sellers.Where(r => free[r.Key] > 0)
                    .OrderByDescending(r => selling.Contains(r.Key))
                    .ThenByDescending(r => free[r.Key]))
                {
                    var slots = new Dictionary<string, int> { [seller.Key] = 1 };
                    next = RestockPlanner.Plan(row.ItemId, row.IsHq, row.PerListing, 0, row.PerListing,
                        Math.Max(1, price.UnitPrice), sources, slots, [seller.Key], minimum: minimum, enforceMinimum: true).FirstOrDefault();
                    if (next != null && (!next.IsPartialCrystal || !partialCrystal)) break;
                    next = null;
                }
                if (next == null) break;
                partialCrystal |= next.IsPartialCrystal;
                next.OverflowListing = true;
                next.ResolveRestockPrice = price.Kind == AutoRestockPriceKind.Pending;
                next.UnitPrice = price.UnitPrice;
                if (!next.ResolveRestockPrice) next.RestockPrice = price;
                free[next.RetainerKey]--;
                actions.Add(next);
                Consume(sources, next, bag);
            }
            if (actions.Count > 0) result.Add(new(row.ItemId, row.IsHq, price.Kind, actions, Minimum: minimum));
        }
        return result;
    }

    private static void Consume(List<RestockSource> sources, PlannedAction action, string bag)
    {
        void Take(string key, int count)
        {
            if (count <= 0) return;
            // A new listing comes from one physical stack. Top-ups can combine several.
            foreach (var i in Enumerable.Range(0, sources.Count).Where(i => sources[i].SourceKey == key)
                .OrderByDescending(i => action.SourceStack != null && sources[i].Stack == action.SourceStack)
                .ThenByDescending(i => action.TopUp == null && sources[i].Available >= count).ToArray())
            {
                var take = Math.Min(count, sources[i].Available);
                sources[i] = sources[i] with { Available = sources[i].Available - take };
                count -= take;
                if (count == 0) break;
            }
        }

        if (action.TopUp is { } top)
        {
            Take(bag, top.BagUnits);
            Take(bag.Replace(".bag", ".saddle"), top.SaddleUnits);
            Take(action.RetainerKey, top.RetainerUnits);
        }
        else if (action.NeedsCrystalWithdrawal)
        {
            foreach (var transfer in action.CrystalTransfers) Take(transfer.SourceKey, transfer.Quantity);
            Take(bag, action.Quantity - action.CrystalTransfers.Sum(t => t.Quantity));
        }
        else Take(action.SourceKey, action.Quantity);
    }
}
