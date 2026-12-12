using System;
using HVNAbsorptionDetector.Data;
using Xunit;
using static HVNAbsorptionDetector.Tests.TestData;
using static HVNAbsorptionDetector.Tests.TradeTestData;

namespace HVNAbsorptionDetector.Tests
{
    public class TradeDeduplicationTests
    {
        [Fact]
        public void RepeatedTradeIdIsDetected()
        {
            var d = new TradeDeduplicator(100);
            Assert.False(d.IsDuplicate("A1"));
            Assert.True(d.IsDuplicate("A1"));
            Assert.True(d.IsDuplicate("A1"));
            Assert.Equal(2L, d.DuplicateCount);
            Assert.Equal(1L, d.UniqueCount);
        }

        [Fact]
        public void UniqueTradeIdsAreAllAccepted()
        {
            var d = new TradeDeduplicator(100);
            for (int i = 0; i < 50; i++)
                Assert.False(d.IsDuplicate("id-" + i));
            Assert.Equal(0L, d.DuplicateCount);
            Assert.Equal(50, d.Count);
        }

        [Fact]
        public void IdsAreComparedOrdinally()
        {
            var d = new TradeDeduplicator(10);
            Assert.False(d.IsDuplicate("abc"));
            Assert.False(d.IsDuplicate("ABC"));
            Assert.False(d.IsDuplicate("abc "));
        }

        [Fact]
        public void MissingTradeIdIsNeverDeduplicated()
        {
            var d = new TradeDeduplicator(10);
            Assert.False(d.IsDuplicate(null));
            Assert.False(d.IsDuplicate(null));
            Assert.False(d.IsDuplicate(string.Empty));
            Assert.Equal(3L, d.MissingIdCount);
            Assert.Equal(0L, d.DuplicateCount);
            Assert.Equal(0, d.Count);
        }

        [Fact]
        public void HistoryIsBoundedAndForgetsTheOldestId()
        {
            var d = new TradeDeduplicator(3);
            d.IsDuplicate("a");
            d.IsDuplicate("b");
            d.IsDuplicate("c");
            d.IsDuplicate("d"); // evicts "a"

            Assert.Equal(3, d.Count);
            Assert.True(d.IsDuplicate("d"));
            Assert.True(d.IsDuplicate("b"));
            Assert.False(d.IsDuplicate("a")); // forgotten, accepted again (and evicts "b")
            Assert.False(d.IsDuplicate("b"));
            Assert.Equal(3, d.Count);
        }

        [Fact]
        public void InvalidCapacityThrows()
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => new TradeDeduplicator(0));
        }

        [Fact]
        public void ProcessorDoesNotAggregateDuplicateTradeIds()
        {
            var p = Processor();
            Assert.Equal(TradeProcessOutcome.Accepted, p.Process(Trade(0, 0, 5, AggressorSide.Buy, "X1", 1)));
            Assert.Equal(TradeProcessOutcome.Duplicate, p.Process(Trade(0, 0, 5, AggressorSide.Buy, "X1", 2)));
            Assert.Equal(TradeProcessOutcome.Duplicate, p.Process(Trade(10, 3, 7, AggressorSide.Sell, "X1", 3))); // same id, other values

            var g = p.GlobalTotals;
            Assert.Equal(5.0, g.TotalVolume);
            Assert.Equal(1L, g.TradeCount);
            Assert.Equal(5.0, p.GetVolumeAtPrice(BaseTick, TradeWindows.OneSecond));
            Assert.Equal(0.0, p.GetCumulativeFlowAtPrice(BaseTick + 3).TotalVolume);
            Assert.Equal(2L, p.Statistics.DuplicateTrades);
            Assert.Equal(1L, p.Statistics.AcceptedTrades);
        }

        [Fact]
        public void SeparateTradesWithIdenticalTimestampPriceAndSizeAreAllAggregated()
        {
            var p = Processor();
            p.Process(Trade(0, 0, 2, AggressorSide.Buy, "E1", 1));
            p.Process(Trade(0, 0, 2, AggressorSide.Buy, "E2", 2));
            p.Process(Trade(0, 0, 2, AggressorSide.Buy, "E3", 3));

            Assert.Equal(6.0, p.GlobalTotals.BuyVolume);
            Assert.Equal(3L, p.GlobalTotals.BuyTradeCount);
            Assert.Equal(0L, p.Statistics.DuplicateTrades);
        }

        [Fact]
        public void IdenticalTradesWithoutTradeIdAreAllAggregated()
        {
            var p = Processor();
            p.Process(Trade(0, 0, 2, AggressorSide.Sell, null, 1));
            p.Process(Trade(0, 0, 2, AggressorSide.Sell, null, 2));

            Assert.Equal(4.0, p.GlobalTotals.SellVolume);
            Assert.Equal(2L, p.Statistics.TradesWithoutId);
            Assert.Equal(0L, p.Statistics.DuplicateTrades);
        }

        [Fact]
        public void ResetClearsTheDuplicateHistory()
        {
            var p = Processor();
            p.Process(Trade(0, 0, 1, AggressorSide.Buy, "R1"));
            p.Reset();
            Assert.Equal(TradeProcessOutcome.Accepted, p.Process(Trade(0, 0, 1, AggressorSide.Buy, "R1")));
            Assert.Equal(0L, p.Statistics.DuplicateTrades);
        }
    }
}
