using System;
using System.Collections.Generic;
using System.Linq;
using Restocker.Plan;

namespace Restocker.Market;

internal static class ReferencePrice
{
    internal static long? For(uint itemId, bool hq, IEnumerable<MarketSale> marketSales, ListingRecord? ownLastSale, DateTime now)
    {
        var since = now.AddDays(-14);
        var prices = marketSales
            .Where(s => s.ItemId == itemId && s.IsHq == hq && s.Quantity > 0
                && s.UnitPrice is > 0 and <= uint.MaxValue && s.SoldUtc >= since && s.SoldUtc <= now)
            .OrderByDescending(s => s.SoldUtc)
            .Take(10)
            .Select(s => s.UnitPrice)
            .Order()
            .ToArray();
        if (prices.Length >= 3)
            return (prices[(prices.Length - 1) / 2] + prices[prices.Length / 2]) / 2;

        if (ownLastSale != null && ownLastSale.ItemId == itemId && ownLastSale.IsHq == hq
            && ownLastSale.RecordedSaleUtc is { } sold && sold >= now.AddDays(-30) && sold <= now)
        {
            var unitPrice = RestockPricing.SaleUnitPrice(ownLastSale);
            if (unitPrice is > 0 and <= uint.MaxValue) return unitPrice;
        }

        return null;
    }

    internal static bool IsInflated(long price, long? reference, double maxRaisePercent)
        => reference is > 0 && RepriceRules.ChangePercent(reference.Value, price) > maxRaisePercent;
}
