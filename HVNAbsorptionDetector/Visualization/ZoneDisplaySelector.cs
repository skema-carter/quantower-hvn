using System;
using System.Collections.Generic;
using System.Linq;
using HVNAbsorptionDetector.Models;

namespace HVNAbsorptionDetector.Visualization
{
    /// <summary>
    /// Chooses which zones to draw (platform independent). A zone is drawn from where its volume began
    /// (<see cref="DrawStart"/>, lighter) and at full strength from the moment it became usable
    /// (<see cref="DisplayStart"/>) until it was retired (or the right edge).
    /// </summary>
    public static class ZoneDisplaySelector
    {
        /// <summary>
        /// Filters zones to those visible in [visibleFromUtc, visibleToUtc] and caps them at
        /// <paramref name="maxZones"/>. Priority: active over retired, established over candidate,
        /// higher Strength, more recently retired, then Id. Zones entirely outside
        /// [<paramref name="visibleLowPrice"/>, <paramref name="visibleHighPrice"/>] are dropped first, so zones that
        /// are off screen never use up the cap and hide a zone price is trading in.
        /// </summary>
        public static IReadOnlyList<HVNZone> Select(
            IEnumerable<HVNZone> zones,
            int maxZones,
            bool showCandidates,
            bool showRetired,
            DateTime visibleFromUtc,
            DateTime visibleToUtc,
            double visibleLowPrice = double.NegativeInfinity,
            double visibleHighPrice = double.PositiveInfinity)
        {
            if (double.IsNaN(visibleLowPrice)) visibleLowPrice = double.NegativeInfinity;
            if (double.IsNaN(visibleHighPrice)) visibleHighPrice = double.PositiveInfinity;
            if (visibleHighPrice < visibleLowPrice)
            {
                var p = visibleLowPrice;
                visibleLowPrice = visibleHighPrice;
                visibleHighPrice = p;
            }

            if (zones == null) throw new ArgumentNullException(nameof(zones));
            if (maxZones <= 0) return Array.Empty<HVNZone>();

            if (visibleToUtc < visibleFromUtc)
            {
                var t = visibleFromUtc;
                visibleFromUtc = visibleToUtc;
                visibleToUtc = t;
            }

            return zones
                .Where(z => z.IsEstablished || (showCandidates && z.IsActive))
                .Where(z => z.IsActive || showRetired)
                .Where(z => DrawStart(z) <= visibleToUtc && (z.RetiredAt ?? DateTime.MaxValue) >= visibleFromUtc)
                .Where(z => z.UpperPrice >= visibleLowPrice && z.LowerPrice <= visibleHighPrice)
                .OrderByDescending(z => z.IsActive)
                .ThenByDescending(z => z.IsEstablished)
                .ThenByDescending(z => z.Strength)
                .ThenByDescending(z => z.RetiredAt ?? DateTime.MaxValue)
                .ThenBy(z => z.Id, StringComparer.Ordinal)
                .Take(maxZones)
                .ToArray();
        }

        /// <summary>Time from which a zone may be drawn: never before it was known.</summary>
        public static DateTime DisplayStart(HVNZone zone)
            => zone.IsEstablished && zone.EstablishedAt.HasValue ? zone.EstablishedAt.Value : zone.CreatedAt;

        /// <summary>
        /// Time from which a zone is drawn at all: where its volume began (<see cref="HVNZone.VolumeStartUtc"/>), never later
        /// than <see cref="DisplayStart"/>. The part before DisplayStart is the zone forming; it was not usable then.
        /// </summary>
        public static DateTime DrawStart(HVNZone zone)
        {
            var usable = DisplayStart(zone);
            return zone.VolumeStartUtc.HasValue && zone.VolumeStartUtc.Value < usable ? zone.VolumeStartUtc.Value : usable;
        }
    }
}
