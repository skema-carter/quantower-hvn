using System;
using System.Collections.Generic;
using System.Linq;
using HVNAbsorptionDetector.Absorption;
using HVNAbsorptionDetector.Configuration;
using HVNAbsorptionDetector.Data;
using Xunit;
using static HVNAbsorptionDetector.Tests.AbsorptionTestData;
using static HVNAbsorptionDetector.Tests.TestData;

namespace HVNAbsorptionDetector.Tests
{
    /// <summary>
    /// Rejection signal: a revisit that meets aggressive volume and leaves on the side it came from, before any absorption
    /// candidate. Zone = ticks 0..4, exit distance 2, test thresholds: ≥ 20 contracts, ≥ 15 aggressive into the zone,
    /// ≤ 10 s in the zone. The absorption candidate needs ≥ 5 s and ≥ 60 contracts, so these short touches never make one.
    /// </summary>
    public class AbsorptionRejectionTests
    {
        private static AbsorptionDetectorSettings RejectionSettings(Func<AbsorptionDetectorSettings, AbsorptionDetectorSettings>? change = null)
        {
            var s = TestSettings() with
            {
                RejectionEnabled = true,
                RejectionMaxTimeInZone = TimeSpan.FromSeconds(10),
                RejectionMinVolume = 20,
                RejectionMinAggressiveVolume = 15,
            };
            return change != null ? change(s) : s;
        }

        private static AbsorptionHarness Run(IEnumerable<Step> steps, AbsorptionDetectorSettings? settings = null)
        {
            var h = new AbsorptionHarness(settings ?? RejectionSettings());
            h.Feed(steps);
            return h;
        }

        /// <summary>Quiet approach from below, 4 x 5 buys at ticks 1, 2, 3, 1 (t = 61..62.5 s), then a sell 3 ticks below the zone at 63 s.</summary>
        private static List<Step> BearishRejection(AggressorSide side = AggressorSide.Buy, int trades = 4)
            => WarmUp(-5).Concat(Burst(61, trades, side, 5, 1, 2, 3)).Concat(new[] { new Step(63, -3, 1, AggressorSide.Sell) }).ToList();

        private static double Price(long offset) => Es.ToPrice(BaseTick + offset);

        [Fact]
        public void BuyersPushedBackOutBelowGiveABearishRejection()
        {
            var h = Run(BearishRejection());

            var r = Assert.Single(h.Of<RejectionSignal>());
            Assert.Equal(AbsorptionSignalDirection.Bearish, r.Direction);
            Assert.Equal(ApproachDirection.FromBelow, r.Approach);
            Assert.Equal("ABS-R-000001", r.SignalId);
            Assert.Equal(At(63), r.TimestampUtc);                   // decided on the exiting trade
            Assert.Equal(At(61), r.EntryTimeUtc);
            Assert.Equal(TimeSpan.FromSeconds(2), r.TimeInZone);
            Assert.Equal(Price(1), r.EntryPrice);
            Assert.Equal(Price(-3), r.ExitPrice);
            Assert.Equal(Price(3), r.ExtremePrice);
            Assert.Equal(3, r.PenetrationTicks);
            Assert.Equal(20, r.TotalVolume);                        // the exiting trade is not part of the touch
            Assert.Equal(20, r.BuyVolume);
            Assert.Equal(20, r.AggressiveVolumeIntoZone);
            Assert.Equal((BaseTick, BaseTick + 4), (r.ZoneLowerTick, r.ZoneUpperTick));
            Assert.Contains("Bearish rejection", r.Reason);

            var ended = Assert.Single(h.Of<InteractionEndedEvent>());
            Assert.Equal(r.SignalId, ended.RejectionSignalId);
            Assert.Equal(RejectionCheck.Passed, ended.RejectionCheck);
            Assert.True(h.Events.IndexOf(r) < h.Events.IndexOf(ended));
            Assert.Empty(h.Of<AbsorptionCandidate>());
            Assert.Equal(1, h.Engine.Statistics.BearishRejections);
            Assert.Equal(0, h.Engine.Statistics.BullishRejections);
        }

        [Fact]
        public void SellersPushedBackOutAboveGiveABullishRejection()
        {
            var steps = WarmUp(9).Concat(Burst(61, 4, AggressorSide.Sell, 5, 3, 2, 1))
                .Concat(new[] { new Step(63, ZoneUpper + 3, 1, AggressorSide.Buy) });
            var h = Run(steps);

            var r = Assert.Single(h.Of<RejectionSignal>());
            Assert.Equal(AbsorptionSignalDirection.Bullish, r.Direction);
            Assert.Equal(ApproachDirection.FromAbove, r.Approach);
            Assert.Equal(Price(1), r.ExtremePrice);
            Assert.Equal(3, r.PenetrationTicks);                    // from the upper edge (4) down to 1
            Assert.Equal(20, r.AggressiveVolumeIntoZone);
            Assert.Equal(1, h.Engine.Statistics.BullishRejections);
        }

        [Fact]
        public void GoingThroughTheZoneIsNotARejection()
        {
            var steps = WarmUp(-5).Concat(Burst(61, 4, AggressorSide.Buy, 5, 1, 2, 3)).Concat(new[] { new Step(63, ZoneUpper + 3, 1, AggressorSide.Buy) });
            var h = Run(steps);
            Assert.Empty(h.Of<RejectionSignal>());
            var ended = Assert.Single(h.Of<InteractionEndedEvent>());
            Assert.Equal(false, ended.ExitedTowardApproach);
            Assert.Null(ended.RejectionCheck);
            Assert.Null(ended.RejectionSignalId);
        }

        [Fact]
        public void TooLongInTheZoneIsNotARejection()
        {
            // 30 x 1 contract over 14.5 s (too little for absorption), then back out below at 76 s.
            var steps = WarmUp(-5).Concat(Burst(61, 30, AggressorSide.Buy, 1, 1, 2, 3)).Concat(new[] { new Step(76, -3, 1, AggressorSide.Sell) });
            var h = Run(steps);
            Assert.Empty(h.Of<RejectionSignal>());
            Assert.Equal(RejectionCheck.TooLongInZone, Assert.Single(h.Of<InteractionEndedEvent>()).RejectionCheck);
        }

        [Fact]
        public void TooLittleVolumeIsNotARejection()
        {
            var h = Run(BearishRejection(trades: 3));               // 15 < 20
            Assert.Empty(h.Of<RejectionSignal>());
            Assert.Equal(RejectionCheck.InsufficientVolume, Assert.Single(h.Of<InteractionEndedEvent>()).RejectionCheck);
        }

        [Fact]
        public void NoAggressionIntoTheZoneIsNotARejection()
        {
            var h = Run(BearishRejection(AggressorSide.Sell));      // from below, but only sellers traded in the zone
            Assert.Empty(h.Of<RejectionSignal>());
            Assert.Equal(RejectionCheck.InsufficientAggressiveVolume, Assert.Single(h.Of<InteractionEndedEvent>()).RejectionCheck);
        }

        [Fact]
        public void UnclassifiedVolumeIsNotARejection()
        {
            var h = Run(BearishRejection(AggressorSide.Unknown));
            Assert.Empty(h.Of<RejectionSignal>());
            Assert.Equal(RejectionCheck.InsufficientCoverage, Assert.Single(h.Of<InteractionEndedEvent>()).RejectionCheck);
        }

        [Fact]
        public void DisabledRejectionsAreNeitherEvaluatedNorEmitted()
        {
            var h = Run(BearishRejection(), RejectionSettings(s => s with { RejectionEnabled = false }));
            Assert.Empty(h.Of<RejectionSignal>());
            var ended = Assert.Single(h.Of<InteractionEndedEvent>());
            Assert.Equal(true, ended.ExitedTowardApproach);
            Assert.Null(ended.RejectionCheck);
        }

        [Fact]
        public void AnAbsorptionCandidateIsNotAlsoARejection()
        {
            // Bearish absorption candidate at 66.5 s, then price drops back out below the zone.
            var steps = BearishScenario(20).Concat(new[] { new Step(71, -3, 1, AggressorSide.Sell) });
            var h = Run(steps);
            Assert.Single(h.Of<AbsorptionCandidate>());
            Assert.Empty(h.Of<RejectionSignal>());
        }

        [Fact]
        public void TheSignalDependsOnlyOnTradesUpToTheExit()
        {
            var steps = BearishRejection().Concat(Burst(64, 6, AggressorSide.Sell, 3, -6, -7)).ToList();
            var full = Run(steps).Events.Select(Key).ToList();
            Assert.Contains(full, k => k.StartsWith(nameof(RejectionSignal)));

            for (int n = 1; n <= steps.Count; n++)
            {
                var part = Run(steps.Take(n)).Events.Select(Key).ToList();
                Assert.Equal(full.Take(part.Count).ToList(), part);  // every prefix run is a prefix of the full run
                bool exitFed = n >= steps.FindIndex(s => s.Seconds == 63 && s.Offset == -3) + 1;
                Assert.Equal(exitFed, part.Any(k => k.StartsWith(nameof(RejectionSignal))));
            }
        }

        private static string Key(AbsorptionEvent e) => e.GetType().Name + "|" + e.EventSequence + "|" + e.TimestampUtc.Ticks + "|" + e.InteractionId;

        [Fact]
        public void MarkerStoreKeepsRejectionsSeparately()
        {
            var h = Run(BearishRejection());
            var store = new AbsorptionMarkerStore(maxMarkers: 1);
            foreach (var e in h.Events)
                store.Apply(e);
            Assert.Empty(store.Snapshot());
            var m = Assert.Single(store.RejectionSnapshot());
            Assert.Equal("ABS-R-000001", m.SignalId);
            Assert.Equal(AbsorptionSignalDirection.Bearish, m.Direction);
            Assert.Equal(At(63), m.ExitTimeUtc);
            Assert.Equal(Price(3), m.ExtremePrice);

            store.Apply(Assert.Single(h.Of<RejectionSignal>()) with { SignalId = "ABS-R-000002" });
            Assert.Equal("ABS-R-000002", Assert.Single(store.RejectionSnapshot()).SignalId); // bounded: oldest dropped
        }

        [Fact]
        public void PresetsAndNormalization()
        {
            Assert.Equal(TimeSpan.FromSeconds(3), AbsorptionDetectorSettings.Es().MinObservationDuration);
            Assert.Equal(TimeSpan.FromSeconds(3), AbsorptionDetectorSettings.Nq().MinObservationDuration);
            Assert.False(AbsorptionDetectorSettings.Es().RejectionEnabled);
            Assert.Equal((100.0, 60.0), (AbsorptionDetectorSettings.Es().RejectionMinVolume, AbsorptionDetectorSettings.Es().RejectionMinAggressiveVolume));
            Assert.Equal((40.0, 25.0), (AbsorptionDetectorSettings.ForInstrument("MNQ").RejectionMinVolume, AbsorptionDetectorSettings.ForInstrument("MNQ").RejectionMinAggressiveVolume));
            Assert.Equal((25.0, 15.0), (AbsorptionDetectorSettings.Gc().RejectionMinVolume, AbsorptionDetectorSettings.Gc().RejectionMinAggressiveVolume));

            var n = (AbsorptionDetectorSettings.Es() with
            {
                ObservationWindow = TimeSpan.FromSeconds(20),
                RejectionMaxTimeInZone = TimeSpan.FromSeconds(60),
                RejectionMinVolume = -5,
                RejectionMinAggressiveVolume = double.NaN,
            }).Normalized();
            Assert.Equal(TimeSpan.FromSeconds(20), n.RejectionMaxTimeInZone); // the whole touch must fit in the observation
            Assert.Equal(0, n.RejectionMinVolume);
            Assert.Equal(0, n.RejectionMinAggressiveVolume);
            Assert.Equal(TimeSpan.FromSeconds(30), (AbsorptionDetectorSettings.Es() with { RejectionMaxTimeInZone = TimeSpan.Zero }).Normalized().RejectionMaxTimeInZone);
        }
    }
}
