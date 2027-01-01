using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Ctv;

/// <summary>Native file and workspace tools. Every operation goes through the same path and approval policy.</summary>
public static class WorkspaceTools
{
    const int MaxReadChars = 48 * 1024;
    const int MaxOutputChars = 24 * 1024;
    const int MaxFiles = 250;
    const int MaxMatches = 100;
    const long MaxSearchFileBytes = 1024 * 1024;

    public static async Task<AgentToolResult> ReadFileAsync(AgentToolCall call, AppConfig cfg, CancellationToken ct)
    {
        var (path, error) = Authorize(call, cfg, write: false);
        if (error is not null) return Error(call, error);

        try
        {
            if (!File.Exists(path)) return Error(call, "File not found.");
            string text = await ReadBoundedAsync(path, MaxReadChars, ct);
            return Success(call, $"Read {path} ({text.Length} chars).\n```\n{text}\n```");
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { return Error(call, ex.Message); }
    }

    public static async Task<AgentToolResult> WriteFileAsync(AgentToolCall call, AppConfig cfg, CancellationToken ct)
    {
        string content;
        try
        {
            var arguments = AgentToolArguments.Parse(call);
            AgentToolArguments.ValidateKnownProperties(arguments, "path", "content");
            content = AgentToolArguments.RequiredString(arguments, "content");
        }
        catch (Exception ex) { return Error(call, ex.Message); }

        var (path, error) = Authorize(call, cfg, write: true);
        if (error is not null) return Error(call, error);

        try
        {
            await WriteAtomicallyAsync(path, content, ct);
            return Success(call, $"Wrote {content.Length} chars to {path}.");
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { return Error(call, ex.Message); }
    }

    public static async Task<AgentToolResult> EditFileAsync(AgentToolCall call, AppConfig cfg, CancellationToken ct)
    {
        string oldText, newText;
        try
        {
            var arguments = AgentToolArguments.Parse(call);
            AgentToolArguments.ValidateKnownProperties(arguments, "path", "old", "new");
            oldText = AgentToolArguments.RequiredString(arguments, "old");
            newText = AgentToolArguments.RequiredString(arguments, "new");
        }
        catch (Exception ex) { return Error(call, ex.Message); }
        if (oldText.Length == 0) return Error(call, "The old text must not be empty.");

        var (path, error) = Authorize(call, cfg, write: true);
        if (error is not null) return Error(call, error);

        try
        {
            if (!File.Exists(path)) return Error(call, "File not found.");
            string content = await File.ReadAllTextAsync(path, ct);
            int index = content.IndexOf(oldText, StringComparison.Ordinal);
            if (index < 0) return Error(call, "The old text was not found in the file.");
            int count = 0;
            int position = 0;
            while ((position = content.IndexOf(oldText, position, StringComparison.Ordinal)) >= 0)
            {
                count++;
                position += oldText.Length;
            }
            string updated = content.Remove(index, oldText.Length).Insert(index, newText);
            await WriteAtomicallyAsync(path, updated, ct);
            return Success(call, $"Edited {path}; replaced the first of {count} occurrence(s).");
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { return Error(call, ex.Message); }
    }

    public static Task<AgentToolResult> ListDirectoryAsync(AgentToolCall call, AppConfig cfg, CancellationToken ct)
    {
        return RunWorkspaceRead(call, cfg, ct, async (path) =>
        {
            if (!Directory.Exists(path)) return Error(call, "Directory not found.");
            var entries = Directory.GetFileSystemEntries(path)
                .OrderByDescending(Directory.Exists)
                .ThenBy(x => x, StringComparer.OrdinalIgnoreCase)
                .Take(MaxFiles)
                .ToArray();
            var output = new StringBuilder($"Directory: {path}\n");
            if (entries.Length == 0) output.AppendLine("(empty)");
            foreach (string entry in entries)
            {
                ct.ThrowIfCancellationRequested();
                output.AppendLine(Directory.Exists(entry) ? entry + "/" : entry);
            }
            if (Directory.GetFileSystemEntries(path).Length > entries.Length)
                output.AppendLine($"... showing {entries.Length} of {Directory.GetFileSystemEntries(path).Length} entries");
            return Success(call, Bounded(output));
        });
    }

    public static Task<AgentToolResult> GrepAsync(AgentToolCall call, AppConfig cfg, CancellationToken ct)
    {
        try
        {
            var arguments = AgentToolArguments.Parse(call);
            AgentToolArguments.ValidateKnownProperties(arguments, "path", "pattern");
            if (string.IsNullOrEmpty(AgentToolArguments.RequiredString(arguments, "pattern")))
                throw new InvalidOperationException("A non-empty search pattern is required.");
        }
        catch (Exception ex) { return Task.FromResult(Error(call, ex.Message)); }

        return RunWorkspaceRead(call, cfg, ct, async (path) =>
        {
            var arguments = AgentToolArguments.Parse(call);
            string pattern = AgentToolArguments.String(arguments, "pattern") ?? "";
            if (pattern.Length == 0) return Error(call, "A non-empty search pattern is required.");

            var output = new StringBuilder();
            int matches = 0;
            int files = 0;
            int visited = 0;
            if (File.Exists(path))
            {
                matches = await SearchFile(path, path, pattern, output, matches, ct);
            }
            else if (Directory.Exists(path))
            {
                var pending = new Stack<string>();
                pending.Push(path);
                while (pending.Count > 0 && files < MaxFiles && visited < MaxFiles * 4 && matches < MaxMatches)
                {
                    ct.ThrowIfCancellationRequested();
                    string directory = pending.Pop();
                    foreach (string entry in Directory.EnumerateFileSystemEntries(directory))
                    {
                        ct.ThrowIfCancellationRequested();
                        if (++visited > MaxFiles * 4) break;
                        if (IsReparsePoint(entry)) continue;
                        if (Directory.Exists(entry))
                        {
                            pending.Push(entry);
                            continue;
                        }
                        if (!File.Exists(entry) || ++files > MaxFiles) continue;
                        matches = await SearchFile(entry, path, pattern, output, matches, ct);
                        if (matches >= MaxMatches || !WithinOutput(output)) break;
                    }
                }
            }
            else return Error(call, "Path not found.");

            if (matches == 0) output.AppendLine("No matches.");
            if (matches >= MaxMatches) output.AppendLine($"... stopped after {MaxMatches} matches");
            return Success(call, Bounded(output));
        });
    }

    public static Task<AgentToolResult> GlobAsync(AgentToolCall call, AppConfig cfg, CancellationToken ct)
    {
        try
        {
            var arguments = AgentToolArguments.Parse(call);
            AgentToolArguments.ValidateKnownProperties(arguments, "path", "pattern");
            if (string.IsNullOrEmpty(AgentToolArguments.RequiredString(arguments, "pattern")))
                throw new InvalidOperationException("A non-empty search pattern is required.");
        }
        catch (Exception ex) { return Task.FromResult(Error(call, ex.Message)); }

        return RunWorkspaceRead(call, cfg, ct, (path) =>
        {
            var arguments = AgentToolArguments.Parse(call);
            string pattern = AgentToolArguments.String(arguments, "pattern") ?? "";
            if (pattern.Length == 0) return Task.FromResult(Error(call, "A non-empty glob pattern is required."));

            Regex matcher = GlobRegex(pattern);
            bool matchNameOnly = !pattern.Replace('\\', '/').Contains('/');
            var matches = new List<string>();
            if (File.Exists(path))
            {
                string name = Path.GetFileName(path);
                if (matcher.IsMatch(matchNameOnly ? name : path.Replace('\\', '/'))) matches.Add(path);
            }
            else if (Directory.Exists(path))
            {
                var pending = new Stack<string>();
                pending.Push(path);
                int visited = 0;
                while (pending.Count > 0 && visited < MaxFiles * 4 && matches.Count < MaxMatches)
                {
                    ct.ThrowIfCancellationRequested();
                    string directory = pending.Pop();
                    foreach (string entry in Directory.EnumerateFileSystemEntries(directory))
                    {
                        ct.ThrowIfCancellationRequested();
                        if (++visited > MaxFiles * 4) break;
                        if (IsReparsePoint(entry)) continue;
                        if (Directory.Exists(entry))
                        {
                            pending.Push(entry);
                            continue;
                        }
                        if (!File.Exists(entry)) continue;
                        string relative = Path.GetRelativePath(path, entry).Replace('\\', '/');
                        string candidate = matchNameOnly ? Path.GetFileName(entry) : relative;
                        if (matcher.IsMatch(candidate)) matches.Add(relative);
                        if (matches.Count >= MaxMatches) break;
                    }
                }
            }
            else return Task.FromResult(Error(call, "Path not found."));

            matches.Sort(StringComparer.OrdinalIgnoreCase);
            var output = new StringBuilder($"Glob: {pattern}\n");
            foreach (string match in matches) output.AppendLine(match);
            if (matches.Count == 0) output.AppendLine("(no matches)");
            if (matches.Count >= MaxMatches) output.AppendLine($"... showing first {MaxMatches} matches");
            return Task.FromResult(Success(call, Bounded(output)));
        });
    }

    static async Task<string> ReadBoundedAsync(string path, int maxChars, CancellationToken ct)
    {
        await using var stream = new FileStream(
            path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        var text = new StringBuilder();
        char[] buffer = new char[4096];
        while (text.Length <= maxChars)
        {
            int requested = (int)Math.Min(buffer.Length, maxChars + 1 - text.Length);
            if (requested <= 0) break;
            int read = await reader.ReadAsync(buffer.AsMemory(0, requested), ct);
            if (read == 0) break;
            text.Append(buffer, 0, read);
        }
        bool truncated = text.Length > maxChars;
        if (truncated) text.Length = maxChars;
        if (truncated) text.Append("\n... [content truncated]");
        return text.ToString();
    }

    static async Task WriteAtomicallyAsync(string path, string content, CancellationToken ct)
    {
        string? directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
        string temp = Path.Combine(
            directory ?? "",
            $".{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
        try
        {
            UnixFileMode? destinationMode = null;
            if (!OperatingSystem.IsWindows() && File.Exists(path))
            {
                try { destinationMode = File.GetUnixFileMode(path); } catch { }
            }
            using (var create = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                if (!OperatingSystem.IsWindows())
                    File.SetUnixFileMode(temp, destinationMode ?? (UnixFileMode.UserRead | UnixFileMode.UserWrite));
            }
            await File.WriteAllTextAsync(temp, content, ct);
            ct.ThrowIfCancellationRequested();
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch { }
        }
    }

    static async Task<AgentToolResult> RunWorkspaceRead(
        AgentToolCall call,
        AppConfig cfg,
        CancellationToken ct,
        Func<string, Task<AgentToolResult>> action)
    {
        var (path, error) = Authorize(call, cfg, write: false);
        if (error is not null) return Error(call, error);
        try { return await action(path); }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { return Error(call, ex.Message); }
    }

    static (string Path, string? Error) Authorize(AgentToolCall call, AppConfig cfg, bool write)
    {
        JsonElement arguments;
        try
        {
            arguments = AgentToolArguments.Parse(call);
            string[] allowed = call.Name switch
            {
                "read_file" => new[] { "path" },
                "write_file" => new[] { "path", "content" },
                "edit_file" => new[] { "path", "old", "new" },
                "list_dir" => new[] { "path" },
                "grep" or "glob" => new[] { "path", "pattern" },
                _ => Array.Empty<string>(),
            };
            if (allowed.Length > 0) AgentToolArguments.ValidateKnownProperties(arguments, allowed);
        }
        catch (Exception ex) { return ("", ex.Message); }

        bool hasPath = arguments.TryGetProperty("path", out var pathElement);
        if (hasPath && pathElement.ValueKind != JsonValueKind.String)
            return ("", "Tool argument 'path' must be a string.");
        bool pathRequired = write || call.Name is "read_file" or "edit_file";
        if (pathRequired && !hasPath) return ("", "A path is required.");
        string rawPath = hasPath ? pathElement.GetString() ?? "" : ".";
        if (pathRequired && string.IsNullOrWhiteSpace(rawPath)) return ("", "A path is required.");
        if (!pathRequired && string.IsNullOrWhiteSpace(rawPath)) rawPath = ".";
        string fullPath = PathResolver.Resolve(rawPath);
        if (string.IsNullOrEmpty(fullPath)) return ("", "Invalid path.");

        var (safe, resolved, reason) = SafetyPolicies.CheckFilePath(fullPath, cfg);
        if (!safe)
        {
            SafetyPolicies.Audit(write ? "file:write" : "file:read", $"BLOCKED {rawPath} -> {fullPath}", false);
            return ("", reason);
        }

        string action = write ? $"file:write:{resolved}" : SafetyGate.FileReadPathKey(resolved);
        string label = write ? $"Write file: {resolved}" : $"Read workspace path: {resolved}";
        var outcome = SafetyGate.RequestApproval(action, label, cfg);
        if (outcome == PermissionOutcome.Deny) return ("", "Permission denied by user.");
        return (resolved, null);
    }

    static async Task<int> SearchFile(
        string file,
        string root,
        string pattern,
        StringBuilder output,
        int existingMatches,
        CancellationToken ct)
    {
        var info = new FileInfo(file);
        if (info.Length > MaxSearchFileBytes) return existingMatches;
        string text = await File.ReadAllTextAsync(file, ct);
        string[] lines = text.Split('\n');
        for (int i = 0; i < lines.Length && existingMatches < MaxMatches; i++)
        {
            if (!lines[i].Contains(pattern, StringComparison.OrdinalIgnoreCase)) continue;
            existingMatches++;
            string relative = Path.GetRelativePath(root, file).Replace('\\', '/');
            if (relative == "." || relative.Length == 0) relative = Path.GetFileName(file);
            output.AppendLine($"{relative}:{i + 1}:{lines[i].TrimEnd('\r')}");
            if (!WithinOutput(output)) break;
        }
        return existingMatches;
    }

    static bool WithinOutput(StringBuilder output) => output.Length < MaxOutputChars;

    static string Bounded(StringBuilder output)
    {
        string value = output.ToString();
        return value.Length <= MaxOutputChars
            ? value
            : value[..MaxOutputChars] + "\n... [output truncated]";
    }

    static bool IsReparsePoint(string path)
    {
        try { return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0; }
        catch { return true; }
    }

    static Regex GlobRegex(string pattern)
    {
        string normalized = pattern.Replace('\\', '/');
        var regex = new StringBuilder("^");
        for (int i = 0; i < normalized.Length; i++)
        {
            char c = normalized[i];
            if (c == '*')
            {
                if (i + 1 < normalized.Length && normalized[i + 1] == '*')
                {
                    i++;
                    if (i + 1 < normalized.Length && normalized[i + 1] == '/')
                    {
                        i++;
                        regex.Append("(?:.*/)?");
                    }
                    else regex.Append(".*");
                }
                else regex.Append("[^/]*");
            }
            else if (c == '?') regex.Append("[^/]");
            else regex.Append(Regex.Escape(c.ToString()));
        }
        regex.Append('$');
        return new Regex(regex.ToString(), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250));
    }

    static AgentToolResult Success(AgentToolCall call, string content) =>
        new(call.Id, call.Name, $"[Tool Result: {call.Name}]\n{content}", false);

    static AgentToolResult Error(AgentToolCall call, string message) =>
        new(call.Id, call.Name, $"[Tool Result: {call.Name}]\nError: {AnsiText.Clean(message, false)}", true);
}
