using System;
using System.Collections.Generic;
using HVNAbsorptionDetector.Configuration;

namespace HVNAbsorptionDetector.Absorption
{
    public enum CandidateOutcome
    {
        Confirmed = 0,
        Invalidated = 1,
        Expired = 2,
    }

    /// <summary>How a tracked candidate was resolved. Turned into events by <see cref="AbsorptionEngine"/>.</summary>
    public readonly struct CandidateResolution
    {
        public CandidateResolution(AbsorptionCandidate candidate, CandidateOutcome outcome, AbsorptionCloseReason reason,
            DateTime timeUtc, long tick, bool byCompletedBar, long distanceFromZoneTicks, string detail)
        {
            Candidate = candidate;
            Outcome = outcome;
            Reason = reason;
            TimeUtc = timeUtc;
            Tick = tick;
            ByCompletedBar = byCompletedBar;
            DistanceFromZoneTicks = distanceFromZoneTicks;
            Detail = detail;
        }

        public AbsorptionCandidate Candidate { get; }
        public CandidateOutcome Outcome { get; }
        public AbsorptionCloseReason Reason { get; }
        public DateTime TimeUtc { get; }
        public long Tick { get; }
        public bool ByCompletedBar { get; }
        public long DistanceFromZoneTicks { get; }
        public string Detail { get; }
    }

    /// <summary>
    /// Watches early candidates and resolves each exactly once: confirmed, invalidated or expired.
    /// </summary>
    /// <remarks>
    /// <list type="bullet">
    /// <item>Only tracked candidates can be confirmed, so a confirmation can never precede its candidate.</item>
    /// <item>A candidate is removed when it is resolved, so it can never be confirmed twice. Tracking an already-tracked
    /// (or older) candidate throws.</item>
    /// <item>Only prices at or after the candidate's timestamp are considered. Completed bars must close strictly after
    /// the candidate and before its deadline.</item>
    /// <item>Bullish: confirmed when price reaches ConfirmationDistanceTicks above the zone's upper boundary; invalidated
    /// when it trades MaxOppositeMoveTicks (at least 1) below the lower boundary. Bearish mirrors this.</item>
    /// <item>Expired when <c>now ≥ candidate time + MaxCandidateLifetime</c>; the expiry is stamped at that deadline.</item>
    /// <item>Invalidation always uses trade prices. Confirmation uses trade prices, or only completed-bar closes when
    /// <c>CompletedBarConfirmation</c> is on.</item>
    /// </list>
    /// </remarks>
    public sealed class AbsorptionConfirmationEngine
    {
        private readonly List<AbsorptionCandidate> pending = new List<AbsorptionCandidate>();
        private readonly List<int> resolvedIndexes = new List<int>();
        private long highestTrackedSequence;

        public AbsorptionConfirmationEngine(AbsorptionDetectorSettings settings)
        {
            if (settings == null) throw new ArgumentNullException(nameof(settings));
            Settings = settings.Normalized();
        }

        public AbsorptionDetectorSettings Settings { get; }

        public int PendingCount => pending.Count;

        public bool IsPending(string candidateSignalId)
        {
            foreach (var c in pending)
            {
                if (c.SignalId == candidateSignalId)
                    return true;
            }

            return false;
        }

        /// <summary>Starts watching a new candidate. Candidates must be tracked in emission order, each once.</summary>
        public void Track(AbsorptionCandidate candidate)
        {
            if (candidate == null) throw new ArgumentNullException(nameof(candidate));
            if (candidate.EventSequence <= highestTrackedSequence)
                throw new InvalidOperationException($"Candidate {candidate.SignalId} (event {candidate.EventSequence}) was already tracked or is older than a tracked candidate.");

            highestTrackedSequence = candidate.EventSequence;
            pending.Add(candidate);
        }

        /// <summary>Evaluates a trade price against every pending candidate (confirmation and invalidation).</summary>
        public void OnPrice(long tick, DateTime timeUtc, List<CandidateResolution> output)
        {
            if (output == null) throw new ArgumentNullException(nameof(output));
            resolvedIndexes.Clear();

            for (int i = 0; i < pending.Count; i++)
            {
                var c = pending[i];
                if (timeUtc < c.TimestampUtc)
                    continue;

                bool bullish = c.Direction == AbsorptionSignalDirection.Bullish;
                long opposite = bullish ? c.ZoneLowerTick - tick : tick - c.ZoneUpperTick;
                if (opposite > 0 && opposite >= Settings.MaxOppositeMoveTicks)
                {
                    output.Add(new CandidateResolution(c, CandidateOutcome.Invalidated, AbsorptionCloseReason.OppositeBreak, timeUtc, tick, false, 0,
                        $"price traded {opposite} tick(s) {(bullish ? "below the lower" : "above the upper")} zone boundary (limit {Settings.MaxOppositeMoveTicks})"));
                    resolvedIndexes.Add(i);
                    continue;
                }

                if (Settings.CompletedBarConfirmation)
                    continue;

                long away = bullish ? tick - c.ZoneUpperTick : c.ZoneLowerTick - tick;
                if (away >= Settings.ConfirmationDistanceTicks)
                {
                    output.Add(new CandidateResolution(c, CandidateOutcome.Confirmed, AbsorptionCloseReason.Confirmed, timeUtc, tick, false, away,
                        $"price traded {away} tick(s) {(bullish ? "above the upper" : "below the lower")} zone boundary"));
                    resolvedIndexes.Add(i);
                }
            }

            RemoveResolved();
        }

        /// <summary>Completed-bar confirmation (only when <c>CompletedBarConfirmation</c> is on).</summary>
        public void OnCompletedBar(DateTime closeTimeUtc, long closeTick, List<CandidateResolution> output)
        {
            if (output == null) throw new ArgumentNullException(nameof(output));
            if (!Settings.CompletedBarConfirmation)
                return;

            resolvedIndexes.Clear();
            for (int i = 0; i < pending.Count; i++)
            {
                var c = pending[i];
                if (closeTimeUtc <= c.TimestampUtc || closeTimeUtc >= c.TimestampUtc + Settings.MaxCandidateLifetime)
                    continue; // the bar must close after the candidate and within its lifetime

                bool bullish = c.Direction == AbsorptionSignalDirection.Bullish;
                long away = bullish ? closeTick - c.ZoneUpperTick : c.ZoneLowerTick - closeTick;
                if (away >= Settings.ConfirmationDistanceTicks)
                {
                    output.Add(new CandidateResolution(c, CandidateOutcome.Confirmed, AbsorptionCloseReason.Confirmed, closeTimeUtc, closeTick, true, away,
                        $"completed bar closed {away} tick(s) {(bullish ? "above the upper" : "below the lower")} zone boundary"));
                    resolvedIndexes.Add(i);
                }
            }

            RemoveResolved();
        }

        /// <summary>Expires candidates whose lifetime has elapsed at <paramref name="nowUtc"/>.</summary>
        public void Expire(DateTime nowUtc, List<CandidateResolution> output)
        {
            if (output == null) throw new ArgumentNullException(nameof(output));
            resolvedIndexes.Clear();

            for (int i = 0; i < pending.Count; i++)
            {
                var c = pending[i];
                DateTime deadline = c.TimestampUtc + Settings.MaxCandidateLifetime;
                if (nowUtc >= deadline)
                {
                    output.Add(new CandidateResolution(c, CandidateOutcome.Expired, AbsorptionCloseReason.CandidateExpired, deadline, c.ReferenceTick, false, 0,
                        $"not confirmed within {Settings.MaxCandidateLifetime.TotalSeconds:0.#} s"));
                    resolvedIndexes.Add(i);
                }
            }

            RemoveResolved();
        }

        /// <summary>Invalidates one pending candidate for an external reason (zone retired, data quality). False if not pending.</summary>
        public bool Invalidate(string candidateSignalId, AbsorptionCloseReason reason, string detail, long tick, DateTime timeUtc, List<CandidateResolution> output)
        {
            if (output == null) throw new ArgumentNullException(nameof(output));
            for (int i = 0; i < pending.Count; i++)
            {
                if (pending[i].SignalId != candidateSignalId)
                    continue;

                output.Add(new CandidateResolution(pending[i], CandidateOutcome.Invalidated, reason, timeUtc, tick, false, 0, detail));
                pending.RemoveAt(i);
                return true;
            }

            return false;
        }

        private void RemoveResolved()
        {
            for (int k = resolvedIndexes.Count - 1; k >= 0; k--)
                pending.RemoveAt(resolvedIndexes[k]);
            resolvedIndexes.Clear();
        }
    }
}
