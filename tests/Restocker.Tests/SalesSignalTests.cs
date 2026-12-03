using System.Linq;
using Restocker.Market;

namespace Restocker.Tests;

public class SalesSignalTests
{
    private static readonly DateTime Now = new(2026, 12, 3, 10, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void Velocity_counts_own_sales_and_every_lot_size_in_the_selected_quality_pool()
    {
        MarketSale[] market = [
            new(1, false, 50, 711, Now, "own buyer"),
            new(1, false, 15, 711, Now.AddHours(-2), "B"),
            new(1, false, 1, 711, Now.AddHours(-3), "C"),
            new(1, true, 66, 711, Now.AddHours(-8), "D"),
            new(1, false, 99, 711, Now.AddDays(-7).AddSeconds(-1), "E"),
            new(1, false, 99, 711, Now.AddSeconds(1), "F"),
            new(2, false, 99, 711, Now, "G"),
        ];
        var own = new ListingRecord { ItemId = 1, Quantity = 50, SoldGrossGil = 50 * 711, SaleTimeUtc = Now };
        var separate = SalesSignal.Calculate(1, false, 30, market, [own], Now);
        var combined = SalesSignal.Calculate(1, false, 30, market, [own], Now, matchQuality: false);
        Assert.Equal(11, separate.Velocity);
        Assert.Equal(16.5m, combined.Velocity);
        Assert.Null(SalesSignal.Calculate(1, true, 30, market, [own], Now).Velocity);
        Assert.Equal(1, separate.MatchedOwn);
        Assert.Equal(separate.H, combined.H);
        Assert.Equal(separate.H30, combined.H30);
        Assert.Equal(separate.Groups, combined.Groups);
    }

    [Fact]
    public void Overlapping_packets_keep_maximum_multiplicity_and_expire_old_rows()
    {
        var sale = new MarketSale(1, false, 99, 520, Now, "buyer");
        var old = sale with { SoldUtc = Now.AddDays(-31) };
        var scan = MarketSaleScan.Merge([old, sale, sale], [sale, sale with { UnitPrice = 519 }], Now);
        Assert.Equal(3, scan.Sales.Count);
        Assert.Equal(2, scan.Sales.Count(s => s == sale));
        Assert.Equal(scan.Sales, MarketSaleScan.Merge(scan.Sales, [sale, sale], Now).Sales);
    }

    [Fact]
    public void Groups_use_first_purchase_time_and_require_two_known_buyers()
    {
        var first = new MarketSale(1, true, 50, 120, Now.AddMinutes(-5), "A");
        MarketSale[] sales = [first, first with { SoldUtc = first.SoldUtc.AddSeconds(90) },
            first with { SoldUtc = first.SoldUtc.AddSeconds(91) }, first with { BuyerName = "B" }];
        Assert.True(SalesSignal.Calculate(1, true, 99, sales, [], Now).Valid);
        Assert.False(SalesSignal.Calculate(1, true, 99, sales[..3], [], Now).Valid);
        Assert.False(SalesSignal.Calculate(1, false, 99, sales, [], Now).Valid);
    }
}
