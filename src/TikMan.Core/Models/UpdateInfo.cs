namespace TikMan.Core.Models;

/// <summary>Representation of /system/package/update.</summary>
public class UpdateInfo
{
    public string Channel { get; set; } = "";
    public string InstalledVersion { get; set; } = "";
    public string LatestVersion { get; set; } = "";
    public string Status { get; set; } = "";

    /// <summary>RouterBOARD boot firmware, from /system/routerboard: the one currently running
    /// ("current-firmware") and the one bundled with the installed RouterOS that a routerboard upgrade would
    /// flash ("upgrade-firmware"). Both "" on CHR/x86 installs (no RouterBOARD) and on non-MikroTik gear.</summary>
    public string RouterbootCurrent { get; set; } = "";
    public string RouterbootUpgrade { get; set; } = "";

    public bool UpdateAvailable =>
        LatestVersion != "" && InstalledVersion != "" && LatestVersion != InstalledVersion;

    /// <summary>The RouterBOARD firmware lags the installed RouterOS – a routerboard upgrade + reboot is
    /// pending. Only meaningful when both values were read.</summary>
    public bool RouterbootUpgradeAvailable =>
        RouterbootCurrent != "" && RouterbootUpgrade != "" && RouterbootCurrent != RouterbootUpgrade;
}
