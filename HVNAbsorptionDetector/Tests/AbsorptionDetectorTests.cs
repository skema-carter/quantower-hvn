using System;
using HVNAbsorptionDetector.Absorption;
using HVNAbsorptionDetector.Configuration;
using HVNAbsorptionDetector.Data;
using Xunit;
using static HVNAbsorptionDetector.Tests.AbsorptionTestData;
using static HVNAbsorptionDetector.Tests.TestData;

namespace HVNAbsorptionDetector.Tests
{
    /// <summary>Rules of <see cref="AbsorptionDetector"/> and the bounded <see cref="AbsorptionObservation"/> window.</summary>
    public class AbsorptionDetectorTests
    {
        private static readonly AbsorptionDetector Detector = new AbsorptionDetector(TestSettings());

        private static AbsorptionObservation Obs(params (double sec, long offset, double qty, AggressorSide side)[] trades)
        {
            var o = new AbsorptionObservation(At(0), BaseTick - 10, BaseTick + 20, 1000);
            foreach (var t in trades)
                Assert.True(o.TryAdd(At(t.sec).Ticks, BaseTick + t.offset, t.qty, t.side));
            return o;
        }

        /// <summary><paramref name="count"/> trades of qty 5 every 0.5 s from t = 0, cycling through the offsets.</summary>
        private static (double, long, double, AggressorSide)[] Run(int count, AggressorSide side, params long[] offsets)
        {
            var r = new (double, long, double, AggressorSide)[count];
            for (int k = 0; k < count; k++)
                r[k] = (0.5 * k, offsets[k % offsets.Length], 5, side);
            return r;
        }

        private static AbsorptionCheck Check(AbsorptionObservation o, double nowSec, double baseline, out AbsorptionSignalDirection direction, out AbsorptionMetrics m)
        {
            m = Detector.Measure(o, At(nowSec), baseline);
            return Detector.Evaluate(in m, out direction);
        }

        [Fact]
        public void AbsorbedAggressiveBuyingIsBearish()
        {
            var o = Obs(Run(12, AggressorSide.Buy, 1, 2, 3)); // 60 contracts in 5.5 s, held within 2 ticks
            Assert.Equal(AbsorptionCheck.Passed, Check(o, 5.5, 1.0, out var dir, out var m));
            Assert.Equal(AbsorptionSignalDirection.Bearish, dir);
            Assert.Equal(60, m.Flow.BuyVolume);
            Assert.Equal(60, m.Flow.Delta);
            Assert.Equal(2, m.UpwardProgressTicks);
            Assert.Equal(60 / 5.5 / 1.0, m.RelativeVolume, 9);
            Assert.Equal(1.0, m.DeltaImbalance);
        }

        [Fact]
        public void AbsorbedAggressiveSellingIsBullish()
        {
            var o = Obs(Run(12, AggressorSide.Sell, 3, 2, 1));
            Assert.Equal(AbsorptionCheck.Passed, Check(o, 5.5, 1.0, out var dir, out var m));
            Assert.Equal(AbsorptionSignalDirection.Bullish, dir);
            Assert.Equal(-60, m.Flow.Delta);
            Assert.Equal(2, m.DownwardProgressTicks);
        }

        [Fact]
        public void SubstantialProgressInTheAggressiveDirectionIsNotAbsorption()
        {
            Assert.Equal(AbsorptionCheck.ExcessivePriceProgress, Check(Obs(Run(12, AggressorSide.Buy, 1, 2, 3, 4)), 5.5, 1.0, out _, out var up));
            Assert.Equal(3, up.UpwardProgressTicks);
            Assert.Equal(AbsorptionCheck.ExcessivePriceProgress, Check(Obs(Run(12, AggressorSide.Sell, 3, 2, 1, 0)), 5.5, 1.0, out _, out var down));
            Assert.Equal(3, down.DownwardProgressTicks);
        }

        [Fact]
        public void ProgressIsMeasuredOnlyInTheAggressiveDirection()
        {
            // Buyers aggress while price drifts DOWN 4 ticks: no upward progress at all, so still bearish absorption.
            var o = Obs(Run(12, AggressorSide.Buy, 3, 2, 1, 0, -1));
            Assert.Equal(AbsorptionCheck.Passed, Check(o, 5.5, 1.0, out var dir, out var m));
            Assert.Equal(AbsorptionSignalDirection.Bearish, dir);
            Assert.Equal(0, m.UpwardProgressTicks);
            Assert.Equal(4, m.DownwardProgressTicks);
        }

        [Fact]
        public void InsufficientVolumeIsRejected()
        {
            Assert.Equal(AbsorptionCheck.InsufficientVolume, Check(Obs(Run(11, AggressorSide.Buy, 1, 2)), 5.5, 1.0, out _, out _));
            Assert.Equal(AbsorptionCheck.InsufficientVolume, Check(Obs(Run(11, AggressorSide.Sell, 2, 1)), 5.5, 1.0, out _, out _));
        }

        [Fact]
        public void ObservationShorterThanTheMinimumIsRejected()
        {
            var trades = new (double, long, double, AggressorSide)[12];
            for (int k = 0; k < 12; k++)
                trades[k] = (0.25 * k, 1, 5, AggressorSide.Buy); // 60 contracts but only 2.75 s at the zone
            Assert.Equal(AbsorptionCheck.ObservationTooShort, Check(Obs(trades), 2.75, 1.0, out _, out _));
        }

        [Fact]
        public void InsufficientAggressiveVolumeIsRejected()
        {
            var t = Run(12, AggressorSide.Buy, 1, 2);
            for (int k = 0; k < 3; k++)
                t[k].Item4 = AggressorSide.Sell; // buy 45, sell 15: imbalance 0.5 but only 45 aggressive buys
            Assert.Equal(AbsorptionCheck.InsufficientAggressiveVolume, Check(Obs(t), 5.5, 1.0, out _, out _));
        }

        [Fact]
        public void BalancedFlowHasNoDirection()
        {
            var t = Run(14, AggressorSide.Buy, 1, 2);
            for (int k = 0; k < 6; k++)
                t[k].Item4 = AggressorSide.Sell; // buy 40, sell 30: imbalance 0.14
            Assert.Equal(AbsorptionCheck.NoDirectionalImbalance, Check(Obs(t), 6.5, 1.0, out _, out _));
        }

        [Fact]
        public void RelativeVolumeIsMeasuredAgainstTheBaseline()
        {
            var o = Obs(Run(12, AggressorSide.Buy, 1, 2, 3));
            Assert.Equal(AbsorptionCheck.InsufficientRelativeVolume, Check(o, 5.5, 10.0, out _, out var m)); // 60/5.5/10 = 1.09
            Assert.Equal(60 / 5.5 / 10.0, m.RelativeVolume, 9);

            Assert.Equal(AbsorptionCheck.BaselineUnavailable, Check(o, 5.5, double.NaN, out _, out var none));
            Assert.True(double.IsNaN(none.RelativeVolume));

            Check(o, 5.5, 0.1, out _, out var floored); // floor of 1/s keeps a quiet baseline from inflating RV
            Assert.Equal(1.0, floored.BaselineVolumePerSecond);
        }

        [Fact]
        public void LowAggressorCoverageIsRejected()
        {
            var t = new (double, long, double, AggressorSide)[14];
            for (int k = 0; k < 14; k++)
                t[k] = (0.5 * k, 1, 5, k < 2 ? AggressorSide.Unknown : AggressorSide.Buy); // coverage 60/70 = 0.857
            Assert.Equal(AbsorptionCheck.InsufficientCoverage, Check(Obs(t), 6.5, 1.0, out _, out var m));
            Assert.Equal(60.0 / 70.0, m.Flow.AggressorCoverage, 9);
        }

        [Fact]
        public void UnknownVolumeNeverEntersDelta()
        {
            var t = new (double, long, double, AggressorSide)[13];
            t[0] = (0, 1, 5, AggressorSide.Unknown);
            for (int k = 1; k < 13; k++)
                t[k] = (0.5 * k, 2, 5, AggressorSide.Buy);
            Assert.Equal(AbsorptionCheck.Passed, Check(Obs(t), 6.0, 1.0, out var dir, out var m));
            Assert.Equal(AbsorptionSignalDirection.Bearish, dir);
            Assert.Equal(60, m.Flow.Delta);
            Assert.Equal(5, m.Flow.UnknownVolume);
            Assert.Equal(65, m.Flow.TotalVolume);
            Assert.Equal(1.0, m.DeltaImbalance); // delta / classified volume, unknown excluded
        }

        [Fact]
        public void UnknownOnlyFlowNeverProducesADirection()
        {
            var t = new (double, long, double, AggressorSide)[20];
            for (int k = 0; k < 20; k++)
                t[k] = (0.5 * k, 1, 5, AggressorSide.Unknown);
            var settings = TestSettings() with { MinAggressorCoverage = 0 };
            var d = new AbsorptionDetector(settings);
            var m = d.Measure(Obs(t), At(9.5), 1.0);
            Assert.Equal(AbsorptionCheck.NoDirectionalImbalance, d.Evaluate(in m, out _));
            Assert.Equal(0, m.Flow.Delta);
        }

        [Fact]
        public void EmptyObservationHasNoTrades()
        {
            var o = new AbsorptionObservation(At(0), BaseTick, BaseTick + 4, 16);
            Assert.Equal(AbsorptionCheck.NoTrades, Check(o, 10, 1.0, out _, out var m));
            Assert.Equal(0, m.Flow.TotalVolume);
        }

        [Fact]
        public void ObservationWindowExpiresOldTradesAndExtremes()
        {
            var o = new AbsorptionObservation(At(0), BaseTick - 10, BaseTick + 20, 1000);
            o.TryAdd(At(0).Ticks, BaseTick + 10, 1, AggressorSide.Buy);
            o.TryAdd(At(1).Ticks, BaseTick + 5, 2, AggressorSide.Sell);
            o.TryAdd(At(2).Ticks, BaseTick + 7, 4, AggressorSide.Unknown);
            Assert.Equal((BaseTick + 10, BaseTick + 10, BaseTick + 5), (o.OpenTick, o.HighTick, o.LowTick));

            o.ExpireThrough(At(0).Ticks);
            Assert.Equal(2, o.Count);
            Assert.Equal((BaseTick + 5, BaseTick + 7, BaseTick + 5), (o.OpenTick, o.HighTick, o.LowTick));
            Assert.Equal(6, o.Totals.TotalVolume);
            Assert.Equal(-2, o.Totals.Delta);
            Assert.Equal(At(1), o.OldestTimeUtc);

            o.ExpireThrough(At(5).Ticks);
            Assert.Equal(0, o.Count);
            Assert.Equal(0, o.Totals.TotalVolume);
        }

        [Fact]
        public void ObservationIgnoresTradesOutsideItsPriceRange()
        {
            var o = new AbsorptionObservation(At(0), BaseTick, BaseTick + 4, 16);
            Assert.False(o.TryAdd(At(0).Ticks, BaseTick - 1, 1, AggressorSide.Buy));
            Assert.False(o.TryAdd(At(0).Ticks, BaseTick + 5, 1, AggressorSide.Buy));
            Assert.Equal(0, o.Count);
        }

        [Fact]
        public void ObservationMemoryIsBounded()
        {
            var o = new AbsorptionObservation(At(0), BaseTick, BaseTick + 4, 16);
            for (int i = 0; i < 20; i++)
                Assert.True(o.TryAdd(At(i).Ticks, BaseTick + (i % 5), i + 1, AggressorSide.Buy));

            Assert.Equal(16, o.Count);
            Assert.Equal(4, o.TruncatedTrades);
            double expected = 0;
            for (int i = 4; i < 20; i++)
                expected += i + 1;
            Assert.Equal(expected, o.Totals.TotalVolume);   // the 4 oldest trades were dropped, sums stay exact
            Assert.Equal(BaseTick + 4, o.OpenTick);          // trade #4 (tick offset 4) is now the oldest
        }

        [Fact]
        public void PresetsAndNormalization()
        {
            Assert.Equal("ES", AbsorptionDetectorSettings.ForInstrument("ES").Instrument);
            var nq = AbsorptionDetectorSettings.ForInstrument("mnq");
            Assert.Equal("MNQ", nq.Instrument);
            Assert.Equal(AbsorptionDetectorSettings.Nq().ConfirmationDistanceTicks, nq.ConfirmationDistanceTicks);
            Assert.Equal(AbsorptionDetectorSettings.Gc().MinObservationVolume, AbsorptionDetectorSettings.ForInstrument("GC").MinObservationVolume);
            Assert.Equal("CL", AbsorptionDetectorSettings.ForInstrument("CL").Instrument); // unknown root: ES values

            var bad = new AbsorptionDetectorSettings
            {
                MinAggressorCoverage = 3,
                MinDeltaImbalance = double.NaN,
                ConfirmationDistanceTicks = 0,
                MinApproachDistanceTicks = -1,
                ObservationWindow = TimeSpan.FromSeconds(10),
                MinObservationDuration = TimeSpan.FromSeconds(20),
                MinObservationVolume = -5,
            }.Normalized();
            Assert.Equal(1.0, bad.MinAggressorCoverage);
            Assert.Equal(0.30, bad.MinDeltaImbalance);
            Assert.Equal(1, bad.ConfirmationDistanceTicks);
            Assert.Equal(1, bad.MinApproachDistanceTicks);
            Assert.Equal(TimeSpan.FromSeconds(10), bad.MinObservationDuration);
            Assert.Equal(0, bad.MinObservationVolume);
        }
    }
}
