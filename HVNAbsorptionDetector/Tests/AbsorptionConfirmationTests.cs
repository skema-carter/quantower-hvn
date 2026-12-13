using System;
using System.Collections.Generic;
using HVNAbsorptionDetector.Absorption;
using Xunit;
using static HVNAbsorptionDetector.Tests.AbsorptionTestData;
using static HVNAbsorptionDetector.Tests.TestData;

namespace HVNAbsorptionDetector.Tests
{
    /// <summary><see cref="AbsorptionConfirmationEngine"/> on its own: zone 0..4, candidate at t = 10 s.</summary>
    public class AbsorptionConfirmationTests
    {
        private static AbsorptionCandidate Candidate(AbsorptionSignalDirection direction, double atSec = 10, long sequence = 1, string id = "ABS-C-000001")
            => new AbsorptionCandidate
            {
                EventSequence = sequence,
                TimestampUtc = At(atSec),
                InteractionId = "INT-000001",
                ZoneId = "Z1",
                InstrumentId = "ES",
                SignalId = id,
                Direction = direction,
                SignalType = direction == AbsorptionSignalDirection.Bullish
                    ? AbsorptionSignalType.BullishAbsorptionCandidate
                    : AbsorptionSignalType.BearishAbsorptionCandidate,
                ReferenceTick = BaseTick + 2,
                ZoneLowerTick = BaseTick + ZoneLower,
                ZoneUpperTick = BaseTick + ZoneUpper,
            };

        private static AbsorptionConfirmationEngine Engine(bool barMode = false)
            => new AbsorptionConfirmationEngine(TestSettings() with { CompletedBarConfirmation = barMode });

        private static List<CandidateResolution> Price(AbsorptionConfirmationEngine e, long offset, double sec)
        {
            var output = new List<CandidateResolution>();
            e.OnPrice(BaseTick + offset, At(sec), output);
            return output;
        }

        [Fact]
        public void NothingIsConfirmedWithoutACandidate()
        {
            var e = Engine();
            Assert.Empty(Price(e, 20, 1));
            Assert.Empty(Price(e, -20, 2));
            var output = new List<CandidateResolution>();
            e.Expire(At(1000), output);
            Assert.Empty(output);
        }

        [Fact]
        public void BullishConfirmsAtTheConfiguredDistanceAboveTheZone()
        {
            var e = Engine();
            var c = Candidate(AbsorptionSignalDirection.Bullish);
            e.Track(c);
            Assert.Empty(Price(e, ZoneUpper + 3, 11)); // 3 ticks above: not yet
            var r = Assert.Single(Price(e, ZoneUpper + 4, 12));
            Assert.Equal(CandidateOutcome.Confirmed, r.Outcome);
            Assert.Equal(4, r.DistanceFromZoneTicks);
            Assert.Equal(At(12), r.TimeUtc);
            Assert.Same(c, r.Candidate);
            Assert.False(r.ByCompletedBar);
        }

        [Fact]
        public void BearishConfirmsAtTheConfiguredDistanceBelowTheZone()
        {
            var e = Engine();
            e.Track(Candidate(AbsorptionSignalDirection.Bearish));
            Assert.Empty(Price(e, ZoneLower - 3, 11));
            var r = Assert.Single(Price(e, ZoneLower - 6, 12));
            Assert.Equal(CandidateOutcome.Confirmed, r.Outcome);
            Assert.Equal(6, r.DistanceFromZoneTicks);
        }

        [Fact]
        public void ConfirmsOnlyOnce()
        {
            var e = Engine();
            e.Track(Candidate(AbsorptionSignalDirection.Bullish));
            Assert.Single(Price(e, ZoneUpper + 4, 11));
            Assert.Equal(0, e.PendingCount);
            Assert.Empty(Price(e, ZoneUpper + 8, 12));
            Assert.False(e.IsPending("ABS-C-000001"));
        }

        [Fact]
        public void PricesBeforeTheCandidateAreIgnored()
        {
            var e = Engine();
            e.Track(Candidate(AbsorptionSignalDirection.Bullish, atSec: 10));
            Assert.Empty(Price(e, ZoneUpper + 10, 9.999)); // older information cannot confirm
            Assert.Single(Price(e, ZoneUpper + 4, 10));
        }

        [Fact]
        public void OppositeBreakInvalidates()
        {
            var e = Engine();
            e.Track(Candidate(AbsorptionSignalDirection.Bullish));
            Assert.Empty(Price(e, ZoneLower - 3, 11));
            var r = Assert.Single(Price(e, ZoneLower - 4, 12));
            Assert.Equal(CandidateOutcome.Invalidated, r.Outcome);
            Assert.Equal(AbsorptionCloseReason.OppositeBreak, r.Reason);
            Assert.Empty(Price(e, ZoneUpper + 4, 13)); // a resolved candidate never confirms later

            var b = Engine();
            b.Track(Candidate(AbsorptionSignalDirection.Bearish));
            Assert.Equal(CandidateOutcome.Invalidated, Assert.Single(Price(b, ZoneUpper + 4, 11)).Outcome);
        }

        [Fact]
        public void ExpiresAtTheDeadline()
        {
            var e = Engine();
            e.Track(Candidate(AbsorptionSignalDirection.Bearish, atSec: 10));
            var output = new List<CandidateResolution>();
            e.Expire(At(69.999), output);
            Assert.Empty(output);

            e.Expire(At(95), output);
            var r = Assert.Single(output);
            Assert.Equal(CandidateOutcome.Expired, r.Outcome);
            Assert.Equal(At(70), r.TimeUtc); // stamped at the deadline, not when it was noticed
            Assert.Empty(Price(e, ZoneLower - 4, 96));
        }

        [Fact]
        public void ExternalInvalidationResolvesOnce()
        {
            var e = Engine();
            e.Track(Candidate(AbsorptionSignalDirection.Bearish));
            var output = new List<CandidateResolution>();
            Assert.True(e.Invalidate("ABS-C-000001", AbsorptionCloseReason.ZoneRetired, "retired", BaseTick, At(11), output));
            Assert.False(e.Invalidate("ABS-C-000001", AbsorptionCloseReason.ZoneRetired, "retired", BaseTick, At(11), output));
            Assert.Equal(AbsorptionCloseReason.ZoneRetired, Assert.Single(output).Reason);
            Assert.Empty(Price(e, ZoneLower - 4, 12));
        }

        [Fact]
        public void TrackingTheSameCandidateTwiceThrows()
        {
            var e = Engine();
            var c = Candidate(AbsorptionSignalDirection.Bearish, sequence: 5);
            e.Track(c);
            Assert.Throws<InvalidOperationException>(() => e.Track(c));
            Assert.Throws<InvalidOperationException>(() => e.Track(Candidate(AbsorptionSignalDirection.Bullish, sequence: 4, id: "ABS-C-000002")));
            Assert.Equal(1, e.PendingCount);
        }

        [Fact]
        public void CompletedBarModeConfirmsOnlyOnBarsClosingAfterTheCandidate()
        {
            var e = Engine(barMode: true);
            e.Track(Candidate(AbsorptionSignalDirection.Bullish, atSec: 10));

            Assert.Empty(Price(e, ZoneUpper + 6, 11)); // trades do not confirm in bar mode
            var output = new List<CandidateResolution>();
            e.OnCompletedBar(At(10), BaseTick + ZoneUpper + 6, output);   // closes AT the candidate time: not after it
            e.OnCompletedBar(At(70), BaseTick + ZoneUpper + 6, output);   // closes at the deadline
            e.OnCompletedBar(At(20), BaseTick + ZoneUpper + 3, output);   // not far enough
            Assert.Empty(output);

            e.OnCompletedBar(At(30), BaseTick + ZoneUpper + 4, output);
            var r = Assert.Single(output);
            Assert.True(r.ByCompletedBar);
            Assert.Equal(At(30), r.TimeUtc);
            Assert.Equal(4, r.DistanceFromZoneTicks);
        }

        [Fact]
        public void CompletedBarModeStillInvalidatesOnTrades()
        {
            var e = Engine(barMode: true);
            e.Track(Candidate(AbsorptionSignalDirection.Bearish));
            Assert.Equal(CandidateOutcome.Invalidated, Assert.Single(Price(e, ZoneUpper + 4, 11)).Outcome);
        }

        [Fact]
        public void BarsAreIgnoredWhenBarModeIsOff()
        {
            var e = Engine(barMode: false);
            e.Track(Candidate(AbsorptionSignalDirection.Bullish));
            var output = new List<CandidateResolution>();
            e.OnCompletedBar(At(30), BaseTick + ZoneUpper + 10, output);
            Assert.Empty(output);
            Assert.Equal(1, e.PendingCount);
        }
    }
}
