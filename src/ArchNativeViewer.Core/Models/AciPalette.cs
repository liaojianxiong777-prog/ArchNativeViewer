using System;

namespace ArchNativeViewer.Core.Models;

/// <summary>
/// Standard AutoCAD Color Index (ACI 0..255) to RGB lookup table.
/// </summary>
public static class AciPalette
{
    private static readonly uint[] _rgb = BuildPalette();

    /// <summary>
    /// Converts an ACI index (1..255) to ARGB uint (0xFFRRGGBB).
    /// Handles ACI 7 theme polarity: white on dark theme, black on light theme.
    /// </summary>
    public static uint ToArgb(short aciIndex, bool darkBackground)
    {
        if (aciIndex == 7)
            return darkBackground ? 0xFFF0F2F5u : 0xFF1A1D24u;

        if (aciIndex >= 1 && aciIndex <= 255)
        {
            uint c = _rgb[aciIndex];
            if (!darkBackground)
            {
                // Improve contrast of very bright yellows/cyans/whites on light background
                byte r = (byte)((c >> 16) & 0xFF);
                byte g = (byte)((c >> 8) & 0xFF);
                byte b = (byte)(c & 0xFF);
                double lum = 0.299 * r + 0.587 * g + 0.114 * b;
                if (lum > 215)
                {
                    r = (byte)(r * 0.58);
                    g = (byte)(g * 0.58);
                    b = (byte)(b * 0.58);
                    return 0xFF000000u | ((uint)r << 16) | ((uint)g << 8) | b;
                }
            }
            return c;
        }

        return darkBackground ? 0xFFE2E6ECu : 0xFF1E222Au;
    }

    public static uint ApplyThemePolarity(uint argb, bool isAci7, bool darkBackground)
    {
        if (isAci7)
            return darkBackground ? 0xFFF0F2F5u : 0xFF1A1D24u;

        byte a = (byte)((argb >> 24) & 0xFF);
        byte r = (byte)((argb >> 16) & 0xFF);
        byte g = (byte)((argb >> 8) & 0xFF);
        byte b = (byte)(argb & 0xFF);

        // Pure white on light theme -> dark ink; pure black on dark theme -> light ink
        if (!darkBackground && r > 235 && g > 235 && b > 235)
            return ((uint)a << 24) | 0x001E222Au;
        if (darkBackground && r < 22 && g < 22 && b < 22)
            return ((uint)a << 24) | 0x00E8ECF2u;
        if (!darkBackground)
        {
            double lum = 0.299 * r + 0.587 * g + 0.114 * b;
            if (lum > 218)
            {
                r = (byte)(r * 0.62);
                g = (byte)(g * 0.62);
                b = (byte)(b * 0.62);
                return ((uint)a << 24) | ((uint)r << 16) | ((uint)g << 8) | b;
            }
        }
        return argb;
    }

    private static uint[] BuildPalette()
    {
        var p = new uint[256];
        p[0] = 0xFFFFFFFF; // ByBlock
        p[1] = 0xFFFF3B30; // Red
        p[2] = 0xFFFFD60A; // Yellow
        p[3] = 0xFF34C759; // Green
        p[4] = 0xFF00D4FF; // Cyan
        p[5] = 0xFF3B82F6; // Blue (slightly lifted for legibility on dark bg)
        p[6] = 0xFFE84CFF; // Magenta
        p[7] = 0xFFF0F2F5; // White / Black
        p[8] = 0xFF8E95A0; // Dark Gray
        p[9] = 0xFFB8C0CC; // Light Gray

        // Full 240-color AutoCAD hue/saturation/value ramp (ACI 10..249)
        // 24 hues x 5 luminance tiers x 2 saturation tiers
        double[] valueTiers = { 1.0, 0.80, 0.62, 0.45, 0.30 };
        for (int hueIdx = 0; hueIdx < 24; hueIdx++)
        {
            double hue = hueIdx * 15.0; // 0..345 degrees
            for (int vTier = 0; vTier < 5; vTier++)
            {
                int baseIdx = 10 + hueIdx * 10 + vTier * 2;
                p[baseIdx] = HsvToArgb(hue, 1.0, valueTiers[vTier]);
                p[baseIdx + 1] = HsvToArgb(hue, 0.50, valueTiers[vTier]);
            }
        }

        // ACI 250..255 grayscale ramp (slightly lifted at 250..252 to match AutoCAD's contrast on dark slate #14181F)
        p[250] = 0xFF4C525C;
        p[251] = 0xFF646B76;
        p[252] = 0xFF7D8592;
        p[253] = 0xFF98A0AD;
        p[254] = 0xFFC2C8D2;
        p[255] = 0xFFFFFFFF;
        return p;
    }

    private static uint HsvToArgb(double h, double s, double v)
    {
        double c = v * s;
        double x = c * (1 - Math.Abs((h / 60.0) % 2 - 1));
        double m = v - c;
        double r = 0, g = 0, b = 0;
        if (h < 60) { r = c; g = x; }
        else if (h < 120) { r = x; g = c; }
        else if (h < 180) { g = c; b = x; }
        else if (h < 240) { g = x; b = c; }
        else if (h < 300) { r = x; b = c; }
        else { r = c; b = x; }

        byte rb = (byte)Math.Clamp((int)Math.Round((r + m) * 255), 0, 255);
        byte gb = (byte)Math.Clamp((int)Math.Round((g + m) * 255), 0, 255);
        byte bb = (byte)Math.Clamp((int)Math.Round((b + m) * 255), 0, 255);
        return 0xFF000000u | ((uint)rb << 16) | ((uint)gb << 8) | bb;
    }
}
