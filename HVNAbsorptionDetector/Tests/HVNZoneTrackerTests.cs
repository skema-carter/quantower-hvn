using System;
using System.Linq;
using HVNAbsorptionDetector.Detection;
using HVNAbsorptionDetector.Models;
using Xunit;
using static HVNAbsorptionDetector.Tests.TestData;

namespace HVNAbsorptionDetector.Tests
{
    public class HVNZoneTrackerTests
    {
        private static readonly DateTime T0 = Utc(2026, 12, 10, 15, 0);

        private static DateTime T(int minute) => T0.AddMinutes(minute);

        private static DetectedZone Z(int lower, int upper, int peak, double strength = 2.0, int rank = 1)
            => new DetectedZone
            {
                LowerTick = BaseTick + lower,
                UpperTick = BaseTick + upper,
                PeakTick = BaseTick + peak,
                TotalVolume = 100,
                PeakVolume = 50,
                RawPeakVolume = 50,
                RelativeVolume = strength,
                Prominence = 1,
                Strength = strength,
                Rank = rank,
                PeakCount = 1,
            };

        private static HVNZoneTracker Tracker(int confirm = 3, int retire = 2)
            => new HVNZoneTracker(Settings(s => { s.ConfirmationBars = confirm; s.RetirementBars = retire; }), Es);

        private static HVNZone Only(HVNZoneTracker t) => Assert.Single(t.GetActiveZones(ProfileType.Rolling));

        [Fact]
        public void ZoneIsEstablishedOnlyAfterConsecutiveConfirmations()
        {
            var t = Tracker();
            t.Update(ProfileType.Rolling, new[] { Z(10, 14, 12) }, T(1));
            t.Update(ProfileType.Rolling, new[] { Z(10, 14, 12) }, T(2));
            Assert.False(Only(t).IsEstablished);
            Assert.Null(Only(t).EstablishedAt);

            t.Update(ProfileType.Rolling, new[] { Z(10, 14, 12) }, T(3));
            var z = Only(t);
            Assert.True(z.IsEstablished);
            Assert.Equal(T(3), z.EstablishedAt);  // the confirming bar, never earlier
            Assert.Equal(T(1), z.CreatedAt);
            Assert.Equal(T(3), z.LastUpdatedAt);
            Assert.Equal("R-00001", z.Id);
            Assert.Equal(ProfileType.Rolling, z.ProfileSource);
            Assert.Equal(5000.00 + 10 * EsTickSize, z.LowerPrice);
            Assert.Equal(5000.00 + 14 * EsTickSize, z.UpperPrice);
            Assert.Equal(5000.00 + 12 * EsTickSize, z.PeakPrice);
        }

        [Fact]
        public void ConfirmationRequiresConsecutiveDetections()
        {
            var t = Tracker(confirm: 3, retire: 3);
            t.Update(ProfileType.Rolling, new[] { Z(10, 14, 12) }, T(1));
            t.Update(ProfileType.Rolling, Array.Empty<DetectedZone>(), T(2)); // gap resets the count
            t.Update(ProfileType.Rolling, new[] { Z(10, 14, 12) }, T(3));
            t.Update(ProfileType.Rolling, new[] { Z(10, 14, 12) }, T(4));
            Assert.False(Only(t).IsEstablished);

            t.Update(ProfileType.Rolling, new[] { Z(10, 14, 12) }, T(5));
            Assert.Equal(T(5), Only(t).EstablishedAt);
        }

        [Fact]
        public void KeepsStableIdWhenBoundariesShift()
        {
            var t = Tracker(confirm: 1);
            t.Update(ProfileType.Rolling, new[] { Z(10, 14, 12) }, T(1));
            var before = Only(t);
            t.Update(ProfileType.Rolling, new[] { Z(11, 16, 13) }, T(2));
            var after = Only(t);

            Assert.Equal(before.Id, after.Id);
            Assert.Equal(BaseTick + 11, after.LowerTick);
            Assert.Equal(BaseTick + 16, after.UpperTick);
            Assert.Equal(before.Version + 1, after.Version);
            Assert.Equal(BaseTick + 10, before.LowerTick); // earlier snapshot object is untouched
        }

        [Fact]
        public void SeparateSourcesGetIndependentIds()
        {
            var t = Tracker(confirm: 1);
            t.Update(ProfileType.Session, new[] { Z(10, 14, 12) }, T(1), "2026-12-10");
            t.Update(ProfileType.Rolling, new[] { Z(10, 14, 12) }, T(1));

            var s = Assert.Single(t.GetActiveZones(ProfileType.Session));
            var r = Assert.Single(t.GetActiveZones(ProfileType.Rolling));
            Assert.Equal("S-00001", s.Id);
            Assert.Equal("2026-12-10", s.SessionId);
            Assert.Equal("R-00001", r.Id);
            Assert.Null(r.SessionId);
        }

        [Fact]
        public void RetiresEstablishedZoneAfterConsecutiveMisses()
        {
            var t = Tracker(confirm: 1, retire: 2);
            t.Update(ProfileType.Rolling, new[] { Z(10, 14, 12) }, T(1));
            t.Update(ProfileType.Rolling, Array.Empty<DetectedZone>(), T(2));
            Assert.Single(t.GetActiveZones());

            t.Update(ProfileType.Rolling, Array.Empty<DetectedZone>(), T(3));
            Assert.Empty(t.GetActiveZones());
            var z = Assert.Single(t.GetRetiredZones());
            Assert.False(z.IsActive);
            Assert.True(z.IsEstablished);
            Assert.Equal(T(3), z.RetiredAt);
            Assert.False(z.IsEstablishedAsOf(T(3)));
            Assert.True(z.IsEstablishedAsOf(T(2)));
        }

        [Fact]
        public void DiscardsCandidatesThatNeverEstablish()
        {
            var t = Tracker(confirm: 3, retire: 1);
            t.Update(ProfileType.Rolling, new[] { Z(10, 14, 12) }, T(1));
            t.Update(ProfileType.Rolling, Array.Empty<DetectedZone>(), T(2));

            Assert.Empty(t.GetActiveZones());
            Assert.Empty(t.GetRetiredZones());
        }

        [Fact]
        public void InteractionRequiresZoneEstablishedBeforeInteractionTime()
        {
            var t = Tracker(confirm: 2);
            t.Update(ProfileType.Rolling, new[] { Z(10, 14, 12) }, T(1));
            string id = Only(t).Id;

            Assert.Throws<InvalidOperationException>(() => t.BeginInteraction(id, T(1))); // candidate only

            t.Update(ProfileType.Rolling, new[] { Z(10, 14, 12) }, T(2)); // established at T(2)
            Assert.Throws<InvalidOperationException>(() => t.BeginInteraction(id, T(1).AddSeconds(59))); // before establishment
            var interaction = t.BeginInteraction(id, T(2));
            Assert.True(interaction.ZoneSnapshot.IsLocked);
            Assert.Throws<InvalidOperationException>(() => t.BeginInteraction(id, T(3))); // already locked
        }

        [Fact]
        public void LockedZoneBoundariesAreFrozenDuringInteraction()
        {
            var t = Tracker(confirm: 1);
            t.Update(ProfileType.Rolling, new[] { Z(10, 14, 12) }, T(1));
            string id = Only(t).Id;
            var interaction = t.BeginInteraction(id, T(1));

            t.Update(ProfileType.Rolling, new[] { Z(12, 18, 15) }, T(2)); // profile moved
            var during = Only(t);
            Assert.Equal(BaseTick + 10, during.LowerTick);
            Assert.Equal(BaseTick + 14, during.UpperTick);
            Assert.Equal(BaseTick + 12, during.PeakTick);
            Assert.Equal(T(1), during.LastUpdatedAt);
            Assert.Equal(BaseTick + 10, interaction.ZoneSnapshot.LowerTick);
            Assert.Equal(BaseTick + 14, interaction.ZoneSnapshot.UpperTick);

            t.EndInteraction(id, T(3));
            var after = Only(t);
            Assert.False(after.IsLocked);
            Assert.Equal(BaseTick + 12, after.LowerTick);   // parked update applied after the interaction
            Assert.Equal(BaseTick + 18, after.UpperTick);
            Assert.Equal(T(2), after.LastUpdatedAt);
            Assert.Equal(BaseTick + 10, interaction.ZoneSnapshot.LowerTick); // snapshot still preserved
        }

        [Fact]
        public void LockedZoneIsNotRetiredUntilInteractionEnds()
        {
            var t = Tracker(confirm: 1, retire: 1);
            t.Update(ProfileType.Session, new[] { Z(10, 14, 12) }, T(1), "A");
            string id = Assert.Single(t.GetActiveZones()).Id;
            t.BeginInteraction(id, T(1));

            t.RetireAll(ProfileType.Session, T(2));              // session boundary
            t.Update(ProfileType.Session, new[] { Z(10, 14, 12) }, T(3), "B"); // new session, same prices
            var active = t.GetActiveZones(ProfileType.Session);
            Assert.Equal(2, active.Count);                       // locked old zone + new zone
            Assert.Contains(active, z => z.Id == id && z.IsLocked);
            Assert.Contains(active, z => z.Id != id && z.SessionId == "B");

            t.EndInteraction(id, T(4));
            var retired = Assert.Single(t.GetRetiredZones());
            Assert.Equal(id, retired.Id);
            Assert.Equal(T(4), retired.RetiredAt);
        }

        [Fact]
        public void RejectsOutOfOrderUpdates()
        {
            var t = Tracker();
            t.Update(ProfileType.Rolling, new[] { Z(10, 14, 12) }, T(5));
            Assert.Throws<InvalidOperationException>(() => t.Update(ProfileType.Rolling, new[] { Z(10, 14, 12) }, T(4)));
            t.Update(ProfileType.Session, new[] { Z(10, 14, 12) }, T(1), "A"); // sources are independent
        }
    }

    public class LookAheadProtectionTests
    {
        private static readonly DateTime Start = Utc(2026, 12, 9, 21, 0); // 16:00 ET, crosses the 17:00 ET boundary

        private static HVNPipeline NewPipeline()
            => new HVNPipeline(Settings(s => s.RollingLookbackBars = 60), Es,
                Configuration.SessionTemplates.CmeGlobexEquityIndex());

        [Fact]
        public void ZonesAtEachBarDependOnlyOnBarsUpToThatBar()
        {
            var bars = ClusteredBars(Start, 260);
            var full = NewPipeline();
            var snapshots = new HVNZone[bars.Count][];
            for (int k = 0; k < bars.Count; k++)
            {
                Assert.True(full.ProcessCompletedBar(bars[k]));
                snapshots[k] = full.Tracker.Snapshot().ToArray();
            }

            Assert.Contains(snapshots[bars.Count - 1], z => z.IsEstablished);
            Assert.Contains(snapshots[bars.Count - 1], z => z.ProfileSource == ProfileType.Session);
            Assert.Contains(snapshots[bars.Count - 1], z => z.ProfileSource == ProfileType.Rolling);

            foreach (int k in new[] { 0, 10, 59, 60, 61, 119, 120, 180, 259 })
            {
                var prefix = NewPipeline();
                for (int i = 0; i <= k; i++)
                    prefix.ProcessCompletedBar(bars[i]);

                Assert.True(prefix.Tracker.Snapshot().SequenceEqual(snapshots[k]),
                    $"Zone state after bar {k} differs between prefix replay and full replay (look-ahead).");
            }
        }

        [Fact]
        public void NoZoneCarriesATimestampLaterThanTheBarItWasComputedFrom()
        {
            var bars = ClusteredBars(Start, 260);
            var p = NewPipeline();
            foreach (var bar in bars)
            {
                p.ProcessCompletedBar(bar);
                foreach (var z in p.Tracker.Snapshot())
                {
                    Assert.True(z.CreatedAt <= bar.CloseTimeUtc);
                    Assert.True(z.LastUpdatedAt <= bar.CloseTimeUtc);
                    Assert.True(!z.EstablishedAt.HasValue || (z.EstablishedAt >= z.CreatedAt && z.EstablishedAt <= bar.CloseTimeUtc));
                    Assert.True(!z.RetiredAt.HasValue || z.RetiredAt <= bar.CloseTimeUtc);
                    Assert.True(z.LowerTick <= z.PeakTick && z.PeakTick <= z.UpperTick);
                }
            }
        }

        [Fact]
        public void SessionZonesRetireAtSessionBoundary()
        {
            var bars = ClusteredBars(Start, 260);
            var p = NewPipeline();
            foreach (var bar in bars)
                p.ProcessCompletedBar(bar);

            // Bars 21:00Z-21:59Z belong to session 2026-12-09; 22:00Z-22:59Z is the break; 23:00Z+ is 2026-12-10.
            var boundary = Utc(2026, 12, 9, 23, 0);
            Assert.All(p.Tracker.GetActiveZones(ProfileType.Session), z => Assert.Equal("2026-12-10", z.SessionId));
            var previous = p.Tracker.GetRetiredZones(ProfileType.Session).Where(z => z.SessionId == "2026-12-09").ToArray();
            Assert.NotEmpty(previous);
            Assert.All(previous, z => Assert.True(z.RetiredAt <= boundary));
            Assert.Contains(previous, z => z.RetiredAt == boundary);
        }

        [Fact]
        public void PipelineRejectsRepeatedOrOlderBars()
        {
            var bars = ClusteredBars(Start, 5);
            var p = NewPipeline();
            Assert.True(p.ProcessCompletedBar(bars[1]));
            Assert.False(p.ProcessCompletedBar(bars[0]));
            Assert.False(p.ProcessCompletedBar(bars[1]));
            Assert.Equal(1, p.ProcessedBars);
        }
    }
}
