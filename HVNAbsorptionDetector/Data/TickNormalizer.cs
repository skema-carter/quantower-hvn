using System;

namespace HVNAbsorptionDetector.Data
{
    /// <summary>
    /// Converts prices to integer tick indices (price / tickSize, rounded half away from zero) and back.
    /// All price-level matching in the engine is done on these integers, never on doubles.
    /// </summary>
    public sealed class TickNormalizer
    {
        /// <summary>A price is "on grid" when it is within this fraction of a tick from a tick multiple.</summary>
        public const double GridTolerance = 1e-6;

        public TickNormalizer(double tickSize)
        {
            if (double.IsNaN(tickSize) || double.IsInfinity(tickSize) || tickSize <= 0)
                throw new ArgumentOutOfRangeException(nameof(tickSize), tickSize, "Tick size must be a positive finite number.");

            TickSize = tickSize;
            PriceDecimals = DecimalsOf(tickSize);
        }

        public double TickSize { get; }

        /// <summary>Number of decimals needed to represent a multiple of the tick size (ES 0.25 -> 2).</summary>
        public int PriceDecimals { get; }

        public long ToTick(double price)
        {
            if (double.IsNaN(price) || double.IsInfinity(price))
                throw new ArgumentOutOfRangeException(nameof(price), price, "Price must be finite.");

            return (long)Math.Round(price / TickSize, MidpointRounding.AwayFromZero);
        }

        public double ToPrice(long tick) => Math.Round(tick * TickSize, PriceDecimals, MidpointRounding.AwayFromZero);

        public bool IsOnGrid(double price)
        {
            double q = price / TickSize;
            return Math.Abs(q - Math.Round(q, MidpointRounding.AwayFromZero)) <= GridTolerance;
        }

        private static int DecimalsOf(double tickSize)
        {
            for (int d = 0; d <= 12; d++)
            {
                double scaled = tickSize * Math.Pow(10, d);
                if (Math.Abs(scaled - Math.Round(scaled)) <= 1e-9 * Math.Max(1.0, scaled))
                    return d;
            }

            return 12;
        }
    }
}
