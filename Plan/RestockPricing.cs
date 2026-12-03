using System;
using System.Collections.Generic;
using System.Linq;
using Restocker.Data;
using Restocker.Market;

namespace Restocker.Plan;

internal enum AutoRestockPriceKind { Pending, LiveMarket, Cache, NoMarketOrSale, OutOfRange, Manual, RecentSales, WeakEvidence, Held }

internal readonly record struct RestockPrice(long UnitPrice, AutoRestockPriceKind Kind, TimeSpan CacheAge = default)
{
    internal RepriceDecision Decision { get; init; }
}

internal static class RestockPricing
{
    internal static RestockPrice Resolve(int q, MarketScan? live, (MarketScan Scan, DateTime UpdatedUtc)? cached,
        DateTime now, int maxAgeHours, bool hq, bool matchQuality, long floor, RepriceSettings settings,
        SalesSignal sales, bool held = false, long current = 0,
        Func<BoardObservation?, IReadOnlySet<string>?>? previousSellers = null)
    {
        var age = TimeSpan.Zero;
        if (live == null && cached is { } cache && cache.UpdatedUtc <= now && now - cache.UpdatedUtc < TimeSpan.FromHours(maxAgeHours))
            age = now - cache.UpdatedUtc;
        else cached = null;
        var board = live ?? cached?.Scan;
        var offers = board?.Competitors(hq, matchQuality) ?? [];
        var d = RepriceRules.Quote(q, current, offers, floor, settings, sales, held: held,
            previousCheaperSellers: previousSellers?.Invoke(board?.Observation))
            with { Observation = board?.Observation };
        var kind = d.Reason switch
        {
            RepriceReason.Held => AutoRestockPriceKind.Held,
            RepriceReason.Error => AutoRestockPriceKind.OutOfRange,
            RepriceReason.NoCompetitor => AutoRestockPriceKind.NoMarketOrSale,
            _ when d.Weak => AutoRestockPriceKind.WeakEvidence,
            _ when d.Rule is "recent_sales" or "board_conflicts_with_sales" => AutoRestockPriceKind.RecentSales,
            _ when live == null => AutoRestockPriceKind.Cache,
            _ => AutoRestockPriceKind.LiveMarket
        };
        return new(d.Apply || d.Reason == RepriceReason.NoChange ? d.NewPrice : 0, kind, kind == AutoRestockPriceKind.Cache ? age : default) { Decision = d };
    }

    internal static IEnumerable<ListingRecord> OwnSales(ListingTracker tracker, uint itemId, bool hq, ulong characterId, uint worldId,
        IReadOnlyDictionary<string, RetainerSnapshot> retainers)
    {
        var prefix = $"{characterId:X}.";
        return tracker.GetSales(itemId, hq).Where(s =>
            s.RetainerKey.StartsWith(prefix, StringComparison.Ordinal)
            || (retainers.TryGetValue(s.RetainerKey, out var seller) && (seller.CharacterContentId == characterId
                || (worldId != 0 && seller.WorldId == worldId))));
    }

    internal static long SaleUnitPrice(ListingRecord sale)
    {
        if (sale.Quantity <= 0) return 0;
        if (sale.SoldGrossGil is > 0) return sale.SoldGrossGil.Value / sale.Quantity;
        if (sale.LastPrice is > 0 and <= uint.MaxValue && (sale.SoldTotalGil <= 0
            || ListingTracker.NetFromGross(sale.LastPrice * sale.Quantity) == sale.SoldTotalGil))
            return sale.LastPrice;
        if (sale.SoldTotalGil <= 0) return 0;

        // History-only records have net proceeds. Recover a consistent whole-gil unit price.
        var unitPrice = decimal.Floor(sale.SoldTotalGil / (ListingTracker.SaleNetRate * sale.Quantity));
        if (unitPrice > uint.MaxValue) return (long)uint.MaxValue + 1;
        var price = (long)unitPrice;
        return ListingTracker.NetFromGross(price * sale.Quantity) == sale.SoldTotalGil ? price : 0;
    }

    internal static bool IsValidPrice(long price, long floor) => price is > 0 and <= uint.MaxValue && price >= floor;

}
