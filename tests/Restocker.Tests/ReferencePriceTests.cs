using System.Linq;
using Restocker.Market;

namespace Restocker.Tests;

public sealed class ReferencePriceTests
{
    private const uint ItemId = 50973;
    private static readonly DateTime Now = new(2026, 11, 29, 19, 40, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData(false, 60_000)]
    [InlineData(true, 80_000)]
    public void Uses_unit_prices_and_only_sales_of_the_same_item_and_quality(bool hq, long expected)
    {
        MarketSale[] sales =
        [
            new(ItemId, false, 50, 58_000, Now.AddDays(-1)),
            new(ItemId, false, 10, 60_000, Now.AddDays(-2)),
            new(ItemId, false, 2, 62_000, Now.AddDays(-14)),
            new(ItemId, true, 2, 78_000, Now.AddDays(-1)),
            new(ItemId, true, 20, 80_000, Now.AddDays(-2)),
            new(ItemId, true, 1, 82_000, Now.AddDays(-3)),
            new(ItemId + 1, hq, 1, 9_000, Now.AddDays(-1)),
            new(ItemId, hq, 1, 6_000, Now.AddDays(-14).AddSeconds(-1)),
        ];

        Assert.Equal(expected, ReferencePrice.For(ItemId, hq, sales, OwnSale(hq, 1), Now));
    }

    [Fact]
    public void Takes_the_ten_newest_transactions_before_calculating_the_median()
    {
        var older = Enumerable.Range(0, 4).Select(i => new MarketSale(ItemId, false, 1, 90_000, Now.AddDays(-2).AddHours(i)));
        var newer = Enumerable.Range(0, 10).Select(i => new MarketSale(ItemId, false, 1, 60_000 + i, Now.AddHours(-i)));

        Assert.Equal(60_004, ReferencePrice.For(ItemId, false, older.Concat(newer), null, Now));
    }

    [Theory]
    [InlineData(false, 30, 59_985)]
    [InlineData(false, 31, null)]
    [InlineData(true, 1, null)]
    public void Sparse_market_history_uses_a_recent_own_sale_of_the_same_quality(bool ownHq, int ageDays, int? expected)
    {
        MarketSale[] sales =
        [
            new(ItemId, false, 20, 63_000, Now.AddDays(-1)),
            new(ItemId, false, 2, 64_000, Now.AddDays(-2)),
            new(ItemId, false, 1, 65_000, Now.AddDays(-15)),
            new(ItemId, true, 1, 85_000, Now.AddDays(-1)),
        ];

        Assert.Equal((long?)expected, ReferencePrice.For(ItemId, false, sales, OwnSale(ownHq, ageDays), Now));
    }

    private static ListingRecord OwnSale(bool hq, int daysAgo) => new()
    {
        ItemId = ItemId, IsHq = hq, Quantity = 3, SoldGrossGil = 179_955, SaleTimeUtc = Now.AddDays(-daysAgo),
    };
}
