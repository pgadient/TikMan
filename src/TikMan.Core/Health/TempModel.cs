using System.Collections.Generic;
using System.Linq;

namespace TikMan.Core.Health;

/// <summary>What a temperature sensor measures – decides the column order (local sensors first, then the SFP
/// modules) and lets the UI group them.</summary>
public enum TempKind { Cpu, Board, Phy, Switch, Psu, Fan, Sfp, Other }

/// <summary>One temperature reading from a device.
/// <para><see cref="Key"/> is the STABLE column identity across devices – two devices' "cpu" readings share a
/// column, their "sfp1" readings share another. <see cref="Ordinal"/> orders the SFP ports (sfp1, sfp2, …).
/// <see cref="Celsius"/> is always in °C (the display unit is applied later).</para></summary>
public sealed record TempReading(string Key, string Label, TempKind Kind, int Ordinal, double Celsius);

/// <summary>Every temperature a single device reported. <see cref="Ip"/> is carried for the CSV log; the
/// heat-map grid does not use it.</summary>
public sealed record DeviceTemps(string DeviceId, string Name, IReadOnlyList<TempReading> Readings, string Ip = "");

/// <summary>One column of the heat map (a sensor shared across devices).</summary>
public sealed record TempColumn(string Key, string Label, TempKind Kind, int Ordinal);

/// <summary>One device's row: its cells, aligned to <see cref="TempTableData.Columns"/> by position. A cell is
/// null where the device has no such sensor (drawn blank/grey, not blue).</summary>
public sealed record TempRow(string DeviceId, string Name, IReadOnlyList<double?> Cells);

/// <summary>The assembled heat-map grid: the column set (union across the fleet) and one row per device.</summary>
public sealed record TempTableData(IReadOnlyList<TempColumn> Columns, IReadOnlyList<TempRow> Rows);

/// <summary>Turns per-device readings into one aligned table: the columns are the union of every sensor seen,
/// ordered <b>local sensors first (CPU, board, …) then the SFP modules</b> – which is exactly the layout asked
/// for (the first 1-3 columns are the device's own CPU/board, then sfp1/sfp2/…). Pure, so the desktop grid and
/// the web view build the same table.</summary>
public static class TempTable
{
    // Local sensors before SFP modules; within each, a stable order.
    private static int KindOrder(TempKind k) => k switch
    {
        TempKind.Cpu => 0,
        TempKind.Board => 1,
        TempKind.Phy => 2,
        TempKind.Switch => 3,
        TempKind.Psu => 4,
        TempKind.Fan => 5,
        TempKind.Sfp => 6,
        _ => 7,
    };

    public static TempTableData Build(IReadOnlyList<DeviceTemps> devices)
    {
        // Union of columns by Key, keeping the first label/kind/ordinal seen for each.
        var columns = new List<TempColumn>();
        var byKey = new Dictionary<string, TempColumn>();
        foreach (var d in devices)
            foreach (var r in d.Readings)
                if (!byKey.ContainsKey(r.Key))
                {
                    var c = new TempColumn(r.Key, r.Label, r.Kind, r.Ordinal);
                    byKey[r.Key] = c;
                    columns.Add(c);
                }

        columns = columns
            .OrderBy(c => KindOrder(c.Kind))
            .ThenBy(c => c.Ordinal)
            .ThenBy(c => c.Label, System.StringComparer.OrdinalIgnoreCase)
            .ToList();

        var rows = new List<TempRow>();
        foreach (var d in devices)
        {
            var lookup = d.Readings.ToDictionary(r => r.Key, r => (double?)r.Celsius);
            var cells = columns.Select(c => lookup.TryGetValue(c.Key, out var v) ? v : null).ToList();
            rows.Add(new TempRow(d.DeviceId, d.Name, cells));
        }

        return new TempTableData(columns, rows);
    }
}
