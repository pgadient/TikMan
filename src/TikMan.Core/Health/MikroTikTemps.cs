using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace TikMan.Core.Health;

/// <summary>Turns a MikroTik device's temperature readings into <see cref="TempReading"/>s. Two transports feed
/// the same mapping, so the desktop grid and the web view agree:
/// <list type="bullet">
/// <item><b>REST</b> (<c>/rest/system/health</c> JSON, <c>/rest/interface/ethernet/monitor</c> JSON) – used
/// when HTTPS works;</item>
/// <item><b>SSH CLI</b> (scripted <c>name,value,type</c> health lines and <c>port=temp</c> SFP lines) – the
/// secure path when the RouterOS HTTPS handshake is broken (which it usually is).</item>
/// </list>
/// <para>Pure and pinned against real device output (CCR2004 / CRS312 / CRS305 / RB5009 / hAP ax³).</para>
///
/// <para>⚠️ Two shapes to watch: RouterOS REST returns a single OBJECT (not a one-element array) when a device
/// has exactly one health sensor (a bare hAP / CRS305). And only temperature rows count – health also carries
/// fan RPM, PSU state and voltages (<c>type</c> is "", "RPM", "V", "W"); temperatures are <c>type == "C"</c>.</para></summary>
public static class MikroTikTemps
{
    private static readonly Regex TrailingNumber = new(@"(\d+)(?!.*\d)", RegexOptions.Compiled);

    /// <summary>Full set of readings for one device from both sources (either may be empty).</summary>
    public static List<TempReading> Build(
        IEnumerable<(string Name, string Value, string Type)> health,
        IEnumerable<(string Port, double Celsius)> sfp)
    {
        var readings = new List<TempReading>();
        foreach (var (name, value, type) in health)
        {
            if (!string.Equals(type, "C", System.StringComparison.OrdinalIgnoreCase)) continue;   // only temperatures
            if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var c)) continue;
            readings.Add(MapHealth(name.Trim().ToLowerInvariant(), c));
        }
        foreach (var (port, c) in sfp)
        {
            int n = Ordinal(port);
            readings.Add(new TempReading($"sfp{n}", $"SFP{n}", TempKind.Sfp, n, c));
        }
        // A device can report the same sensor twice across sources; keep the first per key.
        return readings.GroupBy(r => r.Key).Select(g => g.First()).ToList();
    }

    private static TempReading MapHealth(string name, double c) => name switch
    {
        "cpu-temperature" => new("cpu", "CPU", TempKind.Cpu, 0, c),
        "switch-temperature" => new("switch", "Switch", TempKind.Switch, 0, c),
        "phy-temperature" => new("phy", "PHY", TempKind.Phy, 0, c),
        // The board-level SFP sensor (a single aggregate, distinct from the per-port monitor temps). Leads the
        // SFP group as the un-numbered "SFP" column.
        "sfp-temperature" => new("sfp", "SFP", TempKind.Sfp, 0, c),
        _ when name.StartsWith("board-temperature") => BoardReading(name, c),
        // Any other *-temperature we haven't catalogued: show it verbatim rather than drop a real reading.
        _ => new(name, Prettify(name), TempKind.Other, 0, c),
    };

    private static TempReading BoardReading(string name, double c)
    {
        // "board-temperature" → Board; "board-temperature2" → Board 2.
        var m = TrailingNumber.Match(name);
        if (m.Success && int.TryParse(m.Value, out var n))
            return new($"board{n}", $"Board {n}", TempKind.Board, n, c);
        return new("board", "Board", TempKind.Board, 0, c);
    }

    /// <summary>The port's SFP index from its name: sfp-sfpplus<b>1</b>, sfp28-<b>2</b>, combo<b>1</b> → 1/2/1.
    /// The trailing number is the port, whatever the family prefix.</summary>
    public static int Ordinal(string port)
    {
        var m = TrailingNumber.Match(port ?? "");
        return m.Success && int.TryParse(m.Value, out var n) ? n : 0;
    }

    private static string Prettify(string name)
    {
        var s = name.Replace("-temperature", "").Replace('-', ' ').Trim();
        return s.Length == 0 ? name : char.ToUpperInvariant(s[0]) + s[1..];
    }

    // ---- REST (JSON) ----

    /// <summary>Health rows from <c>/rest/system/health</c> JSON – array, or a single object for a one-sensor
    /// device.</summary>
    public static List<(string Name, string Value, string Type)> ParseHealthJson(string json)
    {
        var rows = new List<(string, string, string)>();
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Array)
                foreach (var e in root.EnumerateArray()) AddHealth(rows, e);
            else if (root.ValueKind == JsonValueKind.Object)
                AddHealth(rows, root);
        }
        catch { /* malformed → nothing */ }
        return rows;
    }

    private static void AddHealth(List<(string, string, string)> rows, JsonElement e)
    {
        string S(string k) => e.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
        var name = S("name");
        if (name.Length > 0) rows.Add((name, S("value"), S("type")));
    }

    /// <summary>Per-port SFP temps from <c>/rest/interface/ethernet/monitor</c> JSON (array of monitor results);
    /// a port with no module has no <c>sfp-temperature</c> and is skipped.</summary>
    public static List<(string Port, double Celsius)> ParseMonitorJson(string json)
    {
        var rows = new List<(string, double)>();
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Array)
                foreach (var e in root.EnumerateArray()) AddSfp(rows, e);
            else if (root.ValueKind == JsonValueKind.Object)
                AddSfp(rows, root);
        }
        catch { }
        return rows;
    }

    private static void AddSfp(List<(string, double)> rows, JsonElement e)
    {
        if (!e.TryGetProperty("name", out var nv) || nv.ValueKind != JsonValueKind.String) return;
        if (!e.TryGetProperty("sfp-temperature", out var tv) || tv.ValueKind != JsonValueKind.String) return;
        if (double.TryParse(tv.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var c))
            rows.Add((nv.GetString() ?? "", c));
    }

    // ---- SSH CLI (scripted lines) ----

    /// <summary>Health rows from the scripted SSH read: one <c>name,value,type</c> per line.</summary>
    public static List<(string Name, string Value, string Type)> ParseHealthLines(string text)
    {
        var rows = new List<(string, string, string)>();
        foreach (var raw in SplitLines(text))
        {
            var p = raw.Split(',');
            if (p.Length >= 3) rows.Add((p[0].Trim(), p[1].Trim(), p[2].Trim()));
            else if (p.Length == 2) rows.Add((p[0].Trim(), p[1].Trim(), ""));   // state row, no type → skipped later
        }
        return rows;
    }

    /// <summary>Per-port SFP temps from the scripted SSH read: one <c>port=temp</c> per line.</summary>
    public static List<(string Port, double Celsius)> ParseSfpLines(string text)
    {
        var rows = new List<(string, double)>();
        foreach (var raw in SplitLines(text))
        {
            var i = raw.IndexOf('=');
            if (i <= 0) continue;
            var port = raw[..i].Trim();
            if (double.TryParse(raw[(i + 1)..].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var c))
                rows.Add((port, c));
        }
        return rows;
    }

    private static IEnumerable<string> SplitLines(string text) =>
        (text ?? "").Replace("\r", "").Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0);
}
