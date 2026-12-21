using System;
using System.Linq;
using HVNAbsorptionDetector.Absorption;
using HVNAbsorptionDetector.Data;
using Xunit;
using static HVNAbsorptionDetector.Tests.AbsorptionTestData;
using static HVNAbsorptionDetector.Tests.TestData;
using static HVNAbsorptionDetector.Tests.TradeTestData;

namespace HVNAbsorptionDetector.Tests
{
    /// <summary>Large-trade bubbles (<see cref="LargeTradeAggregator"/>) and absorption chart markers (<see cref="AbsorptionMarkerStore"/>).</summary>
    public class LargeTradeTests
    {
        private static LargeTradeAggregator Agg(double min = 25, double mergeMs = 5, int maxStored = 5000)
            => new LargeTradeAggregator(new LargeTradeSettings { MinQuantity = min, MergeWindow = TimeSpan.FromMilliseconds(mergeMs), MaxStored = maxStored });

        private static void Add(LargeTradeAggregator a, double ms, long offset, double qty, AggressorSide side)
        {
            var t = Trade(ms, offset, qty, side);
            a.Add(in t);
        }

        [Fact]
        public void SmallTradesAreNotShown()
        {
            var a = Agg();
            Add(a, 0, 0, 10, AggressorSide.Buy);
            Add(a, 100, 0, 24, AggressorSide.Buy); // 100 ms later: not merged
            Assert.Empty(a.Snapshot());
            Assert.Equal(0, a.Version);
        }

        [Fact]
        public void SinglePrintAtTheMinimumIsShown()
        {
            var a = Agg();
            Add(a, 0, 2, 25, AggressorSide.Sell);
            var t = Assert.Single(a.Snapshot());
            Assert.Equal(AggressorSide.Sell, t.Side);
            Assert.Equal(25, t.Quantity);
            Assert.Equal(Es.ToPrice(BaseTick + 2), t.AveragePrice);
            Assert.Equal(1, t.PrintCount);
            Assert.False(t.IsSweep);
        }

        [Fact]
        public void SameSidePrintsWithinTheWindowAreMergedIntoASweep()
        {
            var a = Agg();
            Add(a, 0, 0, 10, AggressorSide.Buy);
            Add(a, 1, 1, 10, AggressorSide.Buy);
            Add(a, 3, 2, 20, AggressorSide.Buy); // one aggressive buy lifting three levels
            var t = Assert.Single(a.Snapshot());
            Assert.Equal(40, t.Quantity);
            Assert.Equal(3, t.PrintCount);
            Assert.True(t.IsSweep);
            Assert.Equal(Es.ToPrice(BaseTick), t.LowPrice);
            Assert.Equal(Es.ToPrice(BaseTick + 2), t.HighPrice);
            Assert.Equal((Es.ToPrice(BaseTick) * 10 + Es.ToPrice(BaseTick + 1) * 10 + Es.ToPrice(BaseTick + 2) * 20) / 40, t.AveragePrice, 9);
            Assert.Equal(T0, t.StartUtc);
            Assert.Equal(T0.AddMilliseconds(3), t.EndUtc);
            Assert.Equal(1, a.LargeTradeCount);
        }

        [Fact]
        public void GapLongerThanTheWindowStartsANewTrade()
        {
            var a = Agg();
            Add(a, 0, 0, 20, AggressorSide.Buy);
            Add(a, 6, 0, 20, AggressorSide.Buy); // 6 ms > 5 ms
            Assert.Empty(a.Snapshot());
        }

        [Fact]
        public void OppositeSideOrUnknownIsNeverMerged()
        {
            var a = Agg();
            Add(a, 0, 0, 20, AggressorSide.Buy);
            Add(a, 0, 0, 20, AggressorSide.Sell);
            Add(a, 0, 0, 20, AggressorSide.Unknown);
            Add(a, 0, 0, 20, AggressorSide.Unknown);
            Assert.Empty(a.Snapshot());

            Add(a, 1, 0, 30, AggressorSide.Unknown); // a single large unknown print is shown, grey
            Assert.Equal(AggressorSide.Unknown, Assert.Single(a.Snapshot()).Side);
        }

        [Fact]
        public void ZeroWindowMergesOnlyIdenticalTimestamps()
        {
            var a = Agg(mergeMs: 0);
            Add(a, 0, 0, 15, AggressorSide.Sell);
            Add(a, 0, -1, 15, AggressorSide.Sell);
            Add(a, 1, -2, 15, AggressorSide.Sell);
            var trades = a.Snapshot();
            Assert.Single(trades);
            Assert.Equal(30, trades[0].Quantity);
        }

        [Fact]
        public void TimeGoingBackwardsIsNotMerged()
        {
            var a = Agg();
            Add(a, 10, 0, 20, AggressorSide.Buy);
            Add(a, 8, 0, 20, AggressorSide.Buy);
            Assert.Empty(a.Snapshot());
        }

        [Fact]
        public void TradeStillMergingIsShownAndGrows()
        {
            var a = Agg();
            Add(a, 0, 0, 30, AggressorSide.Buy);
            long v1 = a.Version;
            Assert.Equal(30, Assert.Single(a.Snapshot()).Quantity);

            Add(a, 2, 0, 10, AggressorSide.Buy);
            Assert.True(a.Version > v1);
            var t = Assert.Single(a.Snapshot());
            Assert.Equal(40, t.Quantity);

            Add(a, 50, 0, 1, AggressorSide.Sell); // closes it; small trades do not change what is shown
            long v2 = a.Version;
            Assert.Equal(40, Assert.Single(a.Snapshot()).Quantity);
            Add(a, 100, 0, 1, AggressorSide.Sell);
            Assert.Equal(v2, a.Version);
        }

        [Fact]
        public void StorageIsBoundedAndKeepsTheNewest()
        {
            var a = Agg(maxStored: 16);
            for (int i = 0; i < 20; i++)
                Add(a, i * 100, 0, 25 + i, AggressorSide.Buy);
            Add(a, 5000, 0, 1, AggressorSide.Sell); // closes the last one

            var trades = a.Snapshot();
            Assert.Equal(16, trades.Length);
            Assert.Equal(4, a.Dropped);
            Assert.Equal(new double[] { 29, 44 }, new[] { trades.First().Quantity, trades.Last().Quantity });
            Assert.Equal(20, a.LargeTradeCount);
        }

        [Fact]
        public void SizeTallyAndBiggestCountEveryMergedTradeShownOrNot()
        {
            var a = Agg(min: 100);
            Assert.Equal(0, a.BiggestQuantity);
            Add(a, 0, 0, 15, AggressorSide.Buy);
            Add(a, 1, 0, 10, AggressorSide.Buy);     // merges: 25
            Add(a, 100, 0, 45, AggressorSide.Sell);  // 45
            Add(a, 200, 0, 30, AggressorSide.Sell);
            Add(a, 202, 1, 35, AggressorSide.Sell);  // merges: 65, still open
            Add(a, 400, 0, 19, AggressorSide.Unknown);

            // Buckets 20, 40, 60, 100, 200: 25, 45 and 65 are counted; 19 is not.
            Assert.Equal(new long[] { 3, 2, 1, 0, 0 }, a.SizeCounts());
            Assert.Equal(65, a.BiggestQuantity);
            Assert.Equal(AggressorSide.Sell, a.BiggestSide);
            Assert.Equal(Trade(200, 0, 30, AggressorSide.Sell).TimestampUtc, a.BiggestUtc);
            Assert.Empty(a.Snapshot()); // none reached the minimum of 100

            // The trade still merging is counted too, once.
            Add(a, 500, 0, 150, AggressorSide.Buy);
            Assert.Equal(new long[] { 4, 3, 2, 1, 0 }, a.SizeCounts());
            Add(a, 501, 0, 60, AggressorSide.Buy);  // merges: 210
            Assert.Equal(new long[] { 4, 3, 2, 1, 1 }, a.SizeCounts());
            Assert.Equal(210, a.BiggestQuantity);
            Assert.Equal(AggressorSide.Buy, a.BiggestSide);
            Assert.Equal(1, a.LargeTradeCount);
        }

        [Fact]
        public void DefaultMinimumSizePerInstrument()
        {
            Assert.Equal(100, LargeTradeSettings.DefaultMinQuantity("ES"));
            Assert.Equal(100, LargeTradeSettings.DefaultMinQuantity("mes"));
            Assert.Equal(40, LargeTradeSettings.DefaultMinQuantity("NQ"));
            Assert.Equal(40, LargeTradeSettings.DefaultMinQuantity(" MNQ "));
            Assert.Equal(25, LargeTradeSettings.DefaultMinQuantity("GC"));
            Assert.Equal(25, LargeTradeSettings.DefaultMinQuantity(null));
        }

        [Fact]
        public void BubbleAreaIsProportionalToSize()
        {
            Assert.Equal(LargeTradeBubble.BaseRadius, LargeTradeBubble.Radius(25, 25, 1.0), 4);
            Assert.Equal(2 * LargeTradeBubble.BaseRadius, LargeTradeBubble.Radius(100, 25, 1.0), 4);
            Assert.Equal(2 * LargeTradeBubble.BaseRadius, LargeTradeBubble.Radius(25, 25, 2.0), 4);
            Assert.Equal(LargeTradeBubble.MaxRadius, LargeTradeBubble.Radius(1_000_000, 25, 1.0), 4);
            Assert.Equal(0, LargeTradeBubble.Radius(10, 0, 1.0), 4);
        }

        [Fact]
        public void IndicatorPathFeedsOnlyAcceptedTrades()
        {
            // Same wiring as the indicator: processor first, then the aggregator only for accepted trades.
            var proc = Processor();
            var a = Agg();
            var big = Trade(0, 0, 30, AggressorSide.Buy, "X1", 1);
            foreach (var t in new[] { big, big })
            {
                if (proc.Process(in t) == TradeProcessOutcome.Accepted)
                    a.Add(in t);
            }

            Assert.Equal(30, Assert.Single(a.Snapshot()).Quantity); // the duplicate print did not double the bubble
        }

        // ------------------------------------------------------------------ Absorption markers
        [Fact]
        public void MarkersFollowTheCandidateLifecycle()
        {
            var h = new AbsorptionHarness();
            h.Feed(BearishScenario(20));
            h.Feed(72, -4, 1, AggressorSide.Sell);                  // confirms candidate 1
            h.Feed(73, -5, 1, AggressorSide.Sell);
            h.Feed(Burst(75, 30, AggressorSide.Buy, 5, 1, 2, 3));   // candidate 2 at 80.5
            h.Engine.AdvanceTime(At(200));                           // candidate 2 expires
            h.Collect();

            var store = new AbsorptionMarkerStore();
            foreach (var e in h.Events)
                store.Apply(e);
            var markers = store.Snapshot();

            Assert.Equal(2, markers.Length);
            Assert.Equal(AbsorptionMarkerState.Confirmed, markers[0].State);
            Assert.Equal(AbsorptionSignalDirection.Bearish, markers[0].Direction);
            Assert.Equal(At(66.5), markers[0].CandidateTimeUtc);
            Assert.Equal(At(72), markers[0].ResolvedTimeUtc);
            Assert.Equal(Es.ToPrice(BaseTick - 4), markers[0].ConfirmationPrice);
            Assert.Equal(AbsorptionMarkerState.Expired, markers[1].State);
            Assert.Equal(At(140.5), markers[1].ResolvedTimeUtc);
            Assert.Null(markers[1].ConfirmationPrice);
        }

        [Fact]
        public void ResolvedMarkersNeverChangeAndStoreIsBounded()
        {
            var store = new AbsorptionMarkerStore(maxMarkers: 2);
            AbsorptionCandidate C(string id) => new AbsorptionCandidate { SignalId = id, Direction = AbsorptionSignalDirection.Bullish, TimestampUtc = At(1) };
            Assert.True(store.Apply(C("A")));
            Assert.True(store.Apply(new AbsorptionCandidateClosed { CandidateSignalId = "A", FinalState = AbsorptionInteractionState.Invalidated, TimestampUtc = At(2) }));
            Assert.False(store.Apply(new ConfirmedAbsorptionSignal { CandidateSignalId = "A", TimestampUtc = At(3) })); // already resolved
            Assert.Equal(AbsorptionMarkerState.Invalidated, store.Snapshot()[0].State);
            Assert.False(store.Apply(new InteractionStartedEvent()));
            Assert.False(store.Apply(new ConfirmedAbsorptionSignal { CandidateSignalId = "unknown" }));

            store.Apply(C("B"));
            store.Apply(C("C"));
            Assert.Equal(new[] { "B", "C" }, store.Snapshot().Select(m => m.CandidateSignalId).ToArray());
        }
    }
}
