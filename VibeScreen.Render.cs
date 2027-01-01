using System.Text;
using System.Text.RegularExpressions;
using Spectre.Console;

namespace Ctv;

/// <summary>One item of the conversation shown in the transcript (rendered fresh for the current width on every paint).</summary>
public sealed class TranscriptEntry
{
    internal string Kind = "system";   // user | assistant | system | tool | cmd | raw
    internal string Text = "";
    internal string Meta = "";         // model name for assistant entries
    internal string Time = DateTime.Now.ToString("HH:mm");
    internal List<string> Raw = new(); // pre-formatted (ANSI) lines for "raw" entries
    internal int Dropped;
    internal int Version;
    internal bool Live;
    internal bool HasToolCalls;
    internal int CacheW = -1;
    internal int CacheVersion = -1;
    internal string CacheTheme = "";
    internal List<string> Cache = new();
}

public static partial class VibeScreen
{
    const char ToolMarker = '\u0001';
    const int MaxRawLines = 500;

    static readonly Regex HeadingRegex = new(@"^(#{1,6})\s+(.*)$", RegexOptions.Compiled);
    static readonly Regex ChecklistRegex = new(@"^(\s*)[-*+]\s+\[(?<chk>[ xX])\]\s+(.*)$", RegexOptions.Compiled);
    static readonly Regex BulletRegex = new(@"^(\s*)([-*+]|\d+[.)])\s+(.*)$", RegexOptions.Compiled);
    static readonly Regex RuleRegex = new(@"^(-{3,}|\*{3,}|_{3,})$", RegexOptions.Compiled);
    static readonly Regex TableSepCellRegex = new(@"^:?-{2,}:?$", RegexOptions.Compiled);
    static readonly Regex InlineRegex = new(
        @"`(?<c>[^`\n]+)`|\*\*(?<b>[^*\n]+)\*\*|~~(?<s>[^~\n]+)~~|\[(?<lt>[^\]\n]+)\]\((?<lu>[^)\s]+)\)|(?<![*\w])\*(?<i>[^*\s][^*\n]*?)\*(?!\*)",
        RegexOptions.Compiled);
    static readonly Regex CodeTokenRegex = new(
        @"(?<cmt>//.*$|#.*$|--.*$)|(?<str>""(?:\\.|[^""\\])*""|'(?:\\.|[^'\\])*')|\b(?<kw>public|private|protected|internal|static|sealed|abstract|partial|class|struct|record|interface|enum|namespace|using|return|if|else|switch|case|for|foreach|while|do|break|continue|try|catch|finally|throw|new|var|const|let|function|async|await|true|false|null|void|int|string|bool|double|float|def|import|from|as|fn|mut|impl|pub|match|func|package|type|select|where|insert|update|delete)\b|\b(?<num>\d+(?:\.\d+)?)\b",
        RegexOptions.Compiled);
    static readonly Regex MarkupTagRegex = new(@"\[/?(green|red|yellow|dim|bold|cyan|blue)\]", RegexOptions.Compiled);

    static readonly Regex WriteBlock = new(@"<write_file\s+path=[""'](?<p>[^""']+)[""']\s*>(?<c>.*?)</write_file>", RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex EditBlock = new(@"<edit_file\s+path=[""'](?<p>[^""']+)[""']\s*>.*?</edit_file>", RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex BashBlock = new(@"<bash>\s*(?<c>.*?)\s*</bash>", RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex ReadBlock = new(@"<read_file\s+path=[""'](?<p>[^""']+)[""']\s*/?>|<read_file>(?<p2>.*?)</read_file>", RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex AskBlock = new(@"<ask_question\b[^>]*>(?<c>.*?)</ask_question>", RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex QuestionTag = new(@"<question>(?<t>.*?)</question>", RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex RememberBlock = new(@"<remember>(?<c>.*?)</remember>", RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex McpBlock = new(@"<mcp_call\s+server=[""'](?<s>[^""']+)[""']\s+tool=[""'](?<t>[^""']+)[""']\s*>.*?</mcp_call>", RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex GitBlock = new(@"<git_(?<op>status|diff|log|add|commit|branch|push|pull)(?:\s+[^/>]*)?(?:/>|>(?<c>.*?)</git_\k<op>>)", RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex TodoBlock = new(@"<todo_(?<op>add|check|uncheck|remove|list)(?:\s+id=[""'](?<id>\d+)[""'])?\s*(?:/>|>(?<c>.*?)</todo_\k<op>>)", RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // ── transcript API ──────────────────────────────────────────────────────
    public static void ClearTranscript()
    {
        lock (Gate)
        {
            _entries.Clear();
            _follow = true;
            _dirty = true;
        }
    }

    /// <summary>Rebuilds the transcript from a chat history (after /load or /clear).</summary>
    public static void Rebuild(IEnumerable<ChatMessage> history, AppConfig cfg)
    {
        lock (Gate)
        {
            _entries.Clear();
            _follow = true;
            _cfg = cfg;
            foreach (var m in history) AddMessageLocked(m);
            _dirty = true;
        }
    }

    public static void AddMessage(ChatMessage m, AppConfig cfg)
    {
        lock (Gate)
        {
            _cfg = cfg;
            AddMessageLocked(m);
            if (m.Role == "user") _follow = true;
            _dirty = true;
        }
    }

    static void AddMessageLocked(ChatMessage m)
    {
        string kind = m.Role switch
        {
            "user" => m.Content.StartsWith("[Tool Result", StringComparison.Ordinal) ? "tool" : "user",
            "assistant" => "assistant",
            "tool" => "tool",
            _ => "system",
        };
        var active = _cfg?.Active();
        string meta = kind == "assistant" && active is not null
            ? (!string.IsNullOrEmpty(active.Model) ? active.Model : active.Name)
            : "";
        _entries.Add(new TranscriptEntry { Kind = kind, Text = m.Content, Meta = meta });
    }

    /// <summary>Echoes a slash command / shell line the user just entered.</summary>
    public static void AddCommandEcho(string line)
    {
        lock (Gate)
        {
            _entries.Add(new TranscriptEntry { Kind = "cmd", Text = line });
            _follow = true;
            _dirty = true;
        }
    }

    /// <summary>Starts a streaming assistant message. Update it with <see cref="UpdateAssistant"/>.</summary>
    public static TranscriptEntry BeginAssistant(AppConfig cfg)
    {
        lock (Gate)
        {
            _cfg = cfg;
            var active = cfg.Active();
            string meta = active is not null
                ? (!string.IsNullOrEmpty(active.Model) ? active.Model : active.Name)
                : "";
            var e = new TranscriptEntry { Kind = "assistant", Live = true, Meta = meta };
            _entries.Add(e);
            _follow = true;
            _dirty = true;
            return e;
        }
    }

    public static void UpdateAssistant(TranscriptEntry e, string text)
    {
        lock (Gate)
        {
            e.Text = text;
            e.Version++;
            _dirty = true; // the repaint thread picks it up within ~70 ms
        }
    }

    /// <summary>Finishes a streaming message; with keep=false the entry is removed (nothing useful was produced).</summary>
    public static void EndAssistant(TranscriptEntry e, bool keep)
    {
        lock (Gate)
        {
            e.Live = false;
            e.Version++;
            if (!keep || (e.Text.Length == 0 && !e.HasToolCalls)) _entries.Remove(e);
            _dirty = true;
        }
    }

    internal static void MarkAssistantToolCalls(TranscriptEntry e)
    {
        lock (Gate)
        {
            e.HasToolCalls = true;
            e.Version++;
            _dirty = true;
        }
    }

    internal static void AppendRaw(TranscriptEntry e, string line)
    {
        lock (Gate)
        {
            e.Raw.Add(AnsiText.Clean(line, keepNewlines: false));
            if (e.Raw.Count > MaxRawLines)
            {
                e.Raw.RemoveRange(0, 100);
                e.Dropped += 100;
            }
            e.Version++;
            _dirty = true;
        }
    }

    // ── capturing output of legacy code (Spectre / Console.WriteLine) ───────
    /// <summary>Runs code that prints with AnsiConsole or Console and shows its output in the transcript.</summary>
    public static void Capture(Action action)
    {
        var restore = BeginCapture();
        try { action(); }
        finally { restore(); }
    }

    public static async Task CaptureAsync(Func<Task> action)
    {
        var restore = BeginCapture();
        try { await action(); }
        finally { restore(); }
    }

    public static async Task<T> CaptureAsync<T>(Func<Task<T>> action)
    {
        var restore = BeginCapture();
        try { return await action(); }
        finally { restore(); }
    }

    static Action BeginCapture()
    {
        var entry = new TranscriptEntry { Kind = "raw" };
        lock (Gate)
        {
            _entries.Add(entry);
            _follow = true;
            _dirty = true;
        }

        var writer = new TranscriptWriter(entry);
        var oldOut = Console.Out;
        var oldAnsi = AnsiConsole.Console;
        Console.SetOut(writer);
        AnsiConsole.Console = CreateCaptureConsole(writer);

        return () =>
        {
            writer.Finish();
            Console.SetOut(oldOut);
            AnsiConsole.Console = oldAnsi;
            lock (Gate)
            {
                if (entry.Raw.Count == 0) _entries.Remove(entry);
                _dirty = true;
            }
        };
    }

    static IAnsiConsole CreateCaptureConsole(TextWriter writer)
    {
        var console = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Ansi = AnsiSupport.Yes,
            ColorSystem = _trueColor ? ColorSystemSupport.TrueColor : ColorSystemSupport.EightBit,
            Interactive = InteractionSupport.No,
            Out = new AnsiConsoleOutput(writer),
        });
        console.Profile.Width = Math.Max(30, SafeW() - 4);
        return console;
    }

    /// <summary>A TextWriter that turns every finished line into a transcript line.</summary>
    sealed class TranscriptWriter(TranscriptEntry entry) : TextWriter
    {
        readonly StringBuilder _line = new();

        public override Encoding Encoding => Encoding.UTF8;

        public override void Write(char value)
        {
            if (value == '\r') return;
            if (value == '\n') { EmitLine(); return; }
            lock (_line) _line.Append(value);
        }

        public override void Write(string? value)
        {
            if (value is null) return;
            foreach (var c in value) Write(c);
        }

        public override void Write(char[] buffer, int index, int count)
        {
            for (int i = 0; i < count; i++) Write(buffer[index + i]);
        }

        void EmitLine()
        {
            string s;
            lock (_line)
            {
                s = _line.ToString();
                _line.Clear();
            }
            AppendRaw(entry, s);
        }

        public void Finish()
        {
            bool pending;
            lock (_line) pending = _line.Length > 0;
            if (pending) EmitLine();
        }
    }

    // ── rendering ───────────────────────────────────────────────────────────
    static List<string> LinesFor(TranscriptEntry e, int cw, Theme theme)
    {
        if (e.CacheW == cw && e.CacheVersion == e.Version && e.CacheTheme == theme.Name) return e.Cache;
        var lines = RenderEntry(e, cw, theme);
        e.Cache = lines;
        e.CacheW = cw;
        e.CacheVersion = e.Version;
        e.CacheTheme = theme.Name;
        return lines;
    }

    static List<string> RenderEntry(TranscriptEntry e, int cw, Theme theme)
    {
        var lines = new List<string>();
        string accent = Fg(theme.From);
        string accent2 = Fg(theme.To);

        switch (e.Kind)
        {
            case "user":
                lines.Add("");
                lines.Add($"  {Cyan}{Bold}❯ You{Reset}  {Dim}{e.Time}{Reset}");
                AddBody(lines, e.Text, cw, 16, $"  {Cyan}▎{Reset} ");
                break;

            case "assistant":
                if (e.Text.Length == 0) break; // nothing to show yet; the prompt box shows the spinner
                lines.Add("");
                string meta = AnsiText.Clean(AnsiText.Strip(e.Meta), false);
            string modelTag = meta.Length > 0 ? $" {Dim}· {meta}{Reset}" : "";
                string liveTag = e.Live ? $"  {Yellow}●{Reset}" : $"  {Dim}{e.Time}{Reset}";
                lines.Add($"  {accent}{Bold}✦ ctv{Reset}{modelTag}{liveTag}");
                RenderAssistantBody(lines, e.Text, e.Live, cw, accent, accent2);
                break;

            case "cmd":
                lines.Add("");
                string cmdGlyph = e.Text.StartsWith('!') ? $"{Yellow}${Reset}" : $"{accent2}⌘{Reset}";
                lines.Add($"  {cmdGlyph} {Dim}{AnsiText.Truncate(AnsiText.Clean(e.Text, false), Math.Max(4, cw - 5))}{Reset}");
                break;

            case "tool":
                {
                    lines.Add("");
                    string t = MarkupTagRegex.Replace(AnsiText.Clean(e.Text, true), "");
                    var tl = t.Split('\n').Select(s => s.TrimEnd()).Where(s => s.Length > 0).ToList();
                    bool hasErr = tl.Any(l => l.StartsWith('✗') || l.StartsWith("Error:", StringComparison.OrdinalIgnoreCase));
                    string badge = hasErr ? $"{Yellow}▸ tool output{Reset}" : $"{Green}▸ tool output{Reset}";
                    lines.Add($"  {badge}");
                    int shown = Math.Min(tl.Count, 12);
                    for (int i = 0; i < shown; i++)
                    {
                        string l = tl[i];
                        string style = l.StartsWith('✓') ? Green
                            : (l.StartsWith('✗') || l.StartsWith("Error:", StringComparison.OrdinalIgnoreCase)) ? Red
                            : Dim;
                        foreach (var w in AnsiText.Wrap(l, cw - 4))
                            lines.Add($"  {Dim}│{Reset} {style}{w}{Reset}");
                    }
                    if (tl.Count > shown)
                        lines.Add($"  {Dim}╰─ … {tl.Count - shown} more lines sent to model{Reset}");
                    break;
                }

            case "raw":
                if (e.Dropped > 0) lines.Add($"  {Dim}… {e.Dropped} earlier lines hidden{Reset}");
                foreach (var l in e.Raw)
                    foreach (var w in AnsiText.Wrap(l, cw - 2))
                        lines.Add("  " + w);
                break;

            default: // system
                {
                    lines.Add("");
                    bool isErr = e.Text.StartsWith("Error", StringComparison.OrdinalIgnoreCase);
                    bool isOk = e.Text.Contains("updated", StringComparison.OrdinalIgnoreCase) ||
                                e.Text.Contains("loaded", StringComparison.OrdinalIgnoreCase) ||
                                e.Text.Contains("available", StringComparison.OrdinalIgnoreCase);
                    string style = isErr ? Red : isOk ? Green : Dim;
                    string icon = isErr ? "✗ " : isOk ? "✓ " : "• ";
                    bool first = true;
                    foreach (var part in AnsiText.Clean(e.Text, true).Split('\n'))
                        foreach (var w in AnsiText.Wrap(part, cw - 4))
                        {
                            lines.Add($"  {style}{(first ? icon : "  ")}{w}{Reset}");
                            first = false;
                        }
                    break;
                }
        }
        return lines;
    }

    static void AddBody(List<string> lines, string text, int cw, int maxLines, string indent)
    {
        int indentW = AnsiText.VisibleWidth(indent);
        var parts = AnsiText.Clean(text, true).Split('\n');
        int shown = Math.Min(parts.Length, maxLines);
        for (int i = 0; i < shown; i++)
            foreach (var w in AnsiText.Wrap(parts[i].TrimEnd(), Math.Max(10, cw - indentW)))
                lines.Add(indent + w);
        if (parts.Length > shown)
            lines.Add($"{indent}{Dim}… {parts.Length - shown} more lines{Reset}");
    }

    internal static string Inline(string s, string accent2 = "\x1b[36m") =>
        InlineRegex.Replace(s, m =>
        {
            if (m.Groups["c"].Success) return $"\x1b[38;5;180m{m.Groups["c"].Value}{Reset}";
            if (m.Groups["b"].Success) return $"{Bold}{m.Groups["b"].Value}{Reset}";
            if (m.Groups["s"].Success) return $"{Dim}\x1b[9m{m.Groups["s"].Value}{Reset}";
            if (m.Groups["lt"].Success) return $"{accent2}\x1b[4m{m.Groups["lt"].Value}{Reset}{Dim} ({m.Groups["lu"].Value}){Reset}";
            if (m.Groups["i"].Success) return $"\x1b[3m{m.Groups["i"].Value}{Reset}";
            return m.Value;
        });

    internal static string HighlightCodeLine(string plainLine, string accent2) =>
        CodeTokenRegex.Replace(plainLine, m =>
        {
            if (m.Groups["cmt"].Success) return $"\x1b[38;5;243m{m.Value}{Reset}\x1b[38;5;252m";
            if (m.Groups["str"].Success) return $"\x1b[38;5;180m{m.Value}{Reset}\x1b[38;5;252m";
            if (m.Groups["kw"].Success) return $"{accent2}{m.Value}{Reset}\x1b[38;5;252m";
            if (m.Groups["num"].Success) return $"\x1b[38;5;115m{m.Value}{Reset}\x1b[38;5;252m";
            return m.Value;
        });

    static string SummarizeToolBlocks(string text, bool live)
    {
        text = WriteBlock.Replace(text, m =>
            $"\n{ToolMarker}write {m.Groups["p"].Value}  ({m.Groups["c"].Value.Trim().Split('\n').Length} lines)\n");
        text = EditBlock.Replace(text, m => $"\n{ToolMarker}edit {m.Groups["p"].Value}\n");
        text = BashBlock.Replace(text, m => $"\n{ToolMarker}run $ {m.Groups["c"].Value.Trim().Split('\n')[0]}\n");
        text = ReadBlock.Replace(text, m =>
            $"\n{ToolMarker}read {(m.Groups["p"].Success ? m.Groups["p"].Value : m.Groups["p2"].Value.Trim())}\n");
        text = AskBlock.Replace(text, m =>
        {
            var q = QuestionTag.Match(m.Groups["c"].Value);
            return $"\n{ToolMarker}ask {(q.Success ? q.Groups["t"].Value.Trim() : "a question")}\n";
        });
        text = RememberBlock.Replace(text, m => $"\n{ToolMarker}remember {m.Groups["c"].Value.Trim()}\n");
        text = McpBlock.Replace(text, m => $"\n{ToolMarker}mcp {m.Groups["s"].Value}:{m.Groups["t"].Value}\n");
        text = GitBlock.Replace(text, m =>
        {
            var op = m.Groups["op"].Value.ToLowerInvariant();
            var arg = m.Groups["c"].Value.Trim();
            return $"\n{ToolMarker}git {op}{(arg.Length > 0 ? " " + arg.Split('\n')[0] : "")}\n";
        });
        text = TodoBlock.Replace(text, m =>
        {
            var op = m.Groups["op"].Value.ToLowerInvariant();
            var detail = m.Groups["id"].Success ? $"#{m.Groups["id"].Value}" : m.Groups["c"].Value.Trim();
            return $"\n{ToolMarker}todo {op}{(detail.Length > 0 ? " " + detail : "")}\n";
        });

        if (live)
        {
            // A tool block that is still streaming in has no closing tag yet: show a stub instead of its raw body.
            foreach (var (open, label) in new[]
                     {
                         ("<write_file", "writing a file"), ("<edit_file", "editing a file"),
                         ("<bash>", "preparing a command"), ("<ask_question", "preparing a question"),
                         ("<mcp_call", "calling an MCP tool"), ("<remember>", "saving a memory"),
                         ("<git_", "preparing a git action"), ("<todo_", "updating todos"),
                     })
            {
                int idx = text.LastIndexOf(open, StringComparison.OrdinalIgnoreCase);
                if (idx >= 0) text = text[..idx] + $"\n{ToolMarker}{label}…\n";
            }
        }
        return text;
    }

    static void RenderAssistantBody(List<string> lines, string content, bool live, int cw, string accent, string accent2)
    {
        string text = SummarizeToolBlocks(AnsiText.Clean(content, true), live);
        var rawLines = text.Split('\n');
        bool inCode = false;
        int codeLineNum = 0;
        int codeBoxW = Math.Clamp(cw - 2, 24, 108);
        int codeInnerW = Math.Max(10, codeBoxW - 9); // "│ 123 │ " (8) + " │" (2) -> inner
        int artifactIdx = 0;
        var tableBuf = new List<string>();

        void FlushTable()
        {
            if (tableBuf.Count == 0) return;
            RenderMarkdownTable(lines, tableBuf, cw, accent, accent2);
            tableBuf.Clear();
        }

        for (int li = 0; li < rawLines.Length; li++)
        {
            string line = rawLines[li].TrimEnd();
            string trimmed = line.TrimStart();

            if (!inCode && IsMarkdownTableRow(trimmed))
            {
                tableBuf.Add(trimmed);
                continue;
            }
            FlushTable();

            if (line.Length > 0 && line[0] == ToolMarker)
            {
                string body = line[1..];
                int sp = body.IndexOf(' ');
                string kind = sp > 0 ? body[..sp] : body;
                string rest = sp > 0 ? body[(sp + 1)..].Trim() : "";
                var wr = AnsiText.Wrap(rest, Math.Max(10, cw - 8 - AnsiText.Width(kind)));
                for (int i = 0; i < wr.Count; i++)
                {
                    lines.Add(i == 0
                        ? $"  {accent2}╭▸{Reset} {Bold}{kind}{Reset} {Dim}{wr[i]}{Reset}"
                        : $"  {accent2}│{Reset}  {new string(' ', AnsiText.Width(kind) + 1)}{Dim}{wr[i]}{Reset}");
                }
                continue;
            }

            if (trimmed.StartsWith("```", StringComparison.Ordinal))
            {
                if (!inCode)
                {
                    inCode = true;
                    codeLineNum = 0;
                    artifactIdx++;
                    string lang = trimmed[3..].Trim();
                    string label = lang.Length > 0 ? $" {lang} " : " code ";
                    string rightHint = $" #{artifactIdx} · /artifacts ";
                    int dashes = Math.Max(1, codeBoxW - 3 - AnsiText.Width(label) - AnsiText.Width(rightHint));
                    lines.Add($"  {Dim}╭─{Reset}{accent2}{Bold}{label}{Reset}{Dim}{new string('─', dashes)}{rightHint}╮{Reset}");
                }
                else
                {
                    inCode = false;
                    lines.Add($"  {Dim}╰{new string('─', codeBoxW - 2)}╯{Reset}");
                }
                continue;
            }

            if (inCode)
            {
                codeLineNum++;
                var wrapped = AnsiText.Wrap(line, codeInnerW);
                for (int wi = 0; wi < wrapped.Count; wi++)
                {
                    string numCol = wi == 0 ? $"{codeLineNum,3}" : "  ·";
                    string plainSeg = wrapped[wi];
                    int pad = Math.Max(0, codeInnerW - AnsiText.VisibleWidth(plainSeg));
                    string colored = HighlightCodeLine(plainSeg, accent2);
                    lines.Add($"  {Dim}│ {numCol} │{Reset} \x1b[38;5;252m{colored}{Reset}{new string(' ', pad)} {Dim}│{Reset}");
                }
                continue;
            }

            if (line.Length == 0) { lines.Add(""); continue; }

            var h = HeadingRegex.Match(line);
            if (h.Success)
            {
                int level = h.Groups[1].Value.Length;
                string prefix = level == 1 ? "◆ " : level == 2 ? "▸ " : "";
                string hColor = level <= 2 ? accent : accent2;
                foreach (var w in AnsiText.Wrap(Inline(h.Groups[2].Value, accent2), cw - 4))
                    lines.Add($"  {hColor}{Bold}{prefix}{w}{Reset}");
                continue;
            }

            if (RuleRegex.IsMatch(trimmed))
            {
                lines.Add($"  {Dim}{new string('─', Math.Max(4, cw - 4))}{Reset}");
                continue;
            }

            var chk = ChecklistRegex.Match(line);
            if (chk.Success)
            {
                string indent = new string(' ', Math.Min(chk.Groups[1].Length, 8));
                bool done = chk.Groups["chk"].Value is "x" or "X";
                string box = done ? $"{Green}✓{Reset}" : $"{Yellow}☐{Reset}";
                int hang = indent.Length + 2;
                var wr = AnsiText.Wrap(Inline(chk.Groups[2].Value, accent2), cw - 2 - hang);
                for (int i = 0; i < wr.Count; i++)
                    lines.Add(i == 0
                        ? $"  {indent}{box} {(done ? Dim + wr[i] + Reset : wr[i])}"
                        : $"  {new string(' ', hang)}{wr[i]}");
                continue;
            }

            var b = BulletRegex.Match(line);
            if (b.Success)
            {
                string indent = new string(' ', Math.Min(b.Groups[1].Length, 8));
                string marker = b.Groups[2].Value;
                string bullet = char.IsDigit(marker[0]) ? marker : "•";
                int hang = indent.Length + AnsiText.Width(bullet) + 1;
                var wr = AnsiText.Wrap(Inline(b.Groups[3].Value, accent2), cw - 2 - hang);
                for (int i = 0; i < wr.Count; i++)
                    lines.Add(i == 0
                        ? $"  {indent}{accent}{bullet}{Reset} {wr[i]}"
                        : $"  {new string(' ', hang)}{wr[i]}");
                continue;
            }

            if (trimmed.StartsWith('>'))
            {
                foreach (var w in AnsiText.Wrap(Inline(trimmed.TrimStart('>').Trim(), accent2), cw - 5))
                    lines.Add($"  {accent2}▎{Reset} {Dim}{w}{Reset}");
                continue;
            }

            foreach (var w in AnsiText.Wrap(Inline(line, accent2), cw - 2))
                lines.Add($"  {w}");
        }

        FlushTable();
        if (inCode && !live) lines.Add($"  {Dim}╰{new string('─', codeBoxW - 2)}╯{Reset}");
    }

    static bool IsMarkdownTableRow(string trimmed) =>
        trimmed.Length >= 3 && trimmed.StartsWith('|') && trimmed.EndsWith('|') && trimmed.Count(c => c == '|') >= 2;

    internal static void RenderMarkdownTable(List<string> lines, List<string> rawRows, int cw, string accent, string accent2)
    {
        var parsed = new List<(bool IsSep, List<string> Cells)>();
        int cols = 0;

        foreach (var r in rawRows)
        {
            var inner = r.Trim('|');
            var cells = inner.Split('|').Select(c => c.Trim()).ToList();
            bool isSep = cells.Count > 0 && cells.All(c => TableSepCellRegex.IsMatch(c));
            cols = Math.Max(cols, cells.Count);
            parsed.Add((isSep, cells));
        }

        if (cols == 0 || parsed.Count == 0 || cw <= 0) return;

        // A box-drawn table needs two spaces of indent, two outer borders,
        // one border per column, and two spaces around each cell. If there is
        // not enough room for readable columns, fall back to wrapped rows.
        int overhead = 3 * cols + 3;
        int maxCellTotal = cw - overhead;
        if (maxCellTotal < cols * 3)
        {
            int indent = Math.Min(2, Math.Max(0, cw - 1));
            int wrapWidth = Math.Max(1, cw - indent);
            for (int i = 0; i < rawRows.Count; i++)
            {
                if (parsed[i].IsSep) continue;
                foreach (string wrapped in AnsiText.Wrap(Inline(rawRows[i], accent2), wrapWidth))
                    lines.Add(new string(' ', indent) + wrapped);
            }
            return;
        }

        var widths = new int[cols];
        foreach (var (isSep, cells) in parsed)
        {
            if (isSep) continue;
            for (int c = 0; c < cells.Count; c++)
                widths[c] = Math.Max(widths[c], AnsiText.VisibleWidth(Inline(cells[c], accent2)));
        }
        for (int c = 0; c < cols; c++)
            widths[c] = Math.Max(3, widths[c]);

        // Shrink the widest columns until the complete table fits, including borders.
        while (widths.Sum() > maxCellTotal)
        {
            int widestIdx = 0;
            for (int c = 1; c < cols; c++)
                if (widths[c] > widths[widestIdx]) widestIdx = c;
            if (widths[widestIdx] <= 3) break;
            widths[widestIdx]--;
        }

        string BorderRow(char left, char mid, char right)
        {
            var sb = new StringBuilder("  ").Append(Dim).Append(left);
            for (int c = 0; c < cols; c++)
            {
                if (c > 0) sb.Append(mid);
                sb.Append(new string('─', widths[c] + 2));
            }
            sb.Append(right).Append(Reset);
            return sb.ToString();
        }

        lines.Add(BorderRow('╭', '┬', '╮'));
        bool headerRow = parsed.Count > 1 && parsed[1].IsSep;
        for (int ri = 0; ri < parsed.Count; ri++)
        {
            var (isSep, cells) = parsed[ri];
            if (isSep)
            {
                lines.Add(BorderRow('├', '┼', '┤'));
                continue;
            }

            var sb = new StringBuilder("  ").Append(Dim).Append('│').Append(Reset);
            for (int c = 0; c < cols; c++)
            {
                string rawCell = c < cells.Count ? cells[c] : "";
                string plainTrunc = AnsiText.Truncate(AnsiText.Strip(Inline(rawCell, accent2)), widths[c]);
                string styled = AnsiText.Width(rawCell) <= widths[c]
                    ? Inline(rawCell, accent2)
                    : plainTrunc;
                int visW = AnsiText.VisibleWidth(styled);
                if (visW > widths[c])
                {
                    styled = AnsiText.Truncate(AnsiText.Strip(styled), widths[c]);
                    visW = AnsiText.Width(styled);
                }
                int pad = Math.Max(0, widths[c] - visW);
                if (ri == 0 && headerRow)
                    sb.Append(' ').Append(accent).Append(Bold).Append(styled).Append(Reset).Append(new string(' ', pad)).Append(' ');
                else
                    sb.Append(' ').Append(styled).Append(new string(' ', pad)).Append(' ');
                sb.Append(Dim).Append('│').Append(Reset);
            }
            lines.Add(sb.ToString());
        }
        lines.Add(BorderRow('╰', '┴', '╯'));
    }
}
