using Xunit;
using Ctv;

namespace ctv.Tests;

public class UiRenderTests
{
    [Fact]
    public void Themes_IncludesModernPalettes()
    {
        var names = Ui.Themes.Select(t => t.Name).ToList();
        Assert.Contains("tokyo", names);
        Assert.Contains("dracula", names);
        Assert.Contains("nord", names);
        Assert.Contains("aurora", names);
    }

    [Fact]
    public void GetGitBranch_FindsBranchFromNestedSubdirectory()
    {
        var tmp = Path.Combine(Path.GetTempPath(), $"ctv-git-{Guid.NewGuid():N}");
        try
        {
            var gitDir = Path.Combine(tmp, ".git");
            var nested = Path.Combine(tmp, "src", "components");
            Directory.CreateDirectory(gitDir);
            Directory.CreateDirectory(nested);
            File.WriteAllText(Path.Combine(gitDir, "HEAD"), "ref: refs/heads/feature/better-ui\n");

            Assert.Equal("feature/better-ui", VibeScreen.GetGitBranch(nested));
        }
        finally
        {
            if (Directory.Exists(tmp))
                Directory.Delete(tmp, recursive: true);
        }
    }

    [Fact]
    public void HighlightCodeLine_PreservesVisibleTextWidth()
    {
        const string code = "public static int Calculate(string name) // count = 42";
        var highlighted = VibeScreen.HighlightCodeLine(code, "\x1b[36m");

        Assert.Equal(code, AnsiText.Strip(highlighted));
        Assert.Equal(AnsiText.Width(code), AnsiText.VisibleWidth(highlighted));
    }

    [Fact]
    public void Inline_FormatsBoldItalicStrikeCodeAndLinks()
    {
        var formatted = VibeScreen.Inline("Use **bold**, *italic*, ~~old~~, `ctv`, and [docs](https://example.com).");
        var stripped = AnsiText.Strip(formatted);

        Assert.Equal("Use bold, italic, old, ctv, and docs (https://example.com).", stripped);
        Assert.Contains("\x1b[1m", formatted); // bold
        Assert.Contains("\x1b[3m", formatted); // italic
        Assert.Contains("\x1b[9m", formatted); // strikethrough
    }

    [Fact]
    public void RenderMarkdownTable_ProducesBoxDrawnTableWithinWidth()
    {
        var raw = new List<string>
        {
            "| Command | Purpose |",
            "|---|---|",
            "| /model | Browse all accounts' models |",
            "| /accounts | Switch or add accounts |",
        };
        var outLines = new List<string>();

        VibeScreen.RenderMarkdownTable(outLines, raw, cw: 70, accent: "\x1b[32m", accent2: "\x1b[36m");

        Assert.Equal(6, outLines.Count); // top + header + sep + 2 rows + bottom
        Assert.StartsWith("  ╭", AnsiText.Strip(outLines[0]));
        Assert.StartsWith("  ├", AnsiText.Strip(outLines[2]));
        Assert.StartsWith("  ╰", AnsiText.Strip(outLines[^1]));
        Assert.All(outLines, l => Assert.True(AnsiText.VisibleWidth(l) <= 70));
    }
}
