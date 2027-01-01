using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Ctv;

/// <summary>
/// CTV-owned agent tool runtime. It has no dependency on agy or on a provider's XML dialect:
/// calls are correlated DTOs, executed in source order, and returned as correlated results.
/// </summary>
public static class NativeAgentRuntime
{
    public const int DefaultMaxToolCallsPerTurn = 32;

    public static Task<AgentToolBatch> ExecuteAsync(
        string responseText,
        AppConfig cfg,
        int maxToolCalls,
        CancellationToken ct,
        AgentToolExecutor? executor = null) =>
        ExecuteCallsAsync(AgentToolCallParser.Parse(responseText), cfg, maxToolCalls, ct, executor);

    public static async Task<AgentToolBatch> ExecuteCallsAsync(
        IEnumerable<AgentToolCall> source,
        AppConfig cfg,
        int maxToolCalls,
        CancellationToken ct,
        AgentToolExecutor? executor = null)
    {
        var calls = source.ToArray();
        var results = new List<AgentToolResult>();
        bool truncated = false;
        bool cancelled = false;
        int attempted = 0;
        SafetyGate.ResetTurn();

        for (int i = 0; i < calls.Length; i++)
        {
            var call = calls[i];
            if (ct.IsCancellationRequested)
            {
                cancelled = true;
                break;
            }
            if (maxToolCalls > 0 && attempted >= maxToolCalls)
            {
                truncated = true;
                break;
            }

            attempted++;
            try
            {
                results.Add(await (executor ?? ExecuteCallAsync)(call, cfg, ct));
            }
            catch (OperationCanceledException)
            {
                results.Add(Error(call, "Tool execution was cancelled."));
                cancelled = true;
                break;
            }
            catch (Exception ex)
            {
                results.Add(Error(call, ex.Message));
            }
        }

        int skipped = calls.Length - attempted;
        if (skipped > 0)
        {
            string reason = cancelled
                ? "Tool call was not executed because execution was cancelled."
                : "Tool call was not executed because the per-response budget was reached.";
            for (int i = attempted; i < calls.Length; i++) results.Add(Error(calls[i], reason));
        }
        return new AgentToolBatch(calls, results, truncated, cancelled, skipped);
    }

    public static AgentToolBatch CreateCancelledBatch(IEnumerable<AgentToolCall> source, string reason)
    {
        var calls = source.ToArray();
        var results = calls.Select(x => Error(x, reason)).ToArray();
        return new AgentToolBatch(calls, results, false, true, calls.Length);
    }

    public static string FormatResults(AgentToolBatch batch)
    {
        var output = new StringBuilder();
        int failures = batch.Results.Count(x => x.IsError);
        output.AppendLine("[Tool Result: summary]");
        output.AppendLine($"✓ {batch.Results.Count - failures} tool call(s) completed");
        if (failures > 0) output.AppendLine($"✗ {failures} tool call(s) failed or were denied");
        if (batch.Truncated)
            output.AppendLine($"⚠ Tool call budget reached; {batch.SkippedCount} call(s) were not executed");
        if (batch.Cancelled)
            output.AppendLine($"⏹ Execution cancelled; {batch.SkippedCount} call(s) were not executed");
        output.AppendLine();
        foreach (var result in batch.Results)
        {
            output.AppendLine(result.Content);
            output.AppendLine();
        }
        return output.ToString();
    }

    public static ChatMessage ToAssistantMessage(string content, IEnumerable<AgentToolCall> calls) =>
        new("assistant", content) { ToolCalls = calls.ToList() };

    public static ChatMessage ToToolMessage(AgentToolResult result) =>
        new("tool", result.Content) { ToolCallId = result.CallId, ToolError = result.IsError };

    /// <summary>Flattens structured history for CLI/text-only providers without losing prior tool context.</summary>
    public static List<ChatMessage> ForLegacyProvider(IEnumerable<ChatMessage> history)
    {
        var result = new List<ChatMessage>();
        foreach (var message in history)
        {
            if (message.Role == "tool")
            {
                result.Add(new ChatMessage("user", message.Content));
                continue;
            }
            if (message.ToolCalls is not { Count: > 0 })
            {
                result.Add(new ChatMessage(message.Role, message.Content));
                continue;
            }

            var content = new StringBuilder(message.Content);
            if (content.Length > 0) content.AppendLine();
            foreach (var call in message.ToolCalls)
                content.AppendLine(AgentToolCallParser.ToXml(call));
            result.Add(new ChatMessage(message.Role, content.ToString()));
        }
        return result;
    }

    static async Task<AgentToolResult> ExecuteCallAsync(AgentToolCall call, AppConfig cfg, CancellationToken ct)
    {
        try { ValidateCallArguments(call); }
        catch (Exception ex) { return Error(call, ex.Message); }

        return call.Name switch
        {
            "read_file" => await WorkspaceTools.ReadFileAsync(call, cfg, ct),
            "write_file" => await WorkspaceTools.WriteFileAsync(call, cfg, ct),
            "edit_file" => await WorkspaceTools.EditFileAsync(call, cfg, ct),
            "list_dir" => await WorkspaceTools.ListDirectoryAsync(call, cfg, ct),
            "grep" => await WorkspaceTools.GrepAsync(call, cfg, ct),
            "glob" => await WorkspaceTools.GlobAsync(call, cfg, ct),
            "bash" => await ExecuteBashAsync(call, cfg, ct),
            "remember" => ExecuteRemember(call, cfg),
            "git_status" or "git_diff" or "git_log" or "git_add" or "git_commit" or "git_branch" or "git_push" or "git_pull" =>
                await ExecuteGitAsync(call, cfg, ct),
            "todo_add" or "todo_check" or "todo_uncheck" or "todo_remove" or "todo_list" => ExecuteTodo(call),
            "mcp_call" => await ExecuteMcpAsync(call, cfg, ct),
            _ => Error(call, $"Unknown tool '{call.Name}'."),
        };
    }

    static void ValidateCallArguments(AgentToolCall call)
    {
        var arguments = AgentToolArguments.Parse(call);
        switch (call.Name)
        {
            case "bash":
                AgentToolArguments.ValidateKnownProperties(arguments, "command");
                AgentToolArguments.RequiredString(arguments, "command");
                break;
            case "remember":
                AgentToolArguments.ValidateKnownProperties(arguments, "text");
                AgentToolArguments.RequiredString(arguments, "text");
                break;
            case "git_status":
                AgentToolArguments.ValidateKnownProperties(arguments, "args");
                ValidateStringArray(arguments, "args", allowString: true);
                break;
            case "git_diff":
                AgentToolArguments.ValidateKnownProperties(arguments, "path", "args");
                ValidateOptionalString(arguments, "path");
                ValidateStringArray(arguments, "args", allowString: true);
                break;
            case "git_log":
                AgentToolArguments.ValidateKnownProperties(arguments, "count", "args");
                ValidateOptionalString(arguments, "count", allowNumber: true);
                ValidateStringArray(arguments, "args", allowString: true);
                break;
            case "git_add":
                AgentToolArguments.ValidateKnownProperties(arguments, "args", "paths");
                ValidateStringArray(arguments, "args", allowString: true);
                ValidateStringArray(arguments, "paths", allowString: false);
                break;
            case "git_commit":
                AgentToolArguments.ValidateKnownProperties(arguments, "message", "args", "content");
                string? message = null;
                if (arguments.TryGetProperty("message", out var messageElement))
                {
                    if (messageElement.ValueKind != JsonValueKind.String) throw new InvalidOperationException("Commit message must be a string.");
                    message = messageElement.GetString();
                }
                else if (arguments.TryGetProperty("content", out var contentElement))
                {
                    if (contentElement.ValueKind != JsonValueKind.String) throw new InvalidOperationException("Commit content must be a string.");
                    message = contentElement.GetString();
                }
                else if (arguments.TryGetProperty("args", out var argsElement))
                {
                    if (argsElement.ValueKind != JsonValueKind.String) throw new InvalidOperationException("Commit arguments must be a string message.");
                    message = argsElement.GetString();
                }
                if (string.IsNullOrWhiteSpace(message)) throw new InvalidOperationException("A commit message is required.");
                break;
            case "git_branch":
            case "git_push":
            case "git_pull":
                AgentToolArguments.ValidateKnownProperties(arguments, "args");
                ValidateStringArray(arguments, "args", allowString: true);
                break;
            case "todo_add":
                AgentToolArguments.ValidateKnownProperties(arguments, "text");
                AgentToolArguments.RequiredString(arguments, "text");
                break;
            case "todo_check":
            case "todo_uncheck":
            case "todo_remove":
                AgentToolArguments.ValidateKnownProperties(arguments, "id");
                if (!arguments.TryGetProperty("id", out var id) ||
                    id.ValueKind is not (JsonValueKind.String or JsonValueKind.Number))
                    throw new InvalidOperationException("A numeric todo id is required.");
                break;
            case "mcp_call":
                if (!arguments.TryGetProperty("server", out var server) || server.ValueKind != JsonValueKind.String ||
                    !arguments.TryGetProperty("tool", out var tool) || tool.ValueKind != JsonValueKind.String)
                    throw new InvalidOperationException("MCP server and tool names are required strings.");
                if (arguments.TryGetProperty("arguments", out _)) AgentToolArguments.Object(arguments, "arguments");
                break;
        }
    }

    static void ValidateOptionalString(JsonElement arguments, string name, bool allowNumber = false)
    {
        if (!arguments.TryGetProperty(name, out var value)) return;
        if (value.ValueKind == JsonValueKind.String || (allowNumber && value.ValueKind == JsonValueKind.Number)) return;
        throw new InvalidOperationException($"Tool argument '{name}' must be {(allowNumber ? "a string or number" : "a string")}.");
    }

    static void ValidateStringArray(JsonElement arguments, string name, bool allowString)
    {
        if (!arguments.TryGetProperty(name, out var value)) return;
        if (allowString && value.ValueKind == JsonValueKind.String) return;
        if (value.ValueKind == JsonValueKind.Array && value.EnumerateArray().All(x => x.ValueKind == JsonValueKind.String)) return;
        throw new InvalidOperationException($"Tool argument '{name}' must be {(allowString ? "a string or string array" : "a string array")}.");
    }

    static async Task<AgentToolResult> ExecuteBashAsync(AgentToolCall call, AppConfig cfg, CancellationToken ct)
    {
        string command = AgentToolArguments.String(AgentToolArguments.Parse(call), "command") ?? "";
        if (string.IsNullOrWhiteSpace(command)) return Error(call, "A non-empty shell command is required.");
        var (allowed, exitCode, output) = await ToolRunner.ExecuteCommandAsync(command, cfg, ct);
        var text = new StringBuilder();
        text.AppendLine($"[Tool Result: bash]\nCommand: {command}");
        if (!allowed)
        {
            text.AppendLine("Permission denied by user.");
            return new AgentToolResult(call.Id, call.Name, text.ToString(), true);
        }
        text.AppendLine($"Exit Code: {exitCode}");
        text.AppendLine("Output:");
        text.AppendLine("```");
        text.AppendLine(string.IsNullOrWhiteSpace(output) ? "(no output)" : output.TrimEnd());
        text.AppendLine("```");
        return new AgentToolResult(call.Id, call.Name, text.ToString(), exitCode != 0);
    }

    static AgentToolResult ExecuteRemember(AgentToolCall call, AppConfig cfg)
    {
        string text = AgentToolArguments.String(AgentToolArguments.Parse(call), "text")?.Trim() ?? "";
        if (text.Length == 0) return Error(call, "Memory text must not be empty.");
        var outcome = SafetyGate.RequestApproval(
            $"memory:write:{text}",
            $"Save persistent memory: {text}",
            cfg,
            forceApproval: true);
        if (outcome == PermissionOutcome.Deny)
            return Error(call, "Permission denied by user; memory was not saved.");
        Memories.Add(text);
        return new AgentToolResult(call.Id, call.Name, $"[Tool Result: remember]\nMemory saved: {text}", false);
    }

    static async Task<AgentToolResult> ExecuteGitAsync(AgentToolCall call, AppConfig cfg, CancellationToken ct)
    {
        var arguments = AgentToolArguments.Parse(call);
        string? argsText = AgentToolArguments.String(arguments, "args");
        string[] extra = argsText is null
            ? AgentToolArguments.StringArray(arguments, "args").ToArray()
            : GitTools.ParseArguments(argsText).ToArray();
        string[] paths = AgentToolArguments.StringArray(arguments, "paths").ToArray();
        string? path = AgentToolArguments.String(arguments, "path");
        string? count = AgentToolArguments.String(arguments, "count");
        string? message = AgentToolArguments.String(arguments, "message");
        if (message is null) message = AgentToolArguments.String(arguments, "content") ?? argsText;

        string[] args = call.Name switch
        {
            "git_status" => new[] { "status" }.Concat(extra).ToArray(),
            "git_diff" => !string.IsNullOrWhiteSpace(path)
                ? new[] { "diff" }.Concat(extra).Concat(new[] { "--", path }).ToArray()
                : new[] { "diff" }.Concat(extra).ToArray(),
            "git_log" => !string.IsNullOrWhiteSpace(count)
                ? new[] { "log", "-n", count }.Concat(extra).ToArray()
                : new[] { "log" }.Concat(extra).ToArray(),
            "git_add" => paths.Length > 0
                ? new[] { "add" }.Concat(extra).Concat(new[] { "--" }).Concat(paths).ToArray()
                : new[] { "add" }.Concat(extra).ToArray(),
            "git_commit" => string.IsNullOrWhiteSpace(message)
                ? Array.Empty<string>()
                : new[] { "commit", "-m", message },
            "git_branch" => new[] { "branch" }.Concat(extra).ToArray(),
            "git_push" => new[] { "push" }.Concat(extra).ToArray(),
            "git_pull" => new[] { "pull" }.Concat(extra).ToArray(),
            _ => Array.Empty<string>(),
        };
        if (args.Length == 0) return Error(call, "Git arguments are incomplete.");

        string? content = await GitTools.ExecuteGitCallAsync(call.Name, args, cfg, ct);
        if (content is null) return Error(call, "Git did not return a result.");
        return new AgentToolResult(call.Id, call.Name, content, GitFailed(content));
    }

    static bool GitFailed(string content)
    {
        if (content.Contains("Permission denied", StringComparison.OrdinalIgnoreCase) ||
            content.Contains("Error:", StringComparison.OrdinalIgnoreCase)) return true;
        var match = Regex.Match(content, @"Exit Code:\s*(?<code>\d+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        return match.Success && int.TryParse(match.Groups["code"].Value, out int code) && code != 0;
    }

    static AgentToolResult ExecuteTodo(AgentToolCall call)
    {
        var arguments = AgentToolArguments.Parse(call);
        try
        {
            switch (call.Name)
            {
                case "todo_add":
                    string text = AgentToolArguments.String(arguments, "text")?.Trim() ?? "";
                    if (text.Length == 0) return Error(call, "Todo text must not be empty.");
                    Todos.Add(text);
                    return new AgentToolResult(call.Id, call.Name, $"[Tool Result: todo_add]\nAdded todo: {text}", false);
                case "todo_check":
                case "todo_uncheck":
                case "todo_remove":
                    string idText = AgentToolArguments.String(arguments, "id") ?? "";
                    if (!int.TryParse(idText, out int id)) return Error(call, "A numeric todo id is required.");
                    if (!Todos.Current.Any(x => x.Id == id)) return Error(call, $"Todo #{id} was not found.");
                    if (call.Name == "todo_check") Todos.Check(id);
                    else if (call.Name == "todo_uncheck") Todos.Uncheck(id);
                    else Todos.Remove(id);
                    return new AgentToolResult(call.Id, call.Name, $"[Tool Result: {call.Name}]\nUpdated todo #{id}.", false);
                case "todo_list":
                    var output = new StringBuilder("[Tool Result: todo_list]\nCurrent todos:\n");
                    if (Todos.Current.Count == 0) output.AppendLine("(none)");
                    foreach (var todo in Todos.Current)
                        output.AppendLine($"  [{(todo.IsDone ? "x" : " ")}] {todo.Id}. {todo.Text}");
                    return new AgentToolResult(call.Id, call.Name, output.ToString(), false);
                default:
                    return Error(call, "Unknown todo operation.");
            }
        }
        catch (Exception ex)
        {
            return Error(call, ex.Message);
        }
    }

    static async Task<AgentToolResult> ExecuteMcpAsync(AgentToolCall call, AppConfig cfg, CancellationToken ct)
    {
        var arguments = AgentToolArguments.Parse(call);
        string? server = AgentToolArguments.String(arguments, "server");
        string? tool = AgentToolArguments.String(arguments, "tool");
        if (string.IsNullOrWhiteSpace(server) || string.IsNullOrWhiteSpace(tool))
            return Error(call, "MCP server and tool names are required.");

        string fullName = $"mcp:{server}:{tool}";
        var outcome = SafetyGate.RequestApproval(
            fullName,
            $"Call MCP tool: {fullName}",
            cfg);
        if (outcome == PermissionOutcome.Deny)
            return Error(call, "Permission denied by user.");

        try
        {
            JsonElement mcpArguments = McpArguments(arguments);
            string result = await McpManager.CallToolAsync(fullName, mcpArguments, ct);
            return new AgentToolResult(
                call.Id,
                call.Name,
                $"[Tool Result: mcp_call]\nSuccess:\n```\n{result}\n```",
                false);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { return Error(call, ex.Message); }
    }

    static JsonElement McpArguments(JsonElement arguments)
    {
        if (arguments.TryGetProperty("arguments", out var nested) && nested.ValueKind == JsonValueKind.Object)
            return nested.Clone();

        using var ms = new MemoryStream();
        using (var writer = new Utf8JsonWriter(ms))
        {
            writer.WriteStartObject();
            foreach (var property in arguments.EnumerateObject())
            {
                if (property.NameEquals("server") || property.NameEquals("tool")) continue;
                property.WriteTo(writer);
            }
            writer.WriteEndObject();
        }
        using var doc = JsonDocument.Parse(ms.ToArray());
        return doc.RootElement.Clone();
    }

    static AgentToolResult Error(AgentToolCall call, string message) =>
        new(call.Id, call.Name, $"[Tool Result: {call.Name}]\nError: {AnsiText.Clean(message, false)}", true);
}
