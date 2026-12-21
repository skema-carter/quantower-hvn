using System;

namespace HVNAbsorptionDetector.Models
{
    /// <summary>
    /// Immutable snapshot of a High Volume Node zone. Every change made by the tracker produces a new
    /// instance (<c>with</c> expression), so a reference held by a consumer (e.g. a future absorption
    /// interaction) is never modified retroactively.
    /// </summary>
    /// <remarks>
    /// Temporal fields are UTC and always refer to <b>bar close times</b> of completed bars:
    /// a zone first detected after bar k closed has <see cref="CreatedAt"/> = close(k).
    /// </remarks>
    public sealed record HVNZone
    {
        /// <summary>Stable identifier, e.g. "S-00012" (session) or "R-00007" (rolling).</summary>
        public string Id { get; init; } = string.Empty;

        public ProfileType ProfileSource { get; init; }

        /// <summary>Trading-session identifier (trade date) for session zones; null for rolling zones.</summary>
        public string? SessionId { get; init; }

        /// <summary>
        /// Zone edges: drawn, and used by the absorption engine. With a fixed band these are the peak ± the band half-width;
        /// otherwise the node's extent (<see cref="NodeLowerTick"/>..<see cref="NodeUpperTick"/>).
        /// </summary>
        public long LowerTick { get; init; }
        public long UpperTick { get; init; }
        public long PeakTick { get; init; }

        /// <summary>The node's extent in the profile. Used to match the zone from one bar to the next.</summary>
        public long NodeLowerTick { get; init; }
        public long NodeUpperTick { get; init; }

        public double LowerPrice { get; init; }
        public double UpperPrice { get; init; }
        public double PeakPrice { get; init; }

        /// <summary>Sum of raw volume across all levels from LowerPrice to UpperPrice inclusive.</summary>
        public double TotalVolume { get; init; }

        /// <summary>Aggressive buy / sell volume over the same levels (0 when the profile has no bid/ask data).</summary>
        public double BuyVolume { get; init; }
        public double SellVolume { get; init; }

        /// <summary>Smoothed volume at the dominant peak.</summary>
        public double PeakVolume { get; init; }

        /// <summary>PeakVolume / LocalAverageVolume (see methodology).</summary>
        public double RelativeVolume { get; init; }

        /// <summary>(PeakVolume - SurroundingVolume) / max(SurroundingVolume, epsilon).</summary>
        public double Prominence { get; init; }

        /// <summary>Ranking score: RelativeVolume * (1 + ln(1 + Prominence)).</summary>
        public double Strength { get; init; }

        /// <summary>1 = strongest zone of its profile at the last update.</summary>
        public int Rank { get; init; }

        /// <summary>Close time of the completed bar after which the zone was first detected.</summary>
        public DateTime CreatedAt { get; init; }

        /// <summary>
        /// Open time of the earliest bar, in the profile the zone was first detected in, that traded inside the zone: where
        /// its volume began. Fixed at creation (never repainted). Display only; the zone is usable from EstablishedAt.
        /// </summary>
        public DateTime? VolumeStartUtc { get; init; }

        /// <summary>Close time of the completed bar whose profile last updated this zone.</summary>
        public DateTime LastUpdatedAt { get; init; }

        /// <summary>Close time of the bar at which the zone met the confirmation rule. Null while a candidate.</summary>
        public DateTime? EstablishedAt { get; init; }

        /// <summary>Time the zone stopped being tracked (no longer detected, or session ended). Null while active.</summary>
        public DateTime? RetiredAt { get; init; }

        public bool IsEstablished { get; init; }

        public bool IsActive { get; init; }

        /// <summary>
        /// True when the last update kept this established zone only through the hysteresis (keep) thresholds: it no longer
        /// meets the full detection thresholds, but its node is still there. False after any full detection.
        /// </summary>
        public bool IsHeld { get; init; }

        /// <summary>True while an interaction holds this zone; its boundaries are frozen.</summary>
        public bool IsLocked { get; init; }

        /// <summary>Incremented whenever boundaries or metrics change.</summary>
        public int Version { get; init; }

        public long WidthTicks => UpperTick - LowerTick + 1;

        /// <summary>
        /// True when the zone was established at or before <paramref name="timeUtc"/> and had not been retired
        /// by then. This is the only admissible test for "previously established HVN".
        /// </summary>
        public bool IsEstablishedAsOf(DateTime timeUtc)
            => IsEstablished
               && EstablishedAt.HasValue
               && EstablishedAt.Value <= timeUtc
               && (!RetiredAt.HasValue || RetiredAt.Value > timeUtc);

        public bool ContainsTick(long tick) => tick >= LowerTick && tick <= UpperTick;
    }
}
