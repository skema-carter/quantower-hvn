using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using HVNAbsorptionDetector.Data;
using Xunit;
using static HVNAbsorptionDetector.Tests.TradeTestData;

namespace HVNAbsorptionDetector.Tests
{
    public class TradeEventQueueTests
    {
        private static string Id(int producer, int i) => producer.ToString(CultureInfo.InvariantCulture) + ":" + i.ToString(CultureInfo.InvariantCulture);

        private static (int producer, int index) ParseId(string id)
        {
            var parts = id.Split(':');
            return (int.Parse(parts[0], CultureInfo.InvariantCulture), int.Parse(parts[1], CultureInfo.InvariantCulture));
        }

        [Fact]
        public void EnqueueDequeueIsFifoWithIncreasingSequenceNumbers()
        {
            var q = new TradeEventQueue(8);
            for (int i = 0; i < 5; i++)
                Assert.True(q.TryEnqueue(Trade(i, 0, 1, AggressorSide.Buy, "t" + i)));

            Assert.Equal(5, q.Count);
            for (int i = 0; i < 5; i++)
            {
                Assert.True(q.TryDequeue(out var t));
                Assert.Equal("t" + i, t.TradeId);
                Assert.Equal(i + 1L, t.SequenceNumber);
            }

            Assert.False(q.TryDequeue(out _));
            Assert.Equal(0, q.Count);
            Assert.Equal(5L, q.EnqueuedCount);
            Assert.Equal(5L, q.DequeuedCount);
        }

        [Fact]
        public void DrainMovesOldestTradesInOrderAndRespectsDestinationSize()
        {
            var q = new TradeEventQueue(16);
            for (int i = 0; i < 10; i++)
                q.TryEnqueue(Trade(i, 0, 1, AggressorSide.Sell, "t" + i));

            var buffer = new TradePrint[4];
            var seen = new List<long>();
            int n;
            while ((n = q.Drain(buffer)) > 0)
            {
                Assert.True(n <= 4);
                for (int i = 0; i < n; i++)
                    seen.Add(buffer[i].SequenceNumber);
            }

            Assert.Equal(Enumerable.Range(1, 10).Select(x => (long)x).ToList(), seen);
            Assert.Equal(0, q.Count);
        }

        [Fact]
        public void WrapAroundKeepsOrder()
        {
            var q = new TradeEventQueue(4);
            long expected = 1;
            for (int round = 0; round < 10; round++)
            {
                Assert.True(q.TryEnqueue(Trade(round, 0, 1, AggressorSide.Buy)));
                Assert.True(q.TryEnqueue(Trade(round, 0, 1, AggressorSide.Buy)));
                Assert.True(q.TryDequeue(out var a));
                Assert.True(q.TryDequeue(out var b));
                Assert.Equal(expected++, a.SequenceNumber);
                Assert.Equal(expected++, b.SequenceNumber);
            }
        }

        [Fact]
        public void CapacityIsEnforcedAndOverflowIsCountedWithoutLosingQueuedTrades()
        {
            var q = new TradeEventQueue(4);
            for (int i = 0; i < 6; i++)
                q.TryEnqueue(Trade(i, 0, 1, AggressorSide.Buy, "t" + i));

            Assert.Equal(4, q.Count);
            Assert.Equal(4, q.HighWaterMark);
            Assert.Equal(2L, q.OverflowCount);
            Assert.Equal(4L, q.EnqueuedCount);
            Assert.Equal(4L, q.LastSequenceNumber); // rejected trades get no sequence number

            var buffer = new TradePrint[10];
            int n = q.Drain(buffer);
            Assert.Equal(4, n);
            Assert.Equal(new[] { "t0", "t1", "t2", "t3" }, buffer.Take(n).Select(t => t.TradeId).ToArray()); // policy: reject newest
        }

        [Fact]
        public void QueueNeverExceedsCapacityOverManyCycles()
        {
            var q = new TradeEventQueue(32);
            var buffer = new TradePrint[7];
            for (int i = 0; i < 2000; i++)
            {
                q.TryEnqueue(Trade(i, 0, 1, AggressorSide.Buy));
                if (i % 3 == 0)
                    q.Drain(buffer);
                Assert.True(q.Count <= q.Capacity);
            }

            Assert.True(q.HighWaterMark <= 32);
            Assert.Equal(2000L, q.EnqueuedCount + q.OverflowCount);
        }

        [Fact]
        public void InvalidCapacityThrows()
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => new TradeEventQueue(0));
        }

        [Fact]
        public void ConcurrentProducersLoseNothingAndKeepPerProducerOrder()
        {
            const int producers = 8, perProducer = 10_000;
            var q = new TradeEventQueue(producers * perProducer);
            RunProducers(producers, perProducer, (p, i) => q.TryEnqueue(Trade(i, p, 1, AggressorSide.Buy, Id(p, i))));

            Assert.Equal((long)producers * perProducer, q.EnqueuedCount);
            Assert.Equal(0L, q.OverflowCount);

            var lastIndex = Enumerable.Repeat(-1, producers).ToArray();
            long lastSeq = 0;
            while (q.TryDequeue(out var t))
            {
                Assert.Equal(lastSeq + 1, t.SequenceNumber); // contiguous and in dequeue order
                lastSeq = t.SequenceNumber;
                var (p, i) = ParseId(t.TradeId!);
                Assert.True(i > lastIndex[p], "per-producer arrival order must be preserved");
                lastIndex[p] = i;
            }

            Assert.Equal((long)producers * perProducer, lastSeq);
            Assert.All(lastIndex, i => Assert.Equal(perProducer - 1, i));
        }

        [Fact]
        public void ConcurrentProducersOverflowIsCountedExactly()
        {
            const int producers = 4, perProducer = 5_000, capacity = 1_000;
            var q = new TradeEventQueue(capacity);
            RunProducers(producers, perProducer, (p, i) => q.TryEnqueue(Trade(i, 0, 1, AggressorSide.Sell)));

            Assert.Equal(capacity, q.Count);
            Assert.Equal((long)capacity, q.EnqueuedCount);
            Assert.Equal((long)(producers * perProducer - capacity), q.OverflowCount);
        }

        [Fact]
        public void ConcurrentProducersWithConcurrentConsumerDeliverEveryTradeInSequence()
        {
            const int producers = 4, perProducer = 20_000;
            var q = new TradeEventQueue(1_000_000);
            var received = new List<TradePrint>(producers * perProducer);
            using var done = new ManualResetEventSlim(false);

            var consumer = new Thread(() =>
            {
                var buffer = new TradePrint[256];
                while (true)
                {
                    bool finished = done.IsSet;
                    int n;
                    while ((n = q.Drain(buffer)) > 0)
                        received.AddRange(buffer.Take(n));
                    if (finished)
                        break;
                    Thread.Yield();
                }
            });
            consumer.Start();
            RunProducers(producers, perProducer, (p, i) => q.TryEnqueue(Trade(i, 0, 1, AggressorSide.Buy, Id(p, i))));
            done.Set();
            consumer.Join();

            Assert.Equal(producers * perProducer, received.Count);
            for (int k = 0; k < received.Count; k++)
                Assert.Equal(k + 1L, received[k].SequenceNumber);
            Assert.Equal(producers * perProducer, received.Select(t => t.TradeId).Distinct().Count());
        }

        private static void RunProducers(int producers, int perProducer, Action<int, int> produce)
        {
            using var start = new ManualResetEventSlim(false);
            var threads = Enumerable.Range(0, producers).Select(p => new Thread(() =>
            {
                start.Wait();
                for (int i = 0; i < perProducer; i++)
                    produce(p, i);
            })).ToList();

            threads.ForEach(t => t.Start());
            start.Set();
            threads.ForEach(t => t.Join());
        }
    }
}
