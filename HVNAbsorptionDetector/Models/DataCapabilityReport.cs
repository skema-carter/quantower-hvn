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
    /// <remarks>
    /// Two independent sections that are never summed:
    /// <list type="bullet">
    /// <item><b>Historical</b> (bar level): completed bars' volume analysis, recorded with <see cref="RecordBar"/>.</item>
    /// <item><b>Live</b> (trade level): Symbol.NewLast trades since subscription, as a <see cref="LiveTradeStatistics"/>
    /// snapshot set with <see cref="UpdateLive"/>.</item>
    /// </list>
    /// </remarks>
    public sealed class DataCapabilityReport
    {
        /// <summary>Default classified share of volume at or above which aggressor data counts as available.</summary>
        public const double AvailableCoverage = 0.95;

        /// <summary>Default classified share of volume below which aggressor data counts as unavailable.</summary>
        public const double UnavailableCoverage = 0.01;

        /// <summary>Thresholds used for both the historical and the live status.</summary>
        public CapabilityThresholds Thresholds { get; set; } = CapabilityThresholds.Default;

        /// <summary>Latest live trade statistics (Empty until the first update).</summary>
        public LiveTradeStatistics Live { get; private set; } = LiveTradeStatistics.Empty;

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
                return (Thresholds ?? CapabilityThresholds.Default).Classify(AggressorCoverage);
            }
        }

        /// <summary>Live (trade-level) aggressor status; independent of the historical status.</summary>
        public CapabilityStatus LiveAggressorStatus => Live.GetAggressorStatus(Thresholds ?? CapabilityThresholds.Default);

        public void UpdateLive(LiveTradeStatistics live) => Live = live ?? throw new ArgumentNullException(nameof(live));

        public string LiveSummary() => Live.AggressorSummary(Thresholds ?? CapabilityThresholds.Default);

        public IReadOnlyList<string> GetLiveWarnings() => Live.GetWarnings(Thresholds ?? CapabilityThresholds.Default);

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
            Live = LiveTradeStatistics.Empty;
        }

        public string AggressorSummary()
        {
            string pct = (AggressorCoverage * 100).ToString("0.0", CultureInfo.InvariantCulture);
            switch (AggressorStatus)
            {
                case CapabilityStatus.Available:
                    return $"Historical bid/ask (aggressor) volume: AVAILABLE ({pct}% classified)";
                case CapabilityStatus.Partial:
                    return $"Historical bid/ask (aggressor) volume: PARTIAL ({pct}% classified) - buy/sell/delta incomplete";
                case CapabilityStatus.Unavailable:
                    return "Historical bid/ask (aggressor) volume: NOT AVAILABLE from provider - HVNs use total volume only; buy/sell/delta are zero";
                default:
                    return "Historical bid/ask (aggressor) volume: unknown (no volume processed yet)";
            }
        }

        /// <summary>Historical and live warnings (historical first). Empty when everything is present.</summary>
        public IReadOnlyList<string> GetWarnings()
        {
            var w = new List<string>(GetHistoricalWarnings());
            w.AddRange(GetLiveWarnings());
            return w;
        }

        /// <summary>Missing or degraded capabilities of the historical (bar-level) data.</summary>
        public IReadOnlyList<string> GetHistoricalWarnings()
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
