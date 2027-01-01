namespace Ctv;

/// <summary>An installed Agent Skill (SKILL.md) stored in ~/.config/ctv/skills/.</summary>
public sealed record InstalledSkill(string Name, string FilePath, string Content);

/// <summary>
/// Manages installed Agent Skills (<c>SKILL.md</c> files installed from marketplaces or placed
/// in <c>~/.config/ctv/skills/*.md</c>). Installed skills are appended to the system prompt.
/// </summary>
public static class Skills
{
    public static string Dir => Path.Combine(ConfigStore.Dir, "skills");

    public static List<InstalledSkill> LoadAll(string? workspaceDir = null)
    {
        var list = new List<InstalledSkill>();
        var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // 1. Antigravity workspace skills (.agents/skills/<name>/SKILL.md or .agent/skills/<name>/SKILL.md)
        var startDir = string.IsNullOrWhiteSpace(workspaceDir) ? Directory.GetCurrentDirectory() : workspaceDir;
        foreach (var dir in EnumerateWorkspaceAncestors(startDir))
        {
            foreach (var agentFolder in new[] { ".agents", ".agent", "_agents", "_agent" })
            {
                var skillsRoot = Path.Combine(dir, agentFolder, "skills");
                if (!Directory.Exists(skillsRoot)) continue;

                foreach (var subDir in Directory.GetDirectories(skillsRoot).OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
                {
                    var skillFile = Path.Combine(subDir, "SKILL.md");
                    if (!File.Exists(skillFile)) continue;
                    try
                    {
                        var name = Path.GetFileName(subDir);
                        var content = File.ReadAllText(skillFile).Trim();
                        if (!string.IsNullOrEmpty(name) && !string.IsNullOrEmpty(content) && seenNames.Add(name))
                            list.Add(new InstalledSkill(name, skillFile, content));
                    }
                    catch { /* skip unreadable skill files */ }
                }
            }
        }

        // 2. Global ctv skills (~/.config/ctv/skills/*.md)
        if (Directory.Exists(Dir))
        {
            foreach (var file in Directory.GetFiles(Dir, "*.md").OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
            {
                try
                {
                    var name = Path.GetFileNameWithoutExtension(file);
                    var content = File.ReadAllText(file).Trim();
                    if (!string.IsNullOrEmpty(name) && !string.IsNullOrEmpty(content) && seenNames.Add(name))
                        list.Add(new InstalledSkill(name, file, content));
                }
                catch { /* skip unreadable skill files */ }
            }
        }

        return list;
    }

    internal static List<string> EnumerateWorkspaceAncestors(string startDir)
    {
        var result = new List<string>();
        if (string.IsNullOrWhiteSpace(startDir) || !Directory.Exists(startDir))
            return result;

        var fullStart = Path.GetFullPath(startDir);

        // Find git root if inside a repository; otherwise confine discovery to startDir only.
        string? repoRoot = null;
        var probe = new DirectoryInfo(fullStart);
        while (probe is not null)
        {
            if (Directory.Exists(Path.Combine(probe.FullName, ".git")) || File.Exists(Path.Combine(probe.FullName, ".git")))
            {
                repoRoot = probe.FullName;
                break;
            }
            probe = probe.Parent;
        }

        if (repoRoot is null)
        {
            result.Add(fullStart);
            return result;
        }

        var cur = new DirectoryInfo(fullStart);
        while (cur is not null)
        {
            result.Add(cur.FullName);
            if (string.Equals(cur.FullName, repoRoot, StringComparison.OrdinalIgnoreCase))
                break;
            cur = cur.Parent;
        }
        return result;
    }

    public static bool Install(string name, string sourceFile)
    {
        if (string.IsNullOrWhiteSpace(name) || !File.Exists(sourceFile)) return false;
        try
        {
            Directory.CreateDirectory(Dir);
            var safeName = SessionName.Validate(name.Trim());
            var dest = Path.Combine(Dir, safeName + ".md");
            File.Copy(sourceFile, dest, overwrite: true);
            Platform.SetOwnerReadWrite(dest);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static bool Remove(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        try
        {
            var path = Path.Combine(Dir, SessionName.Validate(name.Trim()) + ".md");
            if (!File.Exists(path)) return false;
            File.Delete(path);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static void Clear()
    {
        if (!Directory.Exists(Dir)) return;
        foreach (var file in Directory.GetFiles(Dir, "*.md"))
        {
            try { File.Delete(file); } catch { }
        }
    }
}
