using System;
using System.Collections.Generic;
using System.Linq;

namespace Restocker.Market;

/// <summary>Why a listing got (or did not get) a new price. Written to price-history.csv.</summary>
public enum RepriceReason
{
    /// <summary>Lowest competitor - undercut.</summary>
    Undercut,

    /// <summary>Like Undercut, but one or two bait listings at the bottom of the board were ignored.</summary>
    Outlier,

    /// <summary>Target was below the per-item floor; clamped to the floor.</summary>
    Floor,

    /// <summary>Target dropped more than the allowed percentage; not applied.</summary>
    MaxDrop,

    /// <summary>Already at the target price.</summary>
    NoChange,

    /// <summary>No competitor listing on the board (only own retainers, or none).</summary>
    NoCompetitor,

    /// <summary>Fetch failed to reach a search, slot mismatched, or a game call failed.</summary>
    Error,

    /// <summary>Applied from the manual plan-then-apply table.</summary>
    Manual,

    /// <summary>Automatic cycles are disabled for this item and quality.</summary>
    Held,
    MaxRaise,
    NoData,
    RecentSales,
    WeakEvidence,
}

public sealed class RepriceSettings
{
    public int UndercutGil { get; init; } = 1;

    /// <summary>Skip when the new price is more than this % below the current price. 0 disables.</summary>
    public double MaxDropPercent { get; init; } = 30;
    public double MaxRaisePercent { get; init; } = 30;
    public int AheadToleranceMinutes { get; init; } = 60;

    public int OutlierMaxGroupSize { get; init; } = 2;
    public double OutlierGapRatio { get; init; } = 1.5;
}

public readonly record struct RepriceDecision(
    long NewPrice,
    bool Apply,
    RepriceReason Reason,
    long LowestCompetitor)
{
    // Fork: manual prefill keeps the proposed price for either guarded change.
    public bool MarkForReview => Reason is RepriceReason.MaxDrop or RepriceReason.MaxRaise;
    public bool BypassedMaxDrop { get; init; }
    internal int Quantity { get; init; }
    internal BoardObservation? Observation { get; init; }
    internal IReadOnlyList<MarketOffer>? Offers { get; init; }
    internal int PurchaseGroups { get; init; }
    internal int KnownBuyers { get; init; }
    internal int OwnSalesRemoved { get; init; }
    internal bool DemandSupported { get; init; }
    internal bool Supported { get; init; }
    internal bool Weak { get; init; }
    internal string? Rule { get; init; }
    internal long? H { get; init; }
    internal bool HValid { get; init; }
    internal long? H30 { get; init; }
    internal long? Own { get; init; }
    internal long LotPrice { get; init; }
    internal long BaitBoundary { get; init; }
    internal bool MatchedBait { get; init; }
    internal bool MatchedPrice { get; init; }
    internal long ClampedFloor { get; init; }
    internal decimal? Velocity { get; init; }
    internal decimal? Tolerance { get; init; }
    internal long AheadUnits { get; init; }
    internal decimal? AheadMinutes { get; init; }
    internal string? Trigger { get; init; }
    internal string? RepeatSeller { get; init; }
    internal long? BaitSalesBasis => Rule switch
    {
        "board_conflicts_with_sales" or "recent_sales" or "off_class_board_capped_by_sales" => H,
        "off_class_board_guarded_by_h30" or "sales_30d" => H30,
        "own_sale_30d" => Own,
        _ => null,
    };
}

/// <summary>
/// Quotes the requested lot against observed offers and completed external sales.
/// The caller selects the competitor pool using the listing's Match quality setting.
/// </summary>
public static class RepriceRules
{
    public static string ReasonCode(RepriceReason r) => r switch
    {
        RepriceReason.Undercut => "undercut",
        RepriceReason.Outlier => "outlier",
        RepriceReason.Floor => "floor",
        RepriceReason.MaxDrop => "max_drop",
        RepriceReason.MaxRaise => "max_raise",
        RepriceReason.NoChange => "no_change",
        RepriceReason.NoCompetitor => "no_competitor",
        RepriceReason.RecentSales => "recent_sales",
        RepriceReason.WeakEvidence => "weak_evidence",
        RepriceReason.NoData => "no_data",
        RepriceReason.Error => "error",
        RepriceReason.Manual => "manual",
        RepriceReason.Held => "held",
        _ => r.ToString().ToLowerInvariant(),
    };

    private static bool MeetsLotMinimum(int q, int units) => q > 0 && 10L * units >= 3L * q;

    internal static bool SameLot(int q, int units) => MeetsLotMinimum(q, units) && units < 2L * q;

    internal static long LotPrice(IEnumerable<MarketOffer> offers, int q) =>
        offers.FirstOrDefault(o => SameLot(q, o.Quantity)).Price;

    internal static RepriceDecision Quote(int quantity, long current, IReadOnlyList<MarketOffer> offers,
        long floor, RepriceSettings settings, SalesSignal sales, bool includeBait = false,
        long? reviewedPrice = null, bool reviewedFloor = false, bool held = false,
        IReadOnlySet<string>? previousCheaperSellers = null)
    {
        var tolerance = sales.Velocity * Math.Max(0, settings.AheadToleranceMinutes) / 60;
        var result = Choose(quantity, current, offers, floor, settings, sales, includeBait, reviewedPrice, reviewedFloor,
            held, tolerance, previousCheaperSellers);
        return result with
        {
            Quantity = quantity, H = sales.H, HValid = sales.Valid, H30 = sales.H30, Own = sales.Own, Offers = offers,
            PurchaseGroups = sales.Groups, KnownBuyers = sales.KnownBuyers, OwnSalesRemoved = sales.MatchedOwn,
            Velocity = sales.Velocity, Tolerance = tolerance,
            AheadMinutes = sales.Velocity is > 0 ? 60 * result.AheadUnits / sales.Velocity : null
        };
    }

    private static RepriceDecision Choose(int quantity, long current, IReadOnlyList<MarketOffer> offers,
        long floor, RepriceSettings settings, SalesSignal sales, bool includeBait,
        long? reviewedPrice, bool reviewedFloor, bool held, decimal? tolerance, IReadOnlySet<string>? previousCheaperSellers)
    {
        if (held) return new(current, false, RepriceReason.Held, 0);
        if (quantity <= 0 || floor > uint.MaxValue) return new(current, false, RepriceReason.Error, 0);
        var board = offers.Where(o => o.Price is > 0 and <= uint.MaxValue && o.Quantity > 0).OrderBy(o => o.Price).ToArray();
        var boundary = LowestPriceResolver.Pick(board.Select(o => o.Price).ToArray(), settings.OutlierMaxGroupSize, settings.OutlierGapRatio);
        if (board.Length > 0 && sales.BaitReference is { } reference && board[0].Price * 10m >= reference * 9m)
            boundary = board[0].Price;
        var filtered = board.Where(o => o.Price >= boundary).ToArray();
        var bait = includeBait ? LotPrice(board.Where(o => o.Price < boundary), quantity) : 0;
        var matchedBait = bait > 0;
        var (p, trigger, repeatSeller) = matchedBait
            ? (bait, "lot_rule", null)
            : Competitor(filtered, quantity, tolerance, previousCheaperSellers);
        var aheadUnits = filtered.TakeWhile(o => p == 0 || o.Price < p).Sum(o => (long)o.Quantity);
        var undercut = Math.Max(0, settings.UndercutGil);
        var demand = p > 0 && sales.Supports(p, quantity);
        var supported = !matchedBait && p > 0 && (sales.Valid && SalesSignal.Within(p, sales.H!.Value) || demand);
        var wallPercent = settings.MaxRaisePercent > 0 ? settings.MaxRaisePercent : 30;
        var wall = !matchedBait && p > 0 && sales.Valid && !demand && ChangePercent(sales.WallReference!.Value, p) > wallPercent;
        var reason = !matchedBait && board.Length > 0 && boundary > board[0].Price ? RepriceReason.Outlier : RepriceReason.Undercut;
        string rule;
        long target;
        if (p > 0 && !wall)
        {
            target = p - undercut;
            rule = matchedBait ? "match_bait" : supported ? "supported_board" : "unsupported_board";
        }
        else if (sales.Valid)
        {
            // Behind a wall, price at the top of what buyers have proven they pay, not at a possibly self-made dip.
            target = wall ? sales.WallReference!.Value : sales.H!.Value;
            reason = RepriceReason.RecentSales;
            rule = p > 0 ? "board_conflicts_with_sales" : "recent_sales";
            supported = true;
            if (p == 0 && boundary > 0 && boundary - undercut >= target)
            {
                target = Math.Min(boundary - undercut, 2 * target);
                rule = "off_class_board_capped_by_sales";
            }
            // The off-class cap still applies when only small stacks triggered and no comparable lot forms a wall.
            else if (wall && tolerance.HasValue && !filtered.Any(o => SameLot(quantity, o.Quantity)
                || o.Price <= p && MeetsLotMinimum(quantity, o.Quantity)))
            {
                target = Math.Min(p - undercut, 2 * sales.H!.Value);
                rule = "off_class_board_capped_by_sales";
            }
        }
        else if (boundary > 0)
        {
            target = Math.Max(1, boundary - undercut);
            rule = "off_class_board";
            if (sales.H30 is { } basis && Math.Abs(target - basis) * 10m > 3m * basis)
            {
                target = basis;
                rule = "off_class_board_guarded_by_h30";
            }
            reason = RepriceReason.WeakEvidence;
        }
        else if ((sales.H30 ?? sales.Own) is { } thin)
        {
            target = thin;
            reason = RepriceReason.WeakEvidence;
            rule = sales.H30.HasValue ? "sales_30d" : "own_sale_30d";
        }
        else return new(current, false, RepriceReason.NoCompetitor, 0) { Rule = "wait", AheadUnits = aheadUnits };

        var weak = reason == RepriceReason.WeakEvidence;
        var clamped = floor > Math.Max(1, target) ? floor : 0;
        target = Math.Clamp(Math.Max(floor, target), 1, uint.MaxValue);
        if (clamped > 0 && reason is RepriceReason.Outlier or RepriceReason.Undercut) reason = RepriceReason.Floor;
        var d = new RepriceDecision(target, true, reason, p > 0 ? p : boundary)
        {
            LotPrice = p, BaitBoundary = boundary, Rule = rule, Supported = supported, DemandSupported = demand, Weak = weak,
            ClampedFloor = clamped, MatchedBait = matchedBait,
            AheadUnits = aheadUnits, Trigger = trigger, RepeatSeller = repeatSeller
        };
        if (target == current) return d with { Apply = false, Reason = RepriceReason.NoChange };
        if (supported || LimitExceeded(current, target, settings.MaxDropPercent, settings.MaxRaisePercent) is not { } guard)
            return d;
        if (matchedBait && guard == RepriceReason.MaxDrop) return d with { BypassedMaxDrop = true };
        if (!matchedBait && reviewedPrice is > 0 && (guard != RepriceReason.MaxRaise || clamped == 0 || reviewedFloor && reviewedPrice == clamped)
            && Math.Sign(target - current) == Math.Sign(reviewedPrice.Value - current)
            && Math.Abs(target - current) <= Math.Abs(reviewedPrice.Value - current) + reviewedPrice.Value * 0.05m)
            return d with { MatchedPrice = true };
        return d with { Apply = false, Reason = guard };
    }

    private static (long Price, string? Trigger, string? Seller) Competitor(IReadOnlyList<MarketOffer> offers,
        int quantity, decimal? tolerance, IReadOnlySet<string>? previousCheaperSellers)
    {
        if (tolerance == null)
        {
            var price = LotPrice(offers, quantity);
            return (price, price > 0 ? "lot_rule" : null, null);
        }

        long units = 0;
        foreach (var offer in offers)
        {
            units += offer.Quantity;
            if (units > tolerance) return (offer.Price, "tolerance", null);
            // Only a seller relisting a comparable lot can starve our turn; small piles stay with the tolerance rule.
            if (MeetsLotMinimum(quantity, offer.Quantity) && previousCheaperSellers?.Contains(offer.SellerKey) == true)
                return (offer.Price, "repeat_seller", string.IsNullOrWhiteSpace(offer.Seller) ? offer.SellerKey : offer.Seller);
        }
        return default;
    }

    public static RepriceReason? LimitExceeded(long current, long proposed, double maxDrop, double maxRaise)
    {
        if (current <= 0 || proposed <= 0) return null;
        var change = ChangePercent(current, proposed);
        if (maxRaise > 0 && change > maxRaise) return RepriceReason.MaxRaise;
        if (maxDrop > 0 && -change > maxDrop) return RepriceReason.MaxDrop;
        return null;
    }

    public static double ChangePercent(long current, long proposed) => (proposed - current) * 100.0 / current;
}
