using System.Formats.Tar;
using System.IO.Compression;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;

namespace Ctv;

/// <summary>
/// Self-updater for ctv. Checks GitHub releases of <c>basdoas/ctv</c> at most once
/// every 24 hours in the background, verifies the SHA-256 checksum, and atomically
/// replaces the running binary.
/// </summary>
public static class Updater
{
    const string Repo = "basdoas/ctv";
    const string Asset = "ctv-linux-x64.tar.gz";
    static readonly TimeSpan CheckInterval = TimeSpan.FromHours(24);
    static readonly Version DevVersion = new(0, 0, 0);

    static readonly HttpClient Http = CreateHttpClient();

    static HttpClient CreateHttpClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd($"ctv/{CurrentVersion}");
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        return client;
    }

    public sealed record UpdateResult(bool Updated, string Message, bool HasNotice = false);

    public static Version CurrentVersion
    {
        get
        {
            var v = typeof(Updater).Assembly.GetName().Version;
            if (v is null) return DevVersion;
            return new Version(
                Math.Max(0, v.Major),
                Math.Max(0, v.Minor),
                Math.Max(0, v.Build));
        }
    }

    public static Version? ParseTag(string tag)
    {
        if (string.IsNullOrWhiteSpace(tag)) return null;
        var s = tag.Trim().TrimStart('v', 'V');
        var cut = s.IndexOfAny(new[] { '-', '+' });
        if (cut >= 0) s = s[..cut];
        if (!Version.TryParse(s, out var v)) return null;
        return new Version(
            Math.Max(0, v.Major),
            Math.Max(0, v.Minor),
            Math.Max(0, v.Build));
    }

    public static bool IsNewer(Version latest, Version current) => latest > current;

    public static string? ExpectedHash(string sha256sums, string asset)
    {
        if (string.IsNullOrEmpty(sha256sums) || string.IsNullOrEmpty(asset)) return null;
        foreach (var rawLine in sha256sums.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0) continue;
            var spaceIdx = line.IndexOfAny(new[] { ' ', '\t' });
            if (spaceIdx <= 0) continue;

            var hex = line[..spaceIdx].Trim();
            var name = line[(spaceIdx + 1)..].Trim().TrimStart('*');
            if (string.Equals(name, asset, StringComparison.Ordinal))
                return hex.ToLowerInvariant();
        }
        return null;
    }

    public static string? SkipReason(AppConfig cfg, bool manual)
    {
        if (!manual)
        {
            if (!cfg.AutoUpdate)
                return "Auto-update is disabled in settings.";
            if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("CTV_NO_AUTO_UPDATE")))
                return "Auto-update is disabled via CTV_NO_AUTO_UPDATE.";
        }

        if (!OperatingSystem.IsLinux())
            return "Self-update is only supported on Linux.";

        if (RuntimeInformation.ProcessArchitecture != Architecture.X64)
            return $"No prebuilt binary for {RuntimeInformation.ProcessArchitecture}; update from source with install.sh.";

        if (CurrentVersion == DevVersion)
            return "Development build (version 0.0.0); self-update skipped.";

        var processPath = Environment.ProcessPath;
        if (string.IsNullOrEmpty(processPath))
            return "Could not determine the running binary path.";

        var fileName = Path.GetFileNameWithoutExtension(processPath);
        if (string.Equals(fileName, "dotnet", StringComparison.OrdinalIgnoreCase))
            return "Running via 'dotnet run'; self-update is only for the compiled binary.";

        if (IsPackageManagedPath(processPath))
            return "Installed via system package (dnf); update with 'sudo dnf upgrade'.";

        var dir = Path.GetDirectoryName(processPath);
        if (string.IsNullOrEmpty(dir) || !IsDirectoryWritable(dir))
            return $"Install directory '{dir}' is not writable.";

        return null;
    }

    static bool IsPackageManagedPath(string? processPath) =>
        !string.IsNullOrEmpty(processPath) &&
        (processPath.StartsWith("/usr/bin/", StringComparison.Ordinal) ||
         processPath.StartsWith("/usr/lib", StringComparison.Ordinal));

    static bool IsDirectoryWritable(string dir)
    {
        var probe = Path.Combine(dir, $".{Guid.NewGuid():N}.ctv-write-test");
        try
        {
            using (File.Create(probe)) { }
            File.Delete(probe);
            return true;
        }
        catch
        {
            return false;
        }
    }

    static string ThrottlePath => Path.Combine(ConfigStore.Dir, "last-update-check");

    static bool CheckedRecently()
    {
        try
        {
            if (!File.Exists(ThrottlePath)) return false;
            var text = File.ReadAllText(ThrottlePath).Trim();
            if (long.TryParse(text, out var ticks))
            {
                var last = new DateTime(ticks, DateTimeKind.Utc);
                return DateTime.UtcNow - last < CheckInterval;
            }
            if (DateTime.TryParse(text, out var dt))
                return DateTime.UtcNow - dt.ToUniversalTime() < CheckInterval;
        }
        catch { }
        return false;
    }

    static void MarkChecked()
    {
        try
        {
            Directory.CreateDirectory(ConfigStore.Dir);
            File.WriteAllText(ThrottlePath, DateTime.UtcNow.Ticks.ToString());
        }
        catch { }
    }

    public static async Task<UpdateResult> CheckAndApplyAsync(AppConfig cfg, bool manual, CancellationToken ct)
    {
        string? tmpPath = null;
        try
        {
            bool packageManaged = IsPackageManagedPath(Environment.ProcessPath);
            var reason = SkipReason(cfg, manual);
            if (reason is not null && !packageManaged)
                return new UpdateResult(false, manual ? reason : "");
            if (packageManaged && !manual && (!cfg.AutoUpdate || !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("CTV_NO_AUTO_UPDATE"))))
                return new UpdateResult(false, "");

            if (!manual && CheckedRecently())
                return new UpdateResult(false, "");

            var releaseUrl = $"https://api.github.com/repos/{Repo}/releases/latest";
            using var resp = await Http.GetAsync(releaseUrl, ct);
            if (!resp.IsSuccessStatusCode)
                return new UpdateResult(false, manual ? $"Update check failed (HTTP {(int)resp.StatusCode})." : "");

            var json = await resp.Content.ReadAsStringAsync(ct);
            MarkChecked();

            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            var tagName = root.TryGetProperty("tag_name", out var tagEl) ? tagEl.GetString() : null;
            var latest = tagName is not null ? ParseTag(tagName) : null;
            if (latest is null)
                return new UpdateResult(false, manual ? "Could not parse latest release version." : "");

            var current = CurrentVersion;
            if (!IsNewer(latest, current))
                return new UpdateResult(false, packageManaged
                    ? $"ctv {current} is up to date (managed by dnf)."
                    : $"ctv {current} is up to date.");

            if (packageManaged)
                return new UpdateResult(false,
                    $"ctv v{latest} is available (current: {current}) — update with: sudo dnf upgrade --refresh ctv",
                    HasNotice: true);

            string? tarballUrl = null;
            string? sumsUrl = null;
            if (root.TryGetProperty("assets", out var assetsEl) && assetsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var a in assetsEl.EnumerateArray())
                {
                    var name = a.TryGetProperty("name", out var nEl) ? nEl.GetString() : null;
                    var dl = a.TryGetProperty("browser_download_url", out var uEl) ? uEl.GetString() : null;
                    if (name == Asset) tarballUrl = dl;
                    else if (name == "SHA256SUMS") sumsUrl = dl;
                }
            }

            if (string.IsNullOrEmpty(tarballUrl))
                return new UpdateResult(false, manual ? $"Release v{latest} does not contain {Asset}." : "");

            if (string.IsNullOrEmpty(sumsUrl))
                return new UpdateResult(false, manual ? $"Release v{latest} has no SHA256SUMS; refusing to install." : "");

            var sumsText = await Http.GetStringAsync(sumsUrl, ct);
            var expected = ExpectedHash(sumsText, Asset);
            if (string.IsNullOrEmpty(expected))
                return new UpdateResult(false, manual ? $"SHA256SUMS does not list {Asset}; refusing to install." : "");

            var tarballBytes = await Http.GetByteArrayAsync(tarballUrl, ct);
            var actual = Convert.ToHexString(SHA256.HashData(tarballBytes)).ToLowerInvariant();
            if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
                return new UpdateResult(false, manual ? "Checksum mismatch; refusing to install." : "");

            var processPath = Environment.ProcessPath!;
            var binDir = Path.GetDirectoryName(processPath)!;
            tmpPath = Path.Combine(binDir, $".ctv.new-{Environment.ProcessId}");

            bool extracted = false;
            using (var ms = new MemoryStream(tarballBytes))
            using (var gz = new GZipStream(ms, CompressionMode.Decompress))
            using (var tar = new TarReader(gz))
            {
                while (tar.GetNextEntry() is { } entry)
                {
                    if (entry.EntryType == TarEntryType.Directory) continue;
                    var entryName = entry.Name.TrimStart('.', '/');
                    if (entryName != "ctv") continue;

                    if (entry.DataStream is null) break;
                    using (var fs = File.Create(tmpPath))
                        await entry.DataStream.CopyToAsync(fs, ct);

                    extracted = true;
                    break;
                }
            }

            if (!extracted)
                return new UpdateResult(false, manual ? "Downloaded archive does not contain the ctv binary." : "");

            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(tmpPath,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                    UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                    UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
            }

            File.Move(tmpPath, processPath, overwrite: true);
            return new UpdateResult(true, $"ctv updated {current} → {latest}. Restart ctv to use the new version.");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return new UpdateResult(false, manual ? "Update cancelled." : "");
        }
        catch (Exception ex)
        {
            return new UpdateResult(false, manual ? $"Update failed: {ex.Message}" : "");
        }
        finally
        {
            if (tmpPath is not null && File.Exists(tmpPath))
            {
                try { File.Delete(tmpPath); } catch { }
            }
        }
    }
}
