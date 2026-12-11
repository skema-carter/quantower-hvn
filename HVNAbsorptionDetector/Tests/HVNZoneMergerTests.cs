using System.Linq;
using HVNAbsorptionDetector.Detection;
using HVNAbsorptionDetector.Models;
using Xunit;
using static HVNAbsorptionDetector.Tests.TestData;

namespace HVNAbsorptionDetector.Tests
{
    public class HVNZoneMergerTests
    {
        /// <summary>Peak in tick offsets from BaseTick, using the raw volume of <paramref name="dist"/>.</summary>
        private static PeakCandidate Peak(VolumeDistribution dist, int peak, int lower, int upper, double smoothedPeak, double rv = 2.0, double prom = 1.0)
            => new PeakCandidate
            {
                PeakTick = BaseTick + peak,
                LowerTick = BaseTick + lower,
                UpperTick = BaseTick + upper,
                PeakVolume = smoothedPeak,
                RawPeakVolume = dist.VolumeAtTick(BaseTick + peak),
                RelativeVolume = rv,
                Prominence = prom,
                Qualified = true,
            };

        private static VolumeDistribution Profile()
        {
            var v = Flat(40, 10);
            for (int i = 10; i <= 18; i++) v[i] = 50;
            v[11] = 80; v[14] = 70; v[16] = 75;
            return Dist(v);
        }

        [Fact]
        public void MergesAdjacentQualifyingPeaks()
        {
            var d = Profile();
            var zones = new HVNZoneMerger(0).Merge(new[] { Peak(d, 11, 10, 12, 80), Peak(d, 14, 13, 15, 70) }, d);

            var z = Assert.Single(zones);
            Assert.Equal(BaseTick + 10, z.LowerTick);
            Assert.Equal(BaseTick + 15, z.UpperTick);
            Assert.Equal(2, z.PeakCount);
        }

        [Fact]
        public void MergesPeaksWithinMergeDistance()
        {
            var d = Profile();
            // gap between 12 and 15 is two empty ticks (13, 14)
            var zones = new HVNZoneMerger(2).Merge(new[] { Peak(d, 11, 10, 12, 80), Peak(d, 16, 15, 17, 75) }, d);

            var z = Assert.Single(zones);
            Assert.Equal(BaseTick + 10, z.LowerTick);
            Assert.Equal(BaseTick + 17, z.UpperTick);
        }

        [Fact]
        public void KeepsPeaksOutsideMergeDistanceSeparate()
        {
            var d = Profile();
            // gap between 12 and 16 is three empty ticks (13, 14, 15)
            var zones = new HVNZoneMerger(2).Merge(new[] { Peak(d, 16, 16, 18, 75), Peak(d, 11, 10, 12, 80) }, d);

            Assert.Equal(2, zones.Count);
            Assert.Equal(BaseTick + 10, zones[0].LowerTick); // ordered by price regardless of input order
            Assert.Equal(BaseTick + 12, zones[0].UpperTick);
            Assert.Equal(BaseTick + 16, zones[1].LowerTick);
            Assert.Equal(BaseTick + 18, zones[1].UpperTick);
            Assert.Equal(1, zones[0].PeakCount);
        }

        [Fact]
        public void MergedZoneBoundariesSpanTransitiveChain()
        {
            var d = Profile();
            var peaks = new[]
            {
                Peak(d, 5, 5, 6, 30), Peak(d, 8, 8, 9, 30), Peak(d, 11, 11, 12, 80), // gaps of 1 -> one zone
                Peak(d, 30, 30, 31, 20),                                             // far away
            };

            var zones = new HVNZoneMerger(1).Merge(peaks, d);

            Assert.Equal(2, zones.Count);
            Assert.Equal(BaseTick + 5, zones[0].LowerTick);
            Assert.Equal(BaseTick + 12, zones[0].UpperTick);
            Assert.Equal(3, zones[0].PeakCount);
            double expectedTotal = Enumerable.Range(5, 8).Sum(i => d[i]);
            Assert.Equal(expectedTotal, zones[0].TotalVolume, 9);
        }

        [Fact]
        public void OverlappingZonesMergeEvenWithZeroDistance()
        {
            var d = Profile();
            var z = Assert.Single(new HVNZoneMerger(0).Merge(new[] { Peak(d, 11, 10, 14, 80), Peak(d, 14, 13, 16, 70) }, d));
            Assert.Equal(BaseTick + 10, z.LowerTick);
            Assert.Equal(BaseTick + 16, z.UpperTick);
        }

        [Fact]
        public void PeakPriceIsHighestRawVolumeLevelAndMetricsComeFromDominantPeak()
        {
            var d = Profile();
            var z = Assert.Single(new HVNZoneMerger(2).Merge(new[]
            {
                Peak(d, 11, 10, 12, 80, rv: 3.0, prom: 2.0),
                Peak(d, 16, 15, 17, 75, rv: 2.5, prom: 1.5),
            }, d));

            Assert.Equal(BaseTick + 11, z.PeakTick); // raw 80 is the max inside [10, 17]
            Assert.Equal(80.0, z.RawPeakVolume, 9);
            Assert.Equal(3.0, z.RelativeVolume, 9);
            Assert.Equal(2.0, z.Prominence, 9);
            Assert.Equal(80.0, z.PeakVolume, 9);
        }

        [Fact]
        public void PeakPriceTieGoesToLevelNearestDominantPeakThenLowerPrice()
        {
            var v = Flat(40, 10);
            for (int i = 10; i <= 20; i++) v[i] = 40;
            v[11] = 90; v[19] = 90; // equal raw maxima at both ends
            var d = Dist(v);

            // dominant constituent (higher smoothed peak) sits at 18 -> tie resolves to 19
            var z = Assert.Single(new HVNZoneMerger(0).Merge(new[] { Peak(d, 11, 10, 15, 70), Peak(d, 18, 15, 20, 85) }, d));
            Assert.Equal(BaseTick + 19, z.PeakTick);

            // dominant at 15, equidistant from 11 and 19 -> lower price
            var z2 = Assert.Single(new HVNZoneMerger(0).Merge(new[] { Peak(d, 15, 10, 20, 85) }, d));
            Assert.Equal(BaseTick + 11, z2.PeakTick);
        }

        [Fact]
        public void MergeIsIndependentOfInputOrder()
        {
            var d = Profile();
            var a = Peak(d, 11, 10, 12, 80);
            var b = Peak(d, 14, 13, 15, 70);
            var c = Peak(d, 30, 30, 31, 20);

            var forward = new HVNZoneMerger(1).Merge(new[] { a, b, c }, d);
            var reverse = new HVNZoneMerger(1).Merge(new[] { c, b, a }, d);

            Assert.True(forward.SequenceEqual(reverse));
        }
    }
}
