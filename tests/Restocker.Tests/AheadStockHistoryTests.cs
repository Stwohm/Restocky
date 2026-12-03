using System.IO;
using Restocker.Market;

namespace Restocker.Tests;

public sealed class AheadStockHistoryTests
{
    private static readonly DateTime Now = new(2026, 12, 3, 10, 0, 0, DateTimeKind.Utc);
    private static readonly MarketOffer Ali = new(730, "Ali", 30) { RetainerId = 42 };
    private static readonly MarketOffer Bora = new(740, "Bora", 3);

    [Fact]
    public void Scan_and_its_previous_sellers_survive_reload_with_world_and_quality_isolation()
    {
        var path = Path.GetTempFileName();
        try
        {
            var history = new AheadStockHistory();
            history.Record(5, 1, false, Now.AddHours(-1), 735, [Ali, Bora]);
            history.Record(5, 1, false, Now, 750, [Ali, Bora]);
            history.Record(5, 1, true, Now.AddHours(-1), 750, [Bora]);
            history.Record(6, 1, false, Now.AddHours(-1), 750, [Bora]);
            history.SaveIfDirty(path, Now);

            var reloaded = AheadStockHistory.Load(path, Now);
            Assert.Equal(Ali.SellerKey, Assert.Single(reloaded.PreviousSellers(5, 1, false, Now, Now)!));
            Assert.Equal(Bora.SellerKey, Assert.Single(reloaded.PreviousSellers(5, 1, true, Now, Now)!));
            Assert.Equal(Bora.SellerKey, Assert.Single(reloaded.PreviousSellers(6, 1, false, Now, Now)!));
            Assert.Null(reloaded.PreviousSellers(5, 2, false, Now, Now));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void An_intervening_scan_without_cheaper_sellers_clears_the_repeat()
    {
        var history = new AheadStockHistory();
        history.Record(5, 1, false, Now.AddHours(-2), 750, [Ali]);
        history.Record(5, 1, false, Now.AddHours(-1), 750, []);
        history.Record(5, 1, false, Now, 750, [Ali]);
        Assert.Empty(history.PreviousSellers(5, 1, false, Now, Now)!);
    }

    [Fact]
    public void A_repaired_scan_uses_its_restock_target_and_stays_the_same_scan()
    {
        var history = new AheadStockHistory();
        var scan = Now.AddHours(-1);
        history.Record(5, 1, false, scan, 0, []);
        history.RecordRestockTarget(5, 1, false, scan, 735, []);
        history.Record(5, 1, false, scan, 0, [Ali, Bora]);
        Assert.Null(history.PreviousSellers(5, 1, false, scan, Now));

        var previous = history.PreviousSellers(5, 1, false, Now, Now);
        var board = new[] { Ali with { Seller = "#2A" }, new MarketOffer(750, "Bora", 99) };
        var decision = RepriceRules.Quote(99, 749, board, 0, new(), SalesSignal.Empty with { Velocity = 100 },
            previousCheaperSellers: previous);
        Assert.Equal(Ali.SellerKey, Assert.Single(previous!));
        Assert.Equal("repeat_seller", decision.Trigger);
        Assert.Equal(729, decision.NewPrice);
    }

    [Fact]
    public void Expired_scans_are_pruned_from_disk_and_from_memory()
    {
        var path = Path.GetTempFileName();
        try
        {
            var history = new AheadStockHistory();
            history.Record(5, 1, false, Now.AddHours(-4), 750, [Ali]);
            history.SaveIfDirty(path, Now);
            Assert.Equal("[]", File.ReadAllText(path));
            Assert.Null(history.PreviousSellers(5, 1, false, Now, Now));
        }
        finally { File.Delete(path); }
    }
}
