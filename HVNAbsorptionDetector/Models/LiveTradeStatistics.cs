using System;
using System.Collections.Generic;
using System.Globalization;
using HVNAbsorptionDetector.Data;

namespace HVNAbsorptionDetector.Models
{
    /// <summary>Coverage thresholds that turn a classified-volume share into a <see cref="CapabilityStatus"/>.</summary>
    public sealed class CapabilityThresholds
    {
        public static readonly CapabilityThresholds Default = new CapabilityThresholds();

        /// <summary>Coverage at or above this is AVAILABLE.</summary>
        public double AvailableCoverage { get; init; } = DataCapabilityReport.AvailableCoverage;

        /// <summary>Coverage below this is UNAVAILABLE.</summary>
        public double UnavailableCoverage { get; init; } = DataCapabilityReport.UnavailableCoverage;

        /// <summary>Live trades needed before the live status leaves UNKNOWN.</summary>
        public int MinimumLiveTrades { get; init; } = 20;

        public CapabilityStatus Classify(double coverage)
        {
            if (coverage >= AvailableCoverage) return CapabilityStatus.Available;
            if (coverage < UnavailableCoverage) return CapabilityStatus.Unavailable;
            return CapabilityStatus.Partial;
        }
    }

    /// <summary>Whether live trades can be expected, independent of their aggressor quality.</summary>
    public enum LiveFeedState
    {
        /// <summary>Live trade processing is switched off in the settings.</summary>
        Disabled = 0,

        /// <summary>The indicator is not subscribed to Symbol.NewLast (not initialised, or removed).</summary>
        NotSubscribed = 1,

        /// <summary>The symbol's connection is not connected. No trades can arrive.</summary>
        Disconnected = 2,

        /// <summary>Subscribed and connected (or connection state unknown), but no trade has arrived yet.</summary>
        WaitingForTrades = 3,

        /// <summary>At least one trade has been received.</summary>
        Receiving = 4,
    }

    /// <summary>
    /// Immutable snapshot of live (trade-level) data quality. Kept separate from the historical (bar-level)
    /// statistics of <see cref="DataCapabilityReport"/>, and the two are never summed.
    /// </summary>
    public sealed class LiveTradeStatistics
    {
        public static readonly LiveTradeStatistics Empty = new LiveTradeStatistics();

        // ---- callback side
        public long TradesReceived { get; init; }
        public long ValidTrades { get; init; }
        public long InvalidTrades { get; init; }
        public long InvalidPriceTrades { get; init; }
        public long InvalidQuantityTrades { get; init; }
        public long InvalidTimestampTrades { get; init; }
        public long QueueOverflows { get; init; }
        public long UnrecognizedAggressorFlags { get; init; }
        public long LocalKindTimestamps { get; init; }
        public long OffGridPrices { get; init; }
        public long CallbackErrors { get; init; }
        public DateTime? LastReceivedTimestampUtc { get; init; }

        // ---- processor side (after deduplication)
        public long ProcessedTrades { get; init; }
        public long BuyTrades { get; init; }
        public long SellTrades { get; init; }
        public long UnknownTrades { get; init; }
        public double TotalVolume { get; init; }
        public double BuyVolume { get; init; }
        public double SellVolume { get; init; }
        public double UnknownVolume { get; init; }
        public double ClassifiedVolume => BuyVolume + SellVolume;
        public double Delta => BuyVolume - SellVolume;
        public double AggressorCoverage => TotalVolume > 0 ? Math.Min(1.0, ClassifiedVolume / TotalVolume) : 0.0;
        public long DuplicateTrades { get; init; }
        public long TradesWithoutId { get; init; }
        public long OutOfOrderTrades { get; init; }
        public TimeSpan MaxLateness { get; init; }
        public long LateBeyondAllWindows { get; init; }
        public long WindowEvictions { get; init; }
        public long SequenceViolations { get; init; }
        public DateTime? LastProcessedTimestampUtc { get; init; }

        // ---- queue / lag
        public int QueueDepth { get; init; }
        public int QueueCapacity { get; init; }
        public int QueueHighWaterMark { get; init; }

        /// <summary>Receive-to-process delay of the oldest trade in the most recent drain (local clock).</summary>
        public TimeSpan LastProcessingLag { get; init; }
        public TimeSpan MaxProcessingLag { get; init; }

        public IReadOnlyList<TradeWindowStats> Windows { get; init; } = Array.Empty<TradeWindowStats>();

        public static LiveTradeStatistics From(
            TradeIngestCounters ingest,
            TradeProcessorStatistics processor,
            OrderFlowTotals totals,
            IReadOnlyList<TradeWindowStats> windows,
            int queueDepth,
            int queueCapacity,
            int queueHighWaterMark,
            TimeSpan lastProcessingLag,
            TimeSpan maxProcessingLag)
        {
            if (ingest == null) throw new ArgumentNullException(nameof(ingest));
            if (processor == null) throw new ArgumentNullException(nameof(processor));

            return new LiveTradeStatistics
            {
                TradesReceived = ingest.Received,
                ValidTrades = ingest.Valid,
                InvalidTrades = ingest.Invalid,
                InvalidPriceTrades = ingest.InvalidPrice,
                InvalidQuantityTrades = ingest.InvalidQuantity,
                InvalidTimestampTrades = ingest.InvalidTimestamp,
                QueueOverflows = ingest.QueueOverflows,
                UnrecognizedAggressorFlags = ingest.UnrecognizedAggressorFlags,
                LocalKindTimestamps = ingest.LocalKindTimestamps,
                OffGridPrices = ingest.OffGridPrices,
                CallbackErrors = ingest.CallbackErrors,
                LastReceivedTimestampUtc = ingest.LastReceivedTimestampUtc,

                ProcessedTrades = processor.AcceptedTrades,
                BuyTrades = totals.BuyTradeCount,
                SellTrades = totals.SellTradeCount,
                UnknownTrades = totals.UnknownTradeCount,
                TotalVolume = totals.TotalVolume,
                BuyVolume = totals.BuyVolume,
                SellVolume = totals.SellVolume,
                UnknownVolume = totals.UnknownVolume,
                DuplicateTrades = processor.DuplicateTrades,
                TradesWithoutId = processor.TradesWithoutId,
                OutOfOrderTrades = processor.OutOfOrderTrades,
                MaxLateness = processor.MaxLateness,
                LateBeyondAllWindows = processor.LateBeyondAllWindows,
                WindowEvictions = processor.WindowEvictions,
                SequenceViolations = processor.SequenceViolations,
                LastProcessedTimestampUtc = processor.LastProcessedTimestampUtc,

                QueueDepth = queueDepth,
                QueueCapacity = queueCapacity,
                QueueHighWaterMark = queueHighWaterMark,
                LastProcessingLag = lastProcessingLag,
                MaxProcessingLag = maxProcessingLag,
                Windows = windows ?? Array.Empty<TradeWindowStats>(),
            };
        }

        /// <summary>
        /// UNKNOWN until <see cref="CapabilityThresholds.MinimumLiveTrades"/> trades with positive volume were processed;
        /// then AVAILABLE / PARTIAL / UNAVAILABLE by classified share of volume.
        /// </summary>
        public CapabilityStatus GetAggressorStatus(CapabilityThresholds thresholds)
        {
            if (thresholds == null) throw new ArgumentNullException(nameof(thresholds));
            if (ProcessedTrades < thresholds.MinimumLiveTrades || TotalVolume <= 0)
                return CapabilityStatus.Unknown;
            return thresholds.Classify(AggressorCoverage);
        }

        /// <summary>
        /// Separates "cannot receive" from "nothing traded yet". <paramref name="connected"/> is the connection state
        /// (null = unknown). A disconnected feed is reported as such even if trades arrived earlier.
        /// </summary>
        public static LiveFeedState DetermineFeedState(bool enabled, bool subscribed, bool? connected, long tradesReceived)
        {
            if (!enabled) return LiveFeedState.Disabled;
            if (!subscribed) return LiveFeedState.NotSubscribed;
            if (connected == false) return LiveFeedState.Disconnected;
            return tradesReceived > 0 ? LiveFeedState.Receiving : LiveFeedState.WaitingForTrades;
        }

        public string AggressorSummary(CapabilityThresholds thresholds)
        {
            var c = CultureInfo.InvariantCulture;
            string pct = (AggressorCoverage * 100).ToString("0.0", c);
            switch (GetAggressorStatus(thresholds))
            {
                case CapabilityStatus.Available:
                    return $"Live bid/ask (aggressor): AVAILABLE ({pct}% of volume classified)";
                case CapabilityStatus.Partial:
                    return $"Live bid/ask (aggressor): PARTIAL ({pct}% of volume classified) - unknown volume is excluded from delta";
                case CapabilityStatus.Unavailable:
                    return $"Live bid/ask (aggressor): UNAVAILABLE ({pct}% classified) - provider sends no aggressor side; delta is not meaningful";
                default:
                    return string.Format(c, "Live bid/ask (aggressor): UNKNOWN ({0} of {1} trades needed)", ProcessedTrades, thresholds.MinimumLiveTrades);
            }
        }

        /// <summary>Degraded or suspicious live data conditions. Empty when nothing is wrong.</summary>
        public IReadOnlyList<string> GetWarnings(CapabilityThresholds thresholds)
        {
            var c = CultureInfo.InvariantCulture;
            var w = new List<string>();
            var status = GetAggressorStatus(thresholds);
            if (status == CapabilityStatus.Partial || status == CapabilityStatus.Unavailable)
                w.Add(AggressorSummary(thresholds));
            if (QueueOverflows > 0)
                w.Add(string.Format(c, "{0} live trade(s) dropped: trade queue full (capacity {1}) - live aggregates are incomplete", QueueOverflows, QueueCapacity));
            if (WindowEvictions > 0)
                w.Add(string.Format(c, "{0} trade(s) evicted early from rolling windows (window entry limit reached)", WindowEvictions));
            if (InvalidTrades > 0)
                w.Add(string.Format(c, "{0} invalid live trade(s) rejected (price {1}, quantity {2}, timestamp {3})", InvalidTrades, InvalidPriceTrades, InvalidQuantityTrades, InvalidTimestampTrades));
            if (DuplicateTrades > 0)
            {
                double share = TradesReceived > 0 ? (double)DuplicateTrades / TradesReceived : 0;
                w.Add(share > 0.05
                    ? string.Format(c, "{0} live trade(s) ({1:0.0}%) rejected as duplicate trade ids - provider ids may not be unique", DuplicateTrades, share * 100)
                    : string.Format(c, "{0} duplicate live trade(s) ignored (repeated trade id)", DuplicateTrades));
            }
            if (OutOfOrderTrades > 0)
                w.Add(string.Format(c, "{0} out-of-order live trade(s) (max {1:0} ms late)", OutOfOrderTrades, MaxLateness.TotalMilliseconds));
            if (UnrecognizedAggressorFlags > 0)
                w.Add(string.Format(c, "{0} live trade(s) had an unrecognised aggressor flag (treated as unknown)", UnrecognizedAggressorFlags));
            if (LocalKindTimestamps > 0)
                w.Add(string.Format(c, "{0} live trade timestamp(s) were marked Local time; read as UTC as Quantower does", LocalKindTimestamps));
            if (SequenceViolations > 0)
                w.Add(string.Format(c, "{0} live trade sequence violation(s) - arrival order was not preserved", SequenceViolations));
            if (CallbackErrors > 0)
                w.Add(string.Format(c, "{0} error(s) while reading live trades", CallbackErrors));
            return w;
        }
    }
}
