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

    public static List<InstalledSkill> LoadAll()
    {
        var list = new List<InstalledSkill>();
        if (!Directory.Exists(Dir)) return list;

        foreach (var file in Directory.GetFiles(Dir, "*.md").OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                var name = Path.GetFileNameWithoutExtension(file);
                var content = File.ReadAllText(file).Trim();
                if (!string.IsNullOrEmpty(name) && !string.IsNullOrEmpty(content))
                    list.Add(new InstalledSkill(name, file, content));
            }
            catch { /* skip unreadable skill files */ }
        }
        return list;
    }

    public static bool Install(string name, string sourceFile)
    {
        if (string.IsNullOrWhiteSpace(name) || !File.Exists(sourceFile)) return false;
        try
        {
            Directory.CreateDirectory(Dir);
            var safeName = string.Concat(name.Trim().Select(ch =>
                Path.GetInvalidFileNameChars().Contains(ch) ? '_' : ch));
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
        var path = Path.Combine(Dir, name.Trim() + ".md");
        if (!File.Exists(path)) return false;
        File.Delete(path);
        return true;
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
