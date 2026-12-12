using System;
using System.Collections.Generic;
using HVNAbsorptionDetector.Configuration;
using HVNAbsorptionDetector.Data;
using static HVNAbsorptionDetector.Tests.TestData;

namespace HVNAbsorptionDetector.Tests
{
    /// <summary>Deterministic synthetic trade builders for the Task 002 tests.</summary>
    internal static class TradeTestData
    {
        /// <summary>2026-12-10 15:00:00 UTC.</summary>
        public static readonly DateTime T0 = new DateTime(2026, 12, 10, 15, 0, 0, DateTimeKind.Utc);

        public static readonly TradePrintFactory Factory = new TradePrintFactory(Es, "ES");

        public static ProviderAggressorFlag FlagOf(AggressorSide side)
            => side == AggressorSide.Buy ? ProviderAggressorFlag.Buy
               : side == AggressorSide.Sell ? ProviderAggressorFlag.Sell
               : ProviderAggressorFlag.None;

        /// <summary>A valid trade at <c>T0 + ms</c>, price <c>BaseTick + tickOffset</c>.</summary>
        public static TradePrint Trade(double ms, long tickOffset, double qty, AggressorSide side, string? id = null, long sequence = 0)
        {
            var time = T0.AddTicks((long)Math.Round(ms * TimeSpan.TicksPerMillisecond));
            var result = Factory.TryCreate(Es.ToPrice(BaseTick + tickOffset), qty, time, FlagOf(side), id, time, out var trade);
            if (result != TradeValidation.Valid)
                throw new InvalidOperationException("Test trade is invalid: " + result);
            return sequence > 0 ? trade.WithSequence(sequence) : trade;
        }

        public static TradeStreamProcessor Processor(Action<TradeFlowSettings>? configure = null)
        {
            var s = new TradeFlowSettings();
            configure?.Invoke(s);
            return new TradeStreamProcessor(s);
        }

        /// <summary>
        /// Deterministic random stream (fixed LCG): increasing timestamps with occasional equal times, prices
        /// within +/-6 ticks, sizes 1..10, sides Buy/Sell/Unknown, every trade with a unique id.
        /// </summary>
        public static List<TradePrint> RandomStream(int count, uint seed = 777)
        {
            uint state = seed;
            uint Next() { state = unchecked(state * 1664525u + 1013904223u); return state >> 8; }

            var list = new List<TradePrint>(count);
            double ms = 0;
            for (int i = 0; i < count; i++)
            {
                ms += Next() % 4 == 0 ? 0 : Next() % 400; // 25% same timestamp, else up to 399 ms later
                long offset = (long)(Next() % 13) - 6;
                double qty = 1 + Next() % 10;
                uint r = Next() % 10;
                var side = r < 5 ? AggressorSide.Buy : r < 9 ? AggressorSide.Sell : AggressorSide.Unknown;
                list.Add(Trade(ms, offset, qty, side, "T" + i.ToString(System.Globalization.CultureInfo.InvariantCulture), i + 1));
            }

            return list;
        }
    }
}
