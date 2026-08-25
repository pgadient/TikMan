using System;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using Avalonia.Threading;
using TikMan.Core.Fleet;
using TikMan.Core.Health;
using TikMan.Core.Storage;
using static TikMan.Core.Localization.LocalizationManager;

namespace TikMan.App.Avalonia;

/// <summary>Appends device + SFP temperatures to a CSV on a fixed interval, for a thermal history.
///
/// <para>Off by default; when enabled it reads every credentialed MikroTik over SSH each tick and appends
/// long/tidy rows (timestamp; device; ip; sensor; celsius) to the chosen file. The header is written once,
/// when the file is new.</para>
///
/// <para>⚠️ No leak by construction: one reusable timer (never re-created), and each write is
/// open→append→close via <see cref="File.AppendAllText(string,string)"/> – no held file handle and nothing
/// accumulated in memory. A write that fails (the file is open in Excel, the path is gone) is reported once,
/// not every tick, and the timer keeps going so it recovers on its own once the file is free.</para></summary>
public sealed class ThermalCsvLogger
{
    private readonly FleetService _fleet;
    private readonly AppData _appData;
    private readonly Action<string> _report;
    private readonly DispatcherTimer _timer = new();
    private bool _running;
    private bool _errorReported;

    public ThermalCsvLogger(FleetService fleet, AppData appData, Action<string> report)
    {
        _fleet = fleet;
        _appData = appData;
        _report = report;
        _timer.Tick += async (_, _) => await TickAsync();
        Apply();
    }

    /// <summary>Re-reads the settings and arms/disarms the timer at the configured interval. Call after the
    /// settings dialog closes.</summary>
    public void Apply()
    {
        var secs = Math.Clamp(_appData.ThermalCsvIntervalSeconds, 30, 3600);
        _timer.Interval = TimeSpan.FromSeconds(secs);
        _timer.IsEnabled = _appData.ThermalCsvEnabled && _appData.ThermalCsvPath.Trim().Length > 0;
        _errorReported = false;
    }

    public void Stop() => _timer.IsEnabled = false;

    private async Task TickAsync()
    {
        if (_running || !_appData.ThermalCsvEnabled) return;
        var path = _appData.ThermalCsvPath.Trim();
        if (path.Length == 0) return;

        _running = true;
        try
        {
            var devices = await _fleet.ReadDeviceTemperaturesAsync().ConfigureAwait(true);
            if (devices.Count == 0) return;   // nothing to log this round (no credentialed MikroTik answered)

            var sb = new StringBuilder();
            // Header only when the file does not yet exist / is empty.
            if (!File.Exists(path) || new FileInfo(path).Length == 0) sb.AppendLine(ThermalCsv.Header);
            foreach (var line in ThermalCsv.Rows(devices, DateTime.Now)) sb.AppendLine(line);

            File.AppendAllText(path, sb.ToString(), Encoding.UTF8);
            _errorReported = false;
        }
        catch (Exception ex)
        {
            // Report once (not every interval) so a locked file doesn't flood the status line. Operational
            // line → English, like the assistants' logs.
            if (!_errorReported) { _report($"Thermal CSV: could not write ({ex.Message})"); _errorReported = true; }
        }
        finally { _running = false; }
    }
}
