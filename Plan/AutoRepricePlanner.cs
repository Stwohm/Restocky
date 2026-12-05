using System;
using System.Collections.Generic;
using Restocker.Data;
using Restocker.Market;

namespace Restocker.Plan;

/// <summary>
/// Turns one retainer's live listings + freshly fetched competitor prices into
/// Reprice actions (to apply) and history rows for everything not applied.
/// Pure logic; the executor supplies live data and writes the rows.
/// </summary>
public static class AutoRepricePlanner
{
    public sealed class Result
    {
        public List<PlannedAction> Actions { get; } = new();

        /// <summary>History rows for listings that will NOT be changed (applied=false).</summary>
        public List<PriceHistoryRow> NotApplied { get; } = new();

        /// <summary>Competitor listings ignored as bait, one notice per (item, hq).</summary>
        public List<BaitNotice> Baits { get; } = new();
        internal Dictionary<(int Slot, uint ItemId, bool IsHq), long> BaitPrices { get; } = new();

        public int HeldCount { get; internal set; }
    }

    /// <param name="competitors">
    /// Competitor prices (ascending, own retainers excluded) fetched in THIS cycle for (item, hq),
    /// or null when no fresh data exists for it.
    /// </param>
    internal static Result Plan(
        string retainerKey,
        string retainerName,
        IReadOnlyList<LiveListing> listings,
        Func<uint, bool, IReadOnlyList<MarketOffer>?> competitors,
        Func<uint, bool, long> floorFor,
        RepriceSettings settings,
        DateTime nowUtc,
        Func<uint, bool, bool>? isHeld = null,
        Action<LiveListing, RepriceDecision, IReadOnlyList<MarketOffer>, IReadOnlyList<MarketOffer>>? onDecision = null,
        Func<uint, bool, int, bool>? includeBaitForPlan = null,
        Func<uint, bool>? marketTimedOut = null,
        Func<uint, bool, int, long?>? reviewedPrice = null,
        Func<uint, bool, int, bool>? reviewedFloor = null,
        Func<uint, bool, int, SalesSignal>? salesFor = null, Func<BoardObservation?>? observationForPlan = null,
        Func<uint, bool, BoardObservation?, IReadOnlySet<string>?>? previousSellers = null)
    {
        var result = new Result();
        foreach (var l in listings)
        {
            var held = isHeld?.Invoke(l.ItemId, l.IsHQ) == true;
            var offers = held ? null : competitors(l.ItemId, l.IsHQ);
            var reviewed = reviewedPrice?.Invoke(l.ItemId, l.IsHQ, l.Quantity);
            var floorReviewed = reviewedFloor?.Invoke(l.ItemId, l.IsHQ, l.Quantity) == true;
            var observation = offers == null ? null : observationForPlan?.Invoke();
            var d = RepriceRules.Quote(l.Quantity, l.UnitPrice, offers ?? [], floorFor(l.ItemId, l.IsHQ), settings,
                held ? SalesSignal.Empty : salesFor?.Invoke(l.ItemId, l.IsHQ, l.Quantity) ?? SalesSignal.Empty,
                !held && includeBaitForPlan?.Invoke(l.ItemId, l.IsHQ, l.Quantity) == true, reviewed, floorReviewed, held,
                previousSellers?.Invoke(l.ItemId, l.IsHQ, observation)) with { Observation = observation };
            if (held) result.HeldCount++;
            if (offers == null && d.Reason == RepriceReason.NoCompetitor)
                d = d with { Reason = marketTimedOut?.Invoke(l.ItemId) == true ? RepriceReason.NoData : RepriceReason.Error };
            // An empty board is only evidence when we know this scan read it. A missing scan, or a cached row
            // without an observation (e.g. a timed-out fetch), must not move a live listing to recent sales.
            else if (!held && d.Apply && (offers == null || offers.Count == 0 && observation == null))
                d = d with { Apply = false, NewPrice = l.UnitPrice,
                    Reason = marketTimedOut?.Invoke(l.ItemId) == true ? RepriceReason.NoData : RepriceReason.Error };
            var undercutters = MarketOfferFormat.Undercutters(offers ?? [], l.UnitPrice);
            var dropped = d.MatchedBait ? [] : BaitFinder.Dropped(offers ?? [], d.BaitBoundary);
            if (dropped.Count > 0)
            {
                var notice = BaitNotice.FromQuote(l.ItemId, l.IsHQ, retainerName, dropped, d);
                if (notice.MatchPrice > 0) result.BaitPrices[(l.Slot, l.ItemId, l.IsHQ)] = notice.MatchPrice;
                if (!result.Baits.Exists(b => b.ItemId == l.ItemId && b.IsHq == l.IsHQ && b.Quantity == l.Quantity))
                    result.Baits.Add(notice);
            }
            onDecision?.Invoke(l, d, offers ?? [], dropped);

            if (d.Apply)
            {
                result.Actions.Add(new PlannedAction
                {
                    Kind = PlannedActionKind.Reprice,
                    RetainerKey = retainerKey,
                    ItemId = l.ItemId,
                    IsHQ = l.IsHQ,
                    Quantity = l.Quantity,
                    UnitPrice = d.NewPrice,
                    ListingIndex = l.Slot,
                    OldPrice = l.UnitPrice,
                    LowestCompetitor = d.LowestCompetitor,
                    Reason = d.Reason,
                    BypassedMaxDrop = d.BypassedMaxDrop,
                    Quote = d,
                    Supported = d.Supported,
                    WeakEvidence = d.Weak,
                    MatchedBait = d.MatchedBait,
                    MatchedPrice = d.MatchedPrice,
                    ClickReviewedFloor = d.MatchedPrice ? floorReviewed && reviewed == d.NewPrice : null,
                    ClampedFloor = d.ClampedFloor,
                    Undercutters = undercutters,
                });
            }
            else
            {
                result.NotApplied.Add(new PriceHistoryRow
                {
                    UtcTime = nowUtc,
                    Retainer = retainerName,
                    Slot = l.Slot,
                    ItemId = l.ItemId,
                    Hq = l.IsHQ,
                    Qty = l.Quantity,
                    OldPrice = l.UnitPrice,
                    LowestCompetitor = d.LowestCompetitor,
                    NewPrice = d.NewPrice,
                    Applied = false,
                    WeakEvidence = d.Weak,
                    Reason = d.Reason,
                    ClampedFloor = d.ClampedFloor,
                    Undercutters = undercutters,
                });
            }
        }
        return result;
    }
}
