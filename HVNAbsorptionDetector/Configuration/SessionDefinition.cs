using System;
using System.Globalization;

namespace HVNAbsorptionDetector.Configuration
{
    public enum SessionTemplate
    {
        /// <summary>Choose from the symbol root (ES/NQ/... equity index, GC/SI/... metals).</summary>
        Auto = 0,

        /// <summary>CME Globex equity index futures (ES, NQ, YM, RTY and micros): 18:00-17:00 New York.</summary>
        CmeGlobexEquityIndex = 1,

        /// <summary>CME/COMEX Globex metals (GC, SI, HG and micros): 18:00-17:00 New York.</summary>
        CmeGlobexMetals = 2,

        /// <summary>US cash-equity regular trading hours: 09:30-16:00 New York.</summary>
        UsEquityRth = 3,

        /// <summary>User-defined start/end/time zone.</summary>
        Custom = 4,
    }

    public enum SessionTimeZone
    {
        NewYork = 0,
        Chicago = 1,
        Utc = 2,
    }

    /// <summary>Source of session boundaries. Implement for exchange calendars, holidays, etc.</summary>
    public interface ISessionSchedule
    {
        string Name { get; }

        /// <summary>
        /// Returns the session that contains <paramref name="timeUtc"/> (bar open time), or false when the
        /// time falls outside any session (e.g. the daily CME maintenance break).
        /// </summary>
        bool TryGetSession(DateTime timeUtc, out SessionWindow session);
    }

    /// <summary>One trading session. Identified by its trade date (the date on which it ends).</summary>
    public readonly struct SessionWindow : IEquatable<SessionWindow>
    {
        public SessionWindow(DateTime tradeDate, DateTime startUtc, DateTime endUtc)
        {
            TradeDate = tradeDate.Date;
            StartUtc = DateTime.SpecifyKind(startUtc, DateTimeKind.Utc);
            EndUtc = DateTime.SpecifyKind(endUtc, DateTimeKind.Utc);
        }

        public DateTime TradeDate { get; }
        public DateTime StartUtc { get; }
        public DateTime EndUtc { get; }

        public string Id => TradeDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        public bool Equals(SessionWindow other)
            => TradeDate == other.TradeDate && StartUtc == other.StartUtc && EndUtc == other.EndUtc;

        public override bool Equals(object? obj) => obj is SessionWindow o && Equals(o);

        public override int GetHashCode() => HashCode.Combine(TradeDate, StartUtc, EndUtc);

        public override string ToString() => $"{Id} [{StartUtc:yyyy-MM-dd HH:mm}Z .. {EndUtc:yyyy-MM-dd HH:mm}Z)";
    }

    /// <summary>
    /// Daily session with a fixed local start/end time in a given time zone (DST-aware).
    /// Start &gt; End means the session crosses midnight (e.g. Globex 18:00 -&gt; 17:00); its trade date is
    /// the day on which it ends. Start == End means a 24-hour session. Membership is [start, end).
    /// </summary>
    public sealed class SessionDefinition : ISessionSchedule
    {
        public SessionDefinition(string name, TimeZoneInfo timeZone, TimeSpan start, TimeSpan end)
        {
            if (start < TimeSpan.Zero || start >= TimeSpan.FromDays(1))
                throw new ArgumentOutOfRangeException(nameof(start), start, "Session start must be a time of day.");
            if (end < TimeSpan.Zero || end >= TimeSpan.FromDays(1))
                throw new ArgumentOutOfRangeException(nameof(end), end, "Session end must be a time of day.");

            Name = name ?? throw new ArgumentNullException(nameof(name));
            TimeZone = timeZone ?? throw new ArgumentNullException(nameof(timeZone));
            Start = start;
            End = end;
        }

        public string Name { get; }
        public TimeZoneInfo TimeZone { get; }
        public TimeSpan Start { get; }
        public TimeSpan End { get; }

        public bool TryGetSession(DateTime timeUtc, out SessionWindow session)
        {
            DateTime utc = timeUtc.Kind == DateTimeKind.Local
                ? timeUtc.ToUniversalTime()
                : DateTime.SpecifyKind(timeUtc, DateTimeKind.Utc);
            DateTime local = TimeZoneInfo.ConvertTimeFromUtc(utc, TimeZone);
            TimeSpan tod = local.TimeOfDay;
            DateTime date = local.Date;

            DateTime startLocal, endLocal, tradeDate;
            if (Start < End)
            {
                if (tod < Start || tod >= End)
                {
                    session = default;
                    return false;
                }

                startLocal = date + Start;
                endLocal = date + End;
                tradeDate = date;
            }
            else if (Start > End)
            {
                if (tod >= Start)
                {
                    startLocal = date + Start;
                    endLocal = date.AddDays(1) + End;
                    tradeDate = date.AddDays(1);
                }
                else if (tod < End)
                {
                    startLocal = date.AddDays(-1) + Start;
                    endLocal = date + End;
                    tradeDate = date;
                }
                else
                {
                    session = default;
                    return false;
                }
            }
            else
            {
                startLocal = tod >= Start ? date + Start : date.AddDays(-1) + Start;
                endLocal = startLocal.AddDays(1);
                tradeDate = Start == TimeSpan.Zero ? startLocal.Date : endLocal.Date;
            }

            session = new SessionWindow(tradeDate, LocalToUtc(startLocal), LocalToUtc(endLocal));
            return true;
        }

        private DateTime LocalToUtc(DateTime local)
        {
            local = DateTime.SpecifyKind(local, DateTimeKind.Unspecified);
            if (TimeZone.IsInvalidTime(local))
                local = local.AddHours(1); // skipped by a DST jump: use the first valid instant after it
            return TimeZoneInfo.ConvertTimeToUtc(local, TimeZone);
        }

        public override string ToString() => Name;
    }

    /// <summary>Session presets. Add new instruments here rather than in the profile engine.</summary>
    public static class SessionTemplates
    {
        private static readonly TimeSpan GlobexOpen = new TimeSpan(18, 0, 0);
        private static readonly TimeSpan GlobexClose = new TimeSpan(17, 0, 0);

        public static SessionDefinition CmeGlobexEquityIndex()
            => new SessionDefinition("CME Globex equity index (ES/NQ) 18:00-17:00 ET", ResolveTimeZone(SessionTimeZone.NewYork), GlobexOpen, GlobexClose);

        public static SessionDefinition CmeGlobexMetals()
            => new SessionDefinition("CME Globex metals (GC) 18:00-17:00 ET", ResolveTimeZone(SessionTimeZone.NewYork), GlobexOpen, GlobexClose);

        public static SessionDefinition UsEquityRth()
            => new SessionDefinition("US equity RTH 09:30-16:00 ET", ResolveTimeZone(SessionTimeZone.NewYork), new TimeSpan(9, 30, 0), new TimeSpan(16, 0, 0));

        public static SessionDefinition Custom(TimeSpan start, TimeSpan end, SessionTimeZone zone)
            => new SessionDefinition(
                $"Custom {start:hh\\:mm}-{end:hh\\:mm} {zone}",
                ResolveTimeZone(zone), start, end);

        /// <summary>Maps a futures root symbol to a template. Unknown roots fall back to the equity-index session.</summary>
        public static SessionTemplate TemplateForRoot(string? root)
        {
            string r = (root ?? string.Empty).Trim().ToUpperInvariant();
            switch (r)
            {
                case "GC":
                case "MGC":
                case "SI":
                case "SIL":
                case "HG":
                case "MHG":
                case "PL":
                case "PA":
                    return SessionTemplate.CmeGlobexMetals;
                default:
                    return SessionTemplate.CmeGlobexEquityIndex;
            }
        }

        public static SessionDefinition Create(HVNSettings settings, string? symbolRoot)
        {
            if (settings == null) throw new ArgumentNullException(nameof(settings));

            var template = settings.SessionTemplate == SessionTemplate.Auto
                ? TemplateForRoot(symbolRoot)
                : settings.SessionTemplate;

            switch (template)
            {
                case SessionTemplate.CmeGlobexMetals: return CmeGlobexMetals();
                case SessionTemplate.UsEquityRth: return UsEquityRth();
                case SessionTemplate.Custom: return Custom(settings.CustomSessionStart, settings.CustomSessionEnd, settings.CustomSessionTimeZone);
                default: return CmeGlobexEquityIndex();
            }
        }

        public static TimeZoneInfo ResolveTimeZone(SessionTimeZone zone)
        {
            switch (zone)
            {
                case SessionTimeZone.Chicago: return FindZone("America/Chicago", "Central Standard Time");
                case SessionTimeZone.Utc: return TimeZoneInfo.Utc;
                default: return FindZone("America/New_York", "Eastern Standard Time");
            }
        }

        private static TimeZoneInfo FindZone(string ianaId, string windowsId)
        {
            try
            {
                return TimeZoneInfo.FindSystemTimeZoneById(ianaId);
            }
            catch (Exception ex) when (ex is TimeZoneNotFoundException || ex is InvalidTimeZoneException)
            {
                return TimeZoneInfo.FindSystemTimeZoneById(windowsId);
            }
        }
    }
}
