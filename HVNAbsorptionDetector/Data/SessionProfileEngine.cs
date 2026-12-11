using System;
using HVNAbsorptionDetector.Configuration;
using HVNAbsorptionDetector.Models;

namespace HVNAbsorptionDetector.Data
{
    public readonly struct SessionBarResult
    {
        public SessionBarResult(bool accepted, bool included, bool sessionReset, SessionWindow? session, SessionWindow? previousSession)
        {
            Accepted = accepted;
            Included = included;
            SessionReset = sessionReset;
            Session = session;
            PreviousSession = previousSession;
        }

        /// <summary>False when the bar was rejected as out of chronological order.</summary>
        public bool Accepted { get; }

        /// <summary>True when the bar fell inside a session and was added to the profile.</summary>
        public bool Included { get; }

        /// <summary>True when this bar started a new session and the previous session's profile was discarded.</summary>
        public bool SessionReset { get; }

        public SessionWindow? Session { get; }

        public SessionWindow? PreviousSession { get; }
    }

    /// <summary>
    /// Session volume profile. Bars are assigned to a session by their open time via an
    /// <see cref="ISessionSchedule"/>; the profile resets when the session changes. Bars outside
    /// any session (e.g. the CME maintenance break) are ignored.
    /// </summary>
    public sealed class SessionProfileEngine : VolumeProfileEngine
    {
        public SessionProfileEngine(double tickSize, ISessionSchedule schedule)
            : base(ProfileType.Session, tickSize)
        {
            Schedule = schedule ?? throw new ArgumentNullException(nameof(schedule));
        }

        public ISessionSchedule Schedule { get; }

        public SessionWindow? CurrentSession { get; private set; }

        public int SessionCount { get; private set; }

        public long? PocTick => Profile.PocTick;

        public SessionBarResult AddCompletedBar(ProfileBarData bar)
        {
            if (!AcceptChronological(bar))
                return new SessionBarResult(false, false, false, CurrentSession, null);

            if (!Schedule.TryGetSession(bar.OpenTimeUtc, out var session))
                return new SessionBarResult(true, false, false, CurrentSession, null);

            bool reset = false;
            SessionWindow? previous = null;
            if (!CurrentSession.HasValue || !CurrentSession.Value.Equals(session))
            {
                previous = CurrentSession;
                reset = previous.HasValue;
                Profile.Clear();
                CurrentSession = session;
                SessionCount++;
            }

            AddToProfile(bar);
            return new SessionBarResult(true, true, reset, session, previous);
        }

        public override void Reset()
        {
            base.Reset();
            CurrentSession = null;
            SessionCount = 0;
        }
    }
}
