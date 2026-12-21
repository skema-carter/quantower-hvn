using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.Linq;
using HVNAbsorptionDetector.Models;
using TradingPlatform.BusinessLayer.Chart;

namespace HVNAbsorptionDetector.Visualization
{
    /// <summary>
    /// Draws HVN zones on a Quantower chart window with GDI+ (the API used by Quantower's own
    /// OnPaintChart examples). Session zones are blue, rolling zones purple; stronger zones are more
    /// opaque; peak price is a dashed line; hovering a zone shows a tooltip.
    /// </summary>
    internal sealed class HVNZoneRenderer : IDisposable
    {
        public static readonly Color SessionColor = Color.FromArgb(30, 144, 255);   // blue
        public static readonly Color RollingColor = Color.FromArgb(170, 85, 255);   // purple

        private readonly Font labelFont = new Font("Segoe UI", 7.5f, FontStyle.Regular);
        private readonly Font tooltipFont = new Font("Consolas", 8f, FontStyle.Regular);
        private readonly Font statusFont = new Font("Segoe UI", 8f, FontStyle.Regular);
        private readonly SolidBrush shadowBrush = new SolidBrush(Color.FromArgb(160, 0, 0, 0));
        private readonly SolidBrush tooltipBack = new SolidBrush(Color.FromArgb(225, 24, 26, 32));
        private readonly SolidBrush statusBack = new SolidBrush(Color.FromArgb(200, 18, 21, 28));
        private readonly Pen tooltipBorder = new Pen(Color.FromArgb(200, 120, 120, 140), 1f);
        private readonly SolidBrush textBrush = new SolidBrush(Color.FromArgb(235, 235, 235));
        private readonly SolidBrush warnBrush = new SolidBrush(Color.FromArgb(255, 200, 80));
        public static readonly Color BuyersColor = Color.FromArgb(80, 220, 120);
        public static readonly Color SellersColor = Color.FromArgb(255, 95, 95);

        public void RenderZones(
            Graphics g,
            IChartWindow window,
            IReadOnlyList<HVNZone> zones,
            double tickSize,
            Func<double, string> formatPrice,
            Func<DateTime, string> formatTime,
            Point mouse,
            bool showLabels)
        {
            if (zones.Count == 0 || !(tickSize > 0))
                return;

            var conv = window.CoordinatesConverter;
            Rectangle client = window.ClientRectangle;
            double maxStrength = Math.Max(1e-9, zones.Max(z => z.Strength));
            HVNZone? hovered = null;

            // Retired and weaker zones first, so active/stronger zones are drawn on top.
            foreach (var z in zones.OrderBy(z => z.IsActive).ThenBy(z => z.Strength))
            {
                float x0 = (float)conv.GetChartX(ZoneDisplaySelector.DrawStart(z));    // where its volume began
                float x1 = (float)conv.GetChartX(ZoneDisplaySelector.DisplayStart(z)); // usable from here
                float x2 = z.RetiredAt.HasValue ? (float)conv.GetChartX(z.RetiredAt.Value) : client.Right;
                if (x0 > x1) x0 = x1;
                x0 = Math.Max(x0, client.Left);
                x1 = Math.Max(x1, client.Left);
                x2 = Math.Min(x2, client.Right);
                if (x1 > x2) x1 = x2;
                if (x2 - x0 < 1f)
                    continue;

                float yTop = (float)conv.GetChartY(z.UpperPrice + tickSize / 2.0);
                float yBottom = (float)conv.GetChartY(z.LowerPrice - tickSize / 2.0);
                if (yBottom < yTop) { var t = yTop; yTop = yBottom; yBottom = t; }
                if (yBottom - yTop < 2f) { float mid = (yTop + yBottom) / 2f; yTop = mid - 1f; yBottom = mid + 1f; }
                if (yBottom < client.Top || yTop > client.Bottom)
                    continue;

                double intensity = Math.Clamp(z.Strength / maxStrength, 0.15, 1.0);
                double fade = z.IsActive ? 1.0 : 0.45;
                if (!z.IsEstablished) fade *= 0.5;
                Color baseColor = z.ProfileSource == ProfileType.Session ? SessionColor : RollingColor;

                // Forming part (volume building, zone not yet usable): lighter fill, faint dashed edges.
                if (x1 - x0 >= 1f)
                {
                    using (var formingFill = new SolidBrush(Color.FromArgb(Alpha((8 + 34 * intensity) * fade), baseColor)))
                        g.FillRectangle(formingFill, x0, yTop, x1 - x0, yBottom - yTop);
                    using (var formingPen = new Pen(Color.FromArgb(Alpha((60 + 70 * intensity) * fade), baseColor), 1f) { DashStyle = DashStyle.Dash })
                    {
                        g.DrawLine(formingPen, x0, yTop, x1, yTop);
                        g.DrawLine(formingPen, x0, yBottom, x1, yBottom);
                    }
                }

                using (var fill = new SolidBrush(Color.FromArgb(Alpha((12 + 68 * intensity) * fade), baseColor)))
                    g.FillRectangle(fill, x1, yTop, x2 - x1, yBottom - yTop);

                using (var border = new Pen(Color.FromArgb(Alpha((110 + 140 * intensity) * fade), baseColor),
                           z.IsActive && z.Rank > 0 && z.Rank <= 3 ? 2f : 1f))
                {
                    if (!z.IsEstablished) border.DashStyle = DashStyle.Dash;
                    else if (!z.IsActive) border.DashStyle = DashStyle.Dot;
                    g.DrawLine(border, x1, yTop, x2, yTop);
                    g.DrawLine(border, x1, yBottom, x2, yBottom);
                    if (x1 - x0 < 1f)
                        g.DrawLine(border, x1, yTop, x1, yBottom); // left edge = moment the zone became usable
                }

                float yPeak = (float)conv.GetChartY(z.PeakPrice);
                using (var peakPen = new Pen(Color.FromArgb(Alpha(255 * fade), Lighten(baseColor, 0.45)), 1.5f) { DashStyle = DashStyle.Dash })
                    g.DrawLine(peakPen, x0, yPeak, x2, yPeak);

                if (showLabels)
                    DrawLabel(g, z, formatPrice, x1, x2, yTop, Lighten(baseColor, 0.3), fade);

                if (mouse.X >= x0 && mouse.X <= x2 && mouse.Y >= yTop - 1 && mouse.Y <= yBottom + 1)
                    hovered = z; // last match = top-most drawn zone
            }

            if (hovered != null)
                DrawTooltip(g, client, hovered, tickSize, formatPrice, formatTime, mouse);
        }

        public void RenderStatus(Graphics g, Rectangle client, IReadOnlyList<string> lines, int warningsFromIndex)
        {
            if (lines.Count == 0)
                return;

            float x = client.Left + 6;
            float y = client.Top + 44; // below the chart's symbol caption and the indicator's own name label

            // Opaque-ish panel so bubbles and candles behind the text do not make it unreadable.
            float lineHeight = statusFont.GetHeight(g) + 1;
            float width = 0;
            foreach (var line in lines)
                width = Math.Max(width, g.MeasureString(line, statusFont).Width);
            g.FillRectangle(statusBack, x - 4, y - 2, width + 6, lineHeight * lines.Count + 3);

            for (int i = 0; i < lines.Count; i++)
            {
                g.DrawString(lines[i], statusFont, shadowBrush, x + 1, y + 1);
                g.DrawString(lines[i], statusFont, i >= warningsFromIndex ? warnBrush : textBrush, x, y);
                y += statusFont.GetHeight(g) + 1;
            }
        }

        private void DrawLabel(Graphics g, HVNZone z, Func<double, string> formatPrice, float x1, float x2, float yTop, Color color, double fade)
        {
            // "S 26,815.25  1,234 | 56%": source, peak price, volume in the zone, and the dominant side's share of it
            // (green = buyers, red = sellers). RV / prominence are in the tooltip.
            var c = CultureInfo.InvariantCulture;
            string text = string.Format(c, "{0}{1} {2}  {3:N0}",
                z.ProfileSource == ProfileType.Session ? "S" : "R",
                z.IsEstablished ? string.Empty : "?",
                formatPrice(z.PeakPrice),
                z.TotalVolume);
            double classified = z.BuyVolume + z.SellVolume;
            bool buyers = z.BuyVolume >= z.SellVolume;
            string share = classified > 0
                ? string.Format(c, " | {0:0}%", 100.0 * Math.Max(z.BuyVolume, z.SellVolume) / classified)
                : string.Empty;

            SizeF size = g.MeasureString(text, labelFont);
            SizeF shareSize = share.Length > 0 ? g.MeasureString(share, labelFont) : SizeF.Empty;
            float width = size.Width + shareSize.Width;
            if (width + 8 > x2 - x1)
                return;

            float x = x2 - width - 4;
            float y = yTop - size.Height;
            using (var brush = new SolidBrush(Color.FromArgb(Alpha(255 * fade), color)))
            {
                g.DrawString(text, labelFont, shadowBrush, x + 1, y + 1);
                g.DrawString(text, labelFont, brush, x, y);
            }

            if (share.Length > 0)
            {
                // MeasureString pads both ends; pull the second part back so the two read as one label.
                float xs = x + size.Width - labelFont.Size * 0.6f;
                using (var shareBrush = new SolidBrush(Color.FromArgb(Alpha(255 * fade), buyers ? BuyersColor : SellersColor)))
                {
                    g.DrawString(share, labelFont, shadowBrush, xs + 1, y + 1);
                    g.DrawString(share, labelFont, shareBrush, xs, y);
                }
            }
        }

        private void DrawTooltip(Graphics g, Rectangle client, HVNZone z, double tickSize, Func<double, string> formatPrice, Func<DateTime, string> formatTime, Point mouse)
        {
            var c = CultureInfo.InvariantCulture;
            var lines = new List<string>
            {
                $"{z.Id}  {(z.ProfileSource == ProfileType.Session ? "SESSION" : "ROLLING")} HVN" + (z.SessionId != null ? $"  [{z.SessionId}]" : string.Empty),
                $"Zone    {formatPrice(z.LowerPrice)} - {formatPrice(z.UpperPrice)}  ({z.WidthTicks} ticks)",
                $"Peak    {formatPrice(z.PeakPrice)}",
                z.NodeUpperTick >= z.NodeLowerTick && (z.NodeLowerTick != z.LowerTick || z.NodeUpperTick != z.UpperTick)
                    ? $"Node    {formatPrice(z.NodeLowerTick * tickSize)} - {formatPrice(z.NodeUpperTick * tickSize)}  ({z.NodeUpperTick - z.NodeLowerTick + 1} ticks in the profile)"
                    : "Node    same as the zone",
                z.BuyVolume + z.SellVolume > 0
                    ? string.Format(c, "Volume  {0:N0}   buy {1:N0} / sell {2:N0}  ({3:0}% {4})", z.TotalVolume, z.BuyVolume, z.SellVolume,
                        100.0 * Math.Max(z.BuyVolume, z.SellVolume) / (z.BuyVolume + z.SellVolume), z.BuyVolume >= z.SellVolume ? "buyers" : "sellers")
                    : string.Format(c, "Volume  {0:N0}   (no bid/ask split)", z.TotalVolume),
                string.Format(c, "RV {0:0.00}   Prom {1:0.00}", z.RelativeVolume, z.Prominence),
                string.Format(c, "Strength {0:0.00}   Rank {1}", z.Strength, z.Rank),
                $"Status  {(z.IsEstablished ? "ESTABLISHED" : "candidate")}, {(z.IsActive ? "active" : "retired")}{(z.IsHeld ? ", HELD (below create threshold)" : string.Empty)}{(z.IsLocked ? ", LOCKED" : string.Empty)}",
                $"Vol. from {(z.VolumeStartUtc.HasValue ? formatTime(z.VolumeStartUtc.Value) : "-")}  (lighter until established)",
                $"Created {formatTime(z.CreatedAt)}",
                $"Estab.  {(z.EstablishedAt.HasValue ? formatTime(z.EstablishedAt.Value) : "-")}",
                $"Updated {formatTime(z.LastUpdatedAt)}",
            };
            if (z.RetiredAt.HasValue)
                lines.Add($"Retired {formatTime(z.RetiredAt.Value)}");

            float lineHeight = tooltipFont.GetHeight(g);
            float width = lines.Max(l => g.MeasureString(l, tooltipFont).Width) + 10;
            float height = lines.Count * lineHeight + 8;
            float x = mouse.X + 14;
            float y = mouse.Y + 14;
            if (x + width > client.Right) x = mouse.X - width - 14;
            if (y + height > client.Bottom) y = mouse.Y - height - 14;
            x = Math.Max(client.Left, x);
            y = Math.Max(client.Top, y);

            g.FillRectangle(tooltipBack, x, y, width, height);
            g.DrawRectangle(tooltipBorder, x, y, width, height);
            for (int i = 0; i < lines.Count; i++)
                g.DrawString(lines[i], tooltipFont, textBrush, x + 5, y + 4 + i * lineHeight);
        }

        private static int Alpha(double a) => (int)Math.Round(Math.Clamp(a, 0, 255));

        private static Color Lighten(Color c, double amount)
            => Color.FromArgb(
                c.R + (int)((255 - c.R) * amount),
                c.G + (int)((255 - c.G) * amount),
                c.B + (int)((255 - c.B) * amount));

        public void Dispose()
        {
            labelFont.Dispose();
            tooltipFont.Dispose();
            statusFont.Dispose();
            shadowBrush.Dispose();
            statusBack.Dispose();
            tooltipBack.Dispose();
            tooltipBorder.Dispose();
            textBrush.Dispose();
            warnBrush.Dispose();
        }
    }
}
