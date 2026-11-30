namespace VelaShell.Rdp;

/// <summary>Display-scale values accepted by Windows RDP display-scale negotiation.</summary>
internal static class RdpScale
{
    /// <summary>
    /// Quantizes both desktopScaleFactor and deviceScaleFactor to the only values Windows honors: 100, 140 and 180.
    /// Values are clamped first, then rounded to the nearest supported bucket.
    /// </summary>
    internal static int Clamp(int percent) => Math.Clamp(percent, 100, 500) switch
    {
        < 120 => 100,
        < 160 => 140,
        _ => 180
    };

    /// <summary>deviceScaleFactor mirrors the quantized desktop scale.</summary>
    internal static int Device(int percent) => Clamp(percent);
}
