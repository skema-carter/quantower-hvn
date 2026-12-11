using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using HVNAbsorptionDetector.Configuration;
using HVNAbsorptionDetector.Data;
using HVNAbsorptionDetector.Detection;
using HVNAbsorptionDetector.Models;
using HVNAbsorptionDetector.Visualization;
using TradingPlatform.BusinessLayer;

namespace HVNAbsorptionDetector.Indicators
{
    /// <summary>
    /// HVN Absorption Detector - Task 001: historical/live volume profile engine and HVN zones.
    /// Uses Quantower's volume analysis (IVolumeAnalysisIndicator) for per-price volume of each bar.
    /// Only COMPLETED bars are fed to the engine (the developing bar at offset 0 is never used), in
    /// chronological order, through the same pipeline for history and live data.
    /// </summary>
    public sealed class HVNAbsorptionIndicator : Indicator, IVolumeAnalysisIndicator
    {
        // ------------------------------------------------------------------ Session profile
        [InputParameter("Session profile: enabled", 10)]
        public bool SessionProfileEnabled { get; set; } = true;

        [InputParameter("Session template", 11, variants: new object[]
        {
            "Auto (from symbol root)", SessionTemplate.Auto,
            "CME Globex ES/NQ 18:00-17:00 ET", SessionTemplate.CmeGlobexEquityIndex,
            "CME Globex GC 18:00-17:00 ET", SessionTemplate.CmeGlobexMetals,
            "US equity RTH 09:30-16:00 ET", SessionTemplate.UsEquityRth,
            "Custom (start/end below)", SessionTemplate.Custom,
        })]
        public SessionTemplate SessionTemplateSetting { get; set; } = SessionTemplate.Auto;

        [InputParameter("Session start HHMM (Custom template)", 12, 0, 2359, 1, 0)]
        public int SessionStartHhmm { get; set; } = 1800;

        [InputParameter("Session end HHMM (Custom template)", 13, 0, 2359, 1, 0)]
        public int SessionEndHhmm { get; set; } = 1700;

        [InputParameter("Session time zone (Custom template)", 14, variants: new object[]
        {
            "New York (ET)", SessionTimeZone.NewYork,
            "Chicago (CT)", SessionTimeZone.Chicago,
            "UTC", SessionTimeZone.Utc,
        })]
        public SessionTimeZone SessionTimeZoneSetting { get; set; } = SessionTimeZone.NewYork;

        // ------------------------------------------------------------------ Rolling profile
        [InputParameter("Rolling profile: enabled", 20)]
        public bool RollingProfileEnabled { get; set; } = true;

        [InputParameter("Rolling lookback (completed bars)", 21, 10, 20000, 10, 0)]
        public int RollingLookbackBars { get; set; } = 200;

        // ------------------------------------------------------------------ HVN detection
        [InputParameter("Smoothing method", 30, variants: new object[]
        {
            "Triangular", SmoothingMethod.Triangular,
            "Box (moving average)", SmoothingMethod.Box,
            "None", SmoothingMethod.None,
        })]
        public SmoothingMethod SmoothingMethodSetting { get; set; } = SmoothingMethod.Triangular;

        [InputParameter("Smoothing radius (ticks)", 31, 0, 50, 1, 0)]
        public int SmoothingRadiusTicks { get; set; } = 3;

        [InputParameter("Relative volume threshold", 32, 1.0, 50.0, 0.05, 2)]
        public double RelativeVolumeThreshold { get; set; } = 1.5;

        [InputParameter("Minimum prominence", 33, 0.0, 50.0, 0.05, 2)]
        public double MinProminence { get; set; } = 0.30;

        [InputParameter("Zone merge distance (ticks)", 34, 0, 100, 1, 0)]
        public int MergeDistanceTicks { get; set; } = 2;

        [InputParameter("Minimum zone width (ticks)", 35, 1, 100, 1, 0)]
        public int MinZoneWidthTicks { get; set; } = 1;

        [InputParameter("Local window half-width (ticks)", 36, 2, 1000, 1, 0)]
        public int LocalWindowTicks { get; set; } = 20;

        [InputParameter("Zone boundary level (fraction of prominence)", 37, 0.05, 0.95, 0.05, 2)]
        public double BoundaryFraction { get; set; } = 0.5;

        [InputParameter("Confirmation bars (to establish)", 40, 1, 500, 1, 0)]
        public int ConfirmationBars { get; set; } = 3;

        [InputParameter("Retirement bars (missing before retire)", 41, 1, 500, 1, 0)]
        public int RetirementBars { get; set; } = 3;

        // ------------------------------------------------------------------ Display
        [InputParameter("Maximum displayed zones", 50, 1, 200, 1, 0)]
        public int MaxDisplayedZones { get; set; } = 12;

        [InputParameter("Show candidate (unconfirmed) zones", 51)]
        public bool ShowCandidateZones { get; set; } = false;

        [InputParameter("Show retired zones", 52)]
        public bool ShowRetiredZones { get; set; } = true;

        [InputParameter("Show zone labels", 53)]
        public bool ShowLabels { get; set; } = true;

        [InputParameter("Show status / data capability", 54)]
        public bool ShowStatus { get; set; } = true;

        // ------------------------------------------------------------------ State
        private readonly object sync = new object();
        private readonly DataCapabilityReport capability = new DataCapabilityReport();
        private readonly HVNZoneRenderer renderer = new HVNZoneRenderer();

        private HVNPipeline? pipeline;
        private TickNormalizer? normalizer;
        private string sessionName = string.Empty;
        private DateTime lastProcessedOpenUtc = DateTime.MinValue;
        private bool capabilityLogged;

        private volatile bool volumeAnalysisLoaded;
        private volatile IReadOnlyList<HVNZone> zonesSnapshot = Array.Empty<HVNZone>();
        private volatile StatusSnapshot status = StatusSnapshot.Empty;
        private volatile string? lastError;

        private sealed class StatusSnapshot
        {
            public static readonly StatusSnapshot Empty = new StatusSnapshot(Array.Empty<string>(), 0);

            public StatusSnapshot(IReadOnlyList<string> lines, int warningsFrom)
            {
                Lines = lines;
                WarningsFrom = warningsFrom;
            }

            public IReadOnlyList<string> Lines { get; }
            public int WarningsFrom { get; }
        }

        public HVNAbsorptionIndicator()
            : base()
        {
            Name = "HVN Absorption Detector";
            Description = "Session and rolling High Volume Node zones built from completed-bar volume analysis (Task 001: HVN profile engine).";
            SeparateWindow = false;
            OnBackGround = true;
        }

        // ------------------------------------------------------------------ IVolumeAnalysisIndicator
        public bool IsRequirePriceLevelsCalculation => true;

        public void VolumeAnalysisData_Loaded()
        {
            volumeAnalysisLoaded = true;
            ProcessPendingBars();
        }

        // ------------------------------------------------------------------ Lifecycle
        protected override void OnInit()
        {
            lock (sync)
            {
                lastError = null;
                lastProcessedOpenUtc = DateTime.MinValue;
                capabilityLogged = false;
                capability.Reset();
                zonesSnapshot = Array.Empty<HVNZone>();
                status = StatusSnapshot.Empty;
                pipeline = null;

                try
                {
                    var symbol = Symbol;
                    if (symbol == null)
                        throw new InvalidOperationException("Indicator has no symbol.");

                    normalizer = new TickNormalizer(symbol.TickSize);
                    var settings = BuildSettings();
                    var session = SessionTemplates.Create(settings, symbol.Root);
                    sessionName = session.Name;
                    pipeline = new HVNPipeline(settings, normalizer, session);

                    capability.SymbolVolumeType = symbol.VolumeType.ToString();
                    capability.VolumeAnalysisAvailability = symbol.VolumeAnalysisMetadata?.VolumeAnalysisAvailability.ToString();
                    capability.ServerSideTickDirection = symbol.HistoryMetadata?.ServerSideTickDirectionAvailable.ToString();
                }
                catch (Exception ex)
                {
                    ReportError("initialisation", ex);
                }
            }

            // After a settings change the chart's volume analysis may already be complete.
            if (IsVolumeAnalysisFinished())
                volumeAnalysisLoaded = true;
        }

        protected override void OnUpdate(UpdateArgs args)
        {
            // Ticks only modify the developing bar, which is never part of the established profile.
            if (args.Reason == UpdateReason.NewTick)
                return;

            if (!volumeAnalysisLoaded)
            {
                if (!IsVolumeAnalysisFinished())
                    return;
                volumeAnalysisLoaded = true;
            }

            ProcessPendingBars();
        }

        public override void Dispose()
        {
            renderer.Dispose();
            base.Dispose();
        }

        // ------------------------------------------------------------------ Engine feed
        private bool IsVolumeAnalysisFinished()
        {
            var progress = HistoricalData?.VolumeAnalysisCalculationProgress;
            return progress != null && progress.State == VolumeAnalysisCalculationState.Finished;
        }

        /// <summary>
        /// Feeds every completed bar newer than the last processed one to the pipeline, oldest first.
        /// Offset 0 (from the end) is the developing bar and is never read.
        /// </summary>
        private void ProcessPendingBars()
        {
            lock (sync)
            {
                var p = pipeline;
                var history = HistoricalData;
                if (p == null || history == null || normalizer == null)
                    return;

                try
                {
                    int count = history.Count;
                    var pending = new List<HistoryItemBar>();
                    for (int offset = 1; offset < count; offset++)
                    {
                        if (!(history[offset, SeekOriginHistory.End] is HistoryItemBar bar))
                            continue;
                        if (bar.TimeLeft <= lastProcessedOpenUtc)
                            break;
                        pending.Add(bar);
                    }

                    if (pending.Count == 0)
                        return;

                    pending.Reverse(); // chronological
                    for (int i = 0; i < pending.Count; i++)
                    {
                        var bar = pending[i];
                        var data = ConvertBar(bar);
                        if (data == null)
                        {
                            if (i == pending.Count - 1)
                                break; // newest completed bar: its volume analysis may still be attaching; retry next update

                            capability.RecordMissingVolumeAnalysis();
                            lastProcessedOpenUtc = bar.TimeLeft;
                            continue;
                        }

                        capability.RecordBar(data);
                        p.ProcessCompletedBar(data);
                        lastProcessedOpenUtc = bar.TimeLeft;
                    }

                    zonesSnapshot = p.Tracker.Snapshot();
                    status = BuildStatus(p);
                    LogCapabilitiesOnce();
                }
                catch (Exception ex)
                {
                    ReportError("processing bars", ex);
                }
            }
        }

        private ProfileBarData? ConvertBar(HistoryItemBar bar)
        {
            var va = bar.VolumeAnalysisData;
            if (va == null)
                return null;

            var raw = new List<RawPriceLevel>();
            var levels = va.PriceLevels;
            if (levels != null)
            {
                foreach (var kv in levels)
                {
                    VolumeAnalysisItem item = kv.Value;
                    if (item == null)
                        continue;
                    raw.Add(new RawPriceLevel(kv.Key, item.Volume, item.BuyVolume, item.SellVolume, item.Delta));
                }
            }

            return ProfileBarData.Create(bar.TimeLeft, bar.TimeRight, raw, normalizer!);
        }

        private HVNSettings BuildSettings()
            => new HVNSettings
            {
                SessionProfileEnabled = SessionProfileEnabled,
                SessionTemplate = SessionTemplateSetting,
                CustomSessionStart = HVNSettings.FromHhmm(SessionStartHhmm),
                CustomSessionEnd = HVNSettings.FromHhmm(SessionEndHhmm),
                CustomSessionTimeZone = SessionTimeZoneSetting,
                RollingProfileEnabled = RollingProfileEnabled,
                RollingLookbackBars = RollingLookbackBars,
                SmoothingMethod = SmoothingMethodSetting,
                SmoothingRadiusTicks = SmoothingRadiusTicks,
                RelativeVolumeThreshold = RelativeVolumeThreshold,
                MinProminence = MinProminence,
                MergeDistanceTicks = MergeDistanceTicks,
                MinZoneWidthTicks = MinZoneWidthTicks,
                LocalWindowTicks = LocalWindowTicks,
                BoundaryFraction = BoundaryFraction,
                ConfirmationBars = ConfirmationBars,
                RetirementBars = RetirementBars,
                MaxDisplayedZones = MaxDisplayedZones,
                ShowCandidateZones = ShowCandidateZones,
                ShowRetiredZones = ShowRetiredZones,
                ShowLabels = ShowLabels,
                ShowStatus = ShowStatus,
            }.Normalized();

        // ------------------------------------------------------------------ Reporting
        private StatusSnapshot BuildStatus(HVNPipeline p)
        {
            var c = CultureInfo.InvariantCulture;
            var lines = new List<string>();
            var active = p.Tracker.GetActiveZones();

            string sessionPart = p.Session == null
                ? "Session: off"
                : string.Format(c, "Session {0}: {1} HVN", p.Session.CurrentSession?.Id ?? "-",
                    active.Count(z => z.ProfileSource == ProfileType.Session && z.IsEstablished));
            string rollingPart = p.Rolling == null
                ? "Rolling: off"
                : string.Format(c, "Rolling {0}: {1} HVN", p.Rolling.LookbackBars,
                    active.Count(z => z.ProfileSource == ProfileType.Rolling && z.IsEstablished));
            lines.Add(string.Format(c, "HVN | {0} completed bars | {1} | {2}", p.ProcessedBars, sessionPart, rollingPart));
            if (p.Session != null)
                lines.Add("Session template: " + sessionName);

            int warningsFrom = lines.Count;
            if (capability.AggressorStatus == CapabilityStatus.Available)
            {
                lines.Add(capability.AggressorSummary());
                warningsFrom = lines.Count;
            }

            foreach (var w in capability.GetWarnings().Take(4))
                lines.Add("! " + w);

            return new StatusSnapshot(lines, warningsFrom);
        }

        private void LogCapabilitiesOnce()
        {
            if (capabilityLogged || capability.BarsProcessed == 0)
                return;
            capabilityLogged = true;

            string symbolName = Symbol?.Name ?? "?";
            Log($"[{Name}] {symbolName}: {capability.AggressorSummary()}");
            Log($"[{Name}] {symbolName}: volume type={capability.SymbolVolumeType ?? "?"}, VA availability={capability.VolumeAnalysisAvailability ?? "?"}, server-side tick direction={capability.ServerSideTickDirection ?? "?"}, level step={Math.Max(1, capability.LevelStepTicks)} tick(s)");
            foreach (var w in capability.GetWarnings())
                Log($"[{Name}] {symbolName}: WARNING {w}");
        }

        private void ReportError(string stage, Exception ex)
        {
            lastError = $"HVN error during {stage}: {ex.Message}";
            try
            {
                Core.Instance.Loggers.Log(ex, $"[{Name}] error during {stage}");
            }
            catch
            {
                // logging must never break the chart
            }
        }

        private static void Log(string message)
        {
            try
            {
                Core.Instance.Loggers.Log(message, LoggingLevel.System);
            }
            catch
            {
                // logging must never break the chart
            }
        }

        // ------------------------------------------------------------------ Painting
        public override void OnPaintChart(PaintChartEventArgs args)
        {
            base.OnPaintChart(args);

            var window = CurrentChart?.MainWindow;
            var graphics = args.Graphics;
            if (window == null || graphics == null)
                return;

            var previousClip = graphics.ClipBounds;
            graphics.SetClip(window.ClientRectangle);
            try
            {
                var client = window.ClientRectangle;
                var conv = window.CoordinatesConverter;
                DateTime from = conv.GetTime(client.Left);
                DateTime to = conv.GetTime(client.Right);

                var visible = ZoneDisplaySelector.Select(zonesSnapshot, MaxDisplayedZones, ShowCandidateZones, ShowRetiredZones, from, to);
                double tickSize = normalizer?.TickSize ?? 0;
                renderer.RenderZones(graphics, window, visible, tickSize, FormatPrice, FormatTime, args.MousePosition, ShowLabels);

                if (ShowStatus)
                {
                    var s = status;
                    var lines = new List<string>();
                    int warningsFrom;
                    if (!volumeAnalysisLoaded)
                    {
                        int pct = HistoricalData?.VolumeAnalysisCalculationProgress?.ProgressPercent ?? 0;
                        lines.Add(string.Format(CultureInfo.InvariantCulture, "HVN | loading volume analysis... {0}%", pct));
                        warningsFrom = lines.Count;
                    }
                    else
                    {
                        lines.AddRange(s.Lines);
                        warningsFrom = s.WarningsFrom;
                    }

                    var error = lastError;
                    if (error != null)
                        lines.Add("! " + error);

                    renderer.RenderStatus(graphics, client, lines, warningsFrom);
                }
            }
            catch (Exception ex)
            {
                ReportError("painting", ex);
            }
            finally
            {
                graphics.SetClip(previousClip);
            }
        }

        private string FormatTime(DateTime utc)
        {
            var timeUtils = Core.Instance.TimeUtils;
            var chartZone = CurrentChart?.CurrentTimeZone;
            DateTime local = chartZone.HasValue && !chartZone.Value.IsEmpty
                ? timeUtils.ConvertFromUTCToTimeZone(utc, chartZone.Value)
                : timeUtils.ConvertFromUTCToSelectedTimeZone(utc);
            return local.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
        }
    }
}
