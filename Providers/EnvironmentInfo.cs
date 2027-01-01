using System;
using System.IO;
using System.Linq;

namespace Ctv;

/// <summary>
/// Gathers non-sensitive runtime context for agents and extensions.
/// </summary>
public static class EnvironmentInfo
{
    /// <summary>Builds context from the current CTV configuration.</summary>
    public static object GetContext() => GetContext(ConfigStore.Load());

    /// <summary>Builds context from a specific configuration.</summary>
    public static object GetContext(AppConfig cfg)
    {
        ArgumentNullException.ThrowIfNull(cfg);

        string baseDir = AppContext.BaseDirectory.TrimEnd(
            Path.DirectorySeparatorChar,
            Path.AltDirectorySeparatorChar);
        string appName = Path.GetFileName(baseDir);
        var assembly = typeof(EnvironmentInfo).Assembly;
        if (string.IsNullOrEmpty(appName))
            appName = assembly.GetName().Name ?? "ctv";

        // Provider IDs and MCP server names are enough for routing/context;
        // never include API keys, tokens, or profile paths in this payload.
        var accounts = cfg.Providers.Select(p => p.Id).ToArray();
        var mcpServers = McpManager.Servers(cfg).Select(s => s.Name).ToArray();
        var env = new System.Collections.Generic.Dictionary<string, string>
        {
            ["HOME"] = Environment.GetEnvironmentVariable("HOME") ?? "",
            ["USER"] = Environment.GetEnvironmentVariable("USER") ?? "",
            ["CTV_APP_NAME"] = appName,
            ["CTV_VERSION"] = assembly.GetName().Version?.ToString() ?? "unknown"
        };

        return new
        {
            cwd = Directory.GetCurrentDirectory(),
            appName,
            accounts,
            mcpServers,
            env
        };
    }
}
