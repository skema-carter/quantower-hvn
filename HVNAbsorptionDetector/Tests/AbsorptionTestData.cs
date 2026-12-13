using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using HVNAbsorptionDetector.Absorption;
using HVNAbsorptionDetector.Configuration;
using HVNAbsorptionDetector.Data;
using HVNAbsorptionDetector.Detection;
using HVNAbsorptionDetector.Models;
using static HVNAbsorptionDetector.Tests.TestData;

namespace HVNAbsorptionDetector.Tests
{
    /// <summary>
    /// Deterministic synthetic scenarios for the Task 003 tests. All times are seconds after
    /// <see cref="TradeTestData.T0"/>; all prices are tick offsets from <see cref="TestData.BaseTick"/>.
    /// The test zone spans offsets 0..4 (20000..20004).
    /// </summary>
    internal static class AbsorptionTestData
    {
        public const int ZoneLower = 0;
        public const int ZoneUpper = 4;

        /// <summary>
        /// Small, easy-to-reason-about thresholds: 60 contracts in ≥ 5 s, ≥ 50 aggressive, RV ≥ 2 against a
        /// baseline floored at 1/s, ≤ 2 ticks of progress, confirm at 4 ticks, invalidate at 4 ticks, 60 s lifetime.
        /// </summary>
        public static AbsorptionDetectorSettings TestSettings() => AbsorptionDetectorSettings.Es() with
        {
            MinApproachDistanceTicks = 2,
            ExitDistanceTicks = 2,
            MaxInteractionDuration = TimeSpan.FromMinutes(10),
            ObservationWindow = TimeSpan.FromSeconds(30),
            MinObservationDuration = TimeSpan.FromSeconds(5),
            MinObservationVolume = 60,
            MinAggressiveVolume = 50,
            MinDeltaImbalance = 0.30,
            MinRelativeVolume = 2.0,
            BaselineWindow = TimeSpan.FromSeconds(60),
            MinBaselineVolumePerSecond = 1,
            MaxPriceProgressTicks = 2,
            MinAggressorCoverage = 0.90,
            MaxTradeLateness = TimeSpan.FromSeconds(1),
            MaxTradeGap = TimeSpan.FromSeconds(120),
            ConfirmationDistanceTicks = 4,
            CompletedBarConfirmation = false,
            MaxCandidateLifetime = TimeSpan.FromSeconds(60),
            MaxOppositeMoveTicks = 4,
        };

        public static DetectedZone Zone(int lower = ZoneLower, int upper = ZoneUpper)
            => new DetectedZone
            {
                LowerTick = BaseTick + lower,
                UpperTick = BaseTick + upper,
                PeakTick = BaseTick + (lower + upper) / 2,
                TotalVolume = 100,
                PeakVolume = 50,
                RawPeakVolume = 50,
                RelativeVolume = 2,
                Prominence = 1,
                Strength = 2,
                Rank = 1,
                PeakCount = 1,
            };

        public static HVNZoneTracker NewTracker() => new HVNZoneTracker(Settings(s => { s.ConfirmationBars = 3; s.RetirementBars = 2; }), Es);

        /// <summary>Feeds the zone <paramref name="updates"/> times at one-minute steps ending at <paramref name="lastUpdateUtc"/>.</summary>
        public static void FeedZone(HVNZoneTracker tracker, DateTime lastUpdateUtc, int updates = 3)
        {
            for (int i = updates - 1; i >= 0; i--)
                tracker.Update(ProfileType.Rolling, new[] { Zone() }, lastUpdateUtc.AddMinutes(-i));
        }

        public static DateTime At(double seconds) => TradeTestData.T0.AddTicks((long)Math.Round(seconds * TimeSpan.TicksPerSecond));

        /// <summary>One synthetic trade step.</summary>
        public readonly struct Step
        {
            public Step(double seconds, long offset, double qty, AggressorSide side)
            {
                Seconds = seconds;
                Offset = offset;
                Qty = qty;
                Side = side;
            }

            public double Seconds { get; }
            public long Offset { get; }
            public double Qty { get; }
            public AggressorSide Side { get; }
        }

        /// <summary>qty-1 trades every second for t = from..to (alternating buy/sell) at a fixed offset: quiet history.</summary>
        public static IEnumerable<Step> WarmUp(long offset, int from = 0, int to = 60)
        {
            for (int s = from; s <= to; s++)
                yield return new Step(s, offset, 1, s % 2 == 0 ? AggressorSide.Buy : AggressorSide.Sell);
        }

        /// <summary>
        /// Aggressive trades of <paramref name="qty"/> every 0.5 s from <paramref name="start"/>, for <paramref name="count"/>
        /// trades, cycling through <paramref name="offsets"/>.
        /// </summary>
        public static IEnumerable<Step> Burst(double start, int count, AggressorSide side, double qty, params long[] offsets)
        {
            for (int k = 0; k < count; k++)
                yield return new Step(start + 0.5 * k, offsets[k % offsets.Length], qty, side);
        }

        /// <summary>Warm-up below the zone, then aggressive buying held at offsets 1..3: bearish candidate at t = 66.5 s.</summary>
        public static List<Step> BearishScenario(int burstTrades = 20)
            => WarmUp(-5).Concat(Burst(61, burstTrades, AggressorSide.Buy, 5, 1, 2, 3)).ToList();

        /// <summary>Warm-up above the zone, then aggressive selling held at offsets 3..1: bullish candidate at t = 66.5 s.</summary>
        public static List<Step> BullishScenario(int burstTrades = 20)
            => WarmUp(9).Concat(Burst(61, burstTrades, AggressorSide.Sell, 5, 3, 2, 1)).ToList();
    }

    /// <summary>
    /// Tracker + Task 002 processor + engine, wired as the indicator wires them: each trade goes to the processor first
    /// and only accepted trades reach the engine.
    /// </summary>
    internal sealed class AbsorptionHarness
    {
        private long sequence;

        public AbsorptionHarness(AbsorptionDetectorSettings? settings = null, bool establishZone = true)
        {
            Tracker = AbsorptionTestData.NewTracker();
            if (establishZone)
                AbsorptionTestData.FeedZone(Tracker, TradeTestData.T0.AddMinutes(-1));
            Processor = TradeTestData.Processor();
            Engine = new AbsorptionEngine(settings ?? AbsorptionTestData.TestSettings(), Tracker, Processor, Es, "ES");
        }

        public HVNZoneTracker Tracker { get; }
        public TradeStreamProcessor Processor { get; }
        public AbsorptionEngine Engine { get; }
        public List<AbsorptionEvent> Events { get; } = new List<AbsorptionEvent>();

        /// <summary>The trades fed so far (with their sequence numbers), for replay tests.</summary>
        public List<TradePrint> Trades { get; } = new List<TradePrint>();

        public TradePrint MakeTrade(double seconds, long offset, double qty, AggressorSide side)
        {
            long seq = ++sequence;
            return TradeTestData.Trade(seconds * 1000.0, offset, qty, side, "T" + seq.ToString(CultureInfo.InvariantCulture), seq);
        }

        public void Feed(double seconds, long offset, double qty, AggressorSide side) => FeedTrade(MakeTrade(seconds, offset, qty, side));

        public void Feed(IEnumerable<AbsorptionTestData.Step> steps)
        {
            foreach (var s in steps)
                Feed(s.Seconds, s.Offset, s.Qty, s.Side);
        }

        public void FeedTrade(TradePrint trade)
        {
            Trades.Add(trade);
            if (Processor.Process(in trade) == TradeProcessOutcome.Accepted)
                Engine.OnTrade(in trade);
            Collect();
        }

        public void Collect() => Events.AddRange(Engine.DrainEvents());

        public List<T> Of<T>() where T : AbsorptionEvent => Events.OfType<T>().ToList();
    }
}
