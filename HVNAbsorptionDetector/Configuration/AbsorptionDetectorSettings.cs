using System;

namespace HVNAbsorptionDetector.Configuration
{
    /// <summary>
    /// All parameters of the absorption engine (Task 003). Immutable record: change values with <c>with</c>.
    /// Every signal carries the exact instance that produced it. Distances are in ticks of the instrument; volumes
    /// are in the symbol's volume unit (contracts for futures).
    /// </summary>
    /// <remarks>
    /// The instrument presets (<see cref="Es"/>, <see cref="Nq"/>, <see cref="Gc"/>) are uncalibrated starting points
    /// chosen from typical contract volumes and tick sizes. They are not optimized and should be tuned per instrument
    /// and session before any trading use.
    /// </remarks>
    public sealed record AbsorptionDetectorSettings
    {
        /// <summary>Instrument the values were chosen for (informational, e.g. "ES").</summary>
        public string Instrument { get; init; } = "ES";

        // ------------------------------------------------------------------ HVN revisit qualification
        /// <summary>Price must trade at least this many ticks outside an established zone before an entry counts as a revisit.</summary>
        public int MinApproachDistanceTicks { get; init; } = 2;

        /// <summary>While monitoring (no candidate yet), the interaction ends when price trades more than this many ticks outside the zone.</summary>
        public int ExitDistanceTicks { get; init; } = 2;

        /// <summary>A monitoring interaction that produced no candidate ends after this long, even if price stays at the zone.</summary>
        public TimeSpan MaxInteractionDuration { get; init; } = TimeSpan.FromMinutes(10);

        /// <summary>Upper bound on simultaneously open interactions (one per zone).</summary>
        public int MaxConcurrentInteractions { get; init; } = 16;

        // ------------------------------------------------------------------ Observation
        /// <summary>Rolling window of the interaction's own trades that is evaluated. Never extends before the interaction start.</summary>
        public TimeSpan ObservationWindow { get; init; } = TimeSpan.FromSeconds(30);

        /// <summary>Minimum time at the zone (since the revisit began) before a candidate can be emitted.</summary>
        public TimeSpan MinObservationDuration { get; init; } = TimeSpan.FromSeconds(3);

        /// <summary>Hard cap on trades held in one observation window (memory bound); the oldest are dropped early and counted.</summary>
        public int MaxObservationTrades { get; init; } = 200_000;

        // ------------------------------------------------------------------ Volume
        /// <summary>Minimum total volume (buy + sell + unknown) in the observation window.</summary>
        public double MinObservationVolume { get; init; } = 200;

        /// <summary>Minimum aggressive volume on the absorbed side (buy volume for bearish, sell volume for bullish).</summary>
        public double MinAggressiveVolume { get; init; } = 120;

        /// <summary>Minimum |Delta| / ClassifiedVolume, with the sign giving the aggressive side.</summary>
        public double MinDeltaImbalance { get; init; } = 0.30;

        /// <summary>Minimum ratio of the observation's volume rate to the baseline volume rate.</summary>
        public double MinRelativeVolume { get; init; } = 2.0;

        /// <summary>Window of Task 002's trade processor used for the baseline volume rate. Must be one of its configured windows.</summary>
        public TimeSpan BaselineWindow { get; init; } = TimeSpan.FromSeconds(60);

        /// <summary>Floor for the baseline volume rate (volume per second), so a quiet baseline cannot inflate relative volume.</summary>
        public double MinBaselineVolumePerSecond { get; init; } = 5;

        // ------------------------------------------------------------------ Price progress
        /// <summary>Maximum progress (ticks) in the aggressive direction, from the window's first trade to its extreme, for absorption.</summary>
        public int MaxPriceProgressTicks { get; init; } = 2;

        // ------------------------------------------------------------------ Data quality
        /// <summary>Minimum classified share of observation volume. Below it, no directional signal is possible.</summary>
        public double MinAggressorCoverage { get; init; } = 0.90;

        /// <summary>Trades older than the engine clock by more than this are stale: they are excluded and end all open interactions.</summary>
        public TimeSpan MaxTradeLateness { get; init; } = TimeSpan.FromSeconds(1);

        /// <summary>A gap between consecutive trades longer than this is treated as a data interruption and ends all open interactions.</summary>
        public TimeSpan MaxTradeGap { get; init; } = TimeSpan.FromSeconds(120);

        // ------------------------------------------------------------------ Confirmation
        /// <summary>Distance (ticks) beyond the zone boundary in the expected direction that confirms a candidate.</summary>
        public int ConfirmationDistanceTicks { get; init; } = 4;

        /// <summary>
        /// False: confirm on the first trade at the confirmation distance (tick-distance method).
        /// True: confirm only on a completed bar that closes after the candidate at the confirmation distance.
        /// </summary>
        public bool CompletedBarConfirmation { get; init; }

        /// <summary>A candidate that is neither confirmed nor invalidated within this time expires.</summary>
        public TimeSpan MaxCandidateLifetime { get; init; } = TimeSpan.FromSeconds(120);

        /// <summary>A candidate is invalidated when price trades this many ticks beyond the opposite zone boundary.</summary>
        public int MaxOppositeMoveTicks { get; init; } = 4;

        // ------------------------------------------------------------------ Rejection (separate signal)
        /// <summary>
        /// Emit a rejection signal when a revisit leaves the zone on the side it came from (beyond the exit distance) before
        /// any absorption candidate, and the rules below pass.
        /// </summary>
        public bool RejectionEnabled { get; init; } = false;

        /// <summary>Longest time in the zone that still counts as a rejection. Clamped to at most <see cref="ObservationWindow"/>.</summary>
        public TimeSpan RejectionMaxTimeInZone { get; init; } = TimeSpan.FromSeconds(30);

        /// <summary>Minimum total volume traded while price was in the zone.</summary>
        public double RejectionMinVolume { get; init; } = 100;

        /// <summary>Minimum aggressive volume pushing into the zone: buying for a revisit from below, selling from above.</summary>
        public double RejectionMinAggressiveVolume { get; init; } = 60;

        /// <summary>Events kept for consumers that have not drained them (oldest dropped and counted beyond this).</summary>
        public int MaxPendingEvents { get; init; } = 10_000;

        // ------------------------------------------------------------------ Presets
        /// <summary>E-mini S&amp;P 500 (tick 0.25). Default values.</summary>
        public static AbsorptionDetectorSettings Es() => new AbsorptionDetectorSettings();

        /// <summary>E-mini Nasdaq-100 (tick 0.25): fewer contracts per second, larger moves in ticks than ES.</summary>
        public static AbsorptionDetectorSettings Nq() => new AbsorptionDetectorSettings
        {
            Instrument = "NQ",
            MinApproachDistanceTicks = 3,
            ExitDistanceTicks = 4,
            MinObservationVolume = 80,
            MinAggressiveVolume = 50,
            RejectionMinVolume = 40,
            RejectionMinAggressiveVolume = 25,
            MinBaselineVolumePerSecond = 2,
            MaxPriceProgressTicks = 4,
            ConfirmationDistanceTicks = 8,
            MaxOppositeMoveTicks = 8,
        };

        /// <summary>Gold (tick 0.10): lower contract volume than the equity indices.</summary>
        public static AbsorptionDetectorSettings Gc() => new AbsorptionDetectorSettings
        {
            Instrument = "GC",
            ExitDistanceTicks = 3,
            MinObservationVolume = 50,
            MinAggressiveVolume = 30,
            RejectionMinVolume = 25,
            RejectionMinAggressiveVolume = 15,
            MinBaselineVolumePerSecond = 1,
            MaxPriceProgressTicks = 3,
            ConfirmationDistanceTicks = 6,
            MaxOppositeMoveTicks = 6,
        };

        /// <summary>Preset for a symbol root (ES/MES, NQ/MNQ, GC/MGC); ES for anything else.</summary>
        public static AbsorptionDetectorSettings ForInstrument(string? root)
        {
            string r = (root ?? string.Empty).Trim().ToUpperInvariant();
            if (r == "NQ" || r == "MNQ") return Nq() with { Instrument = r };
            if (r == "GC" || r == "MGC") return Gc() with { Instrument = r };
            if (r == "ES" || r == "MES") return Es() with { Instrument = r };
            return Es() with { Instrument = r.Length > 0 ? r : "ES" };
        }

        /// <summary>Returns a copy with every value clamped to a valid range.</summary>
        public AbsorptionDetectorSettings Normalized()
        {
            var window = Positive(ObservationWindow, TimeSpan.FromSeconds(30));
            var minDuration = MinObservationDuration < TimeSpan.Zero ? TimeSpan.Zero : MinObservationDuration;
            if (minDuration > window)
                minDuration = window;

            return this with
            {
                Instrument = Instrument ?? string.Empty,
                MinApproachDistanceTicks = Clamp(MinApproachDistanceTicks, 1, 10_000),
                ExitDistanceTicks = Clamp(ExitDistanceTicks, 0, 10_000),
                MaxInteractionDuration = Positive(MaxInteractionDuration, TimeSpan.FromMinutes(10)),
                MaxConcurrentInteractions = Clamp(MaxConcurrentInteractions, 1, 1_000),
                ObservationWindow = window,
                MinObservationDuration = minDuration,
                MaxObservationTrades = Clamp(MaxObservationTrades, 16, 10_000_000),
                MinObservationVolume = NonNegative(MinObservationVolume),
                MinAggressiveVolume = NonNegative(MinAggressiveVolume),
                MinDeltaImbalance = Fraction(MinDeltaImbalance, 0.30),
                MinRelativeVolume = NonNegative(MinRelativeVolume),
                BaselineWindow = Positive(BaselineWindow, TimeSpan.FromSeconds(60)),
                MinBaselineVolumePerSecond = MinBaselineVolumePerSecond > 0 && !double.IsInfinity(MinBaselineVolumePerSecond) ? MinBaselineVolumePerSecond : 1e-9,
                MaxPriceProgressTicks = Clamp(MaxPriceProgressTicks, 0, 10_000),
                MinAggressorCoverage = Fraction(MinAggressorCoverage, 0.90),
                MaxTradeLateness = MaxTradeLateness < TimeSpan.Zero ? TimeSpan.Zero : MaxTradeLateness,
                MaxTradeGap = Positive(MaxTradeGap, TimeSpan.FromSeconds(120)),
                ConfirmationDistanceTicks = Clamp(ConfirmationDistanceTicks, 1, 10_000),
                MaxCandidateLifetime = Positive(MaxCandidateLifetime, TimeSpan.FromSeconds(120)),
                MaxOppositeMoveTicks = Clamp(MaxOppositeMoveTicks, 0, 10_000),
                MaxPendingEvents = Clamp(MaxPendingEvents, 16, 1_000_000),
                RejectionEnabled = RejectionEnabled,
                RejectionMaxTimeInZone = Positive(RejectionMaxTimeInZone, TimeSpan.FromSeconds(30)) > window ? window : Positive(RejectionMaxTimeInZone, TimeSpan.FromSeconds(30)),
                RejectionMinVolume = NonNegative(RejectionMinVolume),
                RejectionMinAggressiveVolume = NonNegative(RejectionMinAggressiveVolume),
            };
        }

        private static int Clamp(int v, int min, int max) => v < min ? min : (v > max ? max : v);

        private static TimeSpan Positive(TimeSpan v, TimeSpan fallback) => v > TimeSpan.Zero ? v : fallback;

        private static double NonNegative(double v) => double.IsNaN(v) || v < 0 ? 0 : (double.IsInfinity(v) ? double.MaxValue : v);

        private static double Fraction(double v, double fallback)
        {
            if (double.IsNaN(v) || double.IsInfinity(v)) return fallback;
            return v < 0 ? 0 : (v > 1 ? 1 : v);
        }
    }
}
