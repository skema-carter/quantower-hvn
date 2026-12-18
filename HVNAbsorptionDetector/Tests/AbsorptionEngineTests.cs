using System;
using System.Collections.Generic;
using System.Linq;
using HVNAbsorptionDetector.Absorption;
using HVNAbsorptionDetector.Configuration;
using HVNAbsorptionDetector.Data;
using HVNAbsorptionDetector.Models;
using Xunit;
using static HVNAbsorptionDetector.Tests.AbsorptionTestData;
using static HVNAbsorptionDetector.Tests.TestData;

namespace HVNAbsorptionDetector.Tests
{
    /// <summary>
    /// End-to-end tests of <see cref="AbsorptionEngine"/> on the real Task 001 tracker and Task 002 processor.
    /// Zone offsets 0..4, established before T0; quiet history t = 0..60 s; revisit from t = 61 s.
    /// </summary>
    public class AbsorptionEngineTests
    {
        private static AbsorptionHarness Run(IEnumerable<Step> steps, AbsorptionDetectorSettings? settings = null)
        {
            var h = new AbsorptionHarness(settings);
            h.Feed(steps);
            return h;
        }

        private static AbsorptionCheck LastCheck(AbsorptionHarness h) => Assert.Single(h.Engine.GetOpenInteractions()).LastCheck;

        // ================================================================== Revisit qualification
        [Fact]
        public void RevisitOfAnEstablishedZoneStartsAnInteraction()
        {
            var h = Run(BearishScenario(1));
            var zone = Assert.Single(h.Tracker.GetActiveZones(ProfileType.Rolling));
            var started = Assert.Single(h.Of<InteractionStartedEvent>());
            Assert.Equal("INT-000001", started.InteractionId);
            Assert.Equal(zone.Id, started.ZoneId);
            Assert.Equal(ApproachDirection.FromBelow, started.Approach);
            Assert.Equal(At(61), started.TimestampUtc);
            Assert.Equal(BaseTick + 1, started.EntryTick);
            Assert.True(zone.IsLocked); // the tracker's own interaction lifecycle is used (zone frozen)
            Assert.Equal(AbsorptionInteractionState.Monitoring, Assert.Single(h.Engine.GetOpenInteractions()).State);
        }

        [Fact]
        public void UnconfirmedZoneIsNeverUsed()
        {
            var h = new AbsorptionHarness(establishZone: false);
            FeedZone(h.Tracker, TradeTestData.T0.AddMinutes(-1), updates: 2); // detected but not yet established
            h.Feed(BearishScenario(30));
            Assert.Empty(h.Events);
            Assert.False(Assert.Single(h.Tracker.GetActiveZones()).IsEstablished);
        }

        [Fact]
        public void ZoneIsUsedOnlyFromTheTimeItIsEstablished()
        {
            var h = new AbsorptionHarness(establishZone: false);
            FeedZone(h.Tracker, TradeTestData.T0.AddMinutes(-1), updates: 2);
            h.Feed(WarmUp(-5, 0, 30));
            h.Tracker.Update(ProfileType.Rolling, new[] { Zone() }, At(30.5)); // third detection: established now
            h.Feed(BearishScenario(20).Where(s => s.Seconds > 30));
            Assert.Single(h.Of<InteractionStartedEvent>());
            Assert.Single(h.Of<AbsorptionCandidate>());
        }

        [Fact]
        public void RetiredZoneIsNeverUsed()
        {
            var h = new AbsorptionHarness();
            h.Feed(WarmUp(-5, 0, 30));
            h.Tracker.RetireAll(ProfileType.Rolling, At(30.5));
            h.Feed(BearishScenario(30).Where(s => s.Seconds > 30));
            Assert.Empty(h.Events);
        }

        [Fact]
        public void ContinuedTradingInsideTheZoneIsNotARevisit()
        {
            // Price never approaches from outside: every trade, including the absorption-like burst, is inside.
            var h = Run(WarmUp(2).Concat(Burst(61, 30, AggressorSide.Buy, 5, 1, 2, 3)));
            Assert.Empty(h.Events);
        }

        [Fact]
        public void ZoneEstablishedWhilePriceIsInsideNeedsAFreshApproach()
        {
            var h = new AbsorptionHarness(establishZone: false);
            FeedZone(h.Tracker, TradeTestData.T0.AddMinutes(-1), updates: 2);
            h.Feed(WarmUp(-5, 0, 30));
            h.Feed(WarmUp(2, 31, 44));                                     // price moves into the (unconfirmed) zone
            h.Tracker.Update(ProfileType.Rolling, new[] { Zone() }, At(44.5)); // established while price is inside
            h.Feed(WarmUp(2, 45, 60));
            h.Feed(Burst(61, 20, AggressorSide.Buy, 5, 1, 2, 3));
            Assert.Empty(h.Events);                                       // continued trading, not a revisit

            h.Feed(80, -5, 1, AggressorSide.Sell);                         // leaves properly...
            h.Feed(Burst(81, 20, AggressorSide.Buy, 5, 1, 2, 3));          // ...and comes back: a genuine revisit
            Assert.Single(h.Of<InteractionStartedEvent>());
            Assert.Equal(At(86.5), Assert.Single(h.Of<AbsorptionCandidate>()).TimestampUtc);
        }

        [Fact]
        public void BoundaryFlickerIsNotAnApproach()
        {
            // Outside by only 1 tick (< MinApproachDistanceTicks = 2) before entering.
            var h = Run(WarmUp(-1).Concat(Burst(61, 30, AggressorSide.Buy, 5, 1, 2, 3)));
            Assert.Empty(h.Events);
        }

        [Fact]
        public void ExitThroughTheFarSideIsNotARejection()
        {
            var h = Run(BearishScenario(4));                                   // approached from below
            h.Feed(63, ZoneUpper + 3, 1, AggressorSide.Buy);                   // leaves above, beyond the exit distance
            var ended = Assert.Single(h.Of<InteractionEndedEvent>());
            Assert.Equal(AbsorptionCloseReason.ExitedZone, ended.Reason);
            Assert.Equal(false, ended.ExitedTowardApproach);
            Assert.NotNull(ended.LastMetrics);
        }

        [Fact]
        public void ExitEndsTheInteractionAndAFreshRevisitStartsClean()
        {
            var h = Run(BearishScenario(4));                       // 20 contracts, then...
            h.Feed(63, -3, 1, AggressorSide.Sell);                 // ...leaves beyond the exit distance
            var ended = Assert.Single(h.Of<InteractionEndedEvent>());
            Assert.Equal(AbsorptionCloseReason.ExitedZone, ended.Reason);
            Assert.NotEqual(AbsorptionCheck.Passed, ended.LastCheck);                    // why no candidate, for the status line
            Assert.Contains("last check: " + ended.LastCheck, ended.Detail);
            Assert.Equal(true, ended.ExitedTowardApproach);// came from below, left below: a rejection
            Assert.True(ended.LastMetrics.HasValue);
            var seen = ended.LastMetrics!.Value;
            Assert.Equal(20, seen.Flow.TotalVolume);                                      // what the engine measured before the exit
            Assert.Equal(20, seen.Flow.BuyVolume);
            Assert.Equal(AbsorptionInteractionState.Ended, ended.FinalState);
            Assert.Empty(h.Engine.GetOpenInteractions());
            Assert.False(Assert.Single(h.Tracker.GetActiveZones()).IsLocked);

            h.Feed(Burst(64, 20, AggressorSide.Buy, 5, 1, 2, 3));
            var starts = h.Of<InteractionStartedEvent>();
            Assert.Equal(new[] { "INT-000001", "INT-000002" }, starts.Select(s => s.InteractionId).ToArray());
            var c = Assert.Single(h.Of<AbsorptionCandidate>());
            Assert.Equal("INT-000002", c.InteractionId);
            Assert.Equal(At(69.5), c.TimestampUtc);
            Assert.Equal(60, c.TotalVolume);         // the earlier interaction's 20 contracts are not included
            Assert.Equal(At(64), c.InteractionStartUtc);
        }

        [Fact]
        public void NewInteractionIsAllowedAfterTheCandidateCloses()
        {
            var h = Run(BearishScenario(20));
            h.Feed(72, -4, 1, AggressorSide.Sell);   // confirms the first candidate
            h.Feed(73, -5, 1, AggressorSide.Sell);
            h.Feed(Burst(75, 20, AggressorSide.Buy, 5, 1, 2, 3));

            var candidates = h.Of<AbsorptionCandidate>();
            Assert.Equal(2, candidates.Count);
            Assert.Equal(new[] { "ABS-C-000001", "ABS-C-000002" }, candidates.Select(c => c.SignalId).ToArray());
            Assert.Equal(At(80.5), candidates[1].TimestampUtc);
            Assert.Equal(60, candidates[1].TotalVolume);
            Assert.NotEqual(candidates[0].InteractionId, candidates[1].InteractionId);
            Assert.Single(h.Of<ConfirmedAbsorptionSignal>());
        }

        // ================================================================== Bearish / bullish
        [Fact]
        public void BearishCandidateFromAbsorbedBuying()
        {
            Assert.Empty(Run(BearishScenario(11)).Of<AbsorptionCandidate>()); // t = 66.0: 55 contracts, not yet

            var h = Run(BearishScenario(12));                                  // t = 66.5: 60 contracts
            var c = Assert.Single(h.Of<AbsorptionCandidate>());
            var zone = Assert.Single(h.Tracker.GetActiveZones());

            Assert.Equal("ABS-C-000001", c.SignalId);
            Assert.Equal(AbsorptionSignalType.BearishAbsorptionCandidate, c.SignalType);
            Assert.Equal(AbsorptionSignalDirection.Bearish, c.Direction);
            Assert.Equal(zone.Id, c.ZoneId);
            Assert.Equal("ES", c.InstrumentId);
            Assert.Equal(At(66.5), c.TimestampUtc);
            Assert.Equal(BaseTick + 3, c.ReferenceTick);
            Assert.Equal(Es.ToPrice(BaseTick + 3), c.ReferencePrice);
            Assert.Equal((BaseTick, BaseTick + 4), (c.ZoneLowerTick, c.ZoneUpperTick));
            Assert.Equal((zone.LowerPrice, zone.UpperPrice), (c.ZoneLowerPrice, c.ZoneUpperPrice));
            Assert.Equal(ApproachDirection.FromBelow, c.Approach);
            Assert.Equal((60.0, 0.0, 0.0, 60.0, 60.0), (c.BuyVolume, c.SellVolume, c.UnknownVolume, c.TotalVolume, c.Delta));
            Assert.Equal(1.0, c.AggressorCoverage);
            Assert.Equal(1.0, c.DeltaImbalance);
            Assert.Equal(2, c.PriceProgressTicks);
            Assert.Equal(12, c.ObservationTradeCount);
            Assert.Equal(At(61), c.InteractionStartUtc);
            Assert.Equal(TimeSpan.FromSeconds(5.5), c.ObservationDuration);
            Assert.True(c.BaselineVolumePerSecond >= 1.0);
            Assert.Equal(60 / 5.5 / c.BaselineVolumePerSecond, c.RelativeVolume, 9);
            Assert.True(c.RelativeVolume >= 2.0);
            Assert.Contains("Bearish absorption", c.Reason);
            Assert.Equal(h.Engine.Settings, c.Settings);
            Assert.Equal(AbsorptionInteractionState.BearishCandidate, Assert.Single(h.Engine.GetOpenInteractions()).State);
        }

        [Fact]
        public void BullishCandidateFromAbsorbedSelling()
        {
            var h = Run(BullishScenario(12));
            var c = Assert.Single(h.Of<AbsorptionCandidate>());
            Assert.Equal(AbsorptionSignalType.BullishAbsorptionCandidate, c.SignalType);
            Assert.Equal(AbsorptionSignalDirection.Bullish, c.Direction);
            Assert.Equal(ApproachDirection.FromAbove, c.Approach);
            Assert.Equal(At(66.5), c.TimestampUtc);
            Assert.Equal((0.0, 60.0, -60.0), (c.BuyVolume, c.SellVolume, c.Delta));
            Assert.Equal(2, c.PriceProgressTicks);
            Assert.Equal(AbsorptionInteractionState.BullishCandidate, Assert.Single(h.Engine.GetOpenInteractions()).State);
        }

        [Fact]
        public void BearishRejectedWhenBuyersMakeSubstantialProgress()
        {
            var h = Run(WarmUp(-5).Concat(Burst(61, 40, AggressorSide.Buy, 5, 1, 2, 3, 4)));
            Assert.Empty(h.Of<AbsorptionCandidate>());
            Assert.Equal(AbsorptionCheck.ExcessivePriceProgress, LastCheck(h));
        }

        [Fact]
        public void BullishRejectedWhenSellersMakeSubstantialProgress()
        {
            var h = Run(WarmUp(9).Concat(Burst(61, 40, AggressorSide.Sell, 5, 3, 2, 1, 0)));
            Assert.Empty(h.Of<AbsorptionCandidate>());
            Assert.Equal(AbsorptionCheck.ExcessivePriceProgress, LastCheck(h));
        }

        [Fact]
        public void BearishRejectedWithInsufficientVolume()
        {
            var h = Run(WarmUp(-5).Concat(Burst(61, 40, AggressorSide.Buy, 1, 1, 2)));
            Assert.Empty(h.Of<AbsorptionCandidate>());
            Assert.Equal(AbsorptionCheck.InsufficientVolume, LastCheck(h));
        }

        [Fact]
        public void BullishRejectedWithInsufficientVolume()
        {
            var h = Run(WarmUp(9).Concat(Burst(61, 40, AggressorSide.Sell, 1, 3, 2)));
            Assert.Empty(h.Of<AbsorptionCandidate>());
            Assert.Equal(AbsorptionCheck.InsufficientVolume, LastCheck(h));
        }

        [Fact]
        public void OnlyOneEarlySignalPerInteraction()
        {
            var h = Run(BearishScenario(60)); // absorption continues for 30 s after the candidate
            Assert.Single(h.Of<AbsorptionCandidate>());
            Assert.Single(h.Of<InteractionStartedEvent>());
        }

        // ================================================================== Data quality
        [Fact]
        public void UnknownAggressorVolumeIsNotDirectional()
        {
            var h = new AbsorptionHarness();
            h.Feed(WarmUp(-5));
            h.Feed(61, 1, 4, AggressorSide.Unknown);
            h.Feed(Burst(61.5, 12, AggressorSide.Buy, 5, 1, 2, 3));

            var c = Assert.Single(h.Of<AbsorptionCandidate>());
            Assert.Equal(At(67), c.TimestampUtc);
            Assert.Equal(4, c.UnknownVolume);
            Assert.Equal(64, c.TotalVolume);
            Assert.Equal(60, c.Delta);                  // buy − sell; the unknown 4 are in total volume only
            Assert.Equal(60.0 / 64.0, c.AggressorCoverage, 12);
        }

        [Fact]
        public void LowAggressorCoverageProducesNoSignal()
        {
            var steps = WarmUp(-5).ToList();
            for (int k = 0; k < 40; k++)
                steps.Add(new Step(61 + 0.5 * k, 1 + k % 2, 5, k % 2 == 0 ? AggressorSide.Buy : AggressorSide.Unknown));
            var h = Run(steps);
            Assert.Empty(h.Of<AbsorptionCandidate>());
            Assert.Equal(AbsorptionCheck.InsufficientCoverage, LastCheck(h));
        }

        [Fact]
        public void NoTradesProduceNothing()
        {
            var h = new AbsorptionHarness();
            h.Engine.AdvanceTime(At(1000));
            h.Engine.OnCompletedBar(At(1000), Es.ToPrice(BaseTick));
            h.Collect();
            Assert.Empty(h.Events);
            Assert.Equal(0, h.Engine.Statistics.TradesProcessed);
        }

        [Fact]
        public void MissingBaselineHistoryProducesNoSignal()
        {
            // Only 31 s of history before the revisit: the 60 s baseline is not available yet.
            var h = Run(WarmUp(-5, 0, 30).Concat(Burst(31, 30, AggressorSide.Buy, 5, 1, 2, 3)));
            Assert.Empty(h.Of<AbsorptionCandidate>());
            Assert.True(double.IsNaN(Assert.Single(h.Of<InteractionStartedEvent>()).BaselineVolumePerSecond));
            Assert.Equal(AbsorptionCheck.BaselineUnavailable, LastCheck(h));
        }

        [Fact]
        public void StaleTradeEndsTheInteractionWithoutASignal()
        {
            var h = Run(BearishScenario(8)); // last trade t = 64.5
            var stale = h.MakeTrade(63, 2, 5, AggressorSide.Buy); // 1.5 s behind the clock (limit 1 s)
            h.Engine.OnTrade(in stale);
            h.Collect();

            var ended = Assert.Single(h.Of<InteractionEndedEvent>());
            Assert.Equal(AbsorptionCloseReason.DataQuality, ended.Reason);
            Assert.Equal(1, h.Engine.Statistics.StaleTrades);

            h.Feed(Burst(65, 30, AggressorSide.Buy, 5, 1, 2, 3)); // flow continues, but no fresh approach
            Assert.Empty(h.Of<AbsorptionCandidate>());
            Assert.Single(h.Of<InteractionStartedEvent>());
        }

        [Fact]
        public void SlightlyLateTradeIsAcceptedAtTheClockTime()
        {
            var h = Run(BearishScenario(8)); // clock 64.5
            var late = h.MakeTrade(64.0, 2, 5, AggressorSide.Buy); // 0.5 s late: tolerated
            h.Engine.OnTrade(in late);
            h.Collect();
            Assert.Empty(h.Of<InteractionEndedEvent>());
            Assert.Equal(0, h.Engine.Statistics.StaleTrades);
            Assert.Equal(At(64.5), h.Engine.ClockUtc);
        }

        [Fact]
        public void DataGapEndsTheInteractionWithoutASignal()
        {
            var h = Run(BearishScenario(8)); // last trade t = 64.5
            h.Feed(Burst(64.5 + 130, 30, AggressorSide.Buy, 5, 1, 2, 3)); // 130 s gap (limit 120 s)
            Assert.Equal(AbsorptionCloseReason.DataQuality, Assert.Single(h.Of<InteractionEndedEvent>()).Reason);
            Assert.Equal(1, h.Engine.Statistics.DataGaps);
            Assert.Empty(h.Of<AbsorptionCandidate>());
        }

        [Fact]
        public void ApproachSeenBeforeADataGapDoesNotQualifyARevisit()
        {
            var h = Run(WarmUp(-5, 0, 100));                                  // armed from below
            h.Feed(Burst(100 + 130, 30, AggressorSide.Buy, 5, 1, 2, 3));      // first trade after the gap is inside
            Assert.Equal(1, h.Engine.Statistics.DataGaps);
            Assert.Empty(h.Events);

            var g = Run(WarmUp(-5, 0, 100));
            g.Engine.ReportDataLoss("queue overflow");                         // same for reported loss
            g.Feed(Burst(101, 30, AggressorSide.Buy, 5, 1, 2, 3));
            Assert.Empty(g.Events);
        }

        [Fact]
        public void ReportedDataLossInvalidatesACandidate()
        {
            var h = Run(BearishScenario(20));
            h.Engine.ReportDataLoss("queue overflow");
            h.Collect();
            var closed = Assert.Single(h.Of<AbsorptionCandidateClosed>());
            Assert.Equal(AbsorptionCloseReason.DataQuality, closed.Reason);
            Assert.Equal(AbsorptionInteractionState.Invalidated, closed.FinalState);

            h.Feed(80, -6, 1, AggressorSide.Sell); // would have confirmed
            Assert.Empty(h.Of<ConfirmedAbsorptionSignal>());
        }

        // ================================================================== Confirmation
        [Fact]
        public void BearishCandidateConfirmsBelowTheZone()
        {
            var h = Run(BearishScenario(20));
            var c = Assert.Single(h.Of<AbsorptionCandidate>());
            h.Feed(71, -3, 1, AggressorSide.Sell);
            Assert.Empty(h.Of<ConfirmedAbsorptionSignal>()); // 3 ticks below: not yet
            h.Feed(72, -4, 1, AggressorSide.Sell);

            var x = Assert.Single(h.Of<ConfirmedAbsorptionSignal>());
            Assert.Equal("ABS-X-000001", x.SignalId);
            Assert.Equal(c.SignalId, x.CandidateSignalId);
            Assert.Equal(c.ZoneId, x.ZoneId);
            Assert.Equal(c.InteractionId, x.InteractionId);
            Assert.Equal(AbsorptionSignalType.BearishRejectionConfirmed, x.SignalType);
            Assert.Equal(AbsorptionSignalDirection.Bearish, x.Direction);
            Assert.Equal(At(72), x.TimestampUtc);
            Assert.Equal(c.TimestampUtc, x.CandidateTimestampUtc);
            Assert.Equal(TimeSpan.FromSeconds(5.5), x.ElapsedSinceCandidate);
            Assert.Equal(Es.ToPrice(BaseTick - 4), x.ConfirmationPrice);
            Assert.Equal(4, x.DistanceFromZoneTicks);
            Assert.False(x.ConfirmedByCompletedBar);

            var ended = h.Of<InteractionEndedEvent>().Last();
            Assert.Equal(AbsorptionInteractionState.BearishConfirmed, ended.FinalState);
            Assert.Equal(AbsorptionCloseReason.Confirmed, ended.Reason);
            Assert.Equal(c, h.Of<AbsorptionCandidate>().Single()); // the candidate event itself is never modified
        }

        [Fact]
        public void BullishCandidateConfirmsAboveTheZone()
        {
            var h = Run(BullishScenario(20));
            h.Feed(72, ZoneUpper + 4, 1, AggressorSide.Buy);
            var x = Assert.Single(h.Of<ConfirmedAbsorptionSignal>());
            Assert.Equal(AbsorptionSignalType.BullishRejectionConfirmed, x.SignalType);
            Assert.Equal(4, x.DistanceFromZoneTicks);
            Assert.Equal(AbsorptionInteractionState.BullishConfirmed, h.Of<InteractionEndedEvent>().Last().FinalState);
        }

        [Fact]
        public void NoConfirmationBeforeACandidate()
        {
            var h = Run(BearishScenario(6));      // monitoring, no candidate yet
            h.Feed(64, -4, 1, AggressorSide.Sell); // "confirmation" distance reached, but nothing to confirm
            Assert.Empty(h.Of<ConfirmedAbsorptionSignal>());
            Assert.Empty(h.Of<AbsorptionCandidate>());
            Assert.Equal(AbsorptionCloseReason.ExitedZone, Assert.Single(h.Of<InteractionEndedEvent>()).Reason);
        }

        [Fact]
        public void TheTradeThatCreatesACandidateCannotConfirmIt()
        {
            // The confirmation step runs before candidate creation for each trade; the candidate trade is inside the zone
            // anyway, and the next trade is the first that can confirm.
            var h = Run(BearishScenario(12));
            Assert.Empty(h.Of<ConfirmedAbsorptionSignal>());
            Assert.Equal(1, h.Engine.Statistics.PendingCandidates);
        }

        [Fact]
        public void OnlyOneConfirmationPerCandidate()
        {
            var h = Run(BearishScenario(20));
            h.Feed(72, -4, 1, AggressorSide.Sell);
            h.Feed(73, -6, 1, AggressorSide.Sell);
            h.Feed(74, -8, 1, AggressorSide.Sell);
            Assert.Single(h.Of<ConfirmedAbsorptionSignal>());
            Assert.Equal(1, h.Engine.Statistics.Confirmations);
        }

        [Fact]
        public void UnconfirmedCandidateExpires()
        {
            var h = Run(BearishScenario(20));                  // candidate at 66.5, lifetime 60 s
            h.Feed(100, 2, 1, AggressorSide.Buy);
            h.Engine.AdvanceTime(At(126.4));
            h.Collect();
            Assert.Empty(h.Of<AbsorptionCandidateClosed>());

            h.Engine.AdvanceTime(At(130));
            h.Collect();
            var closed = Assert.Single(h.Of<AbsorptionCandidateClosed>());
            Assert.Equal(AbsorptionInteractionState.Expired, closed.FinalState);
            Assert.Equal(AbsorptionCloseReason.CandidateExpired, closed.Reason);
            Assert.Equal(At(126.5), closed.TimestampUtc);

            h.Feed(131, -6, 1, AggressorSide.Sell);            // too late
            Assert.Empty(h.Of<ConfirmedAbsorptionSignal>());
        }

        [Fact]
        public void OppositeBreakInvalidatesTheCandidate()
        {
            var h = Run(BearishScenario(20));
            h.Feed(71, ZoneUpper + 3, 1, AggressorSide.Buy);
            Assert.Empty(h.Of<AbsorptionCandidateClosed>());
            h.Feed(72, ZoneUpper + 4, 1, AggressorSide.Buy);
            var closed = Assert.Single(h.Of<AbsorptionCandidateClosed>());
            Assert.Equal(AbsorptionInteractionState.Invalidated, closed.FinalState);
            Assert.Equal(AbsorptionCloseReason.OppositeBreak, closed.Reason);
            h.Feed(73, -6, 1, AggressorSide.Sell);
            Assert.Empty(h.Of<ConfirmedAbsorptionSignal>());
        }

        [Fact]
        public void ZoneRetiredDuringMonitoringEndsTheInteraction()
        {
            var h = Run(BearishScenario(6));                       // last trade t = 63.5
            h.Tracker.RetireAll(ProfileType.Rolling, At(63.7));    // zone is locked: retirement is pending
            h.Feed(Burst(64, 30, AggressorSide.Buy, 5, 1, 2, 3));
            Assert.Equal(AbsorptionCloseReason.ZoneRetired, Assert.Single(h.Of<InteractionEndedEvent>()).Reason);
            Assert.Empty(h.Of<AbsorptionCandidate>());
            Assert.Empty(h.Tracker.GetActiveZones());               // released, so the pending retirement completed
        }

        [Fact]
        public void ZoneRetiredDuringACandidateInvalidatesIt()
        {
            var h = Run(BearishScenario(20));
            h.Tracker.RetireAll(ProfileType.Rolling, At(70.7));
            h.Feed(71, 2, 1, AggressorSide.Buy);
            var closed = Assert.Single(h.Of<AbsorptionCandidateClosed>());
            Assert.Equal(AbsorptionCloseReason.ZoneRetired, closed.Reason);
            Assert.Equal(AbsorptionInteractionState.Invalidated, closed.FinalState);
            h.Feed(72, -6, 1, AggressorSide.Sell);
            Assert.Empty(h.Of<ConfirmedAbsorptionSignal>());
        }

        [Fact]
        public void CompletedBarConfirmationUsesOnlyBarsClosingAfterTheCandidate()
        {
            var h = Run(BearishScenario(20), TestSettings() with { CompletedBarConfirmation = true });
            h.Feed(72, -6, 1, AggressorSide.Sell);                         // trade beyond the distance: bars only
            Assert.Empty(h.Of<ConfirmedAbsorptionSignal>());

            h.Engine.OnCompletedBar(At(60), Es.ToPrice(BaseTick - 6));     // closed before the candidate
            h.Collect();
            Assert.Empty(h.Of<ConfirmedAbsorptionSignal>());

            h.Engine.OnCompletedBar(At(75), Es.ToPrice(BaseTick - 4));
            h.Collect();
            var x = Assert.Single(h.Of<ConfirmedAbsorptionSignal>());
            Assert.True(x.ConfirmedByCompletedBar);
            Assert.Equal(At(75), x.TimestampUtc);
            Assert.Equal(TimeSpan.FromSeconds(8.5), x.ElapsedSinceCandidate);
        }

        // ================================================================== Look-ahead and determinism
        /// <summary>Two interactions, a confirmation, an expiry, quiet trading in between.</summary>
        private static List<Step> RichScenario()
        {
            var steps = BearishScenario(20);
            steps.Add(new Step(72, -4, 1, AggressorSide.Sell));  // confirms candidate 1
            steps.Add(new Step(73, -5, 1, AggressorSide.Sell));
            steps.Add(new Step(74, -5, 1, AggressorSide.Buy));
            steps.AddRange(Burst(75, 30, AggressorSide.Buy, 5, 1, 2, 3)); // candidate 2 at 80.5
            for (int s = 91; s <= 150; s++)
                steps.Add(new Step(s, 2, 1, s % 2 == 0 ? AggressorSide.Buy : AggressorSide.Sell)); // candidate 2 expires at 140.5
            return steps;
        }

        [Fact]
        public void RichScenarioProducesTheExpectedLifecycle()
        {
            var h = Run(RichScenario());
            Assert.Equal(2, h.Of<AbsorptionCandidate>().Count);
            Assert.Single(h.Of<ConfirmedAbsorptionSignal>());
            var expired = Assert.Single(h.Of<AbsorptionCandidateClosed>());
            Assert.Equal(AbsorptionInteractionState.Expired, expired.FinalState);
            Assert.Equal(At(140.5), expired.TimestampUtc);
            Assert.Equal(Enumerable.Range(1, h.Events.Count).Select(i => (long)i), h.Events.Select(e => e.EventSequence));
        }

        [Fact]
        public void EveryPrefixProducesAPrefixOfTheEvents()
        {
            var steps = RichScenario();
            var full = Run(steps).Events;

            for (int n = 1; n <= steps.Count; n++)
            {
                var prefix = Run(steps.Take(n)).Events;
                Assert.True(prefix.Count <= full.Count);
                for (int i = 0; i < prefix.Count; i++)
                    Assert.Equal(full[i], prefix[i]);              // later trades never change earlier events

                var lastTime = At(steps[n - 1].Seconds);
                Assert.True(prefix.All(e => e.TimestampUtc <= lastTime)); // nothing is stamped in the future
            }
        }

        [Fact]
        public void IdenticalInputGivesIdenticalEvents()
        {
            var a = Run(RichScenario()).Events;
            var b = Run(RichScenario()).Events;
            Assert.Equal(a.Count, b.Count);
            for (int i = 0; i < a.Count; i++)
                Assert.Equal(a[i], b[i]);
        }

        [Fact]
        public void ReplayedTradesAreNotCountedTwice()
        {
            var h = Run(RichScenario());
            int events = h.Events.Count;
            var processed = h.Engine.Statistics.TradesProcessed;

            foreach (var t in h.Trades.ToList())
                h.FeedTrade(t); // same ids: the Task 002 processor rejects them as duplicates
            foreach (var t in h.Trades.Take(50).ToList())
                h.Engine.OnTrade(in t); // and the engine itself ignores sequence numbers it has seen
            h.Collect();

            Assert.Equal(events, h.Events.Count);
            Assert.Equal(processed, h.Engine.Statistics.TradesProcessed);
            Assert.Equal(50, h.Engine.Statistics.ReplayedTradesIgnored);
        }

        [Fact]
        public void HistoricalZoneUpdatesDoNotAddVolume()
        {
            // Bar-driven tracker updates during the revisit (as history/bars complete) only touch zones, never flow.
            var h = new AbsorptionHarness();
            var steps = BearishScenario(20);
            foreach (var s in steps)
            {
                h.Feed(s.Seconds, s.Offset, s.Qty, s.Side);
                if (s.Seconds == 62 || s.Seconds == 63 || s.Seconds == 64)
                    h.Tracker.Update(ProfileType.Rolling, new[] { Zone() }, At(s.Seconds + 0.1));
            }

            var c = Assert.Single(h.Of<AbsorptionCandidate>());
            Assert.Equal(At(66.5), c.TimestampUtc);
            Assert.Equal(60, c.TotalVolume);
        }

        // ================================================================== Bounds and construction
        [Fact]
        public void PendingEventsAreBounded()
        {
            var h = new AbsorptionHarness(TestSettings() with { MaxPendingEvents = 16 });
            foreach (var s in WarmUp(-5))
                h.Feed(s.Seconds, s.Offset, s.Qty, s.Side);
            h.Collect();
            h.Events.Clear();

            for (int i = 0; i < 20; i++)
            {
                var a = h.MakeTrade(61 + i, 1, 1, AggressorSide.Buy);    // enter
                var b = h.MakeTrade(61.5 + i, -3, 1, AggressorSide.Sell); // leave
                h.Processor.Process(in a); h.Engine.OnTrade(in a);
                h.Processor.Process(in b); h.Engine.OnTrade(in b);
            }

            Assert.Equal(16, h.Engine.PendingEventCount);
            Assert.Equal(24, h.Engine.Statistics.DroppedEvents);
            var drained = h.Engine.DrainEvents();
            Assert.Equal(40, drained.Last().EventSequence);            // the newest are kept
            Assert.Equal(0, h.Engine.PendingEventCount);
        }

        [Fact]
        public void BaselineWindowMustBeAProcessorWindow()
        {
            var settings = TestSettings() with { BaselineWindow = TimeSpan.FromSeconds(42) };
            Assert.Throws<ArgumentException>(() => new AbsorptionEngine(settings, NewTracker(), TradeTestData.Processor(), Es, "ES"));
        }
    }
}
