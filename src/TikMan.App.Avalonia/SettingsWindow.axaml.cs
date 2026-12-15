using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using TikMan.Core;
using TikMan.Core.Api;
using TikMan.Core.Discovery;
using TikMan.Core.Localization;
using TikMan.Core.Models;
using TikMan.Core.Storage;

namespace TikMan.App.Avalonia;

public partial class SettingsWindow : Window
{
    // The settings this dialog edits. Snapshotted on open so «Abbrechen» reverts the live AppData
    // instance the fleet reads from (reflection keeps the two lists – XAML + here – from drifting).
    private static readonly string[] Fields =
    {
        "Language", "TemperatureUnit", "PersistDeviceList", "NoInitialScan",
        "CheckForUpdates", "HideNoLoginBanner", "ExpandRowsByDefault",
        "ShowListInfo", "ShowVncNotice", "ShowContactButtons",
        "SnmpCommunity", "PingTimeoutMs", "PingRetries", "PollIntervalSeconds",
        "AutoRefreshEnabled",
        "AllowHttpFallback", "DefaultIgnoreCertErrors", "UseExternalSshClient", "PreferBuiltInSsh",
        "ExternalSshClientPath", "VlcPath", "WinScpPath", "PassPasswordToExternalClients",
        "WebServerAutoStart", "WebServerUseHttps", "WebServerPort", "WebServerUser", "WebServerCertPath",
        "AutoCheckEnabled", "AutoCheckTime", "SmtpHost", "SmtpPort", "SmtpUser", "SmtpUseTls", "NotifyLevel",
        "MailFrom", "MailTo",
        "ScanMailEnabled", "ScanMailTime", "ScanMailOnlyChanges",
        "ThermalCsvEnabled", "ThermalCsvPath", "ThermalCsvIntervalSeconds",
        "SoftwareRendering", "DisableActionLog", "ScanUnpingableHosts", "MaxConcurrentProbes", "CustomPorts",
        "ParallelDeviceReads",
    };

    private readonly AppData _appData = new();
    private readonly Dictionary<string, object?> _original = new();
    // ⚠️ FindControl, not x:Name fields (the recurring Avalonia generator trap) – reliable in the ctor.
    private ComboBox? _languageBox;
    private TextBox? _webPwBox, _smtpPwBox, _certPwBox;
    // What each password box was pre-filled with on open ("*****" stand-in, decrypted value, or "").
    // "Edited" is computed at USE time as `box.Text != initial` – deliberately NOT via TextChanged.
    // ⚠️ Avalonia raises TextBox.TextChanged DEFERRED through the dispatcher, so the old
    // "set the text, THEN subscribe" trick did not work: the event for the pre-fill itself arrived
    // after the subscription, marked the box as user-edited the moment the dialog opened, and the
    // next save re-encrypted the "*****" stand-in over the real password (test mail failed the same
    // way). A text comparison has no ordering to get wrong.
    private string _webPwInitial = "", _smtpPwInitial = "", _certPwInitial = "";
    private bool _webPwAuthoritative;

    // (Edge case: a real password that is literally "*****" would read as "unchanged" – accepted.)
    private bool WebPwEdited => (_webPwBox?.Text ?? "") != _webPwInitial;
    private bool SmtpPwEdited => (_smtpPwBox?.Text ?? "") != _smtpPwInitial;
    private bool CertPwEdited => (_certPwBox?.Text ?? "") != _certPwInitial;

    /// <summary>Pre-fills a password box with a fixed-length stand-in when something is stored, so the field
    /// shows "a password is set" instead of looking empty. The box masks its text, so the stand-in is only
    /// ever seen as five dots. Returns the initial text – comparing against it later decides whether the
    /// stored value is replaced on save (see the field comment above for why no event is used).</summary>
    private static string ShowStoredPassword(TextBox? box, string stored)
    {
        if (box is null) return "";
        var initial = stored.Length > 0 ? "*****" : "";
        if (initial.Length > 0) box.Text = initial;
        return initial;
    }

    /// <summary>Pre-fills a password box with the <b>decrypted</b> password, for a password the user has to
    /// be able to read back rather than merely confirm exists.
    ///
    /// <para>Returns authoritative=true when the real value went in – the caller then always re-saves the
    /// box, so clearing it clears the stored password. Returns false when the blob would not decrypt
    /// (written under another Windows profile): the stand-in is shown instead and only an actual edit is
    /// saved, because saving the box as-is would otherwise destroy a password TikMan only failed to
    /// <i>read</i>. The initial text is returned for the same use-time comparison as the other boxes.</para></summary>
    private static (bool Authoritative, string Initial) ShowPlainPassword(TextBox? box, string encrypted)
    {
        if (box is null) return (false, "");
        var plain = encrypted.Length > 0 ? CredentialProtector.Unprotect(encrypted) : "";
        var authoritative = encrypted.Length == 0 || plain.Length > 0;
        var initial = authoritative ? plain : "*****";
        box.Text = initial;
        return (authoritative, initial);
    }
    private TextBlock? _updateStatus, _ouiStatus, _captureStatus;
    private Button? _checkUpdateButton, _ouiButton, _applyUpdateButton;

    public SettingsWindow() => AvaloniaXamlLoader.Load(this); // XAML previewer

    public SettingsWindow(AppData appData)
    {
        AvaloniaXamlLoader.Load(this);
        _appData = appData;
        foreach (var f in Fields)
            if (typeof(AppData).GetProperty(f) is { } p) _original[f] = p.GetValue(appData);

        _settingsTabs = this.FindControl<TabControl>("SettingsTabs");
        _languageBox = this.FindControl<ComboBox>("LanguageBox");
        _webPwBox = this.FindControl<TextBox>("WebPwBox");
        _smtpPwBox = this.FindControl<TextBox>("SmtpPwBox");
        _certPwBox = this.FindControl<TextBox>("CertPwBox");
        _updateStatus = this.FindControl<TextBlock>("UpdateStatus");
        _ouiStatus = this.FindControl<TextBlock>("OuiStatus");
        _captureStatus = this.FindControl<TextBlock>("CaptureStatus");
        _checkUpdateButton = this.FindControl<Button>("CheckUpdateButton");
        _ouiButton = this.FindControl<Button>("OuiButton");
        _applyUpdateButton = this.FindControl<Button>("ApplyUpdateButton");

        // ⚠️ The web password comes back in the CLEAR, unlike the two below. It is the password the user
        // types into a browser on another machine, so it has to be readable back – a stand-in makes a
        // forgotten one unrecoverable except by resetting it. Authoritative means the box is always saved,
        // so clearing it clears the stored password.
        // Fallback: a blob that will not decrypt (written under a different Windows profile) keeps the
        // stand-in, so saving cannot silently destroy a password TikMan merely failed to read.
        (_webPwAuthoritative, _webPwInitial) = ShowPlainPassword(_webPwBox, _appData.WebServerEncryptedPassword);
        _smtpPwInitial = ShowStoredPassword(_smtpPwBox, _appData.SmtpEncryptedPassword);
        _certPwInitial = ShowStoredPassword(_certPwBox, _appData.WebServerCertPassword);

        // Offer the installed VLC when the field is still empty. ⚠️ Only a path that actually exists is
        // filled in, and only into an empty field – overwriting a chosen player, or presenting a guess as a
        // setting, would both be worse than leaving it blank.
        if (appData.VlcPath is not { Length: > 0 } && Launchers.FindVlc() is { } vlc)
            appData.VlcPath = vlc;

        // And the SFTP client, on every platform – WinSCP, FileZilla or Cyberduck, whichever is installed.
        // Same rule: an existing path, into an empty field only.
        if (appData.WinScpPath is not { Length: > 0 } && Launchers.FindSftpClient() is { } sftp)
            appData.WinScpPath = sftp;

        // Same idea for the SSH client: show the system's own ssh, which is what gets launched when no path
        // is set. An empty box left the user guessing what "external SSH client" would actually run – and
        // gives them the path to edit if they would rather point it at PuTTY.
        if (appData.ExternalSshClientPath is not { Length: > 0 } && Launchers.FindSystemSsh() is { } ssh)
            appData.ExternalSshClientPath = ssh;

        // The language applies on Save (not on every pick) – deliberate: a half-changed dialog that
        // re-translates under the cursor while you are still deciding is worse than one clean switch.
        if (_languageBox is not null) _languageBox.ItemsSource = Enum.GetValues<AppLanguage>();
        // Heat-map unit (°C / °F). Bound SelectedItem, choices filled in code – same pattern as the language box.
        if (this.FindControl<ComboBox>("TempUnitBox") is { } tempBox)
            tempBox.ItemsSource = Enum.GetValues<TikMan.Core.Health.TempUnit>();

        // Thermal-CSV interval: fixed choices with human labels (the enum stores seconds). Filled in code and
        // driven by SelectionChanged, because Avalonia's ComboBox has no SelectedValuePath to bind an int to.
        if (this.FindControl<ComboBox>("ThermalIntervalBox") is { } ivBox)
        {
            ivBox.ItemsSource = _intervals;
            ivBox.SelectedItem = _intervals.FirstOrDefault(o => o.Seconds == _appData.ThermalCsvIntervalSeconds)
                                 ?? _intervals[0];
        }

        // Gate the mail notifications on a configured SMTP server (info + disabled toggles until then).
        UpdateNotificationsGate();

        // ⚠️ Populated in code, not bound. The three choices need real sentences ("TikMan's own SSH
        // terminal"), which a bound enum would render as "BuiltIn"; and the selection has to drive the path
        // row's enabled state, which AppData cannot raise because it is not observable.
        if (this.FindControl<ComboBox>("SshClientBox") is { } sshBox)
        {
            sshBox.ItemsSource = new[]
            {
                new SshClientChoice(SshClientKind.BuiltIn, LocalizationManager.T("Av_SshClientBuiltIn")),
                new SshClientChoice(SshClientKind.System, LocalizationManager.T("Av_SshClientSystem")),
                new SshClientChoice(SshClientKind.ThirdParty, LocalizationManager.T("Av_SshClientThirdParty")),
            };
            sshBox.SelectedIndex = appData.SshClient switch
            {
                SshClientKind.BuiltIn => 0,
                SshClientKind.ThirdParty => 2,
                _ => 1,
            };
            UpdateSshPathEnabled(appData.SshClient);
        }
        // The backup-method dropdown is gone (transport is chosen per device now). An older settings file
        // that pinned Web/Ssh is folded back to Auto so it cannot quietly disable a backup.
        if (appData.BackupMethod != BackupMethod.Auto) appData.BackupMethod = BackupMethod.Auto;
        if (this.FindControl<ComboBox>("NotifyLevelBox") is { } notify)
        {
            notify.ItemsSource = new[]
            {
                new NotifyChoice(NotifyLevel.ErrorsOnly, LocalizationManager.T("Av_NotifyErrorsOnly")),
                new NotifyChoice(NotifyLevel.Info, LocalizationManager.T("Av_NotifyAlways")),
            };
            notify.SelectedIndex = appData.NotifyLevel == NotifyLevel.Info ? 1 : 0;
        }
        // (The update-channel picker moved to the Update tab – see the note in the XAML.)
        if (_captureStatus is not null)
            _captureStatus.Text = ZdpScanner.IsAvailable()
                ? LocalizationManager.T("Av_CaptureOk", ZdpScanner.NpcapVersion() ?? "")
                : LocalizationManager.T("Av_CaptureMissing");
        if (this.FindControl<TextBlock>("ConfigPathText") is { } pathText)
            pathText.Text = DeviceStore.StorageDirectory;

        DataContext = appData;
    }

    /// <summary>Applies the picked SSH client to the settings and to the path row's enabled state.
    /// <para>⚠️ Written straight through to <see cref="AppData.SshClient"/>, which is itself a view over the
    /// two stored flags – so the pair can never end up both set.</para></summary>
    private void OnSshClientChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (sender is not ComboBox { SelectedItem: SshClientChoice choice }) return;
        _appData.SshClient = choice.Kind;
        UpdateSshPathEnabled(choice.Kind);
    }

    private void OnNotifyLevelChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (sender is ComboBox { SelectedItem: NotifyChoice choice }) _appData.NotifyLevel = choice.Level;
    }

    /// <summary>The path box only means anything for a third-party client: the built-in terminal is inside
    /// TikMan and the system client is found by the OS, so an editable path beside either of those would
    /// invite a setting that changes nothing.</summary>
    private void UpdateSshPathEnabled(SshClientKind kind)
    {
        var on = kind == SshClientKind.ThirdParty;
        if (this.FindControl<TextBlock>("SshPathLabel") is { } label) label.IsEnabled = on;
        if (this.FindControl<TextBox>("SshPathBox") is { } box) box.IsEnabled = on;
        if (this.FindControl<Button>("SshPathPick") is { } pick) pick.IsEnabled = on;
    }

    /// <summary>Fills a path box from a file picker. The button carries the target box's name in its Tag,
    /// so one handler serves all of them.</summary>
    private async void OnPickPath(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.Tag is not string boxName) return;
        if (this.FindControl<TextBox>(boxName) is not { } box) return;

        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = LocalizationManager.T("Av_PickProgram"),
            AllowMultiple = false,
        });
        var path = files.FirstOrDefault()?.TryGetLocalPath();
        if (!string.IsNullOrEmpty(path)) box.Text = path;
    }

    /// <summary>Opens the IEEE OUI registry page – the source the downloaded list comes from.</summary>
    private void OnOpenOuiSource(object? sender, RoutedEventArgs e)
    {
        try
        {
            var url = "https://standards-oui.ieee.org/";
            if (OperatingSystem.IsWindows())
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true });
            else if (OperatingSystem.IsMacOS()) System.Diagnostics.Process.Start("open", url);
            else System.Diagnostics.Process.Start("xdg-open", url);
        }
        catch { /* no browser – the URL is in the tooltip either way */ }
    }

    private void OnOpenConfigFolder(object? sender, RoutedEventArgs e)
    {
        try
        {
            var dir = DeviceStore.StorageDirectory;
            Directory.CreateDirectory(dir);
            if (OperatingSystem.IsWindows())
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(dir) { UseShellExecute = true });
            else if (OperatingSystem.IsMacOS()) System.Diagnostics.Process.Start("open", dir);
            else System.Diagnostics.Process.Start("xdg-open", dir);
        }
        catch { /* no file manager – the path is shown above either way */ }
    }

    /// <summary>Puts every setting back to its default. ⚠️ Devices and their stored logins are untouched:
    /// this resets preferences, and wiping the inventory from a "reset settings" button would be a nasty
    /// surprise – there is a separate, confirmed action for that.</summary>
    private async void OnResetDefaults(object? sender, RoutedEventArgs e)
    {
        if (!await ConfirmWindow.AskAsync(this, LocalizationManager.T("Av_ResetConfirm"),
                LocalizationManager.T("Av_ResetDefaults")))
            return;

        var defaults = new AppData();
        foreach (var name in Fields)
        {
            var prop = typeof(AppData).GetProperty(name);
            if (prop is { CanWrite: true }) prop.SetValue(_appData, prop.GetValue(defaults));
        }
        // Rebind so the controls show the restored values.
        DataContext = null;
        DataContext = _appData;
    }

    /// <summary>Wipes the config folder and restarts, so TikMan comes up as if freshly installed.
    ///
    /// <para>⚠️ The restart is not a courtesy, it is what makes the reset stick: this process still holds the
    /// live <see cref="AppData"/>, and the next save – closing this dialog is already one – would write the
    /// devices and settings straight back over the files just deleted. So nothing is saved from here on, and
    /// the process ends immediately.</para></summary>
    private async void OnFactoryReset(object? sender, RoutedEventArgs e)
    {
        var status = this.FindControl<TextBlock>("FactoryResetStatus");
        if (!await ConfirmWindow.AskAsync(this, LocalizationManager.T("Av_FactoryResetConfirm"),
                LocalizationManager.T("Av_FactoryReset")))
            return;

        try
        {
            DeviceStore.ResetToFactoryState();

            // Relaunch before quitting. Environment.ProcessPath is the real executable in every shape we
            // ship – single-file exe, AppImage and the binary inside the .app bundle.
            if (Environment.ProcessPath is { Length: > 0 } exe)
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(exe)
                {
                    UseShellExecute = false,
                    WorkingDirectory = Path.GetDirectoryName(exe) ?? "",
                });
        }
        catch (Exception ex)
        {
            if (status is not null)
            {
                status.Text = LocalizationManager.T("Av_FactoryResetFailed") + " " + ex.Message;
                status.IsVisible = true;
            }
            return;
        }

        // Environment.Exit, not Shutdown(): a graceful shutdown runs the save paths we are trying to avoid.
        Environment.Exit(0);
    }

    /// <summary>Sends a mail with the settings currently in the dialog, so they can be checked now instead
    /// of at 03:00 tomorrow.
    ///
    /// <para>⚠️ Uses the password typed into the box if there is one, and the stored one otherwise – the
    /// password field is deliberately not data-bound (an empty box means "unchanged"), so reading only the
    /// saved value would test the old password after the user had just corrected it.</para></summary>
    private async void OnSendTestMail(object? sender, RoutedEventArgs e)
    {
        var status = this.FindControl<TextBlock>("TestMailStatus");
        var button = this.FindControl<Button>("TestMailButton");
        if (status is null) return;

        // ⚠️ Only override with the box's text when the user ACTUALLY edited it (text differs from the
        // pre-filled stand-in), never just "the box is non-empty": on reopen the box holds "*****"
        // (see ShowStoredPassword), and testing with that instead of the stored password made a
        // correctly-saved password look wrong. When unchanged, use the stored one – exactly what the
        // scheduled run and Save do.
        var settings = AutoCheck.SettingsFrom(_appData);
        if (SmtpPwEdited) settings = settings with { Password = _smtpPwBox?.Text ?? "" };

        // Validate first: SmtpClient cannot do implicit TLS (465) and would otherwise fail as a timeout
        // minutes later instead of saying what is wrong.
        if (MailSender.Validate(settings) is { Length: > 0 } problem)
        {
            status.Text = problem;
            status.Foreground = new SolidColorBrush(Color.FromRgb(0xC6, 0x28, 0x28));
            return;
        }

        if (button is not null) button.IsEnabled = false;
        status.Foreground = Brushes.Gray;
        status.Text = LocalizationManager.T("Av_TestMailSending");
        try
        {
            await MailSender.SendAsync(settings,
                LocalizationManager.T("Av_TestMailSubject"),
                LocalizationManager.T("Av_TestMailBody", Environment.MachineName));
            status.Text = LocalizationManager.T("Av_TestMailOk",
                string.Join(", ", MailSender.Recipients(_appData.MailTo)));
            status.Foreground = new SolidColorBrush(Color.FromRgb(0x2E, 0x7D, 0x32));
        }
        catch (Exception ex)
        {
            // SMTP buries the real reason (auth rejected, host not resolved) an exception or two down.
            var inner = ex; while (inner.InnerException is { } i) inner = i;
            status.Text = LocalizationManager.T("Av_TestMailFailed", inner.Message);
            status.Foreground = new SolidColorBrush(Color.FromRgb(0xC6, 0x28, 0x28));
        }
        finally { if (button is not null) button.IsEnabled = true; }
    }

    private AppUpdater.Available? _pendingUpdate;

    /// <summary>Checks GitHub for a newer TikMan. Two questions, in order: is there a newer version at all
    /// (version-only, always works), and is there an asset this platform can actually install? Only when
    /// both hold – and the layout is swappable – does the "update &amp; restart" button appear.</summary>
    private async void OnCheckUpdate(object? sender, RoutedEventArgs e)
    {
        if (_updateStatus is null) return;
        if (_checkUpdateButton is not null) _checkUpdateButton.IsEnabled = false;
        if (_applyUpdateButton is not null) _applyUpdateButton.IsVisible = false;
        _pendingUpdate = null;
        _updateStatus.Text = LocalizationManager.T("Av_Checking");
        try
        {
            // ⚠️ Three components, never Version.ToString() – see TikMan.Core.AppVersion.
            var current = AppVersion.Current(typeof(SettingsWindow).Assembly);
            var check = await AppUpdater.CheckVersionAsync(current);
            switch (check.Status)
            {
                // ⚠️ Distinct from "up to date": a rate-limited or offline check must NOT claim the user has the
                // latest. GitHub's unauthenticated API allows only 60 requests/hour per IP.
                case AppUpdater.VersionCheck.RateLimited:
                    _updateStatus.Text = LocalizationManager.T("Av_CheckRateLimited"); return;
                case AppUpdater.VersionCheck.Failed:
                    _updateStatus.Text = LocalizationManager.T("Av_CheckOffline"); return;
                case AppUpdater.VersionCheck.UpToDate:
                    _updateStatus.Text = LocalizationManager.T("Av_UpToDate", AppVersion.Text(current)); return;
            }

            _updateStatus.Text = LocalizationManager.T("Av_NewVersion", AppVersion.Text(check.Latest!), check.ReleaseName);
            if (!SelfUpdate.IsSupported) return;                       // macOS bundle etc. – report only
            _pendingUpdate = await AppUpdater.CheckPlatformAssetAsync(current);
            if (_pendingUpdate is not null && _applyUpdateButton is not null)
                _applyUpdateButton.IsVisible = true;                   // an installable asset exists
        }
        catch (Exception ex) { _updateStatus.Text = LocalizationManager.T("Av_CheckFailed", ex.Message); }
        finally { if (_checkUpdateButton is not null) _checkUpdateButton.IsEnabled = true; }
    }

    /// <summary>Downloads the platform asset, swaps it in and restarts. The successor deletes the file it
    /// replaced; this process shuts down as soon as the new one is launched.</summary>
    private async void OnApplyUpdate(object? sender, RoutedEventArgs e)
    {
        if (_pendingUpdate is null || _updateStatus is null) return;
        if (_applyUpdateButton is not null) _applyUpdateButton.IsEnabled = false;
        if (_checkUpdateButton is not null) _checkUpdateButton.IsEnabled = false;
        _updateStatus.Text = LocalizationManager.T("Av_Downloading");
        try
        {
            // Modal progress: the app is being replaced, so nothing else should be clickable meanwhile.
            var dlg = new UpdateProgressWindow(_pendingUpdate);
            await dlg.ShowDialog(this);
            if (dlg.Succeeded)
            {
                _updateStatus.Text = LocalizationManager.T("Av_Restarting");
                (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.Shutdown();
                SelfUpdate.ExitSoon(TimeSpan.FromSeconds(4));   // backstop so the old exe is released + deletable
                return;
            }
            _updateStatus.Text = LocalizationManager.T("Av_UpdateFailed");
        }
        catch (Exception ex) { _updateStatus.Text = LocalizationManager.T("Av_CheckFailed", ex.Message); }
        finally
        {
            if (_applyUpdateButton is not null) _applyUpdateButton.IsEnabled = true;
            if (_checkUpdateButton is not null) _checkUpdateButton.IsEnabled = true;
        }
    }

    /// <summary>Downloads the public IEEE OUI list next to the executable, so MAC-vendor lookups cover every
    /// registered vendor. <see cref="OuiLookup"/> reads the file once per process, so it takes effect on the
    /// next start – the status says so rather than pretending it's live.</summary>
    private async void OnDownloadOui(object? sender, RoutedEventArgs e)
    {
        if (_ouiStatus is null) return;
        if (_ouiButton is not null) _ouiButton.IsEnabled = false;
        _ouiStatus.Text = LocalizationManager.T("Av_OuiDownloading");
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(2) };
            var bytes = await http.GetByteArrayAsync("https://standards-oui.ieee.org/oui/oui.txt");
            if (bytes.Length < 100_000) throw new InvalidOperationException("unexpected size " + bytes.Length);
            await File.WriteAllBytesAsync(Path.Combine(AppContext.BaseDirectory, "oui.txt"), bytes);
            _ouiStatus.Text = LocalizationManager.T("Av_OuiDone", (bytes.Length / 1024 / 1024).ToString());
        }
        catch (Exception ex) { _ouiStatus.Text = LocalizationManager.T("Av_OuiFailed", ex.Message); }
        finally { if (_ouiButton is not null) _ouiButton.IsEnabled = true; }
    }

    private void OnSave(object? sender, RoutedEventArgs e)
    {
        // ⚠️ Only a box whose text actually differs from what it was pre-filled with replaces its stored
        // password – the SMTP and certificate boxes show a stand-in, so "non-empty" does not mean "newly
        // typed". Clearing an edited box clears the stored password, which is the only way to remove one.
        // The web password is the exception: pre-filled in the clear and therefore authoritative, so an
        // untouched save simply re-writes the same value.
        if (_webPwAuthoritative || WebPwEdited)
            _appData.WebServerEncryptedPassword = Encrypt(_webPwBox?.Text);
        if (SmtpPwEdited)
            _appData.SmtpEncryptedPassword = Encrypt(_smtpPwBox?.Text);
        if (CertPwEdited)
            _appData.WebServerCertPassword = Encrypt(_certPwBox?.Text);

        // ⚠️ NOT swallowed. This used to be `catch { }`, so a settings write that failed looked exactly like
        // a successful one – the dialog closed, and the setting (a just-typed password, say) was silently
        // gone by the next start. Tell the user instead of letting them find out later.
        try { DeviceStore.Save(_appData); }
        catch (Exception ex)
        {
            if (this.FindControl<TextBlock>("SaveError") is { } err)
            {
                err.Text = LocalizationManager.T("Av_SettingsSaveFailed", ex.Message);
                err.IsVisible = true;
            }
            return; // stay open, so the entered values are not lost along with the write
        }

        LocalizationManager.Instance.Apply(_appData.Language); // switch the whole UI live if the language changed
        Close();
    }

    private static string Encrypt(string? typed) =>
        typed is { Length: > 0 } ? CredentialProtector.Protect(typed) : "";

    private void OnCancel(object? sender, RoutedEventArgs e)
    {
        foreach (var f in Fields)
            if (typeof(AppData).GetProperty(f) is { } p && _original.TryGetValue(f, out var v)) p.SetValue(_appData, v);
        Close();
    }

    // ---- notifications gate (needs a configured SMTP server) ----

    /// <summary>Whether enough of the SMTP server is filled in to actually send: a host, a From and a To.</summary>
    private bool SmtpConfigured() =>
        _appData.SmtpHost.Trim().Length > 0 && _appData.MailFrom.Trim().Length > 0 && _appData.MailTo.Trim().Length > 0;

    /// <summary>Shows the "configure SMTP first" note and disables the e-mail-notification toggles until the
    /// SMTP server is set – and forces them off while it isn't, so a notification can't be armed with no way to
    /// send it. The thermal CSV is untouched (it needs no SMTP). Re-run on open and when this tab is shown, so
    /// it reflects SMTP fields the user just edited on the other tab.</summary>
    private void UpdateNotificationsGate()
    {
        var ok = SmtpConfigured();
        if (this.FindControl<Border>("SmtpRequiredInfo") is { } info) info.IsVisible = !ok;
        foreach (var name in new[] { "AutoCheckBox", "ScanMailBox" })
            if (this.FindControl<CheckBox>(name) is { } cb)
            {
                cb.IsEnabled = ok;
                if (!ok) cb.IsChecked = false;   // no mail notification without a way to send it
            }
    }

    /// <summary>Set AFTER the XAML has loaded. ⚠️ The TabControl raises SelectionChanged for its initial
    /// selection DURING the load, before the ctor's FindControl calls have run; the handler must not call
    /// FindControl then (it throws "no parent name scope" mid-load). While this is still null the handler is a
    /// no-op, which is fine – the ctor runs the gate once explicitly.</summary>
    private TabControl? _settingsTabs;

    private void OnSettingsTabChanged(object? sender, SelectionChangedEventArgs e)
    {
        // ⚠️ SelectionChanged bubbles from inner combos too – only act on the TabControl's own change.
        if (_settingsTabs is null || !ReferenceEquals(e.Source, _settingsTabs)) return;
        UpdateNotificationsGate();
    }

    // ---- thermal CSV controls ----

    private sealed record IntervalOption(int Seconds, string Label) { public override string ToString() => Label; }

    private static readonly IntervalOption[] _intervals =
    {
        new(30, "30 s"), new(60, "1 min"), new(120, "2 min"), new(180, "3 min"),
        new(300, "5 min"), new(900, "15 min"), new(3600, "1 h"),
    };

    private void OnThermalIntervalChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (sender is ComboBox { SelectedItem: IntervalOption o }) _appData.ThermalCsvIntervalSeconds = o.Seconds;
    }

    private async void OnBrowseThermalCsv(object? sender, RoutedEventArgs e)
    {
        var sp = TopLevel.GetTopLevel(this)?.StorageProvider;
        if (sp is null) return;
        var file = await sp.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Thermal history CSV",
            SuggestedFileName = "tikman-thermals.csv",
            DefaultExtension = "csv",
            ShowOverwritePrompt = false,   // we APPEND, so an existing file is expected, not overwritten
            FileTypeChoices = new[] { new FilePickerFileType("CSV") { Patterns = new[] { "*.csv" } } },
        });
        var path = file?.TryGetLocalPath();
        if (string.IsNullOrEmpty(path)) return;
        _appData.ThermalCsvPath = path;
        // AppData is not observable, so push the value into the (two-way) box explicitly.
        if (this.FindControl<TextBox>("ThermalPathBox") is { } box) box.Text = path;
    }
}

/// <summary>One entry in the SSH-client dropdown. <see cref="ToString"/> is what the ComboBox renders, so
/// the item carries its own label instead of needing a template or a converter.</summary>
internal sealed record SshClientChoice(SshClientKind Kind, string Label)
{
    public override string ToString() => Label;
}

/// <summary>One entry in the "when to send a mail" dropdown – same idea as <see cref="SshClientChoice"/>.</summary>
internal sealed record NotifyChoice(NotifyLevel Level, string Label)
{
    public override string ToString() => Label;
}
