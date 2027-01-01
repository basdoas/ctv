using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using Spectre.Console;

namespace Ctv;

/// <summary>
/// Handles Git XML tool calls from AI responses. Git is invoked directly with
/// an argument list, never through a shell, so model-supplied text cannot add
/// shell commands or redirect output.
/// </summary>
public static class GitTools
{
    static readonly Regex GitStatusRegex = new(@"<git_status\s*/>|<git_status>(?<arg>.*?)</git_status>", RegexOptions.Singleline | RegexOptions.IgnoreCase);
    static readonly Regex GitDiffRegex = new(@"<git_diff(?:\s+path=[""'](?<path>[^""']+)[""'])?\s*/>|<git_diff>(?<arg>.*?)</git_diff>", RegexOptions.Singleline | RegexOptions.IgnoreCase);
    static readonly Regex GitLogRegex = new(@"<git_log\s+count=[""'](?<count>\d+)[""']\s*/>|<git_log>(?<arg>.*?)</git_log>", RegexOptions.Singleline | RegexOptions.IgnoreCase);
    static readonly Regex GitAddRegex = new(@"<git_add>(?<arg>.*?)</git_add>", RegexOptions.Singleline | RegexOptions.IgnoreCase);
    static readonly Regex GitCommitRegex = new(@"<git_commit>(?<arg>.*?)</git_commit>", RegexOptions.Singleline | RegexOptions.IgnoreCase);
    static readonly Regex GitBranchRegex = new(@"<git_branch\s*/>|<git_branch>(?<arg>.*?)</git_branch>", RegexOptions.Singleline | RegexOptions.IgnoreCase);
    static readonly Regex GitPushRegex = new(@"<git_push\s*/>|<git_push>(?<arg>.*?)</git_push>", RegexOptions.Singleline | RegexOptions.IgnoreCase);
    static readonly Regex GitPullRegex = new(@"<git_pull\s*/>|<git_pull>(?<arg>.*?)</git_pull>", RegexOptions.Singleline | RegexOptions.IgnoreCase);

    public static bool HasGitCalls(string text) =>
        GitStatusRegex.IsMatch(text) || GitDiffRegex.IsMatch(text) || GitLogRegex.IsMatch(text) ||
        GitAddRegex.IsMatch(text) || GitCommitRegex.IsMatch(text) || GitBranchRegex.IsMatch(text) ||
        GitPushRegex.IsMatch(text) || GitPullRegex.IsMatch(text);

    public static async Task<string?> ExecuteGitCallsAsync(string responseText, AppConfig cfg, CancellationToken ct)
    {
        if (!HasGitCalls(responseText)) return null;

        var sb = new StringBuilder();
        bool anyExecuted = false;

        foreach (Match match in GitStatusRegex.Matches(responseText))
        {
            anyExecuted = true;
            var arg = match.Groups["arg"].Value.Trim();
            await RunGit(sb, "git_status", GitArgs("status", arg), cfg, ct);
        }

        foreach (Match match in GitDiffRegex.Matches(responseText))
        {
            anyExecuted = true;
            var path = match.Groups["path"].Value.Trim();
            var arg = match.Groups["arg"].Value.Trim();
            var args = path.Length > 0
                ? new[] { "diff", "--", path }
                : GitArgs("diff", arg);
            await RunGit(sb, "git_diff", args, cfg, ct);
        }

        foreach (Match match in GitLogRegex.Matches(responseText))
        {
            anyExecuted = true;
            var count = match.Groups["count"].Value.Trim();
            var arg = match.Groups["arg"].Value.Trim();
            var args = count.Length > 0
                ? new[] { "log", "-n", count }
                : GitArgs("log", arg);
            await RunGit(sb, "git_log", args, cfg, ct);
        }

        foreach (Match match in GitAddRegex.Matches(responseText))
        {
            anyExecuted = true;
            var arg = match.Groups["arg"].Value.Trim();
            if (arg.Length == 0) continue;
            await RunGit(sb, "git_add", GitArgs("add", arg), cfg, ct);
        }

        foreach (Match match in GitCommitRegex.Matches(responseText))
        {
            anyExecuted = true;
            var arg = match.Groups["arg"].Value.Trim();
            if (arg.Length == 0) continue;
            await RunGit(sb, "git_commit", new[] { "commit", "-m", arg }, cfg, ct);
        }

        foreach (Match match in GitBranchRegex.Matches(responseText))
        {
            anyExecuted = true;
            var arg = match.Groups["arg"].Value.Trim();
            await RunGit(sb, "git_branch", GitArgs("branch", arg), cfg, ct);
        }

        foreach (Match match in GitPushRegex.Matches(responseText))
        {
            anyExecuted = true;
            var arg = match.Groups["arg"].Value.Trim();
            await RunGit(sb, "git_push", GitArgs("push", arg), cfg, ct);
        }

        foreach (Match match in GitPullRegex.Matches(responseText))
        {
            anyExecuted = true;
            var arg = match.Groups["arg"].Value.Trim();
            await RunGit(sb, "git_pull", GitArgs("pull", arg), cfg, ct);
        }

        return anyExecuted ? sb.ToString() : null;
    }

    /// <summary>Executes one already-parsed Git call without converting arguments through XML or a shell.</summary>
    public static async Task<string?> ExecuteGitCallAsync(
        string toolName,
        IReadOnlyList<string> args,
        AppConfig cfg,
        CancellationToken ct)
    {
        if (args.Count == 0) return null;
        var sb = new StringBuilder();
        await RunGit(sb, toolName, args, cfg, ct);
        return sb.ToString();
    }

    static string[] GitArgs(string operation, string arg)
    {
        var args = new List<string> { operation };
        if (arg.Length > 0) args.AddRange(ParseArguments(arg));
        return args.ToArray();
    }

    /// <summary>Parses quoted command-line arguments without invoking a shell.</summary>
    internal static IReadOnlyList<string> ParseArguments(string input)
    {
        var result = new List<string>();
        var current = new StringBuilder();
        char? quote = null;
        bool escaped = false;
        bool hasToken = false;

        for (int i = 0; i < input.Length; i++)
        {
            char c = input[i];
            if (escaped)
            {
                current.Append(c);
                escaped = false;
                hasToken = true;
                continue;
            }

            if (c == '\\' && quote != '\'')
            {
                if (i + 1 < input.Length &&
                    (char.IsWhiteSpace(input[i + 1]) || input[i + 1] is '\\' or '\'' or '"'))
                {
                    escaped = true;
                    hasToken = true;
                }
                else
                {
                    current.Append(c);
                    hasToken = true;
                }
                continue;
            }

            if (quote is not null)
            {
                if (c == quote) quote = null;
                else current.Append(c);
                hasToken = true;
                continue;
            }

            if (c is '\'' or '"')
            {
                quote = c;
                hasToken = true;
                continue;
            }

            if (char.IsWhiteSpace(c))
            {
                if (hasToken)
                {
                    result.Add(current.ToString());
                    current.Clear();
                    hasToken = false;
                }
                continue;
            }

            current.Append(c);
            hasToken = true;
        }

        if (escaped || quote is not null)
            throw new ArgumentException("Unterminated quote or escape in Git arguments.");
        if (hasToken) result.Add(current.ToString());
        return result;
    }

    static async Task RunGit(StringBuilder sb, string toolName, IReadOnlyList<string> args, AppConfig cfg, CancellationToken ct)
    {
        if (args.Count == 0) return;

        string operation = args[0];
        string fullCmd = "git " + string.Join(" ", args.Select(Platform.EscapeShellArg));
        string actionKey = $"git:{string.Join(" ", args)}";
        bool freshApproval = operation is "add" or "commit" or "push" or "pull" ||
                             (operation == "branch" && args.Count > 1);

        var outcome = SafetyGate.RequestApproval(
            actionKey,
            $"Run git command: {fullCmd}",
            cfg,
            forceApproval: freshApproval);

        if (outcome == PermissionOutcome.Deny)
        {
            sb.AppendLine($"[Tool Result: {toolName} command=\"{fullCmd}\"]");
            sb.AppendLine("Permission denied by user.");
            sb.AppendLine();
            return;
        }

        var psi = new ProcessStartInfo
        {
            FileName = "git",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Directory.GetCurrentDirectory(),
        };
        foreach (var arg in args) psi.ArgumentList.Add(arg);

        AnsiConsole.MarkupLine($"[dim]$ {Markup.Escape(fullCmd)}[/]");

        var outputBuf = new StringBuilder();
        int exitCode = -1;
        Process? proc = null;

        try
        {
            proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start git.");
            var outputTask = proc.StandardOutput.ReadToEndAsync(ct);
            var errorTask = proc.StandardError.ReadToEndAsync(ct);
            await Task.WhenAll(outputTask, errorTask);
            await proc.WaitForExitAsync(ct);
            exitCode = proc.ExitCode;

            string output = SafeOutput(outputTask.Result);
            string error = SafeOutput(errorTask.Result);
            if (error.Length > 0)
            {
                outputBuf.AppendLine(error);
                AnsiConsole.MarkupLine($"[yellow]{Markup.Escape(error.TrimEnd())}[/]");
            }
            if (output.Length > 0)
            {
                outputBuf.Append(output);
                AnsiConsole.MarkupLine($"[dim]{Markup.Escape(output.TrimEnd())}[/]");
            }
        }
        catch (OperationCanceledException)
        {
            try { if (proc is { HasExited: false }) proc.Kill(entireProcessTree: true); } catch { }
            AnsiConsole.MarkupLine("[dim](git command interrupted)[/]");
            sb.AppendLine($"[Tool Result: {toolName} command=\"{fullCmd}\"]");
            sb.AppendLine("Command interrupted by user.");
            sb.AppendLine();
            throw;
        }
        catch (Exception ex)
        {
            AnsiConsole.MarkupLine($"[red]Git error:[/] {Markup.Escape(ex.Message)}");
            sb.AppendLine($"[Tool Result: {toolName} command=\"{fullCmd}\"]");
            sb.AppendLine("Error: " + AnsiText.Clean(ex.Message, false));
            sb.AppendLine();
        }
        finally
        {
            proc?.Dispose();
        }

        string raw = outputBuf.ToString();
        if (raw.Length > 24 * 1024)
            raw = raw[..(24 * 1024)] + "\n... [output truncated]";

        sb.AppendLine($"[Tool Result: {toolName} command=\"{fullCmd}\"]");
        sb.AppendLine($"Exit Code: {exitCode}");
        sb.AppendLine("Output:");
        sb.AppendLine("```");
        sb.AppendLine(string.IsNullOrWhiteSpace(raw) ? "(no output)" : raw.TrimEnd());
        sb.AppendLine("```");
        sb.AppendLine();
    }

    static string SafeOutput(string value) => AnsiText.Clean(value, keepNewlines: true);
}
