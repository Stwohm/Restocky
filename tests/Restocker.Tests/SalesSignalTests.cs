using System.Linq;
using Restocker.Market;

namespace Restocker.Tests;

public class SalesSignalTests
{
    private static readonly DateTime Now = new(2026, 12, 3, 10, 0, 0, DateTimeKind.Utc);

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
