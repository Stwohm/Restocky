using System;
using System.Collections.Generic;
using System.Linq;
using FFXIVClientStructs.FFXIV.Client.Game;
using Restocker.Common;
using Restocker.Data;
using Restocker.Localization;
using Restocker.Plan;

namespace Restocker.Execution;

public sealed unsafe partial class Executor
{
    private readonly record struct TopUpSlot(InventoryType Container, int Index);

    private sealed record TopUpMove(TopUpSlot Source, int SourceAfter, TopUpSlot Destination, int DestinationAfter,
        int RetainerUnits = 0, Dictionary<TopUpSlot, int>? BeforeSplit = null);

    private sealed class TopUpRun(PlannedAction action, Dictionary<TopUpSlot, int> balanceBefore, int retainerUnits)
    {
        internal PlannedAction Action { get; } = action;
        internal Dictionary<TopUpSlot, int> BalanceBefore { get; } = balanceBefore;
        internal TopUpSlot? ReturnedStack;
        internal TopUpMove? Move;
        internal int RetainerUnitsRemaining = retainerUnits;
        internal int? BalanceBeforeRelist;
        internal DateTime Deadline;
    }

    private TopUpRun? pendingTopUp;
    private readonly HashSet<(uint, bool)> unconfirmedTopUpItems = new();
    private static readonly TimeSpan TopUpTimeout = TimeSpan.FromSeconds(8);

    private static bool WithdrawToRetainer(PlannedAction action)
        => InventoryEntry.IsCrystal(action.ItemId) && action.TopUp!.RetainerUnits > 0;

    private static InventoryType[] WithdrawalContainers(PlannedAction action)
        => InventoryEntry.IsCrystal(action.ItemId)
            ? (WithdrawToRetainer(action) ? RetainerWatcher.RetainerCrystals : RetainerWatcher.PlayerCrystals)
            : CharBagContainers;

    private void StartTopUp(PlannedAction action)
    {
        var im = InventoryManager.Instance();
        var topUp = action.TopUp!;
        var quoted = Plugin.Instance.RestockQuote("top_up", action.ItemId, action.IsHQ, action.Quantity,
            AutoRestockFloor(action.ItemId, action.IsHQ), DateTime.UtcNow, current: action.OldPrice);
        action.UnitPrice = quoted.UnitPrice;
        action.RestockPrice = quoted;
        if (quoted.UnitPrice == 0)
        {
            var decision = quoted.Decision;
            if (decision.MarkForReview)
                ChatEvents.Add(GuardEvent(action.ItemId, action.IsHQ, CurrentJob.RetainerName, action.OldPrice,
                    decision.NewPrice, decision.Reason, decision.ClampedFloor, action.Quantity, decision.Weak));
            FailTopUp(Strings.PriceDecisionLabel(decision));
            return;
        }
        var market = GetTopUpMarketSlot(im, action);
        if (Mode != ExecutionMode.ApplyActions || unconfirmedTopUpItems.Contains((action.ItemId, action.IsHQ))
            || !ValidWritePrice(action)
            || !MatchesTopUpMarketItem(market, action) || market->Quantity != topUp.OriginalQuantity
            || im->GetRetainerMarketPrice((short)action.ListingIndex) != (ulong)action.OldPrice)
        {
            FailTopUp("planned listing is no longer available");
            return;
        }

        var containers = WithdrawalContainers(action);
        var balances = ReadTopUpStacks(im, containers, action);
        var available = balances.Values.Sum();
        var crystal = InventoryEntry.IsCrystal(action.ItemId);
        var required = crystal ? topUp.AddedUnits : topUp.BagUnits + topUp.SaddleUnits;
        var hasRoom = crystal
            ? available <= InventoryEntry.CrystalCapacity - topUp.OriginalQuantity
                && action.Quantity <= InventoryEntry.CrystalCapacity
            : FindTopUpBagRoom(im, balances, topUp.InventoryStackSize, topUp.OriginalQuantity) != null;
        if (!containers.All(t => IsTopUpContainerLoaded(im, t)) || !hasRoom || available < required
            || topUp.BagUnits + topUp.SaddleUnits > LiveCharacterAllowance(im, action)
            || (!crystal && topUp.RetainerUnits > 0
                && ReadTopUpStacks(im, RetainerInventoryContainersStatic, action).Values.Sum() < topUp.RetainerUnits))
        {
            FailTopUp("planned inventory or withdrawal space is no longer available");
            return;
        }

        pendingTopUp = new TopUpRun(action, balances, crystal ? 0 : topUp.RetainerUnits);
        listedRetainerKey = action.RetainerKey;
        // Keep an unresolved withdrawal/relist slot out of the normal listing allocator.
        usedMarketSlots.Add(action.ListingIndex);
        State = ExecutionState.AwaitingTopUp;
        WaitForTopUpWrite(pendingTopUp);
        var slot = (ushort)action.ListingIndex;
        var quantity = (uint)topUp.OriginalQuantity;
        var result = WithdrawToRetainer(action)
            ? im->MoveFromRetainerMarketToRetainerInventory(InventoryType.RetainerMarket, slot, quantity)
            : im->MoveFromRetainerMarketToPlayerInventory(InventoryType.RetainerMarket, slot, quantity);
        log.Information($"[Restocker] top-up withdraw market#{action.ListingIndex} item={action.ItemId} qty={topUp.OriginalQuantity} result={result}");
    }

    private void TickTopUp()
    {
        var run = pendingTopUp!;
        var action = run.Action;
        var topUp = action.TopUp!;
        var im = InventoryManager.Instance();
        var market = GetTopUpMarketSlot(im, action);
        var containers = WithdrawalContainers(action);
        if (market == null || !containers.All(t => IsTopUpContainerLoaded(im, t)))
        {
            AwaitTopUpReadback(run, "active sell list or bags unavailable");
            return;
        }

        var bag = ReadTopUpStacks(im, containers, action);
        if (run.BalanceBeforeRelist is { } bagBeforeRelist)
        {
            var price = (long)im->GetRetainerMarketPrice((short)action.ListingIndex);
            var bagDecrement = bagBeforeRelist - bag.Values.Sum();
            // The slot and bag can settle before the price. Keep polling until the write deadline.
            if (TopUpReadback.Confirmed(MatchesTopUpMarketItem(market, action), market->Quantity, action.Quantity,
                    price, action.UnitPrice, bagDecrement))
            {
                var label = action.RestockPrice is { } quote ? Strings.AutoRestockPriceLabel(quote) : "";
                ChatEvents.Add(new(ChatCategory.Restocked, $"{topUp.OriginalQuantity} → {action.Quantity} @ {action.UnitPrice:N0} · {label}",
                    action.ItemId, action.IsHQ, CurrentJob.RetainerName, Proposed: action.UnitPrice, Match: action.RestockPrice?.Decision.Weak == true,
                    Floor: action.RestockPrice?.Decision.ClampedFloor ?? 0, Quantity: action.Quantity));
                RunHistory?.Add(new RunEntry(CurrentJob.RetainerName, RunEntryKind.TopUp,
                    string.Format(Strings.RunTopUpDone, AutoRestockItemName(action.ItemId, action.IsHQ),
                        topUp.OriginalQuantity, action.Quantity, action.UnitPrice) + " · " + label));
                RecordTopUpResult(action, "confirmed");
                FinishTopUp();
            }
            else
            {
                if (DateTime.UtcNow >= run.Deadline)
                    log.Debug($"[Restocker] top-up relist readback market#{action.ListingIndex}: item={market->ItemId}/{action.ItemId} flags={market->Flags} qty={market->Quantity}/{action.Quantity} price={price}/{action.UnitPrice} bag decrement={bagDecrement}/{action.Quantity}");
                AwaitTopUpReadback(run, "relist was not confirmed");
            }
            return;
        }

        if (run.ReturnedStack == null)
        {
            if (market->ItemId != 0 || bag.Values.Sum() != run.BalanceBefore.Values.Sum() + topUp.OriginalQuantity)
            {
                AwaitTopUpReadback(run, "withdrawal was not confirmed");
                return;
            }

            run.ReturnedStack = bag.Where(p => p.Value > run.BalanceBefore.GetValueOrDefault(p.Key))
                .OrderByDescending(p => p.Value).First().Key;
        }
        if (market->ItemId != 0)
        {
            FailTopUp("market slot changed after withdrawal");
            return;
        }

        if (run.Move is { } move)
        {
            if (!TopUpMoveConfirmed(im, action, move))
            {
                AwaitTopUpReadback(run, "inventory move was not confirmed");
                return;
            }
            run.RetainerUnitsRemaining -= move.RetainerUnits;
            run.Move = null;
        }

        var destination = run.ReturnedStack.Value;
        if (!bag.TryGetValue(destination, out var stackQuantity))
        {
            FailTopUp("withdrawn stack changed");
            return;
        }

        if (run.RetainerUnitsRemaining > 0)
        {
            TransferTopUpRetainerStock(im, run, bag);
            return;
        }
        if (stackQuantity < action.Quantity)
        {
            if (InventoryEntry.IsCrystal(action.ItemId))
            {
                FailTopUp("crystal balance changed after withdrawal");
                return;
            }
            var room = topUp.InventoryStackSize - stackQuantity;
            var source = bag.Where(p => p.Key != destination)
                .OrderBy(p => p.Value > room).ThenByDescending(p => p.Value).FirstOrDefault();
            if (source.Value == 0)
            {
                FailTopUp("insufficient stack quantity after withdrawal");
                return;
            }
            var quantity = Math.Min(source.Value, room);
            if (source.Value > quantity)
                SplitTopUpSource(im, run, bag, source.Key, quantity);
            else
                MoveTopUpStack(im, run, source.Key, destination, quantity, stackQuantity);
            return;
        }

        if (configuration.IsHeld(action.ItemId, action.IsHQ) || !ValidWritePrice(action))
        {
            FailTopUp("Hold or the current floor prevents relisting");
            return;
        }
        var beforeTransfer = topUp.BagUnits + topUp.SaddleUnits == 0 ? run.BalanceBefore.Values.Sum() : (int?)null;
        if (!WithdrawToRetainer(action) && LiveCharacterAllowance(im, action, beforeTransfer) < action.Quantity)
        {
            FailTopUp("character inventory reserve changed before relisting");
            return;
        }
        run.BalanceBeforeRelist = bag.Values.Sum();
        WaitForTopUpWrite(run);
        im->MoveToRetainerMarket(destination.Container, (ushort)destination.Index, InventoryType.RetainerMarket,
            (ushort)action.ListingIndex, (uint)action.Quantity, (uint)action.UnitPrice);
    }

    private void TransferTopUpRetainerStock(InventoryManager* im, TopUpRun run, Dictionary<TopUpSlot, int> bag)
    {
        var inventory = ReadTopUpStacks(im, RetainerInventoryContainersStatic, run.Action);
        var need = run.RetainerUnitsRemaining;
        var source = inventory.OrderBy(p => p.Value > need).ThenByDescending(p => p.Value).FirstOrDefault();
        var quantity = Math.Min(source.Value, need);
        var destination = FindTopUpBagRoom(im, bag, run.Action.TopUp!.InventoryStackSize, quantity);
        if (quantity <= 0 || destination == null)
        {
            FailTopUp("retainer stock or transfer space is no longer available");
            return;
        }
        if (source.Value > quantity)
            SplitTopUpSource(im, run, inventory, source.Key, quantity);
        else
            MoveTopUpStack(im, run, source.Key, destination.Value, quantity, bag.GetValueOrDefault(destination.Value), quantity);
    }

    private void SplitTopUpSource(InventoryManager* im, TopUpRun run, Dictionary<TopUpSlot, int> before, TopUpSlot source, int quantity)
    {
        run.Move = new TopUpMove(source, before[source] - quantity, default, quantity, BeforeSplit: before);
        WaitForTopUpWrite(run);
        im->SplitItem(source.Container, (ushort)source.Index, quantity);
    }

    private void MoveTopUpStack(InventoryManager* im, TopUpRun run, TopUpSlot source, TopUpSlot destination,
        int quantity, int destinationBefore, int retainerUnits = 0)
    {
        run.Move = new TopUpMove(source, 0, destination, destinationBefore + quantity, retainerUnits);
        WaitForTopUpWrite(run);
        im->MoveItemSlot(source.Container, (ushort)source.Index, destination.Container, (ushort)destination.Index, true);
        if (retainerUnits > 0) Wait(SaddleSettleAfterStage);
    }

    private static bool TopUpMoveConfirmed(InventoryManager* im, PlannedAction action, TopUpMove move)
    {
        if (TopUpQuantity(im, move.Source, action) != move.SourceAfter) return false;
        if (move.BeforeSplit == null)
            return TopUpQuantity(im, move.Destination, action) == move.DestinationAfter;

        var containers = CharBagContainers.Contains(move.Source.Container) ? CharBagContainers : RetainerInventoryContainersStatic;
        var current = ReadTopUpStacks(im, containers, action);
        return current.Values.Sum() == move.BeforeSplit.Values.Sum()
            && current.Any(p => p.Value == move.DestinationAfter && !move.BeforeSplit.ContainsKey(p.Key));
    }

    private InventoryItem* GetTopUpMarketSlot(InventoryManager* im, PlannedAction action)
    {
        if (im == null || ActiveRetainerKey() != action.RetainerKey || !AddonHelper.IsOpen("RetainerSellList")) return null;
        var market = im->GetInventoryContainer(InventoryType.RetainerMarket);
        return market != null && market->IsLoaded && action.ListingIndex >= 0 && action.ListingIndex < market->Size
            ? market->GetInventorySlot(action.ListingIndex) : null;
    }

    private static bool IsTopUpContainerLoaded(InventoryManager* im, InventoryType type)
    {
        var container = im->GetInventoryContainer(type);
        return container != null && container->IsLoaded;
    }

    private static bool MatchesTopUpItem(InventoryItem* item, PlannedAction action)
        => item != null && item->ItemId == action.ItemId
            && item->Flags == (action.IsHQ ? InventoryItem.ItemFlags.HighQuality : InventoryItem.ItemFlags.None);

    private static bool MatchesTopUpMarketItem(InventoryItem* item, PlannedAction action)
        => item != null && item->ItemId == action.ItemId
            && ((item->Flags & InventoryItem.ItemFlags.HighQuality) != 0) == action.IsHQ;

    private static Dictionary<TopUpSlot, int> ReadTopUpStacks(InventoryManager* im, InventoryType[] types, PlannedAction action)
    {
        var result = new Dictionary<TopUpSlot, int>();
        if (im == null) return result;
        foreach (var type in types)
        {
            var container = im->GetInventoryContainer(type);
            if (container == null || !container->IsLoaded) continue;
            for (var i = 0; i < container->Size; i++)
            {
                var item = container->GetInventorySlot(i);
                if (MatchesTopUpItem(item, action) && item->Quantity > 0)
                    result.Add(new TopUpSlot(type, i), item->Quantity);
            }
        }
        return result;
    }

    private static int TopUpQuantity(InventoryManager* im, TopUpSlot slot, PlannedAction action)
    {
        var container = im->GetInventoryContainer(slot.Container);
        if (container == null || !container->IsLoaded) return -1;
        var item = container->GetInventorySlot(slot.Index);
        if (MatchesTopUpItem(item, action)) return item->Quantity;
        return item != null && item->ItemId == 0 ? 0 : -1;
    }

    private static TopUpSlot? FindTopUpBagRoom(InventoryManager* im, Dictionary<TopUpSlot, int> bag, int capacity, int quantity)
    {
        foreach (var (slot, count) in bag)
            if (capacity - count >= quantity) return slot;

        foreach (var type in CharBagContainers)
        {
            var container = im->GetInventoryContainer(type);
            if (container == null || !container->IsLoaded) continue;
            for (var i = 0; i < container->Size; i++)
            {
                var item = container->GetInventorySlot(i);
                if (item != null && item->ItemId == 0) return new TopUpSlot(type, i);
            }
        }
        return null;
    }

    private void WaitForTopUpWrite(TopUpRun run)
    {
        run.Deadline = DateTime.UtcNow + TopUpTimeout;
        Throttle();
    }

    private void AwaitTopUpReadback(TopUpRun run, string reason)
    {
        if (DateTime.UtcNow >= run.Deadline) FailTopUp(reason);
        else Throttle();
    }

    private void FailTopUp(string reason)
    {
        var action = currentJobActions.Peek();
        RecordTopUpResult(action, reason);
        var name = AutoRestockItemName(action.ItemId, action.IsHQ);
        var retainer = CurrentJob.RetainerName;
        log.Warning($"[Restocker] top-up skipped retainer={retainer} market#{action.ListingIndex} item={action.ItemId} hq={action.IsHQ}: {reason}");
        string message;
        if (pendingTopUp is { } run)
        {
            var im = InventoryManager.Instance();
            var balance = ReadTopUpStacks(im, WithdrawalContainers(action), action).Values.Sum();
            var market = GetTopUpMarketSlot(im, action);
            if (run.ReturnedStack == null && MatchesTopUpMarketItem(market, action)
                && market->Quantity == action.TopUp!.OriginalQuantity
                && im->GetRetainerMarketPrice((short)action.ListingIndex) == (ulong)action.OldPrice
                && balance == run.BalanceBefore.Values.Sum())
            {
                message = string.Format(Strings.TopUpStillListed, name, retainer, market->Quantity);
            }
            else
            {
                // Keep a withdrawn or unresolved stack available for recovery.
                unconfirmedTopUpItems.Add((action.ItemId, action.IsHQ));
                if (!WithdrawToRetainer(action) && market != null && market->ItemId == 0 && balance >= run.BalanceBefore.Values.Sum() + action.TopUp!.OriginalQuantity)
                    message = string.Format(Strings.TopUpInBag, name, retainer, balance, action.TopUp.OriginalQuantity);
                else
                {
                    var crystal = InventoryEntry.IsCrystal(action.ItemId);
                    var bagCount = WithdrawToRetainer(action) ? ReadTopUpStacks(im, RetainerWatcher.PlayerCrystals, action).Values.Sum() : balance;
                    var retainerCount = market != null
                        ? ReadTopUpStacks(im, crystal ? RetainerWatcher.RetainerCrystals : RetainerInventoryContainersStatic, action).Values.Sum().ToString("N0")
                        : "?";
                    message = string.Format(Strings.TopUpUnconfirmed, name, retainer, bagCount, retainerCount, action.ListingIndex + 1);
                }
            }
        }
        else
            message = string.Format(Strings.TopUpSkipped, name, retainer);
        ChatEvents.Add(new(ChatCategory.Problems, message));
        RunHistory?.Add(new RunEntry(retainer, RunEntryKind.Error, message));
        FinishTopUp();
    }

    private void RecordTopUpResult(PlannedAction action, string outcome)
    {
        if (action.RestockPrice is { } quote)
            Plugin.Instance.RecordQuote("top_up_result", action.ItemId, action.IsHQ, action.Quantity, action.OldPrice,
                AutoRestockFloor(action.ItemId, action.IsHQ), quote.Decision, action.RetainerKey, action.ListingIndex, outcome);
    }

    private void FinishTopUp()
    {
        pendingTopUp = null;
        currentJobActions.Dequeue();
        CompletedActions++;
        runEta!.FinishListing(CurrentJob, runClock.Elapsed, StepThrottle);
        State = ExecutionState.PerformingAction;
        Throttle();
    }
}
