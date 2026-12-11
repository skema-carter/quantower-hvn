using System;
using System.Collections.Generic;
using System.Linq;
using HVNAbsorptionDetector.Models;

namespace HVNAbsorptionDetector.Data
{
    /// <summary>One price level as delivered by a data source, before tick normalization.</summary>
    public readonly struct RawPriceLevel
    {
        public RawPriceLevel(double price, double volume, double buyVolume, double sellVolume, double delta)
        {
            Price = price;
            Volume = volume;
            BuyVolume = buyVolume;
            SellVolume = sellVolume;
            Delta = delta;
        }

        public double Price { get; }
        public double Volume { get; }
        public double BuyVolume { get; }
        public double SellVolume { get; }
        public double Delta { get; }
    }

    /// <summary>Volume at one tick index within a bar.</summary>
    public readonly struct TickLevel
    {
        public TickLevel(long tick, LevelVolume volume)
        {
            Tick = tick;
            Volume = volume;
        }

        public long Tick { get; }
        public LevelVolume Volume { get; }
    }

    /// <summary>
    /// Platform-independent volume-at-price data of ONE completed bar. The Quantower indicator builds
    /// these from <c>VolumeAnalysisData.PriceLevels</c>; tests and research code build them directly.
    /// </summary>
    public sealed class ProfileBarData
    {
        private ProfileBarData(DateTime openTimeUtc, DateTime closeTimeUtc, TickLevel[] levels, int offGridLevelCount)
        {
            OpenTimeUtc = openTimeUtc;
            CloseTimeUtc = closeTimeUtc;
            Levels = levels;
            OffGridLevelCount = offGridLevelCount;

            foreach (var l in levels)
            {
                TotalVolume += l.Volume.Total;
                BuyVolume += l.Volume.Buy;
                SellVolume += l.Volume.Sell;
                Delta += l.Volume.Delta;
            }
        }

        public DateTime OpenTimeUtc { get; }

        /// <summary>Close time of the bar; HVN timestamps derived from this bar use this value.</summary>
        public DateTime CloseTimeUtc { get; }

        /// <summary>Levels sorted by ascending tick, one entry per tick.</summary>
        public IReadOnlyList<TickLevel> Levels { get; }

        public int OffGridLevelCount { get; }

        public double TotalVolume { get; }
        public double BuyVolume { get; }
        public double SellVolume { get; }
        public double Delta { get; }

        public bool HasAggressorData => BuyVolume + SellVolume > 0;

        /// <summary>
        /// Normalizes prices to ticks and aggregates levels that land on the same tick.
        /// Levels with a non-finite price or a non-finite/negative volume are dropped.
        /// Non-finite buy/sell/delta values are treated as zero (not supplied).
        /// </summary>
        public static ProfileBarData Create(DateTime openTimeUtc, DateTime closeTimeUtc, IEnumerable<RawPriceLevel> rawLevels, TickNormalizer normalizer)
        {
            if (rawLevels == null) throw new ArgumentNullException(nameof(rawLevels));
            if (normalizer == null) throw new ArgumentNullException(nameof(normalizer));
            if (closeTimeUtc < openTimeUtc)
                throw new ArgumentException("Bar close time precedes its open time.", nameof(closeTimeUtc));

            var byTick = new Dictionary<long, LevelVolume>();
            int offGrid = 0;
            foreach (var raw in rawLevels)
            {
                if (double.IsNaN(raw.Price) || double.IsInfinity(raw.Price))
                    continue;
                if (double.IsNaN(raw.Volume) || double.IsInfinity(raw.Volume) || raw.Volume < 0)
                    continue;

                if (!normalizer.IsOnGrid(raw.Price))
                    offGrid++;

                long tick = normalizer.ToTick(raw.Price);
                var v = new LevelVolume(raw.Volume, Finite(raw.BuyVolume), Finite(raw.SellVolume), Finite(raw.Delta));
                byTick[tick] = byTick.TryGetValue(tick, out var existing) ? existing.Add(v) : v;
            }

            var levels = byTick
                .Where(kv => kv.Value.Total > 0 || kv.Value.Buy > 0 || kv.Value.Sell > 0)
                .OrderBy(kv => kv.Key)
                .Select(kv => new TickLevel(kv.Key, kv.Value))
                .ToArray();

            return new ProfileBarData(
                DateTime.SpecifyKind(openTimeUtc, DateTimeKind.Utc),
                DateTime.SpecifyKind(closeTimeUtc, DateTimeKind.Utc),
                levels,
                offGrid);
        }

        private static double Finite(double v) => double.IsNaN(v) || double.IsInfinity(v) ? 0.0 : v;
    }
}
