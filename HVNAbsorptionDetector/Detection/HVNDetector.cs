using System;
using System.Collections.Generic;
using System.Linq;
using HVNAbsorptionDetector.Configuration;
using HVNAbsorptionDetector.Models;

namespace HVNAbsorptionDetector.Detection
{
    /// <summary>
    /// Finds High Volume Nodes in a volume-at-price distribution.
    /// </summary>
    /// <remarks>
    /// Notation: raw[i] = volume of bin i, s[i] = smoothed volume, r = smoothing radius (bins),
    /// W = local window half-width (bins), eps = VolumeEpsilon. All bins outside [0, n-1] are absent
    /// (not zero): windows are truncated at the profile edges and re-normalized.
    /// <list type="number">
    /// <item>Smoothing: s[i] = sum_k w(k)*raw[i+k] / sum_k w(k), k in [-r, r], i+k inside the profile;
    /// Box: w = 1; Triangular: w = r + 1 - |k|; None: s = raw.</item>
    /// <item>Local maxima: maximal runs (plateaus) of equal s (relative tolerance 1e-9) whose neighbours
    /// on both sides are strictly lower (a profile edge counts as lower). A plateau covering the whole
    /// profile is not a peak. Inside a plateau the peak is the bin with the highest raw volume; ties go to
    /// the bin closest to the plateau centre, then to the lower price.</item>
    /// <item>LocalAverageVolume = mean of s over [p-W, p+W] (truncated at edges, includes the peak).
    /// RelativeVolume = s[p] / max(LocalAverageVolume, eps).</item>
    /// <item>SurroundingVolume (key col): on each side, walk away from p for at most W bins, stopping
    /// before the first bin strictly higher than s[p]; the side base is the minimum s seen. Surrounding =
    /// max(leftBase, rightBase) over the sides that have at least one bin (0 if neither).
    /// Prominence = (s[p] - Surrounding) / max(Surrounding, eps).</item>
    /// <item>Qualify when RelativeVolume &gt;= threshold AND Prominence &gt;= minimum.</item>
    /// <item>Zone boundaries: level = Surrounding + BoundaryFraction*(s[p] - Surrounding); extend from p
    /// while s stays &gt;= level and does not rise again (stops at valleys). Then widen to MinZoneWidth,
    /// one bin at a time toward the higher neighbour (tie: the side nearer the peak, then lower price).</item>
    /// <item>Merge nearby zones (<see cref="HVNZoneMerger"/>), then rank by Strength =
    /// RelativeVolume * (1 + ln(1 + Prominence)); ties: higher TotalVolume, then lower PeakTick.</item>
    /// </list>
    /// </remarks>
    public sealed class HVNDetector
    {
        private readonly HVNSettings settings;
        private readonly HVNZoneMerger merger;

        public HVNDetector(HVNSettings settings)
        {
            if (settings == null) throw new ArgumentNullException(nameof(settings));
            this.settings = settings.Normalized();
            merger = new HVNZoneMerger(this.settings.MergeDistanceTicks);
        }

        public HVNSettings Settings => settings;

        public DetectionResult Detect(VolumeDistribution distribution)
        {
            if (distribution == null) throw new ArgumentNullException(nameof(distribution));

            int n = distribution.Count;
            if (n == 0)
                return DetectionResult.Empty;

            double[] raw = distribution.ToArray();
            int step = distribution.StepTicks;
            int radius = TicksToBins(settings.SmoothingRadiusTicks, step);
            int window = Math.Max(1, TicksToBins(settings.LocalWindowTicks, step));
            int minWidthBins = Math.Max(1, (settings.MinZoneWidthTicks + step - 1) / step);
            double eps = settings.VolumeEpsilon;

            double[] s = Smooth(raw, radius, settings.SmoothingMethod);
            if (!(s.Max() > 0))
                return new DetectionResult(s, Array.Empty<PeakCandidate>(), Array.Empty<PeakCandidate>(), Array.Empty<DetectedZone>(), step);

            var prefix = new double[n + 1];
            for (int i = 0; i < n; i++)
                prefix[i + 1] = prefix[i] + s[i];

            var peaks = new List<PeakCandidate>();
            var qualified = new List<PeakCandidate>();
            foreach (int p in FindLocalMaxima(s, raw))
            {
                int lo = Math.Max(0, p - window);
                int hi = Math.Min(n - 1, p + window);
                double localAverage = (prefix[hi + 1] - prefix[lo]) / (hi - lo + 1);
                double peakVolume = s[p];
                double relativeVolume = peakVolume / Math.Max(localAverage, eps);
                double surrounding = SurroundingVolume(s, p, window);
                double prominence = (peakVolume - surrounding) / Math.Max(surrounding, eps);

                bool ok = relativeVolume >= settings.RelativeVolumeThreshold - 1e-12
                          && prominence >= settings.MinProminence - 1e-12;

                long peakTick = distribution.TickAt(p);
                var candidate = new PeakCandidate
                {
                    PeakTick = peakTick,
                    LowerTick = peakTick,
                    UpperTick = peakTick,
                    PeakVolume = peakVolume,
                    RawPeakVolume = raw[p],
                    LocalAverageVolume = localAverage,
                    SurroundingVolume = surrounding,
                    RelativeVolume = relativeVolume,
                    Prominence = prominence,
                    Qualified = ok,
                };

                if (ok)
                {
                    ZoneBounds(s, p, surrounding, settings.BoundaryFraction, minWidthBins, out int left, out int right);
                    candidate = candidate with
                    {
                        LowerTick = distribution.TickAt(left),
                        UpperTick = distribution.TickAt(right),
                    };
                    qualified.Add(candidate);
                }

                peaks.Add(candidate);
            }

            var ranked = merger.Merge(qualified, distribution)
                .OrderByDescending(z => z.Strength)
                .ThenByDescending(z => z.TotalVolume)
                .ThenBy(z => z.PeakTick)
                .Select((z, i) => z with { Rank = i + 1 })
                .ToArray();

            return new DetectionResult(s, peaks, qualified, ranked, step);
        }

        /// <summary>Strength score used for ranking and display intensity.</summary>
        public static double ComputeStrength(double relativeVolume, double prominence)
            => relativeVolume * (1.0 + Math.Log(1.0 + Math.Max(0.0, prominence)));

        public static double[] Smooth(IReadOnlyList<double> raw, int radius, SmoothingMethod method)
        {
            int n = raw.Count;
            var s = new double[n];
            if (radius <= 0 || method == SmoothingMethod.None)
            {
                for (int i = 0; i < n; i++) s[i] = raw[i];
                return s;
            }

            for (int i = 0; i < n; i++)
            {
                double num = 0, den = 0;
                for (int k = -radius; k <= radius; k++)
                {
                    int j = i + k;
                    if (j < 0 || j >= n) continue;
                    double w = method == SmoothingMethod.Box ? 1.0 : radius + 1 - Math.Abs(k);
                    num += w * raw[j];
                    den += w;
                }

                s[i] = num / den;
            }

            return s;
        }

        /// <summary>Indices of local maxima of <paramref name="s"/>, plateau-aware (see class remarks).</summary>
        public static IReadOnlyList<int> FindLocalMaxima(IReadOnlyList<double> s, IReadOnlyList<double> raw)
        {
            int n = s.Count;
            var result = new List<int>();
            int i = 0;
            while (i < n)
            {
                int j = i;
                while (j + 1 < n && Numeric.NearlyEqual(s[j + 1], s[i]))
                    j++;

                bool leftLower = i == 0 || Numeric.Greater(s[i], s[i - 1]);
                bool rightLower = j == n - 1 || Numeric.Greater(s[j], s[j + 1]);
                bool wholeProfile = i == 0 && j == n - 1;

                if (leftLower && rightLower && !wholeProfile && s[i] > 0)
                    result.Add(SelectPlateauPeak(raw, i, j));

                i = j + 1;
            }

            return result;
        }

        private static int SelectPlateauPeak(IReadOnlyList<double> raw, int first, int last)
        {
            int best = first;
            long center2 = (long)first + last; // twice the plateau centre
            for (int k = first + 1; k <= last; k++)
            {
                if (Numeric.Greater(raw[k], raw[best]))
                {
                    best = k;
                }
                else if (Numeric.NearlyEqual(raw[k], raw[best]))
                {
                    // strictly closer to the centre wins; equal distance keeps the lower index
                    if (Math.Abs(2L * k - center2) < Math.Abs(2L * best - center2))
                        best = k;
                }
            }

            return best;
        }

        private static double SurroundingVolume(double[] s, int p, int window)
        {
            int n = s.Length;
            double peak = s[p];

            double leftMin = double.PositiveInfinity;
            for (int j = p - 1; j >= Math.Max(0, p - window); j--)
            {
                if (Numeric.Greater(s[j], peak)) break;
                if (s[j] < leftMin) leftMin = s[j];
            }

            double rightMin = double.PositiveInfinity;
            for (int j = p + 1; j <= Math.Min(n - 1, p + window); j++)
            {
                if (Numeric.Greater(s[j], peak)) break;
                if (s[j] < rightMin) rightMin = s[j];
            }

            bool hasLeft = !double.IsPositiveInfinity(leftMin);
            bool hasRight = !double.IsPositiveInfinity(rightMin);
            if (hasLeft && hasRight) return Math.Max(leftMin, rightMin);
            if (hasLeft) return leftMin;
            if (hasRight) return rightMin;
            return 0.0;
        }

        private static void ZoneBounds(double[] s, int p, double surrounding, double fraction, int minWidthBins, out int left, out int right)
        {
            int n = s.Length;
            double level = surrounding + fraction * (s[p] - surrounding);

            left = p;
            while (left - 1 >= 0
                   && !Numeric.Greater(level, s[left - 1])     // s[left-1] >= level
                   && !Numeric.Greater(s[left - 1], s[left]))  // not rising again
                left--;

            right = p;
            while (right + 1 < n
                   && !Numeric.Greater(level, s[right + 1])
                   && !Numeric.Greater(s[right + 1], s[right]))
                right++;

            // Widen to the minimum width: toward the higher neighbour; on a tie toward the side that is
            // closer to the peak (keeps the zone centred); if still tied, toward the lower price.
            while (right - left + 1 < minWidthBins)
            {
                bool canLeft = left > 0;
                bool canRight = right < n - 1;
                if (!canLeft && !canRight) break;

                bool goLeft;
                if (!canRight) goLeft = true;
                else if (!canLeft) goLeft = false;
                else if (Numeric.Greater(s[left - 1], s[right + 1])) goLeft = true;
                else if (Numeric.Greater(s[right + 1], s[left - 1])) goLeft = false;
                else goLeft = p - left <= right - p;

                if (goLeft) left--; else right++;
            }
        }

        private static int TicksToBins(int ticks, int step)
            => step <= 1 ? ticks : (int)Math.Round(ticks / (double)step, MidpointRounding.AwayFromZero);
    }
}
