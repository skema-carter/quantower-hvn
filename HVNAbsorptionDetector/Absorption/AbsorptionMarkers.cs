using System;
using System.Collections.Generic;

namespace HVNAbsorptionDetector.Absorption
{
    public enum AbsorptionMarkerState
    {
        Candidate = 0,
        Confirmed = 1,
        Expired = 2,
        Invalidated = 3,
    }

    /// <summary>What the chart shows for one absorption candidate (immutable).</summary>
    public sealed record AbsorptionMarker
    {
        public string CandidateSignalId { get; init; } = string.Empty;
        public AbsorptionSignalDirection Direction { get; init; }
        public DateTime CandidateTimeUtc { get; init; }
        public double CandidatePrice { get; init; }
        public double ZoneLowerPrice { get; init; }
        public double ZoneUpperPrice { get; init; }
        public double TotalVolume { get; init; }
        public double Delta { get; init; }
        public AbsorptionMarkerState State { get; init; }

        /// <summary>Confirmation / expiry / invalidation time; null while still a candidate.</summary>
        public DateTime? ResolvedTimeUtc { get; init; }

        /// <summary>Confirmation price (confirmed markers only).</summary>
        public double? ConfirmationPrice { get; init; }
    }

    /// <summary>What the chart shows for one rejection signal (immutable; a rejection never changes after it is emitted).</summary>
    public sealed record RejectionMarker
    {
        public string SignalId { get; init; } = string.Empty;
        public AbsorptionSignalDirection Direction { get; init; }
        public DateTime EntryTimeUtc { get; init; }
        public DateTime ExitTimeUtc { get; init; }
        public double EntryPrice { get; init; }
        public double ExitPrice { get; init; }
        public double ExtremePrice { get; init; }
        public long PenetrationTicks { get; init; }
        public double ZoneLowerPrice { get; init; }
        public double ZoneUpperPrice { get; init; }
        public double BuyVolume { get; init; }
        public double SellVolume { get; init; }
        public double Delta { get; init; }
        public double AggressiveVolumeIntoZone { get; init; }
    }

    /// <summary>
    /// Keeps the chart markers of recent absorption candidates up to date from the engine's events. Pure and
    /// single-threaded; bounded to <c>maxMarkers</c> (oldest dropped).
    /// </summary>
    public sealed class AbsorptionMarkerStore
    {
        private readonly List<AbsorptionMarker> markers = new List<AbsorptionMarker>();
        private readonly List<RejectionMarker> rejections = new List<RejectionMarker>();
        private readonly int maxMarkers;

        public AbsorptionMarkerStore(int maxMarkers = 500)
        {
            this.maxMarkers = Math.Max(1, maxMarkers);
        }

        public int Count => markers.Count;

        public int RejectionCount => rejections.Count;

        /// <summary>Applies one engine event. Returns true when the markers changed.</summary>
        public bool Apply(AbsorptionEvent e)
        {
            switch (e)
            {
                case AbsorptionCandidate c:
                    if (markers.Count >= maxMarkers)
                        markers.RemoveAt(0);
                    markers.Add(new AbsorptionMarker
                    {
                        CandidateSignalId = c.SignalId,
                        Direction = c.Direction,
                        CandidateTimeUtc = c.TimestampUtc,
                        CandidatePrice = c.ReferencePrice,
                        ZoneLowerPrice = c.ZoneLowerPrice,
                        ZoneUpperPrice = c.ZoneUpperPrice,
                        TotalVolume = c.TotalVolume,
                        Delta = c.Delta,
                        State = AbsorptionMarkerState.Candidate,
                    });
                    return true;

                case ConfirmedAbsorptionSignal x:
                    return Resolve(x.CandidateSignalId, m => m with
                    {
                        State = AbsorptionMarkerState.Confirmed,
                        ResolvedTimeUtc = x.TimestampUtc,
                        ConfirmationPrice = x.ConfirmationPrice,
                    });

                case AbsorptionCandidateClosed closed:
                    var state = closed.FinalState == AbsorptionInteractionState.Expired
                        ? AbsorptionMarkerState.Expired
                        : AbsorptionMarkerState.Invalidated;
                    return Resolve(closed.CandidateSignalId, m => m with { State = state, ResolvedTimeUtc = closed.TimestampUtc });

                case RejectionSignal r:
                    if (rejections.Count >= maxMarkers)
                        rejections.RemoveAt(0);
                    rejections.Add(new RejectionMarker
                    {
                        SignalId = r.SignalId,
                        Direction = r.Direction,
                        EntryTimeUtc = r.EntryTimeUtc,
                        ExitTimeUtc = r.TimestampUtc,
                        EntryPrice = r.EntryPrice,
                        ExitPrice = r.ExitPrice,
                        ExtremePrice = r.ExtremePrice,
                        PenetrationTicks = r.PenetrationTicks,
                        ZoneLowerPrice = r.ZoneLowerPrice,
                        ZoneUpperPrice = r.ZoneUpperPrice,
                        BuyVolume = r.BuyVolume,
                        SellVolume = r.SellVolume,
                        Delta = r.Delta,
                        AggressiveVolumeIntoZone = r.AggressiveVolumeIntoZone,
                    });
                    return true;

                default:
                    return false;
            }
        }

        public AbsorptionMarker[] Snapshot() => markers.ToArray();

        public RejectionMarker[] RejectionSnapshot() => rejections.ToArray();

        private bool Resolve(string candidateId, Func<AbsorptionMarker, AbsorptionMarker> update)
        {
            for (int i = markers.Count - 1; i >= 0; i--)
            {
                if (markers[i].CandidateSignalId != candidateId)
                    continue;
                if (markers[i].State != AbsorptionMarkerState.Candidate)
                    return false; // already resolved: never changes again
                markers[i] = update(markers[i]);
                return true;
            }

            return false;
        }
    }
}
