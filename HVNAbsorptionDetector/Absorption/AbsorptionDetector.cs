using System;
using System.Globalization;
using HVNAbsorptionDetector.Configuration;
using HVNAbsorptionDetector.Data;

namespace HVNAbsorptionDetector.Absorption
{
    /// <summary>Measurements of one observation, computed by <see cref="AbsorptionDetector.Measure"/>.</summary>
    public readonly struct AbsorptionMetrics
    {
        public AbsorptionMetrics(
            OrderFlowTotals flow,
            double relativeVolume,
            double baselineVolumePerSecond,
            long upwardProgressTicks,
            long downwardProgressTicks,
            TimeSpan timeAtZone,
            TimeSpan observationDuration,
            DateTime observationStartUtc)
        {
            Flow = flow;
            RelativeVolume = relativeVolume;
            BaselineVolumePerSecond = baselineVolumePerSecond;
            UpwardProgressTicks = upwardProgressTicks;
            DownwardProgressTicks = downwardProgressTicks;
            TimeAtZone = timeAtZone;
            ObservationDuration = observationDuration;
            ObservationStartUtc = observationStartUtc;
        }

        /// <summary>Buy / sell / unknown volume, delta and coverage of the observation (Task 002 calculations).</summary>
        public OrderFlowTotals Flow { get; }

        /// <summary>(TotalVolume / effective duration) / baseline rate. NaN when the baseline is unavailable.</summary>
        public double RelativeVolume { get; }

        /// <summary>Baseline volume per second (after the floor). NaN when unavailable.</summary>
        public double BaselineVolumePerSecond { get; }

        /// <summary>High − open of the window, in ticks.</summary>
        public long UpwardProgressTicks { get; }

        /// <summary>Open − low of the window, in ticks.</summary>
        public long DownwardProgressTicks { get; }

        /// <summary>Time since the revisit began.</summary>
        public TimeSpan TimeAtZone { get; }

        /// <summary>min(TimeAtZone, ObservationWindow).</summary>
        public TimeSpan ObservationDuration { get; }

        public DateTime ObservationStartUtc { get; }

        /// <summary>Delta / ClassifiedVolume in [-1, 1]; 0 when nothing is classified.</summary>
        public double DeltaImbalance => Flow.ClassifiedVolume > 0 ? Flow.Delta / Flow.ClassifiedVolume : 0.0;
    }

    /// <summary>
    /// Stateless absorption rules. Given an interaction's observation, decides whether aggressive volume on one side
    /// made too little price progress (inferred absorption). Does not know about zones' lifecycle, confirmation or time;
    /// <see cref="AbsorptionEngine"/> supplies the observation and acts on the result.
    /// </summary>
    /// <remarks>
    /// Rules, checked in this order (the first failing rule is reported):
    /// <list type="number">
    /// <item>at least one trade;</item>
    /// <item>time at the zone ≥ MinObservationDuration;</item>
    /// <item>total volume ≥ MinObservationVolume;</item>
    /// <item>a baseline rate is available (enough history before the revisit);</item>
    /// <item>aggressor coverage ≥ MinAggressorCoverage;</item>
    /// <item>relative volume ≥ MinRelativeVolume;</item>
    /// <item>|delta imbalance| ≥ MinDeltaImbalance with a non-zero delta (sign = aggressive side);</item>
    /// <item>aggressive volume on that side ≥ MinAggressiveVolume;</item>
    /// <item>progress in the aggressive direction ≤ MaxPriceProgressTicks.</item>
    /// </list>
    /// Net buying that passes all rules is <b>bearish</b> absorption; net selling is <b>bullish</b>.
    /// </remarks>
    public sealed class AbsorptionDetector
    {
        public AbsorptionDetector(AbsorptionDetectorSettings settings)
        {
            if (settings == null) throw new ArgumentNullException(nameof(settings));
            Settings = settings.Normalized();
        }

        public AbsorptionDetectorSettings Settings { get; }

        /// <param name="baselineVolumePerSecond">Raw baseline rate, or NaN when unavailable. The settings' floor is applied here.</param>
        public AbsorptionMetrics Measure(AbsorptionObservation observation, DateTime nowUtc, double baselineVolumePerSecond)
        {
            if (observation == null) throw new ArgumentNullException(nameof(observation));

            var flow = observation.Totals;
            TimeSpan timeAtZone = nowUtc - observation.StartUtc;
            if (timeAtZone < TimeSpan.Zero)
                timeAtZone = TimeSpan.Zero;
            TimeSpan duration = timeAtZone < Settings.ObservationWindow ? timeAtZone : Settings.ObservationWindow;

            double baseline = double.IsNaN(baselineVolumePerSecond)
                ? double.NaN
                : Math.Max(baselineVolumePerSecond, Settings.MinBaselineVolumePerSecond);

            double seconds = Math.Max(Math.Max(duration.TotalSeconds, Settings.MinObservationDuration.TotalSeconds), 0.001);
            double rv = double.IsNaN(baseline) ? double.NaN : flow.TotalVolume / seconds / baseline;

            long up = observation.Count > 0 ? observation.HighTick - observation.OpenTick : 0;
            long down = observation.Count > 0 ? observation.OpenTick - observation.LowTick : 0;
            DateTime start = nowUtc - duration;
            if (start < observation.StartUtc)
                start = observation.StartUtc;

            return new AbsorptionMetrics(flow, rv, baseline, up, down, timeAtZone, duration, start);
        }

        /// <summary>Applies the rules. <paramref name="direction"/> is meaningful only when the result is Passed.</summary>
        public AbsorptionCheck Evaluate(in AbsorptionMetrics m, out AbsorptionSignalDirection direction)
        {
            direction = AbsorptionSignalDirection.Bullish;
            var s = Settings;
            var f = m.Flow;

            if (f.TradeCount == 0)
                return AbsorptionCheck.NoTrades;
            if (m.TimeAtZone < s.MinObservationDuration)
                return AbsorptionCheck.ObservationTooShort;
            if (f.TotalVolume < s.MinObservationVolume)
                return AbsorptionCheck.InsufficientVolume;
            if (double.IsNaN(m.RelativeVolume))
                return AbsorptionCheck.BaselineUnavailable;
            if (f.AggressorCoverage < s.MinAggressorCoverage)
                return AbsorptionCheck.InsufficientCoverage;
            if (m.RelativeVolume < s.MinRelativeVolume)
                return AbsorptionCheck.InsufficientRelativeVolume;

            double imbalance = m.DeltaImbalance;
            if (f.Delta > 0 && imbalance >= s.MinDeltaImbalance)
                direction = AbsorptionSignalDirection.Bearish;      // aggressive buying absorbed
            else if (f.Delta < 0 && -imbalance >= s.MinDeltaImbalance)
                direction = AbsorptionSignalDirection.Bullish;      // aggressive selling absorbed
            else
                return AbsorptionCheck.NoDirectionalImbalance;

            double aggressive = direction == AbsorptionSignalDirection.Bearish ? f.BuyVolume : f.SellVolume;
            if (aggressive < s.MinAggressiveVolume)
                return AbsorptionCheck.InsufficientAggressiveVolume;

            long progress = direction == AbsorptionSignalDirection.Bearish ? m.UpwardProgressTicks : m.DownwardProgressTicks;
            if (progress > s.MaxPriceProgressTicks)
                return AbsorptionCheck.ExcessivePriceProgress;

            return AbsorptionCheck.Passed;
        }

        /// <summary>
        /// Rejection rules, for a revisit that left the zone on the side it came from. Checked in order: time in the zone
        /// ≤ RejectionMaxTimeInZone; total volume ≥ RejectionMinVolume; aggressor coverage ≥ MinAggressorCoverage; aggressive
        /// volume into the zone (buying from below, selling from above) ≥ RejectionMinAggressiveVolume.
        /// </summary>
        public RejectionCheck EvaluateRejection(in AbsorptionMetrics m, ApproachDirection approach)
        {
            var s = Settings;
            var f = m.Flow;
            if (m.TimeAtZone > s.RejectionMaxTimeInZone)
                return RejectionCheck.TooLongInZone;
            if (f.TradeCount == 0 || f.TotalVolume < s.RejectionMinVolume)
                return RejectionCheck.InsufficientVolume;
            if (f.AggressorCoverage < s.MinAggressorCoverage)
                return RejectionCheck.InsufficientCoverage;
            double intoZone = approach == ApproachDirection.FromBelow ? f.BuyVolume : f.SellVolume;
            if (intoZone < s.RejectionMinAggressiveVolume)
                return RejectionCheck.InsufficientAggressiveVolume;
            return RejectionCheck.Passed;
        }

        /// <summary>Human-readable explanation of a passed evaluation (stored in the candidate's Reason).</summary>
        public string DescribePass(in AbsorptionMetrics m, AbsorptionSignalDirection direction)
        {
            var c = CultureInfo.InvariantCulture;
            var f = m.Flow;
            bool bearish = direction == AbsorptionSignalDirection.Bearish;
            return string.Format(c,
                "{0} absorption: aggressive {1} {2:0.##} vs {3} {4:0.##} (delta {5:+0.##;-0.##;0}, imbalance {6:+0.00;-0.00}), " +
                "RV {7:0.00}x baseline {8:0.##}/s, {9} progress {10} tick(s) <= {11} over {12:0.0} s, coverage {13:0.0}%",
                bearish ? "Bearish" : "Bullish",
                bearish ? "buying" : "selling", bearish ? f.BuyVolume : f.SellVolume,
                bearish ? "selling" : "buying", bearish ? f.SellVolume : f.BuyVolume,
                f.Delta, m.DeltaImbalance, m.RelativeVolume, m.BaselineVolumePerSecond,
                bearish ? "upward" : "downward", bearish ? m.UpwardProgressTicks : m.DownwardProgressTicks,
                Settings.MaxPriceProgressTicks, m.ObservationDuration.TotalSeconds, f.AggressorCoverage * 100);
        }
    }
}
