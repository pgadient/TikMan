using System;
using System.Collections.Generic;
using System.Globalization;

namespace TikMan.Core.Health;

/// <summary>Formats temperature readings as long/tidy CSV lines for the history log. One row per device AND
/// sensor, with the timestamp first, so Excel can sort by time and pivot by device/sensor – and the format
/// stays valid as sensors come and go (a wide "column per sensor" file would break the moment a new SFP module
/// appears). Pure, so it can be pinned.
///
/// <para>Separator is <c>;</c> and the decimal point is a real point (invariant), which is what Swiss/most
/// Excel installs open cleanly. The header is written once, when the file is first created.</para></summary>
public static class ThermalCsv
{
    public const string Header = "timestamp;device;ip;sensor;celsius";

    /// <summary>One line per (device, sensor) at <paramref name="stamp"/>. Temperatures are always in °C
    /// (the log is unit-independent; a viewer converts if they like).</summary>
    public static IEnumerable<string> Rows(IEnumerable<DeviceTemps> devices, DateTime stamp)
    {
        var ts = stamp.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        foreach (var d in devices)
            foreach (var r in d.Readings)
                yield return string.Join(';',
                    ts, Field(d.Name), Field(d.Ip), Field(r.Label),
                    r.Celsius.ToString("0.0", CultureInfo.InvariantCulture));
    }

    // Quote a field only if it contains the separator, a quote or a newline (RFC-4180 style).
    // ⚠️ A leading formula trigger (= + - @, tab) is defused with a leading apostrophe first: device
    // names come from the NETWORK (mDNS/DHCP/SNMP, all spoofable), and a device calling itself
    // "=HYPERLINK(…)" must open in Excel as text, not execute as a formula (CSV injection).
    private static string Field(string s)
    {
        s ??= "";
        if (s.Length > 0 && s[0] is '=' or '+' or '-' or '@' or '\t')
            s = "'" + s;
        return s.IndexOfAny(new[] { ';', '"', '\n', '\r' }) >= 0
            ? "\"" + s.Replace("\"", "\"\"") + "\""
            : s;
    }
}
