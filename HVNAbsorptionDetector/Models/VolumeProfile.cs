using System;
using System.Collections.Generic;

namespace HVNAbsorptionDetector.Models
{
    /// <summary>
    /// Volume traded at a single price level. Buy/Sell/Delta are only meaningful when the
    /// data provider classifies aggressor side; otherwise they are zero.
    /// </summary>
    public readonly struct LevelVolume : IEquatable<LevelVolume>
    {
        public LevelVolume(double total, double buy, double sell, double delta)
        {
            Total = total;
            Buy = buy;
            Sell = sell;
            Delta = delta;
        }

        public double Total { get; }
        public double Buy { get; }
        public double Sell { get; }

        /// <summary>Delta as reported by the provider (normally Buy - Sell).</summary>
        public double Delta { get; }

        public LevelVolume Add(LevelVolume other)
            => new LevelVolume(Total + other.Total, Buy + other.Buy, Sell + other.Sell, Delta + other.Delta);

        public LevelVolume Subtract(LevelVolume other)
            => new LevelVolume(Total - other.Total, Buy - other.Buy, Sell - other.Sell, Delta - other.Delta);

        internal bool IsNegligible(double tolerance)
            => Math.Abs(Total) <= tolerance && Math.Abs(Buy) <= tolerance && Math.Abs(Sell) <= tolerance && Math.Abs(Delta) <= tolerance;

        public bool Equals(LevelVolume other)
            => Total.Equals(other.Total) && Buy.Equals(other.Buy) && Sell.Equals(other.Sell) && Delta.Equals(other.Delta);

        public override bool Equals(object? obj) => obj is LevelVolume other && Equals(other);

        public override int GetHashCode() => HashCode.Combine(Total, Buy, Sell, Delta);

        public override string ToString() => $"Total={Total} Buy={Buy} Sell={Sell} Delta={Delta}";
    }

    /// <summary>
    /// A volume-at-price distribution keyed by integer tick index (price / tickSize).
    /// Prices are never used as dictionary keys, so there is no floating-point equality matching.
    /// Mutated only by the profile engines; detection works on <see cref="ToDistribution"/> copies.
    /// </summary>
    public sealed class VolumeProfile
    {
        /// <summary>Largest number of bins <see cref="ToDistribution"/> will allocate (guards against bad prints).</summary>
        public const int MaxDistributionBins = 1_000_000;

        private const double ZeroTolerance = 1e-9;

        private readonly Dictionary<long, LevelVolume> levels = new Dictionary<long, LevelVolume>();

        // Open times of the bars in this profile that traded at each tick, oldest first. Bars leave a rolling profile
        // oldest-first, so the bar being removed is always at the front of its ticks' queues.
        private readonly Dictionary<long, Queue<DateTime>> tradedBars = new Dictionary<long, Queue<DateTime>>();

        private bool rangeDirty = true;
        private long minTick;
        private long maxTick;

        private bool hasStepOrigin;
        private long stepOrigin;
        private long stepGcd;

        public VolumeProfile(ProfileType type, double tickSize)
        {
            if (!(tickSize > 0) || double.IsInfinity(tickSize))
                throw new ArgumentOutOfRangeException(nameof(tickSize), tickSize, "Tick size must be a positive finite number.");

            Type = type;
            TickSize = tickSize;
        }

        public ProfileType Type { get; }

        public double TickSize { get; }

        public IReadOnlyDictionary<long, LevelVolume> Levels => levels;

        public int LevelCount => levels.Count;

        public bool IsEmpty => levels.Count == 0;

        public int BarCount { get; internal set; }

        public double TotalVolume { get; private set; }

        public double BuyVolume { get; private set; }

        public double SellVolume { get; private set; }

        public double Delta { get; private set; }

        /// <summary>Open time (UTC) of the oldest bar currently in the profile.</summary>
        public DateTime? FirstBarOpenUtc { get; internal set; }

        /// <summary>Close time (UTC) of the newest bar currently in the profile.</summary>
        public DateTime? LastBarCloseUtc { get; internal set; }

        /// <summary>True when the provider supplied any buy/sell classification for the data in this profile.</summary>
        public bool HasAggressorData => BuyVolume + SellVolume > ZeroTolerance;

        /// <summary>Fraction of total volume that carries a buy/sell classification (0..1).</summary>
        public double AggressorCoverage => TotalVolume > ZeroTolerance ? Math.Min(1.0, (BuyVolume + SellVolume) / TotalVolume) : 0.0;

        /// <summary>
        /// Greatest common divisor (in ticks) of the spacing between price levels seen so far. 1 for
        /// tick-level volume analysis; larger when the provider aggregates levels more coarsely.
        /// </summary>
        public int LevelStepTicks => stepGcd <= 0 ? 1 : (int)Math.Min(stepGcd, int.MaxValue);

        public bool TryGetLevel(long tick, out LevelVolume volume) => levels.TryGetValue(tick, out volume);

        public bool TryGetRange(out long lowTick, out long highTick)
        {
            if (levels.Count == 0)
            {
                lowTick = highTick = 0;
                return false;
            }

            EnsureRange();
            lowTick = minTick;
            highTick = maxTick;
            return true;
        }

        /// <summary>
        /// Point of control: the level with the highest total volume. Ties are broken by the level closest
        /// to the middle of the profile range, then by the lower price. Null when the profile is empty.
        /// </summary>
        public long? PocTick
        {
            get
            {
                if (!TryGetRange(out long lo, out long hi))
                    return null;

                double mid2 = (double)lo + hi; // twice the midpoint, avoids fractions
                long best = 0;
                double bestVol = double.NegativeInfinity;
                bool found = false;
                foreach (var kv in levels)
                {
                    double v = kv.Value.Total;
                    if (!found || v > bestVol + Tolerance(v, bestVol))
                    {
                        best = kv.Key; bestVol = v; found = true;
                        continue;
                    }

                    if (Math.Abs(v - bestVol) <= Tolerance(v, bestVol))
                    {
                        double dNew = Math.Abs(2.0 * kv.Key - mid2);
                        double dBest = Math.Abs(2.0 * best - mid2);
                        if (dNew < dBest || (dNew == dBest && kv.Key < best))
                        {
                            best = kv.Key; bestVol = v;
                        }
                    }
                }

                return found ? best : (long?)null;
            }
        }

        /// <summary>
        /// Earliest open time of a bar in this profile that traded inside [<paramref name="lowerTick"/>, <paramref name="upperTick"/>],
        /// or null. Used to draw an HVN zone from where its volume began.
        /// </summary>
        public DateTime? FirstTradedUtc(long lowerTick, long upperTick)
        {
            DateTime? first = null;
            if (upperTick - lowerTick > 100_000)
                return null;
            for (long t = lowerTick; t <= upperTick; t++)
            {
                if (tradedBars.TryGetValue(t, out var q) && q.Count > 0 && (!first.HasValue || q.Peek() < first.Value))
                    first = q.Peek();
            }

            return first;
        }

        internal void AddLevel(long tick, LevelVolume volume, DateTime? barOpenUtc = null)
        {
            if (barOpenUtc.HasValue)
            {
                if (!tradedBars.TryGetValue(tick, out var q))
                    tradedBars[tick] = q = new Queue<DateTime>();
                q.Enqueue(barOpenUtc.Value);
            }

            if (levels.TryGetValue(tick, out var existing))
            {
                levels[tick] = existing.Add(volume);
            }
            else
            {
                levels[tick] = volume;
                rangeDirty = true;
                TrackStep(tick);
            }

            TotalVolume += volume.Total;
            BuyVolume += volume.Buy;
            SellVolume += volume.Sell;
            Delta += volume.Delta;
        }

        internal void SubtractLevel(long tick, LevelVolume volume, DateTime? barOpenUtc = null)
        {
            if (barOpenUtc.HasValue && tradedBars.TryGetValue(tick, out var q))
            {
                if (q.Count > 0 && q.Peek() == barOpenUtc.Value)
                    q.Dequeue();
                if (q.Count == 0)
                    tradedBars.Remove(tick);
            }

            if (!levels.TryGetValue(tick, out var existing))
                throw new InvalidOperationException($"Cannot remove volume from tick {tick}: level not present in {Type} profile.");

            var remaining = existing.Subtract(volume);
            if (remaining.IsNegligible(ZeroTolerance))
            {
                levels.Remove(tick);
                rangeDirty = true;
            }
            else
            {
                levels[tick] = remaining;
            }

            TotalVolume -= volume.Total;
            BuyVolume -= volume.Buy;
            SellVolume -= volume.Sell;
            Delta -= volume.Delta;

            if (levels.Count == 0)
            {
                // Remove accumulated floating-point residue once the profile is empty.
                TotalVolume = BuyVolume = SellVolume = Delta = 0;
            }
        }

        internal void Clear()
        {
            levels.Clear();
            tradedBars.Clear();
            rangeDirty = true;
            hasStepOrigin = false;
            stepOrigin = 0;
            stepGcd = 0;
            BarCount = 0;
            TotalVolume = BuyVolume = SellVolume = Delta = 0;
            FirstBarOpenUtc = null;
            LastBarCloseUtc = null;
        }

        /// <summary>
        /// Copies the profile into a dense, gap-filled array from the lowest to the highest level,
        /// one bin per <see cref="LevelStepTicks"/>. Empty price levels inside the range are zero.
        /// </summary>
        public VolumeDistribution ToDistribution()
        {
            if (!TryGetRange(out long lo, out long hi))
                return VolumeDistribution.Empty;

            int step = LevelStepTicks;
            long bins = (hi - lo) / step + 1;
            if (bins > MaxDistributionBins)
                throw new InvalidOperationException(
                    $"{Type} profile spans {bins} bins (ticks {lo}..{hi}); this exceeds {MaxDistributionBins}. Check for bad prices in the volume data.");

            var volumes = new double[bins];
            foreach (var kv in levels)
                volumes[(kv.Key - lo) / step] += kv.Value.Total;

            return new VolumeDistribution(lo, step, volumes);
        }

        private void TrackStep(long tick)
        {
            if (!hasStepOrigin)
            {
                hasStepOrigin = true;
                stepOrigin = tick;
                return;
            }

            stepGcd = Gcd(stepGcd, Math.Abs(tick - stepOrigin));
        }

        private void EnsureRange()
        {
            if (!rangeDirty)
                return;

            bool first = true;
            foreach (long t in levels.Keys)
            {
                if (first) { minTick = maxTick = t; first = false; continue; }
                if (t < minTick) minTick = t;
                if (t > maxTick) maxTick = t;
            }

            rangeDirty = false;
        }

        private static long Gcd(long a, long b)
        {
            while (b != 0)
            {
                long t = a % b;
                a = b;
                b = t;
            }

            return Math.Abs(a);
        }

        private static double Tolerance(double a, double b)
            => 1e-9 * Math.Max(1.0, Math.Max(Math.Abs(a), Math.Abs(b)));
    }
}
