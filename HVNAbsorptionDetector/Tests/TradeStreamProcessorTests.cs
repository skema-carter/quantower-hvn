using System;
using System.Collections.Generic;
using System.Linq;
using HVNAbsorptionDetector.Configuration;
using HVNAbsorptionDetector.Data;
using HVNAbsorptionDetector.Models;
using Xunit;
using static HVNAbsorptionDetector.Tests.TestData;
using static HVNAbsorptionDetector.Tests.TradeTestData;

namespace HVNAbsorptionDetector.Tests
{
    public class TradeStreamProcessorTests
    {
        // ------------------------------------------------------------------ B. Volume aggregation / delta
        [Fact]
        public void GlobalTotalsSplitBuySellUnknownAndComputeDelta()
        {
            var p = Processor();
            p.Process(Trade(0, 0, 5, AggressorSide.Buy));
            p.Process(Trade(1, 1, 3, AggressorSide.Sell));
            p.Process(Trade(2, 2, 2, AggressorSide.Unknown));

            var g = p.GlobalTotals;
            Assert.Equal(10.0, g.TotalVolume);
            Assert.Equal(5.0, g.BuyVolume);
            Assert.Equal(3.0, g.SellVolume);
            Assert.Equal(2.0, g.UnknownVolume);
            Assert.Equal(8.0, g.ClassifiedVolume);
            Assert.Equal(2.0, g.Delta);
            Assert.Equal(0.8, g.AggressorCoverage, 12);
            Assert.Equal(3L, g.TradeCount);
            Assert.Equal(1L, g.BuyTradeCount);
            Assert.Equal(1L, g.SellTradeCount);
            Assert.Equal(1L, g.UnknownTradeCount);
        }

        [Fact]
        public void UnknownVolumeIsNeverDirectional()
        {
            var p = Processor();
            p.Process(Trade(0, 0, 7, AggressorSide.Unknown));
            p.Process(Trade(1, 0, 4, AggressorSide.Unknown));

            var g = p.GlobalTotals;
            Assert.Equal(11.0, g.TotalVolume);
            Assert.Equal(0.0, g.Delta);
            Assert.Equal(0.0, g.ClassifiedVolume);
            Assert.Equal(0.0, g.AggressorCoverage);
            Assert.Equal(0.0, p.GetDeltaAtPrice(BaseTick, TradeWindows.FiveSeconds));
        }

        [Fact]
        public void ZeroVolumeIsHandledSafely()
        {
            var p = Processor();
            Assert.Equal(0.0, p.GlobalTotals.AggressorCoverage);
            Assert.Equal(0.0, p.GlobalTotals.Delta);
            Assert.Null(p.ClockUtc);
            Assert.True(p.GetWindowStats(TradeWindows.OneSecond).Totals.IsEmpty);
            Assert.Equal(0.0, p.GetVolumeInPriceRange(BaseTick, BaseTick + 10, TradeWindows.SixtySeconds));
            Assert.Equal(0.0, OrderFlowTotals.Empty.AggressorCoverage);
            Assert.Equal(0.0, LiveTradeStatistics.Empty.AggressorCoverage);
        }

        [Fact]
        public void PerPriceAggregationKeepsSidesAndCountsPerTick()
        {
            var p = Processor();
            p.Process(Trade(0, 0, 2, AggressorSide.Buy));
            p.Process(Trade(1, 0, 3, AggressorSide.Sell));
            p.Process(Trade(2, 1, 4, AggressorSide.Buy));
            p.Process(Trade(3, -1, 1, AggressorSide.Unknown));

            var levels = p.GetCumulativeLevels();
            Assert.Equal(new[] { BaseTick - 1, BaseTick, BaseTick + 1 }, levels.Select(l => l.TickIndex).ToArray());

            var at0 = p.GetCumulativeFlowAtPrice(BaseTick);
            Assert.Equal(5.0, at0.TotalVolume);
            Assert.Equal(2.0, at0.BuyVolume);
            Assert.Equal(3.0, at0.SellVolume);
            Assert.Equal(-1.0, at0.Delta);
            Assert.Equal(1L, at0.BuyTradeCount);
            Assert.Equal(1L, at0.SellTradeCount);
            Assert.Equal(0L, at0.UnknownTradeCount);

            var below = p.GetCumulativeFlowAtPrice(BaseTick - 1);
            Assert.Equal(1.0, below.UnknownVolume);
            Assert.Equal(1L, below.UnknownTradeCount);
            Assert.Equal(0.0, p.GetCumulativeFlowAtPrice(BaseTick + 7).TotalVolume);
        }

        [Fact]
        public void MultipleTradesAtIdenticalPriceAccumulate()
        {
            var p = Processor();
            for (int i = 0; i < 10; i++)
                p.Process(Trade(i, 0, 1 + i % 3, i % 2 == 0 ? AggressorSide.Buy : AggressorSide.Sell));

            var f = p.GetFlowAtPrice(BaseTick, TradeWindows.OneSecond);
            // buys at i=0,2,4,6,8 -> sizes 1,3,2,1,3 = 10; sells at i=1,3,5,7,9 -> 2,1,3,2,1 = 9
            Assert.Equal(10.0, f.BuyVolume);
            Assert.Equal(9.0, f.SellVolume);
            Assert.Equal(1.0, f.Delta);
            Assert.Equal(5L, f.BuyTradeCount);
            Assert.Equal(5L, f.SellTradeCount);
            Assert.Equal(1, p.GetWindowStats(TradeWindows.OneSecond).UniquePriceLevels);
        }

        [Fact]
        public void PriceRangeQueriesSumInclusiveRangeOnBothCodePaths()
        {
            var p = Processor();
            p.Process(Trade(0, -3, 1, AggressorSide.Buy));
            p.Process(Trade(0, 0, 2, AggressorSide.Sell));
            p.Process(Trade(0, 2, 4, AggressorSide.Buy));
            p.Process(Trade(0, 5, 8, AggressorSide.Unknown));

            var w = TradeWindows.FifteenSeconds;
            // narrow (tick loop) path: span 2 < 4 levels
            var narrow = p.GetFlowInPriceRange(BaseTick, BaseTick + 2, w);
            Assert.Equal(6.0, narrow.TotalVolume);
            Assert.Equal(2.0, narrow.Delta);
            // wide (dictionary scan) path: span 1000 >= 4 levels
            var wide = p.GetFlowInPriceRange(BaseTick - 500, BaseTick + 500, w);
            Assert.Equal(15.0, wide.TotalVolume);
            Assert.Equal(8.0, wide.UnknownVolume);
            Assert.Equal(4L, wide.TradeCount);
            // single tick range equals the per-price query
            Assert.Equal(p.GetFlowAtPrice(BaseTick + 5, w).TotalVolume, p.GetFlowInPriceRange(BaseTick + 5, BaseTick + 5, w).TotalVolume);
            Assert.Equal(15.0, p.GetCumulativeFlowInPriceRange(long.MinValue, long.MaxValue).TotalVolume);
            Assert.Throws<ArgumentException>(() => p.GetFlowInPriceRange(BaseTick + 1, BaseTick, w));
        }

        [Fact]
        public void TaskThreeQueryInterfaceIsConsistent()
        {
            var p = Processor();
            p.Process(Trade(0, 0, 6, AggressorSide.Buy));
            p.Process(Trade(1, 0, 2, AggressorSide.Sell));
            p.Process(Trade(2, 1, 3, AggressorSide.Sell));
            p.Process(Trade(3, 1, 1, AggressorSide.Unknown));

            IOrderFlowQuery q = p;
            var w = TradeWindows.ThirtySeconds;
            Assert.Equal(8.0, q.GetVolumeAtPrice(BaseTick, w));
            Assert.Equal(6.0, q.GetBuyVolumeAtPrice(BaseTick, w));
            Assert.Equal(2.0, q.GetSellVolumeAtPrice(BaseTick, w));
            Assert.Equal(4.0, q.GetDeltaAtPrice(BaseTick, w));
            Assert.Equal(12.0, q.GetVolumeInPriceRange(BaseTick, BaseTick + 1, w));
            Assert.Equal(6.0, q.GetBuyVolumeInPriceRange(BaseTick, BaseTick + 1, w));
            Assert.Equal(5.0, q.GetSellVolumeInPriceRange(BaseTick, BaseTick + 1, w));
            Assert.Equal(1.0, q.GetDeltaInPriceRange(BaseTick, BaseTick + 1, w));
            Assert.Equal(TradeWindows.Standard.ToArray(), q.Windows.ToArray());
            Assert.Equal(T0.AddMilliseconds(3), q.ClockUtc);
        }

        [Fact]
        public void UnconfiguredWindowIsRejected()
        {
            var p = Processor();
            Assert.Throws<ArgumentException>(() => p.GetVolumeAtPrice(BaseTick, TimeSpan.FromSeconds(2)));
        }

        [Fact]
        public void CustomWindowsAreSupported()
        {
            var p = Processor(s => s.RollingWindows = new[] { TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2) });
            Assert.Equal(new[] { TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(10) }, p.Windows.ToArray());

            p.Process(Trade(0, 0, 1, AggressorSide.Buy));
            p.Process(Trade(2000, 0, 1, AggressorSide.Buy));
            Assert.Equal(1.0, p.GetVolumeAtPrice(BaseTick, TimeSpan.FromSeconds(2)));
            Assert.Equal(2.0, p.GetVolumeAtPrice(BaseTick, TimeSpan.FromSeconds(10)));
        }

        // ------------------------------------------------------------------ C. Time windows
        [Fact]
        public void OneSecondWindowExpires() => AssertWindowExpiry(TradeWindows.OneSecond);

        [Fact]
        public void FiveSecondWindowExpires() => AssertWindowExpiry(TradeWindows.FiveSeconds);

        [Fact]
        public void FifteenSecondWindowExpires() => AssertWindowExpiry(TradeWindows.FifteenSeconds);

        [Fact]
        public void ThirtySecondWindowExpires() => AssertWindowExpiry(TradeWindows.ThirtySeconds);

        [Fact]
        public void SixtySecondWindowExpires() => AssertWindowExpiry(TradeWindows.SixtySeconds);

        /// <summary>Trade a at 0 (buy 3, tick 0), b at L-1ms (sell 2, tick 1), c at L (unknown 4, tick 2).</summary>
        private static void AssertWindowExpiry(TimeSpan window)
        {
            var p = Processor();
            double ms = window.TotalMilliseconds;

            p.Process(Trade(0, 0, 3, AggressorSide.Buy, "a"));
            p.Process(Trade(ms - 1, 1, 2, AggressorSide.Sell, "b"));
            var s = p.GetWindowStats(window);
            Assert.Equal(5.0, s.Totals.TotalVolume);
            Assert.Equal(2L, s.Totals.TradeCount);
            Assert.Equal(2, s.UniquePriceLevels);
            Assert.Equal(1.0, s.Totals.Delta);

            p.Process(Trade(ms, 2, 4, AggressorSide.Unknown, "c")); // a is now exactly L old -> expired
            s = p.GetWindowStats(window);
            Assert.Equal(6.0, s.Totals.TotalVolume);
            Assert.Equal(0.0, s.Totals.BuyVolume);
            Assert.Equal(2.0, s.Totals.SellVolume);
            Assert.Equal(4.0, s.Totals.UnknownVolume);
            Assert.Equal(-2.0, s.Totals.Delta);
            Assert.Equal(2L, s.Totals.TradeCount);
            Assert.Equal(2, s.UniquePriceLevels);
            Assert.Equal(0.0, p.GetVolumeAtPrice(BaseTick, window));
            Assert.Equal(T0.AddMilliseconds(ms), s.AsOfUtc);

            Assert.Equal(9.0, p.GlobalTotals.TotalVolume); // totals never expire
            foreach (var longer in p.Windows.Where(w => w > window))
                Assert.Equal(9.0, p.GetWindowStats(longer).Totals.TotalVolume);
            foreach (var shorter in p.Windows.Where(w => w < window))
                Assert.Equal(6.0, p.GetWindowStats(shorter).Totals.TotalVolume); // b (1 ms old) and c; a is too old

            p.AdvanceTime(T0.AddMilliseconds(2 * ms - 1)); // b exactly L old
            Assert.Equal(4.0, p.GetWindowStats(window).Totals.TotalVolume);
            p.AdvanceTime(T0.AddMilliseconds(2 * ms)); // c exactly L old
            s = p.GetWindowStats(window);
            Assert.True(s.Totals.IsEmpty);
            Assert.Equal(0, s.UniquePriceLevels);
            Assert.Equal(0.0, s.Totals.TotalVolume);
        }

        [Fact]
        public void WindowBoundaryIsExclusiveAtExactlyTheWindowLength()
        {
            foreach (var window in TradeWindows.Standard)
            {
                var p = Processor();
                p.Process(Trade(0, 0, 1, AggressorSide.Buy));
                p.AdvanceTime(T0 + window - TimeSpan.FromTicks(1));
                Assert.Equal(1.0, p.GetWindowStats(window).Totals.TotalVolume);
                p.AdvanceTime(T0 + window);
                Assert.Equal(0.0, p.GetWindowStats(window).Totals.TotalVolume);
            }
        }

        [Fact]
        public void AdvanceTimeIgnoresEarlierTimes()
        {
            var p = Processor();
            p.Process(Trade(5000, 0, 1, AggressorSide.Buy));
            p.AdvanceTime(T0);
            Assert.Equal(T0.AddSeconds(5), p.ClockUtc);
            Assert.Equal(1.0, p.GetWindowStats(TradeWindows.OneSecond).Totals.TotalVolume);
        }

        [Fact]
        public void OutOfOrderTradeIsCountedAndHandledDeterministically()
        {
            var p = Processor();
            p.Process(Trade(0, 0, 1, AggressorSide.Buy, "a"));
            p.Process(Trade(1000, 1, 1, AggressorSide.Buy, "b"));
            p.Process(Trade(500, 2, 4, AggressorSide.Sell, "c")); // 500 ms late

            var st = p.Statistics;
            Assert.Equal(1L, st.OutOfOrderTrades);
            Assert.Equal(TimeSpan.FromMilliseconds(500), st.MaxLateness);
            Assert.Equal(T0.AddMilliseconds(1000), p.ClockUtc); // clock never moves backwards
            Assert.Equal(T0.AddMilliseconds(500), st.LastProcessedTimestampUtc);
            Assert.Equal(T0.AddMilliseconds(1000), st.MaxTradeTimestampUtc);

            // c (t=500) is inside the 1 s window ending at 1000; a (t=0) is exactly 1 s old and expired.
            var one = p.GetWindowStats(TradeWindows.OneSecond).Totals;
            Assert.Equal(5.0, one.TotalVolume);
            Assert.Equal(-3.0, one.Delta);
            Assert.Equal(4.0, p.GetCumulativeFlowAtPrice(BaseTick + 2).SellVolume);

            // c entered the windows at the clock time (1000), so it expires one window length later.
            p.AdvanceTime(T0.AddMilliseconds(1999));
            Assert.Equal(5.0, p.GetWindowStats(TradeWindows.OneSecond).Totals.TotalVolume);
            p.AdvanceTime(T0.AddMilliseconds(2000));
            Assert.Equal(0.0, p.GetWindowStats(TradeWindows.OneSecond).Totals.TotalVolume);
        }

        [Fact]
        public void TradeOlderThanEveryWindowCountsInTotalsOnly()
        {
            var p = Processor();
            p.Process(Trade(0, 0, 1, AggressorSide.Buy, "a"));
            p.Process(Trade(120_000, 0, 2, AggressorSide.Buy, "b"));
            p.Process(Trade(10_000, 1, 3, AggressorSide.Sell, "c")); // 110 s late

            Assert.Equal(1L, p.Statistics.LateBeyondAllWindows);
            Assert.Equal(2.0, p.GetWindowStats(TradeWindows.SixtySeconds).Totals.TotalVolume);
            Assert.Equal(6.0, p.GlobalTotals.TotalVolume);
            Assert.Equal(3.0, p.GetCumulativeFlowAtPrice(BaseTick + 1).SellVolume);
        }

        [Fact]
        public void IdenticalInputProducesIdenticalState()
        {
            var trades = RandomStream(3000, seed: 99).ToList();
            // inject out-of-order and duplicate trades deterministically
            trades.Insert(500, Trade(1, 3, 5, AggressorSide.Sell, "late-1"));
            trades.Insert(900, trades[100]);

            var a = Processor();
            var b = Processor();
            foreach (var t in trades) a.Process(t);
            foreach (var t in trades) b.Process(t);

            Assert.Equal(a.GlobalTotals.TotalVolume, b.GlobalTotals.TotalVolume);
            Assert.Equal(a.GlobalTotals.Delta, b.GlobalTotals.Delta);
            Assert.Equal(a.Statistics.OutOfOrderTrades, b.Statistics.OutOfOrderTrades);
            Assert.Equal(a.Statistics.DuplicateTrades, b.Statistics.DuplicateTrades);
            Assert.Equal(1L, a.Statistics.DuplicateTrades);
            Assert.True(a.Statistics.OutOfOrderTrades >= 1);
            foreach (var w in a.Windows)
            {
                Assert.Equal(a.GetWindowStats(w).Totals.TotalVolume, b.GetWindowStats(w).Totals.TotalVolume);
                Assert.Equal(a.GetWindowStats(w).UniquePriceLevels, b.GetWindowStats(w).UniquePriceLevels);
            }
        }

        [Fact]
        public void RollingWindowsMatchBruteForceOnARandomStream()
        {
            var trades = RandomStream(5000);
            var p = Processor();
            for (int k = 0; k < trades.Count; k++)
            {
                Assert.Equal(TradeProcessOutcome.Accepted, p.Process(trades[k]));
                if (k % 97 != 0 && k != trades.Count - 1)
                    continue;

                long clock = trades[k].TimestampUtc.Ticks; // stream is non-decreasing
                foreach (var w in p.Windows)
                {
                    var inWindow = trades.Take(k + 1).Where(t => t.TimestampUtc.Ticks > clock - w.Ticks).ToList();
                    var s = p.GetWindowStats(w);
                    Assert.Equal(inWindow.Where(t => t.AggressorSide == AggressorSide.Buy).Sum(t => t.Quantity), s.Totals.BuyVolume);
                    Assert.Equal(inWindow.Where(t => t.AggressorSide == AggressorSide.Sell).Sum(t => t.Quantity), s.Totals.SellVolume);
                    Assert.Equal(inWindow.Where(t => t.AggressorSide == AggressorSide.Unknown).Sum(t => t.Quantity), s.Totals.UnknownVolume);
                    Assert.Equal((long)inWindow.Count, s.Totals.TradeCount);
                    Assert.Equal(inWindow.Select(t => t.TickIndex).Distinct().Count(), s.UniquePriceLevels);

                    for (long off = -6; off <= 6; off += 3)
                    {
                        long tick = BaseTick + off;
                        Assert.Equal(inWindow.Where(t => t.TickIndex == tick).Sum(t => t.Quantity), p.GetVolumeAtPrice(tick, w));
                    }

                    var range = inWindow.Where(t => t.TickIndex >= BaseTick - 2 && t.TickIndex <= BaseTick + 2).ToList();
                    Assert.Equal(range.Where(t => t.AggressorSide == AggressorSide.Buy).Sum(t => t.Quantity)
                                 - range.Where(t => t.AggressorSide == AggressorSide.Sell).Sum(t => t.Quantity),
                        p.GetDeltaInPriceRange(BaseTick - 2, BaseTick + 2, w));
                }
            }

            Assert.Equal(trades.Sum(t => t.Quantity), p.GlobalTotals.TotalVolume);
        }

        [Fact]
        public void RingGrowsBeyondInitialCapacityWithoutLosingTrades()
        {
            var p = Processor();
            for (int i = 0; i < 10_000; i++)
                p.Process(Trade(i, i % 7, 1, AggressorSide.Buy)); // 1 ms apart, all within 60 s

            Assert.Equal(10_000.0, p.GetWindowStats(TradeWindows.SixtySeconds).Totals.TotalVolume);
            Assert.Equal(1_000.0, p.GetWindowStats(TradeWindows.OneSecond).Totals.TotalVolume);
            Assert.Equal(10_000, p.Statistics.WindowEntryCount);
            Assert.Equal(0L, p.Statistics.WindowEvictions);
        }

        [Fact]
        public void WindowMemoryIsBoundedAndEvictionsAreCounted()
        {
            var p = Processor(s => s.MaxWindowEntries = 1024);
            for (int i = 0; i < 2000; i++)
                p.Process(Trade(0, i % 5, 1, AggressorSide.Buy)); // same timestamp: nothing expires naturally

            Assert.Equal(976L, p.Statistics.WindowEvictions);
            Assert.Equal(1024, p.Statistics.WindowEntryCount);
            foreach (var w in p.Windows)
                Assert.Equal(1024L, p.GetWindowStats(w).Totals.TradeCount);
            Assert.Equal(2000.0, p.GlobalTotals.TotalVolume);
        }

        [Fact]
        public void ExpiryReleasesWindowEntries()
        {
            var p = Processor();
            for (int i = 0; i < 500; i++)
                p.Process(Trade(i, 0, 1, AggressorSide.Buy));
            p.AdvanceTime(T0.AddMinutes(5));

            Assert.Equal(0, p.Statistics.WindowEntryCount);
            Assert.All(p.GetAllWindowStats(), s => Assert.True(s.Totals.IsEmpty));
        }

        [Fact]
        public void DefensiveChecksCountInvalidTradesAndSequenceViolations()
        {
            var p = Processor();
            Assert.Equal(TradeProcessOutcome.Invalid, p.Process(default(TradePrint)));
            p.Process(Trade(0, 0, 1, AggressorSide.Buy, null, 2));
            p.Process(Trade(1, 0, 1, AggressorSide.Buy, null, 1)); // arrival order broken

            Assert.Equal(1L, p.Statistics.InvalidTrades);
            Assert.Equal(1L, p.Statistics.SequenceViolations);
            Assert.Equal(2L, p.Statistics.LastSequenceNumber);
        }

        [Fact]
        public void ResetClearsEverything()
        {
            var p = Processor();
            p.Process(Trade(0, 0, 3, AggressorSide.Buy, "a"));
            p.Process(Trade(-10, 0, 3, AggressorSide.Buy, "b"));
            p.Reset();

            Assert.Equal(0.0, p.GlobalTotals.TotalVolume);
            Assert.Null(p.ClockUtc);
            Assert.Empty(p.GetCumulativeLevels());
            Assert.Equal(0L, p.Statistics.OutOfOrderTrades);
            Assert.Equal(0, p.Statistics.WindowEntryCount);
            Assert.True(p.GetWindowStats(TradeWindows.SixtySeconds).Totals.IsEmpty);
        }
    }

    /// <summary>F. Live data-quality reporting.</summary>
    public class LiveDataQualityTests
    {
        private static LiveTradeStatistics Run(Action<TradeIngestor> feed, int queueCapacity = 4096)
        {
            var ingestor = new TradeIngestor(Factory, new TradeEventQueue(queueCapacity));
            var processor = Processor();
            feed(ingestor);

            var buffer = new TradePrint[64];
            int n;
            while ((n = ingestor.Queue.Drain(buffer)) > 0)
            {
                for (int i = 0; i < n; i++)
                    processor.Process(in buffer[i]);
            }

            var q = ingestor.Queue;
            return LiveTradeStatistics.From(ingestor.ReadCounters(), processor.Statistics, processor.GlobalTotals,
                processor.GetAllWindowStats(), q.Count, q.Capacity, q.HighWaterMark, TimeSpan.Zero, TimeSpan.Zero);
        }

        private int clockMs; // xUnit creates a new instance per test, so every test starts at T0

        /// <summary>Feeds <paramref name="count"/> trades 1 ms apart, continuing the clock from earlier calls (no out-of-order times).</summary>
        private void Feed(TradeIngestor ing, int count, ProviderAggressorFlag flag, double qty = 1, string idPrefix = "")
        {
            for (int i = 0; i < count; i++)
            {
                var time = T0.AddMilliseconds(clockMs++);
                ing.Ingest(5000.25, qty, time, flag, idPrefix.Length > 0 ? idPrefix + i : null, time);
            }
        }

        [Fact]
        public void AvailableAtOrAboveNinetyFivePercentCoverage()
        {
            var s = Run(i => { Feed(i, 19, ProviderAggressorFlag.Buy); Feed(i, 1, ProviderAggressorFlag.NotSet); });
            Assert.Equal(0.95, s.AggressorCoverage, 12);
            Assert.Equal(CapabilityStatus.Available, s.GetAggressorStatus(CapabilityThresholds.Default));
            Assert.Contains("AVAILABLE", s.AggressorSummary(CapabilityThresholds.Default));
            Assert.Empty(s.GetWarnings(CapabilityThresholds.Default));
        }

        [Fact]
        public void PartialBetweenThresholds()
        {
            var s = Run(i => { Feed(i, 10, ProviderAggressorFlag.Sell); Feed(i, 10, ProviderAggressorFlag.None); });
            Assert.Equal(CapabilityStatus.Partial, s.GetAggressorStatus(CapabilityThresholds.Default));
            Assert.Contains(s.GetWarnings(CapabilityThresholds.Default), w => w.Contains("PARTIAL"));
        }

        [Fact]
        public void UnavailableBelowOnePercentCoverage()
        {
            var s = Run(i => Feed(i, 200, ProviderAggressorFlag.NotSet));
            Assert.Equal(CapabilityStatus.Unavailable, s.GetAggressorStatus(CapabilityThresholds.Default));
            Assert.Equal(200L, s.UnknownTrades);
            Assert.Contains("UNAVAILABLE", s.AggressorSummary(CapabilityThresholds.Default));
        }

        [Fact]
        public void UnknownUntilEnoughTrades()
        {
            Assert.Equal(CapabilityStatus.Unknown, LiveTradeStatistics.Empty.GetAggressorStatus(CapabilityThresholds.Default));
            var s = Run(i => Feed(i, 5, ProviderAggressorFlag.Buy));
            Assert.Equal(CapabilityStatus.Unknown, s.GetAggressorStatus(CapabilityThresholds.Default));
            Assert.Contains("UNKNOWN", s.AggressorSummary(CapabilityThresholds.Default));
        }

        [Fact]
        public void UnknownVolumeIsReportedSeparately()
        {
            var s = Run(i => { Feed(i, 30, ProviderAggressorFlag.Buy, 2); Feed(i, 10, ProviderAggressorFlag.Sell, 1); Feed(i, 5, ProviderAggressorFlag.None, 4); });
            Assert.Equal(90.0, s.TotalVolume);
            Assert.Equal(60.0, s.BuyVolume);
            Assert.Equal(10.0, s.SellVolume);
            Assert.Equal(20.0, s.UnknownVolume);
            Assert.Equal(70.0, s.ClassifiedVolume);
            Assert.Equal(50.0, s.Delta);
            Assert.Equal(30L, s.BuyTrades);
            Assert.Equal(10L, s.SellTrades);
            Assert.Equal(5L, s.UnknownTrades);
        }

        [Fact]
        public void InvalidTradesAreReported()
        {
            var s = Run(i =>
            {
                Feed(i, 25, ProviderAggressorFlag.Buy);
                i.Ingest(double.NaN, 1, T0, ProviderAggressorFlag.Buy, null, T0);
                i.Ingest(5000, 0, T0, ProviderAggressorFlag.Buy, null, T0);
                i.Ingest(5000, 1, default, ProviderAggressorFlag.Buy, null, T0);
            });

            Assert.Equal(28L, s.TradesReceived);
            Assert.Equal(25L, s.ValidTrades);
            Assert.Equal(3L, s.InvalidTrades);
            Assert.Equal(25L, s.ProcessedTrades);
            Assert.Contains(s.GetWarnings(CapabilityThresholds.Default), w => w.Contains("3 invalid live trade"));
        }

        [Fact]
        public void QueueOverflowIsReported()
        {
            var s = Run(i => Feed(i, 10, ProviderAggressorFlag.Buy), queueCapacity: 4);
            Assert.Equal(6L, s.QueueOverflows);
            Assert.Equal(4L, s.ProcessedTrades);
            Assert.Equal(4, s.QueueHighWaterMark);
            Assert.Contains(s.GetWarnings(CapabilityThresholds.Default), w => w.Contains("queue full"));
        }

        [Fact]
        public void DuplicateTradesAreReported()
        {
            var s = Run(i =>
            {
                Feed(i, 100, ProviderAggressorFlag.Buy, idPrefix: "id");
                i.Ingest(5000.25, 1, T0.AddMilliseconds(5), ProviderAggressorFlag.Buy, "id5", T0);
            });

            Assert.Equal(1L, s.DuplicateTrades);
            Assert.Equal(100L, s.ProcessedTrades);
            Assert.Equal(100.0, s.TotalVolume);
            Assert.Contains(s.GetWarnings(CapabilityThresholds.Default), w => w.Contains("duplicate"));
        }

        [Fact]
        public void HighDuplicateRateSuggestsNonUniqueProviderIds()
        {
            var t = Run(i => { for (int k = 0; k < 40; k++) i.Ingest(5000.25, 1, T0.AddMilliseconds(k), ProviderAggressorFlag.Buy, "0", T0); });
            Assert.Equal(39L, t.DuplicateTrades);
            Assert.Contains(t.GetWarnings(CapabilityThresholds.Default), w => w.Contains("may not be unique"));
        }

        [Fact]
        public void OutOfOrderTradesAreReported()
        {
            var s = Run(i =>
            {
                Feed(i, 30, ProviderAggressorFlag.Buy);
                i.Ingest(5000.25, 1, T0.AddMilliseconds(-250), ProviderAggressorFlag.Buy, null, T0);
            });

            Assert.Equal(1L, s.OutOfOrderTrades);
            Assert.Contains(s.GetWarnings(CapabilityThresholds.Default), w => w.Contains("out-of-order"));
        }

        [Fact]
        public void FeedStateSeparatesDisconnectedFromNoTradesYet()
        {
            Assert.Equal(LiveFeedState.Disabled, LiveTradeStatistics.DetermineFeedState(false, true, true, 10));
            Assert.Equal(LiveFeedState.NotSubscribed, LiveTradeStatistics.DetermineFeedState(true, false, true, 0));
            Assert.Equal(LiveFeedState.Disconnected, LiveTradeStatistics.DetermineFeedState(true, true, false, 0));
            Assert.Equal(LiveFeedState.Disconnected, LiveTradeStatistics.DetermineFeedState(true, true, false, 500));
            Assert.Equal(LiveFeedState.WaitingForTrades, LiveTradeStatistics.DetermineFeedState(true, true, true, 0));
            Assert.Equal(LiveFeedState.WaitingForTrades, LiveTradeStatistics.DetermineFeedState(true, true, null, 0));
            Assert.Equal(LiveFeedState.Receiving, LiveTradeStatistics.DetermineFeedState(true, true, true, 1));
        }

        [Fact]
        public void HistoricalAndLiveStatisticsStaySeparate()
        {
            var report = new DataCapabilityReport();
            report.RecordBar(Bar(Utc(2026, 12, 10, 15, 0), (5000.00, 100), (5000.25, 50))); // total volume only
            var live = Run(i => Feed(i, 40, ProviderAggressorFlag.Buy, 3));
            report.UpdateLive(live);

            Assert.Equal(CapabilityStatus.Unavailable, report.AggressorStatus);
            Assert.Equal(CapabilityStatus.Available, report.LiveAggressorStatus);
            Assert.Equal(150.0, report.TotalVolume);   // historical total untouched by live trades
            Assert.Equal(120.0, report.Live.TotalVolume);
            Assert.Contains(report.GetHistoricalWarnings(), w => w.Contains("NOT AVAILABLE"));
            Assert.Empty(report.GetLiveWarnings());

            report.Reset();
            Assert.Equal(0L, report.Live.ProcessedTrades);
        }

        [Fact]
        public void ThresholdsAreConfigurable()
        {
            var lenient = new TradeFlowSettings { AvailableCoverage = 0.80, UnavailableCoverage = 0.10 }.ToThresholds();
            var s = Run(i => { Feed(i, 17, ProviderAggressorFlag.Buy); Feed(i, 3, ProviderAggressorFlag.NotSet); }); // 85 %
            Assert.Equal(CapabilityStatus.Partial, s.GetAggressorStatus(CapabilityThresholds.Default));
            Assert.Equal(CapabilityStatus.Available, s.GetAggressorStatus(lenient));

            var report = new DataCapabilityReport { Thresholds = lenient };
            report.UpdateLive(s);
            Assert.Equal(CapabilityStatus.Available, report.LiveAggressorStatus);
        }

        [Fact]
        public void SettingsAreNormalized()
        {
            var s = new TradeFlowSettings
            {
                QueueCapacity = 0,
                DeduplicationCapacity = -5,
                MaxWindowEntries = 10,
                RollingWindows = new[] { TimeSpan.Zero, TimeSpan.FromSeconds(-1) },
                AvailableCoverage = 0.5,
                UnavailableCoverage = 0.9,
                MinimumTradesForStatus = 0,
            }.Normalized();

            Assert.Equal(16, s.QueueCapacity);
            Assert.Equal(1, s.DeduplicationCapacity);
            Assert.Equal(1024, s.MaxWindowEntries);
            Assert.Equal(TradeWindows.Standard.ToArray(), s.RollingWindows.ToArray());
            Assert.Equal(0.5, s.UnavailableCoverage);
            Assert.Equal(1, s.MinimumTradesForStatus);
        }
    }
}
