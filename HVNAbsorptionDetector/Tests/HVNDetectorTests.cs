using System.Linq;
using HVNAbsorptionDetector.Configuration;
using HVNAbsorptionDetector.Detection;
using Xunit;
using static HVNAbsorptionDetector.Tests.TestData;

namespace HVNAbsorptionDetector.Tests
{
    public class HVNDetectorTests
    {
        /// <summary>41 levels of 10 contracts with a symmetric bump centred on index 20.</summary>
        private static double[] SinglePeak()
        {
            var v = Flat(41, 10);
            v[18] = 20; v[19] = 40; v[20] = 80; v[21] = 40; v[22] = 20;
            return v;
        }

        [Fact]
        public void DetectsSingleClearPeakWithExpectedBoundaries()
        {
            var result = new HVNDetector(Settings()).Detect(Dist(SinglePeak()));

            var zone = Assert.Single(result.Zones);
            Assert.Equal(BaseTick + 20, zone.PeakTick);
            // Triangular r=3: s[20]=41.25, s[19]=s[21]=36.875, s[18]=s[22]=28.75, s[17]=s[23]=20;
            // surrounding = 10, boundary level = 10 + 0.5*31.25 = 25.625 -> zone [18, 22]
            Assert.Equal(BaseTick + 18, zone.LowerTick);
            Assert.Equal(BaseTick + 22, zone.UpperTick);
            Assert.Equal(41.25, zone.PeakVolume, 9);
            Assert.Equal(3.125, zone.Prominence, 9);                // (41.25 - 10) / 10
            Assert.Equal(41.25 / (560.0 / 41.0), zone.RelativeVolume, 9); // mass is conserved by smoothing
            Assert.Equal(200.0, zone.TotalVolume, 9);              // 20+40+80+40+20
            Assert.Equal(1, zone.Rank);
        }

        [Fact]
        public void DetectsMultipleDistinctPeaksRankedByStrength()
        {
            var v = Flat(81, 10);
            v[18] = 20; v[19] = 40; v[20] = 80; v[21] = 40; v[22] = 20;
            v[57] = 20; v[58] = 40; v[59] = 80; v[60] = 160; v[61] = 80; v[62] = 40; v[63] = 20;

            var result = new HVNDetector(Settings()).Detect(Dist(v));

            Assert.Equal(2, result.Zones.Count);
            Assert.Equal(BaseTick + 60, result.Zones[0].PeakTick);
            Assert.Equal(1, result.Zones[0].Rank);
            Assert.Equal(BaseTick + 20, result.Zones[1].PeakTick);
            Assert.Equal(2, result.Zones[1].Rank);
            Assert.True(result.Zones[0].Strength > result.Zones[1].Strength);
            Assert.True(result.Zones[1].UpperTick < result.Zones[0].LowerTick);
        }

        [Fact]
        public void FlatDistributionHasNoPeaks()
        {
            var result = new HVNDetector(Settings()).Detect(Dist(Flat(50, 10)));

            Assert.Empty(result.Peaks);
            Assert.Empty(result.Zones);
        }

        [Fact]
        public void EmptyOrZeroDistributionsHaveNoZones()
        {
            var detector = new HVNDetector(Settings());
            Assert.Empty(detector.Detect(Dist(new double[0])).Zones);
            Assert.Empty(detector.Detect(Dist(Flat(20, 0))).Zones);
            Assert.Empty(detector.Detect(Dist(new double[] { 500 })).Zones); // single level is not a node
        }

        [Fact]
        public void EqualVolumeNeighboursResolveDeterministicallyToLowerPrice()
        {
            var v = Flat(41, 10);
            v[18] = 30; v[19] = 60; v[20] = 60; v[21] = 30;

            foreach (var method in new[] { SmoothingMethod.None, SmoothingMethod.Box, SmoothingMethod.Triangular })
            {
                var detector = new HVNDetector(Settings(s => s.SmoothingMethod = method));
                var first = detector.Detect(Dist(v));
                var second = detector.Detect(Dist(v));

                var zone = Assert.Single(first.Zones);
                Assert.Equal(BaseTick + 19, zone.PeakTick); // two-level plateau: lower of the equal levels
                Assert.Equal(zone, Assert.Single(second.Zones)); // identical on repeat
            }
        }

        [Fact]
        public void FlatTopPeakPicksPlateauCentre()
        {
            var v = Flat(41, 10);
            v[18] = 60; v[19] = 60; v[20] = 60; v[21] = 60; v[22] = 60;

            var zone = Assert.Single(new HVNDetector(Settings(s => s.SmoothingMethod = SmoothingMethod.None)).Detect(Dist(v)).Zones);

            Assert.Equal(BaseTick + 20, zone.PeakTick);
            Assert.Equal(BaseTick + 18, zone.LowerTick);
            Assert.Equal(BaseTick + 22, zone.UpperTick);
        }

        [Fact]
        public void RejectsInsignificantSingleLevelSpike()
        {
            var v = Flat(41, 10);
            v[20] = 25;

            var result = new HVNDetector(Settings()).Detect(Dist(v));

            var peak = Assert.Single(result.Peaks); // still a local maximum ...
            Assert.Equal(BaseTick + 20, peak.PeakTick);
            Assert.False(peak.Qualified);
            Assert.True(peak.RelativeVolume < 1.5);  // ... but smoothed to 13.75 vs ~10.4 average
            Assert.Empty(result.Zones);
        }

        [Fact]
        public void MinimumProminenceFiltersShoulderPeak()
        {
            var v = Flat(41, 10);
            v[18] = 30; v[19] = 60; v[20] = 100; v[21] = 60; v[22] = 30; v[23] = 25; v[24] = 28;
            var noSmoothing = Settings(s => s.SmoothingMethod = SmoothingMethod.None);

            var result = new HVNDetector(noSmoothing).Detect(Dist(v));

            var shoulder = result.Peaks.Single(p => p.PeakTick == BaseTick + 24);
            Assert.Equal(25.0, shoulder.SurroundingVolume, 9);     // key col on the main-peak side
            Assert.Equal(0.12, shoulder.Prominence, 9);            // (28 - 25) / 25
            Assert.True(shoulder.RelativeVolume >= 1.5);           // passes RV, fails prominence
            Assert.False(shoulder.Qualified);
            var main = Assert.Single(result.QualifiedPeaks);
            Assert.Equal(BaseTick + 20, main.PeakTick);
            Assert.Equal(9.0, main.Prominence, 9);                 // (100 - 10) / 10

            var lenient = new HVNDetector(Settings(s => { s.SmoothingMethod = SmoothingMethod.None; s.MinProminence = 0.1; }))
                .Detect(Dist(v));
            Assert.Contains(lenient.QualifiedPeaks, p => p.PeakTick == BaseTick + 24);
        }

        [Fact]
        public void RelativeVolumeThresholdIsConfigurable()
        {
            Assert.Single(new HVNDetector(Settings(s => s.RelativeVolumeThreshold = 3.0)).Detect(Dist(SinglePeak())).Zones);
            Assert.Empty(new HVNDetector(Settings(s => s.RelativeVolumeThreshold = 3.1)).Detect(Dist(SinglePeak())).Zones);
        }

        [Fact]
        public void MinimumZoneWidthWidensNarrowZones()
        {
            var v = Flat(41, 10);
            v[20] = 200;
            var narrow = Settings(s => { s.SmoothingMethod = SmoothingMethod.None; s.MinZoneWidthTicks = 1; });
            var wide = Settings(s => { s.SmoothingMethod = SmoothingMethod.None; s.MinZoneWidthTicks = 4; });

            var z1 = Assert.Single(new HVNDetector(narrow).Detect(Dist(v)).Zones);
            Assert.Equal(1L, z1.UpperTick - z1.LowerTick + 1);

            var z4 = Assert.Single(new HVNDetector(wide).Detect(Dist(v)).Zones);
            Assert.Equal(4L, z4.UpperTick - z4.LowerTick + 1);
            Assert.Equal(BaseTick + 18, z4.LowerTick); // equal neighbours: widen toward lower price first
            Assert.Equal(BaseTick + 21, z4.UpperTick);
            Assert.Equal(BaseTick + 20, z4.PeakTick);
        }

        [Fact]
        public void PeakAtProfileEdgeIsDetected()
        {
            var v = Flat(30, 10);
            v[0] = 120; v[1] = 60; v[2] = 30;

            var zone = Assert.Single(new HVNDetector(Settings()).Detect(Dist(v)).Zones);
            Assert.Equal(BaseTick, zone.PeakTick);
            Assert.Equal(BaseTick, zone.LowerTick);
        }

        [Fact]
        public void SmoothingKernelsAreNormalizedAtEdges()
        {
            var s = HVNDetector.Smooth(new double[] { 10, 10, 10, 10 }, 3, SmoothingMethod.Triangular);
            Assert.True(s.All(x => System.Math.Abs(x - 10) < 1e-12));

            var box = HVNDetector.Smooth(new double[] { 0, 30, 0 }, 1, SmoothingMethod.Box);
            Assert.Equal(15.0, box[0], 12); // (0 + 30) / 2 at the edge
            Assert.Equal(10.0, box[1], 12);
        }
    }
}
