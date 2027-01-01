using System.Text.Json;
using Xunit;
using Ctv;

namespace ctv.Tests;

public class EnvironmentInfoTests
{
    [Fact]
    public void GetContext_UsesConfigurationAndDoesNotExposeCredentials()
    {
        var cfg = new AppConfig
        {
            Providers = new List<ProviderConfig>
            {
                new() { Id = "personal", ApiKey = "secret-personal" },
                new() { Id = "work", ApiKey = "secret-work" },
            },
            Mcp = new McpConfig
            {
                Servers = new List<McpServerConfig>
                {
                    new() { Name = "enabled-server" },
                    new() { Name = "disabled-server", Enabled = false },
                },
            },
        };

        var json = JsonSerializer.Serialize(EnvironmentInfo.GetContext(cfg));
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        Assert.Equal(
            new[] { "personal", "work" },
            root.GetProperty("accounts").EnumerateArray().Select(e => e.GetString()).ToArray());
        Assert.Equal(
            new[] { "enabled-server" },
            root.GetProperty("mcpServers").EnumerateArray().Select(e => e.GetString()).ToArray());
        Assert.DoesNotContain("secret-personal", json);
        Assert.DoesNotContain("secret-work", json);
    }
}
