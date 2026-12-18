using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using HVNAbsorptionDetector.Configuration;
using HVNAbsorptionDetector.Data;
using HVNAbsorptionDetector.Detection;
using HVNAbsorptionDetector.Models;

namespace HVNAbsorptionDetector.Absorption
{
    /// <summary>Read-only view of one open interaction.</summary>
    public sealed record AbsorptionInteractionSnapshot
    {
        public string InteractionId { get; init; } = string.Empty;
        public string ZoneId { get; init; } = string.Empty;
        public AbsorptionInteractionState State { get; init; }
        public ApproachDirection Approach { get; init; }
        public DateTime StartUtc { get; init; }
        public long ZoneLowerTick { get; init; }
        public long ZoneUpperTick { get; init; }

        /// <summary>Result of the most recent detector evaluation (Monitoring only).</summary>
        public AbsorptionCheck LastCheck { get; init; }

        public string? CandidateSignalId { get; init; }
    }

    /// <summary>Engine counters (a copy).</summary>
    public sealed class AbsorptionEngineStatistics
    {
        public long TradesProcessed { get; init; }
        public long ReplayedTradesIgnored { get; init; }
        public long InvalidTradesIgnored { get; init; }
        public long StaleTrades { get; init; }
        public long DataGaps { get; init; }
        public long DataQualityFailures { get; init; }
        public long InteractionsStarted { get; init; }
        public long InteractionsSkippedAtCapacity { get; init; }
        public long BeginInteractionFailures { get; init; }
        public long BullishCandidates { get; init; }
        public long BearishCandidates { get; init; }
        public long BullishRejections { get; init; }
        public long BearishRejections { get; init; }
        public long Confirmations { get; init; }
        public long Invalidations { get; init; }
        public long Expirations { get; init; }
        public long ObservationTruncations { get; init; }
        public long DroppedEvents { get; init; }
        public int OpenInteractions { get; init; }
        public int PendingCandidates { get; init; }
        public DateTime? ClockUtc { get; init; }
    }

    /// <summary>
    /// Task 003 absorption engine: finds revisits of ESTABLISHED HVN zones (Task 001 tracker), observes the live trades
    /// of each revisit (Task 002 <see cref="TradePrint"/>s), emits early absorption candidates through
    /// <see cref="AbsorptionDetector"/>, and confirms or closes them through <see cref="AbsorptionConfirmationEngine"/>.
    /// </summary>
    /// <remarks>
    /// <para>Deterministic and single-threaded: the same calls in the same order always produce the same events. The
    /// indicator calls it under its processing lock, from the trade drain (never from the market-data callback).</para>
    /// <para>Inferred absorption: the engine sees executed trades only. It does not observe passive orders, icebergs or
    /// liquidity replenishment.</para>
    /// <para>Per trade, in order: data-quality checks → clock advance (expiry, timeouts) → confirmation/invalidation of
    /// existing candidates (so the trade that creates a candidate can never confirm it) → zone refresh → open
    /// interactions → revisit detection.</para>
    /// </remarks>
    public sealed class AbsorptionEngine
    {
        private enum PriceSide { Unknown, Below, Inside, Above }

        private sealed class ZoneWatch
        {
            public ZoneWatch(HVNZone zone) { Zone = zone; }

            public HVNZone Zone;
            public PriceSide Side;
            public bool Armed;
            public ApproachDirection Approach;
            public Interaction? Active;
        }

        private sealed class Interaction
        {
            public Interaction(string id, ZoneWatch watch, HVNZone zone, ApproachDirection approach, DateTime startUtc, double baseline, AbsorptionObservation observation)
            {
                Id = id;
                Watch = watch;
                Zone = zone;
                Approach = approach;
                StartUtc = startUtc;
                Baseline = baseline;
                Observation = observation;
            }

            public readonly string Id;
            public readonly ZoneWatch Watch;
            public readonly HVNZone Zone;           // frozen snapshot from HVNZoneTracker.BeginInteraction
            public readonly ApproachDirection Approach;
            public readonly DateTime StartUtc;
            public readonly double Baseline;        // raw baseline volume/s at the start, NaN while warming up
            public AbsorptionObservation? Observation;
            public AbsorptionInteractionState State = AbsorptionInteractionState.Monitoring;
            public AbsorptionCheck LastCheck = AbsorptionCheck.NoTrades;
            public AbsorptionMetrics? LastMetrics;
            public bool? ExitedTowardApproach;
            public RejectionCheck? RejectionCheck;
            public string? RejectionSignalId;
            public long EntryTick;
            public double EntryPrice;
            public AbsorptionCandidate? Candidate;
        }

        private readonly HVNZoneTracker tracker;
        private readonly IOrderFlowQuery orderFlow;
        private readonly TickNormalizer normalizer;
        private readonly List<ZoneWatch> watches = new List<ZoneWatch>();
        private readonly List<Interaction> open = new List<Interaction>();
        private readonly Queue<AbsorptionEvent> events = new Queue<AbsorptionEvent>();
        private readonly List<CandidateResolution> resolutions = new List<CandidateResolution>();

        private bool zonesLoaded;
        private long zonesRevision;
        private bool hasClock;
        private long clockTicks;
        private bool hasTrade;
        private long firstTradeTicks;
        private long lastTradeTicks;
        private long lastTick;
        private long lastSequence;

        private long eventSequence, interactionSequence, candidateSequence, confirmationSequence, rejectionSequence, bullishRejections, bearishRejections;
        private long tradesProcessed, replayed, invalidInputs, stale, gaps, dataFailures, started, skippedCapacity, beginFailures;
        private long bullish, bearish, confirmations, invalidations, expirations, truncations, droppedEvents;

        public AbsorptionEngine(AbsorptionDetectorSettings settings, HVNZoneTracker tracker, IOrderFlowQuery orderFlow, TickNormalizer normalizer, string instrumentId)
        {
            if (settings == null) throw new ArgumentNullException(nameof(settings));
            this.tracker = tracker ?? throw new ArgumentNullException(nameof(tracker));
            this.orderFlow = orderFlow ?? throw new ArgumentNullException(nameof(orderFlow));
            this.normalizer = normalizer ?? throw new ArgumentNullException(nameof(normalizer));

            Settings = settings.Normalized();
            if (!orderFlow.Windows.Contains(Settings.BaselineWindow))
                throw new ArgumentException(
                    $"BaselineWindow {Settings.BaselineWindow} is not a window of the trade processor ({string.Join(", ", orderFlow.Windows)}).", nameof(settings));

            InstrumentId = instrumentId ?? string.Empty;
            Detector = new AbsorptionDetector(Settings);
            Confirmation = new AbsorptionConfirmationEngine(Settings);
        }

        public AbsorptionDetectorSettings Settings { get; }
        public AbsorptionDetector Detector { get; }
        public AbsorptionConfirmationEngine Confirmation { get; }
        public string InstrumentId { get; }

        public DateTime? ClockUtc => hasClock ? new DateTime(clockTicks, DateTimeKind.Utc) : (DateTime?)null;

        public int PendingEventCount => events.Count;

        public AbsorptionEngineStatistics Statistics => new AbsorptionEngineStatistics
        {
            TradesProcessed = tradesProcessed,
            ReplayedTradesIgnored = replayed,
            InvalidTradesIgnored = invalidInputs,
            StaleTrades = stale,
            DataGaps = gaps,
            DataQualityFailures = dataFailures,
            InteractionsStarted = started,
            InteractionsSkippedAtCapacity = skippedCapacity,
            BeginInteractionFailures = beginFailures,
            BullishCandidates = bullish,
            BearishCandidates = bearish,
            BullishRejections = bullishRejections,
            BearishRejections = bearishRejections,
            Confirmations = confirmations,
            Invalidations = invalidations,
            Expirations = expirations,
            ObservationTruncations = truncations,
            DroppedEvents = droppedEvents,
            OpenInteractions = open.Count,
            PendingCandidates = Confirmation.PendingCount,
            ClockUtc = ClockUtc,
        };

        /// <summary>Returns and clears the events emitted since the last call, in emission order.</summary>
        public IReadOnlyList<AbsorptionEvent> DrainEvents()
        {
            var result = events.ToArray();
            events.Clear();
            return result;
        }

        public IReadOnlyList<AbsorptionInteractionSnapshot> GetOpenInteractions()
            => open.Select(i => new AbsorptionInteractionSnapshot
            {
                InteractionId = i.Id,
                ZoneId = i.Zone.Id,
                State = i.State,
                Approach = i.Approach,
                StartUtc = i.StartUtc,
                ZoneLowerTick = i.Zone.LowerTick,
                ZoneUpperTick = i.Zone.UpperTick,
                LastCheck = i.LastCheck,
                CandidateSignalId = i.Candidate?.SignalId,
            }).ToArray();

        // ------------------------------------------------------------------ Inputs
        /// <summary>
        /// Processes one live trade. Feed only trades the Task 002 processor accepted (not duplicates), in arrival order.
        /// Trades whose sequence number is not greater than the last one are ignored (no double counting on replay).
        /// </summary>
        public void OnTrade(in TradePrint trade)
        {
            if (!(trade.Quantity > 0) || double.IsInfinity(trade.Quantity) || trade.TimestampUtc.Ticks == 0)
            {
                invalidInputs++;
                return;
            }

            if (trade.SequenceNumber > 0)
            {
                if (trade.SequenceNumber <= lastSequence)
                {
                    replayed++;
                    return;
                }

                lastSequence = trade.SequenceNumber;
            }

            long ts = trade.TimestampUtc.Ticks;
            if (hasClock && ts < clockTicks)
            {
                long late = clockTicks - ts;
                if (late > Settings.MaxTradeLateness.Ticks)
                {
                    stale++;
                    FailDataQuality(Clock, string.Format(CultureInfo.InvariantCulture, "stale trade ({0:0} ms behind the engine clock)", TimeSpan.FromTicks(late).TotalMilliseconds));
                    return; // excluded from observation, confirmation and arming
                }

                ts = clockTicks; // small lateness: processed at the clock time, deterministically
            }

            if (hasTrade && ts - lastTradeTicks > Settings.MaxTradeGap.Ticks)
            {
                gaps++;
                AdvanceClock(ts); // expiries that fell inside the gap are facts of time alone
                FailDataQuality(new DateTime(ts, DateTimeKind.Utc), string.Format(CultureInfo.InvariantCulture,
                    "data gap of {0:0.#} s between trades", TimeSpan.FromTicks(ts - lastTradeTicks).TotalSeconds));
            }

            if (!hasTrade)
            {
                hasTrade = true;
                firstTradeTicks = ts;
            }

            lastTradeTicks = ts;
            lastTick = trade.TickIndex;
            tradesProcessed++;

            AdvanceClock(ts);
            var now = Clock;

            // 1. Existing candidates first: a trade can only confirm/invalidate candidates created before it.
            resolutions.Clear();
            Confirmation.OnPrice(trade.TickIndex, now, resolutions);
            ApplyResolutions(resolutions, now);

            // 2. Zone changes from completed bars.
            RefreshZones(now);

            // 3. Open interactions and revisit detection, in zone-id order.
            for (int i = 0; i < watches.Count; i++)
            {
                var w = watches[i];
                if (w.Active != null)
                {
                    if (w.Active.State == AbsorptionInteractionState.Monitoring)
                        UpdateMonitoring(w.Active, in trade, now);
                    continue;
                }

                UpdateWatch(w, in trade, now);
            }
        }

        /// <summary>
        /// A completed bar (close time, close price). Used only for completed-bar confirmation; it never moves the engine
        /// clock and never adds volume. Bars must close after a candidate to confirm it.
        /// </summary>
        public void OnCompletedBar(DateTime closeTimeUtc, double closePrice)
        {
            if (!Settings.CompletedBarConfirmation || Confirmation.PendingCount == 0)
                return;
            if (double.IsNaN(closePrice) || double.IsInfinity(closePrice))
                return;

            resolutions.Clear();
            var close = DateTime.SpecifyKind(closeTimeUtc, DateTimeKind.Utc);
            Confirmation.OnCompletedBar(close, normalizer.ToTick(closePrice), resolutions);
            ApplyResolutions(resolutions, close);
        }

        /// <summary>Moves the clock forward without a trade (quiet market): expires candidates and times out interactions.</summary>
        public void AdvanceTime(DateTime nowUtc)
        {
            if (hasClock && nowUtc.Ticks <= clockTicks)
                return;
            AdvanceClock(nowUtc.Ticks);
        }

        /// <summary>
        /// Reports that trades were lost or rejected upstream (queue overflow, invalid trades). Every open interaction
        /// is closed without a signal: monitoring ends, candidates are invalidated.
        /// </summary>
        public void ReportDataLoss(string reason)
        {
            FailDataQuality(Clock, "data loss: " + (reason ?? "unspecified"));
        }

        // ------------------------------------------------------------------ Clock
        private DateTime Clock => new DateTime(clockTicks, DateTimeKind.Utc);

        private void AdvanceClock(long ticks)
        {
            if (!hasClock || ticks > clockTicks)
            {
                clockTicks = ticks;
                hasClock = true;
            }

            var now = Clock;
            resolutions.Clear();
            Confirmation.Expire(now, resolutions);
            ApplyResolutions(resolutions, now);

            for (int i = open.Count - 1; i >= 0; i--)
            {
                var it = open[i];
                if (it.State == AbsorptionInteractionState.Monitoring && now - it.StartUtc >= Settings.MaxInteractionDuration)
                {
                    EndInteraction(it, AbsorptionInteractionState.Ended, AbsorptionCloseReason.InteractionTimeout,
                        $"no candidate within {Settings.MaxInteractionDuration.TotalSeconds:0} s", now);
                }
            }
        }

        // ------------------------------------------------------------------ Zones and revisits
        private void RefreshZones(DateTime now)
        {
            if (zonesLoaded && tracker.Revision == zonesRevision)
                return;
            zonesLoaded = true;
            zonesRevision = tracker.Revision;

            var established = new Dictionary<string, HVNZone>(StringComparer.Ordinal);
            foreach (var z in tracker.GetActiveZones())
            {
                if (z.IsActive && z.IsEstablished && !tracker.IsRetirementPending(z.Id))
                    established[z.Id] = z;
            }

            // Interactions whose zone was retired (or whose retirement is pending) end now.
            for (int i = open.Count - 1; i >= 0; i--)
            {
                var it = open[i];
                if (!established.ContainsKey(it.Zone.Id))
                    FailInteraction(it, AbsorptionCloseReason.ZoneRetired, "the HVN zone was retired during the interaction", now);
            }

            var byId = watches.ToDictionary(w => w.Zone.Id, StringComparer.Ordinal);
            watches.Clear();
            foreach (var z in established.Values.OrderBy(z => z.Id, StringComparer.Ordinal))
            {
                if (byId.TryGetValue(z.Id, out var w))
                {
                    if (w.Active != null)
                    {
                        watches.Add(w); // zone frozen by the interaction; keep the snapshot
                        continue;
                    }

                    bool moved = w.Zone.LowerTick != z.LowerTick || w.Zone.UpperTick != z.UpperTick;
                    w.Zone = z;
                    if (moved)
                        Classify(w, reset: true);
                }
                else
                {
                    w = new ZoneWatch(z);
                    Classify(w, reset: true);
                }

                watches.Add(w);
            }
        }

        /// <summary>Sets the side of the last price relative to the zone. With <paramref name="reset"/>, arming is recomputed from scratch.</summary>
        private void Classify(ZoneWatch w, bool reset)
        {
            if (!hasTrade)
            {
                w.Side = PriceSide.Unknown;
                w.Armed = false;
                return;
            }

            if (reset)
                w.Armed = false;
            ApplyPrice(w, lastTick);
        }

        /// <summary>Arming rules for a zone without an interaction. Returns the side of <paramref name="tick"/>.</summary>
        private PriceSide ApplyPrice(ZoneWatch w, long tick)
        {
            var z = w.Zone;
            if (tick < z.LowerTick)
            {
                w.Side = PriceSide.Below;
                if (z.LowerTick - tick >= Settings.MinApproachDistanceTicks)
                {
                    w.Armed = true;
                    w.Approach = ApproachDirection.FromBelow;
                }
                else if (w.Armed && w.Approach != ApproachDirection.FromBelow)
                {
                    w.Armed = false; // crossed to the other side without a proper approach
                }
            }
            else if (tick > z.UpperTick)
            {
                w.Side = PriceSide.Above;
                if (tick - z.UpperTick >= Settings.MinApproachDistanceTicks)
                {
                    w.Armed = true;
                    w.Approach = ApproachDirection.FromAbove;
                }
                else if (w.Armed && w.Approach != ApproachDirection.FromAbove)
                {
                    w.Armed = false;
                }
            }
            else
            {
                w.Side = PriceSide.Inside;
            }

            return w.Side;
        }

        private void UpdateWatch(ZoneWatch w, in TradePrint trade, DateTime now)
        {
            bool wasArmed = w.Armed;
            if (ApplyPrice(w, trade.TickIndex) != PriceSide.Inside)
                return;

            w.Armed = false; // inside: either this is the revisit, or price was already here (not a revisit)
            if (!wasArmed || !w.Zone.IsEstablishedAsOf(now))
                return;

            if (open.Count >= Settings.MaxConcurrentInteractions)
            {
                skippedCapacity++;
                return;
            }

            StartInteraction(w, in trade, now);
        }

        private void StartInteraction(ZoneWatch w, in TradePrint trade, DateTime now)
        {
            ZoneInteraction locked;
            try
            {
                locked = tracker.BeginInteraction(w.Zone.Id, now);
            }
            catch (InvalidOperationException)
            {
                beginFailures++;
                return;
            }

            var zone = locked.ZoneSnapshot;
            double baseline = double.NaN;
            if (now.Ticks - firstTradeTicks >= Settings.BaselineWindow.Ticks)
                baseline = orderFlow.GetWindowStats(Settings.BaselineWindow).Totals.TotalVolume / Settings.BaselineWindow.TotalSeconds;

            var observation = new AbsorptionObservation(now, zone.LowerTick - Settings.ExitDistanceTicks, zone.UpperTick + Settings.ExitDistanceTicks, Settings.MaxObservationTrades);
            string id = "INT-" + (++interactionSequence).ToString("D6", CultureInfo.InvariantCulture);
            var it = new Interaction(id, w, zone, w.Approach, now, baseline, observation);
            it.EntryTick = trade.TickIndex;
            it.EntryPrice = trade.Price;
            w.Active = it;
            open.Add(it);
            started++;

            Emit(new InteractionStartedEvent
            {
                TimestampUtc = now,
                InteractionId = id,
                ZoneId = zone.Id,
                InstrumentId = InstrumentId,
                Approach = it.Approach,
                EntryTick = trade.TickIndex,
                EntryPrice = trade.Price,
                ZoneLowerTick = zone.LowerTick,
                ZoneUpperTick = zone.UpperTick,
                BaselineVolumePerSecond = baseline,
            });

            UpdateMonitoring(it, in trade, now); // the entering trade is part of the revisit
        }

        private void UpdateMonitoring(Interaction it, in TradePrint trade, DateTime now)
        {
            long tick = trade.TickIndex;
            var z = it.Zone;
            if (tick > z.UpperTick + Settings.ExitDistanceTicks || tick < z.LowerTick - Settings.ExitDistanceTicks)
            {
                bool exitedBelow = tick < z.LowerTick - Settings.ExitDistanceTicks;
                it.ExitedTowardApproach = exitedBelow == (it.Approach == ApproachDirection.FromBelow);
                if (it.ExitedTowardApproach == true && Settings.RejectionEnabled)
                    EvaluateRejection(it, in trade, now);
                EndInteraction(it, AbsorptionInteractionState.Ended, AbsorptionCloseReason.ExitedZone,
                    string.Format(CultureInfo.InvariantCulture, "price left the zone without absorption (last check: {0})", it.LastCheck), now);
                return;
            }

            var obs = it.Observation!;
            obs.ExpireThrough(now.Ticks - Settings.ObservationWindow.Ticks);
            long truncatedBefore = obs.TruncatedTrades;
            obs.TryAdd(now.Ticks, tick, trade.Quantity, trade.AggressorSide);
            truncations += obs.TruncatedTrades - truncatedBefore;

            var metrics = Detector.Measure(obs, now, it.Baseline);
            it.LastMetrics = metrics;
            it.LastCheck = Detector.Evaluate(in metrics, out var direction);
            if (it.LastCheck == AbsorptionCheck.Passed)
                EmitCandidate(it, in trade, in metrics, direction, now);
        }

        /// <summary>
        /// The revisit is leaving on the side it came from (the exiting trade is <paramref name="trade"/>). Measures the
        /// interaction's own trades up to, but not including, the exiting trade, and emits a <see cref="RejectionSignal"/>
        /// when the rejection rules pass. Uses nothing after <paramref name="now"/>.
        /// </summary>
        private void EvaluateRejection(Interaction it, in TradePrint trade, DateTime now)
        {
            var obs = it.Observation!;
            obs.ExpireThrough(now.Ticks - Settings.ObservationWindow.Ticks);
            var m = Detector.Measure(obs, now, it.Baseline);
            it.LastMetrics = m;
            it.RejectionCheck = Detector.EvaluateRejection(in m, it.Approach);
            if (it.RejectionCheck != RejectionCheck.Passed)
                return;

            var z = it.Zone;
            var f = m.Flow;
            bool fromBelow = it.Approach == ApproachDirection.FromBelow;
            var direction = fromBelow ? AbsorptionSignalDirection.Bearish : AbsorptionSignalDirection.Bullish;
            long extremeTick = fromBelow ? Math.Max(obs.HighTick, it.EntryTick) : Math.Min(obs.LowTick, it.EntryTick);
            long penetration = Math.Max(0, fromBelow ? extremeTick - z.LowerTick : z.UpperTick - extremeTick);
            double intoZone = fromBelow ? f.BuyVolume : f.SellVolume;
            string id = "ABS-R-" + (++rejectionSequence).ToString("D6", CultureInfo.InvariantCulture);
            it.RejectionSignalId = id;
            if (fromBelow) bearishRejections++; else bullishRejections++;

            Emit(new RejectionSignal
            {
                TimestampUtc = now,
                InteractionId = it.Id,
                ZoneId = z.Id,
                InstrumentId = InstrumentId,
                SignalId = id,
                Direction = direction,
                Approach = it.Approach,
                EntryTimeUtc = it.StartUtc,
                EntryPrice = it.EntryPrice,
                ExitPrice = trade.Price,
                ExtremePrice = normalizer.ToPrice(extremeTick),
                PenetrationTicks = penetration,
                ZoneLowerPrice = z.LowerPrice,
                ZoneUpperPrice = z.UpperPrice,
                ZoneLowerTick = z.LowerTick,
                ZoneUpperTick = z.UpperTick,
                TimeInZone = m.TimeAtZone,
                BuyVolume = f.BuyVolume,
                SellVolume = f.SellVolume,
                UnknownVolume = f.UnknownVolume,
                TotalVolume = f.TotalVolume,
                Delta = f.Delta,
                AggressiveVolumeIntoZone = intoZone,
                AggressorCoverage = f.AggressorCoverage,
                RelativeVolume = m.RelativeVolume,
                Reason = string.Format(CultureInfo.InvariantCulture,
                    "{0} rejection: entered from {1}, aggressive {2} {3:0.##} into the zone, {4} tick(s) in, left after {5:0.0} s at {6}",
                    fromBelow ? "Bearish" : "Bullish", fromBelow ? "below" : "above", fromBelow ? "buying" : "selling", intoZone,
                    penetration, m.TimeAtZone.TotalSeconds, trade.Price.ToString(CultureInfo.InvariantCulture)),
            });
        }

        private void EmitCandidate(Interaction it, in TradePrint trade, in AbsorptionMetrics m, AbsorptionSignalDirection direction, DateTime now)
        {
            bool isBearish = direction == AbsorptionSignalDirection.Bearish;
            var z = it.Zone;
            var f = m.Flow;
            var candidate = new AbsorptionCandidate
            {
                TimestampUtc = now,
                InteractionId = it.Id,
                ZoneId = z.Id,
                InstrumentId = InstrumentId,
                SignalId = "ABS-C-" + (++candidateSequence).ToString("D6", CultureInfo.InvariantCulture),
                SignalType = isBearish ? AbsorptionSignalType.BearishAbsorptionCandidate : AbsorptionSignalType.BullishAbsorptionCandidate,
                Direction = direction,
                ReferencePrice = trade.Price,
                ReferenceTick = trade.TickIndex,
                ZoneLowerPrice = z.LowerPrice,
                ZoneUpperPrice = z.UpperPrice,
                ZoneLowerTick = z.LowerTick,
                ZoneUpperTick = z.UpperTick,
                Approach = it.Approach,
                BuyVolume = f.BuyVolume,
                SellVolume = f.SellVolume,
                UnknownVolume = f.UnknownVolume,
                TotalVolume = f.TotalVolume,
                Delta = f.Delta,
                AggressorCoverage = f.AggressorCoverage,
                DeltaImbalance = m.DeltaImbalance,
                RelativeVolume = m.RelativeVolume,
                BaselineVolumePerSecond = m.BaselineVolumePerSecond,
                PriceProgressTicks = isBearish ? m.UpwardProgressTicks : m.DownwardProgressTicks,
                ObservationTradeCount = f.TradeCount,
                InteractionStartUtc = it.StartUtc,
                ObservationStartUtc = m.ObservationStartUtc,
                ObservationDuration = m.ObservationDuration,
                Reason = Detector.DescribePass(in m, direction) + " at zone " + z.Id,
                Settings = Settings,
            };

            Emit(candidate); // assigns EventSequence
            candidate = (AbsorptionCandidate)lastEmitted!;
            it.Candidate = candidate;
            it.State = isBearish ? AbsorptionInteractionState.BearishCandidate : AbsorptionInteractionState.BullishCandidate;
            it.Observation = null; // metrics are frozen in the candidate
            if (isBearish) bearish++; else bullish++;
            Confirmation.Track(candidate);
        }

        // ------------------------------------------------------------------ Resolution and closing
        private void ApplyResolutions(List<CandidateResolution> list, DateTime now)
        {
            var batch = list.ToArray();
            list.Clear();
            foreach (var r in batch)
            {
                var it = open.FirstOrDefault(x => x.Candidate != null && x.Candidate.SignalId == r.Candidate.SignalId);
                bool isBullish = r.Candidate.Direction == AbsorptionSignalDirection.Bullish;
                AbsorptionInteractionState final;

                if (r.Outcome == CandidateOutcome.Confirmed)
                {
                    confirmations++;
                    final = isBullish ? AbsorptionInteractionState.BullishConfirmed : AbsorptionInteractionState.BearishConfirmed;
                    Emit(new ConfirmedAbsorptionSignal
                    {
                        TimestampUtc = r.TimeUtc,
                        InteractionId = r.Candidate.InteractionId,
                        ZoneId = r.Candidate.ZoneId,
                        InstrumentId = InstrumentId,
                        SignalId = "ABS-X-" + (++confirmationSequence).ToString("D6", CultureInfo.InvariantCulture),
                        CandidateSignalId = r.Candidate.SignalId,
                        SignalType = isBullish ? AbsorptionSignalType.BullishRejectionConfirmed : AbsorptionSignalType.BearishRejectionConfirmed,
                        Direction = r.Candidate.Direction,
                        CandidateTimestampUtc = r.Candidate.TimestampUtc,
                        ConfirmationPrice = normalizer.ToPrice(r.Tick),
                        ConfirmationTick = r.Tick,
                        DistanceFromZoneTicks = r.DistanceFromZoneTicks,
                        ElapsedSinceCandidate = r.TimeUtc - r.Candidate.TimestampUtc,
                        ConfirmedByCompletedBar = r.ByCompletedBar,
                    });
                }
                else
                {
                    if (r.Outcome == CandidateOutcome.Expired) expirations++; else invalidations++;
                    final = r.Outcome == CandidateOutcome.Expired ? AbsorptionInteractionState.Expired : AbsorptionInteractionState.Invalidated;
                    Emit(new AbsorptionCandidateClosed
                    {
                        TimestampUtc = r.TimeUtc,
                        InteractionId = r.Candidate.InteractionId,
                        ZoneId = r.Candidate.ZoneId,
                        InstrumentId = InstrumentId,
                        CandidateSignalId = r.Candidate.SignalId,
                        Direction = r.Candidate.Direction,
                        FinalState = final,
                        Reason = r.Reason,
                        PriceTick = r.Tick,
                        Detail = r.Detail,
                    });
                }

                if (it != null)
                    EndInteraction(it, final, r.Reason, r.Detail, r.TimeUtc > now ? r.TimeUtc : now);
            }
        }

        /// <summary>Data-quality failure: every open interaction closes without a (further) signal.</summary>
        private void FailDataQuality(DateTime now, string detail)
        {
            dataFailures++;
            for (int i = open.Count - 1; i >= 0; i--)
                FailInteraction(open[i], AbsorptionCloseReason.DataQuality, detail, now);

            // Approaches seen before the failure are not trusted: a revisit must be observed again from fresh data.
            foreach (var w in watches)
            {
                w.Armed = false;
                w.Side = PriceSide.Unknown;
            }
        }

        /// <summary>Ends a monitoring interaction, or invalidates a candidate and then ends its interaction.</summary>
        private void FailInteraction(Interaction it, AbsorptionCloseReason reason, string detail, DateTime now)
        {
            if (it.State == AbsorptionInteractionState.Monitoring)
            {
                EndInteraction(it, AbsorptionInteractionState.Ended, reason, detail, now);
                return;
            }

            if (it.Candidate != null)
            {
                var invalidated = new List<CandidateResolution>(1);
                if (Confirmation.Invalidate(it.Candidate.SignalId, reason, detail, lastTick, now, invalidated))
                {
                    ApplyResolutions(invalidated, now);
                    return;
                }
            }

            EndInteraction(it, AbsorptionInteractionState.Invalidated, reason, detail, now);
        }

        private void EndInteraction(Interaction it, AbsorptionInteractionState final, AbsorptionCloseReason reason, string detail, DateTime now)
        {
            if (!open.Remove(it))
                return;

            it.State = final;
            it.Observation = null;
            try
            {
                tracker.EndInteraction(it.Zone.Id, now);
            }
            catch (InvalidOperationException)
            {
                // the zone is no longer tracked; nothing to release
            }

            Emit(new InteractionEndedEvent
            {
                TimestampUtc = now,
                InteractionId = it.Id,
                ZoneId = it.Zone.Id,
                InstrumentId = InstrumentId,
                FinalState = final,
                Reason = reason,
                Detail = detail,
                LastCheck = it.LastCheck,
                LastMetrics = it.LastMetrics,
                ExitedTowardApproach = it.ExitedTowardApproach,
                RejectionCheck = it.RejectionCheck,
                RejectionSignalId = it.RejectionSignalId,
            });

            // The zone may be revisited again: re-arm only from a proper approach outside it.
            var w = it.Watch;
            w.Active = null;
            Classify(w, reset: true);
        }

        // ------------------------------------------------------------------ Events
        private AbsorptionEvent? lastEmitted;

        private void Emit(AbsorptionEvent e)
        {
            e = e with { EventSequence = ++eventSequence };
            lastEmitted = e;
            if (events.Count >= Settings.MaxPendingEvents)
            {
                events.Dequeue();
                droppedEvents++;
            }

            events.Enqueue(e);
        }
    }
}
