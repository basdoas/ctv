using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Ctv;

/// <summary>A provider-independent tool invocation with a stable correlation ID.</summary>
public sealed record AgentToolCall(
    string Id,
    string Name,
    string ArgumentsJson,
    string? RawText = null,
    int Position = -1);

/// <summary>The result of one tool invocation. Errors are returned to the model, not thrown away.</summary>
public sealed record AgentToolResult(
    string CallId,
    string Name,
    string Content,
    bool IsError);

/// <summary>A batch of calls and the results that were actually executed.</summary>
public sealed record AgentToolBatch(
    IReadOnlyList<AgentToolCall> Calls,
    IReadOnlyList<AgentToolResult> Results,
    bool Truncated,
    bool Cancelled = false,
    int SkippedCount = 0);

/// <summary>Optional executor seam for embedders and deterministic tests.</summary>
public delegate Task<AgentToolResult> AgentToolExecutor(
    AgentToolCall call,
    AppConfig cfg,
    CancellationToken ct);

/// <summary>A text delta and/or completed tool calls from a structured provider stream.</summary>
public sealed record AgentStreamEvent(
    string? TextDelta = null,
    IReadOnlyList<AgentToolCall>? ToolCalls = null);

/// <summary>A JSON-schema tool description sent to providers that support native tool calling.</summary>
public sealed record AgentToolDefinition(
    string Name,
    string Description,
    string ParametersJson);

/// <summary>Optional structured streaming contract. Existing providers can remain text-only.</summary>
public interface IChatProviderWithTools : IChatProvider
{
    IAsyncEnumerable<AgentStreamEvent> StreamWithToolsAsync(
        IReadOnlyList<ChatMessage> history,
        string system,
        IReadOnlyList<AgentToolDefinition> tools,
        CancellationToken ct);
}

/// <summary>JSON argument helpers shared by the native dispatcher and workspace tools.</summary>
public static class AgentToolArguments
{
    public static JsonElement Parse(AgentToolCall call)
    {
        if (string.IsNullOrWhiteSpace(call.ArgumentsJson))
            throw new InvalidOperationException("Tool arguments must be a JSON object.");
        try
        {
            using var doc = JsonDocument.Parse(call.ArgumentsJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                throw new InvalidOperationException("Tool arguments must be a JSON object.");
            return doc.RootElement.Clone();
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException("Tool arguments contain invalid JSON.", ex);
        }
    }

    static JsonElement EmptyObject()
    {
        using var doc = JsonDocument.Parse("{}");
        return doc.RootElement.Clone();
    }

    public static string RequiredString(JsonElement arguments, string name)
    {
        if (arguments.ValueKind != JsonValueKind.Object || !arguments.TryGetProperty(name, out var value))
            throw new InvalidOperationException($"Missing required tool argument '{name}'.");
        if (value.ValueKind != JsonValueKind.String)
            throw new InvalidOperationException($"Tool argument '{name}' must be a string.");
        return value.GetString() ?? "";
    }

    public static void ValidateKnownProperties(JsonElement arguments, params string[] allowed)
    {
        if (arguments.ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException("Tool arguments must be an object.");
        var allowedSet = new HashSet<string>(allowed, StringComparer.Ordinal);
        foreach (var property in arguments.EnumerateObject())
            if (!allowedSet.Contains(property.Name))
                throw new InvalidOperationException($"Unknown tool argument '{property.Name}'.");
    }

    public static string? String(JsonElement arguments, string name)
    {
        if (arguments.ValueKind != JsonValueKind.Object ||
            !arguments.TryGetProperty(name, out var value)) return null;
        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => value.ToString(),
            _ => null,
        };
    }

    public static IReadOnlyList<string> StringArray(JsonElement arguments, string name)
    {
        if (arguments.ValueKind != JsonValueKind.Object ||
            !arguments.TryGetProperty(name, out var value)) return Array.Empty<string>();
        if (value.ValueKind == JsonValueKind.Array)
            return value.EnumerateArray()
                .Where(x => x.ValueKind == JsonValueKind.String)
                .Select(x => x.GetString() ?? "")
                .ToArray();
        if (value.ValueKind == JsonValueKind.String)
            return new[] { value.GetString() ?? "" };
        return Array.Empty<string>();
    }

    public static JsonElement Object(JsonElement arguments, string name)
    {
        if (arguments.ValueKind != JsonValueKind.Object) throw new InvalidOperationException("Tool arguments must be an object.");
        if (!arguments.TryGetProperty(name, out var value)) return EmptyObject();
        if (value.ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException($"Tool argument '{name}' must be an object.");
        return value.Clone();
    }

    public static string ToJson(IReadOnlyDictionary<string, string> values)
    {
        using var ms = new MemoryStream();
        using (var writer = new Utf8JsonWriter(ms))
        {
            writer.WriteStartObject();
            foreach (var (key, value) in values) writer.WriteString(key, value);
            writer.WriteEndObject();
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }
}

/// <summary>
/// Normalizes the existing XML tool syntax into the same DTOs used by native provider events.
/// The parser is deliberately source-ordered; execution never groups calls by tool category.
/// </summary>
public static class AgentToolCallParser
{
    static readonly Regex CallRegex = new(
        @"<(?<name>bash|read_file|write_file|edit_file|remember|git_status|git_diff|git_log|git_add|git_commit|git_branch|git_push|git_pull|todo_add|todo_check|todo_uncheck|todo_remove|todo_list|mcp_call|list_dir|grep|glob)(?<attrs>(?:\s+[^<>]*?)?)\s*(?:/>|>(?<body>.*?)</\k<name>\s*>)",
        RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    static readonly Regex AttributeRegex = new(
        @"(?<key>[A-Za-z_][A-Za-z0-9_-]*)\s*=\s*(?:""(?<dq>[^""]*)""|'(?<sq>[^']*)'|(?<bare>[^\s>]+))",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    static readonly Regex OldRegex = new(@"<old>(?<value>.*?)</old\s*>", RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex NewRegex = new(@"<new>(?<value>.*?)</new\s*>", RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex McpArgRegex = new(
        @"<arg\s+key=[""'](?<key>[^""']+)[""'](?<rest>.*?)(?:/>|>(?<body>.*?)</arg\s*>)",
        RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static IReadOnlyList<AgentToolCall> Parse(string? text)
    {
        if (string.IsNullOrEmpty(text)) return Array.Empty<AgentToolCall>();
        var calls = new List<AgentToolCall>();
        foreach (Match match in CallRegex.Matches(text))
        {
            // Examples in fenced code blocks are documentation, not requests to execute tools.
            if (IsInsideFencedCodeBlock(text, match.Index)) continue;

            string name = match.Groups["name"].Value.ToLowerInvariant();
            var attributes = ParseAttributes(match.Groups["attrs"].Value);
            string body = match.Groups["body"].Value;
            var args = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var (key, value) in attributes) args[key.ToLowerInvariant()] = value;

            switch (name)
            {
                case "bash":
                    args["command"] = Decode(body.Trim());
                    break;
                case "read_file":
                    if (!args.ContainsKey("path")) args["path"] = Decode(body.Trim());
                    break;
                case "write_file":
                    args["content"] = Decode(body);
                    break;
                case "edit_file":
                    args["old"] = Decode(OldRegex.Match(body).Groups["value"].Value);
                    args["new"] = Decode(NewRegex.Match(body).Groups["value"].Value);
                    break;
                case "remember":
                    args["text"] = Decode(body.Trim());
                    break;
                case "git_diff":
                    if (!args.ContainsKey("path") || body.Trim().Length > 0) args["args"] = Decode(body.Trim());
                    break;
                case "git_log":
                    if (!args.ContainsKey("count") || body.Trim().Length > 0) args["args"] = Decode(body.Trim());
                    break;
                case "git_commit":
                    if (body.Trim().Length > 0 || !args.ContainsKey("message")) args["message"] = Decode(body.Trim());
                    break;
                case "git_status":
                case "git_add":
                case "git_branch":
                case "git_push":
                case "git_pull":
                    if (body.Trim().Length > 0 || !args.ContainsKey("args")) args["args"] = Decode(body.Trim());
                    break;
                case "todo_add":
                    args["text"] = Decode(body.Trim());
                    break;
                case "todo_check":
                case "todo_uncheck":
                case "todo_remove":
                    if (!args.ContainsKey("id")) args["id"] = Decode(body.Trim());
                    break;
                case "mcp_call":
                    ParseMcpArguments(body, args);
                    break;
                case "grep":
                    if (!args.ContainsKey("pattern")) args["pattern"] = Decode(body.Trim());
                    break;
                case "glob":
                    if (!args.ContainsKey("pattern")) args["pattern"] = Decode(body.Trim());
                    break;
            }

            calls.Add(new AgentToolCall(
                $"call_{calls.Count + 1}",
                name,
                AgentToolArguments.ToJson(args),
                match.Value,
                match.Index));
        }
        return calls;
    }

    /// <summary>Projects a structured call back to the legacy XML dialect for text-only providers.</summary>
    public static string ToXml(AgentToolCall call)
    {
        if (!string.IsNullOrEmpty(call.RawText)) return call.RawText;
        var arguments = AgentToolArguments.Parse(call);
        string? S(string name) => AgentToolArguments.String(arguments, name);
        string A(string name) => Escape(S(name) ?? "");
        string OptionalA(string name) => string.IsNullOrEmpty(S(name)) ? "" : $" {name}=\"{A(name)}\"";

        switch (call.Name)
        {
            case "bash": return $"<bash>{Escape(S("command") ?? "")}</bash>";
            case "read_file": return $"<read_file path=\"{A("path")}\" />";
            case "write_file": return $"<write_file path=\"{A("path")}\">{Escape(S("content") ?? "")}</write_file>";
            case "edit_file": return $"<edit_file path=\"{A("path")}\"><old>{Escape(S("old") ?? "")}</old><new>{Escape(S("new") ?? "")}</new></edit_file>";
            case "remember": return $"<remember>{Escape(S("text") ?? "")}</remember>";
            case "git_diff":
                return !string.IsNullOrEmpty(S("path"))
                    ? $"<git_diff path=\"{A("path")}\"{OptionalA("args")} />"
                    : $"<git_diff>{Escape(S("args") ?? "")}</git_diff>";
            case "git_log":
                return !string.IsNullOrEmpty(S("count"))
                    ? $"<git_log count=\"{A("count")}\"{OptionalA("args")} />"
                    : $"<git_log>{Escape(S("args") ?? "")}</git_log>";
            case "git_commit": return $"<git_commit>{Escape(S("message") ?? S("args") ?? "")}</git_commit>";
            case "git_add":
                {
                    string paths = string.Join(" ", AgentToolArguments.StringArray(arguments, "paths").Select(Platform.EscapeShellArg));
                    string allArgs = paths.Length > 0
                        ? string.Join(" ", new[] { S("args") ?? "", "--", paths }.Where(x => x.Length > 0))
                        : S("args") ?? "";
                    return allArgs.Length == 0 ? "<git_add />" : $"<git_add>{Escape(allArgs)}</git_add>";
                }
            case "git_status":
            case "git_branch":
            case "git_push":
            case "git_pull":
                string gitArgs = S("args") ?? string.Join(" ", AgentToolArguments.StringArray(arguments, "paths"));
                return gitArgs.Length == 0
                    ? $"<{call.Name} />"
                    : $"<{call.Name}>{Escape(gitArgs)}</{call.Name}>";
            case "todo_add": return $"<todo_add>{Escape(S("text") ?? "")}</todo_add>";
            case "todo_check":
            case "todo_uncheck":
            case "todo_remove": return $"<{call.Name} id=\"{A("id")}\" />";
            case "todo_list": return "<todo_list />";
            case "list_dir": return $"<list_dir{OptionalA("path")} />";
            case "grep":
            case "glob": return $"<{call.Name}{OptionalA("path")} pattern=\"{A("pattern")}\" />";
            case "mcp_call":
                {
                    var xml = new StringBuilder($"<mcp_call server=\"{A("server")}\" tool=\"{A("tool")}\">");
                    if (arguments.TryGetProperty("arguments", out var nested) && nested.ValueKind == JsonValueKind.Object)
                    {
                        foreach (var property in nested.EnumerateObject())
                            xml.Append($"<arg key=\"{Escape(property.Name)}\" value=\"{Escape(JsonValue(property.Value))}\" />");
                    }
                    else
                    {
                        foreach (var property in arguments.EnumerateObject())
                        {
                            if (property.NameEquals("server") || property.NameEquals("tool")) continue;
                            xml.Append($"<arg key=\"{Escape(property.Name)}\" value=\"{Escape(JsonValue(property.Value))}\" />");
                        }
                    }
                    xml.Append("</mcp_call>");
                    return xml.ToString();
                }
            default:
                return $"<!-- {Escape(call.Name)} {Escape(call.ArgumentsJson)} -->";
        }
    }

    static string JsonValue(JsonElement value) =>
        value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : value.GetRawText();

    static string Escape(string value) => value
        .Replace("&", "&amp;")
        .Replace("<", "&lt;")
        .Replace(">", "&gt;")
        .Replace("\"", "&quot;")
        .Replace("'", "&apos;");

    public static bool HasToolCalls(string? text) => Parse(text).Count > 0;

    static string Decode(string value) => System.Net.WebUtility.HtmlDecode(value);

    static Dictionary<string, string> ParseAttributes(string text)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match match in AttributeRegex.Matches(text))
        {
            string value = match.Groups["dq"].Success
                ? match.Groups["dq"].Value
                : match.Groups["sq"].Success ? match.Groups["sq"].Value : match.Groups["bare"].Value;
            result[match.Groups["key"].Value] = Decode(value);
        }
        return result;
    }

    static void ParseMcpArguments(string body, Dictionary<string, string> args)
    {
        foreach (Match match in McpArgRegex.Matches(body))
        {
            string key = Decode(match.Groups["key"].Value.Trim());
            if (key.Length == 0) continue;
            var restAttributes = ParseAttributes(match.Groups["rest"].Value);
            string value = restAttributes.TryGetValue("value", out var attributeValue)
                ? attributeValue
                : Decode(match.Groups["body"].Value);
            args[key] = value;
        }
    }

    static bool IsInsideFencedCodeBlock(string text, int position)
    {
        char fence = '\0';
        int fenceLength = 0;
        int lineStart = 0;
        while (lineStart < position)
        {
            int newline = text.IndexOf('\n', lineStart);
            int lineEnd = newline < 0 || newline > position ? position : newline;
            string line = text[lineStart..lineEnd].TrimStart();
            if (line.Length > 0 && line[0] is '`' or '~')
            {
                char marker = line[0];
                int count = 0;
                while (count < line.Length && line[count] == marker) count++;
                bool closingOnly = line[count..].Trim().Length == 0;
                if (count >= 3)
                {
                    if (fence == '\0')
                    {
                        fence = marker;
                        fenceLength = count;
                    }
                    else if (fence == marker && count >= fenceLength && closingOnly)
                    {
                        fence = '\0';
                        fenceLength = 0;
                    }
                }
            }
            lineStart = lineEnd + 1;
        }
        return fence != '\0';
    }
}
