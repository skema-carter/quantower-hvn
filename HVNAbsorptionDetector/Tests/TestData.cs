using System;
using System.Collections.Generic;
using System.Linq;
using HVNAbsorptionDetector.Configuration;
using HVNAbsorptionDetector.Data;
using HVNAbsorptionDetector.Models;

namespace HVNAbsorptionDetector.Tests
{
    /// <summary>Deterministic synthetic data builders shared by the tests.</summary>
    internal static class TestData
    {
        public const double EsTickSize = 0.25;
        public const long BaseTick = 20000; // 5000.00 on ES

        public static readonly TickNormalizer Es = new TickNormalizer(EsTickSize);

        public static DateTime Utc(int y, int mo, int d, int h, int mi) => new DateTime(y, mo, d, h, mi, 0, DateTimeKind.Utc);

        /// <summary>1-minute bar with total volume only (no aggressor classification).</summary>
        public static ProfileBarData Bar(DateTime openUtc, params (double price, double volume)[] levels)
            => ProfileBarData.Create(openUtc, openUtc.AddMinutes(1),
                levels.Select(l => new RawPriceLevel(l.price, l.volume, 0, 0, 0)), Es);

        /// <summary>1-minute bar with buy/sell classification; Delta = buy - sell.</summary>
        public static ProfileBarData BarBuySell(DateTime openUtc, params (double price, double buy, double sell)[] levels)
            => ProfileBarData.Create(openUtc, openUtc.AddMinutes(1),
                levels.Select(l => new RawPriceLevel(l.price, l.buy + l.sell, l.buy, l.sell, l.buy - l.sell)), Es);

        public static double[] Flat(int count, double volume) => Enumerable.Repeat(volume, count).ToArray();

        public static VolumeDistribution Dist(double[] volumes) => new VolumeDistribution(BaseTick, 1, volumes);

        public static HVNSettings Settings(Action<HVNSettings>? configure = null)
        {
            var s = new HVNSettings();
            configure?.Invoke(s);
            return s;
        }

        /// <summary>
        /// Deterministic bar stream whose volume clusters around a few "magnet" prices, so HVNs form.
        /// Uses a fixed LCG (no System.Random) for reproducibility across runtimes.
        /// </summary>
        public static IReadOnlyList<ProfileBarData> ClusteredBars(DateTime firstOpenUtc, int count)
        {
            var magnets = new[] { 5000.00, 5006.00, 4994.50 };
            uint state = 12345;
            var bars = new List<ProfileBarData>(count);
            for (int k = 0; k < count; k++)
            {
                state = unchecked(state * 1664525u + 1013904223u);
                int noiseTicks = (int)(state >> 28) % 5 - 2;               // -2..+2
                double center = magnets[(k / 40) % magnets.Length] + noiseTicks * EsTickSize;

                var levels = new List<(double, double)>();
                for (int off = -4; off <= 4; off++)
                {
                    state = unchecked(state * 1664525u + 1013904223u);
                    double jitter = (state >> 29) % 3;                        // 0..2
                    double vol = (5 - Math.Abs(off)) * 10 + jitter;
                    levels.Add((center + off * EsTickSize, vol));
                }

                bars.Add(Bar(firstOpenUtc.AddMinutes(k), levels.ToArray()));
            }

            return bars;
        }
    }
}
