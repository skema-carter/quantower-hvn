using System;
using System.Collections.Generic;
using HVNAbsorptionDetector.Configuration;
using HVNAbsorptionDetector.Data;
using HVNAbsorptionDetector.Models;

namespace HVNAbsorptionDetector.Detection
{
    /// <summary>
    /// Platform-independent orchestration: completed bar -&gt; session/rolling profiles -&gt; detection -&gt;
    /// zone tracker. The Quantower indicator calls <see cref="ProcessCompletedBar"/> for historical bars
    /// (replay) and live bars alike, so both follow exactly the same temporal rules.
    /// </summary>
    public sealed class HVNPipeline
    {
        private DateTime? lastSessionUpdateUtc;

        public HVNPipeline(HVNSettings settings, TickNormalizer normalizer, ISessionSchedule sessionSchedule)
        {
            if (settings == null) throw new ArgumentNullException(nameof(settings));
            if (normalizer == null) throw new ArgumentNullException(nameof(normalizer));
            if (sessionSchedule == null) throw new ArgumentNullException(nameof(sessionSchedule));

            Settings = settings.Normalized();
            Normalizer = normalizer;
            Detector = new HVNDetector(Settings);
            Tracker = new HVNZoneTracker(Settings, normalizer);

            if (Settings.SessionProfileEnabled)
                Session = new SessionProfileEngine(normalizer.TickSize, sessionSchedule);
            if (Settings.RollingProfileEnabled)
                Rolling = new RollingProfileEngine(normalizer.TickSize, Settings.RollingLookbackBars);
        }

        public HVNSettings Settings { get; }
        public TickNormalizer Normalizer { get; }
        public HVNDetector Detector { get; }
        public HVNZoneTracker Tracker { get; }
        public SessionProfileEngine? Session { get; }
        public RollingProfileEngine? Rolling { get; }

        public DetectionResult? LastSessionDetection { get; private set; }
        public DetectionResult? LastRollingDetection { get; private set; }

        public DateTime? LastProcessedOpenUtc { get; private set; }
        public DateTime? LastProcessedCloseUtc { get; private set; }
        public int ProcessedBars { get; private set; }

        /// <summary>
        /// Processes one COMPLETED bar. Returns false (and changes nothing) if the bar is not strictly
        /// newer than the previous one.
        /// </summary>
        public bool ProcessCompletedBar(ProfileBarData bar)
        {
            if (bar == null) throw new ArgumentNullException(nameof(bar));
            if (LastProcessedOpenUtc.HasValue && bar.OpenTimeUtc <= LastProcessedOpenUtc.Value)
                return false;

            DateTime asOf = bar.CloseTimeUtc;
            if (LastProcessedCloseUtc.HasValue && asOf < LastProcessedCloseUtc.Value)
                return false;

            LastProcessedOpenUtc = bar.OpenTimeUtc;
            LastProcessedCloseUtc = asOf;
            ProcessedBars++;

            if (Session != null)
            {
                var r = Session.AddCompletedBar(bar);
                if (r.SessionReset && r.Session.HasValue)
                {
                    // Previous-session zones stay visible until the new session starts. Never earlier
                    // than the last session update, so the tracker's chronology is preserved.
                    DateTime retireAt = r.Session.Value.StartUtc;
                    if (lastSessionUpdateUtc.HasValue && retireAt < lastSessionUpdateUtc.Value)
                        retireAt = lastSessionUpdateUtc.Value;
                    Tracker.RetireAll(ProfileType.Session, retireAt);
                    lastSessionUpdateUtc = retireAt;
                }

                if (r.Included)
                {
                    LastSessionDetection = Detector.Detect(Session.Profile.ToDistribution());
                    Tracker.Update(ProfileType.Session, WithVolumeStart(LastSessionDetection.Zones, Session.Profile), asOf, r.Session?.Id);
                    lastSessionUpdateUtc = asOf;
                }
            }

            if (Rolling != null)
            {
                Rolling.AddCompletedBar(bar);
                LastRollingDetection = Detector.Detect(Rolling.Profile.ToDistribution());
                Tracker.Update(ProfileType.Rolling, WithVolumeStart(LastRollingDetection.Zones, Rolling.Profile), asOf);
            }

            return true;
        }

        /// <summary>Adds each zone's volume start: the first bar of the profile that traded inside it.</summary>
        private static IReadOnlyList<DetectedZone> WithVolumeStart(IReadOnlyList<DetectedZone> zones, VolumeProfile profile)
        {
            if (zones.Count == 0)
                return zones;
            var result = new DetectedZone[zones.Count];
            for (int i = 0; i < zones.Count; i++)
                result[i] = zones[i] with { VolumeStartUtc = profile.FirstTradedUtc(zones[i].LowerTick, zones[i].UpperTick) };
            return result;
        }
    }
}
