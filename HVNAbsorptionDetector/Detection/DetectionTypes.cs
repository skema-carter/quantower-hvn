using System;
using System.Collections.Generic;

namespace HVNAbsorptionDetector.Detection
{
    /// <summary>A local maximum of the smoothed distribution together with its significance metrics.</summary>
    public sealed record PeakCandidate
    {
        public long PeakTick { get; init; }

        /// <summary>Zone boundaries (ticks). Equal to PeakTick for peaks that did not qualify.</summary>
        public long LowerTick { get; init; }
        public long UpperTick { get; init; }

        /// <summary>Smoothed volume at the peak.</summary>
        public double PeakVolume { get; init; }

        /// <summary>Raw (unsmoothed) volume at the peak level.</summary>
        public double RawPeakVolume { get; init; }

        public double LocalAverageVolume { get; init; }
        public double SurroundingVolume { get; init; }
        public double RelativeVolume { get; init; }
        public double Prominence { get; init; }
        public bool Qualified { get; init; }
    }

    /// <summary>A qualifying HVN zone in tick space, produced by merging one or more peaks.</summary>
    public sealed record DetectedZone
    {
        /// <summary>Open time of the earliest bar in the source profile that traded inside the zone (set by the pipeline).</summary>
        public DateTime? VolumeStartUtc { get; init; }

        public long LowerTick { get; init; }
        public long UpperTick { get; init; }

        /// <summary>Level with the highest raw volume inside the zone (see merger for tie-breaks).</summary>
        public long PeakTick { get; init; }

        /// <summary>Sum of raw volume over [LowerTick, UpperTick].</summary>
        public double TotalVolume { get; init; }

        /// <summary>Smoothed volume of the dominant constituent peak.</summary>
        public double PeakVolume { get; init; }

        public double RawPeakVolume { get; init; }
        public double RelativeVolume { get; init; }
        public double Prominence { get; init; }
        public double Strength { get; init; }

        /// <summary>
        /// Zone edges to draw and to measure absorption from, set by the pipeline (a fixed band around the peak, or the node
        /// itself). Null: use <see cref="LowerTick"/>..<see cref="UpperTick"/>.
        /// </summary>
        public long? BandLowerTick { get; init; }
        public long? BandUpperTick { get; init; }

        /// <summary>Raw total / buy / sell volume over the band (set by the pipeline; null: <see cref="TotalVolume"/>, no split).</summary>
        public double? BandVolume { get; init; }
        public double BandBuyVolume { get; init; }
        public double BandSellVolume { get; init; }

        /// <summary>1 = strongest. 0 until ranked by the detector.</summary>
        public int Rank { get; init; }

        /// <summary>Number of qualifying peaks merged into this zone.</summary>
        public int PeakCount { get; init; }
    }

    public sealed class DetectionResult
    {
        public static readonly DetectionResult Empty = new DetectionResult(
            Array.Empty<double>(), Array.Empty<PeakCandidate>(), Array.Empty<PeakCandidate>(), Array.Empty<DetectedZone>(), 1);

        public DetectionResult(
            IReadOnlyList<double> smoothed,
            IReadOnlyList<PeakCandidate> peaks,
            IReadOnlyList<PeakCandidate> qualifiedPeaks,
            IReadOnlyList<DetectedZone> zones,
            int stepTicks)
        {
            Smoothed = smoothed;
            Peaks = peaks;
            QualifiedPeaks = qualifiedPeaks;
            Zones = zones;
            StepTicks = stepTicks;
        }

        /// <summary>Smoothed distribution (same bins as the input).</summary>
        public IReadOnlyList<double> Smoothed { get; }

        /// <summary>Every local maximum found, qualified or not (useful for diagnostics/research).</summary>
        public IReadOnlyList<PeakCandidate> Peaks { get; }

        public IReadOnlyList<PeakCandidate> QualifiedPeaks { get; }

        /// <summary>Merged zones ordered by Rank (strongest first).</summary>
        public IReadOnlyList<DetectedZone> Zones { get; }

        public int StepTicks { get; }
    }

    internal static class Numeric
    {
        /// <summary>Relative/absolute tolerance used for every equality test on volumes.</summary>
        public static double Tolerance(double a, double b)
            => 1e-9 * Math.Max(1.0, Math.Max(Math.Abs(a), Math.Abs(b)));

        public static bool NearlyEqual(double a, double b) => Math.Abs(a - b) <= Tolerance(a, b);

        public static bool Greater(double a, double b) => a - b > Tolerance(a, b);
    }
}
