using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Avalonia.Threading;
using TikMan.Core.Fleet;
using TikMan.Core.Storage;
using static TikMan.Core.Localization.LocalizationManager;

namespace TikMan.App.Avalonia;

/// <summary>The scheduled network scan and its change e-mail: at the configured time it runs a scan, compares
/// the inventory to what the previous scheduled scan saw, and mails what appeared or disappeared.
///
/// <para>Like the update check, it is a desktop schedule – it only fires while the app is running, and a
/// missed slot is caught up at the next start (<see cref="AppData.LastScanMail"/>). It reuses the same SMTP
/// settings as the update-check mail. Read-only towards the network beyond the scan itself; nothing on a
/// device is touched.</para></summary>
public sealed class ScanMailScheduler
{
    private readonly FleetService _fleet;
    private readonly AppData _appData;
    private readonly Action<string> _report;
    private readonly Action _save;

    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMinutes(1) };
    private bool _running;

    public ScanMailScheduler(FleetService fleet, AppData appData, Action<string> report, Action save)
    {
        _fleet = fleet;
        _appData = appData;
        _report = report;
        _save = save;
        _timer.Tick += async (_, _) => await TickAsync();
        Apply();
    }

    public void Apply() => _timer.IsEnabled = _appData.ScanMailEnabled;
    public void Stop() => _timer.IsEnabled = false;

    private async Task TickAsync()
    {
        if (_running || !_appData.ScanMailEnabled || _fleet.Status.Scanning) return;
        if (!AutoCheck.IsDueNow(DateTime.Now, _appData.ScanMailTime, _appData.LastScanMail)) return;

        _running = true;
        try
        {
            _appData.LastScanMail = DateTime.Now;   // stamp first: a failed run shouldn't retry every minute
            _save();
            await RunAsync();
        }
        catch (Exception ex) { _report($"Scheduled scan failed: {ex.Message}"); }
        finally { _running = false; }
    }

    /// <summary>Runs a scan, waits (bounded) for it to finish, diffs the inventory and mails the changes.</summary>
    public async Task RunAsync()
    {
        _report("Scheduled scan running…");
        _fleet.StartScan();   // all local subnets, same as the Scan button with no range

        // Let it start, then wait until it finishes (or a generous cap, so a stuck scan can't hang the run).
        var deadline = DateTime.UtcNow.AddMinutes(12);
        await Task.Delay(TimeSpan.FromSeconds(3)).ConfigureAwait(true);
        while ((_fleet.Status.Scanning || _fleet.Rescanning) && DateTime.UtcNow < deadline)
            await Task.Delay(TimeSpan.FromSeconds(3)).ConfigureAwait(true);

        var current = _fleet.Snapshot()
            .Select(d => new ScanKnownDevice { Id = d.Id, Name = d.Name, Ip = d.Ip }).ToList();
        var changes = ScanMailDiff.Compute(_appData.ScanMailKnown, current);

        // Update the baseline and persist BEFORE deciding to mail, so a mail failure doesn't make the next run
        // re-report the same changes.
        _appData.ScanMailKnown = current;
        _save();

        var changed = changes.Appeared.Count > 0 || changes.Gone.Count > 0;
        _report($"Scan done — {current.Count} devices, {changes.Appeared.Count} new, {changes.Gone.Count} gone.");

        // "Only on changes" stays quiet when nothing moved – but always sends the first baseline run's summary
        // is NOT wanted either, so: quiet when there is a baseline and nothing changed.
        if (_appData.ScanMailOnlyChanges && changes.HadBaseline && !changed) return;

        await SendMailAsync(current, changes).ConfigureAwait(true);
    }

    private async Task SendMailAsync(List<ScanKnownDevice> current, ScanMailChanges changes)
    {
        var settings = AutoCheck.SettingsFrom(_appData);
        if (MailSender.Validate(settings) is { Length: > 0 } problem)
        {
            _report(T("Auto_MailNotConfigured", problem));
            return;
        }

        var subject = changes.Appeared.Count > 0 || changes.Gone.Count > 0
            ? T("ScanMail_SubjectChanges", changes.Appeared.Count, changes.Gone.Count)
            : T("ScanMail_SubjectNoChanges", current.Count);

        var body = new StringBuilder();
        body.AppendLine(T("Mail_Intro", Environment.MachineName, DateTime.Now.ToString("yyyy-MM-dd HH:mm")));
        body.AppendLine();
        body.AppendLine(T("ScanMail_Total", current.Count));
        body.AppendLine();
        if (changes.Appeared.Count > 0)
        {
            body.AppendLine(T("ScanMail_NewHeader"));
            foreach (var d in changes.Appeared) body.AppendLine("  + " + Label(d));
            body.AppendLine();
        }
        if (changes.Gone.Count > 0)
        {
            body.AppendLine(T("ScanMail_GoneHeader"));
            foreach (var d in changes.Gone) body.AppendLine("  - " + Label(d));
            body.AppendLine();
        }
        if (changes.Appeared.Count == 0 && changes.Gone.Count == 0) { body.AppendLine(T("ScanMail_NoChanges")); body.AppendLine(); }
        body.AppendLine(T("Mail_Footer"));

        try
        {
            await MailSender.SendAsync(settings, subject, body.ToString()).ConfigureAwait(true);
            _report(T("Auto_MailSent", string.Join(", ", MailSender.Recipients(_appData.MailTo))));
        }
        catch (Exception ex)
        {
            var inner = ex; while (inner.InnerException is { } i) inner = i;
            _report(T("Auto_MailFailed", inner.Message));
        }
    }

    private static string Label(ScanKnownDevice d) =>
        d.Name.Length > 0 ? $"{d.Name} ({d.Ip})" : (d.Ip.Length > 0 ? d.Ip : d.Id);
}
