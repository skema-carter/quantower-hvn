using System;
using System.Linq;
using HVNAbsorptionDetector.Configuration;
using HVNAbsorptionDetector.Detection;
using HVNAbsorptionDetector.Models;
using Xunit;
using static HVNAbsorptionDetector.Tests.TestData;

namespace HVNAbsorptionDetector.Tests
{
    /// <summary>Hysteresis: established zones stay active while their node still meets the (lower) keep thresholds.</summary>
    public class ZoneHysteresisTests
    {
        private static readonly DateTime T0 = Utc(2026, 12, 10, 15, 0);
        private static readonly DetectedZone[] None = Array.Empty<DetectedZone>();

        private static DateTime T(int minute) => T0.AddMinutes(minute);

        private static DetectedZone Z(int lower, int upper, int peak, double rv = 2.0)
            => new DetectedZone
            {
                LowerTick = BaseTick + lower, UpperTick = BaseTick + upper, PeakTick = BaseTick + peak,
                TotalVolume = 100, PeakVolume = 50, RawPeakVolume = 50, RelativeVolume = rv, Prominence = 1, Strength = rv, Rank = 1, PeakCount = 1,
            };

        private static HVNZoneTracker Tracker() => new HVNZoneTracker(Settings(s => { s.ConfirmationBars = 3; s.RetirementBars = 2; }), Es);

        private static HVNZoneTracker Established(out string id)
        {
            var t = Tracker();
            for (int m = 1; m <= 3; m++)
                t.Update(ProfileType.Rolling, new[] { Z(10, 14, 12) }, T(m));
            var z = Assert.Single(t.GetActiveZones());
            Assert.True(z.IsEstablished);
            id = z.Id;
            return t;
        }

        [Fact]
        public void EstablishedZoneIsHeldWhileItsNodeMeetsTheKeepThresholds()
        {
            var t = Established(out var id);
            for (int m = 4; m <= 10; m++)
                t.Update(ProfileType.Rolling, None, T(m), null, new[] { Z(10, 14, 12, rv: 1.3) }); // weaker, but still a node

            var held = Assert.Single(t.GetActiveZones());
            Assert.Equal(id, held.Id);           // same zone, same identity
            Assert.True(held.IsHeld);
            Assert.Equal(1.3, held.RelativeVolume);
            Assert.Equal(7, t.HeldUpdates);

            t.Update(ProfileType.Rolling, new[] { Z(10, 14, 12) }, T(11));
            Assert.False(Assert.Single(t.GetActiveZones()).IsHeld); // fully qualified again

            t.Update(ProfileType.Rolling, None, T(12));
            t.Update(ProfileType.Rolling, None, T(13));                  // node gone entirely: normal retirement
            Assert.Empty(t.GetActiveZones());
            Assert.Equal(T(13), t.GetRetiredZones().Single().RetiredAt);
        }

        [Fact]
        public void WithoutKeepDetectionsTheZoneRetiresAsBefore()
        {
            var t = Established(out _);
            t.Update(ProfileType.Rolling, None, T(4));
            t.Update(ProfileType.Rolling, None, T(5));
            Assert.Empty(t.GetActiveZones());
        }

        [Fact]
        public void KeepDetectionsNeverCreateZones()
        {
            var t = Tracker();
            for (int m = 1; m <= 5; m++)
                t.Update(ProfileType.Rolling, None, T(m), null, new[] { Z(10, 14, 12, rv: 1.3) });
            Assert.Empty(t.Snapshot());
        }

        [Fact]
        public void CandidatesAreNeverHeldAndStillNeedConsecutiveFullDetections()
        {
            var t = Tracker();
            t.Update(ProfileType.Rolling, new[] { Z(10, 14, 12) }, T(1));
            t.Update(ProfileType.Rolling, None, T(2), null, new[] { Z(10, 14, 12, rv: 1.3) }); // a miss for a candidate
            t.Update(ProfileType.Rolling, new[] { Z(10, 14, 12) }, T(3));
            t.Update(ProfileType.Rolling, new[] { Z(10, 14, 12) }, T(4));
            var z = Assert.Single(t.GetActiveZones());
            Assert.False(z.IsEstablished);
            Assert.False(z.IsHeld);
            Assert.Equal(0, t.HeldUpdates);
        }

        [Fact]
        public void KeepDetectionOverlappingAFullDetectionCannotHoldAZone()
        {
            var t = Established(out var id);
            // Full detection next to the zone; at the keep level both nodes merge into one wide zone that overlaps it.
            for (int m = 4; m <= 5; m++)
                t.Update(ProfileType.Rolling, new[] { Z(16, 20, 18) }, T(m), null, new[] { Z(10, 20, 18, rv: 1.3) });

            Assert.False(t.GetActiveZones().Any(z => z.Id == id));  // not held by its neighbour's volume
            Assert.Equal(0, t.HeldUpdates);
        }

        [Fact]
        public void HeldUpdateDuringAnInteractionIsParkedAndAppliedAfterwards()
        {
            var t = Established(out var id);
            t.BeginInteraction(id, T(3));
            t.Update(ProfileType.Rolling, None, T(4), null, new[] { Z(11, 14, 13, rv: 1.3) });
            t.Update(ProfileType.Rolling, None, T(5), null, new[] { Z(11, 14, 13, rv: 1.3) });
            var locked = Assert.Single(t.GetActiveZones());
            Assert.Equal(BaseTick + 10, locked.LowerTick);                // frozen while locked
            Assert.False(locked.IsHeld);

            t.EndInteraction(id, T(5));
            var after = Assert.Single(t.GetActiveZones());
            Assert.Equal(BaseTick + 11, after.LowerTick);
            Assert.True(after.IsHeld);
        }

        [Fact]
        public void KeepThresholdsAreClampedToTheCreateThresholds()
        {
            var s = new HVNSettings { RelativeVolumeThreshold = 1.5, MinProminence = 0.3, KeepRelativeVolumeThreshold = 2.0, KeepMinProminence = 0.9 }.Normalized();
            Assert.Equal(1.5, s.KeepRelativeVolumeThreshold);
            Assert.Equal(0.3, s.KeepMinProminence);
            Assert.False(s.HysteresisEnabled);
            Assert.True(new HVNSettings().Normalized().HysteresisEnabled);

            var off = new HVNPipeline(Settings(x => { x.KeepRelativeVolumeThreshold = x.RelativeVolumeThreshold; x.KeepMinProminence = x.MinProminence; }),
                Es, Configuration.SessionTemplates.CmeGlobexEquityIndex());
            Assert.Null(off.KeepDetector);
            Assert.NotNull(new HVNPipeline(Settings(), Es, Configuration.SessionTemplates.CmeGlobexEquityIndex()).KeepDetector);
        }
    }
}
