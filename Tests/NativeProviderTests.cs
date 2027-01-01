using System.Net;
using System.Net.Sockets;
using System.Text;
using Xunit;
using Ctv;

namespace ctv.Tests;

public class NativeProviderTests
{
    [Fact]
    public async Task StructuredStream_AssemblesMultilineSseAndCorrelatesToolCalls()
    {
        int port = FreePort();
        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        string? requestBody = null;
        var server = Task.Run(async () =>
        {
            var context = await listener.GetContextAsync();
            using (var reader = new StreamReader(context.Request.InputStream, Encoding.UTF8))
                requestBody = await reader.ReadToEndAsync();
            const string sse = """
                data: {"choices":[
                data: {"delta":{"content":"Working"}}
                data: ]}

                data: {"choices":[{"delta":{"tool_calls":[{"index":0,"id":"tool-1","function":{"name":"read_file","arguments":"{\"path\":\"README.md\"}"}}]}}]}

                data: [DONE]

                """;
            var bytes = Encoding.UTF8.GetBytes(sse);
            context.Response.ContentType = "text/event-stream";
            context.Response.ContentLength64 = bytes.Length;
            await context.Response.OutputStream.WriteAsync(bytes);
            context.Response.Close();
        });

        try
        {
            var provider = Assert.IsAssignableFrom<IChatProviderWithTools>(Providers.Create(new ProviderConfig
            {
                Kind = "openai",
                BaseUrl = $"http://127.0.0.1:{port}",
                Model = "test-model",
            }));
            var events = new List<AgentStreamEvent>();
            await foreach (var item in provider.StreamWithToolsAsync(
                new List<ChatMessage>
                {
                    new("user", "inspect the workspace"),
                    NativeAgentRuntime.ToAssistantMessage("", new[]
                    {
                        new AgentToolCall("prior-call", "read_file", "{\"path\":\"old.txt\"}"),
                    }),
                    NativeAgentRuntime.ToToolMessage(new AgentToolResult("prior-call", "read_file", "old contents", false)),
                    new("user", "continue"),
                },
                "system",
                AgentToolCatalog.Create(),
                timeout.Token))
                events.Add(item);

            Assert.Contains(events, x => x.TextDelta == "Working");
            var call = Assert.Single(events.SelectMany(x => x.ToolCalls ?? Array.Empty<AgentToolCall>()));
            Assert.Equal("tool-1", call.Id);
            Assert.Equal("read_file", call.Name);
            Assert.Equal("README.md", AgentToolArguments.String(AgentToolArguments.Parse(call), "path"));
            await server.WaitAsync(TimeSpan.FromSeconds(5), timeout.Token);
            Assert.NotNull(requestBody);
            Assert.Contains("\"tools\"", requestBody);
            Assert.Contains("read_file", requestBody);
            Assert.Contains("tool_choice", requestBody);
            Assert.Contains("\"tool_calls\"", requestBody);
            Assert.Contains("\"tool_call_id\":\"prior-call\"", requestBody);
            Assert.Contains("old contents", requestBody);
        }
        finally
        {
            listener.Stop();
            await server.WaitAsync(TimeSpan.FromSeconds(5), timeout.Token);
        }
    }

    [Fact]
    public async Task StructuredStream_DoesNotEmitBufferedCallsAfterProviderError()
    {
        int port = FreePort();
        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var server = Task.Run(async () =>
        {
            var context = await listener.GetContextAsync();
            var sse = """
                data: {"choices":[{"delta":{"tool_calls":[{"index":0,"id":"tool-1","function":{"name":"bash","arguments":"{\"command\":\"echo should-not-run\"}"}}]}}]}

                data: {"error":{"message":"boom"}}

                """;
            var bytes = Encoding.UTF8.GetBytes(sse);
            context.Response.ContentType = "text/event-stream";
            context.Response.ContentLength64 = bytes.Length;
            await context.Response.OutputStream.WriteAsync(bytes);
            context.Response.Close();
        });

        try
        {
            var provider = Assert.IsAssignableFrom<IChatProviderWithTools>(Providers.Create(new ProviderConfig
            {
                Kind = "openai",
                BaseUrl = $"http://127.0.0.1:{port}",
                Model = "test-model",
            }));
            var events = new List<AgentStreamEvent>();
            await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            {
                await foreach (var item in provider.StreamWithToolsAsync(
                    new List<ChatMessage> { new("user", "run") },
                    "system",
                    AgentToolCatalog.Create(),
                    timeout.Token))
                    events.Add(item);
            });
            Assert.DoesNotContain(events, x => x.ToolCalls is { Count: > 0 });
        }
        finally
        {
            listener.Stop();
            await server.WaitAsync(TimeSpan.FromSeconds(5), timeout.Token);
        }
    }

    [Fact]
    public async Task StructuredStream_PrematureEofDoesNotEmitToolCalls()
    {
        int port = FreePort();
        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var server = Task.Run(async () =>
        {
            var context = await listener.GetContextAsync();
            const string sse = """
                data: {"choices":[{"delta":{"tool_calls":[{"index":0,"id":"tool-1","function":{"name":"bash","arguments":"{\"command\":\"echo truncated\"}"}}]}}]}

                """;
            var bytes = Encoding.UTF8.GetBytes(sse);
            context.Response.ContentType = "text/event-stream";
            context.Response.ContentLength64 = bytes.Length;
            await context.Response.OutputStream.WriteAsync(bytes);
            context.Response.Close();
        });

        try
        {
            var provider = Assert.IsAssignableFrom<IChatProviderWithTools>(Providers.Create(new ProviderConfig
            {
                Kind = "openai",
                BaseUrl = $"http://127.0.0.1:{port}",
                Model = "test-model",
            }));
            var events = new List<AgentStreamEvent>();
            await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            {
                await foreach (var item in provider.StreamWithToolsAsync(
                    new List<ChatMessage> { new("user", "run") },
                    "system",
                    AgentToolCatalog.Create(),
                    timeout.Token))
                    events.Add(item);
            });
            Assert.DoesNotContain(events, x => x.ToolCalls is { Count: > 0 });
        }
        finally
        {
            listener.Stop();
            await server.WaitAsync(TimeSpan.FromSeconds(5), timeout.Token);
        }
    }

    static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }
}
