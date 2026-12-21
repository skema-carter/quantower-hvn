using System;

namespace HVNAbsorptionDetector.Data
{
    /// <summary>Settings of the large-trade (bubble) detector.</summary>
    public sealed record LargeTradeSettings
    {
        /// <summary>Minimum aggregated size, in contracts, for a trade to be shown as a bubble.</summary>
        public double MinQuantity { get; init; } = 25;

        /// <summary>
        /// Consecutive prints with the same aggressor side and at most this much time between them are merged into one
        /// large trade. One aggressive order that sweeps or fills against several resting orders is usually reported as
        /// several prints with (almost) the same timestamp. Zero merges only identical timestamps.
        /// </summary>
        public TimeSpan MergeWindow { get; init; } = TimeSpan.FromMilliseconds(5);

        /// <summary>Most recent large trades kept (memory bound). Older ones are dropped and counted.</summary>
        public int MaxStored { get; init; } = 5000;

        /// <summary>
        /// Default minimum size for an instrument root, used when the indicator's size input is 0 (auto). ES/MES 100 and
        /// NQ/MNQ 40: an NQ contract is worth about 1.5 ES contracts and NQ trades about 2.5 times fewer contracts, so 100 on
        /// ES is about as rare as 40 on NQ. Micro contracts use their full-size values until they are tuned. Others: 25.
        /// </summary>
        public static double DefaultMinQuantity(string? root)
        {
            switch ((root ?? string.Empty).Trim().ToUpperInvariant())
            {
                case "ES":
                case "MES":
                    return 100;
                case "NQ":
                case "MNQ":
                    return 40;
                default:
                    return 25;
            }
        }

        public LargeTradeSettings Normalized() => this with
        {
            MinQuantity = MinQuantity > 0 && !double.IsInfinity(MinQuantity) ? MinQuantity : 25,
            MergeWindow = MergeWindow < TimeSpan.Zero ? TimeSpan.Zero : (MergeWindow > TimeSpan.FromSeconds(1) ? TimeSpan.FromSeconds(1) : MergeWindow),
            MaxStored = MaxStored < 16 ? 16 : (MaxStored > 1_000_000 ? 1_000_000 : MaxStored),
        };
    }

    /// <summary>One large aggressive trade: one print, or several merged prints of the same side.</summary>
    public readonly struct LargeTrade
    {
        public LargeTrade(long id, DateTime startUtc, DateTime endUtc, AggressorSide side, double quantity,
            double averagePrice, double lowPrice, double highPrice, int printCount)
        {
            Id = id;
            StartUtc = startUtc;
            EndUtc = endUtc;
            Side = side;
            Quantity = quantity;
            AveragePrice = averagePrice;
            LowPrice = lowPrice;
            HighPrice = highPrice;
            PrintCount = printCount;
        }

        public long Id { get; }
        public DateTime StartUtc { get; }
        public DateTime EndUtc { get; }

        /// <summary>Buy = aggressive buyer (lifted the offer); Sell = aggressive seller (hit the bid); Unknown = no side.</summary>
        public AggressorSide Side { get; }

        public double Quantity { get; }

        /// <summary>Volume-weighted average price of the merged prints.</summary>
        public double AveragePrice { get; }

        public double LowPrice { get; }
        public double HighPrice { get; }
        public int PrintCount { get; }

        /// <summary>True when the merged prints traded at more than one price (the order swept several levels).</summary>
        public bool IsSweep => HighPrice > LowPrice;
    }

    /// <summary>
    /// Finds large aggressive trades in the live trade stream for the bubble display. Feed it the trades the Task 002
    /// processor accepted, in arrival order. Single-threaded; memory is bounded by <see cref="LargeTradeSettings.MaxStored"/>.
    /// </summary>
    /// <remarks>
    /// Prints merge while the side is the same (Buy or Sell; unknown-side prints are never merged, because nothing says
    /// they belong to one order), the time does not go backwards, and the gap to the previous print is at most
    /// <see cref="LargeTradeSettings.MergeWindow"/>. A merged trade is shown as soon as its size reaches the minimum, and
    /// keeps growing while prints still merge into it.
    /// </remarks>
    public sealed class LargeTradeAggregator
    {
        private readonly LargeTrade[] ring;
        private int ringStart;
        private int ringCount;

        private bool hasBlock;
        private long blockId;
        private AggressorSide blockSide;
        private long blockStartTicks;
        private long blockEndTicks;
        private double blockQuantity;
        private double blockPriceVolume;
        private double blockLow;
        private double blockHigh;
        private int blockPrints;
        private long nextId;
        private readonly long[] sizeCounts = new long[SizeBuckets.Length];

        /// <summary>Sizes the <see cref="SizeCounts"/> tally counts merged trades at or above, to help choose the minimum.</summary>
        public static readonly double[] SizeBuckets = { 20, 40, 60, 100, 200 };

        public LargeTradeAggregator(LargeTradeSettings settings)
        {
            if (settings == null) throw new ArgumentNullException(nameof(settings));
            Settings = settings.Normalized();
            ring = new LargeTrade[Settings.MaxStored];
        }

        public LargeTradeSettings Settings { get; }

        /// <summary>Changes whenever the visible set of large trades changes.</summary>
        public long Version { get; private set; }

        /// <summary>Large trades dropped because <see cref="LargeTradeSettings.MaxStored"/> was reached.</summary>
        public long Dropped { get; private set; }

        /// <summary>Number of large trades found so far (including the one still merging, if it is large).</summary>
        public long LargeTradeCount { get; private set; }

        /// <summary>
        /// Merged trades of every size seen so far (shown or not) at or above each of <see cref="SizeBuckets"/>, counting
        /// the one still merging. Lets the minimum be chosen from what the instrument actually trades.
        /// </summary>
        public long[] SizeCounts()
        {
            var result = (long[])sizeCounts.Clone();
            if (hasBlock)
                for (int i = 0; i < SizeBuckets.Length; i++)
                    if (blockQuantity >= SizeBuckets[i])
                        result[i]++;
            return result;
        }

        /// <summary>Biggest merged trade seen so far (shown or not); zero size before the first trade.</summary>
        public double BiggestQuantity { get; private set; }

        public AggressorSide BiggestSide { get; private set; }

        public DateTime BiggestUtc { get; private set; }

        public void Add(in TradePrint trade)
        {
            if (!(trade.Quantity > 0) || double.IsInfinity(trade.Quantity))
                return;

            long ts = trade.TimestampUtc.Ticks;
            if (hasBlock && CanMerge(trade.AggressorSide, ts))
            {
                bool wasLarge = blockQuantity >= Settings.MinQuantity;
                blockQuantity += trade.Quantity;
                blockPriceVolume += trade.Price * trade.Quantity;
                if (trade.Price < blockLow) blockLow = trade.Price;
                if (trade.Price > blockHigh) blockHigh = trade.Price;
                if (ts > blockEndTicks) blockEndTicks = ts;
                blockPrints++;
                NoteBiggest();
                if (blockQuantity >= Settings.MinQuantity)
                {
                    if (!wasLarge)
                        LargeTradeCount++;
                    Version++;
                }

                return;
            }

            CloseBlock();
            hasBlock = true;
            blockId = ++nextId;
            blockSide = trade.AggressorSide;
            blockStartTicks = ts;
            blockEndTicks = ts;
            blockQuantity = trade.Quantity;
            blockPriceVolume = trade.Price * trade.Quantity;
            blockLow = trade.Price;
            blockHigh = trade.Price;
            blockPrints = 1;
            NoteBiggest();
            if (blockQuantity >= Settings.MinQuantity)
            {
                LargeTradeCount++;
                Version++;
            }
        }

        /// <summary>Stored large trades, oldest first, followed by the one still merging if it is already large.</summary>
        public LargeTrade[] Snapshot()
        {
            bool openIsLarge = hasBlock && blockQuantity >= Settings.MinQuantity;
            var result = new LargeTrade[ringCount + (openIsLarge ? 1 : 0)];
            for (int i = 0; i < ringCount; i++)
                result[i] = ring[(ringStart + i) % ring.Length];
            if (openIsLarge)
                result[ringCount] = CurrentBlock();
            return result;
        }

        private bool CanMerge(AggressorSide side, long ts)
            => side == blockSide
               && side != AggressorSide.Unknown
               && ts >= blockStartTicks
               && ts - blockEndTicks <= Settings.MergeWindow.Ticks;

        private LargeTrade CurrentBlock()
            => new LargeTrade(blockId, new DateTime(blockStartTicks, DateTimeKind.Utc), new DateTime(blockEndTicks, DateTimeKind.Utc),
                blockSide, blockQuantity, blockPriceVolume / blockQuantity, blockLow, blockHigh, blockPrints);

        private void NoteBiggest()
        {
            if (blockQuantity <= BiggestQuantity)
                return;
            BiggestQuantity = blockQuantity;
            BiggestSide = blockSide;
            BiggestUtc = new DateTime(blockStartTicks, DateTimeKind.Utc);
        }

        private void CloseBlock()
        {
            if (!hasBlock)
                return;
            hasBlock = false;
            for (int i = 0; i < SizeBuckets.Length; i++)
                if (blockQuantity >= SizeBuckets[i])
                    sizeCounts[i]++;
            if (blockQuantity < Settings.MinQuantity)
                return;

            if (ringCount == ring.Length)
            {
                ringStart = (ringStart + 1) % ring.Length; // drop the oldest
                ringCount--;
                Dropped++;
            }

            ring[(ringStart + ringCount) % ring.Length] = CurrentBlock();
            ringCount++;
        }
    }

    /// <summary>
    /// Bubble size: area proportional to size, so a trade 4× the minimum has twice the radius. Radius = BaseRadius × scale ×
    /// sqrt(size / minimum), capped at MaxRadius × scale (default scale 4: 20 px at the minimum, at most 60 px).
    /// </summary>
    public static class LargeTradeBubble
    {
        public const float BaseRadius = 5f;
        public const float MaxRadius = 15f;

        public static float Radius(double quantity, double minQuantity, double scale)
        {
            if (!(minQuantity > 0) || !(quantity > 0) || !(scale > 0))
                return 0;
            double r = BaseRadius * scale * Math.Sqrt(quantity / minQuantity);
            double max = MaxRadius * scale;
            return (float)(r > max ? max : r);
        }
    }
}
