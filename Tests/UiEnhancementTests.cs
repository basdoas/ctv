using Xunit;
using Ctv;

namespace ctv.Tests;

public class UiEnhancementTests
{
    [Fact]
    public void ComposerDraft_RestoresTextAndCursorOnlyOnce()
    {
        var draft = new ComposerDraftState();
        var buffer = new TextBuffer();
        buffer.Set("hello world");
        buffer.SetCursor(5);

        draft.Save(buffer);
        buffer.Clear();

        Assert.True(draft.TryRestore(buffer));
        Assert.Equal("hello world", buffer.Text);
        Assert.Equal(5, buffer.Cursor);

        buffer.Clear();
        Assert.False(draft.TryRestore(buffer));
        Assert.Equal("", buffer.Text);
    }

    [Fact]
    public void TextBuffer_BackspaceAndDeleteKeepGraphemesIntact()
    {
        var buffer = new TextBuffer();
        buffer.Insert("e\u0301x");
        buffer.SetCursor(0);

        buffer.Delete();
        Assert.Equal("x", buffer.Text);

        buffer.Insert("e\u0301");
        buffer.Backspace();
        Assert.Equal("x", buffer.Text);
    }

    [Fact]
    public void TextBuffer_ArrowMovementDoesNotSplitEmoji()
    {
        var buffer = new TextBuffer();
        buffer.Insert("a😀b");
        buffer.SetCursor(3);

        buffer.HandleKey(new ConsoleKeyInfo('\0', ConsoleKey.LeftArrow, false, false, false));
        Assert.Equal(1, buffer.Cursor);

        buffer.HandleKey(new ConsoleKeyInfo('\0', ConsoleKey.RightArrow, false, false, false));
        Assert.Equal(3, buffer.Cursor);
    }

    [Fact]
    public void TextBuffer_SetCursorRoundsDownToGraphemeStart()
    {
        var buffer = new TextBuffer();
        buffer.Insert("e\u0301x");

        buffer.SetCursor(1);

        Assert.Equal(0, buffer.Cursor);
    }

    [Fact]
    public void TextBuffer_SanitizesTerminalControlSequences()
    {
        var buffer = new TextBuffer();
        buffer.Insert("safe\x1b[31mred\x1b[0m\x07");

        Assert.Equal("safered", buffer.Text);
        Assert.DoesNotContain('\x1b', buffer.Text);
        Assert.DoesNotContain('\x07', buffer.Text);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(20)]
    [InlineData(80)]
    public void CompactLine_RespectsWidthAndRemovesAnsi(int width)
    {
        string result = VibeScreen.CompactLine("\x1b[31mhello\x1b[0m", width);

        if (width == 0) Assert.Equal("", result);
        Assert.True(AnsiText.Width(result) <= Math.Max(0, width));
        Assert.False(result.Contains('\x1b'));
    }

    [Fact]
    public void CompletionPopupIndexAt_MapsOnlyVisibleRows()
    {
        Assert.Equal(2, VibeScreen.CompletionPopupIndexAt(5, 11, left: 3, top: 10, width: 30, rows: 3, start: 2, count: 10));
        Assert.Equal(3, VibeScreen.CompletionPopupIndexAt(5, 12, left: 3, top: 10, width: 30, rows: 3, start: 2, count: 10));
        Assert.Equal(4, VibeScreen.CompletionPopupIndexAt(5, 13, left: 3, top: 10, width: 30, rows: 3, start: 2, count: 10));
        Assert.Null(VibeScreen.CompletionPopupIndexAt(2, 12, left: 3, top: 10, width: 30, rows: 3, start: 2, count: 10));
        Assert.Null(VibeScreen.CompletionPopupIndexAt(5, 14, left: 3, top: 10, width: 30, rows: 3, start: 2, count: 10));
        Assert.Null(VibeScreen.CompletionPopupIndexAt(5, 13, left: 3, top: 10, width: 30, rows: 3, start: 8, count: 10));
    }

    [Fact]
    public void RenderMarkdownTable_NarrowWidthNeverExceedsAvailableCells()
    {
        var raw = new List<string>
        {
            "| A very long header | Another long header | Third column |",
            "|---|---|---|",
            "| some considerably long cell content | more content here | final value |",
        };
        var lines = new List<string>();

        VibeScreen.RenderMarkdownTable(lines, raw, cw: 20, accent: "\x1b[32m", accent2: "\x1b[36m");

        Assert.NotEmpty(lines);
        Assert.All(lines, line => Assert.True(AnsiText.VisibleWidth(line) <= 20, $"Line too wide: {AnsiText.Strip(line)}"));
    }

    [Fact]
    public void RenderMarkdownTable_FitsBoxTableAtMediumWidth()
    {
        var raw = new List<string>
        {
            "| Command | Purpose |",
            "|---|---|",
            "| /model | Browse models |",
        };
        var lines = new List<string>();

        VibeScreen.RenderMarkdownTable(lines, raw, cw: 30, accent: "\x1b[32m", accent2: "\x1b[36m");

        Assert.All(lines, line => Assert.True(AnsiText.VisibleWidth(line) <= 30));
    }
}
