namespace TikMan.Core.Health;

/// <summary>How temperatures are shown. Stored in the settings; the reads themselves are always in °C
/// (that is what the devices report), and this only changes the display.</summary>
public enum TempUnit { Celsius, Fahrenheit }

/// <summary>The heat-map colour scale and the unit formatting – pure, so it can be pinned and shared by the
/// desktop grid and the web view alike.
///
/// <para>The scale runs <b>blue (cold) → green (normal) → red (hot)</b> as a smooth gradient between three
/// anchor temperatures. Normal-operating temperatures land on green; anything colder shades toward blue and
/// anything hotter toward red, so a glance down a column shows where the heat is. The anchor colours are the
/// muted spreadsheet-heatmap tones (readable with dark text), not full-saturation primaries.</para></summary>
public static class TempScale
{
    // Anchor temperatures in °C. Mixed sensors (CPU ~40-60, SFP ~30-45, board ~30-50) share one scale, so the
    // anchors are chosen to keep a healthy fleet mostly green and only light up on a real problem.
    public const double ColdC = 20;   // and below → full blue
    public const double NormalC = 42; // the middle of "normal" → green
    public const double HotC = 70;    // and above → full red

    // Muted heatmap anchors – dark text stays readable on all three.
    private static readonly (byte R, byte G, byte B) Blue = (0x6F, 0xA8, 0xDC);
    private static readonly (byte R, byte G, byte B) Green = (0x93, 0xC4, 0x7D);
    private static readonly (byte R, byte G, byte B) Red = (0xE0, 0x66, 0x66);

    /// <summary>The cell colour for a temperature (in °C), as 0-255 RGB.</summary>
    public static (byte R, byte G, byte B) ColorFor(double celsius)
    {
        if (celsius <= ColdC) return Blue;
        if (celsius >= HotC) return Red;
        return celsius < NormalC
            ? Lerp(Blue, Green, (celsius - ColdC) / (NormalC - ColdC))
            : Lerp(Green, Red, (celsius - NormalC) / (HotC - NormalC));
    }

    /// <summary>The cell colour as a <c>#RRGGBB</c> string (for the web view / XAML).</summary>
    public static string HexFor(double celsius)
    {
        var (r, g, b) = ColorFor(celsius);
        return $"#{r:X2}{g:X2}{b:X2}";
    }

    /// <summary>A temperature converted to the chosen unit (the stored value is always °C).</summary>
    public static double ToUnit(double celsius, TempUnit unit) =>
        unit == TempUnit.Fahrenheit ? celsius * 9.0 / 5.0 + 32.0 : celsius;

    /// <summary>A temperature formatted for a cell, e.g. <c>"42.5 °C"</c> / <c>"108 °F"</c>. One decimal in
    /// °C (sensors report tenths), whole degrees in °F.</summary>
    public static string Format(double celsius, TempUnit unit) =>
        unit == TempUnit.Fahrenheit
            ? $"{ToUnit(celsius, unit):0} °F"
            : $"{celsius:0.0} °C";

    private static (byte, byte, byte) Lerp((byte R, byte G, byte B) a, (byte R, byte G, byte B) b, double t)
    {
        t = t < 0 ? 0 : t > 1 ? 1 : t;
        byte L(byte x, byte y) => (byte)(x + (y - x) * t + 0.5);
        return (L(a.R, b.R), L(a.G, b.G), L(a.B, b.B));
    }
}
