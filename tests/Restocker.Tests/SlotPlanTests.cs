using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Restocker.Data;
using Restocker.Market;
using Restocker.Plan;

namespace Restocker.Tests;

public sealed class SlotPlanTests
{
    private const uint Item = 100;
    private const uint Other = 101;

    [Fact]
    public void Adding_a_duplicate_preserves_the_pinned_listing_until_it_sells()
    {
        var seller = Seller(1, "RetainerA");
        var plans = new SlotPlans();
        var pinned = new ListingEntry { ListingIndex = 9, ItemId = Item };
        var extra = new ListingEntry { ListingIndex = 0, ItemId = Item };
        seller.Listings.Add(pinned);
        Assert.True(plans.TryEditSlot(seller, 9, new(Item, false, 1, 5), out _));
        seller.Listings.Add(extra);
        var cells = plans.Layout(seller).DisplaySlots();
        Assert.Same(pinned, cells[9].Listing);
        Assert.Same(extra, cells[0].Listing);
        seller.Listings.Remove(pinned);
        Assert.Same(extra, plans.Layout(seller).DisplaySlots()[9].Listing);
        seller.Listings.Clear();
        Assert.NotNull(plans.Layout(seller).DisplaySlots()[9].Plan);
    }

    [Theory]
    [InlineData(5, 6, true, false, 0)]
    [InlineData(6, 6, true, false, 6)]
    [InlineData(5, 6, true, true, 0)]
    [InlineData(6, 6, true, true, 6)]
    [InlineData(5, 0, true, false, 5)]
    [InlineData(5, 6, false, false, 5)]
    public void Board_and_manual_restock_respect_lot_policy(int stock, int minimum, bool automatic, bool fill, int expected)
    {
        var seller = Seller(1, "RetainerA");
        var plans = new SlotPlans { [seller.Key] = [new(Item, true, 1, 10)] };
        var rejected = -1;
        var actions = RestockPlanner.Plan(Item, true, 10, 0, 10, 20, [new(seller.Key, seller.Key, stock)],
            new Dictionary<string, int> { [seller.Key] = 20 }, retainers: [seller], plans: plans,
            fillOnly: fill, fullPlannedLots: !fill, minimum: minimum, enforceMinimum: automatic,
            belowMinimum: n => rejected = n);
        Assert.Equal(expected, actions.Sum(a => a.Quantity));
        if (automatic && minimum > stock) Assert.Equal(stock, rejected);
        if (!automatic) Assert.True(Assert.Single(actions).BelowMinimum(minimum));
    }

    [Fact]
    public void Fill_prefers_complete_lots_across_stacks_and_respects_the_source_limit()
    {
        var seller = Seller(1, "RetainerA");
        var plans = new SlotPlans { [seller.Key] = [new(Item, true, 2, 10)] };
        var actions = RestockPlanner.Plan(Item, true, 20, 0, 1, 700,
            [new(seller.Key, seller.Key, 1), new("char.1.bag", null, 30) { MaxPerListing = 8 }],
            new Dictionary<string, int> { [seller.Key] = 20 }, retainers: [seller], plans: plans, fillOnly: true);
        Assert.Equal(new[] { 8, 8 }, actions.Select(a => a.Quantity));
        Assert.All(actions, a => Assert.Equal(700, a.UnitPrice));
    }

    [Theory]
    [InlineData(9900, 99)]
    [InlineData(9999, 0)]
    public void Fill_withdraws_only_what_fits_above_Keep(int held, int room)
    {
        var a = Seller(1, "RetainerA");
        var b = Seller(2, "RetainerB");
        b.Inventory.Add(new() { ItemId = 8, Quantity = 9999, MaxStackPerListing = 9999 });
        var character = new CharacterSnapshot { Bag = [new() { ItemId = 8, Quantity = held }] };
        var plans = new SlotPlans { [a.Key] = [new(8, false, 1, 2000)] };
        var actions = RestockPlanner.Plan(8, false, 2000, 0, 1, 10,
            AutoRestockPlanner.Sources(8, false, [a,b], character, held),
            new Dictionary<string, int> { [a.Key] = 20 }, retainers: [a,b], plans: plans, fillOnly: true);
        Assert.Equal(room, actions.Sum(x => x.Quantity));
        Assert.All(actions, x => Assert.True(x.NeedsCrystalWithdrawal));
        Assert.DoesNotContain(Planner.PlanBulk(plans, [a,b], b, character, b.Key, 8, false, 10, 9999, 1, 2000,
            held, []), x => x.NeedsCrystalWithdrawal);
    }

    [Fact]
    public void Unplanned_bulk_batches_share_slots_and_listable_inventory()
    {
        var seller = Seller(1, "RetainerA", 18);
        seller.Inventory.Add(new() { ItemId = Item, Quantity = 1 });
        seller.Inventory.Add(new() { ItemId = Item, Quantity = 5, IsListable = false });
        seller.Inventory.Add(new() { ItemId = Other, Quantity = 10 });
        List<PlannedAction> Run(uint id, List<PlannedAction> previous) => Planner.PlanBulk(new(), [seller],
            seller, null, seller.Key, id, false, 1, 99, 4, 1, 0, previous);
        var first = Run(Item, []);
        Assert.Single(first);
        Assert.Empty(Run(Item, first));
        Assert.Single(Run(Other, first));
    }

    [Fact]
    public void Target_hint_uses_current_roster_names_and_the_saved_target_for_this_quality()
    {
        var a = Seller(1, "RetainerA");
        var snapshots = new Dictionary<string, RetainerSnapshot> { [a.Key] = a };
        var renamed = RetainerSnapshot.ForRoster(snapshots, 1, 1, "RetainerB");
        var added = RetainerSnapshot.ForRoster(snapshots, 1, 2, "RetainerA");
        Assert.Same(a, renamed);
        Assert.Equal(DateTime.MinValue, added.LastRefreshedUtc);
        var plans = new SlotPlans { [renamed.Key] = [new(8, false, 1, 2000), new(8, true, 1, 50)],
            [added.Key] = [new(8, false, 2, 100)] };
        var entry = new LowStockEntry { ItemId = 8, Target = 4000 };
        var hint = plans.TargetHint(1, entry, [renamed, added]);
        Assert.Equal($"From Retainer board: 1 slot × {2000:N0} on RetainerB + 2 slots × 100 on RetainerA\n"
            + $"Stock tracking value {4000:N0} is not used while the item is planned.", hint);
        entry.Target = 2200;
        Assert.DoesNotContain("Stock tracking value", plans.TargetHint(1, entry, [renamed, added]));
    }

    [Fact]
    public void Planned_cycle_skip_ignores_the_locked_manual_seller()
    {
        var a = Seller(1, "RetainerA", 20);
        var b = Seller(2, "RetainerB", 20);
        var entry = new LowStockEntry { ItemId = Item, PreferredRetainers = { [1] = "RetainerB" } };
        a.Inventory.Add(new() { ItemId = Item, Quantity = 1 });
        var plans = new SlotPlans { [a.Key] = [new(Item, false, 1, 1)] };
        var result = Assert.Single(AutoRestockPlanner.Plan([entry], [a,b], null, new ListingTracker(),
            (_,_) => false, (_,_) => 0, slotPlans: plans));
        Assert.Equal(RestockSkipReason.NoSlot, result.SkipReason);
        Assert.Equal(a.RetainerName, result.RetainerName);
    }

    private static RetainerSnapshot Seller(int id, string name, int used = 0) => new()
    {
        Key = RetainerSnapshot.MakeKey(1, (ulong)id), RetainerName = name, CharacterContentId = 1,
        LastRefreshedUtc = DateTime.UtcNow,
        Listings = Enumerable.Range(0, used).Select(i => new ListingEntry { ListingIndex = i, ItemId = 999, Quantity = 1 }).ToList()
    };

    [Fact]
    public void Plans_round_trip_by_stable_key_and_validate_before_replacing()
    {
        var config = JsonSerializer.Deserialize<StockTrackingConfiguration>("{}")!;
        Assert.Empty(config.SlotPlans);
        var a = Seller(1, "RetainerA");
        var b = Seller(2, "RetainerB");
        Assert.True(config.SlotPlans.TrySave(a.Key, [new(Item, false, 18, 4), new(Item, true, 2, 1)], out _));
        Assert.False(config.SlotPlans.TrySave(a.Key, [new(Item, false, 21, 1)], out var reason));
        Assert.Contains("20", reason);
        Assert.True(config.SlotPlans.TrySave(b.Key, [new(Item, false, 1, 7)], out _));
        config = JsonSerializer.Deserialize<StockTrackingConfiguration>(JsonSerializer.Serialize(config))!;
        a.RetainerName = "RetainerB";
        Assert.Equal(18, config.SlotPlans.Rows(a.Key)[0].Slots);
        Assert.Equal(79, config.SlotPlans.Target(1, Item, false));
        Assert.Equal(0, config.SlotPlans.Target(2, Item, false));
    }

    [Fact]
    public void Board_matches_quality_independent_of_server_slot_and_marks_only_actual_blockers()
    {
        var a = Seller(1, "RetainerA", 19);
        a.Listings[15].ItemId = Item;
        var plans = new SlotPlans { [a.Key] = [new(Item, false, 2, 3), new(Item, true, 1, 1)] };
        var layout = plans.Layout(a);
        Assert.Equal((19, 1, 0, 2, 18, 1), (layout.Used, layout.Reserved, layout.Free, layout.Missing, layout.Extra, layout.Blocking));
        Assert.True(layout.Slots[15].Filled);
        Assert.Equal(19, layout.Destination(Item, false));
        Assert.Equal(-1, layout.Destination(Other, false));
        Assert.Equal(-1, layout.Destination(Item, true));
        var match = MatchClickPlanner.Plan([a], Item, false, 5, true, false, 0, 0, a.Listings[15].Quantity);
        Assert.Equal(PlannedActionKind.Reprice, Assert.Single(match.Actions).Kind);
        Assert.Equal(15, match.Actions[0].ListingIndex);
    }

    [Fact]
    public void Clicked_slots_share_quantity_and_last_removal_restores_stock_defaults()
    {
        var seller = Seller(1, "RetainerA");
        var entry = new LowStockEntry { ItemId = 8, Target = 300, PerListing = 50, PreferredRetainers = { [1] = "RetainerB" } };
        var config = new StockTrackingConfiguration { LowStock = [entry] };
        var plans = config.SlotPlans;
        var crystal = new SlotPlanRow(8, false, 1, 2000);
        Assert.True(plans.TryEditSlot(seller, 17, crystal, out _));
        Assert.True(plans.TryEditSlot(seller, 4, crystal, out _));
        Assert.Equal(2, Assert.Single(plans.Rows(seller.Key)).Slots);
        Assert.Equal(4000, plans.Target(1, 8, false));
        Assert.True(plans.TryEditSlot(seller, 17, crystal with { PerListing = 9999 }, out _));
        var row = Assert.Single(plans.Rows(seller.Key));
        Assert.Equal(9999, row.PerListing);
        Assert.Equal(new[] { 4, 17 }, row.Positions);
        Assert.False(plans.TryEditSlot(seller, 4, crystal with { PerListing = 10000 }, out _));
        Assert.True(plans.TryEditSlot(seller, 4, null, out _));
        Assert.Equal(9999, plans.Target(1, 8, false));
        Assert.True(plans.TryEditSlot(seller, 17, null, out _));
        Assert.Empty(plans);
        Assert.Equal(0, plans.Target(1, 8, false));
        Assert.Equal((300, 50, "RetainerB"), (entry.Target, entry.PerListing, entry.PreferredRetainers[1]));
    }

    [Fact]
    public void Full_board_allows_replacement_and_refuses_a_twenty_first_slot()
    {
        var seller = Seller(1, "RetainerA", 20);
        var plans = new SlotPlans();
        var row = new SlotPlanRow(Item, false, 1, 2);
        for (var i = 0; i < 20; i++) Assert.True(plans.TryEditSlot(seller, i, row, out _));
        Assert.False(plans.TryEditSlot(seller, 20, row, out var reason));
        Assert.Contains("20", reason);
        var blocked = plans.Layout(seller).DisplaySlots()[12];
        Assert.True(blocked.Blocking);
        var actual = blocked.Listing!;
        Assert.True(plans.TryEditSlot(seller, 12, new(actual.ItemId, actual.IsHQ, 1, actual.Quantity), out _));
        Assert.Equal(19, plans.Rows(seller.Key)[0].Slots);
        Assert.True(plans.Layout(seller).DisplaySlots()[12].Filled);
    }

    [Fact]
    public void Legacy_positions_are_pinned_on_edit_and_survive_reload_and_market_reordering()
    {
        var seller = Seller(1, "RetainerA", 3);
        seller.Listings[1].ItemId = Item;
        var plans = new SlotPlans { [seller.Key] = [new(Item, false, 2, 3)] };
        var legacy = plans.Layout(seller).DisplaySlots();
        Assert.True(legacy[1].Filled);
        Assert.NotNull(legacy[3].Plan);
        Assert.True(plans.TryEditSlot(seller, 18, new(Other, true, 1, 5), out _));
        plans = JsonSerializer.Deserialize<SlotPlans>(JsonSerializer.Serialize(plans))!;
        seller.Listings[1].ListingIndex = 9;
        seller.Listings[0].ItemId = Other;
        seller.Listings[0].IsHQ = true;
        var layout = plans.Layout(seller);
        var display = layout.DisplaySlots();
        Assert.Equal(new[] { 1, 3 }, display.Where(s => s.Plan?.ItemId == Item).Select(s => s.Index));
        Assert.Equal(9, Assert.Single(display, s => s.Filled && s.Plan!.ItemId == Item).Listing!.ListingIndex);
        Assert.True(display[18].Filled);
        Assert.Equal(0, display[18].Listing!.ListingIndex);
        Assert.Equal(3, display.Count(s => s.Listing != null));
        Assert.Null(layout.Slots[layout.Destination(Item, false)].Listing);
    }

    [Theory]
    [InlineData(100u, false)]
    [InlineData(8u, true)]
    public void Restock_and_fill_use_planned_lots_before_overflow(uint id, bool crystal)
    {
        var a = Seller(1, "RetainerA", 19);
        var b = Seller(2, "RetainerB", 17);
        var plans = new SlotPlans { [a.Key] = [new(id, false, 2, 4)], [b.Key] = [new(Other, false, 2, 1)] };
        List<RestockSource> sources = [crystal ? new(b.Key, b.Key, 40) : new("char.1.bag", null, 40)];
        var free = new Dictionary<string, int> { [a.Key] = 1, [b.Key] = 3 };
        var actions = RestockPlanner.Plan(id, false, 8, 0, 1, 100, sources, free,
            sellOn: b.RetainerName, retainers: [b, a], plans: plans);
        Assert.Equal(new[] { a.Key, b.Key }, actions.Select(x => x.RetainerKey));
        Assert.All(actions, x => Assert.Equal(4, x.Quantity));
        Assert.Equal(crystal, actions[0].NeedsCrystalWithdrawal);
        var fill = RestockPlanner.Plan(id, false, 8, 80, 1, 100, sources, free,
            retainers: [a,b], plans: plans, fillOnly: true, fillRetainer: a.Key);
        Assert.Equal(a.Key, Assert.Single(fill).RetainerKey);
        a.LastRefreshedUtc = DateTime.MinValue;
        var overflow = RestockPlanner.Plan(id, false, 8, 0, 1, 100, sources, free, retainers: [a,b], plans: plans);
        Assert.Equal(b.Key, Assert.Single(overflow).RetainerKey);
    }

    [Fact]
    public void Bulk_crystals_use_the_withdrawal_path_and_batch_limits()
    {
        var a = Seller(1, "RetainerA", 18);
        var b = Seller(2, "RetainerB", 19);
        var plans = new SlotPlans { [a.Key] = [new(8, false, 2, 10)], [b.Key] = [new(Other, false, 1, 1)] };
        b.Inventory.Add(new() { ItemId = 8, Quantity = 50 });
        var actions = Planner.PlanBulk(plans, [a, b], b, null, b.Key, 8, false, 10, 9999, 5, 10, 0, []);
        Assert.Equal(2, actions.Count);
        Assert.All(actions, x => { Assert.Equal(a.Key, x.RetainerKey); Assert.True(x.NeedsCrystalWithdrawal); });
        Assert.Empty(Planner.PlanBulk(plans, [a,b], b, null, b.Key, 8, false, 10, 9999, 5, 10, 0, actions));
    }

    [Fact]
    public void Auto_batch_preserves_other_reservations_and_uses_target_and_keep()
    {
        var a = Seller(1, "RetainerA", 18);
        var b = Seller(2, "RetainerB", 18);
        var plans = new SlotPlans { [a.Key] = [new(Item, false, 1, 5)], [b.Key] = [new(Item, false, 2, 2)] };
        var bag = new CharacterSnapshot { CharacterContentId = 1, Bag =
            [new() { ItemId = Item, Quantity = 10 }, new() { ItemId = Other, Quantity = 20 }] };
        var batch = AutoRestockPlanner.Plan([new() { ItemId = Other, Target = 20, PerListing = 1 },
            new() { ItemId = Item, Target = 1 }], [a,b], bag, new ListingTracker(), (_,_) => false, (_,_) => 0,
            (id,_) => id == Item ? 2 : 0, plans);
        Assert.Equal(a.Key, Assert.Single(batch[0].Actions).RetainerKey);
        Assert.Equal(new[] { 5, 2, 1 }, batch[1].Actions.Select(x => x.Quantity));
        Assert.Equal(new[] { a.Key, b.Key, b.Key }, batch[1].Actions.Select(x => x.RetainerKey));
    }

    [Theory]
    [InlineData(false, 0, 1)]
    [InlineData(false, 1, 1)]
    [InlineData(true, 0, 0)]
    public void Planned_low_stock_counts_occupied_slots_and_lists_what_is_available(
        bool partialInSecondSlot, int keep, int expectedActions)
    {
        var a = Seller(1, "RetainerA");
        var b = Seller(2, "RetainerB");
        var entry = new LowStockEntry { ItemId = Item, Threshold = 0 };
        var plans = new SlotPlans { [a.Key] = [new(Item, false, 2, 99)] };
        a.Listings.Add(new() { ItemId = Item, Quantity = 99, UnitPrice = 120 });
        if (partialInSecondSlot)
            a.Listings.Add(new() { ItemId = Item, ListingIndex = 1, Quantity = 50, UnitPrice = 120 });
        b.Listings.Add(new() { ItemId = Item, Quantity = 99, UnitPrice = 120 });
        var bag = new CharacterSnapshot { CharacterContentId = 1, Bag = [new() { ItemId = Item, Quantity = 99 }] };
        var missing = plans.MissingSlots(1, entry, key => key == a.Key ? a.Listings.Count : b.Listings.Count);
        Assert.Equal(!partialInSecondSlot, entry.IsLow(198, missing));
        Assert.False(entry.IsLow(198, new SlotPlans().MissingSlots(1, entry, _ => 0)));
        var result = AutoRestockPlanner.Plan([entry], [a, b], bag, new ListingTracker(),
            (_, _) => false, (_, _) => 130, (_, _) => keep, plans);
        if (partialInSecondSlot) Assert.Empty(result);
        var actions = result.SelectMany(p => p.Actions).ToList();
        Assert.Equal(expectedActions, actions.Count);
        Assert.All(actions, action =>
        {
            Assert.Equal(a.Key, action.RetainerKey);
            Assert.Equal(99 - keep, action.Quantity);
            Assert.True(action.FullPlannedLot);
            Assert.True(action.ResolveRestockPrice);
        });
    }

    [Theory]
    [InlineData(0, 12)]
    [InlineData(10, 12)]
    [InlineData(50, 0)]
    public void Planned_empty_slot_lists_partial_stock_unless_below_minimum(int minimum, int expected)
    {
        var a = Seller(1, "RetainerA");
        var entry = new LowStockEntry { ItemId = Item, Threshold = 0, Target = 99, PerListing = 99, MinPerListing = minimum };
        var plans = new SlotPlans { [a.Key] = [new(Item, false, 1, 99)] };
        var bag = new CharacterSnapshot { CharacterContentId = 1, Bag = [new() { ItemId = Item, Quantity = 12 }] };
        var result = AutoRestockPlanner.Plan([entry], [a], bag, new ListingTracker(),
            (_, _) => false, (_, _) => 130, (_, _) => 0, plans);
        var actions = result.SelectMany(p => p.Actions).ToList();
        if (expected == 0)
        {
            Assert.Empty(actions);
            Assert.Equal(RestockSkipReason.BelowMinimum, Assert.Single(result).SkipReason);
            return;
        }
        var action = Assert.Single(actions);
        Assert.Equal(a.Key, action.RetainerKey);
        Assert.Equal(expected, action.Quantity);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Bulk_accounts_for_prior_rows_and_fixed_inventory(bool fixedSource)
    {
        var a = Seller(1, "RetainerA", 18);
        var b = Seller(2, "RetainerB", 17);
        var plans = new SlotPlans { [a.Key] = [new(Item, false, 1, 1)], [b.Key] = [new(Other, false, 2, 1)] };
        var stock = new InventoryEntry { ItemId = Item, Quantity = 10 };
        b.Inventory.Add(stock);
        var bag = new CharacterSnapshot { CharacterContentId = 1, Bag = [stock] };
        List<PlannedAction> Run(SlotPlans p, List<PlannedAction> earlier) => Planner.PlanBulk(p, [b,a], b, bag,
            fixedSource ? b.Key : "char.1.bag", Item, false, 100, 99, 4, 1, 0, earlier);
        Assert.All(Run(new(), []), x => Assert.Equal(b.Key, x.RetainerKey));
        var result = Run(plans, []);
        if (fixedSource) Assert.Equal(b.Key, Assert.Single(result).RetainerKey);
        else
        {
            Assert.Equal(2, result.Count);
            Assert.Equal(new[] { a.Key, b.Key }, result.Select(x => x.RetainerKey));
            Assert.Empty(Run(plans, result));
        }
    }
}
