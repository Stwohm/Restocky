using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;

namespace Restocker.Market;

/// <summary>One competitor listing from a market board answer.</summary>
public readonly record struct MarketOffer(long Price, string Seller, int Quantity)
{
    public bool IsHQ { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public ulong RetainerId { get; init; }
    [JsonIgnore]
    internal string SellerKey => RetainerId != 0 ? $"#{RetainerId:X}" : Seller;
}

public static class MarketOfferFormat
{
    internal static string RepriceCompetitor(IReadOnlyList<MarketOffer> offers, bool matchQuality, long lowest)
    {
        // The first offer at the selected price is the winner when prices tie.
        var chosen = offers.FirstOrDefault(o => o.Price == lowest);
        var hq = chosen.Price <= 0 ? "none" : chosen.IsHQ ? "true" : "false";
        return $"quality_pool={(matchQuality ? "same" : "both")} lowest_hq={hq} lowest={lowest}";
    }

    /// <summary>
    /// Sellers priced below <paramref name="ourPrice"/> with the quantity they have up,
    /// e.g. "Rival 4x;Bob 1x" (several listings of one seller are summed), cheapest first.
    /// </summary>
    public static string Undercutters(IEnumerable<MarketOffer> offers, long ourPrice)
    {
        var order = new List<string>();
        var qty = new Dictionary<string, int>();
        foreach (var o in offers.Where(o => o.Price < ourPrice).OrderBy(o => o.Price))
        {
            var name = string.IsNullOrEmpty(o.Seller) ? "?" : o.Seller;
            if (!qty.ContainsKey(name)) { qty[name] = 0; order.Add(name); }
            qty[name] += System.Math.Max(1, o.Quantity);
        }
        return string.Join(";", order.Select(n => $"{n} {qty[n]}x"));
    }
}

public sealed record BoardObservation(string Scope, DateTime Utc, int? Request = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTime? ScanStartedUtc { get; init; }
    internal DateTime ScanUtc => ScanStartedUtc ?? Utc;
}

/// <summary>One home-world response. Every pricing view uses offers from the same scan.</summary>
public sealed class MarketScan
{
    internal uint WorldId { get; init; }
    internal BoardObservation? Observation { get; init; }
    private readonly MarketOffer[] nq;
    private readonly MarketOffer[] hq;
    private readonly MarketOffer[] all;

    public MarketScan(IEnumerable<MarketOffer> nqOffers, IEnumerable<MarketOffer> hqOffers)
    {
        nq = Sorted(nqOffers.Select(o => o with { IsHQ = false }));
        hq = Sorted(hqOffers.Select(o => o with { IsHQ = true }));
        all = nq.Length == 0 ? hq : hq.Length == 0 ? nq : Sorted(nq.Concat(hq));
    }

    private static MarketOffer[] Sorted(IEnumerable<MarketOffer> offers)
        => offers.Where(o => o.Price > 0).OrderBy(o => o.Price).ToArray();

    public IReadOnlyList<MarketOffer> Competitors(bool isHQ, bool matchQuality)
        => matchQuality ? (isHQ ? hq : nq) : all;

    internal long Lowest(bool isHq, bool matchQuality)
        => LowestPriceResolver.Pick(Competitors(isHq, matchQuality).Select(o => o.Price).ToArray());
}

public sealed record CachedMarketPrice(uint WorldId, uint ItemId, DateTime UpdatedUtc, long Nq, long Hq, long Combined)
{
    public BoardObservation? Observation { get; init; }
    public MarketOffer[]? Offers { get; init; }
}

public sealed class MarketCache
{
    internal const int SavedPriceLimit = 512;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<uint, (MarketScan Scan, DateTime UpdatedUtc)> store = new();
    private readonly Dictionary<(uint WorldId, uint ItemId), CachedMarketPrice> prices = new();

    public Func<DateTime> Clock { get; set; } = () => DateTime.UtcNow;

    public void Replace(uint itemId, MarketScan scan)
    {
        lock (prices)
        {
            var now = Clock();
            store[itemId] = (scan, now);
            if (scan.WorldId == 0 || itemId == 0) return;
            var price = new CachedMarketPrice(scan.WorldId, itemId, now,
                scan.Lowest(false, true), scan.Lowest(true, true), scan.Lowest(false, false));
            prices[(scan.WorldId, itemId)] = price with
            {
                Observation = scan.Observation,
                Offers = scan.Competitors(false, false).ToArray(),
            };
            if (prices.Count > SavedPriceLimit)
                prices.Remove(prices.MinBy(p => p.Value.UpdatedUtc).Key);
        }
    }

    internal (MarketScan Scan, DateTime UpdatedUtc)? CachedScan(uint worldId, uint itemId)
    {
        if (GetScan(itemId) is { } live && live.Scan.WorldId == worldId) return live;
        lock (prices)
        {
            if (!prices.TryGetValue((worldId, itemId), out var row) || row.Offers == null) return null;
            return (new MarketScan(row.Offers.Where(o => !o.IsHQ), row.Offers.Where(o => o.IsHQ))
                { WorldId = worldId, Observation = row.Observation }, row.UpdatedUtc);
        }
    }

    private (long Lowest, DateTime UpdatedUtc)? SavedLowest(uint worldId, uint itemId, bool isHq, bool matchQuality)
    {
        lock (prices)
        {
            if (!prices.TryGetValue((worldId, itemId), out var price)) return null;
            var lowest = matchQuality ? (isHq ? price.Hq : price.Nq) : price.Combined;
            return (lowest, price.UpdatedUtc);
        }
    }

    internal (long Lowest, DateTime UpdatedUtc)? CachedLowest(uint worldId, uint itemId, bool isHq, bool matchQuality)
        => GetScan(itemId) is { } current && current.Scan.WorldId == worldId
            ? (current.Scan.Lowest(isHq, matchQuality), current.UpdatedUtc)
            : SavedLowest(worldId, itemId, isHq, matchQuality);

    internal void RestorePrices(IEnumerable<CachedMarketPrice> saved)
    {
        lock (prices)
        {
            foreach (var price in saved.Where(p => p != null && p.WorldId != 0 && p.ItemId != 0)
                .OrderByDescending(p => p.UpdatedUtc).DistinctBy(p => (p.WorldId, p.ItemId)).Take(SavedPriceLimit))
                prices.TryAdd((price.WorldId, price.ItemId), price);
            if (prices.Count > SavedPriceLimit)
                foreach (var key in prices.OrderByDescending(p => p.Value.UpdatedUtc).Skip(SavedPriceLimit).Select(p => p.Key).ToArray())
                    prices.Remove(key);
        }
    }

    internal List<CachedMarketPrice> SavedPrices()
    {
        lock (prices) return prices.Values.ToList();
    }

    internal (MarketScan Scan, DateTime UpdatedUtc)? GetScan(uint itemId)
        => store.TryGetValue(itemId, out var entry) ? entry : null;

    public DateTime? UpdatedUtc(uint itemId) => GetScan(itemId)?.UpdatedUtc;

    public bool HasDataSince(uint itemId, DateTime sinceUtc) => UpdatedUtc(itemId) >= sinceUtc;

    public IReadOnlyList<MarketOffer> GetOffers(uint itemId, bool isHQ, bool matchQuality)
        => store.TryGetValue(itemId, out var entry) ? entry.Scan.Competitors(isHQ, matchQuality) : Array.Empty<MarketOffer>();

    public long GetLowest(uint itemId, bool isHQ, bool matchQuality)
        => GetScan(itemId)?.Scan.Lowest(isHQ, matchQuality) ?? 0;
}
