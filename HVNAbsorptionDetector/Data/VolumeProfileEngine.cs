using System;
using HVNAbsorptionDetector.Models;

namespace HVNAbsorptionDetector.Data
{
    /// <summary>
    /// Base class of the profile engines. Owns one <see cref="VolumeProfile"/> and enforces strictly
    /// chronological input: a bar whose open time is not later than the previous bar's is rejected.
    /// This makes it impossible to feed a "future" bar before a past one.
    /// </summary>
    public abstract class VolumeProfileEngine
    {
        protected VolumeProfileEngine(ProfileType type, double tickSize)
        {
            Profile = new VolumeProfile(type, tickSize);
        }

        /// <summary>The live profile. Do not hold on to it as a snapshot; use <see cref="VolumeProfile.ToDistribution"/>.</summary>
        public VolumeProfile Profile { get; }

        public DateTime? LastBarOpenUtc { get; private set; }

        public int RejectedBars { get; private set; }

        public virtual void Reset()
        {
            Profile.Clear();
            LastBarOpenUtc = null;
            RejectedBars = 0;
        }

        protected bool AcceptChronological(ProfileBarData bar)
        {
            if (bar == null) throw new ArgumentNullException(nameof(bar));

            if (LastBarOpenUtc.HasValue && bar.OpenTimeUtc <= LastBarOpenUtc.Value)
            {
                RejectedBars++;
                return false;
            }

            LastBarOpenUtc = bar.OpenTimeUtc;
            return true;
        }

        protected void AddToProfile(ProfileBarData bar)
        {
            foreach (var level in bar.Levels)
                Profile.AddLevel(level.Tick, level.Volume, bar.OpenTimeUtc);

            Profile.BarCount++;
            if (!Profile.FirstBarOpenUtc.HasValue)
                Profile.FirstBarOpenUtc = bar.OpenTimeUtc;
            Profile.LastBarCloseUtc = bar.CloseTimeUtc;
        }

        protected void RemoveFromProfile(ProfileBarData bar, ProfileBarData? newOldest)
        {
            foreach (var level in bar.Levels)
                Profile.SubtractLevel(level.Tick, level.Volume, bar.OpenTimeUtc);

            Profile.BarCount--;
            Profile.FirstBarOpenUtc = newOldest?.OpenTimeUtc;
            if (Profile.BarCount == 0)
                Profile.LastBarCloseUtc = null;
        }
    }
}
