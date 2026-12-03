using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace Restocker.Market;

// Keep the newest scan and its predecessor so every quote from one board uses the same prior scan.
internal sealed class AheadStockHistory
{
    private static readonly TimeSpan Retention = TimeSpan.FromHours(3);
    // A full cycle can scan the same retainer twice within minutes. Only a scan from an earlier cycle can
    // show that a cheaper seller stayed (or came back) in front of us.
    internal static readonly TimeSpan MinGap = TimeSpan.FromMinutes(30);
    private readonly object gate = new();
    private readonly Dictionary<(uint World, uint Item, bool Hq), (Scan Latest, Scan? Previous)> scans = new();
    private bool dirty;

    private sealed record Scan(uint World, uint Item, bool Hq, DateTime Utc, long OurPrice, HashSet<string> Sellers)
    {
        internal (uint, uint, bool) Key => (World, Item, Hq);
    }

    internal IReadOnlySet<string>? PreviousSellers(uint world, uint item, bool hq, DateTime scanUtc, DateTime now)
    {
        lock (gate)
        {
            if (!scans.TryGetValue((world, item, hq), out var pair)) return null;
            var prior = scanUtc - pair.Latest.Utc >= MinGap ? pair.Latest : pair.Previous;
            return prior != null && scanUtc - prior.Utc >= MinGap && prior.Utc <= now
                && now - prior.Utc <= Retention && scanUtc - prior.Utc <= Retention ? prior.Sellers : null;
        }
    }

    internal void Record(uint world, uint item, bool hq, DateTime scanUtc, long ourPrice, IReadOnlyList<MarketOffer> offers,
        int undercutGil = 1)
    {
        lock (gate)
        {
            scans.TryGetValue((world, item, hq), out var pair);
            if (pair.Latest != null && pair.Latest.Utc > scanUtc) return;
            if (pair.Latest?.Utc == scanUtc) ourPrice = pair.Latest.OurPrice;
            Store(new Scan(world, item, hq, scanUtc, ourPrice, CheaperSellers(ourPrice, offers, undercutGil)));
            dirty = true;
        }
    }

    internal void RecordRestockTarget(uint world, uint item, bool hq, DateTime scanUtc, long target,
        IReadOnlyList<MarketOffer> offers, int undercutGil = 1)
    {
        lock (gate)
        {
            if (target <= 0 || !scans.TryGetValue((world, item, hq), out var pair) || pair.Latest.Utc != scanUtc) return;
            var sellers = CheaperSellers(target, offers, undercutGil);
            if (pair.Latest.OurPrice == target && pair.Latest.Sellers.SetEquals(sellers)) return;
            Store(pair.Latest with { OurPrice = target, Sellers = sellers });
            dirty = true;
        }
    }

    // Include the seller we just undercut: otherwise they drop out of the set next scan and the price flaps
    // between "ignore the small listing" and "undercut the repeat seller" every other cycle.
    private static HashSet<string> CheaperSellers(long ourPrice, IReadOnlyList<MarketOffer> offers, int undercutGil) =>
        offers.Where(o => o.Price > 0 && o.Price <= ourPrice + Math.Max(1, undercutGil) && !string.IsNullOrWhiteSpace(o.SellerKey))
            .Select(o => o.SellerKey).ToHashSet(StringComparer.Ordinal);

    private void Store(Scan scan)
    {
        scans.TryGetValue(scan.Key, out var pair);
        // Rescans within MinGap replace the latest scan and keep the earlier cycle as the previous one.
        var previous = pair.Latest == null || scan.Utc - pair.Latest.Utc < MinGap ? pair.Previous : pair.Latest;
        if (previous != null && scan.Utc - previous.Utc > Retention) previous = null;
        scans[scan.Key] = (scan, previous);
    }

    internal static AheadStockHistory Load(string path, DateTime now)
    {
        var history = new AheadStockHistory();
        try
        {
            using var file = File.OpenRead(path);
            foreach (var scan in (JsonSerializer.Deserialize<Scan[]>(file) ?? []).Where(s => s != null).OrderBy(s => s.Utc))
            {
                if (scan.World > 0 && scan.Item > 0 && scan.Utc.Kind == DateTimeKind.Utc
                    && scan.Utc <= now && now - scan.Utc <= Retention && scan.Sellers != null)
                    history.Store(scan);
                else history.dirty = true;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // A missing or unreadable file has no previous scans.
        }
        return history;
    }

    internal void SaveIfDirty(string path, DateTime now)
    {
        lock (gate)
        {
            foreach (var (key, pair) in scans.ToArray())
            {
                if (now - pair.Latest.Utc > Retention)
                    dirty |= scans.Remove(key);
                else if (pair.Previous is { } previous && now - previous.Utc > Retention)
                {
                    scans[key] = (pair.Latest, null);
                    dirty = true;
                }
            }
            if (!dirty) return;

            var tempPath = path + ".tmp";
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
            using (var file = File.Create(tempPath))
                JsonSerializer.Serialize(file, scans.Values.SelectMany(p => p.Previous is { } prior ? new[] { prior, p.Latest } : [p.Latest]));
            File.Move(tempPath, path, overwrite: true);
            dirty = false;
        }
    }
}
