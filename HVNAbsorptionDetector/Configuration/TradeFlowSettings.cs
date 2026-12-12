using System;
using System.Collections.Generic;
using System.Linq;
using HVNAbsorptionDetector.Data;
using HVNAbsorptionDetector.Models;

namespace HVNAbsorptionDetector.Configuration
{
    /// <summary>Parameters of live trade ingestion and aggregation (Task 002). Pure POCO, no Quantower types.</summary>
    public sealed class TradeFlowSettings
    {
        public const int MaxRollingWindows = 16;

        /// <summary>Subscribe to live trades (Symbol.NewLast).</summary>
        public bool LiveTradesEnabled { get; set; } = true;

        /// <summary>Capacity of the callback-to-indicator trade queue. Trades arriving while it is full are counted as overflow.</summary>
        public int QueueCapacity { get; set; } = 65_536;

        /// <summary>Number of recent distinct trade ids remembered for duplicate detection.</summary>
        public int DeduplicationCapacity { get; set; } = 50_000;

        /// <summary>
        /// Upper bound on trades held for rolling-window expiry (covers the longest window). Reaching it evicts the
        /// oldest trade early and is reported as a window eviction.
        /// </summary>
        public int MaxWindowEntries { get; set; } = 1_048_576;

        /// <summary>Rolling windows maintained by the processor (default 1, 5, 15, 30, 60 seconds).</summary>
        public IReadOnlyList<TimeSpan> RollingWindows { get; set; } = TradeWindows.Standard;

        /// <summary>Accept zero/negative prices (spreads). Off for outright futures such as ES.</summary>
        public bool AllowNonPositivePrices { get; set; }

        /// <summary>Classified share of volume at or above which aggressor data counts as AVAILABLE.</summary>
        public double AvailableCoverage { get; set; } = DataCapabilityReport.AvailableCoverage;

        /// <summary>Classified share of volume below which aggressor data counts as UNAVAILABLE.</summary>
        public double UnavailableCoverage { get; set; } = DataCapabilityReport.UnavailableCoverage;

        /// <summary>Live trades required before the live aggressor status leaves UNKNOWN.</summary>
        public int MinimumTradesForStatus { get; set; } = 20;

        public TradeFlowSettings Clone() => (TradeFlowSettings)MemberwiseClone();

        /// <summary>Returns a copy with every value clamped to a valid range.</summary>
        public TradeFlowSettings Normalized()
        {
            var s = Clone();
            s.QueueCapacity = Clamp(s.QueueCapacity, 16, 4_194_304);
            s.DeduplicationCapacity = Clamp(s.DeduplicationCapacity, 1, 10_000_000);
            s.MaxWindowEntries = Clamp(s.MaxWindowEntries, 1024, 16_777_216);

            var windows = (s.RollingWindows ?? TradeWindows.Standard)
                .Where(w => w > TimeSpan.Zero)
                .Distinct()
                .OrderBy(w => w)
                .Take(MaxRollingWindows)
                .ToArray();
            s.RollingWindows = windows.Length > 0 ? windows : TradeWindows.Standard.ToArray();

            double available = Fraction(s.AvailableCoverage, DataCapabilityReport.AvailableCoverage);
            double unavailable = Fraction(s.UnavailableCoverage, DataCapabilityReport.UnavailableCoverage);
            if (unavailable > available)
                unavailable = available;
            s.AvailableCoverage = available;
            s.UnavailableCoverage = unavailable;
            s.MinimumTradesForStatus = Clamp(s.MinimumTradesForStatus, 1, 1_000_000);
            return s;
        }

        public CapabilityThresholds ToThresholds()
        {
            var s = Normalized();
            return new CapabilityThresholds
            {
                AvailableCoverage = s.AvailableCoverage,
                UnavailableCoverage = s.UnavailableCoverage,
                MinimumLiveTrades = s.MinimumTradesForStatus,
            };
        }

        private static int Clamp(int v, int min, int max) => v < min ? min : (v > max ? max : v);

        private static double Fraction(double v, double fallback)
        {
            if (double.IsNaN(v) || double.IsInfinity(v)) return fallback;
            return v < 0 ? 0 : (v > 1 ? 1 : v);
        }
    }
}
