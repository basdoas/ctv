using System.Text.RegularExpressions;

namespace Ctv;

/// <summary>
/// Safety policies for shell commands and file paths. File access is confined
/// to the working directory and explicitly trusted folders.
/// </summary>
public static class SafetyPolicies
{
    static readonly Regex DangerousCommandRegex = new(
        @"\b(?:sudo|mkfs(?:\.\w+)?|fdisk|dd|shutdown|reboot|halt|poweroff)\b|"
        + @"\brm\s+(?:-[A-Za-z]*[rRfF][A-Za-z]*|--recursive\b|--force\b)|"
        + @"\bchmod\s+[^;&|]*\b0?777\b|"
        + @"\bchown\s+[^;&|]*-R\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static string AuditLogPath
    {
        get
        {
            var xdg = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
            var root = !string.IsNullOrEmpty(xdg)
                ? xdg
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config");
            return Path.Combine(root, "ctv", "safety_audit.log");
        }
    }

    /// <summary>Check if a file path is safe to access.</summary>
    /// <param name="rawPath">User-supplied path.</param>
    /// <param name="cfg">App config.</param>
    /// <returns>(isSafe, canonicalPath, reason).</returns>
    public static (bool IsSafe, string ResolvedPath, string Reason) CheckFilePath(string rawPath, AppConfig cfg) =>
        CheckFilePath(rawPath, cfg, Directory.GetCurrentDirectory(), TrustFolders.Load());

    internal static (bool IsSafe, string ResolvedPath, string Reason) CheckFilePath(
        string rawPath, AppConfig cfg, string workingDirectory, IReadOnlyList<string> trustedFolders)
    {
        string resolved;
        try
        {
            resolved = CanonicalizePath(rawPath);
        }
        catch
        {
            return (false, rawPath, "Invalid or inaccessible path.");
        }

        try
        {
            var cwd = CanonicalizePath(workingDirectory);
            if (IsUnderDirectory(resolved, cwd)) return (true, resolved, "Inside working directory.");
        }
        catch
        {
            return (false, resolved, "Working directory could not be verified.");
        }

        foreach (var trusted in trustedFolders)
        {
            try
            {
                var trustedPath = CanonicalizePath(trusted);
                if (IsUnderDirectory(resolved, trustedPath)) return (true, resolved, "Inside trusted folder.");
            }
            catch
            {
                // An invalid trusted-folder entry must not make other roots unsafe.
            }
        }

        return (false, resolved, $"Path outside working directory and trusted folders: {resolved}");
    }

    /// <summary>Check if a shell command is potentially destructive.</summary>
    public static (bool IsDangerous, string Reason) CheckShellCommand(string cmd)
    {
        if (!string.IsNullOrWhiteSpace(cmd) && DangerousCommandRegex.IsMatch(cmd))
            return (true, "Potentially destructive command detected; fresh approval required.");
        return (false, "");
    }

    /// <summary>
    /// Resolve the final path, including symbolic links in existing path
    /// components. Nonexistent final components are retained so writes can be
    /// checked before the file is created.
    /// </summary>
    internal static string CanonicalizePath(string path)
    {
        string full = Path.GetFullPath(path);
        string root = Path.GetPathRoot(full) ?? "";
        if (root.Length == 0) return full;

        string current = root;
        string remainder = full[root.Length..];
        var separators = new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar };
        foreach (var part in remainder.Split(separators, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, part);
            try
            {
                FileSystemInfo? link = Directory.Exists(current)
                    ? Directory.ResolveLinkTarget(current, true)
                    : File.ResolveLinkTarget(current, true);
                if (link is not null) current = Path.GetFullPath(link.FullName);
            }
            catch (FileNotFoundException)
            {
                // The final path does not exist yet; its parent was checked above.
            }
            catch (DirectoryNotFoundException)
            {
                // Same as above for a not-yet-created directory.
            }
        }

        return Path.GetFullPath(current);
    }

    internal static bool IsUnderDirectory(string path, string directory)
    {
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        string Normalize(string value)
        {
            string full = Path.GetFullPath(value)
                .Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);
            return Path.TrimEndingDirectorySeparator(full);
        }

        string pathNorm = Normalize(path);
        string dirNorm = Normalize(directory);
        if (pathNorm.Equals(dirNorm, comparison)) return true;

        string prefix = dirNorm.EndsWith(Path.DirectorySeparatorChar)
            ? dirNorm
            : dirNorm + Path.DirectorySeparatorChar;
        return pathNorm.StartsWith(prefix, comparison);
    }

    public static void Audit(string action, string detail, bool allowed)
    {
        try
        {
            var dir = Path.GetDirectoryName(AuditLogPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var line = $"[{DateTime.UtcNow:yyyy-MM-ddTHH:mm:ssZ}] {(allowed ? "ALLOW" : "DENY")} | {action} | {detail}";
            File.AppendAllText(AuditLogPath, line + Environment.NewLine);
        }
        catch { /* best effort */ }
    }
}
