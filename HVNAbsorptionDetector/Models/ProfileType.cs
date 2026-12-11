namespace HVNAbsorptionDetector.Models
{
    /// <summary>
    /// Identifies which volume profile produced a zone. Used as <see cref="HVNZone.ProfileSource"/>.
    /// </summary>
    public enum ProfileType
    {
        /// <summary>Profile of the current trading session (reset at each session boundary).</summary>
        Session = 0,

        /// <summary>Profile of the last N completed bars (sliding window).</summary>
        Rolling = 1,
    }
}
