using System;
using HVNAbsorptionDetector.Configuration;

namespace HVNAbsorptionDetector.Absorption
{
    /// <summary>Expected direction of the move after absorption.</summary>
    public enum AbsorptionSignalDirection
    {
        /// <summary>Aggressive selling absorbed; price is expected to move up.</summary>
        Bullish = 0,

        /// <summary>Aggressive buying absorbed; price is expected to move down.</summary>
        Bearish = 1,
    }

    public enum AbsorptionSignalType
    {
        BullishAbsorptionCandidate = 0,
        BearishAbsorptionCandidate = 1,
        BullishRejectionConfirmed = 2,
        BearishRejectionConfirmed = 3,
    }

    /// <summary>States of one HVN interaction (see README §15.4 for the transition rules).</summary>
    public enum AbsorptionInteractionState
    {
        /// <summary>Price revisited an established HVN; trades are being observed.</summary>
        Monitoring = 0,
        BullishCandidate = 1,
        BearishCandidate = 2,
        BullishConfirmed = 3,
        BearishConfirmed = 4,

        /// <summary>The candidate no longer qualifies (opposite break, zone retired, data-quality failure).</summary>
        Invalidated = 5,

        /// <summary>The candidate exceeded its maximum lifetime without confirmation.</summary>
        Expired = 6,

        /// <summary>The interaction closed without a candidate (price left, timeout, zone retired, data-quality failure).</summary>
        Ended = 7,
    }

    /// <summary>Side from which price approached the zone before the revisit.</summary>
    public enum ApproachDirection
    {
        FromBelow = 0,
        FromAbove = 1,
    }

    /// <summary>Why an interaction or a candidate was closed.</summary>
    public enum AbsorptionCloseReason
    {
        None = 0,

        /// <summary>Monitoring: price traded beyond the exit distance without a candidate.</summary>
        ExitedZone = 1,

        /// <summary>Monitoring: MaxInteractionDuration elapsed without a candidate.</summary>
        InteractionTimeout = 2,

        /// <summary>The zone was retired (or its retirement is pending) during the interaction.</summary>
        ZoneRetired = 3,

        /// <summary>Stale trade, data gap or reported data loss.</summary>
        DataQuality = 4,

        Confirmed = 5,

        /// <summary>Candidate: price broke through the opposite side of the zone.</summary>
        OppositeBreak = 6,

        /// <summary>Candidate: MaxCandidateLifetime elapsed.</summary>
        CandidateExpired = 7,
    }

    /// <summary>Why the detector did or did not see absorption in an observation (first failing rule).</summary>
    public enum AbsorptionCheck
    {
        Passed = 0,
        NoTrades = 1,
        ObservationTooShort = 2,
        InsufficientVolume = 3,
        BaselineUnavailable = 4,
        InsufficientCoverage = 5,
        InsufficientRelativeVolume = 6,
        NoDirectionalImbalance = 7,
        InsufficientAggressiveVolume = 8,
        ExcessivePriceProgress = 9,
    }

    /// <summary>Why a rejection (revisit that left on the side it came from) did or did not qualify (first failing rule).</summary>
    public enum RejectionCheck
    {
        Passed = 0,
        TooLongInZone = 1,
        InsufficientVolume = 2,
        InsufficientCoverage = 3,
        InsufficientAggressiveVolume = 4,
    }

    /// <summary>Base of every engine output. Immutable; <see cref="EventSequence"/> is the emission order (1, 2, 3, ...).</summary>
    public abstract record AbsorptionEvent
    {
        public long EventSequence { get; init; }

        /// <summary>Market time the event refers to (trade time, or bar close time for bar confirmations).</summary>
        public DateTime TimestampUtc { get; init; }

        public string InteractionId { get; init; } = string.Empty;

        public string ZoneId { get; init; } = string.Empty;

        public string InstrumentId { get; init; } = string.Empty;
    }

    /// <summary>Price revisited an established HVN from outside: monitoring begins (zone frozen by the tracker).</summary>
    public sealed record InteractionStartedEvent : AbsorptionEvent
    {
        public ApproachDirection Approach { get; init; }
        public long EntryTick { get; init; }
        public double EntryPrice { get; init; }
        public long ZoneLowerTick { get; init; }
        public long ZoneUpperTick { get; init; }

        /// <summary>Baseline volume rate (per second) frozen at the start; NaN while the baseline is still warming up.</summary>
        public double BaselineVolumePerSecond { get; init; }
    }

    /// <summary>The interaction is closed; the zone is released to the tracker and may be revisited again.</summary>
    public sealed record InteractionEndedEvent : AbsorptionEvent
    {
        public AbsorptionInteractionState FinalState { get; init; }
        public AbsorptionCloseReason Reason { get; init; }
        public string Detail { get; init; } = string.Empty;

        /// <summary>
        /// The detector's most recent verdict for this interaction: the first rule that failed (for an interaction that ended
        /// without a candidate), or <see cref="AbsorptionCheck.Passed"/> when it produced one.
        /// </summary>
        public AbsorptionCheck LastCheck { get; init; }

        /// <summary>The detector's measurements at that last evaluation; null when no trade was observed.</summary>
        public AbsorptionMetrics? LastMetrics { get; init; }

        /// <summary>
        /// For <see cref="AbsorptionCloseReason.ExitedZone"/>: true when price left on the side it came from (rejected by the
        /// zone), false when it went through to the other side. Null for every other reason.
        /// </summary>
        public bool? ExitedTowardApproach { get; init; }

        /// <summary>Result of the rejection rules; null when they were not evaluated (not a rejection exit, or disabled).</summary>
        public RejectionCheck? RejectionCheck { get; init; }

        /// <summary>Id of the <see cref="RejectionSignal"/> this interaction produced, if any.</summary>
        public string? RejectionSignalId { get; init; }
    }

    /// <summary>
    /// Early signal: aggressive volume on one side made little price progress at an established HVN. A potential setup,
    /// not a confirmed entry. Never modified after emission; confirmation is a separate event.
    /// </summary>
    public sealed record AbsorptionCandidate : AbsorptionEvent
    {
        public string SignalId { get; init; } = string.Empty;
        public AbsorptionSignalType SignalType { get; init; }
        public AbsorptionSignalDirection Direction { get; init; }

        /// <summary>Price/tick of the trade that completed the conditions.</summary>
        public double ReferencePrice { get; init; }
        public long ReferenceTick { get; init; }

        public double ZoneLowerPrice { get; init; }
        public double ZoneUpperPrice { get; init; }
        public long ZoneLowerTick { get; init; }
        public long ZoneUpperTick { get; init; }
        public ApproachDirection Approach { get; init; }

        public double BuyVolume { get; init; }
        public double SellVolume { get; init; }
        public double UnknownVolume { get; init; }
        public double TotalVolume { get; init; }

        /// <summary>Buy - Sell (unknown volume excluded).</summary>
        public double Delta { get; init; }

        /// <summary>(Buy + Sell) / Total of the observation.</summary>
        public double AggressorCoverage { get; init; }

        /// <summary>Delta / (Buy + Sell).</summary>
        public double DeltaImbalance { get; init; }

        public double RelativeVolume { get; init; }
        public double BaselineVolumePerSecond { get; init; }

        /// <summary>Progress in the aggressive direction (up for bearish, down for bullish), in ticks.</summary>
        public long PriceProgressTicks { get; init; }

        public long ObservationTradeCount { get; init; }
        public DateTime InteractionStartUtc { get; init; }
        public DateTime ObservationStartUtc { get; init; }

        /// <summary>Length of the evaluated observation (time at the zone, capped at the observation window).</summary>
        public TimeSpan ObservationDuration { get; init; }

        public string Reason { get; init; } = string.Empty;

        /// <summary>The exact settings that produced the signal.</summary>
        public AbsorptionDetectorSettings Settings { get; init; } = AbsorptionDetectorSettings.Es();
    }

    /// <summary>Confirmed rejection: price moved away from the HVN in the expected direction after a candidate.</summary>
    public sealed record ConfirmedAbsorptionSignal : AbsorptionEvent
    {
        public string SignalId { get; init; } = string.Empty;
        public string CandidateSignalId { get; init; } = string.Empty;
        public AbsorptionSignalType SignalType { get; init; }
        public AbsorptionSignalDirection Direction { get; init; }
        public DateTime CandidateTimestampUtc { get; init; }
        public double ConfirmationPrice { get; init; }
        public long ConfirmationTick { get; init; }

        /// <summary>Ticks beyond the zone boundary in the confirming direction (upper for bullish, lower for bearish).</summary>
        public long DistanceFromZoneTicks { get; init; }

        public TimeSpan ElapsedSinceCandidate { get; init; }

        /// <summary>True when confirmed by a completed bar's close, false for the tick-distance method.</summary>
        public bool ConfirmedByCompletedBar { get; init; }
    }

    /// <summary>A candidate ended without confirmation (invalidated or expired).</summary>
    public sealed record AbsorptionCandidateClosed : AbsorptionEvent
    {
        public string CandidateSignalId { get; init; } = string.Empty;
        public AbsorptionSignalDirection Direction { get; init; }

        /// <summary><see cref="AbsorptionInteractionState.Invalidated"/> or <see cref="AbsorptionInteractionState.Expired"/>.</summary>
        public AbsorptionInteractionState FinalState { get; init; }

        public AbsorptionCloseReason Reason { get; init; }
        public long PriceTick { get; init; }
        public string Detail { get; init; } = string.Empty;
    }

    /// <summary>
    /// Rejection: price revisited an established HVN, met aggressive volume pushing into it, and left again on the side it
    /// came from (beyond the exit distance) before any absorption candidate. Decided on the exiting trade from trades up to
    /// it only. A separate signal from absorption; it has no confirmation stage (the exit is the price reaction).
    /// </summary>
    public sealed record RejectionSignal : AbsorptionEvent
    {
        public string SignalId { get; init; } = string.Empty;

        /// <summary>Bearish when a revisit from below was pushed back down; bullish when one from above was pushed back up.</summary>
        public AbsorptionSignalDirection Direction { get; init; }

        public ApproachDirection Approach { get; init; }
        public DateTime EntryTimeUtc { get; init; }
        public double EntryPrice { get; init; }

        /// <summary>Price of the trade that left the zone (the signal's trade).</summary>
        public double ExitPrice { get; init; }

        /// <summary>Furthest price reached into (or through) the zone from the approach side.</summary>
        public double ExtremePrice { get; init; }

        /// <summary>Ticks from the approach-side zone edge to <see cref="ExtremePrice"/> (0 = touched the edge).</summary>
        public long PenetrationTicks { get; init; }

        public double ZoneLowerPrice { get; init; }
        public double ZoneUpperPrice { get; init; }
        public long ZoneLowerTick { get; init; }
        public long ZoneUpperTick { get; init; }
        public TimeSpan TimeInZone { get; init; }
        public double BuyVolume { get; init; }
        public double SellVolume { get; init; }
        public double UnknownVolume { get; init; }
        public double TotalVolume { get; init; }
        public double Delta { get; init; }

        /// <summary>Aggressive volume pushing into the zone: buy volume from below, sell volume from above.</summary>
        public double AggressiveVolumeIntoZone { get; init; }

        public double AggressorCoverage { get; init; }

        /// <summary>Informational: volume rate against the baseline (NaN while the baseline is warming up). Not a rule.</summary>
        public double RelativeVolume { get; init; }

        public string Reason { get; init; } = string.Empty;
    }
}
