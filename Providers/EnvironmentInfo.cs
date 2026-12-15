
using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using Ctv;

namespace Ctv.Providers
{
    /// <summary>
    /// Helper that gathers simple runtime context for agents / users.
    /// </summary>
    public static class EnvironmentInfo
    {
        /// <summary>
        /// Returns an object that can be JSON‑serialized.
        /// </summary>
        public static object GetContext()
        {
            // 1️⃣ Current working directory (the folder from which CTV was launched)
            string cwd = Directory.GetCurrentDirectory();

            // 2️⃣ Application name (the folder that contains the executable)
            string appName = Path.GetFileName(AppContext.BaseDirectory);

            // 3️⃣ Logged‑in accounts (the dictionary that Program maintains)
            //    Assuming the main class exposes a public static or instance field called Accounts.
            var accounts = Program.Accounts?.Keys.ToArray() ?? Array.Empty<string>();

            // 4️⃣ Active MCP tool servers (again, assume a collection called McpServers)
            var mcpServers = Program.McpServers?.Keys.ToArray() ?? Array.Empty<string>();

            // 5️⃣ Relevant environment variables (you can pick any you like)
            var env = new Dictionary<string, string>
            {
                ["HOME"] = Environment.GetEnvironmentVariable("HOME") ?? "",
                ["USER"] = Environment.GetEnvironmentVariable("USER") ?? "",
                ["CTV_APP_NAME"] = appName,
                ["CTV_VERSION"] = typeof(Program).Assembly.GetName().Version?.ToString() ?? "unknown"
            };

            // Build the result object – keep the property names short and self‑explanatory.
            return new
            {
                cwd,
                appName,
                accounts,
                mcpServers,
                env
            };
        }
    }
}
