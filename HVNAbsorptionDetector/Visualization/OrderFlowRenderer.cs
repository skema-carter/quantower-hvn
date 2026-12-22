using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using HVNAbsorptionDetector.Absorption;
using HVNAbsorptionDetector.Data;
using TradingPlatform.BusinessLayer.Chart;

namespace HVNAbsorptionDetector.Visualization
{
    /// <summary>
    /// Draws large-trade bubbles and absorption markers on the chart with GDI+, using the same chart API as
    /// <see cref="HVNZoneRenderer"/> (<c>CoordinatesConverter.GetChartX/GetChartY</c>).
    /// </summary>
    /// <remarks>
    /// Bubbles: green = aggressive buy (lifted the offer), red = aggressive sell (hit the bid), grey = no aggressor side.
    /// Area is proportional to size. A sweep across several prices also gets a thin vertical line over its price range.
    /// Absorption markers (gold): ▲ under the price = bullish, ▼ above the price = bearish. Outline = candidate,
    /// filled + dashed line to the confirmation point = confirmed, grey outline = expired or invalidated.
    /// Rejection markers (cyan diamond + arrow) sit just outside the zone edge price came from, at the exit time.
    /// Hovering a bubble or marker shows its details.
    /// </remarks>
    internal sealed class OrderFlowRenderer : IDisposable
    {
        public static readonly Color BuyColor = Color.FromArgb(0, 200, 90);
        public static readonly Color SellColor = Color.FromArgb(235, 60, 60);
        public static readonly Color UnknownColor = Color.FromArgb(150, 150, 150);
        public static readonly Color AbsorptionColor = Color.FromArgb(255, 200, 0);
        public static readonly Color ResolvedColor = Color.FromArgb(140, 140, 140);
        public static readonly Color RejectionColor = Color.FromArgb(0, 210, 255);

        private const int MaxBubblesPerFrame = 1500;
        private const float MarkerOffset = 6f;
        private const float MarkerHeight = 12f;
        private const float MarkerHalfWidth = 7f;
        private const float RejectionHalfSize = 8f;

        private readonly Font bubbleFont = new Font("Segoe UI", 7f, FontStyle.Bold);
        private readonly Font tooltipFont = new Font("Consolas", 8f, FontStyle.Regular);
        private readonly SolidBrush bubbleText = new SolidBrush(Color.FromArgb(240, 255, 255, 255));
        private readonly SolidBrush labelShadow = new SolidBrush(Color.FromArgb(200, 0, 0, 0));
        private readonly SolidBrush tooltipBack = new SolidBrush(Color.FromArgb(225, 24, 26, 32));
        private readonly Pen tooltipBorder = new Pen(Color.FromArgb(200, 120, 120, 140), 1f);
        private readonly SolidBrush tooltipText = new SolidBrush(Color.FromArgb(235, 235, 235));
        private readonly StringFormat centered = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };

        public void RenderLargeTrades(
            Graphics g,
            IChartWindow window,
            IReadOnlyList<LargeTrade> trades,
            double minQuantity,
            double scale,
            DateTime fromUtc,
            DateTime toUtc,
            Func<double, string> formatPrice,
            Func<DateTime, string> formatTime,
            Point mouse)
        {
            if (trades.Count == 0)
                return;

            var conv = window.CoordinatesConverter;
            Rectangle client = window.ClientRectangle;

            // Most recent visible trades, capped; drawn largest first so small bubbles stay visible on top.
            var visible = new List<LargeTrade>();
            for (int i = trades.Count - 1; i >= 0 && visible.Count < MaxBubblesPerFrame; i--)
            {
                var t = trades[i];
                if (t.StartUtc >= fromUtc && t.StartUtc <= toUtc)
                    visible.Add(t);
            }

            if (visible.Count == 0)
                return;
            visible.Sort((a, b) => b.Quantity.CompareTo(a.Quantity));

            var previousSmoothing = g.SmoothingMode;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            LargeTrade? hovered = null;
            var labels = new List<BubbleLabel>();
            var labelTexts = new List<string>();
            try
            {
                foreach (var t in visible)
                {
                    float x = (float)conv.GetChartX(t.StartUtc);
                    float y = (float)conv.GetChartY(t.AveragePrice);
                    float r = LargeTradeBubble.Radius(t.Quantity, minQuantity, scale);
                    if (x + r < client.Left || x - r > client.Right || y + r < client.Top || y - r > client.Bottom)
                        continue;

                    Color color = t.Side == AggressorSide.Buy ? BuyColor : t.Side == AggressorSide.Sell ? SellColor : UnknownColor;
                    if (t.IsSweep)
                    {
                        using (var sweepPen = new Pen(Color.FromArgb(200, color), 1.5f))
                            g.DrawLine(sweepPen, x, (float)conv.GetChartY(t.HighPrice), x, (float)conv.GetChartY(t.LowPrice));
                    }

                    using (var fill = new SolidBrush(Color.FromArgb(105, color)))
                        g.FillEllipse(fill, x - r, y - r, 2 * r, 2 * r);
                    using (var outline = new Pen(Color.FromArgb(230, color), 1.5f))
                        g.DrawEllipse(outline, x - r, y - r, 2 * r, 2 * r);

                    if (r >= 10f)
                    {
                        string text = t.Quantity.ToString("0", CultureInfo.InvariantCulture);
                        SizeF size = g.MeasureString(text, bubbleFont);
                        labels.Add(new BubbleLabel(x - size.Width / 2f, y - size.Height / 2f, size.Width, size.Height, t.Quantity));
                        labelTexts.Add(text);
                    }

                    float dx = mouse.X - x, dy = mouse.Y - y;
                    if (dx * dx + dy * dy <= Math.Max(r, 4f) * Math.Max(r, 4f))
                        hovered = t;
                }

                // Numbers after every circle, so no later bubble covers them; a smaller trade's number is skipped
                // where it would run into a bigger one's.
                foreach (int i in BubbleLabelLayout.Choose(labels))
                {
                    var l = labels[i];
                    float cx = l.Left + l.Width / 2f, cy = l.Top + l.Height / 2f;
                    g.DrawString(labelTexts[i], bubbleFont, labelShadow, cx + 1f, cy + 1f, centered);
                    g.DrawString(labelTexts[i], bubbleFont, bubbleText, cx, cy, centered);
                }
            }
            finally
            {
                g.SmoothingMode = previousSmoothing;
            }

            if (hovered.HasValue)
            {
                var t = hovered.Value;
                string side = t.Side == AggressorSide.Buy ? "BUY (lifted offer)" : t.Side == AggressorSide.Sell ? "SELL (hit bid)" : "UNKNOWN side";
                var lines = new List<string>
                {
                    string.Format(CultureInfo.InvariantCulture, "{0}  {1:0} contracts", side, t.Quantity),
                    "Avg price " + formatPrice(t.AveragePrice) + (t.IsSweep ? "  (swept " + formatPrice(t.LowPrice) + " - " + formatPrice(t.HighPrice) + ")" : string.Empty),
                    string.Format(CultureInfo.InvariantCulture, "{0} print(s)  {1}", t.PrintCount, formatTime(t.StartUtc)),
                };
                DrawTooltip(g, client, lines, mouse);
            }
        }

        public void RenderAbsorptionMarkers(
            Graphics g,
            IChartWindow window,
            IReadOnlyList<AbsorptionMarker> markers,
            DateTime fromUtc,
            DateTime toUtc,
            Func<double, string> formatPrice,
            Func<DateTime, string> formatTime,
            Point mouse)
        {
            if (markers.Count == 0)
                return;

            var conv = window.CoordinatesConverter;
            Rectangle client = window.ClientRectangle;
            var previousSmoothing = g.SmoothingMode;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            AbsorptionMarker? hovered = null;
            try
            {
                foreach (var m in markers)
                {
                    DateTime last = m.ResolvedTimeUtc ?? m.CandidateTimeUtc;
                    if (last < fromUtc || m.CandidateTimeUtc > toUtc)
                        continue;

                    float x = (float)conv.GetChartX(m.CandidateTimeUtc);
                    float y = (float)conv.GetChartY(m.CandidatePrice);
                    bool bullish = m.Direction == AbsorptionSignalDirection.Bullish;
                    bool active = m.State == AbsorptionMarkerState.Candidate || m.State == AbsorptionMarkerState.Confirmed;
                    Color color = active ? AbsorptionColor : ResolvedColor;

                    // Bullish: ▲ below the price, pointing up at it. Bearish: ▼ above the price, pointing down at it.
                    float tip = bullish ? y + MarkerOffset : y - MarkerOffset;
                    float bottom = bullish ? tip + MarkerHeight : tip - MarkerHeight;
                    var triangle = new[] { new PointF(x, tip), new PointF(x - MarkerHalfWidth, bottom), new PointF(x + MarkerHalfWidth, bottom) };

                    if (m.State == AbsorptionMarkerState.Confirmed && m.ResolvedTimeUtc.HasValue && m.ConfirmationPrice.HasValue)
                    {
                        float xc = (float)conv.GetChartX(m.ResolvedTimeUtc.Value);
                        float yc = (float)conv.GetChartY(m.ConfirmationPrice.Value);
                        using (var link = new Pen(Color.FromArgb(220, color), 1.5f) { DashStyle = DashStyle.Dash })
                            g.DrawLine(link, x, y, xc, yc);
                        using (var dot = new SolidBrush(Color.FromArgb(240, color)))
                            g.FillEllipse(dot, xc - 4, yc - 4, 8, 8);
                        using (var fill = new SolidBrush(Color.FromArgb(235, color)))
                            g.FillPolygon(fill, triangle);
                    }

                    using (var outline = new Pen(Color.FromArgb(active ? 255 : 200, color), 2f))
                        g.DrawPolygon(outline, triangle);

                    if (x >= client.Left && x <= client.Right && Math.Abs(mouse.X - x) <= MarkerHalfWidth + 2
                        && mouse.Y >= Math.Min(y, bottom) - 2 && mouse.Y <= Math.Max(y, bottom) + 2)
                        hovered = m;
                }
            }
            finally
            {
                g.SmoothingMode = previousSmoothing;
            }

            if (hovered != null)
            {
                var m = hovered;
                string state = m.State switch
                {
                    AbsorptionMarkerState.Confirmed => "CONFIRMED " + formatPrice(m.ConfirmationPrice ?? 0) + " at " + formatTime(m.ResolvedTimeUtc ?? m.CandidateTimeUtc),
                    AbsorptionMarkerState.Expired => "expired (not confirmed in time)",
                    AbsorptionMarkerState.Invalidated => "invalidated",
                    _ => "candidate (waiting for confirmation)",
                };
                var lines = new List<string>
                {
                    (m.Direction == AbsorptionSignalDirection.Bullish ? "BULLISH" : "BEARISH") + " absorption (inferred)",
                    "Candidate " + formatPrice(m.CandidatePrice) + " at " + formatTime(m.CandidateTimeUtc),
                    "Zone " + formatPrice(m.ZoneLowerPrice) + " - " + formatPrice(m.ZoneUpperPrice),
                    string.Format(CultureInfo.InvariantCulture, "Volume {0:N0}  delta {1:+#,0;-#,0;0}", m.TotalVolume, m.Delta),
                    state,
                };
                DrawTooltip(g, client, lines, mouse);
            }
        }

        /// <summary>
        /// Rejection markers (cyan): a diamond just outside the zone edge price came from, at the time price left, with an
        /// arrow pointing the way price was pushed (down for bearish, up for bullish).
        /// </summary>
        public void RenderRejectionMarkers(
            Graphics g,
            IChartWindow window,
            IReadOnlyList<RejectionMarker> markers,
            DateTime fromUtc,
            DateTime toUtc,
            Func<double, string> formatPrice,
            Func<DateTime, string> formatTime,
            Point mouse)
        {
            if (markers.Count == 0)
                return;

            var conv = window.CoordinatesConverter;
            Rectangle client = window.ClientRectangle;
            var previousSmoothing = g.SmoothingMode;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            RejectionMarker? hovered = null;
            try
            {
                using (var fill = new SolidBrush(Color.FromArgb(235, RejectionColor)))
                using (var outline = new Pen(Color.FromArgb(255, 20, 30, 40), 1f))
                using (var arrow = new Pen(Color.FromArgb(235, RejectionColor), 2.5f) { EndCap = LineCap.ArrowAnchor })
                {
                    foreach (var m in markers)
                    {
                        if (m.ExitTimeUtc < fromUtc || m.EntryTimeUtc > toUtc)
                            continue;

                        bool bearish = m.Direction == AbsorptionSignalDirection.Bearish;
                        float x = (float)conv.GetChartX(m.ExitTimeUtc);
                        float edge = (float)conv.GetChartY(bearish ? m.ZoneLowerPrice : m.ZoneUpperPrice);
                        float sign = bearish ? 1f : -1f;              // screen y grows downwards
                        float cy = edge + sign * (RejectionHalfSize + 4);
                        var diamond = new[]
                        {
                            new PointF(x, cy - RejectionHalfSize), new PointF(x + RejectionHalfSize, cy),
                            new PointF(x, cy + RejectionHalfSize), new PointF(x - RejectionHalfSize, cy),
                        };
                        g.FillPolygon(fill, diamond);
                        g.DrawPolygon(outline, diamond);
                        g.DrawLine(arrow, x, cy + sign * RejectionHalfSize, x, cy + sign * (RejectionHalfSize + 14));

                        if (x >= client.Left && x <= client.Right && Math.Abs(mouse.X - x) <= RejectionHalfSize + 2
                            && Math.Abs(mouse.Y - (cy + sign * 6)) <= RejectionHalfSize + 10)
                            hovered = m;
                    }
                }
            }
            finally
            {
                g.SmoothingMode = previousSmoothing;
            }

            if (hovered != null)
            {
                var m = hovered;
                var c = CultureInfo.InvariantCulture;
                bool bearish = m.Direction == AbsorptionSignalDirection.Bearish;
                var lines = new List<string>
                {
                    bearish ? "BEARISH rejection (buyers pushed back out below)" : "BULLISH rejection (sellers pushed back out above)",
                    "Entered " + formatPrice(m.EntryPrice) + " at " + formatTime(m.EntryTimeUtc),
                    string.Format(c, "Left {0} at {1} ({2:0.0} s in zone)", formatPrice(m.ExitPrice), formatTime(m.ExitTimeUtc), (m.ExitTimeUtc - m.EntryTimeUtc).TotalSeconds),
                    string.Format(c, "Deepest {0} ({1} tick(s) into the zone)", formatPrice(m.ExtremePrice), m.PenetrationTicks),
                    "Zone " + formatPrice(m.ZoneLowerPrice) + " - " + formatPrice(m.ZoneUpperPrice),
                    string.Format(c, "Buy {0:N0}  sell {1:N0}  delta {2:+#,0;-#,0;0}", m.BuyVolume, m.SellVolume, m.Delta),
                    string.Format(c, "Aggressive {0} into zone {1:N0}", bearish ? "buying" : "selling", m.AggressiveVolumeIntoZone),
                };
                DrawTooltip(g, client, lines, mouse);
            }
        }

        private void DrawTooltip(Graphics g, Rectangle client, List<string> lines, Point mouse)
        {
            float lineHeight = tooltipFont.GetHeight(g);
            float width = 0;
            foreach (var l in lines)
                width = Math.Max(width, g.MeasureString(l, tooltipFont).Width);
            width += 10;
            float height = lines.Count * lineHeight + 8;
            float x = mouse.X + 14;
            float y = mouse.Y + 14;
            if (x + width > client.Right) x = mouse.X - width - 8;
            if (y + height > client.Bottom) y = mouse.Y - height - 8;

            g.FillRectangle(tooltipBack, x, y, width, height);
            g.DrawRectangle(tooltipBorder, x, y, width, height);
            for (int i = 0; i < lines.Count; i++)
                g.DrawString(lines[i], tooltipFont, tooltipText, x + 5, y + 4 + i * lineHeight);
        }

        public void Dispose()
        {
            bubbleFont.Dispose();
            tooltipFont.Dispose();
            bubbleText.Dispose();
            labelShadow.Dispose();
            tooltipBack.Dispose();
            tooltipBorder.Dispose();
            tooltipText.Dispose();
            centered.Dispose();
        }
    }
}
