using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace TikMan.Core.Storage;

/// <summary>Checks GitHub for a newer TikMan release and downloads the asset that matches the running
/// build's variant (win-x64 / win-arm64, self-contained or framework-dependent). The swap itself – run
/// the new exe, delete the old one – is done by the app, because a running exe can't delete itself.</summary>
public static class AppUpdater
{
    private const string LatestReleaseApi = "https://api.github.com/repos/pgadient/TikMan/releases/latest";

    public sealed record Available(Version Version, string ReleaseName, string AssetName, string DownloadUrl);

    public enum Outcome { UpToDate, UpdateAvailable, Failed }
    public sealed record Result(Outcome Outcome, Available? Update);

    /// <summary>The newest release on GitHub if it is strictly newer than <paramref name="current"/>
    /// and it ships an asset for this build's variant; null otherwise (including on any network/parse
    /// error – a failed check must never get in the way of starting up).</summary>
    public static async Task<Available?> CheckAsync(Version current, string currentExeName,
        CancellationToken ct = default) => (await CheckDetailedAsync(current, currentExeName, ct)).Update;

    /// <summary>Like <see cref="CheckAsync"/> but reports why it found nothing – up to date, or the
    /// check failed (offline / rate-limited / no asset for this variant) – so the settings screen can
    /// tell the user which it was.</summary>
    public static async Task<Result> CheckDetailedAsync(Version current, string currentExeName,
        CancellationToken ct = default)
    {
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(8) };
            http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("TikMan", current.ToString()));
            http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));

            var json = await http.GetStringAsync(LatestReleaseApi, ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            var tag = root.TryGetProperty("tag_name", out var t) ? t.GetString() ?? "" : "";
            if (!TryParseVersion(tag, out var latest)) return new Result(Outcome.Failed, null);
            if (latest <= current) return new Result(Outcome.UpToDate, null);
            var releaseName = root.TryGetProperty("name", out var rn) ? rn.GetString() ?? "" : "";
            if (releaseName.Length == 0) releaseName = tag;

            var variant = VariantSuffix(currentExeName); // e.g. "win-x64" or "win-arm64-fdd"
            if (!root.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array)
                return new Result(Outcome.Failed, null);

            Result? scFallback = null;   // fdd → self-contained migration, see below
            foreach (var a in assets.EnumerateArray())
            {
                var name = a.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
                var url = a.TryGetProperty("browser_download_url", out var u) ? u.GetString() ?? "" : "";
                // The name must be a bare filename (no path) and the URL an https GitHub URL – belt and
                // braces on top of the already-TLS API response. Then match this build's arch (win-x64/arm64).
                if (!IsTrustedGithubUrl(url) || !IsSafeAssetName(name) ||
                    !name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
                    !name.Contains(variant, StringComparison.OrdinalIgnoreCase))
                    continue;

                if (IsFdd(name) == IsFdd(currentExeName))
                    return new Result(Outcome.UpdateAvailable, new Available(latest, releaseName, name, url));

                // ⚠️ We're an -fdd build and this is the self-contained asset of the same arch. Keep it as a
                // fallback: if no -fdd asset shows up, migrate to self-contained rather than strand this
                // install. That is what makes dropping the -fdd builds safe – a self-contained exe always
                // runs, with or without a .NET runtime. Never the reverse (a self-contained install must not
                // be handed an -fdd build that then needs a runtime which may be missing).
                if (IsFdd(currentExeName) && !IsFdd(name))
                    scFallback ??= new Result(Outcome.UpdateAvailable, new Available(latest, releaseName, name, url));
            }
            return scFallback ?? new Result(Outcome.Failed, null); // newer version, but no asset for this variant
        }
        catch (Exception) { return new Result(Outcome.Failed, null); } // offline / rate-limited / bad JSON
    }

    /// <summary>Outcome of a version-only check. ⚠️ <see cref="RateLimited"/> and <see cref="Failed"/> are kept
    /// distinct from <see cref="UpToDate"/> on purpose: the old check swallowed every error into "up to date",
    /// so a rate-limited or offline check looked identical to "you have the latest" and the user was told the
    /// wrong thing. Now the UI can say "couldn't check" instead.</summary>
    public enum VersionCheck { UpToDate, UpdateAvailable, Failed, RateLimited }

    public sealed record VersionResult(VersionCheck Status, Version? Latest, string ReleaseName);

    /// <summary>A newer release, ignoring assets entirely: is there a newer TikMan at all?
    /// <para>⚠️ Deliberately separate from <see cref="CheckDetailedAsync"/>, which only reports success when
    /// the release ships an asset matching <i>this build's</i> variant (TikMan-x.y-win-arch[-fdd].exe). The
    /// cross-platform (Avalonia) client has no such per-variant exe on the release, so that check would
    /// report "failed" for every genuinely newer version. This one just compares the tag, so a client that
    /// can't self-update can still honestly say "a newer version exists".</para>
    /// Reports <see cref="VersionCheck.Failed"/>/<see cref="VersionCheck.RateLimited"/> on error – never
    /// throws, so it can't block startup.</summary>
    public static async Task<VersionResult> CheckVersionAsync(Version current, CancellationToken ct = default)
    {
        var fetch = await FetchLatestAsync(current, ct).ConfigureAwait(false);
        if (fetch.Kind == FetchKind.RateLimited) return new VersionResult(VersionCheck.RateLimited, null, "");
        if (fetch.Kind == FetchKind.Failed) return new VersionResult(VersionCheck.Failed, null, "");
        try
        {
            using var doc = JsonDocument.Parse(fetch.Json);
            var root = doc.RootElement;
            var tag = root.TryGetProperty("tag_name", out var t) ? t.GetString() ?? "" : "";
            if (!TryParseVersion(tag, out var latest)) return new VersionResult(VersionCheck.Failed, null, "");
            var name = root.TryGetProperty("name", out var rn) ? rn.GetString() ?? "" : "";
            if (name.Length == 0) name = tag;
            return latest > current
                ? new VersionResult(VersionCheck.UpdateAvailable, latest, name)
                : new VersionResult(VersionCheck.UpToDate, latest, name);
        }
        catch (Exception) { return new VersionResult(VersionCheck.Failed, null, ""); }
    }

    /// <summary>How the running build is able to replace itself in place.</summary>
    public enum SelfUpdateKind
    {
        /// <summary>Single-file Windows exe – the successor deletes the old file (see the "--replaced" flag).</summary>
        WindowsExe,
        /// <summary>Linux AppImage – one file, so it can be overwritten and re-executed.</summary>
        LinuxAppImage,
        /// <summary>No in-place update (macOS bundle, or an unrecognised layout): report only.</summary>
        None,
    }

    /// <summary>What this process can do about an update. macOS is deliberately <see cref="SelfUpdateKind.None"/>:
    /// swapping a running, unsigned <c>.app</c> bundle underneath Gatekeeper is not something to do behind the
    /// user's back – the app reports the new version and lets them install it.</summary>
    public static SelfUpdateKind CurrentSelfUpdateKind()
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) return SelfUpdateKind.WindowsExe;
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux) &&
            Environment.GetEnvironmentVariable("APPIMAGE") is { Length: > 0 })
            return SelfUpdateKind.LinuxAppImage;
        return SelfUpdateKind.None;
    }

    /// <summary>Finds the release asset for <b>this platform</b> for the cross-platform (Avalonia) client.
    /// <para>Expected asset names on the GitHub release – if they aren't there, this returns null and the
    /// caller simply reports the new version instead of pretending it can update:</para>
    /// <code>
    /// Windows : TikMan-&lt;version&gt;-win-x64.exe    (or -win-arm64.exe, plus -fdd variants)
    /// Linux   : TikMan-&lt;version&gt;-x86_64.AppImage          (or -aarch64.AppImage)
    /// macOS   : TikMan-&lt;version&gt;-macos.tar.gz              (reported, never swapped automatically)
    /// </code>
    /// The Windows names are the WPF client's names on purpose – see <see cref="MatchesThisPlatform"/>.</summary>
    public static async Task<Available?> CheckPlatformAssetAsync(Version current, CancellationToken ct = default) =>
        await CheckPlatformAssetAsync(current, CurrentExeName(), ct).ConfigureAwait(false);

    /// <summary>As above, but told which exe is running so it can pick the matching naming scheme. See
    /// <see cref="MatchesThisPlatform"/> for why that matters during the WPF → Avalonia migration.</summary>
    public static async Task<Available?> CheckPlatformAssetAsync(Version current, string currentExeName,
        CancellationToken ct = default)
    {
        var fetch = await FetchLatestAsync(current, ct).ConfigureAwait(false);
        if (fetch.Kind != FetchKind.Ok) return null;   // rate-limited / offline → caller reports the version only
        try
        {
            using var doc = JsonDocument.Parse(fetch.Json);
            var root = doc.RootElement;
            var tag = root.TryGetProperty("tag_name", out var t) ? t.GetString() ?? "" : "";
            if (!TryParseVersion(tag, out var latest) || latest <= current) return null;
            var releaseName = root.TryGetProperty("name", out var rn) ? rn.GetString() ?? "" : "";
            if (releaseName.Length == 0) releaseName = tag;
            if (!root.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array) return null;

            Available? scFallback = null;   // fdd → self-contained migration, see below
            foreach (var a in assets.EnumerateArray())
            {
                var name = a.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
                var url = a.TryGetProperty("browser_download_url", out var u) ? u.GetString() ?? "" : "";
                if (!IsTrustedGithubUrl(url) || !IsSafeAssetName(name) || !MatchesThisPlatform(name)) continue;

                if (IsFdd(name) == IsFdd(currentExeName)) return new Available(latest, releaseName, name, url);

                // ⚠️ We're an -fdd build and this is the self-contained asset for this platform. Keep it as a
                // fallback so dropping the -fdd builds migrates fdd installs to self-contained instead of
                // stranding them – self-contained always runs, runtime present or not. Never the reverse:
                // handing a self-contained install the -fdd build would leave it needing a runtime that may
                // not be there.
                if (IsFdd(currentExeName) && !IsFdd(name)) scFallback ??= new Available(latest, releaseName, name, url);
            }
            return scFallback; // exact match wins; else the self-contained fallback for an fdd install, or null
        }
        catch (Exception) { return null; }
    }

    private static string CurrentExeName()
    {
        try { return Path.GetFileName(Environment.ProcessPath ?? ""); } catch { return ""; }
    }

    // ---- shared fetch of /releases/latest, with an ETag cache -----------------------------------------

    private enum FetchKind { Ok, RateLimited, Failed }
    private sealed record Fetch(FetchKind Kind, string Json);

    /// <summary>Fetches the latest-release JSON, sending the cached ETag as <c>If-None-Match</c>. A 304 "not
    /// modified" reuses the cached body AND — crucially — does NOT count against GitHub's unauthenticated
    /// 60/hour limit, so repeated checks (every startup, the nightly check, the Settings button) stop burning
    /// through it. A 403/429 with no remaining budget is reported as <see cref="FetchKind.RateLimited"/> so the
    /// UI can say "try again later" instead of silently claiming "up to date". Never throws.</summary>
    private static async Task<Fetch> FetchLatestAsync(Version current, CancellationToken ct)
    {
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(8) };
            http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("TikMan", current.ToString()));
            http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));

            var cache = LoadCache();
            using var req = new HttpRequestMessage(HttpMethod.Get, LatestReleaseApi);
            if (cache is not null) req.Headers.TryAddWithoutValidation("If-None-Match", cache.Etag);

            using var resp = await http.SendAsync(req, ct).ConfigureAwait(false);

            if (resp.StatusCode == System.Net.HttpStatusCode.NotModified && cache is not null)
                return new Fetch(FetchKind.Ok, cache.Body);          // unchanged – free, not rate-limit-counted

            if ((resp.StatusCode == System.Net.HttpStatusCode.Forbidden || (int)resp.StatusCode == 429)
                && IsRateLimited(resp))
                return new Fetch(FetchKind.RateLimited, "");

            if (!resp.IsSuccessStatusCode) return new Fetch(FetchKind.Failed, "");

            var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            var etag = resp.Headers.ETag?.Tag ?? "";
            if (etag.Length > 0 && body.Length > 0) SaveCache(etag, body);
            return new Fetch(FetchKind.Ok, body);
        }
        catch (Exception) { return new Fetch(FetchKind.Failed, ""); }
    }

    /// <summary>GitHub signals an exhausted hourly budget with 403/429 + <c>X-RateLimit-Remaining: 0</c>.</summary>
    private static bool IsRateLimited(HttpResponseMessage resp)
    {
        if (resp.Headers.TryGetValues("X-RateLimit-Remaining", out var vals))
            foreach (var v in vals) if (v.Trim() == "0") return true;
        return false;
    }

    private sealed record ReleaseCache(string Etag, string Body);
    private static readonly object CacheGate = new();

    private static string CachePath()
    {
        try { return Path.Combine(DeviceStore.StorageDirectory, "update-cache.json"); }
        catch { return ""; }
    }

    private static ReleaseCache? LoadCache()
    {
        try
        {
            var p = CachePath();
            if (p.Length == 0 || !File.Exists(p)) return null;
            var c = JsonSerializer.Deserialize<ReleaseCache>(File.ReadAllText(p));
            return c is { Etag.Length: > 0, Body.Length: > 0 } ? c : null;
        }
        catch { return null; }   // a corrupt cache just means a normal (counted) fetch next time
    }

    private static void SaveCache(string etag, string body)
    {
        try
        {
            var p = CachePath();
            if (p.Length == 0) return;
            lock (CacheGate) File.WriteAllText(p, JsonSerializer.Serialize(new ReleaseCache(etag, body)));
        }
        catch { /* best-effort – the cache is only an optimisation */ }
    }

    /// <summary>Whether a release asset is the build for this platform.
    /// <para>Windows uses the <b>same</b> asset names the WPF client has always used –
    /// <c>TikMan-&lt;ver&gt;-win-&lt;arch&gt;[-fdd].exe</c> – deliberately, because that is what makes the
    /// WPF → Avalonia migration free: an installed WPF client can never be changed, it will forever ask for
    /// exactly those names, so publishing the Avalonia build under them turns every WPF install into an
    /// Avalonia install on its next update (same <c>--replaced</c> handshake, same settings file). After
    /// that the exe is still called <c>TikMan-…-win-x64.exe</c>, so this same rule keeps it updating.</para>
    /// <para>⚠️ The consequence: one Windows exe per variant per release. If a release ever shipped both a
    /// WPF and an Avalonia build for the same variant, clients would pick whichever the API happened to list
    /// first. Publish one or the other, never both.</para></summary>
    private static bool MatchesThisPlatform(string name)
    {
        var arch = RuntimeInformation.ProcessArchitecture;
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            if (!name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) return false;
            return arch switch
            {
                Architecture.Arm64 => name.Contains("win-arm64", StringComparison.OrdinalIgnoreCase),
                Architecture.X64 => name.Contains("win-x64", StringComparison.OrdinalIgnoreCase),
                _ => false,
            };
        }
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
        {
            if (!name.EndsWith(".AppImage", StringComparison.OrdinalIgnoreCase)) return false;
            return arch switch
            {
                Architecture.Arm64 => name.Contains("aarch64", StringComparison.OrdinalIgnoreCase) ||
                                      name.Contains("arm64", StringComparison.OrdinalIgnoreCase),
                Architecture.X64 => name.Contains("x86_64", StringComparison.OrdinalIgnoreCase) ||
                                    name.Contains("x64", StringComparison.OrdinalIgnoreCase),
                _ => false,
            };
        }
        if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
            return name.Contains("macos", StringComparison.OrdinalIgnoreCase) &&
                   name.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase);
        return false;
    }

    /// <summary>Downloads the release asset next to the current executable and returns its full path;
    /// null if the download fails or looks empty/too small to be a real single-file exe.</summary>
    public static async Task<string?> DownloadAsync(Available update, string targetDirectory,
        IProgress<double>? progress = null, CancellationToken ct = default)
    {
        // Re-check the guards here too – DownloadAsync must never trust its input blindly. The asset
        // name is reduced to a bare filename so it can't escape the target directory.
        if (!IsTrustedGithubUrl(update.DownloadUrl) || !IsSafeAssetName(update.AssetName)) return null;
        var path = Path.Combine(targetDirectory, Path.GetFileName(update.AssetName));
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
            http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("TikMan", update.Version.ToString()));
            using var resp = await http.GetAsync(update.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct)
                .ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();
            var total = resp.Content.Headers.ContentLength ?? -1;

            await using (var src = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
            await using (var dst = File.Create(path))
            {
                var buffer = new byte[81920];
                long read = 0;
                int n;
                while ((n = await src.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                {
                    await dst.WriteAsync(buffer.AsMemory(0, n), ct).ConfigureAwait(false);
                    read += n;
                    if (total > 0) progress?.Report((double)read / total);
                }
            }

            // A real single-file TikMan build is several MB; a truncated download or an HTML error page
            // would be tiny. Reject anything implausibly small rather than launch a broken file.
            if (new FileInfo(path).Length < 1_000_000) { TryDelete(path); return null; }
            return path;
        }
        catch (Exception)
        {
            TryDelete(path);
            return null;
        }
    }

    /// <summary>The variant suffix of an exe name ("win-x64", "win-arm64", possibly with "-fdd"),
    /// or a best guess from the current process architecture when the file was renamed.</summary>
    private static string VariantSuffix(string exeName)
    {
        var m = Regex.Match(exeName, @"win-(x64|arm64)", RegexOptions.IgnoreCase);
        if (m.Success) return m.Value.ToLowerInvariant();
        // Renamed file – fall back to the actual architecture. x86 maps to a suffix no asset carries,
        // so a 32-bit process never grabs an incompatible x64 build.
        return System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture switch
        {
            System.Runtime.InteropServices.Architecture.Arm64 => "win-arm64",
            System.Runtime.InteropServices.Architecture.X64 => "win-x64",
            _ => "win-none",
        };
    }

    private static bool IsFdd(string exeName) => exeName.Contains("-fdd", StringComparison.OrdinalIgnoreCase);

    /// <summary>The download URL must be HTTPS and on a GitHub host – GitHub serves release assets from
    /// github.com (which redirects) and *.githubusercontent.com. Nothing else is accepted.</summary>
    private static bool IsTrustedGithubUrl(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) &&
        u.Scheme == Uri.UriSchemeHttps &&
        (u.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase) ||
         u.Host.EndsWith(".github.com", StringComparison.OrdinalIgnoreCase) ||
         u.Host.EndsWith(".githubusercontent.com", StringComparison.OrdinalIgnoreCase));

    /// <summary>A safe asset name is a bare "TikMan-…exe" filename with no path separators or traversal –
    /// so it can only ever be written inside the target directory.</summary>
    private static bool IsSafeAssetName(string name) =>
        name.Length is > 0 and < 128 &&
        name.StartsWith("TikMan", StringComparison.OrdinalIgnoreCase) &&
        name.IndexOfAny(new[] { '/', '\\', ':' }) < 0 &&
        !name.Contains("..", StringComparison.Ordinal) &&
        name == Path.GetFileName(name);

    private static bool TryParseVersion(string tag, out Version version)
    {
        // "v1.10.24" or "1.10.24" → 1.10.24
        var m = Regex.Match(tag ?? "", @"(\d+)\.(\d+)\.(\d+)(?:\.(\d+))?");
        if (m.Success && Version.TryParse(m.Value, out var v)) { version = v; return true; }
        version = new Version(0, 0);
        return false;
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { /* ignore */ }
    }
}
