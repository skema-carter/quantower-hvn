using System;
using System.Linq;
using HVNAbsorptionDetector.Data;
using HVNAbsorptionDetector.Detection;
using HVNAbsorptionDetector.Models;
using HVNAbsorptionDetector.Visualization;
using Xunit;
using static HVNAbsorptionDetector.Tests.TestData;

namespace HVNAbsorptionDetector.Tests
{
    /// <summary>Zones drawn from where their volume began (<see cref="HVNZone.VolumeStartUtc"/>), not only from establishment.</summary>
    public class ZoneVolumeStartTests
    {
        private static readonly DateTime T0 = Utc(2026, 12, 10, 15, 0);

        [Fact]
        public void ProfileKnowsTheFirstBarThatTradedInARange()
        {
            var engine = new RollingProfileEngine(EsTickSize, 100);
            engine.AddCompletedBar(Bar(T0, (5000.00, 10)));
            engine.AddCompletedBar(Bar(T0.AddMinutes(1), (5001.00, 10)));
            engine.AddCompletedBar(Bar(T0.AddMinutes(2), (5000.00, 10), (5001.00, 5)));
            var p = engine.Profile;

            Assert.Equal(T0, p.FirstTradedUtc(Es.ToTick(5000.00), Es.ToTick(5000.00)));
            Assert.Equal(T0.AddMinutes(1), p.FirstTradedUtc(Es.ToTick(5000.50), Es.ToTick(5001.00)));
            Assert.Equal(T0, p.FirstTradedUtc(Es.ToTick(4999.00), Es.ToTick(5002.00)));
            Assert.Null(p.FirstTradedUtc(Es.ToTick(5010.00), Es.ToTick(5011.00)));
        }

        [Fact]
        public void RollingExpiryMovesTheFirstTradedTimeForward()
        {
            var engine = new RollingProfileEngine(EsTickSize, 2);
            engine.AddCompletedBar(Bar(T0, (5000.00, 10)));
            engine.AddCompletedBar(Bar(T0.AddMinutes(1), (5001.00, 10)));
            engine.AddCompletedBar(Bar(T0.AddMinutes(2), (5000.00, 10))); // T0 expires
            var p = engine.Profile;
            Assert.Equal(T0.AddMinutes(2), p.FirstTradedUtc(Es.ToTick(5000.00), Es.ToTick(5000.00)));
            Assert.Equal(T0.AddMinutes(1), p.FirstTradedUtc(Es.ToTick(5001.00), Es.ToTick(5001.00)));

            engine.AddCompletedBar(Bar(T0.AddMinutes(3), (5002.00, 10))); // T0+1 expires: 5001 no longer traded
            Assert.Null(p.FirstTradedUtc(Es.ToTick(5001.00), Es.ToTick(5001.00)));
        }

        [Fact]
        public void TrackerKeepsTheVolumeStartFromCreation()
        {
            var tracker = new HVNZoneTracker(Settings(s => { s.ConfirmationBars = 2; }), Es);
            DetectedZone Z(DateTime? volumeStart) => new DetectedZone
            {
                LowerTick = BaseTick, UpperTick = BaseTick + 4, PeakTick = BaseTick + 2,
                TotalVolume = 100, PeakVolume = 50, RawPeakVolume = 50, RelativeVolume = 2, Prominence = 1, Strength = 2, Rank = 1, PeakCount = 1,
                VolumeStartUtc = volumeStart,
            };

            tracker.Update(ProfileType.Rolling, new[] { Z(T0.AddMinutes(-30)) }, T0);
            tracker.Update(ProfileType.Rolling, new[] { Z(T0.AddMinutes(-10)) }, T0.AddMinutes(1)); // later detections never move it
            var zone = Assert.Single(tracker.GetActiveZones());
            Assert.Equal(T0.AddMinutes(-30), zone.VolumeStartUtc);
            Assert.Equal(T0.AddMinutes(1), zone.EstablishedAt);
            Assert.Equal(T0.AddMinutes(-30), ZoneDisplaySelector.DrawStart(zone));
            Assert.Equal(T0.AddMinutes(1), ZoneDisplaySelector.DisplayStart(zone));

            var future = new HVNZoneTracker(Settings(), Es);
            future.Update(ProfileType.Rolling, new[] { Z(T0.AddMinutes(5)) }, T0); // a volume start after creation is rejected
            Assert.Null(Assert.Single(future.GetActiveZones()).VolumeStartUtc);
        }

        [Fact]
        public void DrawStartIsNeverAfterTheUsableStart()
        {
            var established = new HVNZone { CreatedAt = T0, EstablishedAt = T0.AddMinutes(2), IsEstablished = true, IsActive = true };
            Assert.Equal(T0.AddMinutes(2), ZoneDisplaySelector.DrawStart(established));                     // no volume start
            Assert.Equal(T0.AddMinutes(-5), ZoneDisplaySelector.DrawStart(established with { VolumeStartUtc = T0.AddMinutes(-5) }));
            Assert.Equal(T0.AddMinutes(2), ZoneDisplaySelector.DrawStart(established with { VolumeStartUtc = T0.AddMinutes(9) }));
        }

        [Fact]
        public void ZoneIsSelectedWhenOnlyItsFormingPartIsVisible()
        {
            var z = new HVNZone
            {
                Id = "R-00001", CreatedAt = T0, EstablishedAt = T0.AddMinutes(10), IsEstablished = true, IsActive = true,
                VolumeStartUtc = T0.AddMinutes(-20), Strength = 1,
            };
            Assert.Single(ZoneDisplaySelector.Select(new[] { z }, 10, false, true, T0.AddMinutes(-30), T0.AddMinutes(-15)));
            Assert.Empty(ZoneDisplaySelector.Select(new[] { z }, 10, false, true, T0.AddMinutes(-40), T0.AddMinutes(-25)));
        }

        [Fact]
        public void PipelineZonesStartWhereTheirVolumeBeganAndNeverInTheFuture()
        {
            var start = Utc(2026, 12, 9, 21, 0);
            var bars = ClusteredBars(start, 260);
            var pipeline = new HVNPipeline(Settings(s => s.RollingLookbackBars = 60), Es, Configuration.SessionTemplates.CmeGlobexEquityIndex());
            foreach (var b in bars)
                pipeline.ProcessCompletedBar(b);

            var zones = pipeline.Tracker.Snapshot();
            Assert.NotEmpty(zones);
            foreach (var z in zones)
            {
                Assert.True(z.VolumeStartUtc.HasValue, z.Id + " has a volume start");
                Assert.True(z.VolumeStartUtc!.Value <= z.CreatedAt, z.Id + " volume start not after creation");
                Assert.True(z.VolumeStartUtc.Value >= start, z.Id + " volume start within the data");
                Assert.True(ZoneDisplaySelector.DrawStart(z) <= ZoneDisplaySelector.DisplayStart(z));
            }

            Assert.Contains(zones, z => z.VolumeStartUtc < (z.EstablishedAt ?? z.CreatedAt)); // zones really extend left
        }
    }
}
