using System;
using System.Collections.Generic;
using System.Linq;
using Restocker.Plan;

namespace Restocker.Market;

internal sealed record SalesSignal(long? H, bool Valid, long? H30, long? Own, IReadOnlyList<MarketSale> Recent)
{
    internal int Groups { get; init; }
    internal int KnownBuyers { get; init; }
    internal int MatchedOwn { get; init; }
    internal decimal? Velocity { get; init; }
    internal long? BaitReference => Valid ? H : H30;
    // 80th percentile of the week's comparable external sales, without recency decay. A wall is judged
    // against what buyers have proven they pay, so a dip we caused ourselves cannot drag a recovered board down.
    internal long? High { get; init; }
    internal long? WallReference => High is { } high && H is { } h ? Math.Max(high, h) : H;

    internal static readonly SalesSignal Empty = new(null, false, null, null, []);

    internal bool Supports(long p, int quantity)
    {
        var near = Recent.Where(s => !string.IsNullOrWhiteSpace(s.BuyerName) && Within(s.UnitPrice, p)).ToArray();
        return near.Select(s => s.BuyerName).Distinct().Take(2).Count() == 2 && near.Sum(s => (long)s.Quantity) >= quantity;
    }

    internal static bool Within(long price, long basis) => Math.Abs(price - basis) * 10m <= basis;

    internal static SalesSignal Calculate(uint item, bool hq, int quantity, IEnumerable<MarketSale> market,
        IEnumerable<ListingRecord> own, DateTime now, bool matchQuality = true)
    {
        var since = now.AddDays(-30);
        var ours = own.Where(r => r.ItemId == item && r.IsHq == hq && r.RecordedSaleUtc >= since.AddMinutes(-5)
            && r.RecordedSaleUtc <= now).OrderByDescending(r => r.RecordedSaleUtc).ToArray();
        var last = ours.FirstOrDefault(r => r.RecordedSaleUtc >= since);
        var ownPrice = last == null ? 0 : RestockPricing.SaleUnitPrice(last);
        var itemSales = market.Where(s => s.ItemId == item && s.UnitPrice is > 0 and <= uint.MaxValue
            && s.SoldUtc >= since && s.SoldUtc <= now).ToArray();
        var eligible = itemSales.Where(s => s.IsHq == hq
            && 2L * s.Quantity >= quantity && s.Quantity < 2L * quantity).ToArray();
        var external = DailyMarketSales.External(eligible, ours).ToArray();
        var weekStart = now.AddDays(-7);
        var week = external.Where(s => s.SoldUtc >= weekStart).ToArray();
        var velocitySales = itemSales.Where(s => (!matchQuality || s.IsHq == hq) && s.Quantity > 0 && s.SoldUtc >= weekStart).ToArray();
        decimal? velocity = velocitySales.Length < 3 ? null
            : velocitySales.Sum(s => (long)s.Quantity) * (decimal)TimeSpan.TicksPerHour
                / Math.Max(6 * TimeSpan.TicksPerHour, (now - velocitySales.Min(s => s.SoldUtc)).Ticks);
        var recent = week.Where(s => s.SoldUtc >= now.AddHours(-48)).ToArray();
        var (h, groups) = Quantile(week, quantity, now, 0.5, decay: true);
        var (high, _) = Quantile(week, quantity, now, 0.8, decay: false);
        var buyers = week.Select(s => s.BuyerName).Where(b => !string.IsNullOrWhiteSpace(b)).Distinct().Count();
        var valid = groups >= 3 && recent.Length > 0 && buyers >= 2;
        var (h30, groups30) = Quantile(external, quantity, now, 0.5, decay: true);
        return new(h, valid, groups30 >= 2 ? h30 : null, ownPrice is > 0 and <= uint.MaxValue ? ownPrice : null, recent)
            { Groups = groups, KnownBuyers = buyers, MatchedOwn = eligible.Length - external.Length, Velocity = velocity, High = high };
    }

    private static (long? Price, int Groups) Quantile(IEnumerable<MarketSale> sales, int quantity, DateTime now, double q, bool decay)
    {
        var weighted = new List<(long Price, double Weight)>();
        var groups = 0;
        foreach (var buyer in sales.GroupBy(s => s.BuyerName))
        {
            var rows = buyer.OrderBy(s => s.SoldUtc).ToArray();
            for (var start = 0; start < rows.Length;)
            {
                var end = start + 1;
                long units = rows[start].Quantity;
                while (end < rows.Length && (rows[end].SoldUtc - rows[start].SoldUtc).TotalSeconds <= 90)
                    units += rows[end++].Quantity;
                var scale = Math.Min(1, 2.0 * quantity / units);
                for (var i = start; i < end; i++)
                {
                    var sale = rows[i];
                    weighted.Add((sale.UnitPrice, sale.Quantity * scale * (decay ? Math.Pow(2, -(now - sale.SoldUtc).TotalHours / 48) : 1)));
                }
                groups++;
                start = end;
            }
        }
        var cut = weighted.Sum(s => s.Weight) * q;
        double cumulative = 0;
        foreach (var sale in weighted.OrderBy(s => s.Price))
            if ((cumulative += sale.Weight) >= cut) return (sale.Price, groups);
        return (null, 0);
    }
}
