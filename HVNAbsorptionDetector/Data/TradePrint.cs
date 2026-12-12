using System;

namespace HVNAbsorptionDetector.Data
{
    /// <summary>Which side initiated (lifted/hit) a trade, as reported by the data provider.</summary>
    public enum AggressorSide
    {
        /// <summary>The provider did not classify the trade. Counts toward total volume, never toward delta.</summary>
        Unknown = 0,

        /// <summary>Buyer-initiated (traded at the ask).</summary>
        Buy = 1,

        /// <summary>Seller-initiated (traded at the bid).</summary>
        Sell = 2,
    }

    /// <summary>
    /// Platform-neutral mirror of the provider's aggressor flag. The numeric values of the first four members
    /// equal Quantower's <c>TradingPlatform.BusinessLayer.AggressorFlag</c> in v1.147.14 (verified by reflection:
    /// None = 0, Buy = 1, Sell = 2, NotSet = 3). The indicator maps by name, never by cast.
    /// </summary>
    public enum ProviderAggressorFlag
    {
        /// <summary>The provider explicitly reports "no aggressor".</summary>
        None = 0,

        Buy = 1,

        Sell = 2,

        /// <summary>The provider did not fill the field (Quantower's default for a <c>Last</c>).</summary>
        NotSet = 3,

        /// <summary>A value the integration does not recognise (for example from a newer API version).</summary>
        Unrecognized = 255,
    }

    /// <summary>Maps provider flags to <see cref="AggressorSide"/>. Never infers direction from price movement.</summary>
    public static class AggressorMapping
    {
        public static AggressorSide ToSide(ProviderAggressorFlag flag)
        {
            switch (flag)
            {
                case ProviderAggressorFlag.Buy:
                    return AggressorSide.Buy;
                case ProviderAggressorFlag.Sell:
                    return AggressorSide.Sell;
                default:
                    return AggressorSide.Unknown; // None, NotSet, Unrecognized and any undefined value
            }
        }

        /// <summary>True for the four flag values defined by the verified API.</summary>
        public static bool IsRecognized(ProviderAggressorFlag flag)
            => flag == ProviderAggressorFlag.None || flag == ProviderAggressorFlag.Buy
               || flag == ProviderAggressorFlag.Sell || flag == ProviderAggressorFlag.NotSet;
    }

    /// <summary>
    /// One normalized live trade (time and sales print). Immutable value type, so queueing and aggregating
    /// trades does not allocate one object per trade. Create instances with <see cref="TradePrintFactory"/>.
    /// </summary>
    public readonly struct TradePrint
    {
        internal TradePrint(
            DateTime timestampUtc,
            double price,
            long tickIndex,
            double quantity,
            AggressorSide aggressorSide,
            ProviderAggressorFlag providerFlag,
            string? tradeId,
            string symbolId,
            long sequenceNumber,
            DateTime receivedAtUtc,
            bool isOffGrid)
        {
            TimestampUtc = timestampUtc;
            Price = price;
            TickIndex = tickIndex;
            Quantity = quantity;
            AggressorSide = aggressorSide;
            ProviderFlag = providerFlag;
            TradeId = tradeId;
            SymbolId = symbolId;
            SequenceNumber = sequenceNumber;
            ReceivedAtUtc = receivedAtUtc;
            IsOffGrid = isOffGrid;
        }

        /// <summary>
        /// The provider's trade time. The original tick count is preserved exactly; only the
        /// <see cref="DateTime.Kind"/> is set to UTC (see <see cref="TradePrintFactory.NormalizeTimestamp"/>).
        /// </summary>
        public DateTime TimestampUtc { get; }

        /// <summary>The price as delivered by the provider.</summary>
        public double Price { get; }

        /// <summary>Price normalized with the shared <see cref="TickNormalizer"/> (round half away from zero).</summary>
        public long TickIndex { get; }

        /// <summary>Traded size (contracts for futures). Always positive and finite.</summary>
        public double Quantity { get; }

        public AggressorSide AggressorSide { get; }

        /// <summary>The raw provider flag the side was mapped from (kept for diagnostics).</summary>
        public ProviderAggressorFlag ProviderFlag { get; }

        /// <summary>Provider trade id, or null when the provider supplied none (empty/whitespace ids are null).</summary>
        public string? TradeId { get; }

        public string SymbolId { get; }

        /// <summary>Arrival order assigned by <see cref="TradeEventQueue"/> (1, 2, 3, ...). 0 = not queued.</summary>
        public long SequenceNumber { get; }

        /// <summary>Local clock (UTC) when the callback received the trade. Used for processing-lag metrics only.</summary>
        public DateTime ReceivedAtUtc { get; }

        /// <summary>True when the price was not on the symbol tick grid and was rounded.</summary>
        public bool IsOffGrid { get; }

        public bool HasTradeId => TradeId != null;

        public TradePrint WithSequence(long sequenceNumber)
            => new TradePrint(TimestampUtc, Price, TickIndex, Quantity, AggressorSide, ProviderFlag, TradeId, SymbolId,
                sequenceNumber, ReceivedAtUtc, IsOffGrid);

        public override string ToString()
            => $"#{SequenceNumber} {TimestampUtc:HH:mm:ss.fff} {Price} (tick {TickIndex}) x{Quantity} {AggressorSide}{(TradeId != null ? " id=" + TradeId : string.Empty)}";
    }

    /// <summary>Outcome of validating one raw trade.</summary>
    public enum TradeValidation
    {
        Valid = 0,

        /// <summary>Price is NaN/infinite, too large to index, or not positive (unless non-positive prices are allowed).</summary>
        InvalidPrice = 1,

        /// <summary>Quantity is NaN/infinite, zero or negative.</summary>
        InvalidQuantity = 2,

        /// <summary>Timestamp is unset (<c>default</c>), before <see cref="TradePrintFactory.MinimumTimestampUtc"/>,
        /// or more than <see cref="TradePrintFactory.MaxFutureSkew"/> ahead of the local receive time.</summary>
        InvalidTimestamp = 3,
    }

    /// <summary>
    /// Validates and normalizes raw trades into <see cref="TradePrint"/>. Stateless and immutable, so it is safe
    /// to call from the market-data callback thread.
    /// </summary>
    public sealed class TradePrintFactory
    {
        /// <summary>Trades stamped earlier than this are treated as having an invalid timestamp.</summary>
        public static readonly DateTime MinimumTimestampUtc = new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        /// <summary>How far a trade timestamp may be ahead of the local receive clock before it is rejected.</summary>
        public static readonly TimeSpan MaxFutureSkew = TimeSpan.FromDays(1);

        /// <summary>|price / tickSize| above this cannot be represented safely as a tick index.</summary>
        public const double MaxAbsTickIndex = 1e15;

        private readonly TickNormalizer normalizer;

        public TradePrintFactory(TickNormalizer normalizer, string symbolId, bool allowNonPositivePrices = false)
        {
            this.normalizer = normalizer ?? throw new ArgumentNullException(nameof(normalizer));
            SymbolId = symbolId ?? string.Empty;
            AllowNonPositivePrices = allowNonPositivePrices;
        }

        public string SymbolId { get; }

        public bool AllowNonPositivePrices { get; }

        public TickNormalizer Normalizer => normalizer;

        /// <summary>
        /// Quantower's convention: platform times are UTC. Quantower's own <c>new HistoryItemLast(last)</c> reads
        /// <c>Last.Time</c> ticks as UTC whatever their <see cref="DateTime.Kind"/> (verified against v1.147.14 for
        /// Unspecified and Local). The same rule is applied here, so live trades and Quantower tick history share one
        /// clock: the tick count is kept and the kind is set to UTC. No time-zone shift is ever applied.
        /// </summary>
        public static DateTime NormalizeTimestamp(DateTime timestamp)
            => timestamp.Kind == DateTimeKind.Utc ? timestamp : new DateTime(timestamp.Ticks, DateTimeKind.Utc);

        /// <summary>
        /// Validates and normalizes one raw trade. Never throws for bad market data: the reason is returned instead.
        /// </summary>
        /// <param name="receivedAtUtc">Local UTC clock at receipt; <c>default</c> skips the future-skew check.</param>
        public TradeValidation TryCreate(
            double price,
            double quantity,
            DateTime timestamp,
            ProviderAggressorFlag flag,
            string? tradeId,
            DateTime receivedAtUtc,
            out TradePrint trade)
        {
            trade = default;

            if (double.IsNaN(price) || double.IsInfinity(price))
                return TradeValidation.InvalidPrice;
            if (price <= 0 && !AllowNonPositivePrices)
                return TradeValidation.InvalidPrice;
            if (Math.Abs(price / normalizer.TickSize) > MaxAbsTickIndex)
                return TradeValidation.InvalidPrice;

            if (double.IsNaN(quantity) || double.IsInfinity(quantity) || quantity <= 0)
                return TradeValidation.InvalidQuantity;

            var ts = NormalizeTimestamp(timestamp);
            if (ts < MinimumTimestampUtc || ts.Ticks == DateTime.MaxValue.Ticks)
                return TradeValidation.InvalidTimestamp;
            if (receivedAtUtc != default && ts.Ticks - receivedAtUtc.Ticks > MaxFutureSkew.Ticks)
                return TradeValidation.InvalidTimestamp;

            string? id = string.IsNullOrWhiteSpace(tradeId) ? null : tradeId;
            trade = new TradePrint(
                ts,
                price,
                normalizer.ToTick(price),
                quantity,
                AggressorMapping.ToSide(flag),
                flag,
                id,
                SymbolId,
                0,
                receivedAtUtc == default ? default : NormalizeTimestamp(receivedAtUtc),
                !normalizer.IsOnGrid(price));
            return TradeValidation.Valid;
        }
    }
}
