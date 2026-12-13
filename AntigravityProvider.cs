using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;

namespace Ctv;

/// <summary>
/// Helpers and protocol parser for the Google Antigravity CLI (<c>agy</c>)
/// headless <c>stream-json</c> interface.
/// </summary>
public static class AntigravityCli
{
    public readonly record struct StreamEvent(
        string? TextDelta,
        bool IsDone,
        string? Error,
        string? FallbackResponse);

    public static string ResolveBinary(ProviderConfig p)
    {
        var raw = p.BaseUrl?.Trim() ?? "";
        if (string.IsNullOrEmpty(raw) || raw.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || raw.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            return "agy";
        return raw;
    }

    public static bool IsInstalled(string binary = "agy")
    {
        if (string.IsNullOrWhiteSpace(binary)) return false;

        if (Path.IsPathRooted(binary) || binary.Contains('/') || binary.Contains('\\'))
            return File.Exists(binary);

        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
        var sep = OperatingSystem.IsWindows() ? ';' : ':';
        var exts = OperatingSystem.IsWindows()
            ? new[] { "", ".exe", ".cmd", ".bat" }
            : new[] { "" };

        foreach (var dir in pathEnv.Split(sep, StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (var ext in exts)
            {
                try
                {
                    var candidate = Path.Combine(dir.Trim(), binary + ext);
                    if (File.Exists(candidate)) return true;
                }
                catch { }
            }
        }
        return false;
    }

    public static List<string> ParseModelsOutput(string stdout)
    {
        var models = new List<string>();
        if (string.IsNullOrWhiteSpace(stdout)) return models;

        foreach (var rawLine in stdout.Split('\n'))
        {
            var line = AnsiText.Clean(rawLine, false).Trim();
            if (line.Length == 0) continue;
            if (line.StartsWith("Fetching ", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("Available ", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("warning:", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("error:", StringComparison.OrdinalIgnoreCase))
                continue;

            int sep = line.IndexOfAny(new[] { '\t', ' ' });
            var slug = (sep > 0 ? line[..sep] : line).Trim();
            if (slug.Length > 0 && !models.Contains(slug, StringComparer.OrdinalIgnoreCase))
                models.Add(slug);
        }

        models.Sort(StringComparer.OrdinalIgnoreCase);
        return models;
    }

    public static async Task<List<string>> ListModelsAsync(ProviderConfig p, CancellationToken ct = default)
    {
        var bin = ResolveBinary(p);
        if (!IsInstalled(bin))
            throw new InvalidOperationException($"Antigravity CLI ('{bin}') was not found on PATH. Install Antigravity CLI and run 'agy login'.");

        var psi = new ProcessStartInfo
        {
            FileName = bin,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add("models");

        using var proc = Process.Start(psi)
            ?? throw new InvalidOperationException($"Failed to start '{bin} models'.");

        var outTask = proc.StandardOutput.ReadToEndAsync(ct);
        var errTask = proc.StandardError.ReadToEndAsync(ct);
        await Task.WhenAll(outTask, errTask);
        await proc.WaitForExitAsync(ct);

        if (proc.ExitCode != 0)
        {
            var err = AnsiText.Clean(errTask.Result, false).Trim();
            throw new InvalidOperationException(string.IsNullOrEmpty(err)
                ? $"'agy models' exited with code {proc.ExitCode}. Run 'agy login' to authenticate."
                : err);
        }

        return ParseModelsOutput(outTask.Result);
    }

    /// <summary>Returns the signed-in account description from 'agy login --status', or null if not signed in.</summary>
    public static string? GetSignedInAccount(ProviderConfig p)
    {
        var bin = ResolveBinary(p);
        if (!IsInstalled(bin)) return null;

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = bin,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add("login");
            psi.ArgumentList.Add("--status");

            using var proc = Process.Start(psi);
            if (proc is null) return null;
            var stdout = proc.StandardOutput.ReadToEnd();
            var stderr = proc.StandardError.ReadToEnd();
            proc.WaitForExit(3000);
            if (proc.ExitCode != 0) return null;

            var combined = AnsiText.Clean($"{stdout}\n{stderr}", false).Trim();
            const string prefix = "Signed in as ";
            int idx = combined.IndexOf(prefix, StringComparison.OrdinalIgnoreCase);
            if (idx >= 0)
            {
                var rest = combined[(idx + prefix.Length)..].Split('\n')[0].Trim().TrimEnd('.');
                return rest.Length > 0 ? rest : "signed in";
            }
            return combined.Length > 0 ? combined.Split('\n')[0].Trim() : "signed in";
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Runs 'agy login' interactively on the real terminal (temporarily leaving alt-screen).</summary>
    public static bool RunInteractiveLogin(ProviderConfig p, bool noBrowser = false)
    {
        var bin = ResolveBinary(p);
        if (!IsInstalled(bin)) return false;

        bool wasActive = VibeScreen.Active;
        if (wasActive) VibeScreen.ExitAltScreen();
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = bin,
                UseShellExecute = false,
            };
            psi.ArgumentList.Add("login");
            if (noBrowser) psi.ArgumentList.Add("--no-browser");

            using var proc = Process.Start(psi);
            if (proc is null) return false;
            proc.WaitForExit();
            return proc.ExitCode == 0;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (wasActive) VibeScreen.EnterAltScreen();
        }
    }

    public static string BuildTurnPrompt(IReadOnlyList<ChatMessage> history, string system)
    {
        var sb = new StringBuilder();
        sb.AppendLine("[Host Environment Notice]");
        sb.AppendLine("You are running as the language model backend inside ctv (a terminal coding assistant).");
        sb.AppendLine("Do NOT call your own internal agy tools (such as run_command, view_file, write_to_file, replace_file_content, or ask_question).");
        sb.AppendLine("Instead, respond directly in plain text and use ONLY the ctv XML tool tags described in [System Instructions] below whenever local actions are required.");
        sb.AppendLine();

        if (!string.IsNullOrWhiteSpace(system))
        {
            sb.AppendLine("[System Instructions]");
            sb.AppendLine(system.Trim());
            sb.AppendLine();
        }

        if (history.Count > 1)
        {
            sb.AppendLine("[Conversation History]");
            for (int i = 0; i < history.Count - 1; i++)
            {
                var m = history[i];
                var label = string.Equals(m.Role, "assistant", StringComparison.OrdinalIgnoreCase) ? "Assistant" : "User";
                sb.AppendLine($"{label}:");
                sb.AppendLine(m.Content);
                sb.AppendLine();
            }
        }

        var latest = history.Count > 0 ? history[^1].Content : "";
        sb.AppendLine("[Current User Message]");
        sb.Append(latest);
        return sb.ToString();
    }

    public static StreamEvent ExtractStreamEvent(string jsonLine)
    {
        if (string.IsNullOrWhiteSpace(jsonLine)) return default;

        using var doc = JsonDocument.Parse(jsonLine);
        var root = doc.RootElement;
        if (!root.TryGetProperty("event", out var evEl) || evEl.ValueKind != JsonValueKind.String)
            return default;

        var ev = evEl.GetString();
        if (ev == "step_update" && root.TryGetProperty("step_update", out var step))
        {
            var stepType = step.TryGetProperty("step_type", out var stEl) ? stEl.GetString() : null;
            if (stepType == "agent_response" &&
                step.TryGetProperty("text_delta", out var tdEl) &&
                tdEl.ValueKind == JsonValueKind.String)
            {
                var delta = tdEl.GetString();
                if (!string.IsNullOrEmpty(delta))
                    return new StreamEvent(delta, false, null, null);
            }
            return default;
        }

        if (ev == "result" && root.TryGetProperty("result", out var res))
        {
            var status = res.TryGetProperty("status", out var sEl) ? sEl.GetString() : null;
            if (!string.Equals(status, "SUCCESS", StringComparison.OrdinalIgnoreCase))
            {
                var err = res.TryGetProperty("error", out var errEl) && errEl.ValueKind == JsonValueKind.String
                    ? errEl.GetString()
                    : $"Antigravity CLI ended with status '{status ?? "UNKNOWN"}'.";
                return new StreamEvent(null, true, err, null);
            }

            var resp = res.TryGetProperty("response", out var rEl) && rEl.ValueKind == JsonValueKind.String
                ? rEl.GetString()
                : null;
            return new StreamEvent(null, true, null, resp);
        }

        return default;
    }

    public static string SerializeUserInputEvent(string content)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartObject();
            w.WriteString("event", "user");
            w.WriteStartObject("message");
            w.WriteString("content", content);
            w.WriteEndObject();
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }
}

/// <summary>
/// Chat provider backed by the Google Antigravity CLI (<c>agy</c>) using
/// <c>--input-format stream-json --output-format stream-json</c>.
/// Uses the user's cached <c>agy login</c> session (no API key needed).
/// </summary>
sealed class AntigravityProvider(ProviderConfig p) : IChatProvider
{
    public async IAsyncEnumerable<string> StreamAsync(
        IReadOnlyList<ChatMessage> history, string system, [EnumeratorCancellation] CancellationToken ct)
    {
        var bin = AntigravityCli.ResolveBinary(p);
        if (!AntigravityCli.IsInstalled(bin))
            throw new InvalidOperationException($"Antigravity CLI ('{bin}') was not found on PATH. Install Antigravity CLI and run 'agy login'.");

        var psi = new ProcessStartInfo
        {
            FileName = bin,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Directory.GetCurrentDirectory(),
        };
        psi.ArgumentList.Add("--input-format");
        psi.ArgumentList.Add("stream-json");
        psi.ArgumentList.Add("--output-format");
        psi.ArgumentList.Add("stream-json");
        psi.ArgumentList.Add("--disable-slash-commands");
        if (!string.IsNullOrWhiteSpace(p.Model))
        {
            psi.ArgumentList.Add("--model");
            psi.ArgumentList.Add(p.Model.Trim());
        }

        using var proc = Process.Start(psi)
            ?? throw new InvalidOperationException($"Failed to start '{bin}'.");

        try
        {
            var errTask = proc.StandardError.ReadToEndAsync(CancellationToken.None);
            var prompt = AntigravityCli.BuildTurnPrompt(history, system);
            var payload = AntigravityCli.SerializeUserInputEvent(prompt);

            await proc.StandardInput.WriteLineAsync(payload.AsMemory(), ct);
            await proc.StandardInput.FlushAsync(ct);
            proc.StandardInput.Close();

            bool emittedAny = false;
            bool sawResult = false;

            while (await proc.StandardOutput.ReadLineAsync(ct) is { } line)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;

                AntigravityCli.StreamEvent parsed;
                try
                {
                    parsed = AntigravityCli.ExtractStreamEvent(line);
                }
                catch (JsonException)
                {
                    continue;
                }

                if (!string.IsNullOrEmpty(parsed.TextDelta))
                {
                    emittedAny = true;
                    yield return parsed.TextDelta;
                }

                if (parsed.IsDone)
                {
                    sawResult = true;
                    if (!string.IsNullOrEmpty(parsed.Error))
                        throw new InvalidOperationException(parsed.Error);

                    if (!emittedAny && !string.IsNullOrEmpty(parsed.FallbackResponse))
                        yield return parsed.FallbackResponse;

                    break;
                }
            }

            await proc.WaitForExitAsync(ct);
            if (!sawResult && proc.ExitCode != 0)
            {
                var stderr = AnsiText.Clean(await errTask, false).Trim();
                throw new InvalidOperationException(string.IsNullOrEmpty(stderr)
                    ? $"Antigravity CLI exited with code {proc.ExitCode}. Make sure you are signed in with 'agy login'."
                    : stderr);
            }
        }
        finally
        {
            try
            {
                if (!proc.HasExited)
                    proc.Kill(entireProcessTree: true);
            }
            catch { }
        }
    }
}
