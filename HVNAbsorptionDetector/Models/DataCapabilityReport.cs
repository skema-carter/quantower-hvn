using System;
using System.Collections.Generic;
using System.Globalization;
using HVNAbsorptionDetector.Data;

namespace HVNAbsorptionDetector.Models
{
    public enum CapabilityStatus
    {
        Unknown = 0,
        Available = 1,
        Partial = 2,
        Unavailable = 3,
    }

    /// <summary>
    /// Accumulates what the data provider actually delivered, so missing capabilities are reported
    /// explicitly instead of being silently assumed.
    /// </summary>
    public sealed class DataCapabilityReport
    {
        /// <summary>Classified share of volume at or above which aggressor data counts as available.</summary>
        public const double AvailableCoverage = 0.95;

        /// <summary>Classified share of volume below which aggressor data counts as unavailable.</summary>
        public const double UnavailableCoverage = 0.01;

        public int BarsProcessed { get; private set; }
        public int BarsWithoutLevels { get; private set; }
        public int BarsMissingVolumeAnalysis { get; private set; }
        public int OffGridPriceLevels { get; private set; }
        public double TotalVolume { get; private set; }
        public double ClassifiedVolume { get; private set; }

        /// <summary>GCD of level spacing (ticks) over all processed bars; 0 until two distinct levels were seen.</summary>
        public long LevelStepTicks { get; private set; }

        // Provider metadata as reported by the platform (filled by the indicator; free text, may be null).
        public string? SymbolVolumeType { get; set; }
        public string? VolumeAnalysisAvailability { get; set; }
        public string? ServerSideTickDirection { get; set; }

        private bool hasOrigin;
        private long origin;

        public double AggressorCoverage => TotalVolume > 0 ? Math.Min(1.0, ClassifiedVolume / TotalVolume) : 0.0;

        public CapabilityStatus AggressorStatus
        {
            get
            {
                if (BarsProcessed == 0 || TotalVolume <= 0)
                    return CapabilityStatus.Unknown;
                double c = AggressorCoverage;
                if (c >= AvailableCoverage) return CapabilityStatus.Available;
                if (c < UnavailableCoverage) return CapabilityStatus.Unavailable;
                return CapabilityStatus.Partial;
            }
        }

        public void RecordBar(ProfileBarData bar)
        {
            if (bar == null) throw new ArgumentNullException(nameof(bar));

            BarsProcessed++;
            if (bar.Levels.Count == 0)
                BarsWithoutLevels++;
            OffGridPriceLevels += bar.OffGridLevelCount;
            TotalVolume += bar.TotalVolume;
            ClassifiedVolume += bar.BuyVolume + bar.SellVolume;

            foreach (var level in bar.Levels)
            {
                if (!hasOrigin)
                {
                    hasOrigin = true;
                    origin = level.Tick;
                    continue;
                }

                long a = LevelStepTicks, b = Math.Abs(level.Tick - origin);
                while (b != 0) { long t = a % b; a = b; b = t; }
                LevelStepTicks = a;
            }
        }

        public void RecordMissingVolumeAnalysis() => BarsMissingVolumeAnalysis++;

        public void Reset()
        {
            BarsProcessed = BarsWithoutLevels = BarsMissingVolumeAnalysis = OffGridPriceLevels = 0;
            TotalVolume = ClassifiedVolume = 0;
            LevelStepTicks = 0;
            hasOrigin = false;
            origin = 0;
        }

        public string AggressorSummary()
        {
            string pct = (AggressorCoverage * 100).ToString("0.0", CultureInfo.InvariantCulture);
            switch (AggressorStatus)
            {
                case CapabilityStatus.Available:
                    return $"Bid/ask (aggressor) volume: AVAILABLE ({pct}% classified)";
                case CapabilityStatus.Partial:
                    return $"Bid/ask (aggressor) volume: PARTIAL ({pct}% classified) - buy/sell/delta incomplete";
                case CapabilityStatus.Unavailable:
                    return "Bid/ask (aggressor) volume: NOT AVAILABLE from provider - HVNs use total volume only; buy/sell/delta are zero";
                default:
                    return "Bid/ask (aggressor) volume: unknown (no volume processed yet)";
            }
        }

        /// <summary>Human-readable list of missing or degraded capabilities. Empty when everything is present.</summary>
        public IReadOnlyList<string> GetWarnings()
        {
            var w = new List<string>();
            var status = AggressorStatus;
            if (status == CapabilityStatus.Unavailable || status == CapabilityStatus.Partial)
                w.Add(AggressorSummary());
            if (BarsMissingVolumeAnalysis > 0)
                w.Add($"{BarsMissingVolumeAnalysis} completed bar(s) had no volume analysis data and were skipped");
            if (BarsWithoutLevels > 0)
                w.Add($"{BarsWithoutLevels} completed bar(s) had no price levels");
            if (OffGridPriceLevels > 0)
                w.Add($"{OffGridPriceLevels} price level(s) were not on the symbol tick grid and were rounded to the nearest tick");
            if (LevelStepTicks > 1)
                w.Add($"Volume analysis levels are spaced {LevelStepTicks} ticks apart (coarser than tick size); tick parameters are converted to bins");
            if (string.Equals(SymbolVolumeType, "Ticks", StringComparison.OrdinalIgnoreCase))
                w.Add("Symbol volume type is 'Ticks': profile values are trade counts, not contracts");
            if (string.Equals(VolumeAnalysisAvailability, "NotAvailable", StringComparison.OrdinalIgnoreCase))
                w.Add("Provider reports volume analysis as NOT available for this symbol");
            return w;
        }
    }
}
