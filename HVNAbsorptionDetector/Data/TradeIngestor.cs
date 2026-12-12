using System;
using System.Threading;

namespace HVNAbsorptionDetector.Data
{
    public enum TradeIngestResult
    {
        Enqueued = 0,

        /// <summary>Failed validation (counted by reason); not queued.</summary>
        Rejected = 1,

        /// <summary>Valid, but the queue was full; counted as overflow.</summary>
        Overflow = 2,
    }

    /// <summary>Callback-side counters (a consistent-enough copy read with atomic loads).</summary>
    public sealed class TradeIngestCounters
    {
        public static readonly TradeIngestCounters Empty = new TradeIngestCounters();

        /// <summary>Every trade delivered by the market-data callback.</summary>
        public long Received { get; init; }
        public long InvalidPrice { get; init; }
        public long InvalidQuantity { get; init; }
        public long InvalidTimestamp { get; init; }
        public long Invalid => InvalidPrice + InvalidQuantity + InvalidTimestamp;
        public long Valid => Received - Invalid;

        /// <summary>Valid trades rejected because the queue was full.</summary>
        public long QueueOverflows { get; init; }

        /// <summary>Valid trades whose provider aggressor flag was not one of the verified values (mapped to Unknown).</summary>
        public long UnrecognizedAggressorFlags { get; init; }

        /// <summary>Received timestamps with <see cref="DateTimeKind.Local"/> (read as UTC like Quantower does; suspicious).</summary>
        public long LocalKindTimestamps { get; init; }

        /// <summary>Valid trades whose price was off the tick grid and was rounded.</summary>
        public long OffGridPrices { get; init; }

        /// <summary>Exceptions caught in the callback (should stay 0).</summary>
        public long CallbackErrors { get; init; }

        /// <summary>Provider timestamp of the most recently received valid trade.</summary>
        public DateTime? LastReceivedTimestampUtc { get; init; }

        /// <summary>Local UTC clock at the most recent callback.</summary>
        public DateTime? LastReceivedAtUtc { get; init; }
    }

    /// <summary>
    /// The only code that runs on the market-data callback thread: validate, normalize, count, enqueue.
    /// Thread-safe (any number of concurrent callers); no aggregation or chart state is touched here.
    /// </summary>
    public sealed class TradeIngestor
    {
        private long received, invalidPrice, invalidQuantity, invalidTimestamp, overflows, unrecognized, localKind, offGrid, callbackErrors;
        private long lastTimestampTicks;   // 0 = none
        private long lastReceivedAtTicks;  // 0 = none

        public TradeIngestor(TradePrintFactory factory, TradeEventQueue queue)
        {
            Factory = factory ?? throw new ArgumentNullException(nameof(factory));
            Queue = queue ?? throw new ArgumentNullException(nameof(queue));
        }

        public TradePrintFactory Factory { get; }

        public TradeEventQueue Queue { get; }

        public TradeIngestResult Ingest(
            double price,
            double quantity,
            DateTime timestamp,
            ProviderAggressorFlag flag,
            string? tradeId,
            DateTime receivedAtUtc)
        {
            Interlocked.Increment(ref received);
            if (receivedAtUtc != default)
                Interlocked.Exchange(ref lastReceivedAtTicks, receivedAtUtc.Ticks);
            if (timestamp.Kind == DateTimeKind.Local)
                Interlocked.Increment(ref localKind);

            var result = Factory.TryCreate(price, quantity, timestamp, flag, tradeId, receivedAtUtc, out var trade);
            switch (result)
            {
                case TradeValidation.InvalidPrice:
                    Interlocked.Increment(ref invalidPrice);
                    return TradeIngestResult.Rejected;
                case TradeValidation.InvalidQuantity:
                    Interlocked.Increment(ref invalidQuantity);
                    return TradeIngestResult.Rejected;
                case TradeValidation.InvalidTimestamp:
                    Interlocked.Increment(ref invalidTimestamp);
                    return TradeIngestResult.Rejected;
            }

            Interlocked.Exchange(ref lastTimestampTicks, trade.TimestampUtc.Ticks);
            if (!AggressorMapping.IsRecognized(flag))
                Interlocked.Increment(ref unrecognized);
            if (trade.IsOffGrid)
                Interlocked.Increment(ref offGrid);

            if (Queue.TryEnqueue(in trade))
                return TradeIngestResult.Enqueued;

            Interlocked.Increment(ref overflows);
            return TradeIngestResult.Overflow;
        }

        /// <summary>Records an exception thrown while reading the platform's trade object.</summary>
        public void RecordCallbackError() => Interlocked.Increment(ref callbackErrors);

        public TradeIngestCounters ReadCounters()
        {
            long ts = Interlocked.Read(ref lastTimestampTicks);
            long at = Interlocked.Read(ref lastReceivedAtTicks);
            return new TradeIngestCounters
            {
                Received = Interlocked.Read(ref received),
                InvalidPrice = Interlocked.Read(ref invalidPrice),
                InvalidQuantity = Interlocked.Read(ref invalidQuantity),
                InvalidTimestamp = Interlocked.Read(ref invalidTimestamp),
                QueueOverflows = Interlocked.Read(ref overflows),
                UnrecognizedAggressorFlags = Interlocked.Read(ref unrecognized),
                LocalKindTimestamps = Interlocked.Read(ref localKind),
                OffGridPrices = Interlocked.Read(ref offGrid),
                CallbackErrors = Interlocked.Read(ref callbackErrors),
                LastReceivedTimestampUtc = ts == 0 ? (DateTime?)null : new DateTime(ts, DateTimeKind.Utc),
                LastReceivedAtUtc = at == 0 ? (DateTime?)null : new DateTime(at, DateTimeKind.Utc),
            };
        }
    }
}
