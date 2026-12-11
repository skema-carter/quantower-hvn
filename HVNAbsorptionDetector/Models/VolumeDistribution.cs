using System;
using System.Collections.Generic;

namespace HVNAbsorptionDetector.Models
{
    /// <summary>
    /// Immutable dense volume-at-price array used as detector input.
    /// Bin i covers tick index <c>StartTick + i * StepTicks</c>.
    /// </summary>
    public sealed class VolumeDistribution
    {
        public static readonly VolumeDistribution Empty = new VolumeDistribution(0, 1, Array.Empty<double>());

        private readonly double[] volumes;

        public VolumeDistribution(long startTick, int stepTicks, IReadOnlyList<double> volumes)
        {
            if (stepTicks < 1)
                throw new ArgumentOutOfRangeException(nameof(stepTicks), stepTicks, "Step must be at least one tick.");
            if (volumes == null)
                throw new ArgumentNullException(nameof(volumes));

            StartTick = startTick;
            StepTicks = stepTicks;
            this.volumes = new double[volumes.Count];
            for (int i = 0; i < volumes.Count; i++)
            {
                double v = volumes[i];
                if (double.IsNaN(v) || double.IsInfinity(v) || v < 0)
                    throw new ArgumentException($"Volume at bin {i} is invalid ({v}).", nameof(volumes));
                this.volumes[i] = v;
            }
        }

        public long StartTick { get; }

        public int StepTicks { get; }

        public int Count => volumes.Length;

        public double this[int index] => volumes[index];

        public long EndTick => StartTick + (long)(Math.Max(0, Count - 1)) * StepTicks;

        public long TickAt(int index) => StartTick + (long)index * StepTicks;

        /// <summary>Bin index of a tick, or -1 when the tick is outside the range or not on the bin grid.</summary>
        public int IndexOf(long tick)
        {
            long offset = tick - StartTick;
            if (offset < 0 || offset % StepTicks != 0)
                return -1;

            long index = offset / StepTicks;
            return index < Count ? (int)index : -1;
        }

        public double VolumeAtTick(long tick)
        {
            int i = IndexOf(tick);
            return i < 0 ? 0.0 : volumes[i];
        }

        public double[] ToArray() => (double[])volumes.Clone();
    }
}
