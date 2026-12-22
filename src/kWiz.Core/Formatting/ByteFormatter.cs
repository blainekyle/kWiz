using System;
using System.Collections.Generic;
using System.Windows.Media;

namespace kWiz.Core.Formatting;

public static class ByteFormatter
{
    private static readonly string[] Units = { "B", "KB", "MB", "GB", "TB", "PB" };

    public static string FormatBytes(long bytes)
    {
        if (bytes < 0)
        {
            return "-" + FormatBytes(-bytes);
        }

        if (bytes == 0)
        {
            return "0 B";
        }

        double value = bytes;
        int unitIndex = 0;
        while (value >= 1024.0 && unitIndex < Units.Length - 1)
        {
            value /= 1024.0;
            unitIndex++;
        }

        return unitIndex == 0
            ? $"{bytes:N0} B"
            : $"{value:F2} {Units[unitIndex]}";
    }

    public static string FormatSpeed(double bytesPerSecond)
    {
        if (bytesPerSecond <= 0 || double.IsNaN(bytesPerSecond) || double.IsInfinity(bytesPerSecond))
        {
            return "0.0 MB/s";
        }

        double mbPerSec = bytesPerSecond / (1024.0 * 1024.0);
        if (mbPerSec >= 1024.0)
        {
            return $"{mbPerSec / 1024.0:F2} GB/s";
        }

        return $"{mbPerSec:F1} MB/s";
    }

    public static string FormatEta(TimeSpan? eta)
    {
        if (eta is null || eta.Value <= TimeSpan.Zero || eta.Value.TotalHours > 99)
        {
            return "--:--";
        }

        TimeSpan t = eta.Value;
        return t.TotalHours >= 1
            ? $"{(int)t.TotalHours:D2}:{t.Minutes:D2}:{t.Seconds:D2}"
            : $"{t.Minutes:D2}:{t.Seconds:D2}";
    }
}

public static class ExtensionColorPalette
{
    private static readonly Dictionary<string, Color> KnownExtensionColors = new(StringComparer.OrdinalIgnoreCase)
    {
        // Video / Media
        [".mp4"] = Color.FromRgb(0x3B, 0x82, 0xF6),
        [".mov"] = Color.FromRgb(0x25, 0x63, 0xEB),
        [".mkv"] = Color.FromRgb(0x60, 0xA5, 0xFA),
        [".avi"] = Color.FromRgb(0x02, 0x84, 0xC7),
        [".mxf"] = Color.FromRgb(0x0E, 0xA5, 0xE9),
        [".braw"] = Color.FromRgb(0x38, 0xBD, 0xF8),

        // Audio / Cache / Previews
        [".wav"] = Color.FromRgb(0x14, 0xB8, 0xA6),
        [".mp3"] = Color.FromRgb(0x10, 0xB9, 0x81),
        [".aac"] = Color.FromRgb(0x34, 0xD3, 0x99),
        [".pek"] = Color.FromRgb(0xF5, 0x9E, 0x0B),
        [".cfa"] = Color.FromRgb(0xD9, 0x77, 0x06),
        [".bphys"] = Color.FromRgb(0xFB, 0x92, 0x3C),

        // Archives & Disk Images
        [".zip"] = Color.FromRgb(0xA8, 0x55, 0xF7),
        [".7z"] = Color.FromRgb(0x93, 0x33, 0xEA),
        [".rar"] = Color.FromRgb(0xC0, 0x84, 0xFC),
        [".tar"] = Color.FromRgb(0x8B, 0x5C, 0xF6),
        [".gz"] = Color.FromRgb(0x7C, 0x3A, 0xED),
        [".iso"] = Color.FromRgb(0xEC, 0x48, 0x99),
        [".vhdx"] = Color.FromRgb(0xDB, 0x27, 0x77),
        [".vhd"] = Color.FromRgb(0xF4, 0x3F, 0x5E),

        // Executables & System Binaries
        [".exe"] = Color.FromRgb(0xEF, 0x44, 0x44),
        [".dll"] = Color.FromRgb(0xDC, 0x26, 0x26),
        [".sys"] = Color.FromRgb(0xB9, 0x1C, 0x1C),
        [".pdb"] = Color.FromRgb(0xF8, 0x71, 0x71),

        // Images / Design
        [".png"] = Color.FromRgb(0x22, 0xC5, 0x5E),
        [".jpg"] = Color.FromRgb(0x16, 0xA3, 0x4A),
        [".jpeg"] = Color.FromRgb(0x16, 0xA3, 0x4A),
        [".psd"] = Color.FromRgb(0x06, 0xB6, 0xD4),
        [".exr"] = Color.FromRgb(0x2D, 0xD4, 0xBF),
        [".tif"] = Color.FromRgb(0x4A, 0xDE, 0x80),

        // Documents & Data
        [".pdf"] = Color.FromRgb(0xE1, 0x1D, 0x48),
        [".json"] = Color.FromRgb(0xEA, 0xB3, 0x08),
        [".csv"] = Color.FromRgb(0x84, 0xCC, 0x16),
        [".log"] = Color.FromRgb(0x94, 0xA3, 0xB8),
        [".tmp"] = Color.FromRgb(0xFB, 0xBF, 0x24),
        ["<no ext>"] = Color.FromRgb(0x64, 0x74, 0x8B)
    };

    private static readonly Color[] FallbackPalette =
    {
        Color.FromRgb(0x3B, 0x82, 0xF6),
        Color.FromRgb(0x10, 0xB9, 0x81),
        Color.FromRgb(0xF5, 0x9E, 0x0B),
        Color.FromRgb(0xA8, 0x55, 0xF7),
        Color.FromRgb(0xEF, 0x44, 0x44),
        Color.FromRgb(0x06, 0xB6, 0xD4),
        Color.FromRgb(0xEC, 0x48, 0x99),
        Color.FromRgb(0x84, 0xCC, 0x16),
        Color.FromRgb(0xF9, 0x73, 0x16),
        Color.FromRgb(0x63, 0x66, 0xF1),
        Color.FromRgb(0x14, 0xB8, 0xA6),
        Color.FromRgb(0xE1, 0x1D, 0x48)
    };

    public static Color GetColor(string extension)
    {
        if (string.IsNullOrEmpty(extension))
        {
            return KnownExtensionColors["<no ext>"];
        }

        if (KnownExtensionColors.TryGetValue(extension, out Color color))
        {
            return color;
        }

        uint hash = 2166136261u;
        foreach (char c in extension.ToLowerInvariant())
        {
            hash ^= c;
            hash *= 16777619u;
        }

        return FallbackPalette[hash % FallbackPalette.Length];
    }

    public static string GetColorHex(string extension)
    {
        Color c = GetColor(extension);
        return $"#{c.R:X2}{c.G:X2}{c.B:X2}";
    }
}
