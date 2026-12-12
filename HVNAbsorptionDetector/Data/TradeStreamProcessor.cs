using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using HVNAbsorptionDetector.Configuration;

namespace HVNAbsorptionDetector.Data
{
    public enum TradeProcessOutcome
    {
        Accepted = 0,

        /// <summary>The trade id was already processed; the trade was not aggregated.</summary>
        Duplicate = 1,

        /// <summary>Defensive: a trade with a non-positive/non-finite quantity or unset timestamp (cannot come from the factory).</summary>
        Invalid = 2,
    }

    /// <summary>Counters of the processor (a consistent copy; safe to hand to other threads).</summary>
    public sealed class TradeProcessorStatistics
    {
        public static readonly TradeProcessorStatistics Empty = new TradeProcessorStatistics();

        /// <summary>Trades aggregated (after deduplication).</summary>
        public long AcceptedTrades { get; init; }
        public long DuplicateTrades { get; init; }
        public long TradesWithoutId { get; init; }
        public long InvalidTrades { get; init; }

        /// <summary>Trades whose timestamp was earlier than the latest trade timestamp already processed.</summary>
        public long OutOfOrderTrades { get; init; }

        /// <summary>Largest amount by which an out-of-order trade was late.</summary>
        public TimeSpan MaxLateness { get; init; }

        /// <summary>Out-of-order trades older than every rolling window (aggregated in totals, in no window).</summary>
        public long LateBeyondAllWindows { get; init; }

        /// <summary>Trades removed from windows early because <c>MaxWindowEntries</c> was reached.</summary>
        public long WindowEvictions { get; init; }

        /// <summary>Trades whose queue sequence number was not greater than the previous one (should stay 0).</summary>
        public long SequenceViolations { get; init; }

        public long LastSequenceNumber { get; init; }

        /// <summary>Timestamp of the most recently processed trade (arrival order).</summary>
        public DateTime? LastProcessedTimestampUtc { get; init; }

        /// <summary>Latest trade timestamp processed so far.</summary>
        public DateTime? MaxTradeTimestampUtc { get; init; }

        public DateTime? ClockUtc { get; init; }

        /// <summary>Trades currently held for window expiry.</summary>
        public int WindowEntryCount { get; init; }

        /// <summary>Distinct tick indices in the cumulative per-price table.</summary>
        public int PriceLevelCount { get; init; }
    }

    /// <summary>
    /// Aggregates normalized live trades into global totals, cumulative per-price totals and rolling time windows.
    /// Independent of Quantower. Not thread-safe: the indicator calls it only while holding its processing lock.
    /// </summary>
    /// <remarks>
    /// <para><b>Rolling windows.</b> One ring buffer of compact trade entries is shared by all windows. Each window
    /// keeps running totals, a per-tick table and the ring index of its oldest trade. Adding a trade is O(windows);
    /// each trade is expired at most once per window. Nothing ever rescans history. Memory is bounded by
    /// <c>MaxWindowEntries</c>; if that is reached, the oldest trade is evicted early and counted.</para>
    /// <para><b>Window membership.</b> The processor clock is the latest trade timestamp seen (or a later time given
    /// to <see cref="AdvanceTime"/>). A trade belongs to window L while <c>clock - L &lt; t &lt;= clock</c>: a trade
    /// exactly L old has expired.</para>
    /// <para><b>Out-of-order trades</b> (timestamp earlier than one already processed) are counted and handled
    /// deterministically in arrival order. They are always added to the global and per-price totals. They join each
    /// window whose range still contains their original timestamp, at the current clock time, so they expire one
    /// window length after the clock time at which they arrived. Trades older than every window join none and are counted.</para>
    /// <para><b>Duplicates</b> are dropped by trade id before any aggregation (see <see cref="TradeDeduplicator"/>).</para>
    /// </remarks>
    public sealed class TradeStreamProcessor : IOrderFlowQuery
    {
        public const int InitialRingCapacity = 1024;

        private struct WindowEntry
        {
            public long TimeTicks;   // effective (clock) time the trade entered the windows
            public long Tick;
            public double Quantity;
            public AggressorSide Side;
            public ushort Mask;      // bit i set = trade counted in windows[i]
        }

        private sealed class RollingWindow
        {
            public RollingWindow(TimeSpan length, int bit)
            {
                Length = length;
                LengthTicks = length.Ticks;
                Bit = (ushort)(1 << bit);
            }

            public readonly TimeSpan Length;
            public readonly long LengthTicks;
            public readonly ushort Bit;
            public long Start;                 // absolute ring index of the oldest entry not yet expired from this window
            public FlowAccumulator Totals;
            public readonly Dictionary<long, FlowAccumulator> Levels = new Dictionary<long, FlowAccumulator>();
        }

        private readonly RollingWindow[] windows;
        private readonly TimeSpan[] windowLengths;
        private readonly TradeDeduplicator dedup;
        private readonly int maxWindowEntries;
        private readonly int maxRingCapacity;
        private readonly Dictionary<long, FlowAccumulator> cumulative = new Dictionary<long, FlowAccumulator>();

        private FlowAccumulator global;
        private WindowEntry[] ring;
        private long head;   // absolute index of the next entry to write
        private long tail;   // absolute index of the oldest entry still needed by some window

        private bool hasClock;
        private long clockTicks;
        private bool hasTradeTime;
        private long maxTradeTicks;

        private long accepted, invalid, outOfOrder, lateBeyondWindows, evictions, sequenceViolations, lastSequence;
        private long maxLatenessTicks;
        private DateTime? lastProcessedTimestamp;

        public TradeStreamProcessor()
            : this(new TradeFlowSettings())
        {
        }

        public TradeStreamProcessor(TradeFlowSettings settings)
        {
            if (settings == null) throw new ArgumentNullException(nameof(settings));
            var s = settings.Normalized();

            windowLengths = s.RollingWindows.ToArray();
            windows = new RollingWindow[windowLengths.Length];
            for (int i = 0; i < windows.Length; i++)
                windows[i] = new RollingWindow(windowLengths[i], i);

            dedup = new TradeDeduplicator(s.DeduplicationCapacity);
            maxWindowEntries = s.MaxWindowEntries;
            maxRingCapacity = RoundUpToPowerOfTwo(maxWindowEntries);
            ring = new WindowEntry[Math.Min(InitialRingCapacity, maxRingCapacity)];
        }

        public IReadOnlyList<TimeSpan> Windows => windowLengths;

        public DateTime? ClockUtc => hasClock ? new DateTime(clockTicks, DateTimeKind.Utc) : (DateTime?)null;

        /// <summary>Totals of every accepted trade since construction or <see cref="Reset"/>.</summary>
        public OrderFlowTotals GlobalTotals => global.ToTotals();

        public TradeProcessorStatistics Statistics => new TradeProcessorStatistics
        {
            AcceptedTrades = accepted,
            DuplicateTrades = dedup.DuplicateCount,
            TradesWithoutId = dedup.MissingIdCount,
            InvalidTrades = invalid,
            OutOfOrderTrades = outOfOrder,
            MaxLateness = TimeSpan.FromTicks(maxLatenessTicks),
            LateBeyondAllWindows = lateBeyondWindows,
            WindowEvictions = evictions,
            SequenceViolations = sequenceViolations,
            LastSequenceNumber = lastSequence,
            LastProcessedTimestampUtc = lastProcessedTimestamp,
            MaxTradeTimestampUtc = hasTradeTime ? new DateTime(maxTradeTicks, DateTimeKind.Utc) : (DateTime?)null,
            ClockUtc = ClockUtc,
            WindowEntryCount = (int)(head - tail),
            PriceLevelCount = cumulative.Count,
        };

        /// <summary>Aggregates one trade. Trades must be passed in arrival (sequence) order.</summary>
        public TradeProcessOutcome Process(in TradePrint trade)
        {
            double qty = trade.Quantity;
            if (!(qty > 0) || double.IsInfinity(qty) || trade.TimestampUtc.Ticks == 0)
            {
                invalid++;
                return TradeProcessOutcome.Invalid;
            }

            if (trade.SequenceNumber > 0)
            {
                if (trade.SequenceNumber <= lastSequence)
                    sequenceViolations++;
                else
                    lastSequence = trade.SequenceNumber;
            }

            if (dedup.IsDuplicate(trade.TradeId))
                return TradeProcessOutcome.Duplicate;

            long ts = trade.TimestampUtc.Ticks;
            if (!hasTradeTime || ts >= maxTradeTicks)
            {
                maxTradeTicks = ts;
                hasTradeTime = true;
            }
            else
            {
                outOfOrder++;
                long late = maxTradeTicks - ts;
                if (late > maxLatenessTicks)
                    maxLatenessTicks = late;
            }

            if (!hasClock || ts > clockTicks)
            {
                clockTicks = ts;
                hasClock = true;
            }

            Expire(clockTicks);

            var side = trade.AggressorSide;
            long tick = trade.TickIndex;
            global.Add(side, qty);
            CollectionsMarshal.GetValueRefOrAddDefault(cumulative, tick, out _).Add(side, qty);

            ushort mask = 0;
            for (int i = 0; i < windows.Length; i++)
            {
                var w = windows[i];
                if (ts > clockTicks - w.LengthTicks)
                {
                    mask |= w.Bit;
                    w.Totals.Add(side, qty);
                    CollectionsMarshal.GetValueRefOrAddDefault(w.Levels, tick, out _).Add(side, qty);
                }
            }

            if (mask != 0)
                Append(new WindowEntry { TimeTicks = clockTicks, Tick = tick, Quantity = qty, Side = side, Mask = mask });
            else
                lateBeyondWindows++;

            accepted++;
            lastProcessedTimestamp = trade.TimestampUtc;
            return TradeProcessOutcome.Accepted;
        }

        /// <summary>
        /// Moves the window clock forward to <paramref name="nowUtc"/> (if later) and expires trades. Without calls to this
        /// method the windows are evaluated at the latest trade time. Earlier times are ignored.
        /// </summary>
        public void AdvanceTime(DateTime nowUtc)
        {
            long now = nowUtc.Ticks;
            if (hasClock && now <= clockTicks)
                return;
            clockTicks = now;
            hasClock = true;
            Expire(clockTicks);
        }

        /// <summary>Clears all aggregates, statistics and the duplicate history.</summary>
        public void Reset()
        {
            global = default;
            cumulative.Clear();
            foreach (var w in windows)
            {
                w.Totals = default;
                w.Levels.Clear();
                w.Start = 0;
            }

            ring = new WindowEntry[Math.Min(InitialRingCapacity, maxRingCapacity)];
            head = tail = 0;
            hasClock = hasTradeTime = false;
            clockTicks = maxTradeTicks = 0;
            accepted = invalid = outOfOrder = lateBeyondWindows = evictions = sequenceViolations = lastSequence = 0;
            maxLatenessTicks = 0;
            lastProcessedTimestamp = null;
            dedup.Clear();
        }

        // ------------------------------------------------------------------ Queries: rolling windows
        public OrderFlowTotals GetFlowAtPrice(long tickIndex, TimeSpan timeWindow)
            => GetWindow(timeWindow).Levels.TryGetValue(tickIndex, out var a) ? a.ToTotals() : OrderFlowTotals.Empty;

        public OrderFlowTotals GetFlowInPriceRange(long lowerTick, long upperTick, TimeSpan timeWindow)
            => SumRange(GetWindow(timeWindow).Levels, lowerTick, upperTick);

        public TradeWindowStats GetWindowStats(TimeSpan timeWindow)
        {
            var w = GetWindow(timeWindow);
            return new TradeWindowStats(w.Length, w.Totals.ToTotals(), w.Levels.Count, ClockUtc);
        }

        /// <summary>Stats of every configured window, shortest first.</summary>
        public TradeWindowStats[] GetAllWindowStats()
        {
            var result = new TradeWindowStats[windows.Length];
            var clock = ClockUtc;
            for (int i = 0; i < windows.Length; i++)
                result[i] = new TradeWindowStats(windows[i].Length, windows[i].Totals.ToTotals(), windows[i].Levels.Count, clock);
            return result;
        }

        public double GetVolumeAtPrice(long tickIndex, TimeSpan timeWindow) => GetFlowAtPrice(tickIndex, timeWindow).TotalVolume;
        public double GetBuyVolumeAtPrice(long tickIndex, TimeSpan timeWindow) => GetFlowAtPrice(tickIndex, timeWindow).BuyVolume;
        public double GetSellVolumeAtPrice(long tickIndex, TimeSpan timeWindow) => GetFlowAtPrice(tickIndex, timeWindow).SellVolume;
        public double GetDeltaAtPrice(long tickIndex, TimeSpan timeWindow) => GetFlowAtPrice(tickIndex, timeWindow).Delta;

        public double GetVolumeInPriceRange(long lowerTick, long upperTick, TimeSpan timeWindow) => GetFlowInPriceRange(lowerTick, upperTick, timeWindow).TotalVolume;
        public double GetBuyVolumeInPriceRange(long lowerTick, long upperTick, TimeSpan timeWindow) => GetFlowInPriceRange(lowerTick, upperTick, timeWindow).BuyVolume;
        public double GetSellVolumeInPriceRange(long lowerTick, long upperTick, TimeSpan timeWindow) => GetFlowInPriceRange(lowerTick, upperTick, timeWindow).SellVolume;
        public double GetDeltaInPriceRange(long lowerTick, long upperTick, TimeSpan timeWindow) => GetFlowInPriceRange(lowerTick, upperTick, timeWindow).Delta;

        // ------------------------------------------------------------------ Queries: cumulative (since start/reset)
        public OrderFlowTotals GetCumulativeFlowAtPrice(long tickIndex)
            => cumulative.TryGetValue(tickIndex, out var a) ? a.ToTotals() : OrderFlowTotals.Empty;

        public OrderFlowTotals GetCumulativeFlowInPriceRange(long lowerTick, long upperTick)
            => SumRange(cumulative, lowerTick, upperTick);

        /// <summary>Every price level traded since start/reset, ascending by tick. Allocates; not for per-trade use.</summary>
        public PriceLevelFlow[] GetCumulativeLevels()
            => cumulative.OrderBy(kv => kv.Key).Select(kv => new PriceLevelFlow(kv.Key, kv.Value.ToTotals())).ToArray();

        // ------------------------------------------------------------------ Internals
        private RollingWindow GetWindow(TimeSpan timeWindow)
        {
            foreach (var w in windows)
            {
                if (w.LengthTicks == timeWindow.Ticks)
                    return w;
            }

            throw new ArgumentException(
                $"No rolling window of {timeWindow} is configured (configured: {string.Join(", ", windowLengths)}).", nameof(timeWindow));
        }

        private static OrderFlowTotals SumRange(Dictionary<long, FlowAccumulator> levels, long lowerTick, long upperTick)
        {
            if (upperTick < lowerTick)
                throw new ArgumentException($"upperTick ({upperTick}) is below lowerTick ({lowerTick}).", nameof(upperTick));

            var sum = new FlowAccumulator();
            long span = upperTick - lowerTick; // may overflow to negative for extreme inputs
            if (span >= 0 && span < levels.Count)
            {
                for (long t = lowerTick; ; t++)
                {
                    if (levels.TryGetValue(t, out var a))
                        sum.Add(in a);
                    if (t == upperTick)
                        break;
                }
            }
            else
            {
                foreach (var kv in levels)
                {
                    if (kv.Key >= lowerTick && kv.Key <= upperTick)
                    {
                        var a = kv.Value;
                        sum.Add(in a);
                    }
                }
            }

            return sum.ToTotals();
        }

        private void Expire(long now)
        {
            if (windows.Length == 0)
            {
                tail = head;
                return;
            }

            int ringMask = ring.Length - 1;
            long minStart = long.MaxValue;
            foreach (var w in windows)
            {
                long limit = now - w.LengthTicks;
                while (w.Start < head)
                {
                    ref var e = ref ring[w.Start & ringMask];
                    if (e.TimeTicks > limit)
                        break;
                    if ((e.Mask & w.Bit) != 0)
                        RemoveFromWindow(w, in e);
                    w.Start++;
                }

                if (w.Start < minStart)
                    minStart = w.Start;
            }

            tail = minStart;
        }

        private void Append(WindowEntry entry)
        {
            if (head - tail >= maxWindowEntries)
                EvictOldest();
            if (head - tail == ring.Length)
                Grow();

            ring[head & (ring.Length - 1)] = entry;
            head++;
        }

        private void EvictOldest()
        {
            ref var e = ref ring[tail & (ring.Length - 1)];
            foreach (var w in windows)
            {
                if (w.Start != tail)
                    continue; // this window already expired the entry
                if ((e.Mask & w.Bit) != 0)
                    RemoveFromWindow(w, in e);
                w.Start++;
            }

            tail++;
            evictions++;
        }

        private void Grow()
        {
            int newCapacity = Math.Min(ring.Length * 2, maxRingCapacity);
            if (newCapacity <= ring.Length)
                throw new InvalidOperationException("Window ring cannot grow; MaxWindowEntries invariant violated.");

            var bigger = new WindowEntry[newCapacity];
            int oldMask = ring.Length - 1, newMask = newCapacity - 1;
            for (long i = tail; i < head; i++)
                bigger[i & newMask] = ring[i & oldMask];
            ring = bigger;
        }

        private static void RemoveFromWindow(RollingWindow w, in WindowEntry e)
        {
            w.Totals.Subtract(e.Side, e.Quantity);
            if (w.Levels.TryGetValue(e.Tick, out var level))
            {
                level.Subtract(e.Side, e.Quantity);
                if (level.TradeCount == 0)
                    w.Levels.Remove(e.Tick);
                else
                    w.Levels[e.Tick] = level;
            }
        }

        private static int RoundUpToPowerOfTwo(int v)
        {
            int p = 1;
            while (p < v && p < (1 << 30))
                p <<= 1;
            return p;
        }
    }
}
