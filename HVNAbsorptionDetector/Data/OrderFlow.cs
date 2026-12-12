using System;
using System.Collections.Generic;
using System.Globalization;

namespace HVNAbsorptionDetector.Data
{
    /// <summary>The standard rolling windows of the trade stream processor.</summary>
    public static class TradeWindows
    {
        public static readonly TimeSpan OneSecond = TimeSpan.FromSeconds(1);
        public static readonly TimeSpan FiveSeconds = TimeSpan.FromSeconds(5);
        public static readonly TimeSpan FifteenSeconds = TimeSpan.FromSeconds(15);
        public static readonly TimeSpan ThirtySeconds = TimeSpan.FromSeconds(30);
        public static readonly TimeSpan SixtySeconds = TimeSpan.FromSeconds(60);

        public static IReadOnlyList<TimeSpan> Standard { get; } = new[] { OneSecond, FiveSeconds, FifteenSeconds, ThirtySeconds, SixtySeconds };
    }

    /// <summary>
    /// Aggressor-split volume of a set of trades (all trades, one price, a price range, or a time window).
    /// Delta = Buy - Sell. Unknown volume counts in <see cref="TotalVolume"/> only and never in delta or coverage.
    /// </summary>
    public readonly struct OrderFlowTotals
    {
        public static readonly OrderFlowTotals Empty = default;

        public OrderFlowTotals(double buyVolume, double sellVolume, double unknownVolume, long buyTradeCount, long sellTradeCount, long unknownTradeCount)
        {
            BuyVolume = buyVolume;
            SellVolume = sellVolume;
            UnknownVolume = unknownVolume;
            BuyTradeCount = buyTradeCount;
            SellTradeCount = sellTradeCount;
            UnknownTradeCount = unknownTradeCount;
        }

        public double BuyVolume { get; }
        public double SellVolume { get; }
        public double UnknownVolume { get; }
        public long BuyTradeCount { get; }
        public long SellTradeCount { get; }
        public long UnknownTradeCount { get; }

        public double TotalVolume => BuyVolume + SellVolume + UnknownVolume;

        /// <summary>Buy + Sell.</summary>
        public double ClassifiedVolume => BuyVolume + SellVolume;

        /// <summary>Buy - Sell.</summary>
        public double Delta => BuyVolume - SellVolume;

        public long TradeCount => BuyTradeCount + SellTradeCount + UnknownTradeCount;

        /// <summary>ClassifiedVolume / TotalVolume, or 0 when there is no volume.</summary>
        public double AggressorCoverage
        {
            get
            {
                double total = TotalVolume;
                return total > 0 ? Math.Min(1.0, ClassifiedVolume / total) : 0.0;
            }
        }

        public bool IsEmpty => TradeCount == 0;

        public OrderFlowTotals Add(OrderFlowTotals other)
            => new OrderFlowTotals(
                BuyVolume + other.BuyVolume,
                SellVolume + other.SellVolume,
                UnknownVolume + other.UnknownVolume,
                BuyTradeCount + other.BuyTradeCount,
                SellTradeCount + other.SellTradeCount,
                UnknownTradeCount + other.UnknownTradeCount);

        public override string ToString()
            => string.Format(CultureInfo.InvariantCulture, "vol {0} (buy {1}, sell {2}, unk {3}) delta {4} trades {5}",
                TotalVolume, BuyVolume, SellVolume, UnknownVolume, Delta, TradeCount);
    }

    /// <summary>Mutable running sums used inside the processor. Removing a side's last trade resets that side to exactly 0.</summary>
    internal struct FlowAccumulator
    {
        public double Buy;
        public double Sell;
        public double Unknown;
        public long BuyTrades;
        public long SellTrades;
        public long UnknownTrades;

        public long TradeCount => BuyTrades + SellTrades + UnknownTrades;

        public void Add(AggressorSide side, double quantity)
        {
            switch (side)
            {
                case AggressorSide.Buy:
                    Buy += quantity;
                    BuyTrades++;
                    break;
                case AggressorSide.Sell:
                    Sell += quantity;
                    SellTrades++;
                    break;
                default:
                    Unknown += quantity;
                    UnknownTrades++;
                    break;
            }
        }

        /// <summary>Removes one trade. Exact for integer sizes; for fractional sizes, the sum resets to 0 with the last trade (no drift).</summary>
        public void Subtract(AggressorSide side, double quantity)
        {
            switch (side)
            {
                case AggressorSide.Buy:
                    if (--BuyTrades <= 0) { BuyTrades = 0; Buy = 0; }
                    else Buy -= quantity;
                    break;
                case AggressorSide.Sell:
                    if (--SellTrades <= 0) { SellTrades = 0; Sell = 0; }
                    else Sell -= quantity;
                    break;
                default:
                    if (--UnknownTrades <= 0) { UnknownTrades = 0; Unknown = 0; }
                    else Unknown -= quantity;
                    break;
            }
        }

        public void Add(in FlowAccumulator other)
        {
            Buy += other.Buy;
            Sell += other.Sell;
            Unknown += other.Unknown;
            BuyTrades += other.BuyTrades;
            SellTrades += other.SellTrades;
            UnknownTrades += other.UnknownTrades;
        }

        public OrderFlowTotals ToTotals() => new OrderFlowTotals(Buy, Sell, Unknown, BuyTrades, SellTrades, UnknownTrades);
    }

    /// <summary>Order flow at one tick index.</summary>
    public readonly struct PriceLevelFlow
    {
        public PriceLevelFlow(long tickIndex, OrderFlowTotals totals)
        {
            TickIndex = tickIndex;
            Totals = totals;
        }

        public long TickIndex { get; }
        public OrderFlowTotals Totals { get; }
    }

    /// <summary>State of one rolling time window as of <see cref="AsOfUtc"/>.</summary>
    public readonly struct TradeWindowStats
    {
        public TradeWindowStats(TimeSpan window, OrderFlowTotals totals, int uniquePriceLevels, DateTime? asOfUtc)
        {
            Window = window;
            Totals = totals;
            UniquePriceLevels = uniquePriceLevels;
            AsOfUtc = asOfUtc;
        }

        public TimeSpan Window { get; }
        public OrderFlowTotals Totals { get; }

        /// <summary>Number of distinct tick indices with at least one trade in the window.</summary>
        public int UniquePriceLevels { get; }

        /// <summary>The processor clock the window is evaluated at; null before the first trade.</summary>
        public DateTime? AsOfUtc { get; }
    }

    /// <summary>
    /// Read-only order-flow queries over the live trade stream, for the absorption engine (Task 003).
    /// Windows are rolling windows ending at the processor clock: a trade belongs to window L when
    /// <c>clock - L &lt; effectiveTime &lt;= clock</c>. <paramref name="timeWindow"/> must be one of
    /// <see cref="Windows"/>; any other value throws <see cref="ArgumentException"/>.
    /// </summary>
    public interface IOrderFlowQuery
    {
        IReadOnlyList<TimeSpan> Windows { get; }

        /// <summary>The processor clock (latest trade time, or a later time passed to AdvanceTime). Null before data.</summary>
        DateTime? ClockUtc { get; }

        OrderFlowTotals GetFlowAtPrice(long tickIndex, TimeSpan timeWindow);

        /// <summary>Sum over ticks lowerTick..upperTick inclusive.</summary>
        OrderFlowTotals GetFlowInPriceRange(long lowerTick, long upperTick, TimeSpan timeWindow);

        TradeWindowStats GetWindowStats(TimeSpan timeWindow);

        double GetVolumeAtPrice(long tickIndex, TimeSpan timeWindow);
        double GetBuyVolumeAtPrice(long tickIndex, TimeSpan timeWindow);
        double GetSellVolumeAtPrice(long tickIndex, TimeSpan timeWindow);
        double GetDeltaAtPrice(long tickIndex, TimeSpan timeWindow);

        double GetVolumeInPriceRange(long lowerTick, long upperTick, TimeSpan timeWindow);
        double GetBuyVolumeInPriceRange(long lowerTick, long upperTick, TimeSpan timeWindow);
        double GetSellVolumeInPriceRange(long lowerTick, long upperTick, TimeSpan timeWindow);
        double GetDeltaInPriceRange(long lowerTick, long upperTick, TimeSpan timeWindow);
    }
}
