using System;
using HVNAbsorptionDetector.Data;
using Xunit;
using static HVNAbsorptionDetector.Tests.TestData;
using static HVNAbsorptionDetector.Tests.TradeTestData;

namespace HVNAbsorptionDetector.Tests
{
    public class TradePrintTests
    {
        private static TradeValidation Create(double price, double qty, DateTime time, ProviderAggressorFlag flag, out TradePrint trade, string? id = null, DateTime? received = null)
            => Factory.TryCreate(price, qty, time, flag, id, received ?? time, out trade);

        // ------------------------------------------------------------------ A. Classification
        [Fact]
        public void BuyerInitiatedTradeMapsToBuy()
        {
            Assert.Equal(TradeValidation.Valid, Create(5000.25, 2, T0, ProviderAggressorFlag.Buy, out var t));
            Assert.Equal(AggressorSide.Buy, t.AggressorSide);
            Assert.Equal(ProviderAggressorFlag.Buy, t.ProviderFlag);
        }

        [Fact]
        public void SellerInitiatedTradeMapsToSell()
        {
            Assert.Equal(TradeValidation.Valid, Create(5000.25, 2, T0, ProviderAggressorFlag.Sell, out var t));
            Assert.Equal(AggressorSide.Sell, t.AggressorSide);
        }

        [Fact]
        public void NoneAndNotSetMapToUnknownAndRemainValid()
        {
            Assert.Equal(TradeValidation.Valid, Create(5000.25, 2, T0, ProviderAggressorFlag.None, out var none));
            Assert.Equal(TradeValidation.Valid, Create(5000.25, 2, T0, ProviderAggressorFlag.NotSet, out var notSet));
            Assert.Equal(AggressorSide.Unknown, none.AggressorSide);
            Assert.Equal(AggressorSide.Unknown, notSet.AggressorSide);
        }

        [Fact]
        public void UnrecognizedOrUndefinedFlagMapsToUnknown()
        {
            Assert.Equal(AggressorSide.Unknown, AggressorMapping.ToSide(ProviderAggressorFlag.Unrecognized));
            Assert.Equal(AggressorSide.Unknown, AggressorMapping.ToSide((ProviderAggressorFlag)42));
            Assert.False(AggressorMapping.IsRecognized(ProviderAggressorFlag.Unrecognized));
            Assert.False(AggressorMapping.IsRecognized((ProviderAggressorFlag)42));
            Assert.True(AggressorMapping.IsRecognized(ProviderAggressorFlag.NotSet));
        }

        [Fact]
        public void InvalidAggressorDataIsCountedButTradeIsKeptAsUnknown()
        {
            var ingestor = new TradeIngestor(Factory, new TradeEventQueue(16));
            Assert.Equal(TradeIngestResult.Enqueued, ingestor.Ingest(5000.25, 3, T0, (ProviderAggressorFlag)42, "x", T0));
            Assert.Equal(TradeIngestResult.Enqueued, ingestor.Ingest(5000.25, 3, T0, ProviderAggressorFlag.Unrecognized, "y", T0));

            Assert.Equal(2, ingestor.ReadCounters().UnrecognizedAggressorFlags);
            Assert.True(ingestor.Queue.TryDequeue(out var t));
            Assert.Equal(AggressorSide.Unknown, t.AggressorSide);
            Assert.Equal(3.0, t.Quantity);
        }

        [Fact]
        public void ProviderFlagValuesMatchVerifiedQuantowerValues()
        {
            // TradingPlatform.BusinessLayer.AggressorFlag in v1.147.14: None=0, Buy=1, Sell=2, NotSet=3.
            Assert.Equal(0, (int)ProviderAggressorFlag.None);
            Assert.Equal(1, (int)ProviderAggressorFlag.Buy);
            Assert.Equal(2, (int)ProviderAggressorFlag.Sell);
            Assert.Equal(3, (int)ProviderAggressorFlag.NotSet);
        }

        // ------------------------------------------------------------------ Normalization
        [Fact]
        public void PriceIsNormalizedWithTheSharedTickNormalizer()
        {
            Create(5000.25, 1, T0, ProviderAggressorFlag.Buy, out var t);
            Assert.Equal(BaseTick + 1, t.TickIndex);
            Assert.Equal(5000.25, t.Price);
            Assert.False(t.IsOffGrid);
            Assert.Equal("ES", t.SymbolId);
            Assert.Equal(0L, t.SequenceNumber);
        }

        [Fact]
        public void OffGridPriceIsRoundedAndFlagged()
        {
            Create(5000.30, 1, T0, ProviderAggressorFlag.Buy, out var t);
            Assert.Equal(BaseTick + 1, t.TickIndex);
            Assert.True(t.IsOffGrid);
        }

        [Fact]
        public void TimestampTicksArePreservedAndMarkedUtc()
        {
            var unspecified = new DateTime(2026, 12, 10, 15, 0, 0, 123, DateTimeKind.Unspecified);
            var local = new DateTime(2026, 12, 10, 15, 0, 0, 123, DateTimeKind.Local);
            Create(5000.25, 1, unspecified, ProviderAggressorFlag.Buy, out var a, received: default(DateTime));
            Create(5000.25, 1, local, ProviderAggressorFlag.Buy, out var b, received: default(DateTime));
            Create(5000.25, 1, T0, ProviderAggressorFlag.Buy, out var c);

            Assert.Equal(unspecified.Ticks, a.TimestampUtc.Ticks);
            Assert.Equal(DateTimeKind.Utc, a.TimestampUtc.Kind);
            Assert.Equal(local.Ticks, b.TimestampUtc.Ticks); // no time-zone shift, same as Quantower's HistoryItemLast(Last)
            Assert.Equal(DateTimeKind.Utc, b.TimestampUtc.Kind);
            Assert.Equal(T0, c.TimestampUtc);
        }

        [Fact]
        public void WhitespaceTradeIdIsTreatedAsMissing()
        {
            Create(5000.25, 1, T0, ProviderAggressorFlag.Buy, out var blank, id: "   ");
            Create(5000.25, 1, T0, ProviderAggressorFlag.Buy, out var empty, id: "");
            Create(5000.25, 1, T0, ProviderAggressorFlag.Buy, out var real, id: "abc");
            Assert.Null(blank.TradeId);
            Assert.Null(empty.TradeId);
            Assert.False(blank.HasTradeId);
            Assert.Equal("abc", real.TradeId);
        }

        // ------------------------------------------------------------------ Validation
        [Fact]
        public void RejectsInvalidPrices()
        {
            Assert.Equal(TradeValidation.InvalidPrice, Create(double.NaN, 1, T0, ProviderAggressorFlag.Buy, out _));
            Assert.Equal(TradeValidation.InvalidPrice, Create(double.PositiveInfinity, 1, T0, ProviderAggressorFlag.Buy, out _));
            Assert.Equal(TradeValidation.InvalidPrice, Create(0, 1, T0, ProviderAggressorFlag.Buy, out _));
            Assert.Equal(TradeValidation.InvalidPrice, Create(-5, 1, T0, ProviderAggressorFlag.Buy, out _));
            Assert.Equal(TradeValidation.InvalidPrice, Create(1e300, 1, T0, ProviderAggressorFlag.Buy, out _));
        }

        [Fact]
        public void NonPositivePricesCanBeAllowedForSpreads()
        {
            var spreads = new TradePrintFactory(Es, "ES-SPREAD", allowNonPositivePrices: true);
            Assert.Equal(TradeValidation.Valid, spreads.TryCreate(-1.25, 1, T0, ProviderAggressorFlag.Buy, null, T0, out var t));
            Assert.Equal(-5L, t.TickIndex);
        }

        [Fact]
        public void RejectsNonPositiveOrNonFiniteQuantities()
        {
            Assert.Equal(TradeValidation.InvalidQuantity, Create(5000, 0, T0, ProviderAggressorFlag.Buy, out _));
            Assert.Equal(TradeValidation.InvalidQuantity, Create(5000, -3, T0, ProviderAggressorFlag.Buy, out _));
            Assert.Equal(TradeValidation.InvalidQuantity, Create(5000, double.NaN, T0, ProviderAggressorFlag.Buy, out _));
            Assert.Equal(TradeValidation.InvalidQuantity, Create(5000, double.PositiveInfinity, T0, ProviderAggressorFlag.Buy, out _));
        }

        [Fact]
        public void RejectsInvalidTimestamps()
        {
            Assert.Equal(TradeValidation.InvalidTimestamp, Create(5000, 1, default, ProviderAggressorFlag.Buy, out _, received: T0));
            Assert.Equal(TradeValidation.InvalidTimestamp, Create(5000, 1, new DateTime(1999, 12, 31, 0, 0, 0, DateTimeKind.Utc), ProviderAggressorFlag.Buy, out _, received: T0));
            Assert.Equal(TradeValidation.InvalidTimestamp, Create(5000, 1, DateTime.MaxValue, ProviderAggressorFlag.Buy, out _, received: default(DateTime)));
            Assert.Equal(TradeValidation.InvalidTimestamp, Create(5000, 1, T0.AddDays(2), ProviderAggressorFlag.Buy, out _, received: T0));
            Assert.Equal(TradeValidation.Valid, Create(5000, 1, T0.AddHours(1), ProviderAggressorFlag.Buy, out _, received: T0)); // within skew
        }

        [Fact]
        public void IngestorCountsInvalidTradesByReasonAndNeverQueuesThem()
        {
            var ingestor = new TradeIngestor(Factory, new TradeEventQueue(16));
            Assert.Equal(TradeIngestResult.Rejected, ingestor.Ingest(double.NaN, 1, T0, ProviderAggressorFlag.Buy, null, T0));
            Assert.Equal(TradeIngestResult.Rejected, ingestor.Ingest(5000, 0, T0, ProviderAggressorFlag.Buy, null, T0));
            Assert.Equal(TradeIngestResult.Rejected, ingestor.Ingest(5000, -1, T0, ProviderAggressorFlag.Buy, null, T0));
            Assert.Equal(TradeIngestResult.Rejected, ingestor.Ingest(5000, 1, default, ProviderAggressorFlag.Buy, null, T0));
            Assert.Equal(TradeIngestResult.Enqueued, ingestor.Ingest(5000, 1, T0, ProviderAggressorFlag.Buy, null, T0));

            var c = ingestor.ReadCounters();
            Assert.Equal(5, c.Received);
            Assert.Equal(1, c.InvalidPrice);
            Assert.Equal(2, c.InvalidQuantity);
            Assert.Equal(1, c.InvalidTimestamp);
            Assert.Equal(4, c.Invalid);
            Assert.Equal(1, c.Valid);
            Assert.Equal(1, ingestor.Queue.Count);
            Assert.Equal(T0, c.LastReceivedTimestampUtc);
        }

        [Fact]
        public void IngestorCountsLocalKindTimestampsAndOffGridPrices()
        {
            var ingestor = new TradeIngestor(Factory, new TradeEventQueue(16));
            ingestor.Ingest(5000.30, 1, new DateTime(2026, 12, 10, 15, 0, 0, DateTimeKind.Local), ProviderAggressorFlag.Buy, null, default);
            ingestor.Ingest(5000.25, 1, new DateTime(2026, 12, 10, 15, 0, 0, DateTimeKind.Unspecified), ProviderAggressorFlag.Buy, null, default);

            var c = ingestor.ReadCounters();
            Assert.Equal(1, c.LocalKindTimestamps);
            Assert.Equal(1, c.OffGridPrices);
        }
    }
}
