using System;
using System.Collections.Generic;

namespace HVNAbsorptionDetector.Data
{
    /// <summary>
    /// Detects repeated provider trade ids with a bounded memory of the most recent <see cref="Capacity"/> distinct ids.
    /// Not thread-safe: used by <see cref="TradeStreamProcessor"/> on the indicator update thread.
    /// </summary>
    /// <remarks>
    /// <list type="bullet">
    /// <item>Only the trade id is used. Trades are never treated as duplicates because time, price and size match:
    /// separate executions legitimately share those values.</item>
    /// <item>Trades without an id are never deduplicated (no reliable key); they are counted in
    /// <see cref="MissingIdCount"/>.</item>
    /// <item>Ids are compared ordinally (case-sensitive), exactly as delivered.</item>
    /// <item>When full, the oldest remembered id is forgotten (FIFO). A repeat that arrives after more than
    /// <see cref="Capacity"/> newer distinct ids is no longer detected.</item>
    /// </list>
    /// </remarks>
    public sealed class TradeDeduplicator
    {
        private readonly HashSet<string> seen;
        private readonly string[] order;
        private int next;   // ring slot that receives the next id
        private int count;

        public TradeDeduplicator(int capacity)
        {
            if (capacity < 1)
                throw new ArgumentOutOfRangeException(nameof(capacity), capacity, "Deduplication capacity must be at least 1.");
            order = new string[capacity];
            seen = new HashSet<string>(Math.Min(capacity, 65_536), StringComparer.Ordinal);
        }

        public int Capacity => order.Length;

        /// <summary>Number of ids currently remembered.</summary>
        public int Count => count;

        public long DuplicateCount { get; private set; }

        public long UniqueCount { get; private set; }

        public long MissingIdCount { get; private set; }

        /// <summary>
        /// Returns true when <paramref name="tradeId"/> was already seen (within the bounded history); otherwise
        /// remembers it and returns false. Null or empty ids always return false.
        /// </summary>
        public bool IsDuplicate(string? tradeId)
        {
            if (string.IsNullOrEmpty(tradeId))
            {
                MissingIdCount++;
                return false;
            }

            if (seen.Contains(tradeId))
            {
                DuplicateCount++;
                return true;
            }

            if (count == order.Length)
                seen.Remove(order[next]);
            else
                count++;

            order[next] = tradeId;
            seen.Add(tradeId);
            next = next + 1 == order.Length ? 0 : next + 1;
            UniqueCount++;
            return false;
        }

        public void Clear()
        {
            seen.Clear();
            Array.Clear(order, 0, order.Length);
            next = count = 0;
            DuplicateCount = UniqueCount = MissingIdCount = 0;
        }
    }
}
