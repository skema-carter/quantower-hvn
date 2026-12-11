using System;
using System.Collections.Generic;
using HVNAbsorptionDetector.Models;

namespace HVNAbsorptionDetector.Data
{
    public readonly struct RollingBarResult
    {
        public RollingBarResult(bool accepted, int expiredBars)
        {
            Accepted = accepted;
            ExpiredBars = expiredBars;
        }

        public bool Accepted { get; }

        public int ExpiredBars { get; }
    }

    /// <summary>
    /// Rolling volume profile over the last <see cref="LookbackBars"/> completed bars. When a bar is
    /// added beyond the lookback, the oldest bar's exact level contributions are subtracted, and levels
    /// that drop to zero are removed. Owns its own <see cref="VolumeProfile"/>; it never shares state
    /// with the session engine.
    /// </summary>
    public sealed class RollingProfileEngine : VolumeProfileEngine
    {
        private readonly Queue<ProfileBarData> window = new Queue<ProfileBarData>();

        public RollingProfileEngine(double tickSize, int lookbackBars)
            : base(ProfileType.Rolling, tickSize)
        {
            if (lookbackBars < 1)
                throw new ArgumentOutOfRangeException(nameof(lookbackBars), lookbackBars, "Lookback must be at least one bar.");
            LookbackBars = lookbackBars;
        }

        public int LookbackBars { get; }

        public int WindowCount => window.Count;

        public RollingBarResult AddCompletedBar(ProfileBarData bar)
        {
            if (!AcceptChronological(bar))
                return new RollingBarResult(false, 0);

            window.Enqueue(bar);
            AddToProfile(bar);

            int expired = 0;
            while (window.Count > LookbackBars)
            {
                var oldest = window.Dequeue();
                RemoveFromProfile(oldest, window.Count > 0 ? window.Peek() : null);
                expired++;
            }

            return new RollingBarResult(true, expired);
        }

        public override void Reset()
        {
            base.Reset();
            window.Clear();
        }
    }
}
