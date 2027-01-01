using Xunit;
using Ctv;

namespace ctv.Tests;

public class NativeAgentRuntimeTests
{
    [Fact]
    public void Parser_PreservesSourceOrderAndArguments()
    {
        const string response = """
            <bash>printf 'first'</bash>
            <read_file path="README.md" />
            <todo_add>write tests</todo_add>
            <git_diff path="src/Program.cs" />
            <mcp_call tool="ping" server="demo"><arg key="count" value="2" /></mcp_call>
            """;

        var calls = AgentToolCallParser.Parse(response);

        Assert.Equal(
            new[] { "bash", "read_file", "todo_add", "git_diff", "mcp_call" },
            calls.Select(x => x.Name));
        Assert.Equal(new[] { "call_1", "call_2", "call_3", "call_4", "call_5" }, calls.Select(x => x.Id));
        Assert.Equal("printf 'first'", AgentToolArguments.String(AgentToolArguments.Parse(calls[0]), "command"));
        Assert.Equal("README.md", AgentToolArguments.String(AgentToolArguments.Parse(calls[1]), "path"));
        Assert.Equal("src/Program.cs", AgentToolArguments.String(AgentToolArguments.Parse(calls[3]), "path"));
        Assert.Equal("2", AgentToolArguments.String(AgentToolArguments.Parse(calls[4]), "count"));
    }

    [Fact]
    public void Parser_DoesNotExecuteExamplesInsideFencedCode()
    {
        const string response = """
            ```xml
            <bash>rm -rf /should-not-run</bash>
            ```
            <read_file path="actual.txt" />
            """;

        var call = Assert.Single(AgentToolCallParser.Parse(response));
        Assert.Equal("read_file", call.Name);
    }

    [Fact]
    public void Parser_LongFenceDoesNotCloseOnShorterNestedFence()
    {
        const string response = """
            ````xml
            ```
            <bash>rm -rf /should-not-run</bash>
            ```
            ````
            <read_file path="actual.txt" />
            """;

        var call = Assert.Single(AgentToolCallParser.Parse(response));
        Assert.Equal("read_file", call.Name);
    }

    [Fact]
    public void Parser_PreservesMarkupAndQuotesInFileContent()
    {
        const string response = """
            <write_file path="sample.txt">if (a < b) { Console.WriteLine("hello"); }</write_file>
            """;

        var call = Assert.Single(AgentToolCallParser.Parse(response));
        var arguments = AgentToolArguments.Parse(call);
        Assert.Equal("sample.txt", AgentToolArguments.String(arguments, "path"));
        Assert.Equal("if (a < b) { Console.WriteLine(\"hello\"); }", AgentToolArguments.String(arguments, "content"));
    }

    [Fact]
    public async Task Runtime_ExecutesInOrderAndHonorsPerResponseBudget()
    {
        var calls = AgentToolCallParser.Parse(
            "<todo_add>first</todo_add><todo_add>second</todo_add><todo_list />");
        var executed = new List<string>();
        AgentToolExecutor executor = (call, _, _) =>
        {
            executed.Add(call.Id);
            return Task.FromResult(new AgentToolResult(call.Id, call.Name, "ok", false));
        };

        var batch = await NativeAgentRuntime.ExecuteCallsAsync(
            calls, new AppConfig(), maxToolCalls: 2, CancellationToken.None, executor);

        Assert.Equal(new[] { "call_1", "call_2" }, executed);
        Assert.Equal(3, batch.Results.Count);
        Assert.Equal(new[] { "call_1", "call_2", "call_3" }, batch.Results.Select(x => x.CallId));
        Assert.False(batch.Results[0].IsError);
        Assert.False(batch.Results[1].IsError);
        Assert.True(batch.Results[2].IsError);
        Assert.True(batch.Truncated);
        Assert.Equal(1, batch.SkippedCount);
        Assert.Contains("were not executed", NativeAgentRuntime.FormatResults(batch));
    }

    [Fact]
    public async Task Runtime_ReturnsCorrelatedErrorsAndContinuesWithLaterCalls()
    {
        var calls = new[]
        {
            new AgentToolCall("bad", "not_a_tool", "{}"),
            new AgentToolCall("good", "todo_add", "{\"text\":\"still ran\"}"),
        };
        var executed = new List<string>();
        AgentToolExecutor executor = (call, _, _) =>
        {
            executed.Add(call.Id);
            return Task.FromResult(new AgentToolResult(call.Id, call.Name, call.Id == "bad" ? "bad" : "ok", call.Id == "bad"));
        };

        var batch = await NativeAgentRuntime.ExecuteCallsAsync(
            calls, new AppConfig(), maxToolCalls: 10, CancellationToken.None, executor);

        Assert.Equal(new[] { "bad", "good" }, executed);
        Assert.Equal(new[] { "bad", "good" }, batch.Results.Select(x => x.CallId));
        Assert.True(batch.Results[0].IsError);
        Assert.False(batch.Results[1].IsError);
    }

    [Fact]
    public async Task Runtime_CancellationReturnsCorrelatedSkippedResults()
    {
        var executed = new List<string>();
        AgentToolExecutor executor = (call, _, _) =>
        {
            executed.Add(call.Id);
            return Task.FromResult(new AgentToolResult(call.Id, call.Name, "ok", false));
        };
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var batch = await NativeAgentRuntime.ExecuteAsync(
            "<todo_add>must not run</todo_add>",
            new AppConfig(),
            maxToolCalls: 10,
            cts.Token,
            executor);

        Assert.Empty(executed);
        Assert.True(batch.Cancelled);
        Assert.Equal(1, batch.SkippedCount);
        Assert.True(Assert.Single(batch.Results).IsError);
    }

    [Fact]
    public async Task Runtime_CancellationDuringCallDoesNotExecuteLaterCalls()
    {
        var calls = AgentToolCallParser.Parse("<todo_add>one</todo_add><todo_add>two</todo_add>");
        var executed = new List<string>();
        using var cts = new CancellationTokenSource();
        AgentToolExecutor executor = (call, _, _) =>
        {
            executed.Add(call.Id);
            cts.Cancel();
            throw new OperationCanceledException();
        };

        var batch = await NativeAgentRuntime.ExecuteCallsAsync(
            calls, new AppConfig(), 10, cts.Token, executor);

        Assert.Equal(new[] { "call_1" }, executed);
        Assert.True(batch.Cancelled);
        Assert.Equal(1, batch.SkippedCount);
        Assert.Equal(2, batch.Results.Count);
        Assert.All(batch.Results, x => Assert.True(x.IsError));
    }

    [Theory]
    [InlineData("git_diff", "{\"path\":{}}")]
    [InlineData("git_log", "{\"count\":{}}")]
    [InlineData("git_commit", "{\"message\":{}}")]
    public async Task Runtime_GitRejectsMalformedScalarArguments(string tool, string json)
    {
        var call = new AgentToolCall("bad-git", tool, json);
        var batch = await NativeAgentRuntime.ExecuteCallsAsync(
            new[] { call }, new AppConfig { AutoApprove = true }, 1, CancellationToken.None);

        Assert.True(Assert.Single(batch.Results).IsError);
    }

    [Fact]
    public async Task Runtime_InvalidArgumentsFailBeforeWriting()
    {
        string path = Path.Combine(Directory.GetCurrentDirectory(), $"ctv-invalid-{Guid.NewGuid():N}.txt");
        var call = new AgentToolCall("bad-write", "write_file", $"{{\"path\":\"{path}\"}}");

        var result = await WorkspaceTools.WriteFileAsync(call, new AppConfig { AutoApprove = true }, CancellationToken.None);

        Assert.True(result.IsError);
        Assert.False(File.Exists(path));
        Assert.Throws<InvalidOperationException>(() => AgentToolArguments.Parse(
            new AgentToolCall("bad-json", "read_file", "not-json")));
    }
}
