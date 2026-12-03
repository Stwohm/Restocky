using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Restocker.Data;
using Restocker.Execution;
using Restocker.Market;
using Restocker.Plan;

namespace Restocker.Tests;

public class OverflowTests
{
    private const uint Ore = 100;
    private const uint Wood = 200;
    private static RetainerSnapshot Seller(int id, int used) => new()
    {
        Key = RetainerSnapshot.MakeKey(1, (ulong)id), CharacterContentId = 1, LastRefreshedUtc = DateTime.UtcNow,
        Listings = Enumerable.Range(0, used).Select(i => new ListingEntry
            { ListingIndex = i, ItemId = 300, Quantity = 1, UnitPrice = 50 }).ToList()
    };

    private static CharacterSnapshot Bag(int ore, int wood = 0) => new()
    {
        CharacterContentId = 1, Bag = [new() { ItemId = Ore, Quantity = ore }, new() { ItemId = Wood, Quantity = wood }]
    };

    [Fact]
    public void Direct_assignment_without_a_watch_uses_the_slot_quantity_quality_and_floor()
    {
        var a = Seller(1, 0);
        var b = Seller(2, 1);
        b.Listings[0].ItemId = Ore;
        var slots = new SlotPlans { [a.Key] = [new(Ore, false, 1, 6)] };
        var result = AutoRestockPlanner.Plan([], [a,b], Bag(10), new(), (_,_) => false, (_,_) => 90, slotPlans: slots);
        var action = Assert.Single(Assert.Single(result).Actions);
        Assert.Equal((a.Key, 6), (action.RetainerKey, action.Quantity));
        Assert.True(action.ResolveRestockPrice);
        Assert.True(action.FullPlannedLot);
    }

    [Fact]
    public void Reserved_slots_precede_overflow_even_for_the_same_item_and_share_its_supply()
    {
        var a = Seller(1, 16);
        var slots = new SlotPlans { [a.Key] = [new(Ore, false, 1, 4), new(Wood, false, 1, 20)] };
        var result = AutoRestockPlanner.Plan([], [a], Bag(11), new(), (_,_) => false, (_,_) => 0,
            (_,_) => 2, slots, [new(Ore, false, 1, 3)]);
        var actions = result.SelectMany(p => p.Actions).ToList();
        Assert.Equal(new[] { 4, 3, 2 }, actions.Select(a => a.Quantity));
        Assert.Equal(new[] { false, true, true }, actions.Select(a => a.OverflowListing));
        Assert.All(actions, x => Assert.True(x.ResolveRestockPrice));
        var layout = slots.Layout(a, actions);
        Assert.Equal(1, layout.ReservedFor(Wood, false));
        Assert.Equal(-1, layout.Destination(Ore, false, overflow: true));
    }

    [Fact]
    public void Overflow_prefers_existing_seller_then_most_free_and_keeps_row_order()
    {
        var full = Seller(1, 20);
        var seller = Seller(2, 19);
        seller.Listings[0].ItemId = Ore;
        var large = Seller(3, 17);
        var small = Seller(4, 19);
        var unknown = Seller(5, 0);
        unknown.LastRefreshedUtc = DateTime.MinValue;
        var result = AutoRestockPlanner.Plan([], [full, small, large, seller, unknown], Bag(4, 100), new(),
            (_,_) => false, (_,_) => 0, overflow: [new(Ore, false, 1, 2), new(Wood, false, 1, 1)]);
        var ore = result[0].Actions;
        Assert.Equal(new[] { seller.Key, large.Key }, ore.Select(a => a.RetainerKey));
        Assert.Equal(3, result[1].Actions.Count);
        Assert.All(result[1].Actions, a => Assert.Equal(Wood, a.ItemId));
        var jobs = RetainerVisitJob.GroupApplyActions(result.SelectMany(p => p.Actions));
        Assert.Equal(new uint[] { Ore, Wood }, jobs.SelectMany(j => j).Select(a => a.ItemId).Distinct());
    }

    [Fact]
    public void Single_retainer_fill_leaves_other_retainers_alone_and_never_uses_a_reservation()
    {
        var a = Seller(1, 18);
        var b = Seller(2, 0);
        var slots = new SlotPlans { [a.Key] = [new(Wood, false, 1, 9)] };
        var result = OverflowPlanner.Plan([new(Ore, false, 1, 5)], [], [a, b], Bag(50), slots, [],
            (_,_) => false, null, (_,_) => new(60, AutoRestockPriceKind.Manual), false, a.Key);
        var action = Assert.Single(Assert.Single(result).Actions);
        Assert.Equal(a.Key, action.RetainerKey);
        var layout = slots.Layout(a);
        Assert.Equal(18, layout.Destination(Wood, false));
        Assert.Equal(19, layout.Destination(Wood, false, overflow: true));
    }

    [Fact]
    public void Visit_batching_keeps_all_planned_slots_ahead_of_overflow()
    {
        var a = Seller(1, 0);
        var b = Seller(2, 0);
        var slots = new SlotPlans { [a.Key] = [new(Ore, false, 1, 4)], [b.Key] = [new(Wood, false, 1, 2)] };
        var result = AutoRestockPlanner.Plan([], [a,b], Bag(8, 2), new(), (_,_) => false, (_,_) => 0,
            slotPlans: slots, overflow: [new(Ore, false, 1, 4)]);
        var actions = RetainerVisitJob.GroupApplyActions(result.SelectMany(p => p.Actions)).SelectMany(j => j).ToList();
        Assert.Equal(new[] { a.Key, b.Key, a.Key }, actions.Select(a => a.RetainerKey));
        Assert.Equal(new[] { false, false, true }, actions.Select(a => a.OverflowListing));
    }

    [Fact]
    public void Overflow_accounts_for_character_and_donor_units_used_by_planned_crystal_withdrawal()
    {
        var a = Seller(1, 0);
        var b = Seller(2, 0);
        b.Inventory.Add(new() { ItemId = 13, Quantity = 17 });
        var character = new CharacterSnapshot { CharacterContentId = 1, Bag = [new() { ItemId = 13, Quantity = 8 }] };
        var slots = new SlotPlans { [a.Key] = [new(13, false, 1, 10)] };
        var result = AutoRestockPlanner.Plan([], [a,b], character, new(), (_,_) => false, (_,_) => 0,
            (_,_) => 3, slots, [new(13, false, 1, 10)]);
        var actions = result.SelectMany(p => p.Actions).ToList();
        Assert.Equal(new[] { 10, 10, 2 }, actions.Select(a => a.Quantity));
        Assert.Equal(5, actions[0].CrystalTransfers.Sum(t => t.Quantity));
        Assert.Equal(17, actions.Sum(a => a.CrystalTransfers.Sum(t => t.Quantity)));
    }

    [Theory]
    [InlineData(false, true, 4, 6)]
    [InlineData(false, true, 7, 0)]
    [InlineData(true, true, 4, 0)]
    [InlineData(false, false, 4, 0)]
    public void Hold_pause_keep_and_minimum_apply_to_overflow(bool held, bool enabled, int minimum, int expected)
    {
        var a = Seller(1, 0);
        var entry = new LowStockEntry { ItemId = Ore, MinPerListing = minimum, Enabled = enabled };
        var plan = OverflowPlanner.Plan([new(Ore, false, 1, 10)], [entry], [a], Bag(9), new(), [],
            (_,_) => held, (_,_) => 3, (_,_) => new(50, AutoRestockPriceKind.Manual), true);
        Assert.Equal(expected, plan.SelectMany(p => p.Actions).Sum(a => a.Quantity));
    }

    [Fact]
    public void Legacy_config_has_empty_overflow_and_saved_order_is_per_character()
    {
        var config = JsonSerializer.Deserialize<StockTrackingConfiguration>("{}")!;
        Assert.Empty(config.OverflowRows(1));
        config.Overflow[1] = [new(Wood, false, 1, 5), new(Ore, true, 1, 4)];
        var saved = JsonSerializer.Deserialize<StockTrackingConfiguration>(JsonSerializer.Serialize(config))!;
        Assert.Equal(config.OverflowRows(1), saved.OverflowRows(1));
        Assert.Empty(saved.OverflowRows(2));
        Assert.True(saved.HasAutoRestock(1));
        Assert.False(saved.HasAutoRestock(2));
    }
}
