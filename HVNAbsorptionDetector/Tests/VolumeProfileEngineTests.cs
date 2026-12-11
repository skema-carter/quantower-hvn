using System;
using System.Linq;
using HVNAbsorptionDetector.Configuration;
using HVNAbsorptionDetector.Data;
using HVNAbsorptionDetector.Models;
using Xunit;
using static HVNAbsorptionDetector.Tests.TestData;

namespace HVNAbsorptionDetector.Tests
{
    public class VolumeProfileEngineTests
    {
        private static readonly DateTime T0 = Utc(2026, 12, 10, 15, 0);

        // ---------- Aggregation at identical prices ----------

        [Fact]
        public void AggregatesVolumeAtIdenticalPricesAcrossBars()
        {
            var engine = new RollingProfileEngine(EsTickSize, 10);
            engine.AddCompletedBar(Bar(T0, (5000.00, 10), (5000.25, 4)));
            engine.AddCompletedBar(Bar(T0.AddMinutes(1), (5000.00, 15), (4999.75, 6)));

            var p = engine.Profile;
            Assert.Equal(3, p.LevelCount);
            Assert.Equal(25.0, p.Levels[Es.ToTick(5000.00)].Total, 9);
            Assert.Equal(4.0, p.Levels[Es.ToTick(5000.25)].Total, 9);
            Assert.Equal(6.0, p.Levels[Es.ToTick(4999.75)].Total, 9);
            Assert.Equal(35.0, p.TotalVolume, 9);
            Assert.Equal(2, p.BarCount);
        }

        [Fact]
        public void MergesLevelsThatNormalizeToTheSameTickWithinOneBar()
        {
            var bar = Bar(T0, (5000.00, 10), (5000.0000000001, 5), (4999.9999999999, 2));

            var level = Assert.Single(bar.Levels);
            Assert.Equal(20000L, level.Tick);
            Assert.Equal(17.0, level.Volume.Total, 9);
            Assert.Equal(0, bar.OffGridLevelCount);
        }

        // ---------- Tick normalization ----------

        [Fact]
        public void NormalizesPricesToIntegerTicks()
        {
            Assert.Equal(20000L, Es.ToTick(5000.00));
            Assert.Equal(20001L, Es.ToTick(5000.25));
            Assert.Equal(19999L, Es.ToTick(4999.75));
            Assert.Equal(20001L, Es.ToTick(5000.25000000001));
            Assert.Equal(20001L, Es.ToTick(5000.2499999999));
            Assert.Equal(5000.25, Es.ToPrice(20001));
            Assert.Equal(2, Es.PriceDecimals);

            var gc = new TickNormalizer(0.1);
            Assert.Equal(20001L, gc.ToTick(2000.1));
            Assert.Equal(20001L, gc.ToTick(2000.1000000002));
            Assert.Equal(2000.1, gc.ToPrice(20001));
            Assert.Equal(1, gc.PriceDecimals);
            Assert.True(gc.IsOnGrid(2000.3));
        }

        [Fact]
        public void CountsAndRoundsOffGridPrices()
        {
            var bar = Bar(T0, (5000.10, 3), (5000.00, 1));

            Assert.Equal(1, bar.OffGridLevelCount);
            var level = Assert.Single(bar.Levels); // 5000.10 rounds to 5000.00 (tick 20000)
            Assert.Equal(20000L, level.Tick);
            Assert.Equal(4.0, level.Volume.Total, 9);
        }

        [Fact]
        public void RejectsInvalidTickSize()
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => new TickNormalizer(0));
            Assert.Throws<ArgumentOutOfRangeException>(() => new TickNormalizer(-0.25));
            Assert.Throws<ArgumentOutOfRangeException>(() => new TickNormalizer(double.NaN));
        }

        // ---------- Session reset ----------

        [Fact]
        public void SessionResetsAtGlobexBoundaryAndSkipsMaintenanceBreak()
        {
            var engine = new SessionProfileEngine(EsTickSize, SessionTemplates.CmeGlobexEquityIndex());

            // December: New York = UTC-5. 15:00 ET, 16:59 ET, 17:30 ET (break), 18:01 ET (new session)
            var r1 = engine.AddCompletedBar(Bar(Utc(2026, 12, 9, 20, 0), (5000.00, 10)));
            var r2 = engine.AddCompletedBar(Bar(Utc(2026, 12, 9, 21, 59), (5001.00, 20)));
            var r3 = engine.AddCompletedBar(Bar(Utc(2026, 12, 9, 22, 30), (5002.00, 99)));
            var r4 = engine.AddCompletedBar(Bar(Utc(2026, 12, 9, 23, 1), (5003.00, 7)));

            Assert.True(r1.Included);
            Assert.False(r1.SessionReset);
            Assert.Equal("2026-12-09", r1.Session!.Value.Id);
            Assert.True(r2.Included);
            Assert.False(r3.Included); // maintenance break 17:00-18:00 ET
            Assert.False(r3.SessionReset);

            Assert.True(r4.Included);
            Assert.True(r4.SessionReset);
            Assert.Equal("2026-12-09", r4.PreviousSession!.Value.Id);
            Assert.Equal("2026-12-10", r4.Session!.Value.Id);
            Assert.Equal(Utc(2026, 12, 9, 23, 0), r4.Session.Value.StartUtc);

            var p = engine.Profile;
            Assert.Equal(1, p.LevelCount);
            Assert.Equal(7.0, p.TotalVolume, 9);
            Assert.Equal(1, p.BarCount);
            Assert.Equal(Es.ToTick(5003.00), p.PocTick);
        }

        [Fact]
        public void SessionScheduleFollowsDaylightSavingTime()
        {
            var es = SessionTemplates.CmeGlobexEquityIndex();

            // July: New York = UTC-4, so 18:00 ET = 22:00Z
            Assert.True(es.TryGetSession(Utc(2026, 7, 14, 22, 0), out var evening));
            Assert.Equal("2026-07-15", evening.Id);
            Assert.Equal(Utc(2026, 7, 14, 22, 0), evening.StartUtc);
            Assert.Equal(Utc(2026, 7, 15, 21, 0), evening.EndUtc);

            Assert.True(es.TryGetSession(Utc(2026, 7, 14, 20, 59), out var afternoon)); // 16:59 EDT
            Assert.Equal("2026-07-14", afternoon.Id);

            Assert.False(es.TryGetSession(Utc(2026, 7, 14, 21, 30), out _)); // 17:30 EDT break
        }

        [Fact]
        public void RthTemplateExcludesOvernightBars()
        {
            var rth = SessionTemplates.UsEquityRth();
            Assert.False(rth.TryGetSession(Utc(2026, 12, 10, 14, 29), out _)); // 09:29 ET
            Assert.True(rth.TryGetSession(Utc(2026, 12, 10, 14, 30), out var s)); // 09:30 ET
            Assert.Equal("2026-12-10", s.Id);
            Assert.False(rth.TryGetSession(Utc(2026, 12, 10, 21, 0), out _)); // 16:00 ET (end exclusive)
        }

        [Fact]
        public void AutoTemplateUsesSymbolRoot()
        {
            Assert.Equal(SessionTemplate.CmeGlobexEquityIndex, SessionTemplates.TemplateForRoot("ES"));
            Assert.Equal(SessionTemplate.CmeGlobexEquityIndex, SessionTemplates.TemplateForRoot("NQ"));
            Assert.Equal(SessionTemplate.CmeGlobexMetals, SessionTemplates.TemplateForRoot("GC"));
            var custom = SessionTemplates.Create(Settings(s =>
            {
                s.SessionTemplate = SessionTemplate.Custom;
                s.CustomSessionStart = HVNSettings.FromHhmm(830);
                s.CustomSessionEnd = HVNSettings.FromHhmm(1515);
                s.CustomSessionTimeZone = SessionTimeZone.Chicago;
            }), "ES");
            Assert.True(custom.TryGetSession(Utc(2026, 12, 10, 14, 30), out _));   // 08:30 CT
            Assert.False(custom.TryGetSession(Utc(2026, 12, 10, 21, 15), out _));  // 15:15 CT (exclusive)
        }

        // ---------- Rolling window expiration ----------

        [Fact]
        public void RollingWindowExpiresOldestBars()
        {
            var engine = new RollingProfileEngine(EsTickSize, 3);
            RollingBarResult last = default;
            for (int k = 0; k < 5; k++)
                last = engine.AddCompletedBar(Bar(T0.AddMinutes(k), (5000.00 + k, 10)));

            var p = engine.Profile;
            Assert.Equal(1, last.ExpiredBars);
            Assert.Equal(3, p.BarCount);
            Assert.Equal(3, p.LevelCount);
            Assert.Equal(30.0, p.TotalVolume, 9);
            Assert.False(p.TryGetLevel(Es.ToTick(5000.00), out _)); // expired level removed, not left at zero
            Assert.False(p.TryGetLevel(Es.ToTick(5001.00), out _));
            Assert.True(p.TryGetLevel(Es.ToTick(5004.00), out _));
            Assert.Equal(T0.AddMinutes(2), p.FirstBarOpenUtc);
            Assert.True(p.TryGetRange(out long lo, out long hi));
            Assert.Equal(Es.ToTick(5002.00), lo);
            Assert.Equal(Es.ToTick(5004.00), hi);
        }

        [Fact]
        public void RollingWindowSubtractsSharedLevelsExactly()
        {
            var engine = new RollingProfileEngine(EsTickSize, 2);
            engine.AddCompletedBar(Bar(T0, (5000.00, 10)));
            engine.AddCompletedBar(Bar(T0.AddMinutes(1), (5000.00, 5)));
            engine.AddCompletedBar(Bar(T0.AddMinutes(2), (5000.00, 7)));

            Assert.Equal(12.0, engine.Profile.Levels[20000].Total, 9);
            Assert.Equal(12.0, engine.Profile.TotalVolume, 9);
        }

        [Fact]
        public void RollingEngineDoesNotModifySessionEngine()
        {
            var session = new SessionProfileEngine(EsTickSize, SessionTemplates.CmeGlobexEquityIndex());
            var rolling = new RollingProfileEngine(EsTickSize, 1);
            for (int k = 0; k < 3; k++)
            {
                var bar = Bar(T0.AddMinutes(k), (5000.00, 10));
                session.AddCompletedBar(bar);
                rolling.AddCompletedBar(bar);
            }

            Assert.NotSame(session.Profile, rolling.Profile);
            Assert.Equal(30.0, session.Profile.TotalVolume, 9);
            Assert.Equal(10.0, rolling.Profile.TotalVolume, 9);
            Assert.Equal(ProfileType.Session, session.Profile.Type);
            Assert.Equal(ProfileType.Rolling, rolling.Profile.Type);
        }

        // ---------- Buy / sell aggregation ----------

        [Fact]
        public void AggregatesBuySellAndDeltaWhenAvailable()
        {
            var engine = new RollingProfileEngine(EsTickSize, 10);
            engine.AddCompletedBar(BarBuySell(T0, (5000.00, 8, 2), (5000.25, 1, 1)));
            engine.AddCompletedBar(BarBuySell(T0.AddMinutes(1), (5000.00, 5, 5)));

            var level = engine.Profile.Levels[20000];
            Assert.Equal(20.0, level.Total, 9);
            Assert.Equal(13.0, level.Buy, 9);
            Assert.Equal(7.0, level.Sell, 9);
            Assert.Equal(6.0, level.Delta, 9);
            Assert.True(engine.Profile.HasAggressorData);
            Assert.Equal(1.0, engine.Profile.AggressorCoverage, 9);
        }

        [Fact]
        public void ReportsMissingAggressorClassification()
        {
            var engine = new RollingProfileEngine(EsTickSize, 10);
            var report = new DataCapabilityReport();
            for (int k = 0; k < 3; k++)
            {
                var bar = Bar(T0.AddMinutes(k), (5000.00, 10), (5000.25, 5));
                engine.AddCompletedBar(bar);
                report.RecordBar(bar);
            }

            Assert.False(engine.Profile.HasAggressorData);
            Assert.Equal(0.0, engine.Profile.AggressorCoverage, 9);
            Assert.Equal(45.0, engine.Profile.TotalVolume, 9); // total-volume profile still built
            Assert.Equal(CapabilityStatus.Unavailable, report.AggressorStatus);
            Assert.Contains(report.GetWarnings(), w => w.Contains("NOT AVAILABLE"));
        }

        [Fact]
        public void ReportsPartialAggressorClassification()
        {
            var report = new DataCapabilityReport();
            report.RecordBar(BarBuySell(T0, (5000.00, 5, 5)));
            report.RecordBar(Bar(T0.AddMinutes(1), (5000.00, 10)));

            Assert.Equal(CapabilityStatus.Partial, report.AggressorStatus);
            Assert.Equal(0.5, report.AggressorCoverage, 9);
        }

        // ---------- Look-ahead guards and misc ----------

        [Fact]
        public void RejectsOutOfOrderBars()
        {
            var engine = new RollingProfileEngine(EsTickSize, 10);
            Assert.True(engine.AddCompletedBar(Bar(T0.AddMinutes(1), (5000.00, 10))).Accepted);
            Assert.False(engine.AddCompletedBar(Bar(T0, (5000.00, 99))).Accepted);
            Assert.False(engine.AddCompletedBar(Bar(T0.AddMinutes(1), (5000.00, 99))).Accepted);

            Assert.Equal(10.0, engine.Profile.TotalVolume, 9);
            Assert.Equal(2, engine.RejectedBars);
        }

        [Fact]
        public void PocPicksHighestVolumeAndBreaksTiesTowardRangeCenter()
        {
            var engine = new RollingProfileEngine(EsTickSize, 10);
            engine.AddCompletedBar(Bar(T0, (5000.00, 50), (5000.25, 10), (5000.50, 50), (5000.75, 10), (5001.00, 50)));
            Assert.Equal(Es.ToTick(5000.50), engine.Profile.PocTick); // three-way tie: middle wins

            engine.AddCompletedBar(Bar(T0.AddMinutes(1), (5000.00, 1)));
            Assert.Equal(Es.ToTick(5000.00), engine.Profile.PocTick);
        }

        [Fact]
        public void DetectsCoarseVolumeAnalysisLevelStep()
        {
            var engine = new RollingProfileEngine(EsTickSize, 10);
            engine.AddCompletedBar(Bar(T0, (5000.00, 1), (5001.00, 2), (5003.00, 3)));

            Assert.Equal(4, engine.Profile.LevelStepTicks);
            var d = engine.Profile.ToDistribution();
            Assert.Equal(4, d.StepTicks);
            Assert.Equal(4, d.Count); // 5000, 5001, 5002 (empty), 5003
            Assert.Equal(0.0, d[2], 9);
        }
    }
}
