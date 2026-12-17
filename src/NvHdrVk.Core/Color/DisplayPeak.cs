using NvHdrVk.Core.Settings;
using NvVkCommon.Core.Color;

namespace NvHdrVk.Core.Color;

/// <summary>The peak setting a display asks for.</summary>
public static class DisplayPeak
{
    extension(DisplayLuminance display)
    {
        /// <summary>
        /// The peak setting that matches the display, to the nearest ten and as near as the setting's range allows:
        /// <see cref="DisplayLuminance.PeakInPictureNits"/>, or where the desktop compresses the picture the peak it
        /// fits to the display's (<see cref="DisplayLuminance.PictureMaxNits"/>). Null when nothing is known.
        /// </summary>
        public int? PeakSetting => display.IsKnown
            ? (int)Math.Clamp(MathF.Round((display.Compressed ? display.PictureMaxNits : display.PeakInPictureNits) / 10f) * 10f, HdrLimits.MinPeakNits, HdrLimits.MaxPeakNits)
            : null;
    }
}
