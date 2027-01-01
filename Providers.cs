using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;

namespace Ctv;

public sealed record ChatMessage(string Role, string Content)
{
    // Optional structured fields are used only by providers with native tool calling.
    // Legacy providers continue to use Role + Content exactly as before.
    public List<AgentToolCall>? ToolCalls { get; init; }
    public string? ToolCallId { get; init; }
    public bool ToolError { get; init; }
}

public interface IChatProvider
{
    IAsyncEnumerable<string> StreamAsync(IReadOnlyList<ChatMessage> history, string system, CancellationToken ct);
}

public static class Providers
{
    // The timeout covers connection/response headers; streaming reads remain cancellable by the caller.
    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(2) };

    public static IChatProvider Create(ProviderConfig p) => p.Kind switch
    {
        "antigravity" => new AntigravityProvider(p),
        "gemini-cli" => new GeminiCliProvider(p),
        "anthropic" => new AnthropicProvider(p),
        "gemini" => new GeminiProvider(p),
        _ => new OpenAiCompatProvider(p),
    };

    /// <summary>Sends a request and assembles complete SSE data events, including multiline JSON.</summary>
    internal static async IAsyncEnumerable<string> PostSse(HttpRequestMessage req, [EnumeratorCancellation] CancellationToken ct)
    {
        using var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!resp.IsSuccessStatusCode)
        {
            var body = await resp.Content.ReadAsStringAsync(ct);
            throw new InvalidOperationException($"HTTP {(int)resp.StatusCode}: {AnsiText.Clean(body, false)}");
        }

        await using var stream = await resp.Content.ReadAsStreamAsync(ct);
        using var reader = new StreamReader(stream);
        var dataLines = new List<string>();
        while (await reader.ReadLineAsync(ct) is { } line)
        {
            if (line.Length == 0)
            {
                if (dataLines.Count == 0) continue;
                string payload = string.Join("\n", dataLines);
                dataLines.Clear();
                if (payload.Length > 0) yield return payload;
                continue;
            }
            if (line.StartsWith(':')) continue; // SSE comment/keepalive
            if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
            string value = line[5..];
            if (value.StartsWith(' ')) value = value[1..];
            dataLines.Add(value);
        }
        if (dataLines.Count > 0)
        {
            string payload = string.Join("\n", dataLines);
            if (payload.Length > 0) yield return payload;
        }
    }

    // Hand-written JSON (Utf8JsonWriter) keeps everything reflection-free, so Native AOT is happy.
    internal static StringContent Json(Action<Utf8JsonWriter> write)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms)) write(w);
        return new StringContent(Encoding.UTF8.GetString(ms.ToArray()), Encoding.UTF8, "application/json");
    }

    /// <summary>Asks the provider which models it offers (so defaults never go stale).</summary>
    public static async Task<List<string>> ListModelsAsync(ProviderConfig p, CancellationToken ct = default)
    {
        if (p.Kind == "antigravity")
            return await AntigravityCli.ListModelsAsync(p, ct);
        if (p.Kind == "gemini-cli")
            return GeminiCli.DefaultModels.ToList();

        var key = ConfigStore.ResolveKey(p);
        var baseUrl = p.BaseUrl.TrimEnd('/');
        HttpRequestMessage req;
        switch (p.Kind)
        {
            case "anthropic":
                req = new HttpRequestMessage(HttpMethod.Get, baseUrl + "/v1/models?limit=100");
                req.Headers.Add("x-api-key", key);
                req.Headers.Add("anthropic-version", "2023-06-01");
                break;
            case "gemini":
                req = new HttpRequestMessage(HttpMethod.Get, baseUrl + "/v1beta/models?pageSize=200");
                GeminiProvider.ApplyAuthHeader(req, key);
                break;
            default:
                req = new HttpRequestMessage(HttpMethod.Get, baseUrl + "/models");
                if (key.Length > 0) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
                break;
        }

        using (req)
        using (var resp = await Http.SendAsync(req, ct))
        {
            var body = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
                throw new InvalidOperationException($"HTTP {(int)resp.StatusCode}: {body}");

            return ParseModelsResponse(p.Kind, body);
        }
    }

    public static List<string> ParseModelsResponse(string kind, string jsonBody)
    {
        using var doc = JsonDocument.Parse(jsonBody);
        var ids = new List<string>();
        if (kind == "gemini")
        {
            if (doc.RootElement.TryGetProperty("models", out var ms))
            {
                foreach (var m in ms.EnumerateArray())
                {
                    if (m.TryGetProperty("supportedGenerationMethods", out var methods) &&
                        methods.ValueKind == JsonValueKind.Array)
                    {
                        bool canGenerate = false;
                        foreach (var method in methods.EnumerateArray())
                        {
                            var mv = method.GetString();
                            if (mv is "generateContent" or "streamGenerateContent")
                            {
                                canGenerate = true;
                                break;
                            }
                        }
                        if (!canGenerate) continue;
                    }

                    var name = m.TryGetProperty("name", out var nEl) ? nEl.GetString() ?? "" : "";
                    var clean = name.StartsWith("models/", StringComparison.Ordinal) ? name[7..] : name;
                    if (!string.IsNullOrEmpty(clean))
                        ids.Add(clean);
                }
            }
        }
        else if (doc.RootElement.TryGetProperty("data", out var data))
        {
            foreach (var m in data.EnumerateArray())
                if (m.TryGetProperty("id", out var id) && id.GetString() is { } s)
                    ids.Add(s);
        }
        ids.Sort(StringComparer.OrdinalIgnoreCase);
        return ids;
    }
}

/// <summary>OpenAI, NVIDIA NIM, Mistral, OpenRouter, Groq, Ollama, LM Studio... anything speaking /chat/completions.</summary>
sealed class OpenAiCompatProvider(ProviderConfig p) : IChatProviderWithTools
{
    public async IAsyncEnumerable<string> StreamAsync(
        IReadOnlyList<ChatMessage> history, string system, [EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var item in StreamWithToolsAsync(history, system, Array.Empty<AgentToolDefinition>(), ct))
            if (!string.IsNullOrEmpty(item.TextDelta)) yield return item.TextDelta;
    }

    public async IAsyncEnumerable<AgentStreamEvent> StreamWithToolsAsync(
        IReadOnlyList<ChatMessage> history,
        string system,
        IReadOnlyList<AgentToolDefinition> tools,
        [EnumeratorCancellation] CancellationToken ct)
    {
        using var req = CreateRequest(history, system, tools);
        var key = ConfigStore.ResolveKey(p);
        if (key.Length > 0) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);

        var pendingCalls = new SortedDictionary<int, ToolCallBuilder>();
        bool terminal = false;
        await foreach (var data in Providers.PostSse(req, ct))
        {
            if (data == "[DONE]")
            {
                terminal = true;
                break;
            }
            using var doc = JsonDocument.Parse(data);
            var root = doc.RootElement;
            if (root.TryGetProperty("error", out var error) && error.ValueKind != JsonValueKind.Null)
                throw new InvalidOperationException($"Provider error: {AnsiText.Clean(error.ToString(), false)}");
            if (!root.TryGetProperty("choices", out var choices) || choices.GetArrayLength() == 0) continue;

            var choice = choices[0];
            if (choice.TryGetProperty("delta", out var delta))
            {
                if (delta.TryGetProperty("content", out var content) &&
                    content.ValueKind == JsonValueKind.String && content.GetString() is { Length: > 0 } text)
                    yield return new AgentStreamEvent(TextDelta: text);

                if (delta.TryGetProperty("tool_calls", out var toolCalls) && toolCalls.ValueKind == JsonValueKind.Array)
                {
                    foreach (var toolCall in toolCalls.EnumerateArray())
                    {
                        int index = toolCall.TryGetProperty("index", out var indexElement) && indexElement.TryGetInt32(out int value)
                            ? value
                            : 0;
                        if (!pendingCalls.TryGetValue(index, out var builder))
                        {
                            builder = new ToolCallBuilder(index);
                            pendingCalls[index] = builder;
                        }
                        if (toolCall.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String)
                            builder.Id = id.GetString() ?? builder.Id;
                        if (toolCall.TryGetProperty("function", out var function))
                        {
                            if (function.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String)
                                builder.Name = name.GetString() ?? builder.Name;
                            if (function.TryGetProperty("arguments", out var arguments))
                            {
                                if (arguments.ValueKind != JsonValueKind.String)
                                    throw new InvalidOperationException("Provider returned non-string tool arguments.");
                                builder.ArgumentsSpecified = true;
                                builder.Arguments.Append(arguments.GetString());
                            }
                        }
                    }
                }
            }
            if (choice.TryGetProperty("finish_reason", out var finish) && finish.ValueKind == JsonValueKind.String)
            {
                string reason = finish.GetString() ?? "";
                if (reason is "error" or "content_filter")
                    throw new InvalidOperationException($"The provider ended the response with '{reason}'.");
                if (reason is "length" or "max_tokens")
                {
                    if (pendingCalls.Count > 0)
                        throw new InvalidOperationException("The provider ended a tool call because the response length limit was reached.");
                    terminal = true;
                }
                else if (reason is "tool_calls" or "function_call")
                {
                    terminal = true;
                }
                else if (reason is "stop" or "end_turn" or "stop_sequence")
                {
                    if (pendingCalls.Count > 0)
                        throw new InvalidOperationException("The provider finished a response with tool calls but no tool-call finish reason.");
                    terminal = true;
                }
                else throw new InvalidOperationException($"The provider returned an unknown finish reason '{reason}'.");
            }
        }

        if (pendingCalls.Count > 0 && !terminal)
            throw new InvalidOperationException("The provider stream ended before the tool call was complete.");
        // Do not expose or execute calls if the stream failed: the exception above prevents this event.
        var completed = pendingCalls.Values.Select(x => x.ToCall()).ToArray();
        if (completed.Length > 0) yield return new AgentStreamEvent(ToolCalls: completed);
    }

    HttpRequestMessage CreateRequest(
        IReadOnlyList<ChatMessage> history,
        string system,
        IReadOnlyList<AgentToolDefinition> tools)
    {
        return new HttpRequestMessage(HttpMethod.Post, p.BaseUrl.TrimEnd('/') + "/chat/completions")
        {
            Content = Providers.Json(w =>
            {
                w.WriteStartObject();
                w.WriteString("model", p.Model);
                w.WriteBoolean("stream", true);
                if (p.Temperature.HasValue) w.WriteNumber("temperature", p.Temperature.Value);
                if (p.TopP.HasValue) w.WriteNumber("top_p", p.TopP.Value);
                if (p.MaxTokens.HasValue) w.WriteNumber("max_tokens", p.MaxTokens.Value);
                w.WriteStartArray("messages");
                w.WriteStartObject(); w.WriteString("role", "system"); w.WriteString("content", system); w.WriteEndObject();
                foreach (var message in history) WriteMessage(w, message);
                w.WriteEndArray();
                if (tools.Count > 0)
                {
                    w.WriteStartArray("tools");
                    foreach (var tool in tools)
                    {
                        w.WriteStartObject();
                        w.WriteString("type", "function");
                        w.WriteStartObject("function");
                        w.WriteString("name", tool.Name);
                        w.WriteString("description", tool.Description);
                        w.WritePropertyName("parameters");
                        w.WriteRawValue(tool.ParametersJson);
                        w.WriteEndObject();
                        w.WriteEndObject();
                    }
                    w.WriteEndArray();
                    w.WriteString("tool_choice", "auto");
                }
                w.WriteEndObject();
            })
        };
    }

    static void WriteMessage(Utf8JsonWriter writer, ChatMessage message)
    {
        writer.WriteStartObject();
        writer.WriteString("role", message.Role);
        if (message.Role == "tool")
        {
            writer.WriteString("tool_call_id", message.ToolCallId ?? "");
            writer.WriteString("content", message.Content);
            writer.WriteEndObject();
            return;
        }
        if (message.ToolCalls is { Count: > 0 })
        {
            if (message.Content.Length > 0) writer.WriteString("content", message.Content);
            else writer.WriteNull("content");
            writer.WriteStartArray("tool_calls");
            foreach (var call in message.ToolCalls)
            {
                writer.WriteStartObject();
                writer.WriteString("id", call.Id);
                writer.WriteString("type", "function");
                writer.WriteStartObject("function");
                writer.WriteString("name", call.Name);
                writer.WriteString("arguments", call.ArgumentsJson);
                writer.WriteEndObject();
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
        }
        else writer.WriteString("content", message.Content);
        writer.WriteEndObject();
    }

    sealed class ToolCallBuilder(int index)
    {
        public int Index { get; } = index;
        public string Id { get; set; } = $"call_{index + 1}";
        public string Name { get; set; } = "";
        public StringBuilder Arguments { get; } = new();
        public bool ArgumentsSpecified { get; set; }

        public AgentToolCall ToCall()
        {
            if (string.IsNullOrWhiteSpace(Name)) throw new InvalidOperationException("Provider returned a tool call without a name.");
            if (Arguments.Length == 0 && ArgumentsSpecified)
                throw new InvalidOperationException($"Provider returned empty arguments for '{Name}'.");
            string json = Arguments.Length == 0 ? "{}" : Arguments.ToString();
            try { using var doc = JsonDocument.Parse(json); }
            catch (JsonException) { throw new InvalidOperationException($"Provider returned invalid JSON arguments for '{Name}'."); }
            return new AgentToolCall(Id, Name, json);
        }
    }
}

sealed class AnthropicProvider(ProviderConfig p) : IChatProvider
{
    public async IAsyncEnumerable<string> StreamAsync(
        IReadOnlyList<ChatMessage> history, string system, [EnumeratorCancellation] CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, p.BaseUrl.TrimEnd('/') + "/v1/messages")
        {
            Content = Providers.Json(w =>
            {
                w.WriteStartObject();
                w.WriteString("model", p.Model);
                if (p.MaxTokens.HasValue) w.WriteNumber("max_tokens", p.MaxTokens.Value);
                else w.WriteNumber("max_tokens", 4096);
                if (p.Temperature.HasValue) w.WriteNumber("temperature", p.Temperature.Value);
                if (p.TopP.HasValue) w.WriteNumber("top_p", p.TopP.Value);
                w.WriteBoolean("stream", true);
                w.WriteString("system", system);
                w.WriteStartArray("messages");
                foreach (var m in history)
                {
                    w.WriteStartObject(); w.WriteString("role", m.Role); w.WriteString("content", m.Content); w.WriteEndObject();
                }
                w.WriteEndArray();
                w.WriteEndObject();
            })
        };
        req.Headers.Add("x-api-key", ConfigStore.ResolveKey(p));
        req.Headers.Add("anthropic-version", "2023-06-01");

        await foreach (var data in Providers.PostSse(req, ct))
        {
            using var doc = JsonDocument.Parse(data);
            var root = doc.RootElement;
            if (!root.TryGetProperty("type", out var type)) continue;
            switch (type.GetString())
            {
                case "content_block_delta"
                    when root.TryGetProperty("delta", out var d)
                         && d.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String:
                    yield return t.GetString()!;
                    break;
                case "error":
                    throw new InvalidOperationException(root.GetRawText());
            }
        }
    }
}

sealed class GeminiProvider(ProviderConfig p) : IChatProvider
{
    internal static void ApplyAuthHeader(HttpRequestMessage req, string key)
    {
        if (string.IsNullOrWhiteSpace(key)) return;
        var trimmed = key.Trim();
        if (trimmed.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", trimmed[7..].Trim());
        else if (trimmed.StartsWith("ya29.", StringComparison.Ordinal))
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", trimmed);
        else
            req.Headers.Add("x-goog-api-key", trimmed);
    }

    public async IAsyncEnumerable<string> StreamAsync(
        IReadOnlyList<ChatMessage> history, string system, [EnumeratorCancellation] CancellationToken ct)
    {
        var url = $"{p.BaseUrl.TrimEnd('/')}/v1beta/models/{p.Model}:streamGenerateContent?alt=sse";
        using var req = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = Providers.Json(w =>
            {
                w.WriteStartObject();
                if (p.Temperature.HasValue || p.TopP.HasValue || p.MaxTokens.HasValue)
                {
                    w.WriteStartObject("generationConfig");
                    if (p.Temperature.HasValue) w.WriteNumber("temperature", p.Temperature.Value);
                    if (p.TopP.HasValue) w.WriteNumber("topP", p.TopP.Value);
                    if (p.MaxTokens.HasValue) w.WriteNumber("maxOutputTokens", p.MaxTokens.Value);
                    w.WriteEndObject();
                }
                w.WriteStartObject("systemInstruction");
                w.WriteStartArray("parts");
                w.WriteStartObject(); w.WriteString("text", system); w.WriteEndObject();
                w.WriteEndArray();
                w.WriteEndObject();
                w.WriteStartArray("contents");
                foreach (var m in history)
                {
                    w.WriteStartObject();
                    w.WriteString("role", m.Role == "assistant" ? "model" : "user");
                    w.WriteStartArray("parts");
                    w.WriteStartObject(); w.WriteString("text", m.Content); w.WriteEndObject();
                    w.WriteEndArray();
                    w.WriteEndObject();
                }
                w.WriteEndArray();
                w.WriteEndObject();
            })
        };
        ApplyAuthHeader(req, ConfigStore.ResolveKey(p));

        await foreach (var data in Providers.PostSse(req, ct))
        {
            using var doc = JsonDocument.Parse(data);
            if (!doc.RootElement.TryGetProperty("candidates", out var cands) || cands.GetArrayLength() == 0) continue;
            if (!cands[0].TryGetProperty("content", out var content)
                || !content.TryGetProperty("parts", out var parts)) continue;
            foreach (var part in parts.EnumerateArray())
                if (part.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String)
                    yield return t.GetString()!;
        }
    }
}
