using System;
using System.Threading;

namespace HVNAbsorptionDetector.Data
{
    /// <summary>
    /// Thread-safe, bounded FIFO of <see cref="TradePrint"/> between the market-data callback (producers) and the
    /// indicator update cycle (consumer).
    /// </summary>
    /// <remarks>
    /// <list type="bullet">
    /// <item>Fixed-size ring buffer allocated once: the queue can never grow beyond <see cref="Capacity"/>, and
    /// enqueueing does not allocate.</item>
    /// <item>Each accepted trade gets the next <see cref="TradePrint.SequenceNumber"/> (1, 2, 3, ...) inside the same
    /// lock that stores it, so sequence order equals dequeue order equals arrival order.</item>
    /// <item>Overflow policy: when full, the NEW trade is rejected (never silently overwrites queued trades) and
    /// <see cref="OverflowCount"/> is incremented. Rejected trades get no sequence number.</item>
    /// <item>The lock is held only for a struct copy, so producers never wait on aggregation work.</item>
    /// </list>
    /// </remarks>
    public sealed class TradeEventQueue
    {
        private readonly object gate = new object();
        private readonly TradePrint[] buffer;
        private int head;   // index of the oldest queued trade
        private int count;
        private long lastSequence;
        private long enqueuedCount;
        private long dequeuedCount;
        private long overflowCount;
        private int highWaterMark;

        public TradeEventQueue(int capacity)
        {
            if (capacity < 1)
                throw new ArgumentOutOfRangeException(nameof(capacity), capacity, "Queue capacity must be at least 1.");
            buffer = new TradePrint[capacity];
        }

        public int Capacity => buffer.Length;

        /// <summary>Current queue depth.</summary>
        public int Count
        {
            get { lock (gate) return count; }
        }

        /// <summary>Largest depth observed since construction or <see cref="Clear"/>.</summary>
        public int HighWaterMark
        {
            get { lock (gate) return highWaterMark; }
        }

        /// <summary>Trades rejected because the queue was full.</summary>
        public long OverflowCount => Interlocked.Read(ref overflowCount);

        public long EnqueuedCount => Interlocked.Read(ref enqueuedCount);

        public long DequeuedCount => Interlocked.Read(ref dequeuedCount);

        /// <summary>Sequence number given to the most recently accepted trade (0 = none yet).</summary>
        public long LastSequenceNumber
        {
            get { lock (gate) return lastSequence; }
        }

        /// <summary>Stores a copy of <paramref name="trade"/> with the next sequence number. False when full.</summary>
        public bool TryEnqueue(in TradePrint trade)
        {
            lock (gate)
            {
                if (count == buffer.Length)
                {
                    overflowCount++;
                    return false;
                }

                int tail = head + count;
                if (tail >= buffer.Length)
                    tail -= buffer.Length;

                buffer[tail] = trade.WithSequence(++lastSequence);
                count++;
                enqueuedCount++;
                if (count > highWaterMark)
                    highWaterMark = count;
                return true;
            }
        }

        public bool TryDequeue(out TradePrint trade)
        {
            lock (gate)
            {
                if (count == 0)
                {
                    trade = default;
                    return false;
                }

                trade = buffer[head];
                buffer[head] = default; // release string references
                head = head + 1 == buffer.Length ? 0 : head + 1;
                count--;
                dequeuedCount++;
                return true;
            }
        }

        /// <summary>
        /// Moves up to <c>destination.Length</c> of the oldest trades into <paramref name="destination"/>, in arrival
        /// order. Returns how many were copied.
        /// </summary>
        public int Drain(TradePrint[] destination)
        {
            if (destination == null) throw new ArgumentNullException(nameof(destination));

            lock (gate)
            {
                int n = Math.Min(count, destination.Length);
                for (int i = 0; i < n; i++)
                {
                    destination[i] = buffer[head];
                    buffer[head] = default;
                    head = head + 1 == buffer.Length ? 0 : head + 1;
                }

                count -= n;
                dequeuedCount += n;
                return n;
            }
        }

        /// <summary>Discards queued trades and resets the depth statistics (sequence numbers keep increasing).</summary>
        public void Clear()
        {
            lock (gate)
            {
                Array.Clear(buffer, 0, buffer.Length);
                head = 0;
                count = 0;
                highWaterMark = 0;
            }
        }
    }
}
