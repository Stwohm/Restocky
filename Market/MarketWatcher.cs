using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Dalamud.Game.Network.Structures;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.UI.Info;

namespace Restocker.Market;

/// <summary>
/// Captures home-world competitor offers by quality from <see cref="IMarketBoard.OfferingsReceived"/>.
/// Own retainers are excluded before publishing the scan.
/// </summary>
public sealed unsafe class MarketWatcher : IDisposable
{
    private readonly IMarketBoard marketBoard;
    private readonly IObjectTable objectTable;
    private readonly IPluginLog log;
    private int requestGeneration;
    private volatile bool disposed;
    public MarketCache Cache { get; } = new();
    private readonly ConcurrentDictionary<(uint WorldId, uint ItemId), MarketSaleScan> saleHistory = new();

    internal uint HomeWorldId => objectTable.LocalPlayer?.HomeWorld.RowId ?? 0;
    internal IEnumerable<KeyValuePair<(uint WorldId, uint ItemId), MarketSaleScan>> SaleHistory => saleHistory;
    internal IReadOnlyList<MarketSale> SalesFor(uint worldId, uint itemId)
        => saleHistory.TryGetValue((worldId, itemId), out var scan) ? scan.Sales : [];

    internal List<CachedMarketSales> SavedSales(DateTime now) => saleHistory
        .Select(p => new CachedMarketSales(p.Key.WorldId, p.Key.ItemId, p.Value.ScannedUtc,
            p.Value.Sales.Where(s => s.SoldUtc >= now.AddDays(-30)).ToArray()))
        .Where(p => p.Sales.Length > 0).ToList();

    internal void RestoreSales(IEnumerable<CachedMarketSales> saved, DateTime now)
    {
        foreach (var row in saved.Where(r => r?.WorldId > 0 && r.ItemId > 0 && r.Sales != null))
            MergeSales(row.WorldId, row.ItemId, row.Sales, row.ScannedUtc, now);
    }

    private void MergeSales(uint world, uint item, MarketSale[] sales, DateTime scanned, DateTime now)
    {
        MarketSaleScan Merge(MarketSaleScan? old) => MarketSaleScan.Merge(old?.Sales ?? [], sales, now)
            with { ScannedUtc = old != null && old.ScannedUtc > scanned ? old.ScannedUtc : scanned };
        saleHistory.AddOrUpdate((world, item), _ => Merge(null), (_, old) => Merge(old));
    }

    /// <summary>
    /// Fork: fired for answers that belong to our own fetch (expected item set), i.e. the home
    /// world board seen from our retainer. Browsing another world's board never fires it.
    /// Args: itemId and the complete market scan.
    /// </summary>
    public event Action<uint, MarketScan>? CompetitorsObserved;

    // Fork: fresh offers from an identified search, with whether the executor requested it.
    internal event Action<uint, MarketScan, bool>? OffersUpdated;

    /// <summary>Every (item, request) seen on the network thread. A search arrives in pages of 10,
    /// cheapest first, and API 15 drops the page index: only the first packet of a request is page 1.
    /// 0.3.17.2: the first pages were ignored (expected item not set yet), a later page was taken as
    /// the market and Levinchrome Aethersand showed lowest=1,957 while the real lowest was 1,090.</summary>
    private readonly FirstPageTracker pages = new();

    /// <summary>Executor が自動 fetch している間にセットされる「期待アイテム」。
    /// これと違う itemId の OfferingsReceived は server からの遅延着信扱いで cache 更新しない。
    /// null のとき (= 自動 fetch 中でない) は通常通り全結果を cache に入れる。</summary>
    private uint? expectedItemId;
    private bool expectedIsHq;
    private DateTime expectedScanUtc;

    public void SetExpectedItem(uint itemId, bool isHq)
    {
        lock (pages)
        {
            pages.Expect(itemId);
            expectedItemId = itemId;
            expectedIsHq = isHq;
            expectedScanUtc = DateTime.UtcNow;
            Interlocked.Increment(ref requestGeneration);
        }
    }

    public void ClearExpectedItem()
    {
        lock (pages)
        {
            pages.EndSearch();
            expectedItemId = null;
            Interlocked.Increment(ref requestGeneration);
        }
    }

    private readonly Dictionary<uint, LateOfferings> emptyThisVisit = new();
    private int visitGeneration;
    internal event Action<uint, MarketScan>? EmptyResultReplaced;
    internal OfferingStream Stream { get; } = new();

    internal void EndVisit()
    {
        emptyThisVisit.Clear();
        lock (pages)
        {
            pages.EndVisit();
            Interlocked.Increment(ref visitGeneration);
        }
    }

    internal bool RecordEmptySearch(uint itemId, DateTime evidenceStart, DateTime comparisonStart)
    {
        // The network thread can observe a matching page before the framework thread publishes it.
        if (Stream.LastPageFor(itemId) >= comparisonStart || Stream.Overlaps(itemId, evidenceStart)
            || !RecordSearchListings(itemId, [])) return false;
        emptyThisVisit[itemId] = new LateOfferings(expectedScanUtc);
        return true;
    }

    internal bool RecordSearchListings(uint itemId, ReadOnlySpan<MarketBoardListing> listings)
    {
        var player = objectTable.LocalPlayer;
        if (itemId == 0 || expectedItemId != itemId
            || !MarketWorldGate.Accept(player?.CurrentWorld.RowId ?? 0, player?.HomeWorld.RowId ?? 0))
            return false;

        var nq = new List<MarketOffer>();
        var hq = new List<MarketOffer>();
        foreach (ref readonly var listing in listings)
        {
            if (listing.ItemId != itemId || listing.UnitPrice == 0 || listing.Quantity is 0 or > int.MaxValue)
                return false;
            if (IsOwnRetainer(listing.RetainerId)) continue;
            // The proxy supplies the retainer ID. CharacterName is the mannequin set's character.
            var offer = new MarketOffer(listing.UnitPrice, $"#{listing.RetainerId:X}", (int)listing.Quantity) { RetainerId = listing.RetainerId };
            (listing.IsHqItem ? hq : nq).Add(offer);
        }
        if (listings.Length > 0)
        {
            if (nq.Count == 0 && hq.Count == 0) emptyThisVisit[itemId] = new LateOfferings(expectedScanUtc);
            else emptyThisVisit.Remove(itemId);
        }
        PublishOffers(itemId, new MarketScan(nq, hq) { WorldId = HomeWorldId,
            Observation = new(listings.IsEmpty ? "confirmed_empty" : "search_readback", DateTime.UtcNow)
                { ScanStartedUtc = expectedScanUtc } }, true);
        return true;
    }

    public MarketWatcher(IMarketBoard marketBoard, IObjectTable objectTable, IPluginLog log)
    {
        this.marketBoard = marketBoard;
        this.objectTable = objectTable;
        this.log = log;
        marketBoard.OfferingsReceived += OnOfferingsReceived;
        marketBoard.HistoryReceived += OnHistoryReceived;
    }

    public void Dispose()
    {
        disposed = true;
        marketBoard.OfferingsReceived -= OnOfferingsReceived;
        marketBoard.HistoryReceived -= OnHistoryReceived;
    }

    private void OnHistoryReceived(IMarketBoardHistory history)
    {
        if (disposed) return;
        var received = DateTime.UtcNow;
        var homeWorld = Plugin.PlayerState.HomeWorld.RowId;
        var itemId = history.ItemId;
        if (itemId == 0 || !MarketWorldGate.Accept(Plugin.PlayerState.CurrentWorld.RowId, homeWorld)) return;

        var sales = history.HistoryListings
            .Where(s => s.SalePrice > 0 && s.Quantity is > 0 and <= int.MaxValue)
            // Dalamud's SalePrice is already per unit, including for stacks.
            .Select(s => new MarketSale(itemId, s.IsHq, (int)s.Quantity, s.SalePrice, s.PurchaseTime, s.BuyerName))
            .ToArray();
        MergeSales(homeWorld, itemId, sales, received, received);
        log.Debug($"[Restocker] market history item={itemId} rows={history.HistoryListings.Count}");
    }

    private void OnOfferingsReceived(IMarketBoardCurrentOfferings offerings)
    {
        if (disposed || offerings.ItemListings.Count == 0) return;
        // API 15 discards the two page-index bytes. Track arrival even for ignored packets.
        var item = offerings.ItemListings[0].ItemId;
        int visit, generation;
        bool firstPage;
        lock (pages)
        {
            Stream.Observe(item, DateTime.UtcNow);
            visit = visitGeneration;
            generation = Volatile.Read(ref requestGeneration);
            firstPage = pages.Observe(item, offerings.RequestId);
        }
        _ = Plugin.Framework.RunOnFrameworkThread(() =>
        {
            if (disposed || visit != visitGeneration) return;
            if (generation == requestGeneration || (emptyThisVisit.TryGetValue(item, out var repair) && repair.Accepts(offerings.RequestId))) RecordOffers(offerings, firstPage);
        });
    }

    private void RecordOffers(IMarketBoardCurrentOfferings offerings, bool firstPage)
    {
        try
        {
            // An empty packet has no item identity. The executor checks the search addon instead.
            if (offerings.ItemListings.Count == 0) return;
            var itemId = offerings.ItemListings[0].ItemId;
            var player = objectTable.LocalPlayer;
            if (!MarketWorldGate.Accept(player?.CurrentWorld.RowId ?? 0, player?.HomeWorld.RowId ?? 0))
            {
                log.Information($"[Restocker] OfferingsReceived item={itemId} ignored: not on home world");
                return;
            }

            emptyThisVisit.TryGetValue(itemId, out var repair);
            var late = repair?.Accepts(offerings.RequestId) == true;
            if (itemId == 0) return;
            if (!late && !firstPage)
            {
                log.Information($"[Restocker] OfferingsReceived item={itemId} reqId={offerings.RequestId} ignored: not the first page of the search");
                return;
            }

            // 自動 fetch 中は「期待アイテム」と一致するものだけ採用する。
            // server が古いリクエストの応答を遅延配送してくると、現在 fetch 中の
            // listing と違うアイテムの結果が「最新の cache」になってしまうため。
            if (!late && expectedItemId.HasValue && itemId != expectedItemId.Value)
            {
                log.Information($"[Restocker] OfferingsReceived for item={itemId} ignored (expected {expectedItemId.Value})");
                return;
            }
            if (!late) emptyThisVisit.Remove(itemId);

            // デバッグ用に受信 listing をすべてログに出す。OWN マークは自リテイナーで
            // スキップされた listing。各行: HQ/NQ, price, retainerId。
            var dump = new System.Text.StringBuilder();
            dump.Append($"[Restocker] OfferingsReceived item={itemId} count={offerings.ItemListings.Count} reqId={offerings.RequestId}");

            // Fork: keep every competitor price (ascending as delivered) so
            // LowestPriceResolver can actually drop bait listings. Upstream kept only the first.
            var nqPrices = new System.Collections.Generic.List<MarketOffer>();
            var hqPrices = new System.Collections.Generic.List<MarketOffer>();
            var latePage = late ? new List<(ulong Id, MarketOffer Offer)>() : null;
            for (var idx = 0; idx < offerings.ItemListings.Count; idx++)
            {
                var listing = offerings.ItemListings[idx];
                if (listing.ItemId != itemId) continue;
                var isOwn = IsOwnRetainer(listing.RetainerId);
                var price = (long)listing.PricePerUnit;
                var hqMark = listing.IsHq ? "HQ" : "NQ";
                var ownMark = isOwn ? " OWN" : "";
                dump.Append($"\n  [{idx,2}] {hqMark} price={price,9:N0} retainer={listing.RetainerId}{ownMark}");

                if (isOwn) continue;
                if (price <= 0) continue;
                var offer = new MarketOffer(price, listing.RetainerName ?? string.Empty, (int)listing.ItemQuantity)
                    { RetainerId = listing.RetainerId };
                if (latePage != null) latePage.Add((listing.ListingId, offer with { IsHQ = listing.IsHq }));
                else if (listing.IsHq) hqPrices.Add(offer);
                else nqPrices.Add(offer);
            }

            // Both flags are always written (possibly empty) so "no HQ competitor" is a known
            // answer, not a timeout.
            var firstLatePage = late && !repair!.HasPages;
            var scan = late ? repair!.Merge(offerings.RequestId, latePage!, HomeWorldId)
                : new MarketScan(nqPrices, hqPrices) { WorldId = HomeWorldId,
                    Observation = new("first_page", DateTime.UtcNow, offerings.RequestId)
                        { ScanStartedUtc = expectedItemId == itemId ? expectedScanUtc : null } };
            if (scan == null) return;
            if (!late && expectedItemId == itemId && nqPrices.Count == 0 && hqPrices.Count == 0)
                emptyThisVisit[itemId] = new LateOfferings(expectedScanUtc);
            PublishOffers(itemId, scan, late || expectedItemId == itemId);
            if (late)
            {
                if (firstLatePage) log.Information($"[Restocker] late offerings for item={itemId} replaced empty result");
                EmptyResultReplaced?.Invoke(itemId, scan);
            }

            dump.Append($"\n  → nq={scan.Competitors(false, true).Count} (lowest {Cache.GetLowest(itemId, false, true):N0})  hq={scan.Competitors(true, true).Count} (lowest {Cache.GetLowest(itemId, true, true):N0})");
            log.Information(dump.ToString());
        }
        catch (Exception ex)
        {
            log.Error(ex, "[Restocker] OfferingsReceived handler exception");
        }
    }

    private void PublishOffers(uint itemId, MarketScan scan, bool requested)
    {
        Cache.Replace(itemId, scan);
        try
        {
            if (requested) CompetitorsObserved?.Invoke(itemId, scan);
        }
        catch (Exception ex) { log.Error(ex, "[Restocker] CompetitorsObserved handler threw"); }

        try
        {
            OffersUpdated?.Invoke(itemId, scan, requested);
        }
        catch (Exception ex) { log.Error(ex, "[Restocker] market offers handler threw"); }
    }

    private static bool IsOwnRetainer(ulong retainerId)
    {
        if (retainerId == 0) return false;
        if (Plugin.Configuration.Snapshots.Values.Any(s => s.RetainerId == retainerId)) return true;
        var rm = RetainerManager.Instance();
        if (rm == null) return false;
        for (uint i = 0; i < rm->GetRetainerCount(); ++i)
        {
            var r = rm->GetRetainerBySortedIndex(i);
            if (r != null && r->RetainerId == retainerId) return true;
        }
        return false;
    }
}
