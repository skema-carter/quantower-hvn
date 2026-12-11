using System;
using System.Collections.Generic;
using System.Linq;
using HVNAbsorptionDetector.Models;

namespace HVNAbsorptionDetector.Detection
{
    /// <summary>
    /// Merges qualifying peaks whose zones are close together into a single zone.
    /// </summary>
    /// <remarks>
    /// Peaks are ordered by LowerTick (then PeakTick). Two consecutive zones are merged when the number
    /// of empty bins between them, gap = (next.Lower - current.Upper) / step - 1, is at most
    /// MergeDistance (ticks converted to bins). Adjacent zones have gap 0, overlapping zones a negative
    /// gap, so both always merge. Merging is transitive (A~B and B~C gives one zone).
    /// Merged zone: Lower = min, Upper = max; TotalVolume = sum of raw volume over [Lower, Upper];
    /// RelativeVolume/Prominence/PeakVolume come from the dominant constituent (highest smoothed peak,
    /// then highest raw peak, then lowest tick). PeakTick = bin with the highest raw volume inside the
    /// merged range; ties go to the bin nearest the dominant peak, then to the lower price.
    /// </remarks>
    public sealed class HVNZoneMerger
    {
        public HVNZoneMerger(int mergeDistanceTicks)
        {
            if (mergeDistanceTicks < 0)
                throw new ArgumentOutOfRangeException(nameof(mergeDistanceTicks), mergeDistanceTicks, "Merge distance cannot be negative.");
            MergeDistanceTicks = mergeDistanceTicks;
        }

        public int MergeDistanceTicks { get; }

        /// <summary>Returns merged zones ordered by LowerTick. Rank is left at 0.</summary>
        public IReadOnlyList<DetectedZone> Merge(IReadOnlyList<PeakCandidate> peaks, VolumeDistribution distribution)
        {
            if (peaks == null) throw new ArgumentNullException(nameof(peaks));
            if (distribution == null) throw new ArgumentNullException(nameof(distribution));
            if (peaks.Count == 0) return Array.Empty<DetectedZone>();

            int step = distribution.StepTicks;
            long mergeBins = MergeDistanceTicks / step;

            var ordered = peaks.OrderBy(p => p.LowerTick).ThenBy(p => p.PeakTick).ToList();
            var groups = new List<List<PeakCandidate>>();
            List<PeakCandidate>? current = null;
            long currentUpper = 0;

            foreach (var peak in ordered)
            {
                if (peak.UpperTick < peak.LowerTick)
                    throw new ArgumentException($"Peak at tick {peak.PeakTick} has inverted bounds.", nameof(peaks));

                if (current != null && (peak.LowerTick - currentUpper) / step - 1 <= mergeBins)
                {
                    current.Add(peak);
                    currentUpper = Math.Max(currentUpper, peak.UpperTick);
                    continue;
                }

                current = new List<PeakCandidate> { peak };
                groups.Add(current);
                currentUpper = peak.UpperTick;
            }

            return groups.Select(g => BuildZone(g, distribution)).ToArray();
        }

        private static DetectedZone BuildZone(List<PeakCandidate> group, VolumeDistribution d)
        {
            long lower = group.Min(p => p.LowerTick);
            long upper = group.Max(p => p.UpperTick);

            var dominant = group
                .OrderByDescending(p => p.PeakVolume)
                .ThenByDescending(p => p.RawPeakVolume)
                .ThenBy(p => p.PeakTick)
                .First();

            long peakTick = lower;
            double peakRaw = double.NegativeInfinity;
            double total = 0;
            int step = d.StepTicks;
            for (long t = lower; t <= upper; t += step)
            {
                double v = d.VolumeAtTick(t);
                total += v;

                if (double.IsNegativeInfinity(peakRaw) || Numeric.Greater(v, peakRaw))
                {
                    peakTick = t;
                    peakRaw = v;
                }
                else if (Numeric.NearlyEqual(v, peakRaw)
                         && Math.Abs(t - dominant.PeakTick) < Math.Abs(peakTick - dominant.PeakTick))
                {
                    peakTick = t; // ascending scan: equal distance keeps the lower tick
                }
            }

            return new DetectedZone
            {
                LowerTick = lower,
                UpperTick = upper,
                PeakTick = peakTick,
                TotalVolume = total,
                PeakVolume = dominant.PeakVolume,
                RawPeakVolume = peakRaw,
                RelativeVolume = dominant.RelativeVolume,
                Prominence = dominant.Prominence,
                Strength = HVNDetector.ComputeStrength(dominant.RelativeVolume, dominant.Prominence),
                PeakCount = group.Count,
            };
        }
    }
}
