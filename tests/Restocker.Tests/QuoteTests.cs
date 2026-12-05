using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Restocker.Common;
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
        long floor = 0, RepriceSettings? settings = null, bool? apply = null,
        IReadOnlySet<string>? previousSellers = null)
    {
        settings ??= new();
        var restock = RestockPricing.Resolve(q, new(board, []), null, Now, 6, false, true, floor, settings, sales,
            previousSellers: _ => previousSellers);
        Assert.Equal(expected, restock.UnitPrice);
        RepriceDecision d = default;
        var plan = AutoRepricePlanner.Plan("key", "seller", [new(0, 1, false, q, current)], (_, _) => board,
            (_, _) => floor, settings, Now, onDecision: (_, decision, _, _) => d = decision, salesFor: (_, _, _) => sales,
            previousSellers: (_, _, _) => previousSellers);
        Assert.Equal(expected, d.NewPrice);
        Assert.Equal(apply ?? (expected != current), d.Apply);
        if (d.Apply)
            Assert.Equal(expected, Assert.Single(plan.Actions).UnitPrice);
        else
            Assert.Empty(plan.Actions);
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
    public void Ice_crystal_counts_an_oversized_offer_below_H()
    {
        var d = Both(1000, Board((205, 54), (2000, 56), (480, 57), (1000, 58), (1000, 59)),
            Sales(1000, 78, 78, 78), 55, 55);
        Assert.Equal(56, d.LotPrice);
        Assert.Equal(RepriceReason.NoChange, d.Reason);
        Assert.Equal("unsupported_board", d.Rule);
        Assert.False(d.Supported);
    }

    [Fact]
    public void Raw_larimar_keeps_its_undercut_against_a_42_unit_offer()
    {
        var d = Both(99, Board((42, 605), (50, 607), (47, 610), (99, 610), (5, 620)),
            Sales(99, 752), 604, 604);
        Assert.False(d.HValid);
        Assert.Equal(605, d.LotPrice);
        Assert.Equal(RepriceReason.NoChange, d.Reason);
    }

    [Fact]
    public void Spruce_log_ignores_a_36_unit_offer_when_an_hour_of_sales_is_49_point_5_units()
    {
        var d = Both(99, Board((36, 718), (99, 719), (99, 722), (6, 760), (10, 760)),
            Sales(99, 777, 777, 777), 718, 717);
        Assert.True(d.HValid);
        Assert.Equal(719, d.LotPrice);
        Assert.Equal(RepriceReason.Undercut, d.Reason);
    }

    [Fact]
    public void Raw_amber_skips_the_three_unit_offer()
    {
        var d = Both(99, Board((3, 730), (99, 750), (99, 750), (99, 750), (99, 750)),
            SalesSignal.Empty, 749, 729);
        Assert.Equal(750, d.LotPrice);
    }

    [Fact]
    public void Flax_keeps_its_existing_undercut()
    {
        var d = Both(99, Board((99, 425), (99, 425), (99, 425), (23, 472), (99, 473)),
            Sales(99, 473, 473, 473), 424, 424);
        Assert.Equal(425, d.LotPrice);
        Assert.Equal(RepriceReason.NoChange, d.Reason);
        Assert.Equal("unsupported_board", d.Rule);
        Assert.False(d.Supported);
    }

    [Fact]
    public void Wind_crystal_uses_the_single_500_unit_offer()
    {
        var d = Both(1000, Board((240, 65), (276, 68), (500, 70), (2280, 70), (2280, 70)),
            SalesSignal.Empty, 69, 0);
        Assert.Equal(70, d.LotPrice);
    }

    [Fact]
    public void Lightning_crystal_skips_the_110_unit_offer()
    {
        var d = Both(1000, Board((110, 51), (1000, 53), (9999, 55)), SalesSignal.Empty, 52, 0);
        Assert.Equal(53, d.LotPrice);
    }

    [Fact]
    public void Ice_cluster_skips_the_77_unit_and_oversized_offers()
    {
        var d = Both(1000, Board((77, 49), (4000, 50), (4242, 50), (9999, 51), (1000, 53)),
            SalesSignal.Empty, 52, 0);
        Assert.Equal(53, d.LotPrice);
    }

    [Theory]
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
    [InlineData(1, false)]
    [InlineData(2, true)]
    [InlineData(3, true)]
    public void Lightning_recovery_needs_enough_stock_and_two_external_buyers(int lots, bool supported)
    {
        MarketSale[] market = [new(1, false, 2000, 29, Now, "A"), new(1, false, 3333, 39, Now.AddHours(-2), "B"),
            new(1, false, 1001, 40, Now.AddMinutes(-2), "A")];
        var own = new ListingRecord { ItemId = 1, Quantity = 2000, SoldGrossGil = 58000, SaleTimeUtc = Now };
        var sales = SalesSignal.Calculate(1, false, 2000, market, [own], Now);
        Assert.DoesNotContain(sales.Recent, s => s.UnitPrice == 29);
        Assert.False(sales.Valid);
        var d = Both(2000, Enumerable.Repeat(new MarketOffer(40, "R", 1001), lots).ToArray(), sales, 39, 29, apply: supported);
        Assert.Equal(supported, d.Supported);
        Assert.Equal(supported ? RepriceReason.Undercut : RepriceReason.MaxRaise, d.Reason);
    }

    [Fact]
    public void Cordia_wall_does_not_override_completed_sales()
    {
        var sales = Sales(23, 375, 386, 420, 485, 490);
        // 969 is still a wall, but the target is the top of what buyers paid (P80 485), not the median.
        Assert.Equal("board_conflicts_with_sales", Both(23, Board((23,969),(23,969),(23,969)), sales, 485, 374).Rule);
    }

    [Fact]
    public void Mythril_recovered_board_is_not_a_wall_after_our_own_dip()
    {
        // 2026-12-03: buyers paid 359-373 for full lots, then our undercut chain dragged the latest sales to 250.
        // Five 99-lots at 470 are within 30% of what buyers proved they pay, so follow the board instead of dumping to 250.
        var sales = SalesSignal.Calculate(1, false, 99, new[]
        {
            new MarketSale(1, false, 99, 250, Now.AddHours(-7), "higher"),
            new MarketSale(1, false, 99, 250, Now.AddHours(-7).AddSeconds(5), "higher"),
            new MarketSale(1, false, 99, 250, Now.AddHours(-3), "other"),
            new MarketSale(1, false, 99, 365, Now.AddHours(-13), "cherry"),
            new MarketSale(1, false, 96, 373, Now.AddHours(-13).AddMinutes(12), "cherry"),
            new MarketSale(1, false, 99, 359, Now.AddHours(-21), "yumi"),
        }, [], Now);
        Assert.Equal(250, sales.H);
        var d = Both(99, Board((99,470),(99,470),(99,470),(99,470),(99,470)), sales, 469, 489);
        Assert.Equal("unsupported_board", d.Rule);
    }

    [Fact]
    public void Majestic_single_high_sale_does_not_dissolve_the_wall()
    {
        var sales = Sales(1, 59000, 59500, 60000, 58000, 61000, 150000);
        var d = Both(1, Board((1,150000),(2,150000),(1,1300000)), sales, sales.WallReference!.Value, 59941);
        Assert.Equal("board_conflicts_with_sales", d.Rule);
        Assert.True(d.NewPrice <= 61000);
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
    [InlineData(1000,299,false)]
    [InlineData(1000,300,true)]
    [InlineData(1000,1999,true)]
    [InlineData(1000,2000,false)]
    [InlineData(99,29,false)]
    [InlineData(99,30,true)]
    [InlineData(99,197,true)]
    [InlineData(99,198,false)]
    public void Lot_boundaries_round_up_and_exclude_double_the_quantity(int q, int units, bool eligible)
        => Assert.Equal(eligible, RepriceRules.SameLot(q, units));

    [Theory]
    [InlineData(300, 299, 32, 32, 32)]
    [InlineData(299, 299, 32, 32, 0)]
    [InlineData(299, 500, 32, 33, 33)]
    public void Lot_price_requires_one_eligible_offer_without_combining_quantities(int a, int b, long x, long y, long p)
        => Assert.Equal(p, RepriceRules.Quote(1000, 0, Board((a, x), (b, y)), 0, new(), SalesSignal.Empty).LotPrice);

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
        var board = Board((599, 32), (2000, 40));
        var small = Both(fallback.Quantity, board, SalesSignal.Empty, 31, 31);
        Assert.Equal(32, small.LotPrice);

        var listed = new ListingEntry { ItemId = 18, Quantity = 1000, UnitPrice = 31 };
        var topUp = Assert.Single(StackTopUpPlanner.Plan(18, false, 2000, 9999, [("seller", listed)],
            [new("char.1.bag", null, 1000)]));
        var large = Both(topUp.Quantity, board, SalesSignal.Empty, 39, topUp.OldPrice);
        Assert.Equal(40, large.LotPrice);
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(2, true)]
    public void Demand_supports_a_board_move_after_stock_crosses_tolerance(int lots, bool demandSupported)
    {
        var history = Enumerable.Range(1, 6).Select(i => new MarketSale(1, false, 99, 500, Now.AddHours(-i), $"prior{i}"))
            .Concat([new(1, false, 50, 900, Now, "A"), new(1, false, 50, 905, Now, "B")]);
        var signal = SalesSignal.Calculate(1, false, 99, history, [], Now);
        Assert.Equal(500, signal.H);
        Assert.True(signal.Valid);
        var board = Enumerable.Repeat(new MarketOffer(900, "R", 99), lots).ToArray();
        var d = Both(99, board, signal, 899, 500);
        Assert.Equal(demandSupported, d.DemandSupported);
        Assert.Equal(demandSupported ? "supported_board" : "off_class_board_capped_by_sales", d.Rule);
    }

    [Fact]
    public void Mythril_ore_undercuts_the_off_class_board_with_valid_H()
    {
        var board = Board((18, 499), (15, 580));
        var sales = SalesSignal.Calculate(1, false, 99,
            new[] { 0, 1, 15 }.Select(h => new MarketSale(1, false, 64, 250, Now.AddHours(-h), $"buyer{h}")), [], Now);
        var d = Both(99, board, sales, 498, 250);
        Assert.Equal(12.8m, d.Velocity);
        Assert.Equal(499, d.LotPrice);
        Assert.Equal("off_class_board_capped_by_sales", d.Rule);
        Assert.True(d.Supported);
    }

    [Theory]
    [InlineData(18, 99)]
    [InlineData(198, 15)]
    public void A_comparable_wall_or_an_oversized_trigger_keeps_the_recent_sales_price(int firstUnits, int nextUnits)
    {
        var d = Both(99, Board((firstUnits, 499), (nextUnits, 580)),
            Sales(99, 250, 250, 250) with { Velocity = 12.8m }, 250, 499);
        Assert.Equal(499, d.LotPrice);
        Assert.Equal("board_conflicts_with_sales", d.Rule);
    }

    [Theory]
    [InlineData("Raw Amber", 99, 11, 750, 3)]
    [InlineData("Raw Larimar", 99, 15, 605, 0)]
    [InlineData("Spruce Log", 99, 15, 718, 0)]
    [InlineData("Fire Crystal", 1000, 500, 55, 0)]
    [InlineData("Fire Crystal accumulation", 1000, 500, 52, 400)]
    [InlineData("6000-unit lot", 6000, 500, 50, 0)]
    public void Competes_against_the_first_price_crossing_one_hour_of_sales(string item, int q, int velocity,
        long competitor, long ahead)
    {
        var board = item switch
        {
            "Raw Amber" => Board((3, 730), (99, 750), (99, 750), (99, 750), (99, 750)),
            "Raw Larimar" => Board((42, 605), (50, 607), (47, 610), (99, 610)),
            "Spruce Log" => Board((36, 718), (99, 719), (99, 722)),
            "Fire Crystal" => Board((4000, 55), (2000, 58), (3333, 58)),
            "Fire Crystal accumulation" => Board((200, 50), (200, 51), (300, 52), (1000, 53)),
            _ => Board((2999, 50), (2999, 51)),
        };
        var d = Both(q, board, SalesSignal.Empty with { Velocity = velocity }, competitor - 1, 0);
        Assert.Equal(competitor, d.LotPrice);
        Assert.Equal(velocity, d.Tolerance);
        Assert.Equal(ahead, d.AheadUnits);
        Assert.Equal(60m * ahead / velocity, d.AheadMinutes);
        Assert.Equal("tolerance", d.Trigger);
        Assert.Null(d.RepeatSeller);
    }

    [Fact]
    public void Majestic_polish_one_unit_is_more_than_one_hour_of_sales()
    {
        var sales = SalesSignal.Calculate(1, false, 1,
            new[] { 0, 1, 25 }.Select(h => new MarketSale(1, false, 1, 59_943, Now.AddHours(-h), $"buyer{h}")), [], Now);
        var d = Both(1, Board((1, 59_942), (1, 150_000)), sales, 59_941, 59_943);
        Assert.Equal(0.12m, d.Velocity);
        Assert.Equal(59_942, d.LotPrice);
    }

    [Fact]
    public void Raw_amber_rescan_in_the_same_cycle_is_not_a_previous_scan()
    {
        // Full cycle 2026-12-03 04:20 and 04:22: the second visit must not count Averill's 30 units as a repeat.
        // Fast item: 100/h tolerates 100 units ahead, so only the repeat rule can make a comparable lot a competitor.
        MarketOffer[] board = [new(730, "Averill", 30), new(750, "B", 99), new(750, "B", 99), new(750, "B", 99)];
        var history = new AheadStockHistory();
        history.Record(5, 1, false, Now.AddMinutes(-2), 749, board);
        history.Record(5, 1, false, Now, 749, board);
        var d = Both(99, board, SalesSignal.Empty with { Velocity = 100 }, 749, 749,
            previousSellers: history.PreviousSellers(5, 1, false, Now, Now));
        Assert.Equal(750, d.LotPrice);
        Assert.Equal("tolerance", d.Trigger);

        // An earlier cycle an hour before still counts after the quick rescan.
        var cycles = new AheadStockHistory();
        cycles.Record(5, 1, false, Now.AddHours(-1), 749, board);
        cycles.Record(5, 1, false, Now.AddMinutes(-2), 749, board);
        cycles.Record(5, 1, false, Now, 749, board);
        var repeat = Both(99, board, SalesSignal.Empty with { Velocity = 100 }, 729, 749,
            previousSellers: cycles.PreviousSellers(5, 1, false, Now, Now));
        Assert.Equal(730, repeat.LotPrice);
        Assert.Equal("repeat_seller", repeat.Trigger);
    }

    [Fact]
    public void Raw_amber_keeps_undercutting_a_repeat_seller_instead_of_flapping_back()
    {
        MarketOffer[] board = [new(730, "Ali", 30), new(750, "B", 99), new(750, "B", 99), new(750, "B", 99), new(750, "B", 99)];
        var history = new AheadStockHistory();
        history.Record(5, 1, false, Now.AddHours(-2), 749, board);
        // We undercut Ali to 729 last scan; Ali at 730 is no longer cheaper than us but must stay tracked.
        history.Record(5, 1, false, Now.AddHours(-1), 729, board);
        history.Record(5, 1, false, Now, 729, board);
        var d = Both(99, board, SalesSignal.Empty with { Velocity = 100 }, 729, 729,
            previousSellers: history.PreviousSellers(5, 1, false, Now, Now));
        Assert.Equal(730, d.LotPrice);
        Assert.Equal("repeat_seller", d.Trigger);
    }

    [Theory]
    [InlineData(1, 730, "repeat_seller", "Ali")]
    [InlineData(3, 730, "repeat_seller", "Ali")]
    [InlineData(4, 750, "tolerance", null)]
    public void Raw_amber_counts_a_previously_cheaper_seller_until_the_scan_expires(int hours,
        long competitor, string trigger, string? seller)
    {
        MarketOffer[] board = [new(730, "Ali", 30), new(750, "B", 99), new(750, "B", 99), new(750, "B", 99), new(750, "B", 99)];
        var history = new AheadStockHistory();
        history.Record(5, 1, false, Now.AddHours(-hours), 749, board);
        history.Record(5, 1, false, Now, 749, board);
        var d = Both(99, board, SalesSignal.Empty with { Velocity = 100 }, competitor - 1, 749,
            previousSellers: history.PreviousSellers(5, 1, false, Now, Now));
        Assert.Equal(competitor, d.LotPrice);
        Assert.Equal(trigger, d.Trigger);
        Assert.Equal(seller, d.RepeatSeller);
    }

    [Fact]
    public void Repeat_seller_with_a_small_pile_stays_with_the_tolerance_rule()
    {
        // 2026-12-03 Dense Aluminum: Sordini's 5 units at 499 repeated, and would have dragged our 99-lot from 592.
        var board = Board((5, 499), (7, 504), (6, 587), (99, 987));
        var history = new AheadStockHistory();
        history.Record(5, 1, false, Now.AddHours(-1), 592, board);
        var d = RepriceRules.Quote(99, 592, board, 0, new(), SalesSignal.Empty with { Velocity = 25.8m },
            previousCheaperSellers: history.PreviousSellers(5, 1, false, Now, Now));
        Assert.Equal(987, d.LotPrice);
        Assert.Equal("tolerance", d.Trigger);
    }

    [Fact]
    public void Raw_amber_applies_a_custom_thirty_minute_tolerance()
    {
        var d = Both(99, Board((6, 730), (99, 750)), SalesSignal.Empty with { Velocity = 11 }, 729, 749,
            settings: new() { AheadToleranceMinutes = 30 });
        Assert.Equal(5.5m, d.Tolerance);
        Assert.Equal(730, d.LotPrice);
    }

    [Fact]
    public void Stock_equal_to_the_tolerance_leaves_p_zero_and_keeps_the_filtered_board_for_fallback()
    {
        var board = Board((80, 100), (5, 500), (6, 510));
        var d = Both(99, board, Sales(99, 300, 300, 300) with { Velocity = 11 }, 499, 300);
        Assert.Equal(500, d.BaitBoundary);
        Assert.Equal(0, d.LotPrice);
        Assert.Equal(11, d.AheadUnits);
        Assert.Equal(60, d.AheadMinutes);
        Assert.Null(d.Trigger);
    }

    [Fact]
    public void Two_sales_keep_the_old_lot_rule_even_with_a_repeat_seller()
    {
        var d = Both(99, Board((3, 730), (99, 750)), Sales(99, 750, 750), 749, 729,
            previousSellers: new HashSet<string> { "rival" });
        Assert.Null(d.Velocity);
        Assert.Null(d.Tolerance);
        Assert.Null(d.AheadMinutes);
        Assert.Equal(750, d.LotPrice);
        Assert.Equal(3, d.AheadUnits);
        Assert.Equal("lot_rule", d.Trigger);
    }

    [Fact]
    public void Dense_aluminum_bait_notice_names_recent_sales_in_chat_and_runs()
    {
        var board = Board((5, 499), (6, 587), (99, 987), (99, 1091));
        var d = Both(99, board, Sales(99, 592, 592, 592), 592, 987);
        var notice = BaitNotice.FromQuote(1, false, "Retainer", BaitFinder.Dropped(board, d.BaitBoundary), d);
        Assert.Equal(987, notice.RealLowest);
        Assert.Equal(2, notice.Baits.Count);
        Assert.Contains("priced from recent sales 592", BaitFinder.Format("Dense Aluminum Ore", notice));
        Assert.Contains("priced from recent sales 592", ChatSummary.Bait(notice).Detail);
    }

    [Theory]
    [InlineData(250, 3000, 5, 900, 500, "off_class_board_capped_by_sales")]
    [InlineData(300, 280, 10, 280, 300, "recent_sales")]
    [InlineData(300, 301, 10, 400, 300, "off_class_board_capped_by_sales")]
    public void Valid_H_sets_the_bounds_for_an_off_class_board(long h, long price, int units, long current,
        long expected, string rule)
    {
        var d = Both(99, Board((units, price)), Sales(99, h, h, h), expected, current);
        Assert.Equal(0, d.LotPrice);
        Assert.Equal(rule, d.Rule);
        Assert.True(d.Supported);
    }

    [Fact]
    public void Valid_H_uses_the_cheapest_off_class_offer_after_bait_filtering()
    {
        var d = Both(99, Board((5, 100), (15, 410), (18, 460)), Sales(99, 300, 300, 300), 407, 300,
            settings: new() { UndercutGil = 3 });
        Assert.Equal(410, d.BaitBoundary);
        Assert.Equal("off_class_board_capped_by_sales", d.Rule);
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
        foreach (var units in new[] { 30, 99, 197 })
        {
            Assert.Equal(519, prices.ForPlan(42, true, units));
            Assert.True(bait.IncludeBaitForPlan(42, true, units));
            prices.Consume(42, true, units);
            bait.Consume(42, true, units);
        }
        Assert.Null(prices.ForPlan(42, true, 29));
        Assert.False(bait.IncludeBaitForPlan(42, true, 29));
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
            Assert.Equal(0.5m, data.GetProperty("velocity").GetDecimal());
            Assert.Equal(0.5m, data.GetProperty("tolerance").GetDecimal());
            Assert.Equal(0, data.GetProperty("aheadUnits").GetInt64());
            Assert.Equal(0, data.GetProperty("aheadMinutes").GetDecimal());
            Assert.Equal("tolerance", data.GetProperty("trigger").GetString());
            Assert.Equal(JsonValueKind.Null, data.GetProperty("repeatSeller").ValueKind);
            Assert.Equal("board_conflicts_with_sales", data.GetProperty("rule").GetString());
        }
        finally { File.Delete(file); }
    }

    [Fact]
    public void Bomb_ash_empty_board_without_an_observation_keeps_the_live_price()
    {
        // A timed-out fetch fell back to a cached row with no offers and no observation: not a real empty board.
        var sales = Sales(99, 300, 300, 300);
        RepriceDecision d = default;
        var plan = AutoRepricePlanner.Plan("key", "seller", [new(13, 1, false, 99, 357)], (_, _) => [],
            (_, _) => 0, new(), Now, onDecision: (_, decision, _, _) => d = decision, salesFor: (_, _, _) => sales,
            marketTimedOut: _ => true);
        Assert.False(d.Apply);
        Assert.Equal(357, d.NewPrice);
        Assert.Equal(RepriceReason.NoData, d.Reason);
        Assert.Empty(plan.Actions);

        // The same empty board read by this scan is evidence: price from recent sales.
        plan = AutoRepricePlanner.Plan("key", "seller", [new(13, 1, false, 99, 357)], (_, _) => [],
            (_, _) => 0, new(), Now, onDecision: (_, decision, _, _) => d = decision, salesFor: (_, _, _) => sales,
            observationForPlan: () => new BoardObservation("confirmed_empty", Now));
        Assert.True(d.Apply);
        Assert.Equal(300, Assert.Single(plan.Actions).UnitPrice);
    }
}
