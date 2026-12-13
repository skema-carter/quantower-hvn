using System;
using HVNAbsorptionDetector.Data;

namespace HVNAbsorptionDetector.Absorption
{
    /// <summary>
    /// The trades of ONE interaction, in a rolling time window. It starts empty when the interaction starts, so trades
    /// from before the revisit (or from an earlier interaction) can never contaminate it.
    /// </summary>
    /// <remarks>
    /// Aggressor sums reuse Task 002's <see cref="FlowAccumulator"/> (unknown volume never enters delta). Price
    /// extremes use a per-tick trade count over the small fixed price range the interaction can span
    /// (zone ± exit distance), so expiring the high or low costs at most one scan of that range. Memory is bounded
    /// by <c>maxEntries</c>; when it is reached the oldest trade is dropped early and counted.
    /// </remarks>
    public sealed class AbsorptionObservation
    {
        private struct Entry
        {
            public long TimeTicks;
            public long Tick;
            public double Quantity;
            public AggressorSide Side;
        }

        private readonly int maxEntries;
        private readonly int maxRingCapacity;
        private readonly long minTick;
        private readonly int[] counts;

        private Entry[] ring;
        private long head;   // absolute index of the next entry
        private long tail;   // absolute index of the oldest entry
        private FlowAccumulator flow;
        private long high;
        private long low;

        public AbsorptionObservation(DateTime startUtc, long minTick, long maxTick, int maxEntries)
        {
            if (maxTick < minTick) throw new ArgumentException("maxTick is below minTick.", nameof(maxTick));
            if (maxTick - minTick > 1_000_000) throw new ArgumentException("Observation price range is too wide.", nameof(maxTick));
            if (maxEntries < 1) throw new ArgumentOutOfRangeException(nameof(maxEntries));

            StartUtc = startUtc;
            this.minTick = minTick;
            MaxTick = maxTick;
            counts = new int[maxTick - minTick + 1];
            this.maxEntries = maxEntries;
            int p = 1;
            while (p < maxEntries && p < (1 << 30))
                p <<= 1;
            maxRingCapacity = p;
            ring = new Entry[Math.Min(256, maxRingCapacity)];
        }

        /// <summary>Start of the interaction (the observation never contains earlier trades).</summary>
        public DateTime StartUtc { get; }

        public long MinTick => minTick;

        public long MaxTick { get; }

        public int Count => (int)(head - tail);

        /// <summary>Trades dropped early because <c>maxEntries</c> was reached.</summary>
        public long TruncatedTrades { get; private set; }

        public OrderFlowTotals Totals => flow.ToTotals();

        /// <summary>Tick of the oldest trade in the window (the reference for price progress).</summary>
        public long OpenTick => Count > 0 ? ring[tail & (ring.Length - 1)].Tick : 0;

        public long HighTick => Count > 0 ? high : 0;

        public long LowTick => Count > 0 ? low : 0;

        /// <summary>Time of the oldest trade in the window; <see cref="StartUtc"/> when empty.</summary>
        public DateTime OldestTimeUtc => Count > 0 ? new DateTime(ring[tail & (ring.Length - 1)].TimeTicks, DateTimeKind.Utc) : StartUtc;

        /// <summary>Adds a trade. Returns false (and adds nothing) when the tick is outside the observation range.</summary>
        public bool TryAdd(long timeTicks, long tick, double quantity, AggressorSide side)
        {
            if (tick < minTick || tick > MaxTick)
                return false;

            if (Count >= maxEntries)
            {
                RemoveOldest();
                TruncatedTrades++;
            }

            if (Count == ring.Length)
                Grow();

            ring[head & (ring.Length - 1)] = new Entry { TimeTicks = timeTicks, Tick = tick, Quantity = quantity, Side = side };
            head++;
            flow.Add(side, quantity);
            counts[tick - minTick]++;
            if (Count == 1)
            {
                high = low = tick;
            }
            else
            {
                if (tick > high) high = tick;
                if (tick < low) low = tick;
            }

            return true;
        }

        /// <summary>Removes every trade with time &lt;= <paramref name="limitTicks"/> (i.e. at least one window old).</summary>
        public void ExpireThrough(long limitTicks)
        {
            while (Count > 0 && ring[tail & (ring.Length - 1)].TimeTicks <= limitTicks)
                RemoveOldest();
        }

        private void RemoveOldest()
        {
            var e = ring[tail & (ring.Length - 1)];
            ring[tail & (ring.Length - 1)] = default;
            tail++;
            flow.Subtract(e.Side, e.Quantity);

            int idx = (int)(e.Tick - minTick);
            counts[idx]--;
            if (Count == 0 || counts[idx] > 0)
                return;

            if (e.Tick == high)
            {
                int i = idx;
                while (counts[i] == 0) i--;
                high = minTick + i;
            }

            if (e.Tick == low)
            {
                int i = idx;
                while (counts[i] == 0) i++;
                low = minTick + i;
            }
        }

        private void Grow()
        {
            int newCapacity = Math.Min(ring.Length * 2, maxRingCapacity);
            if (newCapacity <= ring.Length)
                throw new InvalidOperationException("Observation ring cannot grow; capacity invariant violated.");
            var bigger = new Entry[newCapacity];
            int oldMask = ring.Length - 1, newMask = newCapacity - 1;
            for (long i = tail; i < head; i++)
                bigger[i & newMask] = ring[i & oldMask];
            ring = bigger;
        }
    }
}
