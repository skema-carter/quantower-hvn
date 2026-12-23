using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using HVNAbsorptionDetector.Absorption;
using HVNAbsorptionDetector.Configuration;
using HVNAbsorptionDetector.Data;
using HVNAbsorptionDetector.Detection;
using HVNAbsorptionDetector.Models;
using HVNAbsorptionDetector.Visualization;
using TradingPlatform.BusinessLayer;

namespace HVNAbsorptionDetector.Indicators
{
    /// <summary>
    /// HVN Absorption Detector.
    /// <para>Task 001: historical/live volume profile engine and HVN zones. Uses Quantower's volume analysis
    /// (IVolumeAnalysisIndicator) for per-price volume of each bar. Only COMPLETED bars are fed to the engine
    /// (the developing bar at offset 0 is never used), in chronological order, through the same pipeline for
    /// history and live data.</para>
    /// <para>Task 002: live trade ingestion. Symbol.NewLast trades are validated and queued on the market-data
    /// thread (<see cref="TradeIngestor"/>), then drained into a <see cref="TradeStreamProcessor"/> on the
    /// indicator update thread, on every update including NewTick. Trade data never modifies HVN zones.</para>
    /// <para>Task 003: <see cref="AbsorptionEngine"/> receives every trade the processor accepted, under the same lock,
    /// and detects inferred absorption on revisits of established HVN zones. Candidates and confirmations are drawn
    /// as chart markers (<see cref="OrderFlowRenderer"/>) and summarised in one status line. No alerts or orders.</para>
    /// <para>Large-trade bubbles: accepted live trades go through <see cref="LargeTradeAggregator"/> (same-side prints
    /// within a few ms are merged), and trades at or above the minimum size are drawn as bubbles at their time and price.</para>
    /// </summary>
    public sealed class HVNAbsorptionIndicator : Indicator, IVolumeAnalysisIndicator
    {
        // ------------------------------------------------------------------ Session profile
        [InputParameter("Session profile: enabled", 10)]
        public bool SessionProfileEnabled { get; set; } = true;

        [InputParameter("Session template", 11, variants: new object[]
        {
            "Auto (from symbol root)", SessionTemplate.Auto,
            "CME Globex ES/NQ 18:00-17:00 ET", SessionTemplate.CmeGlobexEquityIndex,
            "CME Globex GC 18:00-17:00 ET", SessionTemplate.CmeGlobexMetals,
            "US equity RTH 09:30-16:00 ET", SessionTemplate.UsEquityRth,
            "Custom (start/end below)", SessionTemplate.Custom,
        })]
        public SessionTemplate SessionTemplateSetting { get; set; } = SessionTemplate.Auto;

        [InputParameter("Session start HHMM (Custom template)", 12, 0, 2359, 1, 0)]
        public int SessionStartHhmm { get; set; } = 1800;

        [InputParameter("Session end HHMM (Custom template)", 13, 0, 2359, 1, 0)]
        public int SessionEndHhmm { get; set; } = 1700;

        [InputParameter("Session time zone (Custom template)", 14, variants: new object[]
        {
            "New York (ET)", SessionTimeZone.NewYork,
            "Chicago (CT)", SessionTimeZone.Chicago,
            "UTC", SessionTimeZone.Utc,
        })]
        public SessionTimeZone SessionTimeZoneSetting { get; set; } = SessionTimeZone.NewYork;

        // ------------------------------------------------------------------ Rolling profile
        [InputParameter("Rolling profile: enabled", 20)]
        public bool RollingProfileEnabled { get; set; } = true;

        [InputParameter("Rolling lookback (completed bars)", 21, 10, 20000, 10, 0)]
        public int RollingLookbackBars { get; set; } = 200;

        // ------------------------------------------------------------------ HVN detection
        /// <summary>
        /// Tick-based zone settings per instrument (smoothing radius, local window, merge distance, band half-width).
        /// Auto picks ES or NQ from the symbol root; other symbols, and Custom, use the inputs marked "Custom preset".
        /// </summary>
        [InputParameter("Zone preset", 29, variants: new object[]
        {
            "Auto (from symbol root)", "AUTO",
            "ES / MES", "ES",
            "NQ / MNQ", "NQ",
            "Custom (tick settings below)", "CUSTOM",
        })]
        public string ZonePreset { get; set; } = "AUTO";

        [InputParameter("Smoothing method", 30, variants: new object[]
        {
            "Triangular", SmoothingMethod.Triangular,
            "Box (moving average)", SmoothingMethod.Box,
            "None", SmoothingMethod.None,
        })]
        public SmoothingMethod SmoothingMethodSetting { get; set; } = SmoothingMethod.Triangular;

        [InputParameter("Smoothing radius (ticks, Custom preset)", 31, 0, 50, 1, 0)]
        public int SmoothingRadiusTicks { get; set; } = 3;

        [InputParameter("Relative volume threshold", 32, 1.0, 50.0, 0.05, 2)]
        public double RelativeVolumeThreshold { get; set; } = 1.5;

        [InputParameter("Minimum prominence", 33, 0.0, 50.0, 0.05, 2)]
        public double MinProminence { get; set; } = 0.30;

        [InputParameter("Zone merge distance (ticks, Custom preset)", 34, 0, 100, 1, 0)]
        public int MergeDistanceTicks { get; set; } = 2;

        [InputParameter("Minimum zone width (ticks)", 35, 1, 100, 1, 0)]
        public int MinZoneWidthTicks { get; set; } = 1;

        [InputParameter("Local window half-width (ticks, Custom preset)", 36, 2, 1000, 1, 0)]
        public int LocalWindowTicks { get; set; } = 20;

        [InputParameter("Zone boundary level (fraction of prominence)", 37, 0.05, 0.95, 0.05, 2)]
        public double BoundaryFraction { get; set; } = 0.5;

        [InputParameter("Keep zone while relative volume >= (hysteresis)", 38, 1.0, 50.0, 0.05, 2)]
        public double KeepRelativeVolumeThreshold { get; set; } = 1.2;

        [InputParameter("Keep zone while prominence >= (hysteresis)", 39, 0.0, 50.0, 0.05, 2)]
        public double KeepMinProminence { get; set; } = 0.15;

        [InputParameter("Confirmation bars (to establish)", 40, 1, 500, 1, 0)]
        public int ConfirmationBars { get; set; } = 3;

        [InputParameter("Retirement bars (missing before retire)", 41, 1, 500, 1, 0)]
        public int RetirementBars { get; set; } = 3;

        /// <summary>Edges drawn and used by absorption. The node's own extent is still used to track the zone.</summary>
        [InputParameter("Zone width", 42, variants: new object[]
        {
            "Thin band around the node's peak", ZoneWidthMode.FixedBand,
            "Node shape in the profile", ZoneWidthMode.ProfileShape,
        })]
        public ZoneWidthMode ZoneWidthSetting { get; set; } = ZoneWidthMode.FixedBand;

        [InputParameter("Band half-width (ticks, Custom preset)", 43, 0, 100, 1, 0)]
        public int BandHalfWidthTicks { get; set; } = 2;

        // ------------------------------------------------------------------ Display
        [InputParameter("Maximum displayed zones", 50, 1, 200, 1, 0)]
        public int MaxDisplayedZones { get; set; } = 12;

        [InputParameter("Show candidate (unconfirmed) zones", 51)]
        public bool ShowCandidateZones { get; set; } = false;

        [InputParameter("Show retired zones", 52)]
        public bool ShowRetiredZones { get; set; } = true;

        [InputParameter("Show zone labels", 53)]
        public bool ShowLabels { get; set; } = true;

        [InputParameter("Show status", 54)]
        public bool ShowStatus { get; set; } = true;

        /// <summary>
        /// Off: one absorption line plus anything that is wrong (feed problems, data warnings, errors).
        /// On: every status line (HVN counts, live trade counters, order flow, revisit diagnostics).
        /// </summary>
        [InputParameter("Status: show full diagnostics", 55)]
        public bool ShowDiagnostics { get; set; }

        // ------------------------------------------------------------------ Live trades (Task 002)
        [InputParameter("Live trades: enabled", 60)]
        public bool LiveTradesEnabled { get; set; } = true;

        [InputParameter("Live trade queue capacity", 61, 1024, 4194304, 1024, 0)]
        public int TradeQueueCapacity { get; set; } = 65536;

        [InputParameter("Trade ID duplicate history", 62, 1000, 10000000, 1000, 0)]
        public int TradeDedupCapacity { get; set; } = 50000;

        [InputParameter("Aggressor AVAILABLE threshold (%)", 63, 50.0, 100.0, 0.5, 1)]
        public double AvailableCoveragePercent { get; set; } = 95.0;

        [InputParameter("Aggressor UNAVAILABLE threshold (%)", 64, 0.0, 50.0, 0.5, 1)]
        public double UnavailableCoveragePercent { get; set; } = 1.0;

        // ------------------------------------------------------------------ Absorption engine (Task 003)
        [InputParameter("Absorption engine: enabled (needs live trades)", 70)]
        public bool AbsorptionEnabled { get; set; } = true;

        [InputParameter("Absorption preset", 71, variants: new object[]
        {
            "Auto (from symbol root)", "AUTO",
            "ES / MES", "ES",
            "NQ / MNQ", "NQ",
            "GC / MGC", "GC",
        })]
        public string AbsorptionPreset { get; set; } = "AUTO";

        [InputParameter("Absorption: confirm on completed-bar close", 72)]
        public bool AbsorptionBarConfirmation { get; set; }

        [InputParameter("Absorption: show markers on chart", 73)]
        public bool ShowAbsorptionMarkers { get; set; } = true;

        [InputParameter("Rejection signals: enabled", 74)]
        public bool RejectionSignalsEnabled { get; set; }

        // ------------------------------------------------------------------ Large-trade bubbles
        [InputParameter("Large trades: show bubbles", 80)]
        public bool ShowLargeTrades { get; set; } = true;

        [InputParameter("Large trade minimum size (contracts, 0 = auto: ES 100, NQ 40)", 81, 0, 100000, 1, 0)]
        public int LargeTradeMinSize { get; set; }

        [InputParameter("Large trade merge window (ms)", 82, 0, 1000, 1, 0)]
        public int LargeTradeMergeMs { get; set; } = 5;

        [InputParameter("Large trade bubble scale", 83, 0.25, 10.0, 0.25, 2)]
        public double LargeTradeBubbleScale { get; set; } = 4.0;

        // ------------------------------------------------------------------ State
        private const int DrainBatchSize = 4096;

        private readonly object sync = new object();
        private readonly DataCapabilityReport capability = new DataCapabilityReport();
        private readonly HVNZoneRenderer renderer = new HVNZoneRenderer();
        private readonly OrderFlowRenderer orderFlowRenderer = new OrderFlowRenderer();

        // Live trades. The subscription is guarded by subscriptionSync; the processor and drain buffer by sync.
        private readonly object subscriptionSync = new object();
        private readonly TradePrint[] drainBuffer = new TradePrint[DrainBatchSize];
        private Symbol? subscribedSymbol;
        private volatile bool liveSubscribed;
        private volatile bool liveEnabled;
        private volatile TradeIngestor? ingestor;
        private TradeStreamProcessor? tradeProcessor;
        private TimeSpan maxProcessingLag;
        private bool liveCapabilityLogged;
        private int callbackErrorLogged;
        private volatile LiveTradeStatistics liveStats = LiveTradeStatistics.Empty;
        private volatile CapabilityThresholds thresholds = CapabilityThresholds.Default;

        // Absorption engine (Task 003), guarded by sync.
        private AbsorptionEngine? absorption;
        private long absorptionLossMark;
        private long absorptionBullConfirmed, absorptionBearConfirmed;
        private string? absorptionLastSignal;
        private string? absorptionLastCandidate, absorptionLastCandidateId;
        private volatile string? absorptionStatus;
        private volatile string? absorptionCompactStatus;
        private long absorptionRevisits;
        private readonly long[] absorptionNoSignalByReason = new long[8];   // indexed by AbsorptionCloseReason
        private readonly Dictionary<AbsorptionCheck, long> absorptionNoSignalByCheck = new Dictionary<AbsorptionCheck, long>();
        private string? absorptionLastRevisit, absorptionLastRevisitId;
        private volatile string? absorptionRevisitStatus;
        private long absorptionRejectedNoSignal, absorptionWentThrough;
        private readonly Dictionary<RejectionCheck, long> rejectionBlockers = new Dictionary<RejectionCheck, long>();
        private volatile RejectionMarker[] rejectionMarkerSnapshot = Array.Empty<RejectionMarker>();
        private AbsorptionMarkerStore? absorptionMarkers;
        private volatile AbsorptionMarker[] absorptionMarkerSnapshot = Array.Empty<AbsorptionMarker>();

        // Large-trade bubbles, guarded by sync; the snapshot is immutable and read by the paint thread.
        private LargeTradeAggregator? largeTrades;
        private long largeTradesVersion;
        private volatile LargeTrade[] largeTradeSnapshot = Array.Empty<LargeTrade>();
        private double largeTradeMin = 100;
        private string largeTradeMinSource = string.Empty;
        private volatile string? largeTradeStatus;

        private HVNPipeline? pipeline;
        private TickNormalizer? normalizer;
        private string sessionName = string.Empty;
        private string zoneSetup = string.Empty;
        private DateTime lastProcessedOpenUtc = DateTime.MinValue;
        private bool capabilityLogged;

        private volatile bool volumeAnalysisLoaded;
        private volatile IReadOnlyList<HVNZone> zonesSnapshot = Array.Empty<HVNZone>();
        private volatile StatusSnapshot status = StatusSnapshot.Empty;
        private volatile string? lastError;

        private sealed class StatusSnapshot
        {
            public static readonly StatusSnapshot Empty = new StatusSnapshot(Array.Empty<string>(), 0);

            public StatusSnapshot(IReadOnlyList<string> lines, int warningsFrom)
            {
                Lines = lines;
                WarningsFrom = warningsFrom;
            }

            public IReadOnlyList<string> Lines { get; }
            public int WarningsFrom { get; }
        }

        /// <summary>Release version, shown in the full diagnostics status so session reports can be matched to a build.</summary>
        public const string ReleaseVersion = "1.0.0";

        public HVNAbsorptionIndicator()
            : base()
        {
            Name = "HVN Absorption Detector";
            Description = "Session and rolling High Volume Node zones built from completed-bar volume analysis (Task 001), with live bid/ask trade ingestion and order-flow aggregation (Task 002), and an inferred-absorption detection engine on HVN revisits (Task 003), with large-trade bubbles and absorption markers on the chart.";
            SeparateWindow = false;
            OnBackGround = true;
        }

        // ------------------------------------------------------------------ IVolumeAnalysisIndicator
        public bool IsRequirePriceLevelsCalculation => true;

        public void VolumeAnalysisData_Loaded()
        {
            volumeAnalysisLoaded = true;
            ProcessPendingBars();
        }

        // ------------------------------------------------------------------ Lifecycle
        protected override void OnInit()
        {
            // Never keep a handler from a previous initialisation (settings change, reload): no duplicate subscriptions.
            UnsubscribeLiveTrades();

            Symbol? subscribeTo = null;
            lock (sync)
            {
                lastError = null;
                lastProcessedOpenUtc = DateTime.MinValue;
                capabilityLogged = false;
                capability.Reset();
                zonesSnapshot = Array.Empty<HVNZone>();
                status = StatusSnapshot.Empty;
                pipeline = null;

                ingestor = null;
                tradeProcessor = null;
                liveStats = LiveTradeStatistics.Empty;
                maxProcessingLag = TimeSpan.Zero;
                liveCapabilityLogged = false;
                Interlocked.Exchange(ref callbackErrorLogged, 0);

                absorption = null;
                absorptionLossMark = 0;
                absorptionBullConfirmed = absorptionBearConfirmed = 0;
                absorptionLastSignal = null;
                absorptionLastCandidate = absorptionLastCandidateId = null;
                absorptionStatus = null;
                absorptionCompactStatus = null;
                absorptionRevisits = 0;
                Array.Clear(absorptionNoSignalByReason, 0, absorptionNoSignalByReason.Length);
                absorptionNoSignalByCheck.Clear();
                absorptionLastRevisit = absorptionLastRevisitId = null;
                absorptionRevisitStatus = null;
                absorptionRejectedNoSignal = absorptionWentThrough = 0;
                rejectionBlockers.Clear();
                rejectionMarkerSnapshot = Array.Empty<RejectionMarker>();
                absorptionMarkers = null;
                absorptionMarkerSnapshot = Array.Empty<AbsorptionMarker>();
                largeTrades = null;
                largeTradesVersion = 0;
                largeTradeSnapshot = Array.Empty<LargeTrade>();
                largeTradeStatus = null;

                try
                {
                    var symbol = Symbol;
                    if (symbol == null)
                        throw new InvalidOperationException("Indicator has no symbol.");

                    normalizer = new TickNormalizer(symbol.TickSize);
                    var settings = BuildSettings(symbol.Root);
                    var session = SessionTemplates.Create(settings, symbol.Root);
                    sessionName = session.Name;
                    pipeline = new HVNPipeline(settings, normalizer, session);

                    capability.SymbolVolumeType = symbol.VolumeType.ToString();
                    capability.VolumeAnalysisAvailability = symbol.VolumeAnalysisMetadata?.VolumeAnalysisAvailability.ToString();
                    capability.ServerSideTickDirection = symbol.HistoryMetadata?.ServerSideTickDirectionAvailable.ToString();

                    var flow = BuildTradeFlowSettings();
                    thresholds = flow.ToThresholds();
                    capability.Thresholds = thresholds;
                    liveEnabled = flow.LiveTradesEnabled;
                    if (flow.LiveTradesEnabled)
                    {
                        tradeProcessor = new TradeStreamProcessor(flow);
                        var factory = new TradePrintFactory(normalizer, symbol.Id ?? symbol.Name ?? string.Empty, flow.AllowNonPositivePrices);
                        ingestor = new TradeIngestor(factory, new TradeEventQueue(flow.QueueCapacity));
                        subscribeTo = symbol;
                        largeTradeMin = LargeTradeMinSize > 0 ? LargeTradeMinSize : LargeTradeSettings.DefaultMinQuantity(symbol.Root);
                        largeTradeMinSource = LargeTradeMinSize > 0 ? "set" : "auto " + (symbol.Root ?? "?");
                        largeTrades = new LargeTradeAggregator(new LargeTradeSettings
                        {
                            MinQuantity = largeTradeMin,
                            MergeWindow = TimeSpan.FromMilliseconds(LargeTradeMergeMs),
                        });

                        if (AbsorptionEnabled)
                        {
                            var root = AbsorptionPreset == "AUTO" ? symbol.Root : AbsorptionPreset;
                            var absorptionSettings = AbsorptionDetectorSettings.ForInstrument(root) with
                            {
                                CompletedBarConfirmation = AbsorptionBarConfirmation,
                                RejectionEnabled = RejectionSignalsEnabled,
                            };
                            absorption = new AbsorptionEngine(absorptionSettings, pipeline.Tracker, tradeProcessor, normalizer, symbol.Name ?? symbol.Id ?? string.Empty);
                            absorptionMarkers = new AbsorptionMarkerStore();
                            absorptionStatus = string.Format(CultureInfo.InvariantCulture, "Absorption ({0}): waiting for live trades", absorption.Settings.Instrument);
                        }
                    }
                }
                catch (Exception ex)
                {
                    ReportError("initialisation", ex);
                }
            }

            if (subscribeTo != null)
            {
                try
                {
                    SubscribeLiveTrades(subscribeTo);
                }
                catch (Exception ex)
                {
                    ReportError("subscribing to live trades", ex);
                }
            }

            // After a settings change the chart's volume analysis may already be complete.
            if (IsVolumeAnalysisFinished())
                volumeAnalysisLoaded = true;
        }

        protected override void OnUpdate(UpdateArgs args)
        {
            // Live trades are drained on every update, NewTick included.
            DrainLiveTrades();

            // Completed-bar processing: ticks only modify the developing bar, which is never part of the established profile.
            if (args.Reason == UpdateReason.NewTick)
                return;

            if (!volumeAnalysisLoaded)
            {
                if (!IsVolumeAnalysisFinished())
                    return;
                volumeAnalysisLoaded = true;
            }

            ProcessPendingBars();
        }

        /// <summary>Called by Quantower when the indicator is removed or reloaded: release market-data subscriptions.</summary>
        protected override void OnClear()
        {
            UnsubscribeLiveTrades();
            ingestor = null;
            base.OnClear();
        }

        public override void Dispose()
        {
            UnsubscribeLiveTrades();
            ingestor = null;
            renderer.Dispose();
            orderFlowRenderer.Dispose();
            base.Dispose();
        }

        // ------------------------------------------------------------------ Live trades
        private void SubscribeLiveTrades(Symbol symbol)
        {
            lock (subscriptionSync)
            {
                if (subscribedSymbol != null)
                    subscribedSymbol.NewLast -= OnNewLast;

                symbol.NewLast += OnNewLast;
                subscribedSymbol = symbol;
                liveSubscribed = true;
            }
        }

        /// <summary>Idempotent: safe to call any number of times, from OnInit, OnClear and Dispose.</summary>
        private void UnsubscribeLiveTrades()
        {
            lock (subscriptionSync)
            {
                var s = subscribedSymbol;
                subscribedSymbol = null;
                liveSubscribed = false;
                if (s != null)
                {
                    try
                    {
                        s.NewLast -= OnNewLast;
                    }
                    catch (Exception ex)
                    {
                        ReportError("unsubscribing from live trades", ex);
                    }
                }
            }
        }

        /// <summary>
        /// Market-data thread. Only validates, normalizes and enqueues (see <see cref="TradeIngestor"/>); never touches
        /// the processor, zones or chart state, and never throws back into the platform.
        /// </summary>
        private void OnNewLast(Symbol symbol, Last last)
        {
            var ing = ingestor;
            if (ing == null || last == null)
                return;

            try
            {
                ing.Ingest(last.Price, last.Size, last.Time, MapAggressor(last.AggressorFlag), last.TradeId, DateTime.UtcNow);
            }
            catch (Exception ex)
            {
                ing.RecordCallbackError();
                if (Interlocked.Exchange(ref callbackErrorLogged, 1) == 0)
                    ReportError("receiving live trades", ex);
            }
        }

        /// <summary>Maps by name (values verified for v1.147.14: None, Buy, Sell, NotSet). Never infers a side.</summary>
        private static ProviderAggressorFlag MapAggressor(AggressorFlag flag)
        {
            switch (flag)
            {
                case AggressorFlag.Buy:
                    return ProviderAggressorFlag.Buy;
                case AggressorFlag.Sell:
                    return ProviderAggressorFlag.Sell;
                case AggressorFlag.None:
                    return ProviderAggressorFlag.None;
                case AggressorFlag.NotSet:
                    return ProviderAggressorFlag.NotSet;
                default:
                    return ProviderAggressorFlag.Unrecognized;
            }
        }

        /// <summary>
        /// Indicator update thread. Moves queued trades into the processor in arrival order. The work per call is
        /// bounded by the queue capacity; anything that arrives meanwhile is drained on the next update.
        /// </summary>
        private void DrainLiveTrades()
        {
            var ing = ingestor;
            if (ing == null)
                return;

            lock (sync)
            {
                var proc = tradeProcessor;
                if (proc == null || !ReferenceEquals(ing, ingestor))
                    return;

                try
                {
                    var queue = ing.Queue;
                    int budget = queue.Capacity;
                    int processed = 0;
                    TimeSpan lag = TimeSpan.Zero;
                    DateTime now = DateTime.UtcNow;
                    var engine = absorption;

                    while (processed < budget)
                    {
                        int n = queue.Drain(drainBuffer);
                        if (n == 0)
                            break;

                        if (engine != null)
                            ReportAbsorptionDataLoss(engine, ing);

                        if (processed == 0 && drainBuffer[0].ReceivedAtUtc != default)
                        {
                            lag = now - drainBuffer[0].ReceivedAtUtc; // oldest trade of this drain
                            if (lag < TimeSpan.Zero)
                                lag = TimeSpan.Zero;
                        }

                        for (int i = 0; i < n; i++)
                        {
                            // Only accepted trades reach the absorption engine: duplicates and invalid trades are never counted twice.
                            if (proc.Process(in drainBuffer[i]) == TradeProcessOutcome.Accepted)
                            {
                                engine?.OnTrade(in drainBuffer[i]);
                                largeTrades?.Add(in drainBuffer[i]);
                            }
                        }

                        Array.Clear(drainBuffer, 0, n);
                        processed += n;
                    }

                    if (processed == 0)
                        return;

                    var bubbles = largeTrades;
                    if (bubbles != null && bubbles.Version != largeTradesVersion)
                    {
                        largeTradesVersion = bubbles.Version;
                        largeTradeSnapshot = bubbles.Snapshot();
                    }

                    if (bubbles != null && ShowDiagnostics)
                        largeTradeStatus = FormatLargeTradeStatus(bubbles);

                    if (engine != null)
                        CollectAbsorptionEvents(engine);

                    if (lag > maxProcessingLag)
                        maxProcessingLag = lag;

                    var stats = LiveTradeStatistics.From(
                        ing.ReadCounters(), proc.Statistics, proc.GlobalTotals, proc.GetAllWindowStats(),
                        queue.Count, queue.Capacity, queue.HighWaterMark, lag, maxProcessingLag);
                    capability.UpdateLive(stats);
                    liveStats = stats;
                    LogLiveCapabilityOnce();
                }
                catch (Exception ex)
                {
                    ReportError("processing live trades", ex);
                }
            }
        }

        private void LogLiveCapabilityOnce()
        {
            if (liveCapabilityLogged || capability.LiveAggressorStatus == CapabilityStatus.Unknown)
                return;
            liveCapabilityLogged = true;

            string symbolName = Symbol?.Name ?? "?";
            var s = capability.Live;
            Log($"[{Name}] {symbolName}: {capability.LiveSummary()}");
            Log(string.Format(CultureInfo.InvariantCulture,
                "[{0}] {1}: live trades received={2}, processed={3}, buy={4}, sell={5}, unknown={6}, without trade id={7}, duplicates={8}, out-of-order={9}, invalid={10}, queue overflows={11}",
                Name, symbolName, s.TradesReceived, s.ProcessedTrades, s.BuyTrades, s.SellTrades, s.UnknownTrades,
                s.TradesWithoutId, s.DuplicateTrades, s.OutOfOrderTrades, s.InvalidTrades, s.QueueOverflows));
            foreach (var w in capability.GetLiveWarnings())
                Log($"[{Name}] {symbolName}: WARNING {w}");
        }

        // ------------------------------------------------------------------ Absorption engine (Task 003)
        /// <summary>
        /// Trades lost before reaching the processor (queue overflow, callback errors) make every open absorption
        /// interaction unreliable: the engine closes them without a signal. Invalid trades are rejected by validation
        /// and are not treated as lost market data.
        /// </summary>
        private void ReportAbsorptionDataLoss(AbsorptionEngine engine, TradeIngestor ing)
        {
            var counters = ing.ReadCounters();
            long lost = counters.QueueOverflows + counters.CallbackErrors;
            if (lost <= absorptionLossMark)
                return;

            engine.ReportDataLoss(string.Format(CultureInfo.InvariantCulture, "{0} live trade(s) lost (queue overflows {1}, callback errors {2})",
                lost - absorptionLossMark, counters.QueueOverflows, counters.CallbackErrors));
            absorptionLossMark = lost;
        }

        /// <summary>Drains the engine's events into the status line. Called under <c>sync</c>.</summary>
        private void CollectAbsorptionEvents(AbsorptionEngine engine)
        {
            var c = CultureInfo.InvariantCulture;
            bool markersChanged = false;
            foreach (var e in engine.DrainEvents())
            {
                if (absorptionMarkers != null && absorptionMarkers.Apply(e))
                    markersChanged = true;

                switch (e)
                {
                    case AbsorptionCandidate cand:
                        absorptionLastSignal = string.Format(c, "{0} candidate {1} @ {2}",
                            cand.Direction == AbsorptionSignalDirection.Bullish ? "BULL" : "BEAR", FormatPrice(cand.ReferencePrice), FormatEventTime(cand.TimestampUtc));
                        absorptionLastCandidateId = cand.SignalId;
                        absorptionLastCandidate = absorptionLastSignal;
                        break;
                    case ConfirmedAbsorptionSignal conf:
                        if (conf.Direction == AbsorptionSignalDirection.Bullish) absorptionBullConfirmed++; else absorptionBearConfirmed++;
                        absorptionLastSignal = string.Format(c, "{0} confirmed {1} @ {2}",
                            conf.Direction == AbsorptionSignalDirection.Bullish ? "BULL" : "BEAR", FormatPrice(conf.ConfirmationPrice), FormatEventTime(conf.TimestampUtc));
                        if (conf.CandidateSignalId == absorptionLastCandidateId && absorptionLastCandidate != null)
                            absorptionLastCandidate += string.Format(c, " -> CONFIRMED {0} @ {1}", FormatPrice(conf.ConfirmationPrice), FormatEventTime(conf.TimestampUtc));
                        break;
                    case AbsorptionCandidateClosed closed:
                        if (closed.CandidateSignalId == absorptionLastCandidateId && absorptionLastCandidate != null)
                            absorptionLastCandidate += string.Format(c, " -> {0} @ {1}",
                                closed.FinalState == AbsorptionInteractionState.Expired ? "expired" : "invalidated", FormatEventTime(closed.TimestampUtc));
                        break;
                    case InteractionStartedEvent started:
                        absorptionRevisits++;
                        absorptionLastRevisitId = started.InteractionId;
                        absorptionLastRevisit = string.Format(c, "zone {0} entered at {1} from {2} @ {3}",
                            started.ZoneId, FormatPrice(started.EntryPrice),
                            started.Approach == ApproachDirection.FromBelow ? "below" : "above", FormatEventTime(started.TimestampUtc));
                        break;
                    case RejectionSignal rej:
                        absorptionLastSignal = string.Format(c, "{0} rejection {1} @ {2}",
                            rej.Direction == AbsorptionSignalDirection.Bullish ? "BULL" : "BEAR", FormatPrice(rej.ExitPrice), FormatEventTime(rej.TimestampUtc));
                        break;
                    case InteractionEndedEvent ended when ended.FinalState == AbsorptionInteractionState.Ended:
                    {
                        // A revisit that ended without an absorption candidate: record why, so a quiet status line can be read.
                        bool rejectionSignal = ended.RejectionSignalId != null;
                        bool exited = ended.Reason == AbsorptionCloseReason.ExitedZone && ended.ExitedTowardApproach.HasValue;
                        if (!rejectionSignal)
                        {
                            if (exited && ended.ExitedTowardApproach == true) absorptionRejectedNoSignal++;
                            else if (exited) absorptionWentThrough++;
                            int r = (int)ended.Reason;
                            if (r >= 0 && r < absorptionNoSignalByReason.Length)
                                absorptionNoSignalByReason[r]++;
                            absorptionNoSignalByCheck.TryGetValue(ended.LastCheck, out long n);
                            absorptionNoSignalByCheck[ended.LastCheck] = n + 1;
                            if (ended.RejectionCheck is RejectionCheck rc && rc != RejectionCheck.Passed)
                            {
                                rejectionBlockers.TryGetValue(rc, out long k);
                                rejectionBlockers[rc] = k + 1;
                            }
                        }

                        if (ended.InteractionId == absorptionLastRevisitId && absorptionLastRevisit != null)
                        {
                            string how;
                            if (!exited)
                                how = CloseReasonText(ended.Reason);
                            else if (ended.ExitedTowardApproach == false)
                                how = "went through the zone";
                            else if (rejectionSignal)
                                how = "REJECTION signal";
                            else if (ended.RejectionCheck is RejectionCheck why)
                                how = "rejected, but not a rejection signal (" + RejectionText(why) + ")";
                            else
                                how = "pushed back out the side it came from";
                            absorptionLastRevisit += " -> " + how
                                + (rejectionSignal ? string.Empty : ", absorption blocked by: " + CheckText(ended.LastCheck));
                            if (ended.LastMetrics is AbsorptionMetrics m)
                            {
                                var f = m.Flow;
                                absorptionLastRevisit += string.Format(c,
                                    "\nSaw: {0:0.0} s in zone | vol {1:N0} (buy {2:N0} / sell {3:N0}, delta {4:+#,0;-#,0;0}) | rel. volume {5} | moved up {6} / down {7} ticks",
                                    m.TimeAtZone.TotalSeconds, f.TotalVolume, f.BuyVolume, f.SellVolume, f.Delta,
                                    double.IsNaN(m.RelativeVolume) ? "n/a" : m.RelativeVolume.ToString("0.0", c) + "x",
                                    m.UpwardProgressTicks, m.DownwardProgressTicks);
                            }
                        }
                        break;
                    }
                }
            }

            if (markersChanged && absorptionMarkers != null)
            {
                absorptionMarkerSnapshot = absorptionMarkers.Snapshot();
                rejectionMarkerSnapshot = absorptionMarkers.RejectionSnapshot();
            }

            var s = engine.Statistics;
            absorptionStatus = string.Format(c,
                "Absorption ({0}): {1} open | candidates {2} bull / {3} bear | confirmed {4} / {5} | expired {6}, invalidated {7}{8}{9}",
                engine.Settings.Instrument, s.OpenInteractions, s.BullishCandidates, s.BearishCandidates,
                absorptionBullConfirmed, absorptionBearConfirmed, s.Expirations, s.Invalidations,
                engine.Settings.RejectionEnabled ? string.Format(c, " | rejections {0} bull / {1} bear", s.BullishRejections, s.BearishRejections) : string.Empty,
                absorptionLastSignal != null ? " | last: " + absorptionLastSignal : string.Empty);

            var blockers = absorptionNoSignalByCheck.Where(kv => kv.Value > 0).OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key)
                .Select(kv => string.Format(c, "{0} {1}", CheckText(kv.Key), kv.Value)).ToList();
            var rejectionWhy = rejectionBlockers.Where(kv => kv.Value > 0).OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key)
                .Select(kv => string.Format(c, "{0} {1}", RejectionText(kv.Key), kv.Value)).ToList();
            absorptionRevisitStatus = string.Format(c,
                "Revisits: {0} | no signal: rejected {1}, went through {2}, timed out {3}, zone retired {4}, data {5}{6}{7}",
                absorptionRevisits, absorptionRejectedNoSignal, absorptionWentThrough,
                absorptionNoSignalByReason[(int)AbsorptionCloseReason.InteractionTimeout],
                absorptionNoSignalByReason[(int)AbsorptionCloseReason.ZoneRetired],
                absorptionNoSignalByReason[(int)AbsorptionCloseReason.DataQuality],
                blockers.Count > 0 ? "\nAbsorption blocked by: " + string.Join(", ", blockers) : string.Empty,
                rejectionWhy.Count > 0 ? "\nRejection blocked by: " + string.Join(", ", rejectionWhy) : string.Empty)
                + (absorptionLastRevisit != null ? "\nLast revisit: " + absorptionLastRevisit : string.Empty);

            // Compact line for trading: the latest candidate and what became of it, the session counts, and whether price is in a zone.
            absorptionCompactStatus = string.Format(c,
                "Absorption {0}{1} | last: {2} | candidates {3} bull / {4} bear, confirmed {5} / {6}",
                engine.Settings.Instrument,
                s.OpenInteractions > 0 ? " | PRICE IN ZONE, watching" : string.Empty,
                absorptionLastCandidate ?? "none yet",
                s.BullishCandidates, s.BearishCandidates, absorptionBullConfirmed, absorptionBearConfirmed);
        }

        /// <summary>Short text for the first rejection rule that failed.</summary>
        private static string RejectionText(RejectionCheck check)
        {
            switch (check)
            {
                case RejectionCheck.Passed: return "passed";
                case RejectionCheck.TooLongInZone: return "too long in zone";
                case RejectionCheck.InsufficientVolume: return "low volume";
                case RejectionCheck.InsufficientCoverage: return "low bid/ask coverage";
                case RejectionCheck.InsufficientAggressiveVolume: return "little aggression into zone";
                default: return check.ToString();
            }
        }

        private static string CloseReasonText(AbsorptionCloseReason reason)
        {
            switch (reason)
            {
                case AbsorptionCloseReason.ExitedZone: return "left the zone";
                case AbsorptionCloseReason.InteractionTimeout: return "timed out";
                case AbsorptionCloseReason.ZoneRetired: return "zone retired";
                case AbsorptionCloseReason.DataQuality: return "data quality";
                default: return reason.ToString();
            }
        }

        /// <summary>Short text for the first detector rule that failed.</summary>
        private static string CheckText(AbsorptionCheck check)
        {
            switch (check)
            {
                case AbsorptionCheck.Passed: return "passed";
                case AbsorptionCheck.NoTrades: return "no trades";
                case AbsorptionCheck.ObservationTooShort: return "too short";
                case AbsorptionCheck.InsufficientVolume: return "low volume";
                case AbsorptionCheck.BaselineUnavailable: return "no baseline yet";
                case AbsorptionCheck.InsufficientCoverage: return "low bid/ask coverage";
                case AbsorptionCheck.InsufficientRelativeVolume: return "low relative volume";
                case AbsorptionCheck.NoDirectionalImbalance: return "no buy/sell imbalance";
                case AbsorptionCheck.InsufficientAggressiveVolume: return "low aggressive volume";
                case AbsorptionCheck.ExcessivePriceProgress: return "price moved through";
                default: return check.ToString();
            }
        }

        // ------------------------------------------------------------------ Engine feed
        private bool IsVolumeAnalysisFinished()
        {
            var progress = HistoricalData?.VolumeAnalysisCalculationProgress;
            return progress != null && progress.State == VolumeAnalysisCalculationState.Finished;
        }

        /// <summary>
        /// Feeds every completed bar newer than the last processed one to the pipeline, oldest first.
        /// Offset 0 (from the end) is the developing bar and is never read.
        /// </summary>
        private void ProcessPendingBars()
        {
            lock (sync)
            {
                var p = pipeline;
                var history = HistoricalData;
                if (p == null || history == null || normalizer == null)
                    return;

                try
                {
                    int count = history.Count;
                    var pending = new List<HistoryItemBar>();
                    for (int offset = 1; offset < count; offset++)
                    {
                        if (!(history[offset, SeekOriginHistory.End] is HistoryItemBar bar))
                            continue;
                        if (bar.TimeLeft <= lastProcessedOpenUtc)
                            break;
                        pending.Add(bar);
                    }

                    if (pending.Count == 0)
                        return;

                    pending.Reverse(); // chronological
                    for (int i = 0; i < pending.Count; i++)
                    {
                        var bar = pending[i];
                        var data = ConvertBar(bar);
                        if (data == null)
                        {
                            if (i == pending.Count - 1)
                                break; // newest completed bar: its volume analysis may still be attaching; retry next update

                            capability.RecordMissingVolumeAnalysis();
                            lastProcessedOpenUtc = bar.TimeLeft;
                            continue;
                        }

                        capability.RecordBar(data);
                        p.ProcessCompletedBar(data);
                        absorption?.OnCompletedBar(data.CloseTimeUtc, bar.Close); // completed-bar confirmation only (no-op otherwise)
                        lastProcessedOpenUtc = bar.TimeLeft;
                    }

                    if (absorption != null)
                        CollectAbsorptionEvents(absorption);

                    zonesSnapshot = p.Tracker.Snapshot();
                    status = BuildStatus(p);
                    LogCapabilitiesOnce();
                }
                catch (Exception ex)
                {
                    ReportError("processing bars", ex);
                }
            }
        }

        private ProfileBarData? ConvertBar(HistoryItemBar bar)
        {
            var va = bar.VolumeAnalysisData;
            if (va == null)
                return null;

            var raw = new List<RawPriceLevel>();
            var levels = va.PriceLevels;
            if (levels != null)
            {
                foreach (var kv in levels)
                {
                    VolumeAnalysisItem item = kv.Value;
                    if (item == null)
                        continue;
                    raw.Add(new RawPriceLevel(kv.Key, item.Volume, item.BuyVolume, item.SellVolume, item.Delta));
                }
            }

            return ProfileBarData.Create(bar.TimeLeft, bar.TimeRight, raw, normalizer!);
        }

        private HVNSettings BuildSettings(string? root)
        {
            var s = new HVNSettings
            {
                SessionProfileEnabled = SessionProfileEnabled,
                SessionTemplate = SessionTemplateSetting,
                CustomSessionStart = HVNSettings.FromHhmm(SessionStartHhmm),
                CustomSessionEnd = HVNSettings.FromHhmm(SessionEndHhmm),
                CustomSessionTimeZone = SessionTimeZoneSetting,
                RollingProfileEnabled = RollingProfileEnabled,
                RollingLookbackBars = RollingLookbackBars,
                SmoothingMethod = SmoothingMethodSetting,
                SmoothingRadiusTicks = SmoothingRadiusTicks,
                RelativeVolumeThreshold = RelativeVolumeThreshold,
                MinProminence = MinProminence,
                MergeDistanceTicks = MergeDistanceTicks,
                MinZoneWidthTicks = MinZoneWidthTicks,
                LocalWindowTicks = LocalWindowTicks,
                BoundaryFraction = BoundaryFraction,
                KeepRelativeVolumeThreshold = KeepRelativeVolumeThreshold,
                KeepMinProminence = KeepMinProminence,
                ConfirmationBars = ConfirmationBars,
                RetirementBars = RetirementBars,
                MaxDisplayedZones = MaxDisplayedZones,
                ShowCandidateZones = ShowCandidateZones,
                ShowRetiredZones = ShowRetiredZones,
                ShowLabels = ShowLabels,
                ShowStatus = ShowStatus,
                ZoneWidthMode = ZoneWidthSetting,
                BandHalfWidthTicks = BandHalfWidthTicks,
            };

            string? presetRoot = ZonePreset == "CUSTOM" ? null : ZonePreset == "AUTO" ? root : ZonePreset;
            string presetName = HVNSettings.HasInstrumentPreset(presetRoot) ? (presetRoot ?? string.Empty).Trim().ToUpperInvariant() + " preset" : "Custom settings";
            s = s.WithInstrumentPreset(presetRoot).Normalized();
            zoneSetup = string.Format(CultureInfo.InvariantCulture, "Zones: {0} | {1} | smoothing {2}, window \u00B1{3}, merge {4} ticks",
                presetName,
                s.ZoneWidthMode == ZoneWidthMode.FixedBand ? "band \u00B1" + s.BandHalfWidthTicks.ToString(CultureInfo.InvariantCulture) + " ticks around the peak" : "node shape, edge at " + s.BoundaryFraction.ToString("0.00", CultureInfo.InvariantCulture),
                s.SmoothingRadiusTicks, s.LocalWindowTicks, s.MergeDistanceTicks);
            return s;
        }

        private TradeFlowSettings BuildTradeFlowSettings()
            => new TradeFlowSettings
            {
                LiveTradesEnabled = LiveTradesEnabled,
                QueueCapacity = TradeQueueCapacity,
                DeduplicationCapacity = TradeDedupCapacity,
                AvailableCoverage = AvailableCoveragePercent / 100.0,
                UnavailableCoverage = UnavailableCoveragePercent / 100.0,
            }.Normalized();

        // ------------------------------------------------------------------ Reporting
        private StatusSnapshot BuildStatus(HVNPipeline p)
        {
            var c = CultureInfo.InvariantCulture;
            var lines = new List<string>();
            var active = p.Tracker.GetActiveZones();

            string sessionPart = p.Session == null
                ? "Session: off"
                : string.Format(c, "Session {0}: {1} HVN", p.Session.CurrentSession?.Id ?? "-",
                    active.Count(z => z.ProfileSource == ProfileType.Session && z.IsEstablished));
            string rollingPart = p.Rolling == null
                ? "Rolling: off"
                : string.Format(c, "Rolling {0}: {1} HVN", p.Rolling.LookbackBars,
                    active.Count(z => z.ProfileSource == ProfileType.Rolling && z.IsEstablished));
            lines.Add(string.Format(c, "HVN v{0} | {1} completed bars | {2} | {3}", ReleaseVersion, p.ProcessedBars, sessionPart, rollingPart));
            if (p.Session != null)
                lines.Add("Session template: " + sessionName);
            lines.Add(zoneSetup);

            int warningsFrom = lines.Count;
            if (capability.AggressorStatus == CapabilityStatus.Available)
            {
                lines.Add(capability.AggressorSummary());
                warningsFrom = lines.Count;
            }

            foreach (var w in capability.GetHistoricalWarnings().Take(4))
                lines.Add("! " + w);

            return new StatusSnapshot(lines, warningsFrom);
        }

        private void LogCapabilitiesOnce()
        {
            if (capabilityLogged || capability.BarsProcessed == 0)
                return;
            capabilityLogged = true;

            string symbolName = Symbol?.Name ?? "?";
            Log($"[{Name}] {symbolName}: {capability.AggressorSummary()}");
            Log($"[{Name}] {symbolName}: volume type={capability.SymbolVolumeType ?? "?"}, VA availability={capability.VolumeAnalysisAvailability ?? "?"}, server-side tick direction={capability.ServerSideTickDirection ?? "?"}, level step={Math.Max(1, capability.LevelStepTicks)} tick(s)");
            foreach (var w in capability.GetHistoricalWarnings())
                Log($"[{Name}] {symbolName}: WARNING {w}");
        }

        /// <summary>Live status lines and live warnings, built from immutable snapshots (paint thread).</summary>
        private LiveFeedState BuildLiveStatusLines(List<string> lines, List<string> warnings)
        {
            var c = CultureInfo.InvariantCulture;
            var s = liveStats;
            var th = thresholds;
            var ing = ingestor;
            long received = ing?.ReadCounters().Received ?? s.TradesReceived;

            bool? connected = null;
            string connectionState = "unknown";
            try
            {
                var connection = Symbol?.Connection;
                if (connection != null)
                {
                    connectionState = connection.State.ToString();
                    connected = connection.State == ConnectionState.Connected;
                }
            }
            catch
            {
                // connection state is informational only
            }

            var feed = LiveTradeStatistics.DetermineFeedState(liveEnabled, liveSubscribed, connected, received);
            switch (feed)
            {
                case LiveFeedState.Disabled:
                    lines.Add("Live trades: OFF (disabled in settings)");
                    return feed;
                case LiveFeedState.NotSubscribed:
                    lines.Add("Live trades: NOT SUBSCRIBED");
                    return feed;
                case LiveFeedState.Disconnected:
                    lines.Add(string.Format(c, "Live trades: DISCONNECTED (connection {0}) | {1:N0} received before", connectionState, received));
                    break;
                case LiveFeedState.WaitingForTrades:
                    lines.Add(string.Format(c, "Live trades: SUBSCRIBED, waiting for first trade (connection {0})", connectionState));
                    return feed;
                default:
                    lines.Add(string.Format(c, "Live trades: RECEIVING | {0:N0} received, {1:N0} processed | queue {2:N0}/{3:N0} (peak {4:N0}) | lag {5:0} ms",
                        received, s.ProcessedTrades, s.QueueDepth, s.QueueCapacity, s.QueueHighWaterMark, s.LastProcessingLag.TotalMilliseconds));
                    break;
            }

            if (s.ProcessedTrades == 0)
                return feed;

            lines.Add(s.AggressorSummary(th));
            lines.Add(string.Format(c, "Live totals: vol {0:N0} | buy {1:N0} sell {2:N0} unknown {3:N0} | delta {4:+#,0;-#,0;0}",
                s.TotalVolume, s.BuyVolume, s.SellVolume, s.UnknownVolume, s.Delta));

            var shown = s.Windows.Where(w => w.Window == TradeWindows.FiveSeconds || w.Window == TradeWindows.SixtySeconds).ToList();
            if (shown.Count > 0)
            {
                lines.Add("Live flow " + string.Join(" | ", shown.Select(w => string.Format(c, "{0:0}s: vol {1:N0} delta {2:+#,0;-#,0;0} ({3} lvls)",
                    w.Window.TotalSeconds, w.Totals.TotalVolume, w.Totals.Delta, w.UniquePriceLevels))));
            }

            warnings.AddRange(s.GetWarnings(th).Take(4));
            return feed;
        }

        private void ReportError(string stage, Exception ex)
        {
            lastError = $"HVN error during {stage}: {ex.Message}";
            try
            {
                Core.Instance.Loggers.Log(ex, $"[{Name}] error during {stage}");
            }
            catch
            {
                // logging must never break the chart
            }
        }

        private static void Log(string message)
        {
            try
            {
                Core.Instance.Loggers.Log(message, LoggingLevel.System);
            }
            catch
            {
                // logging must never break the chart
            }
        }

        // ------------------------------------------------------------------ Painting
        public override void OnPaintChart(PaintChartEventArgs args)
        {
            base.OnPaintChart(args);

            var window = CurrentChart?.MainWindow;
            var graphics = args.Graphics;
            if (window == null || graphics == null)
                return;

            var previousClip = graphics.ClipBounds;
            graphics.SetClip(window.ClientRectangle);
            try
            {
                var client = window.ClientRectangle;
                var conv = window.CoordinatesConverter;
                DateTime from = conv.GetTime(client.Left);
                DateTime to = conv.GetTime(client.Right);

                // Price range on screen: zones outside it must not use up the display cap.
                double priceA = conv.GetPrice(client.Top), priceB = conv.GetPrice(client.Bottom);
                var visible = ZoneDisplaySelector.Select(zonesSnapshot, MaxDisplayedZones, ShowCandidateZones, ShowRetiredZones, from, to,
                    Math.Min(priceA, priceB), Math.Max(priceA, priceB));
                double tickSize = normalizer?.TickSize ?? 0;
                renderer.RenderZones(graphics, window, visible, tickSize, FormatPrice, FormatTime, args.MousePosition, ShowLabels);

                if (ShowLargeTrades)
                    orderFlowRenderer.RenderLargeTrades(graphics, window, largeTradeSnapshot, largeTradeMin, LargeTradeBubbleScale, from, to, FormatPrice, FormatTimeSeconds, args.MousePosition);
                if (ShowAbsorptionMarkers)
                {
                    orderFlowRenderer.RenderAbsorptionMarkers(graphics, window, absorptionMarkerSnapshot, from, to, FormatPrice, FormatTimeSeconds, args.MousePosition);
                    if (RejectionSignalsEnabled)
                        orderFlowRenderer.RenderRejectionMarkers(graphics, window, rejectionMarkerSnapshot, from, to, FormatPrice, FormatTimeSeconds, args.MousePosition);
                }

                if (ShowStatus)
                {
                    var s = status;
                    var lines = new List<string>();
                    var liveLines = new List<string>();
                    var liveWarnings = new List<string>();
                    var feed = BuildLiveStatusLines(liveLines, liveWarnings);
                    if (ShowDiagnostics)
                    {
                        var absorptionLine = absorptionStatus;
                        if (absorptionLine != null)
                            liveLines.Add(absorptionLine);
                        var revisitLines = absorptionRevisitStatus;
                        if (absorptionLine != null && revisitLines != null)
                            liveLines.AddRange(revisitLines.Split('\n'));
                        var bubbleLine = largeTradeStatus;
                        if (bubbleLine != null && ShowLargeTrades)
                            liveLines.Add(bubbleLine);
                    }
                    else
                    {
                        // Compact: the absorption line, plus the feed line only when trades are not arriving normally.
                        var feedLine = feed != LiveFeedState.Receiving && liveLines.Count > 0 ? liveLines[0] : null;
                        liveLines.Clear();
                        var compact = absorptionCompactStatus;
                        if (compact != null)
                            liveLines.Add(compact);
                        if (feedLine != null)
                            liveLines.Add(feedLine);
                    }

                    int warningsFrom;
                    if (!volumeAnalysisLoaded)
                    {
                        int pct = HistoricalData?.VolumeAnalysisCalculationProgress?.ProgressPercent ?? 0;
                        lines.Add(string.Format(CultureInfo.InvariantCulture, "HVN | loading volume analysis... {0}%", pct));
                        lines.AddRange(liveLines);
                        warningsFrom = lines.Count;
                    }
                    else
                    {
                        if (ShowDiagnostics)
                            for (int i = 0; i < s.WarningsFrom && i < s.Lines.Count; i++)
                                lines.Add(s.Lines[i]);
                        lines.AddRange(liveLines);
                        warningsFrom = lines.Count;
                        for (int i = s.WarningsFrom; i < s.Lines.Count; i++)
                            lines.Add(s.Lines[i]);
                    }

                    foreach (var w in liveWarnings)
                        lines.Add("! " + w);

                    var error = lastError;
                    if (error != null)
                        lines.Add("! " + error);

                    renderer.RenderStatus(graphics, client, lines, warningsFrom);
                }
            }
            catch (Exception ex)
            {
                ReportError("painting", ex);
            }
            finally
            {
                graphics.SetClip(previousClip);
            }
        }

        /// <summary>
        /// "Large trades: bubbles from 40 (auto NQ), 12 shown | sizes seen >=20: 340, >=40: 12, ... | biggest 87 sell @ 06:31:04".
        /// Counts every merged trade, shown or not, so the minimum can be set from what the instrument really trades.
        /// </summary>
        private string FormatLargeTradeStatus(LargeTradeAggregator a)
        {
            var c = CultureInfo.InvariantCulture;
            var counts = a.SizeCounts();
            var buckets = string.Join(", ", LargeTradeAggregator.SizeBuckets.Select((b, i) => string.Format(c, ">={0:0}: {1:N0}", b, counts[i])));
            var biggest = a.BiggestQuantity > 0
                ? string.Format(c, "biggest {0:N0} {1} @ {2}", a.BiggestQuantity,
                    a.BiggestSide == AggressorSide.Buy ? "buy" : a.BiggestSide == AggressorSide.Sell ? "sell" : "unknown side",
                    FormatEventTime(a.BiggestUtc))
                : "no trades yet";
            return string.Format(c, "Large trades: bubbles from {0:N0} ({1}), {2:N0} shown | sizes seen {3} | {4}",
                a.Settings.MinQuantity, largeTradeMinSource, a.LargeTradeCount, buckets, biggest);
        }

        private string FormatTimeSeconds(DateTime utc) => ToChartTime(utc).ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture);

        /// <summary>Time of day in the chart's time zone, for status text built on the processing thread; UTC if that fails.</summary>
        private string FormatEventTime(DateTime utc)
        {
            try
            {
                return ToChartTime(utc).ToString("HH:mm:ss", CultureInfo.InvariantCulture);
            }
            catch
            {
                return utc.ToString("HH:mm:ss", CultureInfo.InvariantCulture) + " UTC";
            }
        }

        private DateTime ToChartTime(DateTime utc)
        {
            var timeUtils = Core.Instance.TimeUtils;
            var chartZone = CurrentChart?.CurrentTimeZone;
            return chartZone.HasValue && !chartZone.Value.IsEmpty
                ? timeUtils.ConvertFromUTCToTimeZone(utc, chartZone.Value)
                : timeUtils.ConvertFromUTCToSelectedTimeZone(utc);
        }

        private string FormatTime(DateTime utc)
        {
            var timeUtils = Core.Instance.TimeUtils;
            var chartZone = CurrentChart?.CurrentTimeZone;
            DateTime local = chartZone.HasValue && !chartZone.Value.IsEmpty
                ? timeUtils.ConvertFromUTCToTimeZone(utc, chartZone.Value)
                : timeUtils.ConvertFromUTCToSelectedTimeZone(utc);
            return local.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
        }
    }
}
