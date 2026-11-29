using Restocker.Market;
using Restocker.Plan;

namespace Restocker.Tests;

public class BoardRegressionTests
{
    [Fact]
    public void Request_ids_repeat_across_searches_but_only_page_one_is_accepted()
    {
        var pages = new FirstPageTracker();
        pages.Expect(44018);
        Assert.True(pages.Observe(44018, 237));
        Assert.False(pages.Observe(44018, 237));
        pages.Expect(44018);
        Assert.True(pages.Observe(44018, 237));
        Assert.False(pages.Observe(44018, 237));
    }

    [Fact]
    public void Resolving_an_armed_dialog_does_not_promote_a_later_page()
    {
        var pages = new FirstPageTracker();
        pages.Expect(0);
        Assert.True(pages.Observe(44018, 237));
        pages.Expect(44018);
        Assert.False(pages.Observe(44018, 237));
        pages.EndVisit();
        Assert.True(pages.Observe(44018, 237));
    }

    [Theory]
    [InlineData(1045, 1045)]
    [InlineData(0, 0)]
    [InlineData(null, 12)]
    public void Loaded_crystals_supersede_snapshot_and_unloaded_crystals_preserve_it(int? loaded, int expected)
    {
        var stored = new StockReading(12, StockReadState.Fresh, TimeSpan.FromMinutes(5));
        Assert.Equal(expected, stored.WithLiveBalance(loaded).Units);
    }
}
