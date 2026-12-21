using System;
using System.Collections.Generic;
using System.Linq;
using HVNAbsorptionDetector.Configuration;
using HVNAbsorptionDetector.Data;
using HVNAbsorptionDetector.Models;

namespace HVNAbsorptionDetector.Detection
{
    /// <summary>A frozen zone snapshot handed to an interaction (absorption analysis in Task 002).</summary>
    public sealed class ZoneInteraction
    {
        internal ZoneInteraction(HVNZone zoneSnapshot, DateTime startedAtUtc)
        {
            ZoneSnapshot = zoneSnapshot;
            StartedAtUtc = startedAtUtc;
        }

        /// <summary>The zone exactly as it was when the interaction began. Immutable.</summary>
        public HVNZone ZoneSnapshot { get; }

        public DateTime StartedAtUtc { get; }
    }

    /// <summary>
    /// Turns per-bar detection results into HVN zones with stable identities and an explicit lifecycle:
    /// candidate -&gt; established -&gt; retired. Enforces the temporal rules for established HVNs.
    /// </summary>
    /// <remarks>
    /// Rules:
    /// <list type="bullet">
    /// <item>Updates must arrive in non-decreasing as-of time per source (out-of-order updates throw).</item>
    /// <item>A zone is established once it has been detected in <c>ConfirmationBars</c> consecutive
    /// snapshots; <c>EstablishedAt</c> is the as-of time (bar close) of the confirming snapshot, so it can
    /// never depend on a later bar.</item>
    /// <item>Identity: a detection continues an existing active zone of the same source if their tick
    /// ranges overlap (largest overlap wins; ties: nearest peak, then oldest zone).</item>
    /// <item>A zone missing for <c>RetirementBars</c> consecutive snapshots is retired. Candidates that are
    /// retired before being established are discarded.</item>
    /// <item>Locked zones (active interaction) are never modified or retired; updates are parked and
    /// applied when the interaction ends.</item>
    /// </list>
    /// </remarks>
    public sealed class HVNZoneTracker
    {
        private sealed class ZoneState
        {
            public ZoneState(HVNZone zone) { Zone = zone; }

            public HVNZone Zone;
            public int Hits;
            public int Misses;
            public DetectedZone? Pending;
            public DateTime PendingAsOf;
            public bool PendingHeld;
            public bool RetirePending;
            public DateTime RetirePendingAt;
        }

        private readonly HVNSettings settings;
        private readonly TickNormalizer normalizer;
        private readonly Dictionary<ProfileType, List<ZoneState>> active = new Dictionary<ProfileType, List<ZoneState>>
        {
            { ProfileType.Session, new List<ZoneState>() },
            { ProfileType.Rolling, new List<ZoneState>() },
        };
        private readonly Dictionary<ProfileType, List<HVNZone>> retired = new Dictionary<ProfileType, List<HVNZone>>
        {
            { ProfileType.Session, new List<HVNZone>() },
            { ProfileType.Rolling, new List<HVNZone>() },
        };
        private readonly Dictionary<ProfileType, DateTime> lastAsOf = new Dictionary<ProfileType, DateTime>();
        private readonly Dictionary<ProfileType, int> sequence = new Dictionary<ProfileType, int>
        {
            { ProfileType.Session, 0 },
            { ProfileType.Rolling, 0 },
        };

        /// <summary>
        /// Incremented on every change to any zone (update, retirement, interaction begin/end). Consumers such as the
        /// absorption engine compare it to a cached value instead of re-reading all zones on every trade.
        /// </summary>
        public long Revision { get; private set; }

        /// <summary>Number of updates in which an established zone was kept only by the hysteresis (keep) thresholds.</summary>
        public long HeldUpdates { get; private set; }

        public HVNZoneTracker(HVNSettings settings, TickNormalizer normalizer)
        {
            if (settings == null) throw new ArgumentNullException(nameof(settings));
            this.settings = settings.Normalized();
            this.normalizer = normalizer ?? throw new ArgumentNullException(nameof(normalizer));
        }

        /// <summary>Applies one detection snapshot computed from completed bars up to <paramref name="asOfUtc"/>.</summary>
        /// <param name="keepDetected">
        /// Optional hysteresis: the same profile detected at the (lower) keep thresholds. An ESTABLISHED zone that no full
        /// detection matched stays active ("held") when one of these overlaps it, so a node hovering around the threshold
        /// does not flicker. These detections never create zones, never make a candidate established, and are never used
        /// when they overlap a full detection (so a held zone cannot spread onto a neighbouring qualified node).
        /// </param>
        public void Update(ProfileType source, IReadOnlyList<DetectedZone> detected, DateTime asOfUtc, string? sessionId = null,
            IReadOnlyList<DetectedZone>? keepDetected = null)
        {
            if (detected == null) throw new ArgumentNullException(nameof(detected));
            CheckChronology(source, asOfUtc);

            var states = active[source];
            var matched = new bool[states.Count];
            var created = new List<ZoneState>();

            foreach (var d in detected.OrderBy(z => z.Rank == 0 ? int.MaxValue : z.Rank).ThenBy(z => z.LowerTick))
            {
                int best = -1;
                long bestOverlap = 0, bestDistance = long.MaxValue;
                for (int i = 0; i < states.Count; i++)
                {
                    if (matched[i] || states[i].RetirePending)
                        continue;

                    var z = states[i].Zone;
                    long overlap = Overlap(z.NodeLowerTick, z.NodeUpperTick, d.LowerTick, d.UpperTick); // node extents, not bands
                    if (overlap <= 0)
                        continue;

                    long distance = Math.Abs(z.PeakTick - d.PeakTick);
                    if (overlap > bestOverlap || (overlap == bestOverlap && distance < bestDistance))
                    {
                        best = i;
                        bestOverlap = overlap;
                        bestDistance = distance;
                    }
                }

                if (best >= 0)
                {
                    matched[best] = true;
                    Hit(states[best], d, asOfUtc);
                }
                else
                {
                    created.Add(Create(source, d, asOfUtc, sessionId));
                }
            }

            // Hysteresis: keep detections that do not overlap any full detection may hold an unmatched established zone.
            bool[]? keepUsed = null;
            if (keepDetected != null && keepDetected.Count > 0)
            {
                keepUsed = new bool[keepDetected.Count];
                for (int k = 0; k < keepDetected.Count; k++)
                {
                    foreach (var d in detected)
                    {
                        if (Overlap(keepDetected[k].LowerTick, keepDetected[k].UpperTick, d.LowerTick, d.UpperTick) > 0)
                        {
                            keepUsed[k] = true;
                            break;
                        }
                    }
                }
            }

            for (int i = 0; i < states.Count; i++)
            {
                if (matched[i])
                    continue;

                var st = states[i];
                if (keepUsed != null && st.Zone.IsEstablished && !st.RetirePending)
                {
                    int best = -1;
                    long bestOverlap = 0, bestDistance = long.MaxValue;
                    for (int k = 0; k < keepDetected!.Count; k++)
                    {
                        if (keepUsed[k])
                            continue;
                        long overlap = Overlap(st.Zone.NodeLowerTick, st.Zone.NodeUpperTick, keepDetected[k].LowerTick, keepDetected[k].UpperTick);
                        long distance = Math.Abs(st.Zone.PeakTick - keepDetected[k].PeakTick);
                        if (overlap > 0 && (overlap > bestOverlap || (overlap == bestOverlap && distance < bestDistance)))
                        {
                            best = k;
                            bestOverlap = overlap;
                            bestDistance = distance;
                        }
                    }

                    if (best >= 0)
                    {
                        keepUsed[best] = true;
                        HeldUpdates++;
                        Hit(st, keepDetected[best], asOfUtc, held: true);
                        continue;
                    }
                }

                Miss(st, asOfUtc);
            }

            states.AddRange(created);
            SweepRetired(source);
            Revision++;
        }

        /// <summary>Retires every zone of a source (e.g. at a session boundary). Locked zones retire when unlocked.</summary>
        public void RetireAll(ProfileType source, DateTime atUtc)
        {
            CheckChronology(source, atUtc);
            foreach (var st in active[source])
            {
                if (st.Zone.IsLocked)
                {
                    st.RetirePending = true;
                    st.RetirePendingAt = atUtc;
                }
                else
                {
                    Retire(st, atUtc);
                }
            }

            SweepRetired(source);
            Revision++;
        }

        /// <summary>
        /// Begins an interaction with an established zone and freezes it. Throws when the zone is not
        /// established as of <paramref name="interactionStartUtc"/> (no look-ahead), or already locked.
        /// </summary>
        public ZoneInteraction BeginInteraction(string zoneId, DateTime interactionStartUtc)
        {
            var st = FindActive(zoneId) ?? throw new InvalidOperationException($"Zone '{zoneId}' is not an active zone.");
            if (!st.Zone.IsEstablishedAsOf(interactionStartUtc))
                throw new InvalidOperationException(
                    $"Zone '{zoneId}' is not established as of {interactionStartUtc:O} (established at {st.Zone.EstablishedAt?.ToString("O") ?? "never"}).");
            if (st.Zone.IsLocked)
                throw new InvalidOperationException($"Zone '{zoneId}' already has an active interaction.");

            st.Zone = st.Zone with { IsLocked = true };
            Revision++;
            return new ZoneInteraction(st.Zone, interactionStartUtc);
        }

        /// <summary>Ends an interaction; parked updates (or a pending retirement) are applied now.</summary>
        public void EndInteraction(string zoneId, DateTime endUtc)
        {
            var st = FindActive(zoneId) ?? throw new InvalidOperationException($"Zone '{zoneId}' is not an active zone.");
            if (!st.Zone.IsLocked)
                throw new InvalidOperationException($"Zone '{zoneId}' has no active interaction.");

            st.Zone = st.Zone with { IsLocked = false };
            var source = st.Zone.ProfileSource;

            if (st.RetirePending)
            {
                Retire(st, st.RetirePendingAt > endUtc ? st.RetirePendingAt : endUtc);
            }
            else if (st.Pending != null)
            {
                ApplyDetection(st, st.Pending, st.PendingAsOf);
                st.Zone = st.Zone with { IsHeld = st.PendingHeld };
                st.Pending = null;
                if (st.Misses >= settings.RetirementBars)
                    Retire(st, endUtc);
            }
            else if (st.Misses >= settings.RetirementBars)
            {
                Retire(st, endUtc);
            }

            SweepRetired(source);
            Revision++;
        }

        /// <summary>
        /// True when <paramref name="zoneId"/> is an active zone whose retirement was deferred because it is locked by an
        /// interaction (e.g. a session reset happened during the interaction). Such a zone is logically retired.
        /// </summary>
        public bool IsRetirementPending(string zoneId) => FindActive(zoneId)?.RetirePending ?? false;

        public bool TryGetZone(string zoneId, out HVNZone zone)
        {
            var st = FindActive(zoneId);
            if (st != null)
            {
                zone = st.Zone;
                return true;
            }

            foreach (var list in retired.Values)
            {
                var z = list.FirstOrDefault(x => x.Id == zoneId);
                if (z != null)
                {
                    zone = z;
                    return true;
                }
            }

            zone = null!;
            return false;
        }

        /// <summary>Active zones (candidates and established) of one or both sources.</summary>
        public IReadOnlyList<HVNZone> GetActiveZones(ProfileType? source = null)
            => Sources(source).SelectMany(s => active[s]).Select(st => st.Zone).ToArray();

        public IReadOnlyList<HVNZone> GetRetiredZones(ProfileType? source = null)
            => Sources(source).SelectMany(s => retired[s]).ToArray();

        /// <summary>Copy of every tracked zone: active first (strongest first), then retired (newest first).</summary>
        public IReadOnlyList<HVNZone> Snapshot()
            => GetActiveZones().OrderBy(z => z.ProfileSource).ThenByDescending(z => z.Strength).ThenBy(z => z.Id, StringComparer.Ordinal)
                .Concat(GetRetiredZones().OrderByDescending(z => z.RetiredAt).ThenBy(z => z.Id, StringComparer.Ordinal))
                .ToArray();

        /// <summary>Zones that were established and not yet retired at <paramref name="timeUtc"/>.</summary>
        public IReadOnlyList<HVNZone> GetEstablishedZonesAsOf(DateTime timeUtc)
            => Snapshot().Where(z => z.IsEstablishedAsOf(timeUtc)).ToArray();

        private static IEnumerable<ProfileType> Sources(ProfileType? source)
            => source.HasValue ? new[] { source.Value } : new[] { ProfileType.Session, ProfileType.Rolling };

        private ZoneState? FindActive(string zoneId)
        {
            foreach (var list in active.Values)
            {
                foreach (var st in list)
                {
                    if (st.Zone.Id == zoneId)
                        return st;
                }
            }

            return null;
        }

        private void CheckChronology(ProfileType source, DateTime asOfUtc)
        {
            if (lastAsOf.TryGetValue(source, out var last) && asOfUtc < last)
                throw new InvalidOperationException(
                    $"{source} zone update at {asOfUtc:O} is earlier than the previous update at {last:O}; updates must be chronological.");
            lastAsOf[source] = asOfUtc;
        }

        private ZoneState Create(ProfileType source, DetectedZone d, DateTime asOfUtc, string? sessionId)
        {
            int seq = ++sequence[source];
            string id = (source == ProfileType.Session ? "S-" : "R-") + seq.ToString("D5", System.Globalization.CultureInfo.InvariantCulture);
            var zone = new HVNZone
            {
                Id = id,
                ProfileSource = source,
                SessionId = source == ProfileType.Session ? sessionId : null,
                CreatedAt = asOfUtc,
                VolumeStartUtc = d.VolumeStartUtc.HasValue && d.VolumeStartUtc.Value <= asOfUtc ? d.VolumeStartUtc : null,
                IsActive = true,
                Version = 0,
            };

            var st = new ZoneState(zone);
            ApplyDetection(st, d, asOfUtc);
            st.Zone = st.Zone with { Version = 1 };
            st.Hits = 1;
            Establish(st, asOfUtc);
            return st;
        }

        private void Hit(ZoneState st, DetectedZone d, DateTime asOfUtc, bool held = false)
        {
            st.Hits++;
            st.Misses = 0;

            if (st.Zone.IsLocked)
            {
                st.Pending = d;
                st.PendingAsOf = asOfUtc;
                st.PendingHeld = held;
                return;
            }

            ApplyDetection(st, d, asOfUtc);
            st.Zone = st.Zone with { IsHeld = held };
            Establish(st, asOfUtc);
        }

        private static long Overlap(long lower1, long upper1, long lower2, long upper2)
            => Math.Min(upper1, upper2) - Math.Max(lower1, lower2) + 1;

        private void Miss(ZoneState st, DateTime asOfUtc)
        {
            st.Misses++;
            if (!st.Zone.IsEstablished)
                st.Hits = 0; // confirmation requires consecutive detections

            if (st.Misses >= settings.RetirementBars && !st.Zone.IsLocked)
                Retire(st, asOfUtc);
        }

        private void Establish(ZoneState st, DateTime asOfUtc)
        {
            if (!st.Zone.IsEstablished && st.Hits >= settings.ConfirmationBars)
                st.Zone = st.Zone with { IsEstablished = true, EstablishedAt = asOfUtc };
        }

        private void ApplyDetection(ZoneState st, DetectedZone d, DateTime asOfUtc)
        {
            var z = st.Zone;
            long lower = d.BandLowerTick ?? d.LowerTick, upper = d.BandUpperTick ?? d.UpperTick;
            double total = d.BandVolume ?? d.TotalVolume;
            bool changed = z.LowerTick != lower || z.UpperTick != upper || z.PeakTick != d.PeakTick
                           || z.NodeLowerTick != d.LowerTick || z.NodeUpperTick != d.UpperTick
                           || !z.TotalVolume.Equals(total) || !z.BuyVolume.Equals(d.BandBuyVolume) || !z.SellVolume.Equals(d.BandSellVolume) || !z.RelativeVolume.Equals(d.RelativeVolume)
                           || !z.Prominence.Equals(d.Prominence) || z.Rank != d.Rank;

            st.Zone = z with
            {
                LowerTick = lower,
                UpperTick = upper,
                PeakTick = d.PeakTick,
                NodeLowerTick = d.LowerTick,
                NodeUpperTick = d.UpperTick,
                LowerPrice = normalizer.ToPrice(lower),
                UpperPrice = normalizer.ToPrice(upper),
                PeakPrice = normalizer.ToPrice(d.PeakTick),
                TotalVolume = total,
                BuyVolume = d.BandBuyVolume,
                SellVolume = d.BandSellVolume,
                PeakVolume = d.PeakVolume,
                RelativeVolume = d.RelativeVolume,
                Prominence = d.Prominence,
                Strength = d.Strength,
                Rank = d.Rank,
                LastUpdatedAt = asOfUtc,
                Version = changed ? z.Version + 1 : z.Version,
            };
        }

        private void Retire(ZoneState st, DateTime atUtc)
        {
            st.Zone = st.Zone with { IsActive = false, IsLocked = false, RetiredAt = atUtc };
            st.RetirePending = false;
        }

        private void SweepRetired(ProfileType source)
        {
            var states = active[source];
            var keep = new List<ZoneState>(states.Count);
            foreach (var st in states)
            {
                if (st.Zone.IsActive)
                {
                    keep.Add(st);
                    continue;
                }

                if (st.Zone.IsEstablished)
                    retired[source].Add(st.Zone); // un-established candidates are discarded
            }

            states.Clear();
            states.AddRange(keep);

            var r = retired[source];
            int excess = r.Count - settings.MaxRetainedRetiredZones;
            if (excess > 0)
                r.RemoveRange(0, excess);
        }
    }
}
