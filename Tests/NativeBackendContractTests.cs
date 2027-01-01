using System.Text.Json;
using Xunit;
using Ctv;

namespace ctv.Tests;

public class NativeBackendContractTests
{
    [Fact]
    public void Catalog_HasUniqueToolsAndValidJsonSchemas()
    {
        var tools = AgentToolCatalog.Create();
        Assert.Equal(tools.Count, tools.Select(x => x.Name).Distinct(StringComparer.Ordinal).Count());
        Assert.Contains(tools, x => x.Name == "read_file");
        Assert.Contains(tools, x => x.Name == "list_dir");
        Assert.Contains(tools, x => x.Name == "mcp_call");
        foreach (var tool in tools)
        {
            using var document = JsonDocument.Parse(tool.ParametersJson);
            Assert.Equal(JsonValueKind.Object, document.RootElement.ValueKind);
            Assert.Equal(JsonValueKind.Object, document.RootElement.GetProperty("properties").ValueKind);
        }
    }

    [Fact]
    public void Compressor_EnforcesBudgetWithoutMutatingPersistentHistory()
    {
        var history = new List<ChatMessage>
        {
            new("user", "first question"),
            new("assistant", new string('a', 400)),
            new("user", new string('b', 400)),
            new("assistant", new string('c', 400)),
            new("user", "recent 1"),
            new("assistant", "recent 2"),
            new("user", "recent 3"),
        };
        string[] original = history.Select(x => x.Content).ToArray();

        var compressed = ChatCompressor.Compress(history, maxTokens: 80);

        Assert.Equal(7, history.Count);
        Assert.Equal(original, history.Select(x => x.Content));
        Assert.True(Tokenizer.EstimateHistory(compressed) <= 80);
    }

    [Fact]
    public void Compressor_StructuredChainsBecomeTextOnlyAndCountArguments()
    {
        var call = new AgentToolCall("call-large", "write_file", $"{{\"path\":\"a.txt\",\"content\":\"{new string('x', 800)}\"}}");
        var history = new List<ChatMessage>
        {
            new("user", "start"),
            NativeAgentRuntime.ToAssistantMessage("", new[] { call }),
            NativeAgentRuntime.ToToolMessage(new AgentToolResult("call-large", "write_file", "written", false)),
            new("user", new string('y', 400)),
            new("assistant", "recent"),
        };
        var plain = history.Select(x => new ChatMessage(x.Role, x.Content)).ToList();
        Assert.True(Tokenizer.EstimateHistory(history) > Tokenizer.EstimateHistory(plain));

        var compressed = ChatCompressor.Compress(history, maxTokens: 60);

        Assert.True(Tokenizer.EstimateHistory(compressed) <= 60);
        Assert.All(compressed, x =>
        {
            Assert.Null(x.ToolCalls);
            Assert.NotEqual("tool", x.Role);
        });
    }

    [Fact]
    public void XmlProjection_OmitsOptionalPathsAndProtectsGitPathspecs()
    {
        var list = new AgentToolCall("list", "list_dir", "{}");
        Assert.Equal("<list_dir />", AgentToolCallParser.ToXml(list));

        var add = new AgentToolCall(
            "add",
            "git_add",
            AgentToolArguments.ToJson(new Dictionary<string, string>
            {
                ["paths"] = "--force",
            }));
        // Use the native array form as well as the string form accepted by the compatibility parser.
        add = add with { ArgumentsJson = "{\"paths\":[\"--force\",\"a b\"]}" };
        var xml = AgentToolCallParser.ToXml(add);
        var parsed = Assert.Single(AgentToolCallParser.Parse(xml));
        string args = AgentToolArguments.String(AgentToolArguments.Parse(parsed), "args") ?? "";
        Assert.StartsWith("-- ", args);
        Assert.Contains("a b", args);
    }

    [Fact]
    public void StructuredHistory_RoundTripsToolCallsAndResults()
    {
        var call = new AgentToolCall("call-42", "read_file", "{\"path\":\"README.md\"}");
        var history = new List<ChatMessage>
        {
            NativeAgentRuntime.ToAssistantMessage("", new[] { call }),
            NativeAgentRuntime.ToToolMessage(new AgentToolResult("call-42", "read_file", "contents", true)),
        };

        string json = JsonSerializer.Serialize(history, ConfigJson.Default.ListChatMessage);
        var loaded = JsonSerializer.Deserialize<List<ChatMessage>>(json, ConfigJson.Default.ListChatMessage);

        Assert.NotNull(loaded);
        var assistant = Assert.Single(loaded!.Take(1));
        var toolCall = Assert.Single(assistant.ToolCalls!);
        Assert.Equal("call-42", toolCall.Id);
        Assert.Equal("README.md", AgentToolArguments.String(AgentToolArguments.Parse(toolCall), "path"));
        Assert.Equal("call-42", loaded[1].ToolCallId);
        Assert.True(loaded[1].ToolError);
    }

    [Fact]
    public void XmlProjection_RoundTripsStructuredArgumentsAndSpecialCharacters()
    {
        var call = new AgentToolCall(
            "call-xml",
            "write_file",
            AgentToolArguments.ToJson(new Dictionary<string, string>
            {
                ["path"] = "folder/a.txt",
                ["content"] = "hello <world> & \"quoted\"",
            }));

        var parsed = Assert.Single(AgentToolCallParser.Parse(AgentToolCallParser.ToXml(call)));
        var arguments = AgentToolArguments.Parse(parsed);
        Assert.Equal("folder/a.txt", AgentToolArguments.String(arguments, "path"));
        Assert.Equal("hello <world> & \"quoted\"", AgentToolArguments.String(arguments, "content"));
    }

    [Fact]
    public void LegacyProjection_PreservesNativeCallsAndToolResultsAsContext()
    {
        var call = new AgentToolCall("call-1", "read_file", "{\"path\":\"README.md\"}");
        var history = new List<ChatMessage>
        {
            NativeAgentRuntime.ToAssistantMessage("", new[] { call }),
            NativeAgentRuntime.ToToolMessage(new AgentToolResult("call-1", "read_file", "contents", false)),
        };

        var flattened = NativeAgentRuntime.ForLegacyProvider(history);
        Assert.Contains("<read_file path=\"README.md\" />", flattened[0].Content);
        Assert.Equal("user", flattened[1].Role);
        Assert.Contains("contents", flattened[1].Content);
    }

    [Fact]
    public async Task NativeRuntime_ListDirectoryIsAvailableThroughTheOrderedPipeline()
    {
        var batch = await NativeAgentRuntime.ExecuteAsync(
            "<list_dir path=\".\" />",
            new AppConfig { AutoApprove = true },
            maxToolCalls: 1,
            CancellationToken.None);

        var result = Assert.Single(batch.Results);
        Assert.False(result.IsError);
        Assert.Contains("[Tool Result: list_dir]", result.Content);
    }
}
