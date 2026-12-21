using System;
using System.Collections.Generic;
using System.Linq;
using HVNAbsorptionDetector.Configuration;
using HVNAbsorptionDetector.Data;
using HVNAbsorptionDetector.Detection;
using HVNAbsorptionDetector.Models;
using Xunit;
using static HVNAbsorptionDetector.Tests.TestData;

namespace HVNAbsorptionDetector.Tests
{
    /// <summary>
    /// Thin-band zone width: edges at the node's peak ± a fixed number of ticks, while the node's own extent in the profile
    /// still decides how a zone is tracked from bar to bar. Plus the per-instrument (ES / NQ) zone presets.
    /// </summary>
    public class ZoneBandTests
    {
        private static readonly DateTime Start = Utc(2026, 12, 9, 21, 0);

        private static HVNPipeline Run(ZoneWidthMode mode, int halfWidth, IReadOnlyList<ProfileBarData> bars)
        {
            var pipeline = new HVNPipeline(Settings(s =>
            {
                s.RollingLookbackBars = 60;
                s.ZoneWidthMode = mode;
                s.BandHalfWidthTicks = halfWidth;
            }), Es, SessionTemplates.CmeGlobexEquityIndex());
            foreach (var b in bars)
                pipeline.ProcessCompletedBar(b);
            return pipeline;
        }

        [Fact]
        public void BandZonesArePeakPlusMinusTheHalfWidthAndKeepTheNodeExtent()
        {
            var pipeline = Run(ZoneWidthMode.FixedBand, 2, ClusteredBars(Start, 260));
            var zones = pipeline.Tracker.Snapshot();
            Assert.NotEmpty(zones);
            foreach (var z in zones)
            {
                Assert.Equal(z.PeakTick - 2, z.LowerTick);
                Assert.Equal(z.PeakTick + 2, z.UpperTick);
                Assert.Equal(5L, z.WidthTicks);
                Assert.Equal(Es.ToPrice(z.LowerTick), z.LowerPrice);
                Assert.Equal(Es.ToPrice(z.UpperTick), z.UpperPrice);
                Assert.True(z.NodeLowerTick <= z.PeakTick && z.PeakTick <= z.NodeUpperTick, z.Id + " peak inside its node");
            }

            // The nodes here are wider than 5 ticks, so the band really is narrower than the node somewhere.
            Assert.Contains(zones, z => z.NodeUpperTick - z.NodeLowerTick + 1 > z.WidthTicks);
        }

        [Fact]
        public void TheBandDoesNotChangeWhichZonesExistOrHowTheyAreTracked()
        {
            var bars = ClusteredBars(Start, 260);
            var band = Run(ZoneWidthMode.FixedBand, 1, bars).Tracker.Snapshot();
            var shape = Run(ZoneWidthMode.ProfileShape, 1, bars).Tracker.Snapshot();

            // Same ids, same node extents and peaks, same lifecycle: only the drawn/measured edges differ.
            string Key(HVNZone z) => string.Join("|", z.Id, z.NodeLowerTick, z.NodeUpperTick, z.PeakTick, z.CreatedAt.Ticks,
                z.EstablishedAt?.Ticks, z.RetiredAt?.Ticks, z.IsHeld);
            Assert.Equal(shape.Select(Key).ToArray(), band.Select(Key).ToArray());

            // Profile-shape zones are their node.
            foreach (var z in shape)
            {
                Assert.Equal(z.NodeLowerTick, z.LowerTick);
                Assert.Equal(z.NodeUpperTick, z.UpperTick);
            }
        }

        [Fact]
        public void APeakMovingAcrossAWideNodeKeepsTheSameZone()
        {
            // Node 4999.75..5002.25 (11 ticks); the peak moves from 5000.25 to 5001.75, so the ±1-tick bands no longer
            // overlap. The zone is matched on its node, so it keeps its id, establishment and lifecycle.
            var tracker = new HVNZoneTracker(Settings(s => s.ConfirmationBars = 2), Es);
            DetectedZone Node(long peak) => new DetectedZone
            {
                LowerTick = BaseTick - 1, UpperTick = BaseTick + 9, PeakTick = peak,
                BandLowerTick = peak - 1, BandUpperTick = peak + 1, BandVolume = 300,
                TotalVolume = 900, PeakVolume = 120, RawPeakVolume = 120, RelativeVolume = 2, Prominence = 1, Strength = 2, Rank = 1, PeakCount = 1,
            };

            var t0 = Start;
            tracker.Update(ProfileType.Rolling, new[] { Node(BaseTick + 1) }, t0);
            tracker.Update(ProfileType.Rolling, new[] { Node(BaseTick + 1) }, t0.AddMinutes(1));
            var before = Assert.Single(tracker.GetActiveZones());
            Assert.True(before.IsEstablished);

            tracker.Update(ProfileType.Rolling, new[] { Node(BaseTick + 7) }, t0.AddMinutes(2));
            var after = Assert.Single(tracker.GetActiveZones());
            Assert.Equal(before.Id, after.Id);
            Assert.True(after.IsEstablished);
            Assert.Equal(before.EstablishedAt, after.EstablishedAt);
            Assert.Equal((BaseTick + 6, BaseTick + 8), (after.LowerTick, after.UpperTick));
            Assert.Equal((BaseTick - 1, BaseTick + 9), (after.NodeLowerTick, after.NodeUpperTick));
            Assert.Equal(300.0, after.TotalVolume);
        }

        [Fact]
        public void BandVolumeAndBuySellShareComeFromTheBandOnly()
        {
            // A flat background from 4990 to 5010 (10 per tick, all buying) with a node around 5000.00 where sellers dominate.
            var bars = new List<ProfileBarData>();
            for (int k = 0; k < 12; k++)
            {
                var levels = new List<(double, double, double)>();
                for (double p = 4990.00; p <= 5010.00; p += EsTickSize)
                {
                    double off = Math.Abs(p - 5000.00) / EsTickSize;
                    levels.Add(off <= 4 ? (p, 10.0, 30.0 + (4 - off) * 10) : (p, 10.0, 0.0));
                }

                bars.Add(BarBuySell(Start.AddMinutes(k), levels.ToArray()));
            }

            var pipeline = Run(ZoneWidthMode.FixedBand, 2, bars);
            var z = Assert.Single(pipeline.Tracker.GetActiveZones(ProfileType.Rolling));
            Assert.Equal(Es.ToTick(5000.00), z.PeakTick);
            Assert.Equal(Es.ToTick(4999.50), z.LowerTick);
            Assert.Equal(Es.ToTick(5000.50), z.UpperTick);

            double total = 0, buy = 0, sell = 0;
            for (long t = z.LowerTick; t <= z.UpperTick; t++)
            {
                Assert.True(pipeline.Rolling!.Profile.TryGetLevel(t, out var level));
                total += level.Total;
                buy += level.Buy;
                sell += level.Sell;
            }

            Assert.Equal(total, z.TotalVolume);
            Assert.Equal(buy, z.BuyVolume);
            Assert.Equal(sell, z.SellVolume);
            Assert.True(z.SellVolume > z.BuyVolume);

            // Per bar over the 5-tick band: buy 10 a tick; sell 70 at the peak, 60 and 50 on each side.
            Assert.Equal(12 * 50.0, z.BuyVolume);
            Assert.Equal(12 * (70.0 + 2 * 60.0 + 2 * 50.0), z.SellVolume);
        }

        [Fact]
        public void HeldZonesKeepTheBandToo()
        {
            var pipeline = Run(ZoneWidthMode.FixedBand, 3, ClusteredBars(Start, 260));
            Assert.True(pipeline.Tracker.HeldUpdates > 0, "the synthetic stream exercises hysteresis");
            foreach (var z in pipeline.Tracker.Snapshot())
                Assert.Equal(7L, z.WidthTicks);
        }

        [Fact]
        public void InstrumentPresets()
        {
            var custom = Settings(s =>
            {
                s.SmoothingRadiusTicks = 9;
                s.LocalWindowTicks = 33;
                s.MergeDistanceTicks = 7;
                s.BandHalfWidthTicks = 5;
            });

            foreach (var root in new[] { "NQ", "mnq", " NQ " })
            {
                var nq = custom.WithInstrumentPreset(root);
                Assert.Equal((5, 80, 4, 3), (nq.SmoothingRadiusTicks, nq.LocalWindowTicks, nq.MergeDistanceTicks, nq.BandHalfWidthTicks));
                Assert.True(HVNSettings.HasInstrumentPreset(root));
            }

            foreach (var root in new[] { "ES", "MES" })
            {
                var es = custom.WithInstrumentPreset(root);
                Assert.Equal((3, 20, 2, 2), (es.SmoothingRadiusTicks, es.LocalWindowTicks, es.MergeDistanceTicks, es.BandHalfWidthTicks));
            }

            foreach (var root in new[] { "GC", "", null })
            {
                var other = custom.WithInstrumentPreset(root);
                Assert.Equal((9, 33, 7, 5), (other.SmoothingRadiusTicks, other.LocalWindowTicks, other.MergeDistanceTicks, other.BandHalfWidthTicks));
                Assert.False(HVNSettings.HasInstrumentPreset(root));
            }

            // Presets never touch the width mode or the thresholds, and return a copy.
            var preset = custom.WithInstrumentPreset("NQ");
            Assert.Equal(custom.ZoneWidthMode, preset.ZoneWidthMode);
            Assert.Equal(custom.RelativeVolumeThreshold, preset.RelativeVolumeThreshold);
            Assert.Equal(9, custom.SmoothingRadiusTicks);

            Assert.Equal(0, Settings(s => s.BandHalfWidthTicks = -4).Normalized().BandHalfWidthTicks);
            Assert.Equal(ZoneWidthMode.ProfileShape, Settings(s => s.ZoneWidthMode = (ZoneWidthMode)42).Normalized().ZoneWidthMode);
            Assert.Equal(ZoneWidthMode.ProfileShape, new HVNSettings().ZoneWidthMode);
        }
    }
}
