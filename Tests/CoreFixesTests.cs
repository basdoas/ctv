using Xunit;
using Ctv;

namespace ctv.Tests;

public class CoreFixesTests
{
    [Fact]
    public void ChatCompressor_UsesUserRoleForSummary_AndKeepsFirstMessage()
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

        var compressed = ChatCompressor.Compress(history, maxTokens: 100);

        Assert.Equal("first question", compressed[0].Content);
        Assert.DoesNotContain(compressed, m => m.Role == "system");
        Assert.Contains(compressed, m => m.Role == "user" && m.Content.Contains("[Previous conversation summary]"));
        Assert.Equal("recent 3", compressed[^1].Content);
    }

    [Fact]
    public void McpTools_HasMcpCalls_DetectsCallTags()
    {
        Assert.True(McpTools.HasMcpCalls("<mcp_call server=\"srv\" tool=\"ping\"><arg key=\"x\" value=\"1\"/></mcp_call>"));
        Assert.False(McpTools.HasMcpCalls("normal text without mcp calls"));
    }

    [Fact]
    public async Task AgentTools_ReadMissingFile_ReportsToolResultError()
    {
        var cfg = new AppConfig { AutoApprove = true };
        var result = await AgentTools.ExecuteToolCallsAsync(
            "<read_file path=\"./definitely_does_not_exist_12345.txt\" />",
            cfg,
            CancellationToken.None);

        Assert.NotNull(result);
        Assert.Contains("read_file", result);
        Assert.Contains("File not found", result);
    }
}
