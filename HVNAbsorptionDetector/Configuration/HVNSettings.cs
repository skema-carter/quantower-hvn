using System;

namespace HVNAbsorptionDetector.Configuration
{
    /// <summary>Local smoothing kernel applied to the volume distribution before peak detection.</summary>
    public enum SmoothingMethod
    {
        /// <summary>No smoothing; raw volume per level.</summary>
        None = 0,

        /// <summary>Uniform moving average over [i-r, i+r].</summary>
        Box = 1,

        /// <summary>Triangular weights (r + 1 - |k|) over [i-r, i+r].</summary>
        Triangular = 2,
    }

    /// <summary>
    /// All tunable parameters. Pure POCO (no Quantower types) so it can be used by tests and ported
    /// to research code. Distances are in ticks of the instrument.
    /// </summary>
    public sealed class HVNSettings
    {
        // ---- Session profile ----
        public bool SessionProfileEnabled { get; set; } = true;
        public SessionTemplate SessionTemplate { get; set; } = SessionTemplate.Auto;
        public TimeSpan CustomSessionStart { get; set; } = new TimeSpan(18, 0, 0);
        public TimeSpan CustomSessionEnd { get; set; } = new TimeSpan(17, 0, 0);
        public SessionTimeZone CustomSessionTimeZone { get; set; } = SessionTimeZone.NewYork;

        // ---- Rolling profile ----
        public bool RollingProfileEnabled { get; set; } = true;
        public int RollingLookbackBars { get; set; } = 200;

        // ---- HVN detection ----
        public SmoothingMethod SmoothingMethod { get; set; } = SmoothingMethod.Triangular;
        public int SmoothingRadiusTicks { get; set; } = 3;
        public double RelativeVolumeThreshold { get; set; } = 1.5;
        public double MinProminence { get; set; } = 0.30;

        /// <summary>
        /// Hysteresis. An ESTABLISHED zone that no longer meets RelativeVolumeThreshold / MinProminence stays active
        /// ("held") while its node still has relative volume at or above this value and prominence at or above
        /// <see cref="KeepMinProminence"/>. New zones always need the full thresholds. Equal to the create thresholds = off.
        /// </summary>
        public double KeepRelativeVolumeThreshold { get; set; } = 1.2;

        /// <summary>Hysteresis: prominence an established zone needs to stay active. See <see cref="KeepRelativeVolumeThreshold"/>.</summary>
        public double KeepMinProminence { get; set; } = 0.15;

        /// <summary>True when the keep thresholds are below the create thresholds.</summary>
        public bool HysteresisEnabled => KeepRelativeVolumeThreshold < RelativeVolumeThreshold || KeepMinProminence < MinProminence;
        public int MergeDistanceTicks { get; set; } = 2;
        public int MinZoneWidthTicks { get; set; } = 1;

        /// <summary>Half-width (ticks) of the neighbourhood used for LocalAverageVolume and SurroundingVolume.</summary>
        public int LocalWindowTicks { get; set; } = 20;

        /// <summary>Zone edge = Surrounding + fraction * (Peak - Surrounding). 0.5 = half-prominence width.</summary>
        public double BoundaryFraction { get; set; } = 0.5;

        /// <summary>Epsilon (volume units, i.e. contracts) used as the floor of denominators.</summary>
        public double VolumeEpsilon { get; set; } = 1.0;

        // ---- Zone lifecycle ----
        /// <summary>Consecutive completed-bar snapshots a zone must be detected in before it is established.</summary>
        public int ConfirmationBars { get; set; } = 3;

        /// <summary>Consecutive snapshots a zone may be missing before it is retired.</summary>
        public int RetirementBars { get; set; } = 3;

        /// <summary>Retired established zones kept in memory per profile source (oldest dropped first).</summary>
        public int MaxRetainedRetiredZones { get; set; } = 500;

        // ---- Display ----
        public int MaxDisplayedZones { get; set; } = 12;
        public bool ShowCandidateZones { get; set; }
        public bool ShowRetiredZones { get; set; } = true;
        public bool ShowLabels { get; set; } = true;
        public bool ShowStatus { get; set; } = true;

        public HVNSettings Clone() => (HVNSettings)MemberwiseClone();

        /// <summary>Returns a copy with every value clamped to a valid range.</summary>
        public HVNSettings Normalized()
        {
            var s = Clone();
            s.CustomSessionStart = NormalizeTimeOfDay(s.CustomSessionStart);
            s.CustomSessionEnd = NormalizeTimeOfDay(s.CustomSessionEnd);
            s.RollingLookbackBars = Clamp(s.RollingLookbackBars, 1, 100_000);
            s.SmoothingRadiusTicks = Clamp(s.SmoothingRadiusTicks, 0, 100);
            s.RelativeVolumeThreshold = ClampFinite(s.RelativeVolumeThreshold, 0.0, 1000.0, 1.5);
            s.MinProminence = ClampFinite(s.MinProminence, 0.0, 1000.0, 0.30);
            s.KeepRelativeVolumeThreshold = ClampFinite(s.KeepRelativeVolumeThreshold, 0.0, s.RelativeVolumeThreshold, Math.Min(1.2, s.RelativeVolumeThreshold));
            s.KeepMinProminence = ClampFinite(s.KeepMinProminence, 0.0, s.MinProminence, Math.Min(0.15, s.MinProminence));
            s.MergeDistanceTicks = Clamp(s.MergeDistanceTicks, 0, 1000);
            s.MinZoneWidthTicks = Clamp(s.MinZoneWidthTicks, 1, 1000);
            s.LocalWindowTicks = Clamp(s.LocalWindowTicks, 1, 10_000);
            s.BoundaryFraction = ClampFinite(s.BoundaryFraction, 0.0, 1.0, 0.5);
            s.VolumeEpsilon = ClampFinite(s.VolumeEpsilon, 1e-12, 1e12, 1.0);
            s.ConfirmationBars = Clamp(s.ConfirmationBars, 1, 10_000);
            s.RetirementBars = Clamp(s.RetirementBars, 1, 10_000);
            s.MaxRetainedRetiredZones = Clamp(s.MaxRetainedRetiredZones, 0, 100_000);
            s.MaxDisplayedZones = Clamp(s.MaxDisplayedZones, 0, 1000);
            return s;
        }

        /// <summary>Converts an HHMM integer (e.g. 1800) to a time of day; values are clamped to 00:00..23:59.</summary>
        public static TimeSpan FromHhmm(int hhmm)
        {
            if (hhmm < 0) hhmm = 0;
            int h = Math.Min(23, hhmm / 100);
            int m = Math.Min(59, hhmm % 100);
            return new TimeSpan(h, m, 0);
        }

        private static TimeSpan NormalizeTimeOfDay(TimeSpan t)
        {
            if (t < TimeSpan.Zero) return TimeSpan.Zero;
            if (t >= TimeSpan.FromDays(1)) return new TimeSpan(23, 59, 0);
            return t;
        }

        private static int Clamp(int v, int min, int max) => v < min ? min : (v > max ? max : v);

        private static double ClampFinite(double v, double min, double max, double fallback)
        {
            if (double.IsNaN(v) || double.IsInfinity(v)) return fallback;
            return v < min ? min : (v > max ? max : v);
        }
    }
}
