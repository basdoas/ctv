using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;

namespace Ctv;

/// <summary>
/// Helpers for the official Google Gemini CLI (<c>gemini</c>, <c>@google/gemini-cli</c>)
/// with per-account profile isolation so multiple Google OAuth accounts can be used at once.
/// </summary>
public static class GeminiCli
{
    public static readonly string[] DefaultModels =
    {
        "gemini-2.5-pro",
        "gemini-2.5-flash",
        "gemini-2.5-flash-lite",
        "gemini-2.0-flash",
    };

    public static string ProfilesRoot => Path.Combine(ConfigStore.Dir, "profiles");

    public static string ProfileDirFor(string accountId) =>
        Path.Combine(ProfilesRoot, accountId);

    public static string ResolveBinary(ProviderConfig p)
    {
        var raw = p.BaseUrl?.Trim() ?? "";
        if (string.IsNullOrEmpty(raw) || raw.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || raw.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            return "gemini";
        return raw;
    }

    public static bool IsInstalled(string binary = "gemini") =>
        AntigravityCli.IsInstalled(binary);

    public static string EffectiveHome(ProviderConfig p) =>
        !string.IsNullOrWhiteSpace(p.ProfileDir)
            ? p.ProfileDir!
            : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    public static bool HasCachedOAuth(ProviderConfig p)
    {
        var home = EffectiveHome(p);
        if (string.IsNullOrEmpty(home)) return false;
        var geminiDir = Path.Combine(home, ".gemini");
        return File.Exists(Path.Combine(geminiDir, "oauth_creds.json")) ||
               File.Exists(Path.Combine(geminiDir, "google_accounts.json"));
    }

    public static void ApplyProfileEnvironment(ProcessStartInfo psi, ProviderConfig p)
    {
        if (string.IsNullOrWhiteSpace(p.ProfileDir)) return;
        Directory.CreateDirectory(p.ProfileDir);
        Platform.SetOwnerReadWrite(p.ProfileDir);
        psi.Environment["HOME"] = p.ProfileDir;
        psi.Environment["USERPROFILE"] = p.ProfileDir;
    }

    /// <summary>Launches interactive 'gemini' CLI so the user can complete Google OAuth for this account profile.</summary>
    public static bool RunInteractiveLogin(ProviderConfig p)
    {
        var bin = ResolveBinary(p);
        if (!IsInstalled(bin)) return false;

        bool wasActive = VibeScreen.Active;
        if (wasActive) VibeScreen.ExitAltScreen();
        try
        {
            Console.WriteLine("Opening Google Gemini CLI to complete Google account sign-in...");
            Console.WriteLine("Once signed in at the Gemini prompt, type /quit (or Ctrl+C) to return to ctv.");
            var psi = new ProcessStartInfo
            {
                FileName = bin,
                UseShellExecute = false,
            };
            ApplyProfileEnvironment(psi, p);

            using var proc = Process.Start(psi);
            if (proc is null) return false;
            proc.WaitForExit();
            return HasCachedOAuth(p) || proc.ExitCode == 0;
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

    /// <summary>Extracts text from either a Gemini CLI stream-json NDJSON line or plain text line.</summary>
    public static (string? Text, string? Error) ParseOutputLine(string line)
    {
        if (string.IsNullOrEmpty(line)) return ("\n", null);
        var trimmed = line.TrimStart();
        if (trimmed.StartsWith('{') && trimmed.EndsWith('}'))
        {
            try
            {
                using var doc = JsonDocument.Parse(trimmed);
                var root = doc.RootElement;

                if (root.TryGetProperty("error", out var errEl))
                {
                    var errMsg = errEl.ValueKind == JsonValueKind.String
                        ? errEl.GetString()
                        : errEl.TryGetProperty("message", out var mEl) ? mEl.GetString() : errEl.GetRawText();
                    return (null, errMsg ?? "Gemini CLI error");
                }

                // Gemini CLI stream-json message/delta formats
                if (root.TryGetProperty("type", out var tEl))
                {
                    var t = tEl.GetString();
                    if (t is "message" or "content" or "assistant")
                    {
                        var role = root.TryGetProperty("role", out var rEl) ? rEl.GetString() : "assistant";
                        if (!string.Equals(role, "user", StringComparison.OrdinalIgnoreCase) &&
                            root.TryGetProperty("content", out var cEl) && cEl.ValueKind == JsonValueKind.String)
                        {
                            return (cEl.GetString(), null);
                        }
                    }
                    if (t == "result" && root.TryGetProperty("status", out var stEl) &&
                        !string.Equals(stEl.GetString(), "success", StringComparison.OrdinalIgnoreCase))
                    {
                        var err = root.TryGetProperty("error", out var e2) ? e2.ToString() : "Gemini CLI failed.";
                        return (null, err);
                    }
                    return (null, null);
                }

                if (root.TryGetProperty("response", out var respEl) && respEl.ValueKind == JsonValueKind.String)
                    return (respEl.GetString(), null);
            }
            catch (JsonException)
            {
                // Not valid JSON; treat as plain text output line below.
            }
        }

        return (line + "\n", null);
    }
}

/// <summary>
/// Chat provider backed by the official Google Gemini CLI (<c>gemini</c>) using cached Google OAuth credentials.
/// Supports multiple concurrent Google accounts via <see cref="ProviderConfig.ProfileDir"/>.
/// </summary>
sealed class GeminiCliProvider(ProviderConfig p) : IChatProvider
{
    public async IAsyncEnumerable<string> StreamAsync(
        IReadOnlyList<ChatMessage> history, string system, [EnumeratorCancellation] CancellationToken ct)
    {
        var bin = GeminiCli.ResolveBinary(p);
        if (!GeminiCli.IsInstalled(bin))
        {
            throw new InvalidOperationException(
                $"Google Gemini CLI ('{bin}') was not found on PATH. Install it with 'npm install -g @google/gemini-cli' (or use Google Gemini API Key in /login).");
        }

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
        GeminiCli.ApplyProfileEnvironment(psi, p);

        if (!string.IsNullOrWhiteSpace(p.Model))
        {
            psi.ArgumentList.Add("-m");
            psi.ArgumentList.Add(p.Model.Trim());
        }
        psi.ArgumentList.Add("-p");
        psi.ArgumentList.Add("");

        using var proc = Process.Start(psi)
            ?? throw new InvalidOperationException($"Failed to start '{bin}'.");

        try
        {
            var errTask = proc.StandardError.ReadToEndAsync(CancellationToken.None);
            var prompt = AntigravityCli.BuildTurnPrompt(history, system);
            await proc.StandardInput.WriteAsync(prompt.AsMemory(), ct);
            await proc.StandardInput.FlushAsync(ct);
            proc.StandardInput.Close();

            bool emittedAny = false;
            while (await proc.StandardOutput.ReadLineAsync(ct) is { } line)
            {
                var (text, err) = GeminiCli.ParseOutputLine(line);
                if (!string.IsNullOrEmpty(err))
                    throw new InvalidOperationException(err);
                if (!string.IsNullOrEmpty(text))
                {
                    emittedAny = true;
                    yield return text;
                }
            }

            await proc.WaitForExitAsync(ct);
            if (!emittedAny && proc.ExitCode != 0)
            {
                var stderr = AnsiText.Clean(await errTask, false).Trim();
                throw new InvalidOperationException(string.IsNullOrEmpty(stderr)
                    ? $"Gemini CLI exited with code {proc.ExitCode}. Run /login to sign in with your Google account."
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
