using System;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Windows.Media;
using SnipPin.Models;

namespace SnipPin.Services;

public static class ColorHelper
{
    private static readonly Regex HexRegex = new(
        @"^\s*#?([0-9a-fA-F]{3}|[0-9a-fA-F]{6}|[0-9a-fA-F]{8})\s*$",
        RegexOptions.Compiled);

    private static readonly Regex RgbRegex = new(
        @"^\s*rgba?\s*\(\s*(\d{1,3})\s*[,\s]\s*(\d{1,3})\s*[,\s]\s*(\d{1,3})(?:\s*[,/]\s*([0-9.]+%?))?\s*\)\s*$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public static string Format(Color c, ColorFormatMode mode) => mode switch
    {
        ColorFormatMode.Rgb => $"{c.R}, {c.G}, {c.B}",
        ColorFormatMode.Hsl => FormatHsl(c),
        _ => $"#{c.R:X2}{c.G:X2}{c.B:X2}"
    };

    public static string FormatRgbFunc(Color c) => $"rgb({c.R}, {c.G}, {c.B})";

    public static string FormatHsl(Color c)
    {
        var (h, s, l) = RgbToHsl(c.R, c.G, c.B);
        return $"hsl({Math.Round(h)}, {Math.Round(s * 100)}%, {Math.Round(l * 100)}%)";
    }

    public static (double H, double S, double L) RgbToHsl(byte rByte, byte gByte, byte bByte)
    {
        double r = rByte / 255.0;
        double g = gByte / 255.0;
        double b = bByte / 255.0;
        double max = Math.Max(r, Math.Max(g, b));
        double min = Math.Min(r, Math.Min(g, b));
        double h = 0, s = 0, l = (max + min) / 2.0;

        if (Math.Abs(max - min) > 1e-6)
        {
            double d = max - min;
            s = l > 0.5 ? d / (2.0 - max - min) : d / (max + min);
            if (Math.Abs(max - r) < 1e-6)
                h = (g - b) / d + (g < b ? 6 : 0);
            else if (Math.Abs(max - g) < 1e-6)
                h = (b - r) / d + 2;
            else
                h = (r - g) / d + 4;
            h *= 60.0;
        }
        return (h, s, l);
    }

    public static Color ParseHexOrDefault(string? hex, Color fallback)
    {
        if (TryParseColor(hex, out var c))
            return c;
        return fallback;
    }

    public static bool TryParseColor(string? text, out Color color)
    {
        color = Colors.Transparent;
        if (string.IsNullOrWhiteSpace(text)) return false;

        var hexMatch = HexRegex.Match(text);
        if (hexMatch.Success)
        {
            string h = hexMatch.Groups[1].Value;
            // Require leading '#' for 3/6/8 char plain strings that could be ordinary words like "ffffff" or "cafe"?
            // Actually allow '#' always, and allow bare 6-char hex only if it's strictly trimmed and contains '#' or is pure digits/A-F
            if (!text.TrimStart().StartsWith('#') && h.Length != 6)
                return false;

            if (h.Length == 3)
            {
                byte r = Convert.ToByte($"{h[0]}{h[0]}", 16);
                byte g = Convert.ToByte($"{h[1]}{h[1]}", 16);
                byte b = Convert.ToByte($"{h[2]}{h[2]}", 16);
                color = Color.FromRgb(r, g, b);
                return true;
            }
            if (h.Length == 6)
            {
                byte r = Convert.ToByte(h.Substring(0, 2), 16);
                byte g = Convert.ToByte(h.Substring(2, 2), 16);
                byte b = Convert.ToByte(h.Substring(4, 2), 16);
                color = Color.FromRgb(r, g, b);
                return true;
            }
            if (h.Length == 8)
            {
                byte a = Convert.ToByte(h.Substring(0, 2), 16);
                byte r = Convert.ToByte(h.Substring(2, 2), 16);
                byte g = Convert.ToByte(h.Substring(4, 2), 16);
                byte b = Convert.ToByte(h.Substring(6, 2), 16);
                color = Color.FromArgb(a, r, g, b);
                return true;
            }
        }

        var rgbMatch = RgbRegex.Match(text);
        if (rgbMatch.Success)
        {
            if (int.TryParse(rgbMatch.Groups[1].Value, out int r) &&
                int.TryParse(rgbMatch.Groups[2].Value, out int g) &&
                int.TryParse(rgbMatch.Groups[3].Value, out int b) &&
                r is >= 0 and <= 255 &&
                g is >= 0 and <= 255 &&
                b is >= 0 and <= 255)
            {
                byte a = 255;
                if (rgbMatch.Groups[4].Success)
                {
                    string av = rgbMatch.Groups[4].Value;
                    if (av.EndsWith('%') && double.TryParse(av[..^1], NumberStyles.Float, CultureInfo.InvariantCulture, out double pct))
                        a = (byte)Math.Clamp(Math.Round(pct * 2.55), 0, 255);
                    else if (double.TryParse(av, NumberStyles.Float, CultureInfo.InvariantCulture, out double alpha))
                        a = (byte)Math.Clamp(Math.Round(alpha <= 1.0 ? alpha * 255.0 : alpha), 0, 255);
                }
                color = Color.FromArgb(a, (byte)r, (byte)g, (byte)b);
                return true;
            }
        }

        return false;
    }

    public static bool IsLightColor(Color c)
    {
        double lum = (0.299 * c.R + 0.587 * c.G + 0.114 * c.B) / 255.0;
        return lum > 0.68;
    }
}
