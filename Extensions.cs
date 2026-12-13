
using System.Text.Json;

namespace Ctv;

/// <summary>
/// Extension system for ctv.
/// Extensions are JSON manifests in ~/.config/ctv/extensions/*.json
/// that define custom slash commands wrapping shell commands.
/// </summary>
public static class Extensions
{
    public static string Dir
    {
        get
        {
            var xdg = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
            var root = !string.IsNullOrEmpty(xdg)
                ? xdg
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config");
            return Path.Combine(root, "ctv", "extensions");
        }
    }

    public static List<ExtensionManifest> LoadAll()
    {
        var list = new List<ExtensionManifest>();
        if (!Directory.Exists(Dir)) return list;

        foreach (var file in Directory.GetFiles(Dir, "*.json"))
        {
            try
            {
                var json = File.ReadAllText(file);
                var manifest = JsonSerializer.Deserialize(json, ConfigJson.Default.ExtensionManifest);
                if (manifest is not null && (manifest.Commands.Count > 0 || !string.IsNullOrEmpty(manifest.Name)))
                {
                    list.Add(manifest);
                    continue;
                }

                // Also support standalone ExtensionCommand files (saved by MarketplaceManager)
                var singleCmd = JsonSerializer.Deserialize(json, ConfigJson.Default.ExtensionCommand);
                if (singleCmd is not null && !string.IsNullOrEmpty(singleCmd.Name))
                {
                    list.Add(new ExtensionManifest
                    {
                        Name = singleCmd.Name,
                        Description = singleCmd.Description,
                        Commands = new List<ExtensionCommand> { singleCmd }
                    });
                }
            }
            catch { /* skip bad extensions */ }
        }
        return list;
    }

    public static List<ExtensionCommand> GetAllCommands() =>
        LoadAll().SelectMany(m => m.Commands).ToList();
}
