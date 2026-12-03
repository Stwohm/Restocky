using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Restocker.Market;
using Restocker.Data;
using Restocker.Plan;

namespace Restocker.Tests;

public sealed class QuoteTests
{
    private static readonly DateTime Now = new(2026, 12, 3, 10, 0, 0, DateTimeKind.Utc);

    private static MarketOffer[] Board(params (int Qty, long Price)[] rows) =>
        rows.Select(r => new MarketOffer(r.Price, "rival", r.Qty)).ToArray();

    private static SalesSignal Sales(int q, params long[] prices) => SalesSignal.Calculate(1, false, q,
        prices.Select((p, i) => new MarketSale(1, false, q, p, Now.AddHours(-i), $"buyer{i}")), [], Now);

    // Check both normal entry points against the same snapshot.
    private static RepriceDecision Both(int q, MarketOffer[] board, SalesSignal sales, long expected, long current,
        long floor = 0, RepriceSettings? settings = null)
    {
        settings ??= new();
        var restock = RestockPricing.Resolve(q, new(board, []), null, Now, 6, false, true, floor, settings, sales);
        Assert.Equal(expected, restock.UnitPrice);
        RepriceDecision d = default;
        var plan = AutoRepricePlanner.Plan("key", "seller", [new(0, 1, false, q, current)], (_, _) => board,
            (_, _) => floor, settings, Now, onDecision: (_, decision, _, _) => d = decision, salesFor: (_, _, _) => sales);
        Assert.Equal(expected, d.NewPrice);
        Assert.Equal(expected != current, d.Apply);
        Assert.Equal(d.Apply, plan.Actions.Count == 1);
        Assert.Equal(restock.Decision.Rule, d.Rule);
        return d;
    }

    [Fact]
    public void Majestic_polish_lists_at_recent_sales_on_an_inflated_board()
    {
        var d = Both(1, Board((1, 150_000), (2, 150_000), (1, 1_300_000)),
            Sales(1, 59_943, 59_943, 59_943), 59_943, 150_000);
        Assert.Equal(RepriceReason.RecentSales, d.Reason);
        Assert.Equal(150_000, d.LotPrice);
        Assert.Equal("board_conflicts_with_sales", d.Rule);
        Assert.True(d.Supported);
    }

    [Fact]
    public void Majestic_polish_keeps_the_sole_competitor_near_valid_H()
    {
        var board = Board((1, 59_942), (1, 150_000), (2, 150_000), (1, 1_300_000));
        var d = Both(1, board, Sales(1, 59_943, 59_943, 59_943), 59_941, 59_943);
        Assert.Equal(RepriceReason.Undercut, d.Reason);
        Assert.Equal("supported_board", d.Rule);
        Assert.True(d.Supported);
        Assert.Equal(59_942, d.LotPrice);
        Assert.Equal(59_942, d.BaitBoundary);
        Assert.Empty(BaitFinder.Dropped(board, d.BaitBoundary));
    }

    [Fact]
    public void Claro_keeps_both_cheap_offers_classified_as_bait()
    {
        var board = Board((33, 124), (99, 125), (54, 510), (99, 510), (99, 520));
        var d = Both(99, board, Sales(99, 520, 520, 520), 509, 519);
        Assert.Equal(RepriceReason.Outlier, d.Reason);
        Assert.Equal(510, d.BaitBoundary);
        Assert.Equal(board[..2], BaitFinder.Dropped(board, d.BaitBoundary));
    }

    [Theory]
    [InlineData(true, 899, 1500)]
    [InlineData(true, 900, 900)]
    [InlineData(false, 900, 1500)]
    public void Bait_uses_H30_at_the_inclusive_threshold_when_H_is_invalid(bool hasH30, long lowest, long boundary)
    {
        var sales = SalesSignal.Empty with { H = lowest, H30 = hasH30 ? 1000 : null, Own = lowest };
        var d = RepriceRules.Quote(1, 0, Board((1, lowest), (1, 1500)), 0, new(), sales);
        Assert.Equal(boundary, d.BaitBoundary);
    }

    [Fact]
    public void Ice_crystal_follows_the_lot_price_below_H()
    {
        var d = Both(1000, Board((100, 56), (500, 57), (1000, 58), (1000, 59)),
            Sales(1000, 78, 78, 78), 57, 55);
        Assert.Equal(58, d.LotPrice);
        Assert.Equal(RepriceReason.Undercut, d.Reason);
        Assert.Equal("unsupported_board", d.Rule);
        Assert.False(d.Supported);
    }

    [Theory]
    [InlineData("Flax", 99, 424, 425, 473, 3)]
    [InlineData("Fire Cluster", 2000, 33, 34, 29, 1)]
    [InlineData("Windspath Water", 99, 547, 548, 451, 1)]
    public void Unsupported_non_wall_board_keeps_the_existing_undercut(string item, int q, long current,
        long price, long h, int lots)
    {
        var board = Enumerable.Repeat(new MarketOffer(price, item, q), lots).ToArray();
        var d = Both(q, board, Sales(q, h, h, h), current, current);
        Assert.Equal(price, d.LotPrice);
        Assert.Equal(RepriceReason.NoChange, d.Reason);
        Assert.Equal("unsupported_board", d.Rule);
        Assert.False(d.Supported);
    }

    [Fact]
    public void Claro_sweep_is_one_purchase_and_our_sale_is_excluded()
    {
        var sweep = Board((10,118), (7,120), (60,120), (26,121), (23,123), (4,130), (99,510), (99,519), (99,520));
        var market = sweep.Select((o, i) => new MarketSale(1, false, o.Quantity, o.Price, Now.AddSeconds(-29 + i * 3), "buyer"));
        var own = new ListingRecord { ItemId = 1, Quantity = 99, SoldGrossGil = 99 * 519, SaleTimeUtc = Now };
        var signal = SalesSignal.Calculate(1, false, 99, market, [own], Now);
        Assert.False(signal.Valid);
        Assert.Null(signal.H30);
        Assert.DoesNotContain(signal.Recent, s => s.UnitPrice == 519);
        var board = Board((33,124), (99,125), (24,520), (99,520), (99,520), (40,524));
        Assert.Equal(520, Both(99, board, signal, 519, 519).BaitBoundary);
        var crash = RepriceRules.Quote(99, 519, Board((99,124)), 0, new(), signal);
        Assert.False(crash.Apply);
        Assert.Equal(RepriceReason.MaxDrop, crash.Reason);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    public void Lightning_half_lots_and_two_external_buyers_support_recovery(int lots)
    {
        MarketSale[] market = [new(1, false, 2000, 29, Now, "A"), new(1, false, 3333, 39, Now.AddHours(-2), "B"),
            new(1, false, 1001, 40, Now.AddMinutes(-2), "A")];
        var own = new ListingRecord { ItemId = 1, Quantity = 2000, SoldGrossGil = 58000, SaleTimeUtc = Now };
        var sales = SalesSignal.Calculate(1, false, 2000, market, [own], Now);
        Assert.DoesNotContain(sales.Recent, s => s.UnitPrice == 29);
        Assert.False(sales.Valid);
        Assert.True(Both(2000, Enumerable.Repeat(new MarketOffer(40, "R", 1001), lots).ToArray(), sales, 39, 29).Supported);
    }

    [Fact]
    public void Cordia_wall_does_not_override_completed_sales()
    {
        var sales = Sales(23, 375, 386, 420, 485, 490);
        Assert.Equal("board_conflicts_with_sales", Both(23, Board((23,969),(23,969),(23,969)), sales, 420, 374).Rule);
    }

    [Fact]
    public void Dense_aluminum_third_price_break_is_beyond_the_two_listing_bait_filter()
    {
        // 499/498 and 587/499 are below 1.5. The 987 gap comes after three listings.
        var board = Board((99,498),(5,499),(6,587),(99,987),(99,1091));
        var d = Both(99, board, Sales(99, 590, 598, 614), 497, 498);
        Assert.Equal(498, d.BaitBoundary);
        Assert.Equal(498, d.LotPrice);
        Assert.Equal("unsupported_board", d.Rule);
    }

    [Fact]
    public void Dense_aluminum_wall_uses_H_when_the_cheaper_lots_are_too_small()
    {
        var board = Board((5, 498), (5, 499), (6, 587), (99, 987), (99, 1091));
        var d = Both(99, board, Sales(99, 592, 592, 592), 592, 1090);
        Assert.Equal(498, d.BaitBoundary);
        Assert.Equal(987, d.LotPrice);
        Assert.Equal("board_conflicts_with_sales", d.Rule);
        Assert.Equal(RepriceReason.RecentSales, d.Reason);
        Assert.True(d.Supported);
    }

    [Theory]
    [InlineData(1000,899,false)]
    [InlineData(1000,900,true)]
    [InlineData(1000,1999,true)]
    [InlineData(1000,2000,false)]
    [InlineData(1000,200,false)]
    [InlineData(99,89,true)]
    [InlineData(99,197,true)]
    [InlineData(99,198,false)]
    public void Whole_lot_boundaries(int q, int units, bool eligible)
        => Assert.Equal(eligible, RepriceRules.SameLot(q, units));

    [Theory]
    [InlineData(501,501,32,32,32)]
    [InlineData(499,501,32,32,0)]
    [InlineData(501,501,32,33,0)]
    public void Half_lots_require_two_qualifying_offers_at_the_same_price(int a, int b, long x, long y, long p)
        => Assert.Equal(p, RepriceRules.Quote(1000, 0, Board((a,x),(b,y)), 0, new(), SalesSignal.Empty).LotPrice);

    [Theory]
    [InlineData(4, 52)]
    [InlineData(1, 53)]
    public void Crystal_lot_uses_separate_1000_stacks_and_skips_a_single_4000_stack(int lots, long price)
    {
        var board = Board((4000, 50)).Concat(Enumerable.Repeat(new MarketOffer(price, "rival", 1000), lots)).ToArray();
        var d = Both(1000, board, SalesSignal.Empty, price - 1, 50);
        Assert.Equal(price, d.LotPrice);
    }

    [Theory]
    [InlineData(25,true,610,"sales_30d")]
    [InlineData(25,false,450,"own_sale_30d")]
    [InlineData(31,false,0,"wait")]
    public void Thin_market_steps(int age, bool external, long expected, string rule)
    {
        MarketSale[] history = external ? [new(1,false,99,610,Now.AddDays(-12),"A"), new(1,false,99,600,Now.AddDays(-14),"B")] : [];
        var own = new ListingRecord { ItemId = 1, Quantity = 99, LastPrice = 450, SaleTimeUtc = Now.AddDays(-age) };
        var sales = SalesSignal.Calculate(1, false, 99, history, [own], Now);
        var d = RepriceRules.Quote(99, 0, [], 0, new(), sales);
        Assert.False(sales.Valid);
        Assert.Equal(rule, d.Rule);
        Assert.Equal(expected, d.NewPrice);
        Assert.Equal(expected > 0, d.Weak);
        Assert.Equal(expected > 0, d.Apply);
    }

    [Theory]
    [InlineData(501,500)]
    [InlineData(781,780)]
    [InlineData(782,600)]
    [InlineData(320,600)]
    public void Weak_board_is_checked_against_h30_in_both_directions(long price, long expected)
    {
        var sales = SalesSignal.Empty with { H30 = 600 };
        var d = RepriceRules.Quote(99, 0, Board((5,price)), 0, new(), sales);
        Assert.True(d.Weak);
        Assert.Equal(expected, d.NewPrice);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(190)]
    public void Lemonette_bait_is_independent_of_quantity(int units)
        => Assert.Equal(944, Both(99, Board((units,520),(128,944),(10,945),(198,997)), SalesSignal.Empty, 943, 943).BaitBoundary);

    [Fact]
    public void Disabling_raise_guard_preserves_the_ten_percent_sales_band()
        => Assert.Equal(659, Both(99, Board((99,660)), Sales(99,600,600,600), 659, 200,
            settings: new() { MaxRaisePercent = 0 }).NewPrice);

    [Fact]
    public void Legacy_scalar_cache_cannot_supply_a_lot_for_pricing()
    {
        var cache = new MarketCache();
        cache.RestorePrices([new(5, 1, Now, 600, 700, 600)]);
        Assert.Null(cache.CachedScan(5, 1));
    }

    [Fact]
    public void Local_crystal_fallback_and_top_up_quote_the_resulting_lot()
    {
        var seller = new RetainerSnapshot { Key = "seller" };
        var original = new PlannedAction { Kind = PlannedActionKind.NewListing, ItemId = 18, Quantity = 2000,
            ResolveRestockPrice = true, CrystalTransfers = [new("other", 1000)] };
        var fallback = Assert.IsType<PlannedAction>(original.ForLocalCrystalVisit(seller, 0));
        Assert.Equal(1000, fallback.Quantity);
        Assert.True(fallback.ResolveRestockPrice);
        var board = Board((1000,32),(2000,40));
        var small = Both(fallback.Quantity, board, SalesSignal.Empty, 31, 31);
        Assert.Equal(32, small.LotPrice);

        var listed = new ListingEntry { ItemId = 18, Quantity = 1000, UnitPrice = 31 };
        var topUp = Assert.Single(StackTopUpPlanner.Plan(18, false, 2000, 9999, [("seller", listed)],
            [new("char.1.bag", null, 1000)]));
        var large = Both(topUp.Quantity, board, SalesSignal.Empty, 39, topUp.OldPrice);
        Assert.Equal(40, large.LotPrice);
    }

    [Fact]
    public void Demand_can_support_a_board_move_even_when_it_conflicts_with_valid_H()
    {
        var history = Enumerable.Range(1, 6).Select(i => new MarketSale(1, false, 99, 500, Now.AddHours(-i), $"prior{i}"))
            .Concat([new(1, false, 50, 900, Now, "A"), new(1, false, 50, 905, Now, "B")]);
        var signal = SalesSignal.Calculate(1, false, 99, history, [], Now);
        Assert.Equal(500, signal.H);
        Assert.True(signal.Valid);
        Assert.True(Both(99, Board((99,900)), signal, 899, 500).DemandSupported);
    }

    [Fact]
    public void Size_mismatch_uses_valid_H_before_the_weak_board()
    {
        var d = Both(99, Board((5,900)), Sales(99,590,600,610), 600, 900);
        Assert.Equal(0, d.LotPrice);
        Assert.Equal("recent_sales", d.Rule);
    }

    [Fact]
    public void Hold_precedes_floor_and_sale_supported_changes()
    {
        var d = RepriceRules.Quote(99, 400, Board((99,999)), 700, new(), Sales(99,590,600,610), held: true);
        Assert.Equal(RepriceReason.Held, d.Reason);
        Assert.False(d.Apply);
        Assert.Equal(400, d.NewPrice);
    }

    [Fact]
    public void Sweeping_many_lots_does_not_outweigh_three_independent_purchases()
    {
        var sweep = Enumerable.Range(0, 12).Select(i => new MarketSale(1, false, 99, 125, Now.AddSeconds(-i), "sweep"));
        var others = Enumerable.Range(0, 3).Select(i => new MarketSale(1, false, 99, 520, Now.AddHours(-1), $"buyer{i}"));
        var signal = SalesSignal.Calculate(1, false, 99, sweep.Concat(others), [], Now);
        Assert.Equal(4, signal.Groups);
        Assert.Equal(520, signal.H);
        Assert.True(signal.Valid);
    }

    [Theory]
    [InlineData(0, 780, 779, "unsupported_board")]
    [InlineData(0, 781, 600, "board_conflicts_with_sales")]
    [InlineData(30, 780, 779, "unsupported_board")]
    [InlineData(30, 781, 600, "board_conflicts_with_sales")]
    [InlineData(20, 720, 719, "unsupported_board")]
    [InlineData(20, 721, 600, "board_conflicts_with_sales")]
    public void Wall_threshold_is_strict_and_defaults_to_thirty_percent(double maxRaise, long price, long expected, string rule)
        => Assert.Equal(rule, Both(99, Board((99, price)), Sales(99, 600, 600, 600), expected, 700,
            settings: new() { MaxRaisePercent = maxRaise }).Rule);

    [Theory]
    [InlineData(40, 58, 78, RepriceReason.MaxRaise)]
    [InlineData(50, 34, 29, RepriceReason.MaxDrop)]
    public void Unsupported_non_wall_moves_still_obey_the_price_guards(long current, long price, long h, RepriceReason guard)
    {
        var d = RepriceRules.Quote(1000, current, Board((1000, price)), 0, new(), Sales(1000, h, h, h));
        Assert.Equal(price - 1, d.NewPrice);
        Assert.Equal("unsupported_board", d.Rule);
        Assert.Equal(guard, d.Reason);
        Assert.False(d.Apply);
    }

    [Fact]
    public void Demand_band_is_centered_on_the_board_price()
    {
        // 661 exceeds 110% of 600, but 600 is still within 10% of 661.
        Assert.True(Both(99, Board((99,661)), Sales(99,600,600,600), 660, 290).DemandSupported);
    }

    [Fact]
    public void Clicked_price_and_bait_are_scoped_to_the_reviewed_quantity_across_retainers()
    {
        var prices = new PriceMatchOverrides();
        prices.Queue(42, true, 519, q: 99);
        prices.BeginCycle();
        var bait = new BaitMatchOverrides();
        bait.Queue(42, true, 99);
        bait.BeginCycle();
        foreach (var units in new[] { 89, 99, 197 })
        {
            Assert.Equal(519, prices.ForPlan(42, true, units));
            Assert.True(bait.IncludeBaitForPlan(42, true, units));
            prices.Consume(42, true, units);
            bait.Consume(42, true, units);
        }
        Assert.Null(prices.ForPlan(42, true, 198));
        Assert.False(bait.IncludeBaitForPlan(42, true, 198));
        prices.BeginCycle();
        bait.BeginCycle();
        Assert.Null(prices.ForPlan(42, true, 99));
        Assert.False(bait.IncludeBaitForPlan(42, true, 99));
    }

    [Fact]
    public void Log_records_evidence_for_conflict_and_repeated_execution_decisions()
    {
        var file = Path.GetTempFileName();
        try
        {
            var log = new PricingDecisionLog(file, Assert.Fail);
            var d = RepriceRules.Quote(1, 500, Board((1,999)), 0, new(), Sales(1,600,610,620));
            for (var i = 0; i < 2; i++) log.Append("reprice", 5, 1, false, 1, 500, 0, d);
            var lines = File.ReadAllLines(file);
            Assert.Equal(2, lines.Length);
            using var row = JsonDocument.Parse(lines[0]);
            var data = row.RootElement.GetProperty("decision");
            Assert.Equal(1, data.GetProperty("version").GetInt32());
            Assert.Equal(1, data.GetProperty("Q").GetInt32());
            Assert.Equal(999, data.GetProperty("p").GetInt64());
            Assert.Equal(610, data.GetProperty("H").GetInt64());
            Assert.True(data.GetProperty("HValid").GetBoolean());
            Assert.Equal("board_conflicts_with_sales", data.GetProperty("rule").GetString());
        }
        finally { File.Delete(file); }
    }
}
