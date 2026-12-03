using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Restocker.Common;
using Restocker.Data;
using Restocker.Localization;
using Restocker.Market;
using Restocker.Plan;

namespace Restocker.Execution;

/// <summary>
/// 自前ステートマシンによるリテイナー巡回・操作の実行器（Y モード）。
///
/// 0.1.x で実装済みのフロー:
///   - <see cref="ExecutionMode.RefreshAll"/>: 各リテイナーを呼び出し → SellList を一瞬開いて
///     RetainerWatcher が snapshot を取り直すのを待ち → 閉じる → 終了 → 次。
///
/// Reprice / NewListing は AwaitingSellDialog / ConfirmingSellDialog 経由で
/// 個別アクションを処理するパスがあるが、価格セットや qty セットの addon 操作は
/// addon 構造体の AskingPrice / Quantity を直接叩く方式で書いている (Marketbuddy 流)。
/// </summary>
public sealed unsafe partial class Executor : IDisposable
{
    private readonly IFramework framework;
    private readonly IPluginLog log;
    private readonly Configuration configuration;
    private readonly Restocker.Market.MarketCache? marketCache;
    private readonly CostLedger costLedger;
    /// <summary>FetchMarketPrice 完了後に発火するコールバック。RepriceTab が -1ギル を当てる用。</summary>
    public System.Action? OnFetchMarketCompleted;

    /// <summary>Fork: fired after each retainer's fetch phase in a non-auto fetch job, with that retainer's snapshot key.</summary>
    public System.Action<string>? OnFetchJobCompleted;

    public ExecutionState State { get; private set; } = ExecutionState.Idle;
    public ExecutionMode Mode { get; private set; }
    public string? StatusMessage { get; private set; }
    public int CompletedJobs { get; private set; }
    public int TotalJobs => jobs.Count;
    internal int CompletedRetainers => jobs.Take(CompletedJobs).Select(j => j.RetainerName).Distinct().Count();
    public int CompletedActions { get; private set; }
    public int TotalActions { get; private set; }
    public bool IsRunning => State != ExecutionState.Idle && State != ExecutionState.Done && State != ExecutionState.Stopped;
    public string CurrentStateLabel => State.ToString();
    internal TimeSpan? EstimatedRemaining => runEta?.Remaining(runClock.Elapsed);

    private readonly Stopwatch runClock = new();
    private RunEta? runEta;
    private bool partialFirstVisit;
    private RetainerVisitJob CurrentJob => jobs[jobCursor];
    private readonly List<RetainerVisitJob> jobs = new();
    private bool HasTopUps => jobs.Any(j => j.Actions.Any(a => a.TopUp != null));
    private int jobCursor;
    private readonly HashSet<string> historyRequested = new();
    private string? historyRetainerKey;
    private long historyReceipt;
    private DateTime historyDeadline;
    private readonly Queue<PlannedAction> currentJobActions = new();
    private bool collectAutoRestock;
    internal bool InAutoRestockPass => autoRestockPass;
    // If the closing read fails, a later handoff must wait for a newer snapshot.
    private readonly HashSet<string> pendingHandoffSnapshots = new();
    private string? autoRetainerKey;
    private bool postprocessOpenedSellList;
    private bool unconfirmedHandoffListing;
    private bool autoRestockPass;
    private readonly Dictionary<string, RetainerSnapshot> autoRestockSnapshots = new();
    private readonly Queue<int> slotsToReadPrice = new();
    private string? readingSnapshotKey;
    private bool cancelRequested;
    /// <summary>このリテイナージョブ内で MoveToRetainerMarket に使った market slot。
    /// サーバ反映ラグで同じスロットを再ターゲットして "swap" 動作になることを防ぐ。</summary>
    private readonly HashSet<int> usedMarketSlots = new();

    /// <summary>AwaitingNewListing 用: 直前の MoveToRetainerMarket の対象 market slot。</summary>
    private int pendingListingSlot = -1;
    private InventoryType pendingSourceContainer;
    private int pendingSourceSlot;
    private int pendingSourceQuantity;
    private bool sourceStayedUnchanged;
    private bool listingRetried;
    private uint pendingListingItemId;
    private bool pendingListingIsHQ;
    private int pendingListingQuantity;
    private string? listedRetainerKey;
    private PlannedAction? pendingReprice;

    /// <summary>PreStagingSaddle 用: 最後の saddle slot 移動を発火した時刻。
    /// 最終 staging からの settle 時間を保証するため。</summary>
    private DateTime? lastStageAt;
    private ((uint ItemId, bool IsHq) Item, int InBag)? pendingStage;
    private readonly HashSet<(uint ItemId, bool IsHq)> failedStages = new();

    /// <summary>FetchAwaitingSellDialog で listing slot click を再送した記録。</summary>
    private bool fetchSlotClickRetried;

    // ---- Fork: fetch phase (see FetchRowQueue for the row-advance contract) ----

    /// <summary>Non-null while the current job is walking sell-list rows for market prices.</summary>
    private FetchRowQueue? fetchRows;
    private readonly ContextMenuRetryPolicy fetchContextMenuRetry = new();

    /// <summary>Set on entering a FetchPrices job; rows are built from the LIVE market
    /// container on the first PerformingAction tick (after the snapshot wait).</summary>
    private bool fetchRowsPending;

    /// <summary>(item, hq) resolved from the currently open RetainerSell dialog.</summary>
    private uint fetchItemId;
    private bool fetchIsHq;

    /// <summary>When ComparePrices was clicked; cache entries older than this are stale.</summary>
    private DateTime fetchClickedAtUtc;
    private DateTime comparisonWaitStart;
    private int comparisonRetries;
    // Checked before the row's dialog opens: Marketbuddy can open the search together with the dialog.
    private bool searchResultWasClosed;
    private DateTime searchRowStartUtc;
    private DateTime searchWindowStart;
    private DateTime? uncertainAttemptStart;
    private DateTime comparisonStarted;
    private uint duplicateItem;
    private DateTime duplicateSkipped, duplicateWindowSeen;
    private string fetchRetainerKey = string.Empty;
    private readonly HashSet<uint> timedOutMarketItems = new();
    internal bool MarketFetchTimedOut(uint itemId) => timedOutMarketItems.Contains(itemId);

    /// <summary>Start of the current job's fetch phase; the planner only trusts data newer than this.</summary>
    internal DateTime JobFetchStartUtc { get; private set; }

    /// <summary>Bait notices already shown this session (key = BaitFinder.Key).</summary>
    private readonly HashSet<string> reportedBaits = new();
    private readonly BaitMatchOverrides baitMatches = new();
    internal PriceMatchOverrides PriceMatches { get; } = new();
    internal Dictionary<(string Retainer, int Slot, uint ItemId, bool IsHq), long> GuardedPrices { get; } = new();
    private readonly Dictionary<string, Dictionary<(int Slot, uint ItemId, bool IsHq), long>> lastBaitPrices = new();

    internal void QueueBaitMatch(uint itemId, bool isHq, int q) => baitMatches.Queue(itemId, isHq, q);

    internal Dictionary<(int Slot, uint ItemId, bool IsHq), long> LastBaitPricesFor(string retainerKey)
    {
        if (!lastBaitPrices.TryGetValue(retainerKey, out var prices))
            lastBaitPrices[retainerKey] = prices = new();
        return prices;
    }

    /// <summary>Fork: append-only price-history.csv. Null = disabled.</summary>
    public PriceHistoryLog? History { get; set; }
    internal RunReportHistory? RunHistory { get; set; }

    /// <summary>Fork: per-run counters for the full / auto cycle summary.</summary>
    public int RepricesApplied { get; private set; }
    public int RepricesSkipped { get; private set; }
    public int ListingsHeld { get; private set; }
    // Fork: retain guarded proposals until the end-of-cycle chat summary.
    private readonly Dictionary<LiveListing, PriceHistoryRow> visitSkippedPrices = new();
    private readonly Dictionary<PriceHistoryRow, ChatEvent> skippedSummaryRows = new();
    internal readonly Dictionary<string, ChatEvent> PrefillSummary = new();
    internal readonly List<ChatEvent> ChatEvents = [];

    /// <summary>Fork: every price actually written in this run, for the chat summary.</summary>
    public List<(string Retainer, uint ItemId, bool IsHq, long OldPrice, long NewPrice)> AppliedReprices { get; } = new();
    private static readonly TimeSpan SaddleSettleAfterStage = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan FetchRowCooldown = TimeSpan.FromMilliseconds(800);

    private DateTime nextStepNoEarlierThan = DateTime.MinValue;
    private static readonly TimeSpan StepThrottle = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan SnapshotWait = TimeSpan.FromMilliseconds(700);
    /// <summary>テキスト一致の SelectString エントリが見つからなかった時に諦めるタイムアウト。</summary>
    private static readonly TimeSpan SelectStringTimeout = TimeSpan.FromSeconds(4);
    private DateTime? waitingSince;
    private DateTime? talkSince;

    public Executor(IFramework framework, IPluginLog log, Configuration configuration, CostLedger costLedger, Restocker.Market.MarketCache? marketCache = null)
    {
        this.framework = framework;
        this.log = log;
        this.configuration = configuration;
        this.costLedger = costLedger;
        this.marketCache = marketCache;
        framework.Update += Tick;
    }

    public void Dispose()
    {
        framework.Update -= Tick;
        RunHistory?.Finish(DateTime.UtcNow, Strings.RunPluginUnloaded, stopped: true);
        RunHistory?.Save();
    }

    public void StartRefreshAll()
    {
        if (IsRunning) { log.Warning("[Restocker] Executor.Start while already running"); return; }
        var retainers = ActiveRetainersInDisplayOrder();
        jobs.Clear();
        foreach (var r in retainers)
        {
            jobs.Add(new RetainerVisitJob { RetainerName = r, Actions = new List<PlannedAction>() });
        }
        Begin(ExecutionMode.RefreshAll);
    }

    /// <summary>
    /// 指定リテイナーの SellList を開いて、画面表示 row 0..N を順番に click → ComparePrices
    /// → MarketCache 更新 を走らせる。snapshot の slot index は画面 row と一致しないので
    /// (FFXIV 側のソートで揺れる) 行順に走らせて、dialog の itemName から item id を
    /// 逆引きして expected を確定する。完了後 <see cref="OnFetchMarketCompleted"/> 発火。
    /// </summary>
    public void StartFetchMarketPricesForRetainer(string retainerKey)
    {
        if (IsRunning) { log.Warning("[Restocker] Executor.Start while already running"); return; }
        if (!configuration.Snapshots.TryGetValue(retainerKey, out var snap))
        {
            log.Warning($"[Restocker] StartFetchMarketPricesForRetainer: unknown key {retainerKey}");
            return;
        }
        // Fork: row count and unique items are read from the LIVE market container once the
        // sell list is open (see BuildFetchRowsFromLive), not from the possibly stale snapshot.
        jobs.Clear();
        jobs.Add(new RetainerVisitJob { RetainerName = snap.RetainerName, Actions = new List<PlannedAction>(), FetchPrices = true });
        Begin(ExecutionMode.ApplyActions);
    }

    /// <summary>
    /// Fork: like <see cref="StartFullCycle"/> but only fetches prices for every retainer; nothing is
    /// applied. <see cref="OnFetchJobCompleted"/> fires per retainer so the UI can prefill prices.
    /// </summary>
    public void StartFetchAll()
    {
        if (IsRunning) { log.Warning("[Restocker] Executor.Start while already running"); return; }
        jobs.Clear();
        foreach (var r in ActiveRetainersInDisplayOrder())
            jobs.Add(new RetainerVisitJob { RetainerName = r, Actions = new List<PlannedAction>(), FetchPrices = true });
        RunHistory?.Start(RunMode.FullPrefill, DateTime.UtcNow);
        Begin(ExecutionMode.ApplyActions);
    }

    /// <summary>
    /// Fork: one pass over every retainer at the bell. For each: open the sell list, fetch
    /// live market prices, plan with <see cref="RepriceRules"/>, apply, close, next.
    /// </summary>
    public void StartFullCycle(bool auto = false)
    {
        if (IsRunning) { log.Warning("[Restocker] Executor.Start while already running"); return; }
        jobs.Clear();
        foreach (var r in ActiveRetainersInDisplayOrder())
            jobs.Add(FullCycleJob(r));
        RunHistory?.Start(auto ? RunMode.Auto : RunMode.Full, DateTime.UtcNow);
        Begin(ExecutionMode.FullCycle);
    }

    private static RetainerVisitJob FullCycleJob(string name) => new()
    {
        RetainerName = name,
        Actions = new List<PlannedAction>(),
        FetchPrices = true,
        AutoPlan = true,
    };

    internal bool StartAutoRetainerCycle(string retainerName)
    {
        if (IsRunning || !Plugin.Condition[ConditionFlag.OccupiedSummoningBell]) return false;
        var key = RetainerHistoryCapture.ActiveKey(out var activeName);
        if (key == null || activeName != retainerName) return false;
        jobs.Clear();
        jobs.Add(FullCycleJob(retainerName));
        RunHistory?.Start(RunMode.AutoRetainer, DateTime.UtcNow);
        Begin(ExecutionMode.FullCycle, key);
        return true;
    }

    internal void EndAutoRetainerCycle(string reason)
    {
        if (autoRetainerKey == null) return;
        try
        {
            if (IsRunning) Stop(reason);
            if (State == ExecutionState.Done || autoRetainerKey != ActiveRetainerKey()) return;

            // Return the menus we opened to AR's quit task, without dismissing its retainer.
            if (postprocessOpenedSellList)
            {
                ContextMenuHelper.Close();
                foreach (var name in new[] { "ItemSearchResult", "RetainerSell", "RetainerSellList" })
                {
                    var addon = AddonHelper.GetVisible(name);
                    if (addon != null) Callback.Fire(addon, true, -1);
                }
            }
            if (historyRetainerKey != null)
            {
                var history = AddonHelper.GetVisible("RetainerHistory");
                if (history != null) history->Close(true);
            }
        }
        finally { autoRetainerKey = null; }
    }

    internal void StopForUnload()
    {
        if (autoRetainerKey != null) EndAutoRetainerCycle(Strings.RunPluginUnloaded);
        else if (IsRunning) Stop(Strings.RunPluginUnloaded);
    }

    internal void InterruptAutoRetainerCycle()
    {
        EndAutoRetainerCycle(Strings.AutoRetainerCycleStopped);
    }

    public void StartApplyActions(IEnumerable<PlannedAction> actions)
    {
        if (IsRunning) { log.Warning("[Restocker] Executor.Start while already running"); return; }
        var problems = new List<ChatEvent>();
        var groups = RetainerVisitJob.GroupApplyActions(actions);
        var restocking = groups.SelectMany(g => g).Any(a => a.StockRestock || a.TopUp != null);
        RunHistory?.Start(restocking ? RunMode.Restock : RunMode.Apply, DateTime.UtcNow);
        // RetainerKey ごとにグループ化、各リテイナー名を解決
        jobs.Clear();
        foreach (var group in groups)
        {
            var key = group[0].RetainerKey;
            if (!configuration.Snapshots.TryGetValue(key, out var snap))
            {
                log.Warning($"[Restocker] unknown retainer key in plan: {key}");
                problems.Add(new(ChatCategory.Problems, Strings.RunUnknownRetainer, Retainer: key));
                RunHistory?.Add(new RunEntry(key, RunEntryKind.Error, Strings.RunUnknownRetainer));
                continue;
            }
            jobs.AddRange(RetainerVisitJob.ListingVisits(group, snap.RetainerName, CrystalSourceName));
        }
        Begin(ExecutionMode.ApplyActions);
        ChatEvents.AddRange(problems);
        if (jobs.Count == 0) FlushSummary();
        PrintPreferredRetainerFallbacks(jobs.SelectMany(job => job.Actions));
    }

    private void Begin(ExecutionMode mode, string? postprocessKey = null)
    {
        Mode = mode;
        autoRetainerKey = postprocessKey;
        postprocessOpenedSellList = false;
        unconfirmedHandoffListing = false;
        if (mode == ExecutionMode.FullCycle)
        {
            baitMatches.BeginCycle();
            PriceMatches.BeginCycle();
        }
        else PriceMatches.BeginApply();
        collectAutoRestock = mode == ExecutionMode.FullCycle
            && configuration.AutoRestockDuringCycle
            && configuration.HasAutoRestock(Plugin.PlayerState.ContentId);
        autoRestockPass = false;
        confirmedWithdrawals.Clear();
        completedPartialCrystals.Clear();
        withdrawalFailures.Clear();
        pendingTopUp = null;
        unconfirmedTopUpItems.Clear();
        pendingReprice = null;
        autoRestockSnapshots.Clear();
        restockScans.Clear();
        restockComparing = false;
        historyRequested.Clear();
        historyRetainerKey = null;
        jobCursor = 0;
        CompletedJobs = 0;
        CompletedActions = 0;
        partialFirstVisit = postprocessKey != null;
        InitializeEta();
        runClock.Restart();
        cancelRequested = false;
        cancellationReason = null;
        StatusMessage = null;
        waitingSince = null;
        talkSince = null;
        usedMarketSlots.Clear();
        fetchRows = null;
        fetchRowsPending = false;
        fetchContextMenuRetry.Reset();
        RepricesApplied = 0;
        AppliedReprices.Clear();
        RepricesSkipped = 0;
        skippedSummaryRows.Clear();
        PrefillSummary.Clear();
        ChatEvents.Clear();
        ListingsHeld = 0;
        if (jobs.Count == 0)
        {
            State = ExecutionState.Done;
            RunHistory?.Finish(DateTime.UtcNow, Strings.RunNoRetainers, stopped: true);
            return;
        }

        if (postprocessKey != null)
        {
            State = ExecutionState.AwaitingSelectString;
            Throttle();
            return;
        }

        // smart-start: 既に対象リテイナーの SellList を開いている場合は
        // ベル巡回をスキップして直接 PerformingAction から走る
        if (AddonHelper.IsOpen("RetainerSellList"))
        {
            var rm = RetainerManager.Instance();
            var active = rm != null ? rm->GetActiveRetainer() : null;
            var activeName = active != null ? active->NameString : null;
            var orderedRestock = jobs.Any(j => j.Actions.Any(a => a.OverflowListing));
            if (activeName != null && (jobs.Any(j => j.Withdrawal != null)
                || orderedRestock && jobs[0].RetainerName != activeName))
            {
                jobs.Insert(0, new() { RetainerName = activeName, Actions = [] });
                partialFirstVisit = true;
                InitializeEta();
                State = ExecutionState.ClosingSellList;
                return;
            }
            if (jobs[0].RetainerName == activeName
                || (!HasTopUps && !orderedRestock && RetainerVisitJob.StartAtActive(jobs, activeName)))
            {
                partialFirstVisit = true;
                EnterJob();
                State = jobs[0].NeedsSaddleStaging ? ExecutionState.PreStagingSaddle : ExecutionState.PerformingAction;
                log.Info($"[Restocker] Executor start (smart): mode={mode}, jobs={jobs.Count}, actions={TotalActions}, starting at active retainer '{activeName}'");
                return;
            }
        }

        State = ExecutionState.SelectingRetainer;
        log.Info($"[Restocker] Executor start: mode={mode}, jobs={jobs.Count}, actions={TotalActions}");
    }

    private void InitializeEta()
    {
        var characterId = Plugin.PlayerState.ContentId;
        var work = new Dictionary<RetainerVisitJob, RunEtaWork>();
        var timings = configuration.RunEtaTimings;
        TotalActions = 0;
        foreach (var job in jobs)
        {
            var snapshot = configuration.Snapshots.Values.FirstOrDefault(s =>
                s.CharacterContentId == characterId && s.RetainerName == job.RetainerName);
            var estimate = RunEtaWork.ForJob(job, timings, snapshot?.Listings ?? [], configuration.IsHeld);
            work.Add(job, estimate);
            TotalActions += estimate.Rows + estimate.Reprices + job.Actions.Count(a => a.Kind != PlannedActionKind.Reprice);
        }
        runEta = new RunEta(timings, work);
    }

    private void FinishVisit()
    {
        Plugin.Instance?.MarketWatcher.EndVisit();
        var learnOverhead = !partialFirstVisit;
        runEta!.FinishVisit(CurrentJob, runClock.Elapsed, learnOverhead);
        partialFirstVisit = false;
        CompletedJobs++;
    }

    private void SaveEtaTimings()
    {
        configuration.RunEtaTimings = runEta!.Timings;
        configuration.Save();
    }

    private string? cancellationReason;

    public void Cancel(string? reason = null)
    {
        if (!IsRunning) return;
        cancelRequested = true;
        cancellationReason = reason ?? cancellationReason;
        log.Info("[Restocker] Executor cancel requested");
    }

    private void Tick(IFramework _)
    {
        if (!IsRunning) return;
        // Give an in-flight withdrawal a chance to finish its relist before cancelling the run.
        if (cancelRequested && pendingTopUp == null) { Stop("cancelled"); return; }
        if (DateTime.UtcNow < nextStepNoEarlierThan) return;

        try
        {
            if (autoRetainerKey != null && !configuration.RunFullCycleAfterAutoRetainer)
            {
                Stop(Strings.AutoRetainerCycleStopped);
                return;
            }
            if (autoRetainerKey != null && (!Plugin.Condition[ConditionFlag.OccupiedSummoningBell]
                || autoRetainerKey != ActiveRetainerKey()))
            {
                Stop(Strings.AutoRetainerRetainerUnavailable);
                return;
            }

            // Fork: retainer greeting / farewell lines ("Talk" box) block every menu until clicked.
            if (TalkHelper.ClickIfVisible())
            {
                talkSince ??= DateTime.UtcNow;
                if (DateTime.UtcNow - talkSince.Value >= TimeSpan.FromSeconds(15))
                {
                    Stop("timed out waiting for Talk to close");
                    return;
                }
                log.Debug("[Restocker] advanced Talk dialog");
                waitingSince = null; // the wait timers should not count time spent in dialogue
                Throttle();
                return;
            }
            talkSince = null;

            switch (State)
            {
                case ExecutionState.SelectingRetainer: TickSelectingRetainer(); break;
                case ExecutionState.AwaitingSelectString: TickAwaitingSelectString(); break;
                case ExecutionState.OpeningSellList: TickOpeningSellList(); break;
                case ExecutionState.AwaitingSellList: TickAwaitingSellList(); break;
                case ExecutionState.PerformingAction: TickPerformingAction(); break;
                case ExecutionState.ReadingPrices: TickReadingPrices(); break;
                case ExecutionState.AwaitingSellDialogForReading: TickAwaitingSellDialogForReading(); break;
                case ExecutionState.AwaitingSellListAfterReading: TickAwaitingSellListAfterReading(); break;
                case ExecutionState.AwaitingContextMenu: TickAwaitingContextMenu(); break;
                case ExecutionState.ClickingPutUpForSale: TickClickingPutUpForSale(); break;
                case ExecutionState.FetchAwaitingContextMenuClose: TickFetchAwaitingContextMenuClose(); break;
                case ExecutionState.AwaitingSellDialog: TickAwaitingSellDialog(); break;
                case ExecutionState.ConfirmingSellDialog: TickConfirmingSellDialog(); break;
                case ExecutionState.AwaitingSaddleMove: TickAwaitingSaddleMove(); break;
                case ExecutionState.PreStagingSaddle: TickPreStagingSaddle(); break;
                case ExecutionState.AwaitingNewListing: TickAwaitingNewListing(); break;
                case ExecutionState.AwaitingTopUp: TickTopUp(); break;
                case ExecutionState.WithdrawingCrystals: TickCrystalWithdrawal(); break;
                case ExecutionState.FetchAwaitingSellDialog: TickFetchAwaitingSellDialog(); break;
                case ExecutionState.FetchAwaitingMarketData: TickFetchAwaitingMarketData(); break;
                case ExecutionState.FetchAwaitingComparison: TickAwaitingComparison(); break;
                case ExecutionState.FetchAwaitingSellListAfter: TickFetchAwaitingSellListAfter(); break;
                case ExecutionState.ClosingSellList: TickClosingSellList(); break;
                case ExecutionState.AwaitingSelectStringAfterSell: TickAwaitingSelectStringAfterSell(); break;
                case ExecutionState.AwaitingSaleHistory: TickSaleHistory(); break;
                case ExecutionState.DismissingRetainer: TickDismissingRetainer(); break;
                case ExecutionState.AwaitingDismissed: TickAwaitingDismissed(); break;
                case ExecutionState.HandoverAwaitContext: TickHandoverAwaitContext(); break;
                case ExecutionState.HandoverAwaitDialog: TickHandoverAwaitDialog(); break;
            }
        }
        catch (Exception ex)
        {
            log.Error(ex, "[Restocker] Executor tick exception");
            if (State == ExecutionState.WithdrawingCrystals)
            {
                FinishCrystalWithdrawal("exception while withdrawing crystals");
                return;
            }
            if (pendingTopUp != null)
            {
                FailTopUp("exception during top-up");
                return;
            }
            Stop($"tick exception: {ex.GetType().Name}");
        }
    }

    private void Throttle() => nextStepNoEarlierThan = DateTime.UtcNow + StepThrottle;
    private void Wait(TimeSpan span) => nextStepNoEarlierThan = DateTime.UtcNow + span;
    private void AwaitRetainerMenu(string name)
    {
        waitingSince ??= DateTime.UtcNow;
        if (DateTime.UtcNow - waitingSince.Value >= TimeSpan.FromSeconds(15))
            Stop($"timed out waiting for {name} ({State})");
    }
    private void Stop(string reason)
    {
        var awaitingListing = State == ExecutionState.AwaitingNewListing && pendingListingSlot >= 0;
        if (State == ExecutionState.WithdrawingCrystals)
        {
            FinishCrystalWithdrawal(reason, allowFallback: false);
            var transfer = CurrentJob.Withdrawal!;
            var detail = withdrawalFailures[transfer];
            ChatEvents.Add(new(ChatCategory.Problems, detail, transfer.ItemId, transfer.IsHQ, CurrentJob.RetainerName));
            RunHistory?.Add(new RunEntry(CurrentJob.RetainerName, RunEntryKind.RestockSkipped, detail));
        }
        if (pendingTopUp != null) FailTopUp(reason);
        Plugin.Instance?.MarketWatcher.EndVisit();
        State = ExecutionState.Stopped;
        StatusMessage = reason;
        if (restockComparing && (autoRetainerKey == null || autoRetainerKey == ActiveRetainerKey())) CloseRestockComparison();
        restockComparing = false;
        fetchRows = null;
        fetchRowsPending = false;
        fetchContextMenuRetry.Reset();
        Plugin.Instance?.ClearMarketWatcherExpected();
        if (awaitingListing) TickAwaitingNewListing();
        if (pendingReprice is { } action)
        {
            pendingReprice = null;
            TickPendingReprice(action);
        }
        CaptureListingsAfterActions();
        if (RunHistory?.IsRecording != true) Plugin.Instance?.Activity.Add("Stopped", cancellationReason ?? reason);
        ChatEvents.Add(new(ChatCategory.Problems, cancellationReason ?? reason));
        FlushSummary();
        RunHistory?.Finish(DateTime.UtcNow, cancellationReason ?? reason, stopped: true);
        log.Warning($"[Restocker] Executor stopped: {reason}");
    }

    // ---------------- 状態ごと ----------------

    private void TickSelectingRetainer()
    {
        if (jobCursor >= jobs.Count)
        {
            State = ExecutionState.Done;
            RunHistory?.Finish(DateTime.UtcNow, Strings.RunCompleted);
            return;
        }

        var addon = AddonHelper.GetVisible("RetainerList");
        if (addon == null) { Stop("RetainerList not visible"); return; }

        var job = jobs[jobCursor];
        var ordered = ActiveRetainersInDisplayOrder();
        var idx = ordered.IndexOf(job.RetainerName);
        if (idx < 0) { Stop($"retainer '{job.RetainerName}' not in bell list"); return; }

        Callback.Fire(addon, true, 2, (uint)idx, Callback.ZeroAtkValue, Callback.ZeroAtkValue);
        log.Debug($"[Restocker] click retainer #{idx} = {job.RetainerName}");
        State = ExecutionState.AwaitingSelectString;
        Throttle();
    }

    private void TickAwaitingSelectString()
    {
        if (!AddonHelper.IsOpen("SelectString")) { AwaitRetainerMenu("SelectString"); return; }
        if (waitingSince == null) waitingSince = DateTime.UtcNow;

        if (CurrentJob.Withdrawal != null)
        {
            StartCrystalWithdrawal();
            return;
        }
        var idx = SelectStringHelper.FindEntryIndex(IsJobSellEntry);
        if (idx >= 0)
        {
            var entries = SelectStringHelper.EnumerateEntries();
            var matched = idx < entries.Count ? entries[idx] : "?";
            log.Information($"[Restocker] SelectString matched [{idx}] = '{matched}' (all: {string.Join(" | ", entries)})");
            waitingSince = null;
            State = ExecutionState.OpeningSellList;
            Throttle();
            return;
        }

        if (DateTime.UtcNow - waitingSince.Value > SelectStringTimeout)
        {
            var entries = SelectStringHelper.EnumerateEntries();
            log.Warning($"[Restocker] sell-items entry not found. Entries seen: {string.Join(" | ", entries)}");
            Stop("sell-items entry not found in retainer menu (see /xllog for entries)");
        }
    }

    private void TickOpeningSellList()
    {
        if (!SelectStringHelper.ClickEntry(IsJobSellEntry)) { AwaitRetainerMenu("sell-items entry"); return; }
        waitingSince = null;
        if (autoRetainerKey != null) postprocessOpenedSellList = true;
        State = ExecutionState.AwaitingSellList;
        Throttle();
    }

    private void TickAwaitingSellList()
    {
        if (!AddonHelper.IsOpen("RetainerSellList")) { AwaitRetainerMenu("RetainerSellList"); return; }
        waitingSince = null;

        // 新しいリテイナーに入ったので市場スロットの占有メモはリセット
        usedMarketSlots.Clear();

        // PostRequestedUpdate で snapshot が拾われるまで一拍待つ
        Wait(SnapshotWait);

        // Refresh / Apply 共通: RetainerWatcher が PostRequestedUpdate で
        // GetRetainerMarketPrice 経由で各 listing の現在価格を埋めてくれるので、
        // ここでは PerformingAction に進めば良い (Refresh は Actions 空 → 即 close)。
        EnterJob();

        // saddle source の NewListing が混じっていれば、必要量を bag に pre-staging
        // してから出品 phase に入る。1 件ずつ stage→listing をやると server で
        // staging のトランザクションを完了する前に出品コマンドが届いて拒否される
        // ことが観測されているため、staging を一括で先に終わらせる方式にした。
        if (jobs[jobCursor].NeedsSaddleStaging)
        {
            log.Information("[Restocker] saddle source detected, entering PreStagingSaddle");
            State = ExecutionState.PreStagingSaddle;
            waitingSince = null;
            return;
        }

        State = ExecutionState.PerformingAction;
    }

    /// <summary>
    /// 現在ジョブの全 NewListing(saddle source) 必要量を集計し、
    /// 既に bag にある分との差分だけ saddle → bag に staging する。
    /// 1 tick = 1 saddle slot 移動 + Wait。すべて満たされたら PerformingAction へ。
    /// </summary>
    private void TickPreStagingSaddle()
    {
        if (pendingStage is { } pending && lastStageAt is { } stagedAt)
        {
            if (TotalInCharBag(pending.Item.ItemId, pending.Item.IsHq) <= pending.InBag)
            {
                // A rejected move can leave the same stack available. Wait for it to settle,
                // then skip that item's staging so an unattended cycle can continue.
                var remaining = SaddleSettleAfterStage - (DateTime.UtcNow - stagedAt);
                if (remaining > TimeSpan.Zero) { Wait(remaining); return; }
                failedStages.Add(pending.Item);
                log.Warning($"[Restocker] saddle move not confirmed: item={pending.Item.ItemId} hq={pending.Item.IsHq}");
            }
            pendingStage = null;
        }

        var activeKey = AddonHelper.IsOpen("RetainerSellList") ? ActiveRetainerKey() : null;
        var actions = currentJobActions.Where(a => !unconfirmedTopUpItems.Contains((a.ItemId, a.IsHQ))
            && (!(a.StockRestock || a.TopUp != null) || a.RetainerKey == activeKey)
            && (!autoRestockPass || CanAutoRestock(a)));
        var laterActions = autoRestockPass || currentJobActions.Any(a => a.StockRestock || a.TopUp != null
            || configuration.KeepFor(a.ItemId, a.IsHQ) > 0)
            ? jobs.Skip(jobCursor + 1).SelectMany(j => j.Actions).Where(a => !autoRestockPass || CanAutoRestock(a))
            : null;
        var needs = RestockPlanner.SaddleStagingNeeds(actions, laterActions);

        var im = InventoryManager.Instance();
        if (im == null) { Stop("InventoryManager null"); return; }

        // 1 種類でも不足していれば 1 saddle slot を bag に運んで return
        foreach (var (k, need) in needs)
        {
            if (failedStages.Contains(k)) continue;
            var inBag = TotalInCharBag(k.ItemId, k.IsHq);
            if (inBag >= need) continue;

            log.Information($"[Restocker] pre-stage need item={k.ItemId} hq={k.IsHq} need={need} inBag={inBag}, moving 1 saddle slot");
            if (!StageOneSaddleSlot(k.ItemId, k.IsHq))
            {
                log.Warning($"[Restocker] pre-stage cannot stage item={k.ItemId} hq={k.IsHq} (no saddle slot or no free bag slot). Continuing with what we have.");
                continue;
            }
            lastStageAt = DateTime.UtcNow;
            pendingStage = (k, inBag);
            // server 側のトランザクションを待つ
            Wait(TimeSpan.FromMilliseconds(1000));
            return;
        }

        // 全てのアイテム需要が満たされた → 最後の staging から settle 時間を確保
        if (lastStageAt.HasValue)
        {
            var elapsed = DateTime.UtcNow - lastStageAt.Value;
            if (elapsed < SaddleSettleAfterStage)
            {
                var remaining = SaddleSettleAfterStage - elapsed;
                log.Information($"[Restocker] pre-staging satisfied, settling {remaining.TotalMilliseconds:F0}ms before listings");
                Wait(remaining);
                return;
            }
        }

        log.Information("[Restocker] pre-staging complete, starting listings");
        lastStageAt = null;
        State = ExecutionState.PerformingAction;
        Throttle();
    }

    /// <summary>キャラバッグ内の対象アイテムの合計数量。</summary>
    private int TotalInCharBag(uint itemId, bool isHQ)
    {
        var im = InventoryManager.Instance();
        if (im == null) return 0;
        var total = 0;
        foreach (var t in CharBagContainers)
        {
            var c = im->GetInventoryContainer(t);
            if (c == null) continue;
            for (var i = 0; i < c->Size; i++)
            {
                var item = c->GetInventorySlot(i);
                if (item == null || item->ItemId != itemId) continue;
                var hq = (item->Flags & InventoryItem.ItemFlags.HighQuality) != 0;
                if (hq != isHQ) continue;
                total += (int)item->Quantity;
            }
        }
        return total;
    }

    /// <summary>該当アイテムを持つ saddle slot を 1 つ char bag の空き slot に丸ごと移動。</summary>
    private bool StageOneSaddleSlot(uint itemId, bool isHQ)
    {
        var im = InventoryManager.Instance();
        if (im == null) return false;

        foreach (var st in SaddleContainers)
        {
            var sc = im->GetInventoryContainer(st);
            if (sc == null || !sc->IsLoaded) continue;
            for (var si = 0; si < sc->Size; si++)
            {
                var sit = sc->GetInventorySlot(si);
                if (sit == null || sit->ItemId != itemId) continue;
                var hq = (sit->Flags & InventoryItem.ItemFlags.HighQuality) != 0;
                if (hq != isHQ) continue;
                if (sit->Quantity == 0) continue;

                foreach (var bt in CharBagContainers)
                {
                    var bc = im->GetInventoryContainer(bt);
                    if (bc == null || !bc->IsLoaded) continue;
                    for (var bi = 0; bi < bc->Size; bi++)
                    {
                        var bit = bc->GetInventorySlot(bi);
                        if (bit != null && bit->ItemId == 0)
                        {
                            var ret = im->MoveItemSlot(st, (ushort)si, bt, (ushort)bi, true);
                            log.Information($"[Restocker] pre-stage {st}#{si}({sit->Quantity}) → {bt}#{bi} ret={ret}");
                            return true;
                        }
                    }
                }
                log.Warning("[Restocker] pre-stage: no free char bag slot");
                return false;
            }
        }
        return false;
    }

    private void TickReadingPrices()
    {
        if (slotsToReadPrice.Count == 0)
        {
            // 全 listing 読み終わり → snapshot 保存して closing へ
            if (!string.IsNullOrEmpty(readingSnapshotKey)) configuration.Save();
            readingSnapshotKey = null;
            State = ExecutionState.ClosingSellList;
            Throttle();
            return;
        }

        var slot = slotsToReadPrice.Peek();
        ClickListingSlot(slot);
        State = ExecutionState.AwaitingSellDialogForReading;
        Throttle();
    }

    private void TickAwaitingSellDialogForReading()
    {
        var addon = AddonHelper.GetVisible("RetainerSell");
        if (addon == null) return;
        var sell = (AddonRetainerSell*)addon;

        var price = ReadAskingPrice(sell);
        var slot = slotsToReadPrice.Dequeue();
        if (price > 0 && !string.IsNullOrEmpty(readingSnapshotKey)
            && configuration.Snapshots.TryGetValue(readingSnapshotKey, out var snap))
        {
            var listing = snap.Listings.FirstOrDefault(l => l.ListingIndex == slot);
            if (listing != null) listing.UnitPrice = price;
            log.Debug($"[Restocker] read price slot={slot} value={price}");
        }
        else
        {
            log.Warning($"[Restocker] could not read AskingPrice for slot={slot}");
        }

        // RetainerSell ダイアログを Cancel で閉じる（変更を保存しない）
        Callback.Fire(addon, true, -1);
        State = ExecutionState.AwaitingSellListAfterReading;
        Throttle();
    }

    private void TickAwaitingSellListAfterReading()
    {
        if (AddonHelper.IsOpen("RetainerSell")) return;
        if (!AddonHelper.IsOpen("RetainerSellList")) return;
        State = ExecutionState.ReadingPrices;
        Throttle();
    }

    private static long ReadAskingPrice(AddonRetainerSell* sell)
    {
        if (sell == null || sell->AskingPrice == null) return 0;
        var node = sell->AskingPrice->AtkTextNode;
        if (node == null) return 0;
        var text = node->NodeText.ToString() ?? string.Empty;
        var sb = new System.Text.StringBuilder(text.Length);
        foreach (var c in text) if (c >= '0' && c <= '9') sb.Append(c);
        return long.TryParse(sb.ToString(), out var v) ? v : 0;
    }

    // ---------------- Fork: job entry / fetch phase / live reads ----------------

    private bool jobObserved;

    private void FlushSummary()
    {
        ChatEvents.AddRange(skippedSummaryRows.Values);
        ChatEvents.AddRange(PrefillSummary.Values);
        try { Plugin.Instance.PrintSummary(ChatEvents); }
        catch (Exception ex) { log.Warning(ex, "[Restocky] Could not render chat summary"); }
        ChatEvents.Clear();
        skippedSummaryRows.Clear();
        PrefillSummary.Clear();
    }

    internal ChatEvent GuardEvent(uint item, bool hq, string retainer, long current, long proposed, RepriceReason reason, long floor, int quantity, bool weak = false)
        => new(ChatCategory.Guards, weak ? " · " + Strings.WeakEvidence : "", item, hq, retainer, current, proposed,
            reason == RepriceReason.MaxRaise ? configuration.MaxRaisePercent : configuration.MaxDropPercent,
            !configuration.IsHeld(item, hq), Floor: floor, Quantity: quantity);

    private void ObserveListingsNow()
    {
        try
        {
            var im = InventoryManager.Instance();
            var market = im != null ? im->GetInventoryContainer(InventoryType.RetainerMarket) : null;
            if (market == null || !market->IsLoaded) return;
            var key = ActiveRetainerKey();
            if (string.IsNullOrEmpty(key)) return;
            var items = Plugin.DataManager.GetExcelSheet<Lumina.Excel.Sheets.Item>();
            Plugin.Instance?.Tracker.Tracker.ObserveRetainer(
                key, jobs[jobCursor].RetainerName, ReadLiveListings(),
                id => items.TryGetRow(id, out var row) ? row.Name.ExtractText() : $"#{id}",
                DateTime.UtcNow, authoritative: true);
        }
        catch (Exception ex) { log.Warning(ex, "[Restocker] listing observation failed"); }
    }

    private void EnterJob()
    {
        Plugin.Instance.Activity.Add("Retainer", CurrentJob.RetainerName);
        jobObserved = false;
        listedRetainerKey = null;
        lastStageAt = null;
        pendingStage = null;
        failedStages.Clear();
        currentJobActions.Clear();
        foreach (var a in jobs[jobCursor].Actions) currentJobActions.Enqueue(a);
        fetchRows = null;
        fetchRowsPending = jobs[jobCursor].FetchPrices;
    }

    /// <summary>Occupied RetainerMarket slots of the active retainer, read from the game now.</summary>
    private List<LiveListing> ReadLiveListings()
    {
        var result = new List<LiveListing>();
        var im = InventoryManager.Instance();
        if (im == null) return result;
        var market = im->GetInventoryContainer(InventoryType.RetainerMarket);
        if (market == null || !market->IsLoaded) return result;
        for (var i = 0; i < market->Size; i++)
        {
            var it = market->GetInventorySlot(i);
            if (it == null || it->ItemId == 0) continue;
            result.Add(new LiveListing(
                i,
                it->ItemId,
                (it->Flags & InventoryItem.ItemFlags.HighQuality) != 0,
                (int)it->Quantity,
                (long)im->GetRetainerMarketPrice((short)i)));
        }
        return result;
    }

    private void BuildFetchRowsFromLive()
    {
        fetchRowsPending = false;
        var live = ReadLiveListings();
        var unique = new HashSet<(uint, bool)>();
        foreach (var l in live) unique.Add((l.ItemId, l.IsHQ));
        fetchRows = new FetchRowQueue(live.Count, unique.Count);
        timedOutMarketItems.Clear();
        visitSkippedPrices.Clear();
        fetchRetainerKey = ActiveRetainerKey();
        JobFetchStartUtc = DateTime.UtcNow;
        var work = runEta!.WorkFor(CurrentJob);
        TotalActions += live.Count - work.Rows;
        runEta.SetWork(CurrentJob, work with { Rows = live.Count, Searches = unique.Count }, runClock.Elapsed, discovered: true);
        log.Information($"[Restocker] fetch phase: {jobs[jobCursor].RetainerName} rows={live.Count} unique={unique.Count}");
    }

    /// <summary>All rows walked. Manual fetch: notify the UI. Full cycle: plan + enqueue reprices.</summary>
    private void OnFetchPhaseDone()
    {
        fetchRows = null;
        Plugin.Instance?.ClearMarketWatcherExpected();
        var job = jobs[jobCursor];
        if (!job.AutoPlan)
        {
            try { OnFetchMarketCompleted?.Invoke(); }
            catch (Exception ex) { log.Error(ex, "[Restocker] OnFetchMarketCompleted threw"); }
            try { OnFetchJobCompleted?.Invoke(ActiveRetainerKey()); }
            catch (Exception ex) { log.Error(ex, "[Restocker] OnFetchJobCompleted threw"); }
            return;
        }

        PlanVisitReprices(ReadLiveListings(), false);
    }

    internal event Action<string, uint>? LatePrefill;

    internal void OnEmptyResultReplaced(uint itemId, MarketScan scan)
    {
        if (!IsRunning || !CurrentJob.FetchPrices) return;
        var key = ActiveRetainerKey();
        if (string.IsNullOrEmpty(key) || key != fetchRetainerKey) return;
        var live = ReadLiveListings().FindAll(l => l.ItemId == itemId);
        timedOutMarketItems.Remove(itemId);
        RecordListingScans(key, live, scan, DateTime.UtcNow);
        if (fetchRows != null || fetchRowsPending) return;
        if (!CurrentJob.AutoPlan)
        {
            LatePrefill?.Invoke(key, itemId);
            return;
        }
        if (State is not (ExecutionState.PerformingAction or ExecutionState.ClosingSellList)
            || !AddonHelper.IsOpen("RetainerSellList")) return;
        // Match the original slot, quantity and price. Actions already sent to the game have
        // left the queue and must never be applied a second time.
        var unchanged = live.ToHashSet();
        var reconsider = new List<LiveListing>();
        foreach (var listing in live)
        {
            if (!visitSkippedPrices.Remove(listing, out var skipped)) continue;
            skippedSummaryRows.Remove(skipped);
            RepricesSkipped--;
            reconsider.Add(listing);
        }
        var removed = 0;
        var queued = currentJobActions.Count;
        for (var i = 0; i < queued; i++)
        {
            var action = currentJobActions.Dequeue();
            var original = new LiveListing(action.ListingIndex, action.ItemId, action.IsHQ, action.Quantity, action.OldPrice);
            if (action.Kind == PlannedActionKind.Reprice && unchanged.Contains(original))
            {
                removed++;
                reconsider.Add(original);
            }
            else currentJobActions.Enqueue(action);
        }
        if (reconsider.Count == 0) return;
        PlanVisitReprices(reconsider, true, removed);
        if (currentJobActions.Count > 0 && State == ExecutionState.ClosingSellList)
            State = ExecutionState.PerformingAction;
    }

    private void PlanVisitReprices(List<LiveListing> live, bool correction, int replacedActions = 0)
    {
        var job = CurrentJob;
        var key = ActiveRetainerKey();
        var since = JobFetchStartUtc;
        var allListings = correction ? ReadLiveListings() : live;
        var now = DateTime.UtcNow;
        long Floor(uint item, bool hq) => configuration.EffectiveFloorFor(item, hq, costLedger, key,
            allListings.Where(l => l.ItemId == item && l.IsHQ == hq).Sum(l => (long)l.Quantity)).Price;
        BoardObservation? observation = null;
        var plan = AutoRepricePlanner.Plan(
            key,
            job.RetainerName,
            live,
            (item, hq) =>
            {
                var scan = marketCache?.CachedScan(Plugin.Instance.MarketWatcher.HomeWorldId, item);
                observation = null;
                if (scan == null) return null;
                var usable = MarketFetchTimedOut(item)
                    ? scan.Value.UpdatedUtc <= now && now - scan.Value.UpdatedUtc < TimeSpan.FromHours(configuration.AutoRestockMaxScanAgeHours)
                    : scan.Value.UpdatedUtc >= since;
                observation = usable ? scan.Value.Scan.Observation : null;
                return usable ? scan.Value.Scan.Competitors(hq, configuration.MatchQuality.For(item, hq)) : null;
            },
            Floor,
            configuration.ToRepriceSettings(),
            now,
            configuration.IsHeld,
            (listing, decision, offers, dropped) =>
            {
                GuardedPrices.Remove((key, listing.Slot, listing.ItemId, listing.IsHQ));
                var matchQuality = configuration.MatchQuality.For(listing.ItemId, listing.IsHQ);
                Plugin.Instance?.ListingScans.RecordDecision(key, listing.Slot, listing.ItemId, listing.IsHQ,
                    DateTime.UtcNow, decision, matchQuality, dropped);
                var competitor = MarketOfferFormat.RepriceCompetitor(offers, matchQuality, decision.LowestCompetitor);
                var reason = RepriceRules.ReasonCode(decision.Reason);
                Plugin.Instance?.RecordQuote("reprice", listing.ItemId, listing.IsHQ, listing.Quantity, listing.UnitPrice,
                    Floor(listing.ItemId, listing.IsHQ), decision, key, listing.Slot);
                if (decision.Weak && !decision.Apply && !decision.MarkForReview)
                    ChatEvents.Add(new(ChatCategory.Prices, " · " + Strings.WeakEvidence, listing.ItemId, listing.IsHQ,
                        job.RetainerName, listing.UnitPrice, decision.NewPrice, Match: true, Floor: decision.ClampedFloor, Quantity: listing.Quantity));
                var details = $"{job.RetainerName} slot={listing.Slot} item={listing.ItemId} hq={listing.IsHQ} old={listing.UnitPrice:N0} {competitor} target={decision.NewPrice:N0}";
                if (decision.Reason is RepriceReason.MaxDrop or RepriceReason.MaxRaise or RepriceReason.Error)
                    log.Warning($"[Restocker] not applied ({reason}): {details}");
                else
                    log.Information($"[Restocker] reprice decision ({reason}): {details}");
            },
            baitMatches.IncludeBaitForPlan,
            MarketFetchTimedOut,
            PriceMatches.ForPlan, PriceMatches.ReviewedFloor,
            (item, hq, q) => Plugin.Instance.SalesFor(item, hq, q, now), () => observation,
            (item, hq, scan) => Plugin.Instance.PreviousCheaperSellers(item, hq, scan, now));

        if (correction)
        {
            var bait = LastBaitPricesFor(key);
            foreach (var listing in live) bait.Remove((listing.Slot, listing.ItemId, listing.IsHQ));
            foreach (var (slot, price) in plan.BaitPrices) bait[slot] = price;
        }
        else lastBaitPrices[key] = plan.BaitPrices;
        ListingsHeld += plan.HeldCount;

        foreach (var row in plan.NotApplied)
        {
            RepricesSkipped++;
            if (row.Reason != RepriceReason.Held)
                visitSkippedPrices[new LiveListing(row.Slot, row.ItemId, row.Hq, row.Qty, row.OldPrice)] = row;
            AppendHistory(row);
            if (row.Reason is RepriceReason.MaxDrop or RepriceReason.MaxRaise)
                ReportGuardedPrice(key, row);
            else if (row.Reason is RepriceReason.Held or RepriceReason.NoCompetitor or RepriceReason.NoData)
                skippedSummaryRows[row] = new(ChatCategory.Skipped, $"{row.OldPrice:N0} · {Strings.PriceDecisionLabel(new(row.NewPrice, false, row.Reason, row.LowestCompetitor))}",
                    row.ItemId, row.Hq, row.Retainer);
        }
        foreach (var b in plan.Baits)
        {
            if (reportedBaits.Add(BaitFinder.Key(b))) ReportBait(b);
        }
        foreach (var a in plan.Actions) currentJobActions.Enqueue(a);
        var work = runEta!.WorkFor(job);
        var reprices = correction ? work.Reprices + plan.Actions.Count - replacedActions : currentJobActions.Count(a => a.Kind == PlannedActionKind.Reprice);
        TotalActions += reprices - work.Reprices;
        runEta.SetWork(job, work with { Reprices = reprices }, runClock.Elapsed, discovered: true);
        if (!correction) runEta.LearnRepriceShare(live.Count(l => !configuration.IsHeld(l.ItemId, l.IsHQ)), plan.Actions.Count);
        log.Information($"[Restocker] full cycle plan: {job.RetainerName} listings={live.Count} reprice={plan.Actions.Count} not-applied={plan.NotApplied.Count}");
    }

    private void ReportGuardedPrice(string key, PriceHistoryRow row)
    {
        GuardedPrices[(key, row.Slot, row.ItemId, row.Hq)] = row.NewPrice;
        skippedSummaryRows[row] = GuardEvent(row.ItemId, row.Hq, row.Retainer, row.OldPrice, row.NewPrice, row.Reason, row.ClampedFloor, row.Qty, row.WeakEvidence);
    }

    internal void ReportBait(BaitNotice bait)
    {
        var name = Plugin.DataManager.GetExcelSheet<Lumina.Excel.Sheets.Item>().TryGetRow(bait.ItemId, out var row)
            ? row.Name.ExtractText() : $"#{bait.ItemId}";
        var msg = BaitFinder.Format(name, bait);
        log.Information($"[Restocker] {msg}");
        ChatEvents.Add(ChatSummary.Bait(bait));
        Plugin.Instance.Activity.Add("Bait", msg);
        RunHistory?.Add(new RunEntry(bait.Retainer, RunEntryKind.Bait, msg), logActivity: false);
    }

    private string ActiveRetainerKey()
    {
        var rm = RetainerManager.Instance();
        var active = rm != null ? rm->GetActiveRetainer() : null;
        if (active == null) return string.Empty;
        return RetainerSnapshot.MakeKey(Plugin.PlayerState.ContentId, active->RetainerId);
    }

    private void AppendHistory(PriceHistoryRow row)
    {
        if (row.Reason == RepriceReason.Error)
            skippedSummaryRows[row] = new(ChatCategory.Problems, row.ErrorDetail ?? Strings.RunRepriceError, row.ItemId, row.Hq, row.Retainer);
        RecordRunDecision(row);
        if (History is { } history && !history.Append(row))
            log.Warning($"[Restocker] could not append to {history.Path}: retainer={row.Retainer} slot={row.Slot} item={row.ItemId} hq={row.Hq}");
    }

    internal void RecordRunDecision(PriceHistoryRow row, bool prefill = false)
    {
        if (RunHistory is not { } history) return;
        history.Add(RunEntry.FromPriceHistory(row, AutoRestockItemName(row.ItemId, row.Hq), prefill));
    }

    private PriceHistoryRow WriteHistory(PlannedAction a, long newPrice, bool applied, RepriceReason reason, string? errorDetail = null)
    {
        var row = new PriceHistoryRow
        {
            UtcTime = DateTime.UtcNow,
            Retainer = jobs.Count > jobCursor ? jobs[jobCursor].RetainerName : string.Empty,
            Slot = a.ListingIndex,
            ItemId = a.ItemId,
            Hq = a.IsHQ,
            Qty = a.Quantity,
            OldPrice = a.OldPrice,
            LowestCompetitor = a.LowestCompetitor,
            NewPrice = newPrice,
            Applied = applied,
            WeakEvidence = a.WeakEvidence,
            Reason = reason,
            ClampedFloor = reason == RepriceReason.Held ? 0 : a.ClampedFloor,
            ErrorDetail = errorDetail,
            Undercutters = a.Undercutters,
        };
        var quote = a.Quote ?? new RepriceDecision(newPrice, applied, reason, a.LowestCompetitor)
            { MatchedPrice = a.MatchedPrice, Rule = a.MatchedPrice ? "reviewed_price" : "manual" };
        Plugin.Instance.RecordQuote("reprice_result", a.ItemId, a.IsHQ, a.Quantity, a.OldPrice,
            WriteFloor(a), quote, a.RetainerKey, a.ListingIndex, applied ? "confirmed" : RepriceRules.ReasonCode(reason));
        AppendHistory(row);
        return row;
    }

    private void TickPerformingAction()
    {
        if (pendingReprice is { } reprice)
        {
            TickPendingReprice(reprice);
            return;
        }

        // Read the live listings once at the start of the visit. Jobs that add listings
        // capture them again before closing the sell list.
        if (!jobObserved)
        {
            jobObserved = true;
            ObserveListingsNow();
        }

        // Fork: fetch phase runs before the job's actions.
        if (fetchRowsPending) BuildFetchRowsFromLive();
        if (fetchRows != null)
        {
            if (fetchRows.IsEmpty)
            {
                OnFetchPhaseDone();
            }
            else
            {
                // Expected item 0 = ignore every OfferingsReceived until the dialog tells us
                // which item this row really is.
                Plugin.Instance?.SetMarketWatcherExpected(0, false);
                runEta!.StartAction(runClock.Elapsed);
                ClickFetchListingSlot(fetchRows.CurrentRow);
                return;
            }
        }

        // Refresh モードまたは Apply モードでアクション完了 → SellList を閉じる
        if (currentJobActions.Count == 0)
        {
            Plugin.Instance?.ClearMarketWatcherExpected();
            State = ExecutionState.ClosingSellList;
            Throttle();
            return;
        }

        var action = currentJobActions.Peek();
        runEta!.StartAction(runClock.Elapsed);
        switch (action.Kind)
        {
            case PlannedActionKind.TopUp:
                StartTopUp(action);
                return;
            case PlannedActionKind.FetchMarketPrice:
                // Fork: fetch rows live in FetchRowQueue now; a queued FetchMarketPrice is a no-op.
                currentJobActions.Dequeue();
                CompletedActions++;
                return;
            case PlannedActionKind.Reprice:
                // InventoryManager.SetRetainerMarketPrice で直接価格を書き換え。
                // RetainerSell ダイアログを開かないので桁違いに速い。
                {
                    currentJobActions.Dequeue();
                    CompletedActions++;
                    if ((Mode == ExecutionMode.FullCycle || action.MatchedPrice) && configuration.IsHeld(action.ItemId, action.IsHQ))
                    {
                        ListingsHeld++;
                        RepricesSkipped++;
                        WriteHistory(action, action.OldPrice, false, RepriceReason.Held);
                        runEta.FinishReprice(CurrentJob, runClock.Elapsed, StepThrottle);
                        Throttle();
                        return;
                    }
                    if (!ValidWritePrice(action))
                    {
                        log.Warning($"[Restocker] reprice skipped: price {action.UnitPrice:N0} is below the floor or outside the market API range");
                        RepricesSkipped++;
                        WriteHistory(action, action.UnitPrice, false, RepriceReason.Error, Strings.RunRepricePriceRejected);
                        runEta.FinishReprice(CurrentJob, runClock.Elapsed, StepThrottle);
                        Throttle();
                        return;
                    }
                    var im = InventoryManager.Instance();
                    // Fork: the slot must still hold the item the plan was made for. A stale
                    // snapshot used to reprice whatever item had moved into that slot.
                    if (!TryReadRepriceSlot(im, action, out var livePrice)
                        || ((Mode == ExecutionMode.FullCycle || action.MatchedPrice) && livePrice != action.OldPrice))
                    {
                        log.Warning($"[Restocker] reprice skipped: could not verify {action.RetainerKey} slot={action.ListingIndex} item={action.ItemId} hq={action.IsHQ}");
                        RepricesSkipped++;
                        WriteHistory(action, action.UnitPrice, false, RepriceReason.Error, Strings.RunRepriceSlotChanged);
                        runEta.FinishReprice(CurrentJob, runClock.Elapsed, StepThrottle);
                        Throttle();
                        return;
                    }
                    if (action.OldPrice == 0) action.OldPrice = livePrice;

                    // Settings can change after planning, while other slots are being processed.
                    if (Mode == ExecutionMode.FullCycle && action.ClampedFloor > 0 && !action.Supported && !action.MatchedPrice
                        && RepriceRules.LimitExceeded(livePrice, action.UnitPrice, 0, configuration.MaxRaisePercent) == RepriceReason.MaxRaise)
                    {
                        RepricesSkipped++;
                        var row = WriteHistory(action, action.UnitPrice, false, RepriceReason.MaxRaise);
                        ReportGuardedPrice(action.RetainerKey, row);
                        runEta.FinishReprice(CurrentJob, runClock.Elapsed, StepThrottle);
                        Throttle();
                        return;
                    }

                    im->SetRetainerMarketPrice((short)action.ListingIndex, (uint)action.UnitPrice);
                    log.Information($"[Restocker] SetRetainerMarketPrice slot={action.ListingIndex} item={action.ItemId} hq={action.IsHQ} {action.OldPrice:N0} -> {action.UnitPrice:N0} ({RepriceRules.ReasonCode(action.Reason)})");
                    pendingReprice = action;
                    waitingSince = DateTime.UtcNow;
                    Throttle();
                    return;
                }
            case PlannedActionKind.NewListing:
                // 新規出品は MoveToRetainerMarket の **直接 API** で 1 ショットで処理する。
                // ContextMenu 経由は「マーケットに出品」エントリが現在の FFXIV 環境で
                // 出ない条件があり信頼できない (確認: 7.x で表示されないケースあり)。
                // 直接 API なら RetainerSellList が開いた状態 + リテイナー召喚中で
                // server 側でアイテム移動と出品が同時にコミットされる。
                {
                    var sellList = AddonHelper.GetVisible("RetainerSellList");
                    if (action.NeedsCrystalWithdrawal && !confirmedWithdrawals.Contains(action) && !action.CrystalFallback)
                    {
                        CompleteListing(RestockSkipReason.CrystalWithdrawalFailed);
                        return;
                    }
                    if (sellList == null || ((action.StockRestock || configuration.SlotPlans.Count > 0) && ActiveRetainerKey() != action.RetainerKey)
                        || unconfirmedTopUpItems.Contains((action.ItemId, action.IsHQ))
                        || (autoRestockPass && !CanAutoRestock(action)))
                    {
                        log.Warning("[Restocker] NewListing: sell list, target retainer, or auto-restock settings no longer permit listing");
                        CompleteListing(RestockSkipReason.Unavailable);
                        return;
                    }
                    if (action.StockRestock && (AddonHelper.IsOpen("RetainerSell") || AddonHelper.IsOpen("ItemSearchResult")
                        || AddonHelper.IsOpen("ContextMenu")))
                    {
                        CompleteListing(RestockSkipReason.Unavailable);
                        return;
                    }
                    if (AvailableBelowMinimum(action, configuration.MinimumFor(action.ItemId, action.IsHQ)) is int available)
                    {
                        availableBelowMinimum = available;
                        CompleteListing(RestockSkipReason.BelowMinimum);
                        return;
                    }
                    if (action.IsPartialCrystal && completedPartialCrystals.Contains((action.ItemId, action.IsHQ)))
                    {
                        CompleteListing(RestockSkipReason.Unavailable);
                        return;
                    }
                    if (action.ResolveRestockPrice && !TryPriceRestock(action)) return;
                    log.Information($"[Restocker] NewListing: item={action.ItemId} hq={action.IsHQ} qty={action.Quantity} price={action.UnitPrice} src={action.SourceKey}");

                    // saddle source は AwaitingSellList → PreStagingSaddle で
                    // 必要量を bag に運んでからこの phase に入っている前提なので、
                    // 個別 staging はもう不要。bag に該当アイテムが無ければ skip。
                    listingRetried = false;
                    if (!ExecuteDirectListing(action, out var dstSlot))
                    {
                        log.Warning($"[Restocker] NewListing skip (direct listing failed): item={action.ItemId} hq={action.IsHQ} noSlot={directListingNoSlot}");
                        CompleteListing(directListingNoSlot ? RestockSkipReason.NoSlot : RestockSkipReason.WriteFailed);
                        return;
                    }
                    // server 反映を確認するまで次に進まない (race condition で動作不良になるため)
                    listedRetainerKey = action.RetainerKey;
                    if (autoRetainerKey != null) pendingHandoffSnapshots.Add(action.RetainerKey);
                    pendingListingSlot = dstSlot;
                    pendingListingItemId = action.ItemId;
                    pendingListingIsHQ = action.IsHQ;
                    pendingListingQuantity = action.Quantity;
                    State = ExecutionState.AwaitingNewListing;
                    waitingSince = DateTime.UtcNow;
                    Throttle();
                    return;
                }
        }
        Stop($"unknown action kind {action.Kind}");
    }

    private bool TryReadRepriceSlot(InventoryManager* im, PlannedAction action, out long price)
    {
        price = 0;
        if (im == null || ActiveRetainerKey() != action.RetainerKey) return false;
        var market = im->GetInventoryContainer(InventoryType.RetainerMarket);
        if (market == null || !market->IsLoaded || action.ListingIndex < 0 || action.ListingIndex >= market->Size)
            return false;
        var slot = market->GetInventorySlot(action.ListingIndex);
        if (slot == null || slot->ItemId != action.ItemId) return false;
        var isHq = (slot->Flags & InventoryItem.ItemFlags.HighQuality) != 0;
        if (isHq != action.IsHQ || slot->Quantity != action.Quantity) return false;
        price = (long)im->GetRetainerMarketPrice((short)action.ListingIndex);
        return true;
    }

    private void TickPendingReprice(PlannedAction action)
    {
        var sameSlot = TryReadRepriceSlot(InventoryManager.Instance(), action, out var price);
        waitingSince ??= DateTime.UtcNow;
        var readback = RepriceReadbackCheck.Check(action.UnitPrice, sameSlot ? price : null, DateTime.UtcNow - waitingSince.Value, IsRunning);
        if (readback == RepriceReadback.Waiting) return;
        if (IsRunning) runEta!.FinishReprice(CurrentJob, runClock.Elapsed);
        pendingReprice = null;
        waitingSince = null;
        if (readback == RepriceReadback.Unconfirmed)
        {
            log.Warning($"[Restocker] reprice not confirmed for {action.RetainerKey} slot={action.ListingIndex} item={action.ItemId} hq={action.IsHQ}");
            RepricesSkipped++;
            WriteHistory(action, action.UnitPrice, false, RepriceReason.Error, Strings.RunRepriceUnconfirmed);
            return;
        }

        if (action.MatchedBait) baitMatches.Consume(action.ItemId, action.IsHQ, action.Quantity);
        else if (Mode == ExecutionMode.FullCycle) PriceMatches.Consume(action.ItemId, action.IsHQ, action.Quantity);
        var detail = action.WeakEvidence ? " · " + Strings.WeakEvidence : action.Reason == RepriceReason.RecentSales ? " · " + Strings.RecentSales
            : action.MatchedPrice ? " · matched" : action.BypassedMaxDrop ? " · matched bait" : "";
        ChatEvents.Add(new(ChatCategory.Prices, detail, action.ItemId, action.IsHQ, CurrentJob.RetainerName,
            action.OldPrice, price, Match: action.WeakEvidence, Floor: action.ClampedFloor, Quantity: action.Quantity));

        if (configuration.Snapshots.TryGetValue(action.RetainerKey, out var snapshot)
            && snapshot.TryUpdateListingPrice(action.ListingIndex, action.ItemId, action.IsHQ, price))
            configuration.Save();
        else
            Plugin.Instance?.RetainerWatcher.CaptureActiveRetainerSnapshot();

        RepricesApplied++;
        AppliedReprices.Add((jobs.Count > jobCursor ? jobs[jobCursor].RetainerName : "?",
            action.ItemId, action.IsHQ, action.OldPrice, price));
        WriteHistory(action, price, true, action.Reason);
        Plugin.Instance?.Tracker.Tracker.OnRepriceApplied(
            action.RetainerKey, action.ListingIndex, action.ItemId, action.IsHQ, price);
    }

    /// <summary>
    /// RetainerSell ダイアログの ItemName ノードのテキストから item id を逆引き。
    /// HQ アイコン付きなら HQ 判定、戻り値の itemId が 0 ならマッチ無し。
    /// 起動時に Lumina の Item シートを name → id でメモ化する。
    /// </summary>
    private static Dictionary<string, uint>? itemNameToIdCache;
    private static List<KeyValuePair<string, uint>>? itemNameByLengthDesc;

    private static (uint itemId, bool isHq) ResolveItemFromDialogName(string raw)
    {
        if (string.IsNullOrEmpty(raw)) return (0, false);
        var isHq = DialogItemName.IsHq(raw);
        var stripped = DialogItemName.Clean(raw);

        if (itemNameToIdCache == null)
        {
            itemNameToIdCache = new Dictionary<string, uint>();
            try
            {
                var sheet = Plugin.DataManager.GetExcelSheet<Lumina.Excel.Sheets.Item>();
                foreach (var row in sheet)
                {
                    var name = row.Name.ExtractText();
                    if (string.IsNullOrEmpty(name)) continue;
                    if (!itemNameToIdCache.ContainsKey(name)) itemNameToIdCache[name] = row.RowId;
                }
                itemNameByLengthDesc = itemNameToIdCache.OrderByDescending(p => p.Key.Length).ToList();
            }
            catch { }
        }
        return (DialogItemName.Match(stripped, itemNameToIdCache, itemNameByLengthDesc ?? new()), isHq);
    }

    /// <summary>
    /// Fork: decode the node as a SeString so macro payloads (colour / glow) disappear instead of
    /// leaking printable bytes like "H%I&...IH" into the name. Falls back to the raw text.
    /// </summary>
    private static string ReadNodeText(AtkTextNode* node)
    {
        if (node == null) return string.Empty;
        try
        {
            return Dalamud.Game.Text.SeStringHandling.SeString.Parse(node->NodeText.AsSpan()).TextValue;
        }
        catch
        {
            return node->NodeText.ToString() ?? string.Empty;
        }
    }

    private void ClickListingSlot(int slot)
    {
        var addon = AddonHelper.GetVisible("RetainerSellList");
        if (addon == null) { Stop("RetainerSellList not visible at click slot"); return; }
        // RetainerSellList の listing 行 click は 3 引数 (case, slot, 1)。
        // 第 3 引数のフラグが無いと addon 側で row click として解釈されず無視される。
        Callback.Fire(addon, true, 0, slot, 1);
        log.Information($"[Restocker] click listing slot {slot} on RetainerSellList");
    }

    private void TickAwaitingSellDialog()
    {
        var addon = AddonHelper.GetVisible("RetainerSell");
        if (addon == null) return;
        var sell = (AddonRetainerSell*)addon;

        var action = currentJobActions.Peek();
        // ECommons 流: AskingPrice 設定は Callback.Fire(addon, true, 2, value)
        Callback.Fire(addon, true, 2, (int)Math.Min(action.UnitPrice, int.MaxValue));
        if (action.Kind == PlannedActionKind.NewListing)
        {
            // Quantity は event 3 で設定
            Callback.Fire(addon, true, 3, action.Quantity);
        }
        log.Information($"[Restocker] RetainerSell set price={action.UnitPrice} qty={action.Quantity}");
        State = ExecutionState.ConfirmingSellDialog;
        Throttle();
    }

    private void TickAwaitingContextMenu()
    {
        if (!AddonHelper.IsOpen("ContextMenu"))
        {
            if (waitingSince == null) waitingSince = DateTime.UtcNow;
            else if (DateTime.UtcNow - waitingSince.Value > TimeSpan.FromSeconds(3))
            {
                // Fork: a retry that fails to reopen the menu still spends a retry for this row.
                if (fetchRows != null && fetchContextMenuRetry.RetryCount > 0)
                {
                    HandleMissingAdjustPriceEntry(fetchRows.CurrentRow, "menu did not open");
                    return;
                }

                // 1 件詰まっても残り全部を巻き込みたくないので、stop ではなく skip。
                log.Warning("[Restocker] ContextMenu did not open, skipping this action");
                fetchContextMenuRetry.Reset();
                SkipContextMenuAction();
            }
            return;
        }
        waitingSince = null;
        State = ExecutionState.ClickingPutUpForSale;
        Throttle();
    }

    private void TickClickingPutUpForSale()
    {
        if (waitingSince == null) waitingSince = DateTime.UtcNow;
        var nextKind = fetchRows != null
            ? PlannedActionKind.FetchMarketPrice
            : currentJobActions.Count > 0 ? currentJobActions.Peek().Kind : PlannedActionKind.NewListing;

        // FetchMarketPrice (= 既存出品の listing 行クリック後) は「価格を変更する」を選ぶ。
        // それ以外 (NewListing 系) は「マーケットに出品する」を選ぶ。
        Predicate<string> predicate = nextKind == PlannedActionKind.FetchMarketPrice
            ? AddonText.IsAdjustPriceEntry
            : AddonText.IsPutUpForSaleEntry;
        var label = nextKind == PlannedActionKind.FetchMarketPrice ? "adjust-price" : "put-up-for-sale";

        if (ContextMenuHelper.ClickEntry(predicate))
        {
            if (nextKind == PlannedActionKind.FetchMarketPrice) fetchContextMenuRetry.Reset();
            waitingSince = null;
            State = nextKind switch
            {
                PlannedActionKind.FetchMarketPrice => ExecutionState.FetchAwaitingSellDialog,
                _ => ExecutionState.AwaitingSellDialog,
            };
            Throttle();
            return;
        }
        if (DateTime.UtcNow - waitingSince!.Value > TimeSpan.FromSeconds(3))
        {
            var entries = string.Join(" | ", ContextMenuHelper.EnumerateEntries());
            if (nextKind == PlannedActionKind.FetchMarketPrice && fetchRows != null)
            {
                HandleMissingAdjustPriceEntry(fetchRows.CurrentRow, entries.Length == 0 ? "empty" : entries);
                return;
            }

            log.Warning($"[Restocker] {label} entry not found in ContextMenu. Entries: {entries}");
            ContextMenuHelper.Close();
            Stop($"{label} entry not found in ContextMenu (see /xllog)");
        }
    }

    // Fork: first clicks and retries use the same listing callback and throttle.
    private void ClickFetchListingSlot(int slot)
    {
        State = ExecutionState.AwaitingContextMenu;
        waitingSince = null;
        BeginSearchRow();
        ClickListingSlot(slot);
        Throttle();
    }

    private void BeginSearchRow()
    {
        searchResultWasClosed = !AddonHelper.IsOpen("ItemSearchResult");
        duplicateItem = 0;
        searchRowStartUtc = DateTime.UtcNow;
    }

    private void HandleMissingAdjustPriceEntry(int slot, string entries)
    {
        var decision = fetchContextMenuRetry.OnEntryMissing();
        if (decision == ContextMenuRetryDecision.Retry)
            log.Warning($"[Restocker] adjust-price entry not found (entries: {entries}), retry {fetchContextMenuRetry.RetryCount}/{ContextMenuRetryPolicy.MaxRetries} for slot {slot}");
        else
            log.Warning($"[Restocker] adjust-price entry not found (entries: {entries}), skipping slot {slot}");

        ContextMenuHelper.Close();
        waitingSince = null;
        State = ExecutionState.FetchAwaitingContextMenuClose;
        Throttle();
    }

    private void TickFetchAwaitingContextMenuClose()
    {
        if (AddonHelper.IsOpen("ContextMenu"))
        {
            ContextMenuHelper.Close();
            waitingSince ??= DateTime.UtcNow;
            if (DateTime.UtcNow - waitingSince.Value >= TimeSpan.FromSeconds(5))
            {
                fetchContextMenuRetry.Reset();
                SkipContextMenuAction();
                return;
            }
            Throttle();
            return;
        }

        // Fork: exhausting retries resets the row's retry count and leaves it queued until the menu closes.
        if (fetchContextMenuRetry.RetryCount > 0)
            ClickFetchListingSlot(fetchRows!.CurrentRow);
        else
            SkipContextMenuAction();
    }

    private void SkipContextMenuAction()
    {
        if (fetchRows != null)
        {
            fetchRows.SkipCurrentRow();
            FinishEtaRow(StepThrottle);
        }
        else if (currentJobActions.Count > 0) currentJobActions.Dequeue();
        CompletedActions++;
        Plugin.Instance?.ClearMarketWatcherExpected();
        waitingSince = null;
        State = ExecutionState.PerformingAction;
        Throttle();
    }

    /// <summary>
    /// MoveToRetainerMarket で 1 件出品する。
    /// SourceKey は「ヒント」として候補 container 順序に使うだけで、
    /// 結局は実機の InventoryManager 全体から item を見つけたら即発火する。
    /// (UI のセクション操作ミスや snapshot stale を吸収するため。)
    /// </summary>
    private bool directListingNoSlot;

    private bool ExecuteDirectListing(PlannedAction action, out int dstSlotOut)
    {
        dstSlotOut = -1;
        directListingNoSlot = false;
        var im = FFXIVClientStructs.FFXIV.Client.Game.InventoryManager.Instance();
        if (im == null) return false;

        if (action.Quantity <= 0 || action.Quantity > InventoryEntry.ListingLimit(action.ItemId, int.MaxValue))
        {
            log.Warning($"[Restocker] ExecuteDirectListing: quantity={action.Quantity} invalid, skipping");
            return false;
        }
        if (!ValidWritePrice(action))
        {
            log.Warning($"[Restocker] ExecuteDirectListing: unitPrice={action.UnitPrice} below the floor or outside the market API range, skipping");
            return false;
        }

        // 出品先の RetainerMarket で空きスロットを探す。
        // usedMarketSlots に入っているスロットは「ついさっき使った」のでサーバ反映前
        // でもターゲットしないことで swap 動作を防ぐ。
        var market = im->GetInventoryContainer(InventoryType.RetainerMarket);
        if (market == null || (action.StockRestock && !market->IsLoaded)) return false;
        if (action.FullPlannedLot && !configuration.SlotPlans.Rows(action.RetainerKey)
                .Any(row => row.Matches(action.ItemId, action.IsHQ) && row.PerListing == action.PlannedLotSize && action.Quantity <= row.PerListing))
            return false;
        if (action.OverflowListing && (configuration.IsHeld(action.ItemId, action.IsHQ)
            || configuration.LowStock.Find(e => e.ItemId == action.ItemId && e.IsHq == action.IsHQ) is { Enabled: false }
            || !configuration.OverflowRows(Plugin.PlayerState.ContentId).Any(r => r.Matches(action.ItemId, action.IsHQ)
                && r.PerListing == action.PlannedLotSize))) return false;
        var dstSlot = -1;
        if (configuration.SlotPlans.ContainsKey(action.RetainerKey))
        {
            if (!market->IsLoaded || market->Size < Planner.MaxListingSlots) return false;
            var live = new List<ListingEntry>();
            for (var i = 0; i < Planner.MaxListingSlots; i++)
            {
                var slot = market->GetInventorySlot(i);
                if (slot == null) return false;
                if (slot->ItemId != 0 || usedMarketSlots.Contains(i) && !(listingRetried && i == pendingListingSlot))
                    live.Add(new() { ListingIndex = i, ItemId = slot->ItemId,
                        IsHQ = (slot->Flags & InventoryItem.ItemFlags.HighQuality) != 0 });
            }
            dstSlot = new SlotLayout(configuration.SlotPlans.Rows(action.RetainerKey), live).Destination(action.ItemId, action.IsHQ, action.OverflowListing);
            if (dstSlot < 0)
            {
                // The planned slot is still taken, e.g. the lot did not really sell. Nothing to submit.
                directListingNoSlot = true;
                return false;
            }
        }
        else
        {
            for (var i = 0; i < Math.Min(market->Size, Planner.MaxListingSlots); i++)
            {
                if (usedMarketSlots.Contains(i)) continue;
                var s = market->GetInventorySlot(i);
                if (s != null && s->ItemId == 0) { dstSlot = i; break; }
            }
        }
        // The previous destination may be the only free slot. Re-read it before reusing it.
        if (dstSlot < 0 && listingRetried && pendingListingSlot >= 0 && pendingListingSlot < market->Size)
        {
            var previous = market->GetInventorySlot(pendingListingSlot);
            if (previous != null && previous->ItemId == 0) dstSlot = pendingListingSlot;
        }
        if (dstSlot < 0) { log.Warning("[Restocker] no free RetainerMarket slot"); return false; }

        var candidates = ListingSourceContainers(action);
        var allowance = LiveCharacterAllowance(im, action);
        foreach (var t in candidates)
        {
            var characterSource = CharBagContainers.Contains(t) || t == InventoryType.Crystals;
            var quantity = characterSource ? Math.Min(action.Quantity, allowance) : action.Quantity;
            if (quantity < (action.EnforceMinimum ? Math.Max(1, configuration.MinimumFor(action.ItemId, action.IsHQ)) : 1)
                || ((listingRetried || action.FullPlannedLot || action.StockRestock && InventoryEntry.IsCrystal(action.ItemId)
                    || configuration.MinimumFor(action.ItemId, action.IsHQ) > 0) && quantity != action.Quantity)) continue;
            var c = im->GetInventoryContainer(t);
            if (c == null || !c->IsLoaded) continue;
            for (var i = 0; i < c->Size; i++)
            {
                var item = c->GetInventorySlot(i);
                if (item == null || item->ItemId != action.ItemId || item->Quantity < quantity
                    || ((item->Flags & InventoryItem.ItemFlags.HighQuality) != 0) != action.IsHQ) continue;


                var srcQtyBefore = item->Quantity;
                if (listingRetried && (pendingSourceContainer != t || pendingSourceSlot != i
                    || pendingSourceQuantity != srcQtyBefore)) continue;
                if (action.Quantity != quantity && action.ResolveRestockPrice)
                {
                    var live = restockScans.GetValueOrDefault((action.ItemId, action.IsHQ, action.Quantity));
                    action.Quantity = quantity;
                    var resized = ResolveRestockPrice(action, live);
                    action.RestockPrice = resized;
                    action.UnitPrice = resized.UnitPrice;
                    if (!ValidWritePrice(action)) return false;
                }
                action.Quantity = quantity;
                var price = (uint)action.UnitPrice;
                pendingSourceContainer = t;
                pendingSourceSlot = i;
                pendingSourceQuantity = srcQtyBefore;
                im->MoveToRetainerMarket(
                    t, (ushort)i,
                    InventoryType.RetainerMarket, (ushort)dstSlot,
                    (uint)action.Quantity,
                    price);
                usedMarketSlots.Add(dstSlot);
                dstSlotOut = dstSlot;
                // 直後に client 側の市場 slot を確認: ここで反映されないなら API が no-op
                var srcAfter = c->GetInventorySlot(i);
                sourceStayedUnchanged = IsListingSource(srcAfter, action) && srcAfter->Quantity == srcQtyBefore;
                var marketAfter = market->GetInventorySlot(dstSlot);
                log.Information(
                    $"[Restocker] listed src={t}#{i}(qty before={srcQtyBefore} after={(srcAfter != null ? srcAfter->Quantity : -1)}) -> market#{dstSlot} (item={(marketAfter != null ? marketAfter->ItemId : 0)} qty={(marketAfter != null ? marketAfter->Quantity : -1)}) requested qty={action.Quantity} price={price}");
                return true;
            }
        }

        // 失敗時は、各 container に該当 item があれば（qty 不足でも）情報を残す
        log.Warning($"[Restocker] no source slot with itemId={action.ItemId} hq={action.IsHQ} qty>={action.Quantity} (src hint={action.SourceKey}, searched={string.Join(",", candidates)})");
        foreach (var t in candidates)
        {
            var c = im->GetInventoryContainer(t);
            if (c == null || !c->IsLoaded) continue;
            for (var i = 0; i < c->Size; i++)
            {
                var it = c->GetInventorySlot(i);
                if (it == null || it->ItemId == 0) continue;
                if (it->ItemId == action.ItemId)
                {
                    var hq = (it->Flags & FFXIVClientStructs.FFXIV.Client.Game.InventoryItem.ItemFlags.HighQuality) != 0;
                    log.Information($"  found {t}#{i} item={it->ItemId} hq={hq} qty={it->Quantity} (need hq={action.IsHQ} qty>={action.Quantity})");
                }
            }
        }
        return false;
    }

    /// <summary>
    /// 検索順序: source ヒントに沿って優先するが、見つからなければ反対側も walk する。
    /// .saddle の場合は char bag (staging 後) のみ。
    /// </summary>
    private static InventoryType[] ResolveSearchOrder(string sourceKey)
    {
        if (sourceKey.EndsWith(".saddle"))
        {
            // 直接サドルから動かないので staging 後の char bag のみ見る
            return CharBagContainers;
        }
        if (sourceKey.StartsWith("char."))
        {
            // ヒントは char bag、ただし retainer bag にあれば fallback で使う
            return CombineUnique(CharBagContainers, RetainerInventoryContainersStatic);
        }
        // retainer 由来 → retainer bag を優先、見つからなければ char bag も
        return CombineUnique(RetainerInventoryContainersStatic, CharBagContainers);
    }

    private static InventoryType[] CombineUnique(InventoryType[] a, InventoryType[] b)
    {
        var seen = new HashSet<InventoryType>();
        var list = new List<InventoryType>(a.Length + b.Length);
        foreach (var x in a) if (seen.Add(x)) list.Add(x);
        foreach (var x in b) if (seen.Add(x)) list.Add(x);
        return list.ToArray();
    }

    private static InventoryType[] RetainerInventoryContainersStatic => RetainerWatcher.RetainerPages;

    private static InventoryType[] SourceContainersFor(string sourceKey)
        => sourceKey.StartsWith("char.") ? CharBagContainers : RetainerInventoryContainersStatic;

    private static readonly InventoryType[] SaddleContainers =
    {
        InventoryType.SaddleBag1, InventoryType.SaddleBag2,
        InventoryType.PremiumSaddleBag1, InventoryType.PremiumSaddleBag2,
    };

    private static InventoryType[] CharBagContainers => RetainerWatcher.CharacterPages;

    /// <summary>キャラバッグに該当アイテムが minQuantity 以上入った slot があるか。</summary>
    private bool HasItemInCharBag(uint itemId, bool isHQ, int minQuantity)
    {
        var im = InventoryManager.Instance();
        if (im == null) return false;
        foreach (var t in CharBagContainers)
        {
            var c = im->GetInventoryContainer(t);
            if (c == null) continue;
            for (var i = 0; i < c->Size; i++)
            {
                var item = c->GetInventorySlot(i);
                if (item == null || item->ItemId != itemId) continue;
                var hq = (item->Flags & InventoryItem.ItemFlags.HighQuality) != 0;
                if (hq != isHQ) continue;
                if (item->Quantity >= minQuantity) return true;
            }
        }
        return false;
    }

    /// <summary>
    /// サドル → キャラバッグへ **1 action ぶんだけ** スレッディングする。
    /// 連続発射するとサーバ反映が間に合わず IsLoaded フリッピングして
    /// 同じ saddle slot を再ターゲットしてしまうため、per-action にする。
    /// 1 saddle slot を 1 char bag 空きスロットへ MoveItemSlot するだけ。
    /// </summary>
    private bool TryStageSaddleToCharBag(PlannedAction action)
    {
        var im = InventoryManager.Instance();
        if (im == null) return false;

        // 1) 該当アイテムを持つ saddle slot を 1 つ探す (qty>0、HQ 一致)
        var saddleType = (InventoryType)0;
        var saddleSlot = -1;
        var saddleQty = 0;
        foreach (var t in SaddleContainers)
        {
            var c = im->GetInventoryContainer(t);
            if (c == null) continue;
            for (var i = 0; i < c->Size; i++)
            {
                var item = c->GetInventorySlot(i);
                if (item == null || item->ItemId != action.ItemId) continue;
                var hq = (item->Flags & InventoryItem.ItemFlags.HighQuality) != 0;
                if (hq != action.IsHQ) continue;
                if (item->Quantity == 0) continue;
                saddleType = t;
                saddleSlot = i;
                saddleQty = (int)item->Quantity;
                break;
            }
            if (saddleSlot >= 0) break;
        }
        if (saddleSlot < 0)
        {
            log.Warning($"[Restocker] saddle stage: no saddle slot has item={action.ItemId} hq={action.IsHQ}");
            return false;
        }

        // 2) 空きキャラバッグスロットを探す
        var bagType = (InventoryType)0;
        var bagSlot = -1;
        foreach (var bt in CharBagContainers)
        {
            var bc = im->GetInventoryContainer(bt);
            if (bc == null) continue;
            for (var bi = 0; bi < bc->Size; bi++)
            {
                var bit = bc->GetInventorySlot(bi);
                if (bit != null && bit->ItemId == 0)
                {
                    bagType = bt;
                    bagSlot = bi;
                    break;
                }
            }
            if (bagSlot >= 0) break;
        }
        if (bagSlot < 0)
        {
            log.Warning("[Restocker] saddle stage: no free char bag slot");
            return false;
        }

        // 3) 1 saddle slot 丸ごと → char bag 空きスロットへ
        var ret = im->MoveItemSlot(saddleType, (ushort)saddleSlot,
            bagType, (ushort)bagSlot, true);
        log.Information($"[Restocker] stage saddle {saddleType}#{saddleSlot}({saddleQty}) → char {bagType}#{bagSlot} ret={ret}");
        waitingSince = null;
        return true;
    }

    // ---------------- FetchMarketPrice flow ----------------

    private void TickFetchAwaitingSellDialog()
    {
        if (fetchRows == null || fetchRows.IsEmpty) { State = ExecutionState.PerformingAction; return; }
        var row = fetchRows.CurrentRow;

        var addon = AddonHelper.GetVisible("RetainerSell");
        if (addon == null)
        {
            if (waitingSince == null)
            {
                waitingSince = DateTime.UtcNow;
                fetchSlotClickRetried = false;
            }
            var elapsed = DateTime.UtcNow - waitingSince.Value;
            // 2.5s 経って開いていなければ 1 回だけ click 再送
            if (!fetchSlotClickRetried && elapsed > TimeSpan.FromSeconds(2.5))
            {
                log.Warning($"[Restocker] RetainerSell did not open within 2.5s; retrying click on row {row}");
                ClickListingSlot(row);
                fetchSlotClickRetried = true;
            }
            if (elapsed > TimeSpan.FromSeconds(6))
            {
                log.Warning($"[Restocker] RetainerSell never opened for row {row}, skipping. (RetainerSellList open={AddonHelper.IsOpen("RetainerSellList")})");
                fetchRows.SkipCurrentRow();
                FinishEtaRow(StepThrottle);
                CompletedActions++;
                waitingSince = null;
                fetchSlotClickRetried = false;
                State = ExecutionState.PerformingAction;
                Throttle();
            }
            return;
        }
        waitingSince = null;
        fetchSlotClickRetried = false;

        // dialog のアイテム名から item id を逆引き。snapshot の slot index は画面 row と
        // 一致しないため、行を click した結果開いた dialog の表示アイテムを真として扱う。
        var sell = (AddonRetainerSell*)addon;
        var dialogName = ReadNodeText(sell->ItemName);
        var (resolvedItemId, resolvedIsHq) = ResolveItemFromDialogName(dialogName);

        // Fork (yagi2/Restocker#1): skip paths only close the dialog. The single row advance
        // happens in TickFetchAwaitingSellListAfter via FetchRowQueue.CompleteCurrentRow.
        var decision = fetchRows.OnDialogResolved(resolvedItemId, resolvedIsHq);
        if (decision != FetchRowDecision.Fetch)
        {
            if (decision == FetchRowDecision.SkipUnresolved)
                log.Warning($"[Restocker] could not resolve item id from dialog name '{dialogName}' (row {row}); skipping");
            else
            {
                duplicateItem = resolvedItemId;
                duplicateSkipped = DateTime.UtcNow;
                duplicateWindowSeen = AddonHelper.IsOpen("ItemSearchResult") ? duplicateSkipped : default;
                log.Information($"[Restocker] skip duplicate fetch for item={resolvedItemId} hq={resolvedIsHq} (row {row})");
            }
            Callback.Fire(addon, true, -1);
            Plugin.Instance?.ClearMarketWatcherExpected();
            Plugin.Instance?.SetMarketWatcherExpected(0, false);
            State = ExecutionState.FetchAwaitingSellListAfter;
            Throttle();
            return;
        }

        StartMarketComparison(addon, resolvedItemId, resolvedIsHq);
    }

    private void StartMarketComparison(AtkUnitBase* addon, uint itemId, bool isHq)
    {
        fetchItemId = itemId;
        fetchIsHq = isHq;
        comparisonRetries = 0;
        uncertainAttemptStart = null;
        comparisonStarted = comparisonWaitStart = fetchClickedAtUtc = DateTime.UtcNow;
        // Accept this item's offers from now on: another plugin may start the search as soon as the dialog opens.
        Plugin.Instance?.SetMarketWatcherExpected(itemId, isHq);
        if (!restockComparing) runEta!.StartSearch(runClock.Elapsed);
        State = ExecutionState.FetchAwaitingComparison;
        TickAwaitingComparison(addon);
    }

    private void TickAwaitingComparison() => TickAwaitingComparison(AddonHelper.GetVisible("RetainerSell"));

    private void TickAwaitingComparison(AtkUnitBase* addon)
    {
        if (comparisonRetries > 0 && marketCache?.GetScan(fetchItemId) is { } late && late.UpdatedUtc >= comparisonStarted)
        {
            FinishMarketAttempt(late);
            return;
        }
        if (DateTime.UtcNow - comparisonWaitStart >= TimeSpan.FromSeconds(4))
        {
            FinishMarketAttempt(null);
            return;
        }
        if (addon != null && comparisonRetries == 0 && AddonHelper.IsOpen("ItemSearchResult"))
        {
            // Another plugin (Marketbuddy: auto-open Compare prices) started this row's search.
            // The previous row's window was closed before this dialog opened, so use it instead of clicking.
            searchWindowStart = searchRowStartUtc;
            log.Information($"[Restocker] using the search already open for item={fetchItemId} hq={fetchIsHq}");
            State = ExecutionState.FetchAwaitingMarketData;
            waitingSince = DateTime.UtcNow;
            return;
        }
        if (addon != null && !AddonHelper.IsOpen("ItemSearchResult")
            && ResolveItemFromDialogName(ReadNodeText(((AddonRetainerSell*)addon)->ItemName)) == (fetchItemId, fetchIsHq))
        {
            TryClickComparison(addon);
            return;
        }
    }

    private void TryClickComparison(AtkUnitBase* addon)
    {
        var now = DateTime.UtcNow;
        var lastPage = Plugin.Instance.MarketWatcher.Stream.Latest;
        if (MarketResultReadback.WaitBeforeClick(now - lastPage, now - (uncertainAttemptStart ?? comparisonWaitStart), comparisonRetries > 0)) return;
        searchWindowStart = fetchClickedAtUtc = now;
        searchResultWasClosed = true;

        Callback.Fire(addon, true, 4);
        log.Information($"[Restocker] clicked ComparePrices for item={fetchItemId} hq={fetchIsHq}");
        State = ExecutionState.FetchAwaitingMarketData;
        waitingSince = fetchClickedAtUtc;
        Throttle();
    }

    private void TickFetchAwaitingMarketData()
    {
        // Keep matching offerings received while the comparison window is closed for a retry.
        var scan = marketCache?.GetScan(fetchItemId);
        var ready = scan?.UpdatedUtc >= comparisonStarted;
        var elapsed = DateTime.UtcNow - fetchClickedAtUtc;
        var sr = AddonHelper.GetVisible("ItemSearchResult");
        if (sr == null) searchResultWasClosed = true;
        var result = (AddonItemSearchResult*)sr;
        var watcher = Plugin.Instance.MarketWatcher;
        var throttle = result != null && result->IsReady
            && (HasMarketMessage(result, AddonText.MarketSearchRetry) || HasMarketMessage(result, AddonText.MarketSearchRetryAlt));
        var overlap = watcher.Stream.Overlaps(fetchItemId, searchWindowStart);
        var evidence = EmptyBoardEvidence.None;
        if (!ready && !overlap && !throttle && searchResultWasClosed
            && TryReadMarketResult(result, elapsed, out evidence))
        {
            scan = marketCache?.GetScan(fetchItemId);
            ready = scan?.UpdatedUtc >= comparisonStarted;
        }
        var previous = uncertainAttemptStart.HasValue && !watcher.Stream.Overlaps(fetchItemId, uncertainAttemptStart.Value);
        var attempt = MarketResultReadback.Decide(comparisonRetries, elapsed, ready, throttle || overlap, evidence, previous);
        if (attempt == MarketAttemptDecision.Wait) return;
        if (attempt == MarketAttemptDecision.Empty)
        {
            var evidenceStart = evidence == EmptyBoardEvidence.Uncertain ? uncertainAttemptStart.GetValueOrDefault(searchWindowStart) : searchWindowStart;
            if (watcher.RecordEmptySearch(fetchItemId, evidenceStart, comparisonStarted))
            {
                LogMarketResult(result, "confirmed empty");
                FinishMarketAttempt(marketCache?.GetScan(fetchItemId));
                return;
            }
            if (elapsed < TimeSpan.FromSeconds(4)) return;
        }
        if (attempt == MarketAttemptDecision.Retry)
        {
            uncertainAttemptStart = evidence == EmptyBoardEvidence.Uncertain ? searchWindowStart : null;
            comparisonRetries++;
            log.Information($"[Restocker] retry {comparisonRetries}/2 for ComparePrices item={fetchItemId} hq={fetchIsHq} (emptyEvidence={evidence}, overlap={overlap})");
            if (sr != null) Callback.Fire(sr, true, -1);
            comparisonWaitStart = DateTime.UtcNow;
            State = ExecutionState.FetchAwaitingComparison;
            return;
        }
        FinishMarketAttempt(ready ? scan : null);
    }

    private void FinishMarketAttempt((MarketScan Scan, DateTime UpdatedUtc)? scan)
    {
        var sr = AddonHelper.GetVisible("ItemSearchResult");
        if (scan == null) LogMarketResult((AddonItemSearchResult*)sr, "no data");
        if (restockComparing)
        {
            FinishRestockComparison(scan?.Scan);
            return;
        }
        runEta!.FinishSearch(runClock.Elapsed);

        if (scan == null)
        {
            timedOutMarketItems.Add(fetchItemId);
            log.Warning($"[Restocker] market fetch ended without data for item={fetchItemId} hq={fetchIsHq} (ItemSearchResult open={sr != null}); keeping price");
        }
        else if (scan is { } fresh)
        {
            timedOutMarketItems.Remove(fetchItemId);
            RecordListingScans(ActiveRetainerKey(), ReadLiveListings().Where(l => l.ItemId == fetchItemId), fresh.Scan, fresh.UpdatedUtc);
            log.Information($"[Restocker] market data ready for item={fetchItemId} hq={fetchIsHq}, competitors={fresh.Scan.Competitors(fetchIsHq, true).Count}, lowest={marketCache!.GetLowest(fetchItemId, fetchIsHq, true)}");
        }

        // 1 件分の fetch 完了。expected は 0 (= 全部無視) に戻して次の listing に進む。
        Plugin.Instance?.SetMarketWatcherExpected(0, false);

        // ItemSearchResult を閉じる → RetainerSell に戻る
        if (sr != null) Callback.Fire(sr, true, -1);
        // RetainerSell も Cancel で閉じる (価格変更は別フェーズで SetRetainerMarketPrice 直で行うので)
        var sell = AddonHelper.GetVisible("RetainerSell");
        if (sell != null) Callback.Fire(sell, true, -1);

        State = ExecutionState.FetchAwaitingSellListAfter;
        waitingSince = null;
        Throttle();
    }

    private void RecordListingScans(string key, IEnumerable<LiveListing> listings, MarketScan scan, DateTime updated)
    {
        foreach (var listing in listings)
        {
            var offers = scan.Competitors(listing.IsHQ, configuration.MatchQuality.For(listing.ItemId, listing.IsHQ));
            Plugin.Instance.ListingScans.Record(key, listing.Slot, listing.ItemId, listing.IsHQ,
                new ListingMarketScan(updated, listing.UnitPrice, offers));
        }
    }

    private void TickFetchAwaitingSellListAfter()
    {
        // server が前リクエストの後続バッチを遅延配送してきて ItemSearchResult が
        // 再 open するケースが起きる。ただ visible 待ちにすると永久に止まるので、
        // 見えてたら Cancel を再送し、5 秒経っても閉じなければ強制続行する。
        var sr = AddonHelper.GetVisible("ItemSearchResult");
        var sell = AddonHelper.GetVisible("RetainerSell");
        var skippedDuplicate = duplicateItem != 0;
        if (skippedDuplicate)
        {
            var now = DateTime.UtcNow;
            if (sr != null && duplicateWindowSeen == default) duplicateWindowSeen = now;
            var page = Plugin.Instance.MarketWatcher.Stream.LastPageFor(duplicateItem);
            var lastActivity = page > duplicateWindowSeen ? page : duplicateWindowSeen;
            // Observe through the usual row cooldown to catch a delayed first page.
            if (MarketResultReadback.WaitForDuplicate(now - duplicateSkipped, now - lastActivity, FetchRowCooldown)) return;
        }
        var contextOpen = restockComparing && AddonHelper.IsOpen("ContextMenu");
        if (sr != null || sell != null || contextOpen)
        {
            if (waitingSince == null) waitingSince = DateTime.UtcNow;
            var elapsed = DateTime.UtcNow - waitingSince.Value;
            if (elapsed > TimeSpan.FromSeconds(5))
            {
                log.Warning($"[Restocker] post-fetch dialogs still open after 5s (ItemSearchResult={sr != null}, RetainerSell={sell != null}); forcing continue");
                if (restockComparing)
                {
                    restockComparing = false;
                    CompleteListing(RestockSkipReason.Unavailable);
                    Wait(FetchRowCooldown);
                    return;
                }
                // fall through and advance the queue
            }
            else
            {
                if (contextOpen) ContextMenuHelper.Close();
                if (sr != null) Callback.Fire(sr, true, -1);
                if (sell != null) Callback.Fire(sell, true, -1);
                return;
            }
        }

        if (!AddonHelper.IsOpen("RetainerSellList")) { AwaitRetainerMenu("RetainerSellList"); return; }

        waitingSince = null;
        restockComparing = false;
        if (fetchRows != null)
        {
            // The ONLY row advance for a row whose dialog opened (fetch, duplicate or unresolved).
            var drained = fetchRows.CompleteCurrentRow();
            CompletedActions += 1 + drained;
            FinishEtaRow(FetchRowCooldown);
            if (drained > 0)
                log.Information($"[Restocker] all unique items fetched; draining {drained} duplicate row(s)");
        }

        State = ExecutionState.PerformingAction;
        // 次の listing click までの cooldown。server 側の前リクエストの応答遅延が
        // 次の検索結果に紛れ込むのを抑えるため。
        if (skippedDuplicate)
        {
            if (duplicateWindowSeen != default || Plugin.Instance.MarketWatcher.Stream.LastPageFor(duplicateItem) >= searchRowStartUtc)
                log.Information($"[Restocker] finished waiting for duplicate auto-search item={duplicateItem} after {(DateTime.UtcNow - duplicateSkipped).TotalMilliseconds:F0} ms");
            duplicateItem = 0;
        }
        else Wait(FetchRowCooldown);
    }

    private void FinishEtaRow(TimeSpan cooldown)
        => runEta!.FinishRow(CurrentJob, fetchRows!.Remaining, fetchRows.RemainingSearches, runClock.Elapsed, cooldown);

    private void TickAwaitingNewListing()
    {
        var im = InventoryManager.Instance();
        var market = im != null ? im->GetInventoryContainer(InventoryType.RetainerMarket) : null;

        var listing = currentJobActions.Peek();
        var source = im != null ? im->GetInventoryContainer(pendingSourceContainer) : null;
        var sourceSlot = source != null && source->IsLoaded && pendingSourceSlot < source->Size
            ? source->GetInventorySlot(pendingSourceSlot) : null;
        var protectingReserve = configuration.KeepFor(listing.ItemId, listing.IsHQ) > 0
            && (CharBagContainers.Contains(pendingSourceContainer) || pendingSourceContainer == InventoryType.Crystals);
        var remainingInSlot = sourceSlot == null ? -1 : sourceSlot->ItemId == 0 ? 0
            : MatchesTopUpItem(sourceSlot, listing) ? sourceSlot->Quantity : -1;

        // 直前に出品した market slot に該当アイテムが入って qty が一致したら confirm
        var slot = market != null && market->IsLoaded && pendingListingSlot >= 0 && pendingListingSlot < market->Size
            ? market->GetInventorySlot(pendingListingSlot)
            : null;
        if (slot != null && slot->ItemId == pendingListingItemId && slot->Quantity == pendingListingQuantity
            && (!protectingReserve || remainingInSlot == pendingSourceQuantity - pendingListingQuantity))
        {
            var hq = (slot->Flags & InventoryItem.ItemFlags.HighQuality) != 0;
            var action = currentJobActions.Peek();
            if (hq == pendingListingIsHQ && (!action.StockRestock || (ActiveRetainerKey() == action.RetainerKey
                && im->GetRetainerMarketPrice((short)pendingListingSlot) == (ulong)action.UnitPrice)))
            {
                listedRetainerKey = action.RetainerKey;
                CompleteListing();
                return;
            }
        }

        int? observed = IsListingSource(sourceSlot, listing) ? sourceSlot->Quantity : null;
        sourceStayedUnchanged &= observed == pendingSourceQuantity;
        if (waitingSince == null) waitingSince = DateTime.UtcNow;
        if (!IsRunning || DateTime.UtcNow - waitingSince.Value > TimeSpan.FromSeconds(8))
        {
            if (ListingRetry.CanRetry(IsRunning, listingRetried, pendingSourceQuantity,
                    sourceStayedUnchanged ? observed : null)
                && slot != null && slot->ItemId != listing.ItemId && ActiveRetainerKey() == listing.RetainerKey
                && AddonHelper.IsOpen("RetainerSellList") && !AddonHelper.IsOpen("RetainerSell")
                && !AddonHelper.IsOpen("ItemSearchResult") && !AddonHelper.IsOpen("ContextMenu")
                && (!autoRestockPass || CanAutoRestock(listing))
                && Plugin.Instance.RetainerWatcher.CaptureActiveRetainerSnapshot()?.Key == listing.RetainerKey)
            {
                listingRetried = true;
                if (ExecuteDirectListing(listing, out var freshSlot))
                {
                    log.Information($"[Restocker] new listing retry: unchanged {pendingSourceContainer}#{pendingSourceSlot}, market#{pendingListingSlot} -> market#{freshSlot}");
                    pendingListingSlot = freshSlot;
                    waitingSince = DateTime.UtcNow;
                    Throttle();
                    return;
                }
            }
            log.Warning($"[Restocker] new listing not confirmed in market#{pendingListingSlot} for item={pendingListingItemId} hq={pendingListingIsHQ} qty={pendingListingQuantity} (server lag or rejected). Skipping.");
            // A late server write could still arrive after the closing snapshot.
            if (protectingReserve) unconfirmedTopUpItems.Add((listing.ItemId, listing.IsHQ));
            if (autoRetainerKey != null) unconfirmedHandoffListing = true;
            CompleteListing(IsRunning ? RestockSkipReason.TimedOut : RestockSkipReason.Unconfirmed);
        }
    }

    private void TickAwaitingSaddleMove()
    {
        if (currentJobActions.Count == 0)
        {
            State = ExecutionState.PerformingAction;
            return;
        }
        var action = currentJobActions.Peek();
        var im = InventoryManager.Instance();
        if (im == null) { Stop("InventoryManager null"); return; }

        foreach (var t in CharBagContainers)
        {
            var c = im->GetInventoryContainer(t);
            if (c == null) continue;
            for (var i = 0; i < c->Size; i++)
            {
                var item = c->GetInventorySlot(i);
                if (item == null || item->ItemId != action.ItemId) continue;
                var hq = (item->Flags & InventoryItem.ItemFlags.HighQuality) != 0;
                if (hq != action.IsHQ) continue;
                if (item->Quantity < action.Quantity) continue;
                waitingSince = null;
                State = ExecutionState.PerformingAction;
                // staging 直後に MoveToRetainerMarket を投げると server がトランザクション
                // を完了する前で出品が暗黙 reject されるケースを観測した
                // (10 件 OK の後 staging 経由になるとすべて confirmation 失敗)。
                // 追加で 1 秒 wait して server 側のコミットを待つ。
                Wait(TimeSpan.FromMilliseconds(1000));
                return;
            }
        }

        if (waitingSince == null) waitingSince = DateTime.UtcNow;
        if (DateTime.UtcNow - waitingSince.Value > TimeSpan.FromSeconds(5))
        {
            Stop("saddle staging timed out (server roundtrip too slow / move failed)");
        }
    }

    private void TickConfirmingSellDialog()
    {
        var addon = AddonHelper.GetVisible("RetainerSell");
        if (addon == null) { Stop("RetainerSell not visible at confirm"); return; }
        var sell = (AddonRetainerSell*)addon;
        // Confirm ボタンを ECommons 流の ReceiveEvent で click (FireCallback だと
        // server 側に届かないことがある)
        var ok = ButtonClick.Click(sell->Confirm, addon);
        if (!ok)
        {
            log.Warning("[Restocker] Confirm click failed");
            Stop("Confirm click failed");
            return;
        }
        log.Information("[Restocker] confirmed RetainerSell dialog");

        var dequeued = currentJobActions.Dequeue();
        CompletedActions++;
        runEta!.FinishListing(CurrentJob, runClock.Elapsed, StepThrottle);
        // 新規出品の場合、市場スロットは server が次に空いてるところを使うはずなので
        // 我々の usedMarketSlots 追跡は厳密には不要だが、Reprice 用に Reprice 経路は別
        State = ExecutionState.PerformingAction;
        Throttle();
    }

    private void TickClosingSellList()
    {
        if (autoRetainerKey != null && (AddonHelper.IsOpen("ContextMenu") || AddonHelper.IsOpen("RetainerSell")
            || AddonHelper.IsOpen("ItemSearchResult")))
        {
            CloseRestockComparison();
            AwaitRetainerMenu("restock dialogs to close");
            Throttle();
            return;
        }
        CaptureListingsAfterActions();
        if (listedRetainerKey != null && autoRetainerKey != null)
        {
            AwaitRetainerMenu("updated retainer listings");
            Throttle();
            return;
        }
        var addon = AddonHelper.GetVisible("RetainerSellList");
        if (addon != null && collectAutoRestock && !autoRestockPass && configuration.AutoRestockDuringCycle)
        {
            try
            {
                var snapshot = Plugin.Instance.RetainerWatcher.CaptureActiveRetainerSnapshot(authoritative: true);
                if (snapshot != null && snapshot.RetainerName == jobs[jobCursor].RetainerName)
                {
                    autoRestockSnapshots[snapshot.Key] = snapshot;
                    pendingHandoffSnapshots.Remove(snapshot.Key);
                }
            }
            catch (Exception ex) { log.Warning(ex, "[Restocker] auto-restock snapshot capture failed"); }
        }
        if (autoRetainerKey != null) TryQueueAutoRestock();
        if (addon == null)
        {
            // 既に閉じている = OK
            State = ExecutionState.AwaitingSelectStringAfterSell;
            Throttle();
            return;
        }
        Callback.Fire(addon, true, -1);
        log.Debug("[Restocker] closed RetainerSellList");
        State = ExecutionState.AwaitingSelectStringAfterSell;
        Throttle();
    }

    private void CaptureListingsAfterActions()
    {
        var key = listedRetainerKey;
        if (string.IsNullOrEmpty(key) || key != ActiveRetainerKey() || !AddonHelper.IsOpen("RetainerSellList")) return;
        try
        {
            if (Plugin.Instance?.RetainerWatcher.CaptureActiveRetainerSnapshot(authoritative: true)?.Key != key) return;
            listedRetainerKey = null;
            if (!unconfirmedHandoffListing) pendingHandoffSnapshots.Remove(key);
            Plugin.Instance.RetainerWatcher.CaptureCharacterSnapshot();
        }
        catch (Exception ex) { log.Warning(ex, "[Restocker] snapshot refresh after listing failed"); }
    }

    private void TickAwaitingSelectStringAfterSell()
    {
        if (!AddonHelper.IsOpen("SelectString")) { AwaitRetainerMenu("SelectString"); return; }
        if (waitingSince == null) waitingSince = DateTime.UtcNow;
        if (SelectStringHelper.HasEntry(AddonText.IsQuitEntry))
        {
            waitingSince = null;
            if (jobCursor + 1 < jobs.Count && jobs[jobCursor + 1].RetainerName == CurrentJob.RetainerName
                && (autoRetainerKey != null || CurrentJob.Withdrawal != null || jobs[jobCursor + 1].Withdrawal != null))
            {
                FinishVisit();
                jobCursor++;
                State = ExecutionState.AwaitingSelectString;
                Throttle();
                return;
            }
            State = ExecutionState.DismissingRetainer;
            TryOpenSaleHistory();
            Throttle();
            return;
        }
        if (DateTime.UtcNow - waitingSince.Value > SelectStringTimeout)
        {
            var entries = SelectStringHelper.EnumerateEntries();
            log.Warning($"[Restocker] quit entry not found. Entries seen: {string.Join(" | ", entries)}");
            Stop("quit entry not found in retainer menu");
        }
    }

    // Fork: by this point the authoritative sell-list read has separated live stacks
    // from missing ones. The next state is dismissal even if this optional read fails.
    private void TryOpenSaleHistory()
    {
        historyRetainerKey = null;
        var expected = jobs[jobCursor].RetainerName;
        var reason = SaleHistoryPolicy.SkipReason(Mode, configuration.FetchSaleHistory, historyRequested.Contains(expected));
        if (reason != null)
        {
            log.Information($"[Restocky] history: TryOpenSaleHistory skipped {reason}");
            return;
        }
        try
        {
            var capture = Plugin.Instance.SaleHistory;
            if (!capture.Available)
            {
                log.Information("[Restocky] history: TryOpenSaleHistory skipped capture unavailable");
                return;
            }
            var key = RetainerHistoryCapture.ActiveKey(out var name);
            if (key == null)
            {
                log.Information("[Restocky] history: TryOpenSaleHistory skipped key null");
                return;
            }
            if (name != expected)
            {
                log.Information($"[Restocky] history: TryOpenSaleHistory skipped name mismatch active='{name}' job='{expected}'");
                return;
            }
            historyReceipt = capture.Receipt(key);
            if (!SelectStringHelper.ClickEntry(AddonText.IsSaleHistoryEntry))
            {
                log.Information("[Restocky] history: TryOpenSaleHistory skipped entry not found");
                return;
            }
            historyRequested.Add(name);
            historyRetainerKey = key;
            historyDeadline = DateTime.UtcNow.AddSeconds(5);
            State = ExecutionState.AwaitingSaleHistory;
            log.Information($"[Restocky] history: TryOpenSaleHistory clicked retainer='{name}'");
        }
        catch (Exception ex) { log.Warning(ex, "[Restocky] history: sale history request failed"); }
    }

    private void TickSaleHistory()
    {
        try
        {
            var arrived = Plugin.Instance.SaleHistory.Receipt(historyRetainerKey!) != historyReceipt;
            var window = AddonHelper.GetVisible("RetainerHistory");
            if (DateTime.UtcNow < historyDeadline && (!arrived || window == null)) return;
            log.Information($"[Restocky] history: TickSaleHistory {(arrived ? "arrived" : "timed out")} window={(window == null ? "absent" : "visible")}");
            if (window != null) window->Close(true);
        }
        catch (Exception ex) { log.Warning(ex, "[Restocky] history: sale history wait failed"); }
        State = ExecutionState.DismissingRetainer;
        Throttle();
    }

    private void TickDismissingRetainer()
    {
        // A slow reply can open the window after the optional wait has expired.
        if (historyRetainerKey != null)
        {
            try
            {
                var window = AddonHelper.GetVisible("RetainerHistory");
                if (window != null)
                {
                    window->Close(true);
                    AwaitRetainerMenu("RetainerHistory to close");
                    Throttle();
                    return;
                }
            }
            catch (Exception ex) { log.Warning(ex, "[Restocky] Closing sale history failed"); }
        }
        if (autoRetainerKey != null)
        {
            if (AddonHelper.IsOpen("RetainerSellList") || AddonHelper.IsOpen("RetainerSell")
                || AddonHelper.IsOpen("ItemSearchResult") || AddonHelper.IsOpen("ContextMenu") || !SelectStringHelper.HasEntry(AddonText.IsQuitEntry))
            { AwaitRetainerMenu("retainer quit menu"); return; }
            historyRetainerKey = null;
            FlushSummary();
            FinishVisit();
            State = ExecutionState.Done;
            RunHistory?.Finish(DateTime.UtcNow, Strings.RunCompleted);
            SaveEtaTimings();
            return;
        }
        if (!SelectStringHelper.ClickEntry(AddonText.IsQuitEntry)) { AwaitRetainerMenu("quit entry"); return; }
        waitingSince = null;
        historyRetainerKey = null;
        State = ExecutionState.AwaitingDismissed;
        Throttle();
    }

    private void TickAwaitingDismissed()
    {
        if (AddonHelper.IsOpen("SelectString") || AddonHelper.IsOpen("RetainerSell") || AddonHelper.IsOpen("RetainerSellList")
            || !AddonHelper.IsOpen("RetainerList")) { AwaitRetainerMenu("RetainerList"); return; }
        waitingSince = null;

        FinishVisit();
        jobCursor++;
        if (jobCursor >= jobs.Count)
        {
            if (TryQueueAutoRestock())
            {
                State = ExecutionState.SelectingRetainer;
                Throttle();
                return;
            }
            FlushSummary();
            State = ExecutionState.Done;
            RunHistory?.Finish(DateTime.UtcNow, Strings.RunCompleted);
            SaveEtaTimings();
            log.Info($"[Restocker] Executor done: {CompletedJobs} retainers, {CompletedActions} actions");
            return;
        }
        State = ExecutionState.SelectingRetainer;
        Throttle();
    }

    private bool TryQueueAutoRestock()
    {
        if (!collectAutoRestock || autoRestockPass || !configuration.AutoRestockDuringCycle) return false;
        collectAutoRestock = false;
        IReadOnlyCollection<RetainerSnapshot> retainers = autoRestockSnapshots.Values;
        RetainerSnapshot? active = null;
        if (autoRetainerKey != null)
        {
            var manager = RetainerManager.Instance();
            retainers = Plugin.Instance.LowStock.CurrentRetainers();
            autoRestockSnapshots.TryGetValue(autoRetainerKey, out active);
            if (manager == null || !manager->IsReady
                || !AutoRestockPlanner.CompleteVisitRoster(active, retainers, manager->GetRetainerCount())
                || retainers.Any(r => pendingHandoffSnapshots.Contains(r.Key)))
                active = null;
        }
        if (autoRestockSnapshots.Count != jobs.Count || (autoRetainerKey != null && active == null))
        {
            ChatEvents.Add(new(ChatCategory.Skipped, Strings.AutoRestockIncompleteSnapshots));
            RunHistory?.Add(new RunEntry(string.Empty, RunEntryKind.RestockSkipped, Strings.AutoRestockIncompleteSnapshots));
            return false;
        }

        var character = Plugin.Instance.RetainerWatcher.CaptureCharacterSnapshot(loadedOnly: active != null);
        var plans = AutoRestockPlanner.Plan(configuration.LowStock, retainers, character,
            Plugin.Instance.Tracker.Tracker, configuration.IsHeld, AutoRestockFloor, configuration.KeepFor, configuration.SlotPlans,
            configuration.OverflowRows(Plugin.PlayerState.ContentId));
        if (active != null) plans = AutoRestockPlanner.ForVisit(plans, active, retainers.First());
        foreach (var plan in plans.Where(p => p.Actions.Count == 0 || p.LotNote != null))
        {
            var message = string.Format(Strings.AutoRestockSkipped, AutoRestockItemName(plan.ItemId, plan.IsHq),
                plan.LotNote ?? (plan.SkipReason == RestockSkipReason.None ? Strings.AutoRestockPriceLabel(plan.PriceKind)
                    : Strings.RestockSkipLabel(plan.SkipReason)));
            ChatEvents.Add(new(ChatCategory.Skipped, message));
            RunHistory?.Add(new RunEntry(plan.RetainerName ?? string.Empty, RunEntryKind.RestockSkipped, message));
            log.Information($"[Restocker] auto restock skipped item={plan.ItemId} hq={plan.IsHq} reason={plan.SkipReason}: {message}");
        }

        var listings = plans.SelectMany(p => p.Actions).ToList();
        if (listings.Count == 0) return false;
        PrintPreferredRetainerFallbacks(listings);
        TotalActions += listings.Count;
        autoRestockPass = true;

        foreach (var actions in RetainerVisitJob.GroupApplyActions(listings))
        {
            foreach (var job in RetainerVisitJob.ListingVisits(actions, autoRestockSnapshots[actions[0].RetainerKey].RetainerName, CrystalSourceName))
            {
                jobs.Add(job);
                runEta!.SetWork(job, RunEtaWork.ForJob(job, runEta.Timings, [], configuration.IsHeld),
                    runClock.Elapsed, discovered: true);
            }
        }
        return true;
    }

    internal void PrintPreferredRetainerFallbacks(IEnumerable<PlannedAction> actions)
    {
        foreach (var action in actions.Where(a => a.PreferredRetainerFallback != null)
            .DistinctBy(a => (a.ItemId, a.IsHQ, a.RetainerKey)))
        {
            if (!configuration.Snapshots.TryGetValue(action.RetainerKey, out var retainer)) continue;
            var preferred = action.PreferredRetainerFallback!;
            var message = Strings.RetainerFallback(AutoRestockItemName(action.ItemId, action.IsHQ),
                preferred, retainer.RetainerName, action.PreferredRetainerFullAtUtc);
            ChatEvents.Add(new(ChatCategory.Skipped, message));
            RunHistory?.Add(new RunEntry(preferred, RunEntryKind.RestockSkipped, message));
        }
    }

    private long AutoRestockFloor(uint itemId, bool hq) => configuration.EffectiveFloorFor(itemId, hq, costLedger).Price;

    private int availableBelowMinimum;
    private readonly HashSet<(uint, bool)> completedPartialCrystals = [];
    private bool CanAutoRestock(PlannedAction action) => configuration.AutoRestockDuringCycle
        && (configuration.LowStock.Find(e => e.ItemId == action.ItemId && e.IsHq == action.IsHQ)?.AllowsAutoRestock
            ?? configuration.BoardEntries(Plugin.PlayerState.ContentId).Any(e => e.ItemId == action.ItemId && e.IsHq == action.IsHQ))
        && !configuration.IsHeld(action.ItemId, action.IsHQ)
        && (action.ResolveRestockPrice || ValidWritePrice(action));

    private long WriteFloor(PlannedAction action) => action.Kind == PlannedActionKind.Reprice
            ? configuration.EffectiveFloorFor(action.ItemId, action.IsHQ, costLedger, action.RetainerKey,
                ReadLiveListings().Where(l => l.ItemId == action.ItemId && l.IsHQ == action.IsHQ).Sum(l => (long)l.Quantity)).Price
            : AutoRestockFloor(action.ItemId, action.IsHQ);

    private bool ValidWritePrice(PlannedAction action)
    {
        var floor = WriteFloor(action);
        return action.ClickReviewedFloor is bool reviewed
            ? MatchClickPlanner.AllowsPrice(action.OldPrice, action.UnitPrice, floor, reviewed, configuration.MaxRaisePercent)
            : RestockPricing.IsValidPrice(action.UnitPrice, floor);
    }

    private static string AutoRestockItemName(uint itemId, bool hq)
    {
        var name = Plugin.DataManager.GetExcelSheet<Lumina.Excel.Sheets.Item>().TryGetRow(itemId, out var row)
            ? row.Name.ExtractText() : $"#{itemId}";
        return hq ? $"{name} ({Strings.QualityHq})" : name;
    }

    /// <summary>RetainerManager から DisplayOrder 順に並べた現役リテイナー名リスト。</summary>
    public static List<string> ActiveRetainersInDisplayOrder()
    {
        var result = new List<(string Name, int DisplayOrder)>();
        var m = RetainerManager.Instance();
        if (m == null || !m->IsReady) return new List<string>();
        for (var i = 0; i < m->Retainers.Length; i++)
        {
            var r = m->Retainers[i];
            if (r.RetainerId == 0) continue;
            var name = r.NameString;
            if (string.IsNullOrEmpty(name)) continue;
            var displayOrder = m->DisplayOrder.IndexOf((byte)i);
            result.Add((name, displayOrder));
        }
        return result.OrderBy(x => x.DisplayOrder).Select(x => x.Name).ToList();
    }
}
