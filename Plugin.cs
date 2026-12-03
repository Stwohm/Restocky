using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Dalamud.Game.Command;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.Text.SeStringHandling;
using Dalamud.Game.Text.SeStringHandling.Payloads;
using Dalamud.IoC;
using Dalamud.Utility;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using Dalamud.Interface.Windowing;
using Restocker.Common;
using Restocker.Windows;
using Restocker.Localization;
using Restocker.Execution;
using Restocker.Market;
using Restocker.Plan;

namespace Restocker;

public sealed class Plugin : IDalamudPlugin
{
    [PluginService] internal static IDalamudPluginInterface PluginInterface { get; private set; } = null!;
    [PluginService] internal static ICommandManager CommandManager { get; private set; } = null!;
    [PluginService] internal static IClientState ClientState { get; private set; } = null!;
    [PluginService] internal static IDataManager DataManager { get; private set; } = null!;
    [PluginService] internal static ITextureProvider Textures { get; private set; } = null!;
    [PluginService] internal static IPluginLog Log { get; private set; } = null!;
    [PluginService] internal static IChatGui ChatGui { get; private set; } = null!;
    [PluginService] internal static IGameGui GameGui { get; private set; } = null!;
    [PluginService] internal static IFramework Framework { get; private set; } = null!;
    [PluginService] internal static IGameInventory GameInventory { get; private set; } = null!;
    [PluginService] internal static IAddonLifecycle AddonLifecycle { get; private set; } = null!;
    [PluginService] internal static IToastGui ToastGui { get; private set; } = null!;
    [PluginService] internal static INotificationManager NotificationManager { get; private set; } = null!;
    [PluginService] internal static IPlayerState PlayerState { get; private set; } = null!;
    [PluginService] internal static IObjectTable ObjectTable { get; private set; } = null!;
    [PluginService] internal static IMarketBoard MarketBoard { get; private set; } = null!;
    [PluginService] internal static ICondition Condition { get; private set; } = null!;

    [PluginService] internal static IGameInteropProvider Interop { get; private set; } = null!;
    internal RetainerHistoryCapture SaleHistory { get; }

    private readonly Bridge.GilhoundBridge gilhoundBridge;

    private readonly PricingDecisionLog decisions;
    private readonly Plan.MatchBellWait matchBell = new();
    private const string CommandName = "/restocky";
    private readonly Dictionary<(uint ItemId, bool IsHq), DalamudLinkPayload> baitMatchLinks = new();

    // Bait link IDs have the high bit set. Price links carry their own item and reviewed price.
    private const uint MatchNqPrice = 0x40000000;
    private const uint MatchHqPrice = MatchNqPrice + 1;
    private readonly DalamudLinkPayload priceLinkNq;
    private readonly DalamudLinkPayload priceLinkHq;

    public static Configuration Configuration { get; private set; } = null!;
    public static Plugin Instance { get; private set; } = null!;
    public RetainerWatcher RetainerWatcher { get; private set; } = null!;
    public readonly WindowSystem WindowSystem = new("Restocky");

    private MainWindow MainWindow { get; }
    private ProgressWindow ProgressWindow { get; }
    private BellWatcher BellWatcher { get; }
    private AutoRetainerDetector ArDetector { get; }
    private Executor Executor { get; }
    internal MarketWatcher MarketWatcher { get; }
    private UndercutHistoryHost Undercuts { get; }
    internal UndercutHistory UndercutHistory => Undercuts.History;
    internal ListingMarketScans ListingScans => Undercuts.ListingScans;
    // Fork: market purchase cost basis.
    private CostLedgerHost Costs { get; }
    private AutoCycleController AutoCycle { get; }
    internal ActivityLog Activity { get; }
    public TrackerHost Tracker { get; }
    public Restocker.Plan.LowStockService LowStock { get; private set; } = null!;

    public Plugin()
    {
        Instance = this;
        Configuration = PluginInterface.GetPluginConfig() as Configuration ?? new Configuration();
        Strings.SetLanguage(Configuration.ResolveLanguage(ClientState.ClientLanguage));

        decisions = new(System.IO.Path.Combine(PluginInterface.GetPluginConfigDirectory(), "pricing-decisions.jsonl"),
            message => Log.Warning(message));
        Activity = new(System.IO.Path.Combine(PluginInterface.GetPluginConfigDirectory(), "activity-log.jsonl"),
            message => Log.Warning($"[Restocky] Activity log: {message}"));
        MarketWatcher = new MarketWatcher(MarketBoard, ObjectTable, Log);
        MarketWatcher.Cache.RestorePrices(Configuration.RestockMarketPrices ?? []);
        MarketWatcher.RestoreSales(Configuration.MarketSaleHistory ?? [], DateTime.UtcNow);
        Undercuts = new UndercutHistoryHost(MarketWatcher, Configuration, Framework, PlayerState, ObjectTable, Log,
            PluginInterface.GetPluginConfigDirectory());
        Costs = new CostLedgerHost(MarketBoard, Framework, Log, PluginInterface.GetPluginConfigDirectory());
        Tracker = new TrackerHost(Framework, ChatGui, DataManager, Log, PluginInterface.GetPluginConfigDirectory(),
            Configuration, Costs.Ledger.Consume);
        Tracker.Tracker.SaleRecorded += sale => Activity.Add("Sale",
            $"{sale.ItemName}{(sale.IsHq ? " (HQ)" : "")} [{sale.RetainerName}] ×{sale.Quantity:N0} · {sale.SoldTotalGil:N0} gil");
        Tracker.Tracker.SaleReverted += sale => Activity.Add("SaleReverted",
            $"{sale.ItemName}{(sale.IsHq ? " (HQ)" : "")} [{sale.RetainerName}] ×{sale.Quantity:N0} · still listed, AllaganMarket sale notice was false");
        SaleHistory = new RetainerHistoryCapture(Tracker.Tracker);
        MarketWatcher.CompetitorsObserved += (item, scan) =>
        {
            var now = DateTime.UtcNow;
            var retainers = Configuration.Snapshots.Values.Where(s => s.CharacterContentId == PlayerState.ContentId)
                .Select(s => s.Key).ToHashSet();
            Tracker.Tracker.ObserveCompetitors(item, false, scan.Competitors(false, Configuration.MatchQuality.For(item, false)), now, retainers);
            Tracker.Tracker.ObserveCompetitors(item, true, scan.Competitors(true, Configuration.MatchQuality.For(item, true)), now, retainers);
        };
        Executor = new Executor(Framework, Log, Configuration, Costs.Ledger, MarketWatcher.Cache);
        MarketWatcher.EmptyResultReplaced += Executor.OnEmptyResultReplaced;
        priceLinkNq = ChatGui.AddChatLinkHandler(MatchNqPrice, OnMatchPrice);
        priceLinkHq = ChatGui.AddChatLinkHandler(MatchHqPrice, OnMatchPrice);
        Executor.History = new PriceHistoryLog(
            System.IO.Path.Combine(PluginInterface.GetPluginConfigDirectory(), "price-history.csv"));
        Executor.RunHistory = new RunReportHistory(
            System.IO.Path.Combine(PluginInterface.GetPluginConfigDirectory(), "runs.json"), message => Log.Warning(message), Activity.Add);

        ArDetector = new AutoRetainerDetector(PluginInterface, NotificationManager, Log);
        var arIpc = new AutoRetainerIpc(PluginInterface, Log, () => ArDetector.IsAutoRetainerLoaded());
        AutoCycle = new AutoCycleController(
            Framework, Condition, ObjectTable, ChatGui, Log, Executor, Configuration,
            () => ArDetector.IsAutoRetainerLoaded(), arIpc);

        LowStock = new Restocker.Plan.LowStockService(Framework, Configuration, Tracker.Tracker, MarketWatcher.Cache, Costs.Ledger);
        MainWindow = new MainWindow(Configuration, Executor, MarketWatcher, AutoCycle, Costs.Ledger);
        WindowSystem.AddWindow(MainWindow);
        ProgressWindow = new ProgressWindow(Executor);
        WindowSystem.AddWindow(ProgressWindow);

        RetainerWatcher = new RetainerWatcher(
            Configuration,
            AddonLifecycle,
            PlayerState,
            ObjectTable,
            DataManager,
            Log
        );

        BellWatcher = new BellWatcher(
            Framework,
            GameGui,
            open => MainWindow.IsOpen = open,
            () => Configuration.AutoOpenOnBell,
            () => RetainerWatcher.CaptureCharacterSnapshot()
        );

        ArDetector.WarnIfPresent();

        CommandManager.AddHandler(CommandName, new CommandInfo(OnCommand)
        {
            HelpMessage = "Open the Restocky window."
        });

        PluginInterface.UiBuilder.Draw += WindowSystem.Draw;
        PluginInterface.UiBuilder.OpenMainUi += ToggleMainUi;
        // 設定タブは MainWindow 内にあるので OpenConfigUi も同じウィンドウへ
        PluginInterface.UiBuilder.OpenConfigUi += ToggleMainUi;
        gilhoundBridge = new(PluginInterface.GetPluginConfigDirectory());
        AutoCycle.DispatchMatch = DispatchMatch;
        AutoCycle.ListenForPostprocess();
    }

    public void Dispose()
    {
        AutoCycle.Dispose();
        PluginInterface.UiBuilder.Draw -= WindowSystem.Draw;
        PluginInterface.UiBuilder.OpenMainUi -= ToggleMainUi;
        PluginInterface.UiBuilder.OpenConfigUi -= ToggleMainUi;
        ChatGui.RemoveChatLinkHandler(MatchNqPrice);
        ChatGui.RemoveChatLinkHandler(MatchHqPrice);
        foreach (var link in baitMatchLinks.Values)
            ChatGui.RemoveChatLinkHandler(link.CommandId);

        gilhoundBridge.Dispose();
        WindowSystem.RemoveAllWindows();
        LowStock.Dispose();
        MarketWatcher.Dispose();
        try
        {
            Configuration.MarketSaleHistory = MarketWatcher.SavedSales(DateTime.UtcNow);
            Configuration.RestockMarketPrices = MarketWatcher.Cache.SavedPrices();
            Configuration.Save();
        }
        catch (Exception ex) { Log.Warning(ex, "[Restocker] could not save cached market prices"); }
        SaleHistory.Dispose();
        Undercuts.Dispose();
        Costs.Dispose();
        Tracker.Dispose();
        Executor.Dispose();
        BellWatcher.Dispose();
        RetainerWatcher.Dispose();
        MainWindow.Dispose();

        CommandManager.RemoveHandler(CommandName);
    }

    private void OnCommand(string command, string args)
    {
        ToggleMainUi();
    }

    public void ToggleMainUi() => MainWindow.Toggle();

    /// <summary>Fork: every Restocky chat line goes through here, on the configured channel.</summary>
    public static void ChatPrint(string message) => PrintChatMessage($"[Restocky] {message}");

    private static void PrintChatMessage(SeString message)
    {
        try
        {
            ChatGui.Print(new Dalamud.Game.Text.XivChatEntry
            {
                Type = (Dalamud.Game.Text.XivChatType)(Configuration?.ChatChannel ?? (int)Dalamud.Game.Text.XivChatType.RetainerSale),
                Message = message,
            });
        }
        catch (Exception ex) { Log.Warning(ex, "[Restocker] chat print failed"); }
    }

    private Payload? BaitLink(uint item, bool hq, int quantity)
    {
        var key = (ItemId: item, IsHq: hq);
        if (!baitMatchLinks.TryGetValue(key, out var link))
        {
            var displayName = MarketItemName(item, hq);
            link = ChatGui.AddChatLinkHandler(BaitMatchOverrides.LinkId(key.ItemId, key.IsHq), (command, message) =>
            {
                if (Configuration.IsHeld(key.ItemId, key.IsHq)) return;
                var payload = message.Payloads.OfType<DalamudLinkPayload>().FirstOrDefault(l => l.CommandId == command);
                if (payload == null || payload.Extra2 < 2) return;
                Executor.QueueBaitMatch(key.ItemId, key.IsHq, payload.Extra2 / 2);
                ChatPrint(string.Format(Strings.BaitMatchQueued, displayName));
            });
            baitMatchLinks.Add(key, link);
        }

        return ChatLinks.MatchPriceLink(link.CommandId, link.Plugin, item, false, 0, quantity);
    }

    internal static string MarketItemName(uint item, bool hq)
    {
        var sheet = DataManager.GetExcelSheet<Lumina.Excel.Sheets.Item>();
        var name = sheet.TryGetRow(item, out var row) ? row.Name.ExtractText() : $"#{item}";
        return hq ? $"{name} (HQ)" : name;
    }

    internal void PrintSummary(IEnumerable<ChatEvent> events)
    {
        foreach (var group in ChatSummary.Format(events))
        {
            var builder = new SeStringBuilder().AddText($"[Restocky] {group.Title} ({group.Lines.Count})");
            foreach (var line in group.Lines)
            {
                var e = line.Event;
                builder.Add(NewLinePayload.Payload).AddText("  ");
                if (e.Item != 0)
                {
                    if (DataManager.GetExcelSheet<Lumina.Excel.Sheets.Item>().HasRow(e.Item))
                        builder.AddItemLink(e.Item, e.Hq).AddText(" ");
                    else builder.AddText($"#{e.Item} ");
                }
                if (e.Category is ChatCategory.Prices or ChatCategory.Guards)
                    builder.AddUiForeground(line.Text, (ushort)(e.Proposed < e.Old ? 17 : 45));
                else builder.AddText(line.Text);
                if (!e.Match || Configuration.IsHeld(e.Item, e.Hq)) continue;
                Payload? link;
                if (e.Category == ChatCategory.Bait) link = BaitLink(e.Item, e.Hq, e.Quantity);
                else
                {
                    // Typed payload: Chat 2 renders a RawPayload-wrapped link as plain text.
                    var handler = e.Hq ? priceLinkHq : priceLinkNq;
                    link = ChatLinks.MatchPriceLink(handler.CommandId, handler.Plugin, e.Item, e.Floor > 0, e.Proposed, e.Quantity);
                    if (link == null)
                    {
                        Log.Warning($"[Restocker] match link could not be built for item={e.Item} hq={e.Hq} proposed={e.Proposed}");
                        continue;
                    }
                }
                if (link == null) continue;
                builder.AddText(" ").Add(link);
                builder.AddUiForeground(e.Category == ChatCategory.Bait ? $"[{Strings.MatchBait}]" : "[Match]", 45)
                    .Add(RawPayload.LinkTerminator);
            }
            PrintChatMessage(builder.Build());
        }
    }

    private void OnMatchPrice(uint command, SeString message)
    {
        var link = message.Payloads.OfType<DalamudLinkPayload>().FirstOrDefault(l => l.CommandId == command);
        if (link is not { Extra1: > 0, Extra2: >= 2 }
            || !long.TryParse(link.ExtraString, NumberStyles.None, CultureInfo.InvariantCulture, out var proposed)
            || proposed <= 0)
        {
            ReportMatch(0, false, "ignored: invalid price link");
            return;
        }
        var item = (uint)link.Extra1;
        var hq = command == MatchHqPrice;
        var held = Configuration.IsHeld(item, hq);
        if (held)
        {
            ReportMatch(item, hq, "ignored: item is on Hold");
            return;
        }
        var q = link.Extra2 / 2;
        var floorReviewed = (link.Extra2 & 1) != 0;
        var matches = Executor.PriceMatches;
        if (matches.IsPending(item, hq, proposed, floorReviewed, Executor.IsRunning, q))
        {
            var waiting = matches.Waiting(item, hq, q);
            ReportMatch(item, hq, waiting == null ? $"Match at {proposed:N0} gil is running."
                : MatchWaitMessage(proposed, waiting.NeedsCycle));
            return;
        }

        var replaced = matches.Queue(item, hq, proposed, floorReviewed, q);
        if (replaced) ReportMatch(item, hq, $"Replaced the waiting Match with {proposed:N0} gil.");
        if (!matchBell.OpeningBell) matchBell.Reset();
        if (matches.Next()?.Key != (item, hq, q) || !DispatchMatch(DateTime.UtcNow))
            ReportMatch(item, hq, MatchWaitMessage(proposed, false));
    }

    private string MatchWaitMessage(long price, bool needsCycle)
    {
        if (needsCycle) return $"Waiting for a full cycle to refresh listings for Match at {price:N0} gil.";
        if (Executor.IsRunning || AutoCycle.CycleRunning)
            return $"Waiting for the current job to finish and the retainer list to open for Match at {price:N0} gil.";
        if (matchBell.OpeningBell)
            return $"Opening the summoning bell. Match at {price:N0} gil runs when the retainer list is ready.";
        return $"Waiting: open the summoning bell — Match at {price:N0} gil runs when the retainer list is ready.";
    }

    // Called on click and before the auto-cycle scheduler, including when its timer is off.
    private bool DispatchMatch(DateTime now)
    {
        var matches = Executor.PriceMatches;
        if (matches.Next() is not { } next)
        {
            matchBell.Reset();
            return false;
        }
        var ((item, hq, q), review) = next;
        var price = review.Price;
        var busy = Executor.IsRunning || AutoCycle.CycleRunning;
        var list = AddonHelper.IsOpen("RetainerList");
        var blocked = AddonHelper.IsOpen("SelectString") || AddonHelper.IsOpen("SelectYesno")
            || AddonHelper.IsOpen("SelectOk") || AddonHelper.IsOpen("ContextMenu")
            || AddonHelper.IsOpen("RetainerSellList") || AddonHelper.IsOpen("RetainerSell")
            || AddonHelper.IsOpen("ContentsFinderConfirm") || AddonHelper.IsBlocked("RetainerList");
        var ready = list && !busy && !blocked && !AddonHelper.IsOpen("Talk")
            && Execution.Executor.ActiveRetainersInDisplayOrder().Count > 0;
        var canOpen = !list && !blocked && !AddonHelper.IsOpen("Talk")
            && ObjectTable.LocalPlayer is { IsCasting: false } && Condition.OnlyAny(ConditionFlag.NormalConditions);
        if (!busy && (ready || matchBell.OpeningBell || (canOpen && !matchBell.Attempted)))
            busy = AutoCycle.AutoRetainerBusy();
        switch (matchBell.Decide(now, busy, list, ready, canOpen))
        {
            case Plan.MatchBellStep.OpenBell:
                if (BellHelper.TryOpenNearestBell())
                {
                    matchBell.Opening(now);
                    ReportMatch(item, hq, $"Opening the summoning bell for Match at {price:N0} gil.");
                }
                else ReportMatch(item, hq, $"Could not open a bell within reach. {MatchWaitMessage(price, false)}");
                return true;
            case Plan.MatchBellStep.AwaitList:
                if (!blocked && Condition[ConditionFlag.OccupiedSummoningBell]) TalkHelper.ClickIfVisible();
                return true;
            case Plan.MatchBellStep.TimedOut:
                ReportMatch(item, hq, $"Bell opening timed out. {MatchWaitMessage(price, false)}");
                return true;
            case Plan.MatchBellStep.Start:
                break;
            default:
                return false;
        }

        matchBell.Reset();
        var plan = Plan.MatchClickPlanner.Plan(LowStock.CurrentRetainers(), item, hq, price, review.Floor,
            Configuration.IsHeld(item, hq), Configuration.EffectiveFloorFor(item, hq, Costs.Ledger).Price,
            Configuration.MaxRaisePercent, q);
        if (!plan.FoundListing)
        {
            review.NeedsCycle = true;
            ReportMatch(item, hq, $"No tracked listing. {MatchWaitMessage(price, true)}");
        }
        else if (plan.Actions.Count == 0)
        {
            matches.Drop(item, hq, q);
            ReportMatch(item, hq, $"Skipped Match at {price:N0} gil. Listings already match or the price is guarded.");
        }
        else
        {
            Executor.StartApplyActions(plan.Actions);
            if (Executor.IsRunning)
            {
                matches.Started(item, hq, price, review.Floor, q);
                var sellers = plan.Actions.Select(a => a.RetainerKey).Distinct().Count();
                ReportMatch(item, hq, $"Started Match at {price:N0} gil for {plan.Actions.Count} listing(s) on {sellers} retainer(s).");
            }
            else
            {
                review.NeedsCycle = true;
                ReportMatch(item, hq, $"Could not start the retainer visits. {MatchWaitMessage(price, true)}");
            }
        }
        return true;
    }

    private void ReportMatch(uint item, bool hq, string outcome)
    {
        Log.Information($"[Restocker] match click: {outcome} (item={item} hq={hq})");
        PrintSummary([new(ChatCategory.Match, outcome, item, hq)]);
    }

    /// <summary>Executor 用: 自動 fetch 中に「期待アイテム」フィルタを設定。</summary>
    public void SetMarketWatcherExpected(uint itemId, bool isHq) => MarketWatcher.SetExpectedItem(itemId, isHq);

    internal SalesSignal SalesFor(uint item, bool hq, int quantity, DateTime now)
    {
        var world = MarketWatcher.HomeWorldId;
        if (world == 0) return SalesSignal.Empty;
        var ours = RestockPricing.OwnSales(Tracker.Tracker, item, hq, PlayerState.ContentId, world, Configuration.Snapshots);
        return SalesSignal.Calculate(item, hq, quantity, MarketWatcher.SalesFor(world, item), ours, now,
            Configuration.MatchQuality.For(item, hq));
    }

    internal IReadOnlySet<string>? PreviousCheaperSellers(uint item, bool hq, BoardObservation? observation, DateTime now)
        => observation == null ? null
            : Undercuts.AheadStock.PreviousSellers(MarketWatcher.HomeWorldId, item, hq, observation.ScanUtc, now);

    internal RestockPrice RestockQuote(string intent, uint item, bool hq, int quantity, long floor, DateTime now,
        MarketScan? live = null, long current = 0)
    {
        var world = MarketWatcher.HomeWorldId;
        var cached = MarketWatcher.Cache.CachedScan(world, item);
        var price = RestockPricing.Resolve(quantity, live?.WorldId == world ? live : null, cached, now,
            Configuration.AutoRestockMaxScanAgeHours, hq, Configuration.MatchQuality.For(item, hq), floor,
            Configuration.ToRepriceSettings(), SalesFor(item, hq, quantity, now), Configuration.IsHeld(item, hq), current,
            observation => PreviousCheaperSellers(item, hq, observation, now));
        if (intent == "restock" && price.UnitPrice > 0 && price.Decision is { Observation: { } scan, Offers: { } offers })
            Undercuts.AheadStock.RecordRestockTarget(world, item, hq, scan.ScanUtc, price.UnitPrice, offers, Configuration.UndercutGil);
        RecordQuote(intent, item, hq, quantity, current, floor, price.Decision);
        return price;
    }

    internal void RecordQuote(string intent, uint item, bool hq, int q, long current, long floor, RepriceDecision d,
        string? retainer = null, int? slot = null, string? outcome = null)
        => decisions.Append(intent, MarketWatcher.HomeWorldId, item, hq, q, current, floor, d, retainer, slot, outcome);

    public void ClearMarketWatcherExpected() => MarketWatcher.ClearExpectedItem();
}
