using System.Diagnostics;
using System.Linq;
using System.Text;
using Spectre.Console;

namespace Ctv;

/// <summary>
/// Full-screen terminal UI (alternate screen buffer) in the spirit of mistral-vibe.
///
/// One owner for the whole screen:
///   * the transcript is a list of entries that is re-wrapped for the current width on every paint
///     (so resizing works and long lines can't break the layout) and can be scrolled;
///   * a repaint thread animates the spinner, follows streaming output and reacts to resizes;
///   * a key-pump thread is the only reader of the keyboard, so the composer, dialogs and the
///     "Esc to cancel" shortcut never fight over input;
///   * legacy code that prints with Spectre / Console.WriteLine is redirected into the transcript
///     with <see cref="Capture"/>, and its prompts are replaced by native dialogs
///     (<see cref="Select"/>, <see cref="Ask"/>, <see cref="ShowApprovalModal"/>).
///
/// Layout:  row 1 header · row 2 gradient divider · transcript · prompt box (1-6 rows) · footer.
/// </summary>
public static partial class VibeScreen
{
    const string Reset = "\x1b[0m";
    const string Dim = "\x1b[2m";
    const string Bold = "\x1b[1m";
    const string Cyan = "\x1b[36;1m";
    const string Yellow = "\x1b[33m";
    const string Green = "\x1b[32m";
    const string Red = "\x1b[31m";

    const int MaxComposerRows = 6;
    static readonly string[] Spin = { "⠋", "⠙", "⠹", "⠸", "⠼", "⠴", "⠦", "⠧", "⠇", "⠏" };

    // ── shared state (everything below is guarded by Gate) ──────────────────
    static readonly object Gate = new();
    static readonly List<TranscriptEntry> _entries = new();
    static readonly TextBuffer _composer = new();
    static TextWriter Out = Console.Out;
    static bool _alt;
    static AppConfig? _cfg;
    static bool _dirty;
    static bool _forceClear;
    static readonly bool _trueColor = DetectTrueColor();
    static int _lastW, _lastH;

    static bool _follow = true;   // transcript sticks to the bottom
    static int _lastTokenCount = 0;
    static int _topLine;          // first visible transcript line when not following
    static int _lastMaxTop;       // largest valid _topLine at the last paint

    static volatile bool _busy;
    static string _busyText = "";
    static long _busyStart;
    static int _frame;
    static string _flash = "";
    static long _flashUntil;

    static bool _composerActive;
    static int _composerScroll;
    static int _layoutW = 40;
    static List<(int Start, int Len)> _rows = new() { (0, 0) };
    static string _activeTabPick = "";

    static bool _completionPopupVisible;
    static int _completionPopupTop, _completionPopupLeft, _completionPopupWidth;
    static int _completionPopupStart, _completionPopupRows;
    static List<string> _completionPopupItems = new();

    static string _gradKey = "";
    static string _gradLine = "";
    static string _branch = "";
    static long _branchAt;

    static Thread? _ticker;
    static Thread? _pump;

    /// <summary>True while the full-screen UI owns the terminal.</summary>
    public static bool Active => _alt;

    /// <summary>Called when the user presses Esc while the app is busy (cancel the running request).</summary>
    public static Action? CancelAction { get; set; }

    // ── colors ──────────────────────────────────────────────────────────────
    static bool DetectTrueColor()
    {
        var ct = Environment.GetEnvironmentVariable("COLORTERM") ?? "";
        if (ct.Contains("truecolor", StringComparison.OrdinalIgnoreCase) ||
            ct.Contains("24bit", StringComparison.OrdinalIgnoreCase)) return true;
        var term = Environment.GetEnvironmentVariable("TERM") ?? "";
        return term.Contains("direct", StringComparison.OrdinalIgnoreCase);
    }

    static string Fg((int R, int G, int B) c)
    {
        if (_trueColor) return $"\x1b[38;2;{c.R};{c.G};{c.B}m";
        static int Q(int v) => v < 48 ? 0 : v < 115 ? 1 : (v - 35) / 40;
        return $"\x1b[38;5;{16 + 36 * Q(c.R) + 6 * Q(c.G) + Q(c.B)}m";
    }

    static string Gradient(int w, Theme t)
    {
        string key = $"{w}|{t.Name}|{_trueColor}";
        if (key == _gradKey) return _gradLine;
        var sb = new StringBuilder();
        for (int i = 0; i < w; i++)
        {
            double f = w <= 1 ? 0 : (double)i / (w - 1);
            var c = ((int)(t.From.R + (t.To.R - t.From.R) * f),
                     (int)(t.From.G + (t.To.G - t.From.G) * f),
                     (int)(t.From.B + (t.To.B - t.From.B) * f));
            sb.Append(Fg(c)).Append('─');
        }
        sb.Append(Reset);
        _gradKey = key;
        _gradLine = sb.ToString();
        return _gradLine;
    }

    // ── alternate screen lifecycle ──────────────────────────────────────────
    public static void EnterAltScreen()
    {
        lock (Gate)
        {
            if (_alt) return;
            Out = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false), 1 << 16) { AutoFlush = false };
            _alt = true;
            _forceClear = true;
            Out.Write("\x1b[?1049h\x1b[?1006h\x1b[?1000h\x1b[?1003h\x1b[2J\x1b[H");
            Out.Flush();
        }
        StartThreads();
    }

    public static void ExitAltScreen()
    {
        bool taken = false;
        try
        {
            Monitor.TryEnter(Gate, 500, ref taken); // never hang process exit on a stuck repaint
            if (!_alt) return;
            _alt = false;
            Out.Write("\x1b[?2026l\x1b[?25h\x1b[?1006l\x1b[?1000l\x1b[?1003l\x1b[?1049l");
            Out.Flush();
        }
        catch { /* terminal already gone */ }
        finally
        {
            if (taken) Monitor.Exit(Gate);
        }
    }

    static void StartThreads()
    {
        if (_ticker is null)
        {
            _ticker = new Thread(TickerLoop) { IsBackground = true, Name = "ctv-paint" };
            _ticker.Start();
        }
        if (_pump is null)
        {
            _pump = new Thread(PumpLoop) { IsBackground = true, Name = "ctv-keys" };
            _pump.Start();
        }
    }

    static int SafeW()
    {
        try { var w = Console.WindowWidth; return w > 0 ? w : 80; } catch { return 80; }
    }

    static int SafeH()
    {
        try { var h = Console.WindowHeight; return h > 0 ? h : 24; } catch { return 24; }
    }

    static void TickerLoop()
    {
        while (true)
        {
            Thread.Sleep(_busy ? 70 : 150);
            try
            {
                if (!_alt) continue;
                int w = SafeW(), h = SafeH();
                lock (Gate)
                {
                    bool redraw = _dirty;
                    if (w != _lastW || h != _lastH)
                    {
                        _lastW = w;
                        _lastH = h;
                        foreach (var e in _entries) e.CacheW = -1;
                        _forceClear = true;
                        redraw = true;
                    }
                    if (_busy) { _frame++; redraw = true; }
                    if (_flashUntil != 0 && Environment.TickCount64 > _flashUntil)
                    {
                        _flash = "";
                        _flashUntil = 0;
                        redraw = true;
                    }
                    if (redraw) DrawLocked();
                }
            }
            catch
            {
                // The repaint thread must never die.
            }
        }
    }

    // ── public status helpers ───────────────────────────────────────────────
    /// <summary>Shows a spinner + label in the prompt box (and enables Esc-to-cancel). Pass null to clear.</summary>
    public static void SetBusy(string? text)
    {
        lock (Gate)
        {
            if (text is null) _busy = false;
            else
            {
                if (!_busy) _busyStart = Stopwatch.GetTimestamp();
                _busyText = text;
                _busy = true;
            }
            _dirty = true;
        }
    }

    /// <summary>Shows a short message in the footer for a moment.</summary>
    public static void Flash(string text, int ms = 2500)
    {
        lock (Gate)
        {
            _flash = text;
            _flashUntil = Environment.TickCount64 + ms;
            _dirty = true;
        }
    }

    /// <summary>Kept for compatibility: repaint now (optionally switching the busy label).</summary>
    public static void RedrawScreen(AppConfig cfg, string promptText = "", int cursor = 0, string? status = null)
    {
        lock (Gate)
        {
            _cfg = cfg;
            if (status is not null) SetBusy(status);
            DrawLocked();
        }
    }

    static void DrawNow()
    {
        lock (Gate) DrawLocked();
    }

    public static string GetGitBranch(string? startDir = null)
    {
        try
        {
            var cur = new DirectoryInfo(string.IsNullOrWhiteSpace(startDir) ? Directory.GetCurrentDirectory() : startDir);
            while (cur is not null)
            {
                var dotGit = Path.Combine(cur.FullName, ".git");
                string? headFile = null;
                if (Directory.Exists(dotGit))
                {
                    headFile = Path.Combine(dotGit, "HEAD");
                }
                else if (File.Exists(dotGit))
                {
                    // Git worktree / submodule: .git file points to "gitdir: <path>"
                    var gitDirLine = File.ReadAllText(dotGit).Trim();
                    if (gitDirLine.StartsWith("gitdir:", StringComparison.OrdinalIgnoreCase))
                    {
                        var gitDir = gitDirLine[7..].Trim();
                        if (!Path.IsPathRooted(gitDir)) gitDir = Path.GetFullPath(Path.Combine(cur.FullName, gitDir));
                        headFile = Path.Combine(gitDir, "HEAD");
                    }
                }

                if (headFile is not null && File.Exists(headFile))
                {
                    var text = File.ReadAllText(headFile).Trim();
                    if (text.StartsWith("ref: refs/heads/", StringComparison.Ordinal))
                        return text["ref: refs/heads/".Length..];
                    return text.Length > 7 ? text[..7] : text;
                }
                cur = cur.Parent;
            }
        }
        catch { }
        return "";
    }

    static string CachedBranch()
    {
        long now = Environment.TickCount64;
        if (now - _branchAt > 2000)
        {
            _branch = GetGitBranch();
            _branchAt = now;
        }
        return _branch;
    }

    // ── painting ────────────────────────────────────────────────────────────
    static void DrawLocked()
    {
        var cfg = _cfg;
        if (!_alt || cfg is null) return;
        _dirty = false;

        int W = Math.Max(1, SafeW());
        int H = Math.Max(1, SafeH());
        _completionPopupVisible = false;
        _completionPopupItems.Clear();
        if (W < 60 || H < 16)
        {
            DrawCompactLocked(cfg, W, H);
            return;
        }
        var theme = Ui.Get(cfg);
        string accent = Fg(theme.From);
        string accent2 = Fg(theme.To);

        var sb = new StringBuilder(16 * 1024);
        sb.Append("\x1b[?2026h\x1b[?25l"); // synchronized update + hide cursor while painting
        if (_forceClear)
        {
            sb.Append("\x1b[2J");
            _forceClear = false;
        }

        // ── row 1: header ──
        var active = cfg.Active();
        string acctBadge = active is null ? "" : (cfg.Providers.Count > 1 ? $"{active.Name} · " : "");
        string model = active is null ? "no account (/login)" : (string.IsNullOrEmpty(active.Model) ? active.Name : active.Model);
        acctBadge = AnsiText.Clean(AnsiText.Strip(acctBadge), false);
        model = AnsiText.Clean(AnsiText.Strip(model), false);
        string branch = AnsiText.Clean(AnsiText.Strip(CachedBranch()), false);
        string cwd = Path.GetFileName(Directory.GetCurrentDirectory().TrimEnd(Path.DirectorySeparatorChar));
        if (string.IsNullOrEmpty(cwd)) cwd = "/";
        cwd = AnsiText.Clean(AnsiText.Strip(cwd), false);

        string left = " ✦ ctv";
        string leftTail = $" v{Updater.CurrentVersion}";
        string rightPlain = $"{acctBadge}{model}{(branch.Length > 0 ? "  ⎇ " + branch : "")}  ▸ {cwd} ";
        int room = W - 1 - AnsiText.Width(left) - AnsiText.Width(leftTail);
        if (room < 16)
        {
            leftTail = "";
            room = W - 1 - AnsiText.Width(left);
        }

        string rightStyled;
        int rightWidth;
        if (AnsiText.Width(rightPlain) <= room)
        {
            var sbRight = new StringBuilder();
            if (acctBadge.Length > 0) sbRight.Append(Dim).Append(acctBadge).Append(Reset);
            sbRight.Append(accent).Append(Bold).Append(model).Append(Reset);
            if (branch.Length > 0) sbRight.Append("  ").Append(accent2).Append("⎇ ").Append(branch).Append(Reset);
            sbRight.Append("  ").Append(Dim).Append("▸ ").Append(cwd).Append(' ').Append(Reset);
            rightStyled = sbRight.ToString();
            rightWidth = AnsiText.Width(rightPlain);
        }
        else
        {
            string trunc = AnsiText.Truncate(rightPlain, Math.Max(0, room));
            rightStyled = $"{Dim}{trunc}{Reset}";
            rightWidth = AnsiText.Width(trunc);
        }
        int gap = Math.Max(1, W - 1 - AnsiText.Width(left) - AnsiText.Width(leftTail) - rightWidth);
        sb.Append($"\x1b[1;1H{accent}{Bold}{left}{Reset}{Dim}{leftTail}{Reset}{new string(' ', gap)}{rightStyled}\x1b[K");

        // ── row 2: gradient divider ──
        sb.Append($"\x1b[2;1H{Gradient(W, theme)}");

        // ── composer layout (decides how tall the prompt box is) ──
        int innerW = W - 6;
        int layoutW = Math.Max(5, innerW - 1);
        string text = _composer.Text;
        var crows = LayoutRows(text, layoutW);
        int visRows = Math.Min(Math.Max(1, crows.Count), MaxComposerRows);
        var (curRow, curCol) = CursorPos(crows, text, _composer.Cursor);
        if (curRow < _composerScroll) _composerScroll = curRow;
        if (curRow >= _composerScroll + visRows) _composerScroll = curRow - visRows + 1;
        _composerScroll = Math.Clamp(_composerScroll, 0, Math.Max(0, crows.Count - visRows));
        _layoutW = layoutW;
        _rows = crows;
        int boxH = visRows + 2; // title row + content rows + bottom border
        int tHeight = Math.Max(2, H - boxH - 3); // keep gap above footer

        // ── transcript ──
        int cw = Math.Max(20, W - 2);
        var all = new List<string>(256);
        foreach (var e in _entries) all.AddRange(LinesFor(e, cw, theme));
        _lastTokenCount = Tokenizer.EstimateHistory(_entries.Select(e => new ChatMessage(e.Kind, e.Text)).ToList());
        int maxTop = Math.Max(0, all.Count - tHeight);
        _lastMaxTop = maxTop;
        int top;
        if (_follow) top = maxTop;
        else
        {
            _topLine = Math.Clamp(_topLine, 0, maxTop);
            top = _topLine;
            if (top >= maxTop) _follow = true;
        }

        int thumbStart = -1, thumbLen = 0;
        if (all.Count > tHeight)
        {
            thumbLen = Math.Max(1, tHeight * tHeight / all.Count);
            thumbStart = (int)((long)top * (tHeight - thumbLen) / Math.Max(1, maxTop));
        }

        for (int i = 0; i < tHeight; i++)
        {
            int idx = top + i;
            string line = idx < all.Count ? all[idx] : "";
            sb.Append($"\x1b[{3 + i};1H{line}{Reset}\x1b[K");
            if (thumbStart >= 0)
            {
                bool inThumb = i >= thumbStart && i < thumbStart + thumbLen;
                sb.Append($"\x1b[{3 + i};{W}H{(inThumb ? accent + "┃" : Dim + "│")}{Reset}");
            }
        }

        // ── prompt box (mode-aware border & glyph) ──
        int boxTop = 3 + tHeight;
        bool isCmdMode = !_busy && text.StartsWith('/');
        bool isShellMode = !_busy && text.StartsWith('!');
        string boxBorder = isShellMode ? Yellow : isCmdMode ? accent2 : accent;

        string title;
        string titleStyle;
        if (_busy)
        {
            long secs = (Stopwatch.GetTimestamp() - _busyStart) / Stopwatch.Frequency;
            title = $" {Spin[_frame % Spin.Length]} {_busyText}… {secs}s · Esc to cancel ";
            titleStyle = Yellow;
        }
        else if (isCmdMode)
        {
            title = " ⌘ Command · Tab complete · Enter run ";
            titleStyle = accent2 + Bold;
        }
        else if (isShellMode)
        {
            title = " $ Shell · !cmd  [two spaces + question] ";
            titleStyle = Yellow + Bold;
        }
        else
        {
            string lineHint = crows.Count > 1 ? $" · {crows.Count} lines" : "";
            title = $" Prompt · @ file · ! shell · / command{lineHint} ";
            titleStyle = Bold;
        }
        int dashes = Math.Max(1, W - 3 - AnsiText.Width(title));
        sb.Append($"\x1b[{boxTop};1H{boxBorder}╭─{Reset}{titleStyle}{title}{Reset}{boxBorder}{new string('─', dashes)}╮{Reset}");

        for (int r = 0; r < visRows; r++)
        {
            int rowIdx = _composerScroll + r;
            int row = boxTop + 1 + r;
            string shown;
            int shownW;
            if (text.Length == 0 && r == 0)
            {
                const string ph = "Ask anything · / commands · @ attach file · Ctrl+K switch model";
                shown = $"{Dim}{AnsiText.Truncate(ph, innerW)}{Reset}";
                shownW = AnsiText.Width(AnsiText.Truncate(ph, innerW));
            }
            else
            {
                string seg = rowIdx < crows.Count ? text.Substring(crows[rowIdx].Start, crows[rowIdx].Len) : "";
                shown = seg;
                shownW = AnsiText.Width(seg);
            }
            string glyph = rowIdx == 0
                ? (isShellMode ? $"{Yellow}{Bold}${Reset}" : isCmdMode ? $"{accent2}{Bold}⌘{Reset}" : $"{accent}{Bold}❯{Reset}")
                : $"{Dim}·{Reset}";
            sb.Append($"\x1b[{row};1H{boxBorder}│{Reset} {glyph} {shown}{new string(' ', Math.Max(0, innerW - shownW))} {boxBorder}│{Reset}");
        }

        sb.Append($"\x1b[{boxTop + boxH - 1};1H{boxBorder}╰{new string('─', W - 2)}╯{Reset}");

        // ── footer ──
        sb.Append(BuildFooter(cfg, W, H, text, accent, accent2));

        // ── floating autocomplete palette (drawn above prompt box when typing /cmd or @file) ──
        var modal = _modal;
        if (modal is null && _composerActive && !_busy)
            RenderCompletionPopup(sb, W, boxTop, text, _composer.Cursor, accent, accent2);

        // ── modal on top ──
        if (modal is not null) modal.Render(sb, W, H, accent);

        // ── cursor ──
        if (modal is not null)
        {
            if (modal.CursorRow > 0) sb.Append($"\x1b[{modal.CursorRow};{modal.CursorCol}H\x1b[?25h");
        }
        else if (_composerActive)
        {
            int cr = boxTop + 1 + (curRow - _composerScroll);
            int cc = Math.Min(W - 1, 5 + curCol);
            sb.Append($"\x1b[{cr};{cc}H\x1b[?25h");
        }

        sb.Append("\x1b[?2026l");
        try
        {
            Out.Write(sb.ToString());
            Out.Flush();
        }
        catch (IOException)
        {
            // Terminal went away while we were painting.
        }
    }

    static void DrawCompactLocked(AppConfig cfg, int W, int H)
    {
        var sb = new StringBuilder(4 * 1024);
        sb.Append("\x1b[?2026h\x1b[?25l");
        if (_forceClear)
        {
            sb.Append("\x1b[2J");
            _forceClear = false;
        }

        string header = _busy ? $"ctv · {_busyText}" : $"ctv · {cfg.Active()?.Model ?? "no account"}";
        string composer = _modal is null
            ? $"❯ {_composer.Text.Replace('\n', ' ')}"
            : "Dialog open · resize for full view";
        string footer = _flash.Length > 0
            ? _flash
            : _modal is null ? "Enter send · Ctrl+C×2 quit" : "Enter select · Esc cancel";

        var rows = new List<string> { CompactLine(header, W) };
        if (H == 2)
        {
            rows.Add(CompactLine(composer, W));
        }
        else if (H >= 3)
        {
            int transcriptRows = H - 3;
            var transcript = new List<string>();
            foreach (var e in _entries)
            {
                string text = e.Kind == "raw" ? string.Join('\n', e.Raw) : e.Text;
                string prefix = e.Kind switch
                {
                    "user" => "You: ",
                    "assistant" => "ctv: ",
                    "tool" => "tool: ",
                    "cmd" => "cmd: ",
                    _ => "",
                };
                foreach (string part in AnsiText.Clean(AnsiText.Strip(text), true).Split('\n'))
                    if (part.Length > 0) transcript.Add(prefix + part);
            }
            int start = Math.Max(0, transcript.Count - transcriptRows);
            for (int i = 0; i < transcriptRows; i++)
            {
                int index = start + i;
                rows.Add(index < transcript.Count ? CompactLine(transcript[index], W) : "");
            }
            rows.Add(CompactLine(composer, W));
            rows.Add(CompactLine(footer, W));
        }

        for (int i = 0; i < rows.Count && i < H; i++)
            sb.Append($"\x1b[{i + 1};1H{rows[i]}\x1b[K");
        sb.Append("\x1b[?2026l");
        try
        {
            Out.Write(sb.ToString());
            Out.Flush();
        }
        catch (IOException)
        {
            // Terminal went away while we were painting.
        }
    }

    internal static string CompactLine(string? text, int width)
    {
        if (width <= 0) return "";
        string plain = AnsiText.Clean(AnsiText.Strip(text ?? ""), false);
        return AnsiText.Truncate(plain, width);
    }

    static void RenderCompletionPopup(StringBuilder sb, int W, int boxTop, string text, int cursor, string accent, string accent2)
    {
        bool isSlash = text.StartsWith('/') && !text.Contains(' ') && !text.Contains('\n');
        List<(string Item, string Desc)> items = new();

        if (isSlash)
        {
            foreach (var cmd in Commands.Names)
            {
                if (cmd.StartsWith(text, StringComparison.OrdinalIgnoreCase))
                    items.Add((cmd, Commands.Describe(cmd)));
            }
            foreach (var ext in Extensions.GetAllCommands())
            {
                var slashExt = "/" + ext.Name;
                if (slashExt.StartsWith(text, StringComparison.OrdinalIgnoreCase) &&
                    !items.Any(x => string.Equals(x.Item, slashExt, StringComparison.OrdinalIgnoreCase)))
                {
                    items.Add((slashExt, string.IsNullOrWhiteSpace(ext.Description) ? ext.ShellCommand : ext.Description));
                }
            }
        }
        else
        {
            int at = text.Length == 0 ? -1 : text.LastIndexOf('@', Math.Max(0, cursor - 1));
            if (at >= 0 && at < cursor && (at == 0 || char.IsWhiteSpace(text[at - 1])))
            {
                string partial = text.Substring(at + 1, cursor - at - 1);
                if (!partial.Any(char.IsWhiteSpace) && partial.Length > 0)
                {
                    foreach (var pm in PathMatches(partial).Take(8))
                        items.Add((pm, pm.EndsWith('/') ? "folder" : "file"));
                }
            }
        }

        if (items.Count == 0) return;

        int maxRows = Math.Min(items.Count, Math.Min(7, Math.Max(1, boxTop - 5)));
        if (maxRows <= 0) return;

        int selIdx = 0;
        if (_activeTabPick.Length > 0)
        {
            int found = items.FindIndex(x => string.Equals(x.Item, _activeTabPick, StringComparison.OrdinalIgnoreCase));
            if (found >= 0) selIdx = found;
        }
        int startIdx = Math.Clamp(selIdx - maxRows / 2, 0, Math.Max(0, items.Count - maxRows));

        int popW = Math.Clamp(68, 34, Math.Max(34, W - 6));
        int innerW = popW - 4;
        int popH = maxRows + 2;
        int topRow = Math.Max(3, boxTop - popH);
        int col = 3;
        _completionPopupVisible = true;
        _completionPopupTop = topRow;
        _completionPopupLeft = col;
        _completionPopupWidth = popW;
        _completionPopupStart = startIdx;
        _completionPopupRows = maxRows;
        _completionPopupItems = items.Select(x => x.Item).ToList();

        string hdr = isSlash
            ? $" Commands ({items.Count}) · Tab / Shift+Tab "
            : $" Files ({items.Count}) · Tab to insert ";
        hdr = AnsiText.Truncate(AnsiText.Clean(AnsiText.Strip(hdr), false), Math.Max(1, popW - 5));
        int dashes = Math.Max(1, popW - 3 - AnsiText.Width(hdr));
        sb.Append($"\x1b[{topRow};{col}H{accent2}╭─{Bold}{hdr}{Reset}{accent2}{new string('─', dashes)}╮{Reset}");

        int cmdColW = Math.Clamp(items.Skip(startIdx).Take(maxRows).Max(x => AnsiText.Width(x.Item)) + 2, 10, 22);
        for (int i = 0; i < maxRows; i++)
        {
            var (item, desc) = items[startIdx + i];
            bool active = (startIdx + i) == selIdx;
            string plainItem = AnsiText.Clean(AnsiText.Strip(item), false);
            string leftPart = AnsiText.Truncate(plainItem, cmdColW);
            leftPart += new string(' ', Math.Max(0, cmdColW - AnsiText.Width(leftPart)));

            string plainDesc = AnsiText.Clean(AnsiText.Strip(desc), false);
            int descAvail = Math.Max(4, innerW - 2 - AnsiText.Width(leftPart));
            string descPart = AnsiText.Truncate(plainDesc, descAvail);
            int pad = Math.Max(0, innerW - 2 - AnsiText.Width(leftPart) - AnsiText.Width(descPart));

            string rowContent = active
                ? $"{accent}▸ {Bold}{leftPart}{Reset}{Dim}{descPart}{Reset}{new string(' ', pad)}"
                : $"  {leftPart}{Dim}{descPart}{Reset}{new string(' ', pad)}";
            sb.Append($"\x1b[{topRow + 1 + i};{col}H{accent2}│{Reset} {rowContent} {accent2}│{Reset}");
        }

        sb.Append($"\x1b[{topRow + popH - 1};{col}H{accent2}╰{new string('─', popW - 2)}╯{Reset}");
    }

    static string BuildFooter(AppConfig cfg, int W, int H, string text, string accent, string accent2)
    {
        if (_flash.Length > 0)
        {
            string flash = CompactLine(_flash, Math.Max(1, W - 5));
            return $"\x1b[{H};1H {Yellow}{Bold}✦{Reset} {Yellow}{flash}{Reset}\x1b[K";
        }

        string plain;
        if (!_follow)
            plain = " ↑ scrolled · PgDn or Ctrl+End to jump to bottom";
        else
            plain = " Enter send · Alt+Enter newline · Ctrl+K models · Ctrl+O settings";

        int pendingTodos = Todos.Current.Count(t => !t.IsDone);
        string todoPlain = pendingTodos > 0 ? $"☐ {pendingTodos} todo{(pendingTodos == 1 ? "" : "s")}" : "";
        string autoPlain = cfg.AutoApprove ? "⚡ auto-approve" : "🛡 gated";
        string ctxPlain = cfg.MaxContextTokens > 0
            ? $"ctx {Tokenizer.Format(_lastTokenCount)}/{Tokenizer.Format(cfg.MaxContextTokens)}"
            : $"ctx {Tokenizer.Format(_lastTokenCount)}";

        var segsPlain = new List<string> { autoPlain };
        if (todoPlain.Length > 0) segsPlain.Add(todoPlain);
        segsPlain.Add(ctxPlain);

        string rightPlain = string.Join("  ·  ", segsPlain);
        int rightW = AnsiText.Width(rightPlain);

        string ctxColor = cfg.MaxContextTokens > 0 && _lastTokenCount > cfg.MaxContextTokens * 85 / 100
            ? Yellow
            : Dim;
        var sbRight = new StringBuilder();
        sbRight.Append(cfg.AutoApprove ? Green : Dim).Append(autoPlain).Append(Reset);
        if (todoPlain.Length > 0)
            sbRight.Append(Dim).Append("  ·  ").Append(Reset).Append(accent2).Append(todoPlain).Append(Reset);
        sbRight.Append(Dim).Append("  ·  ").Append(Reset).Append(ctxColor).Append(ctxPlain).Append(Reset);
        string rightStyled = sbRight.ToString();

        int avail = W - 1 - rightW - 2;
        if (avail < 12)
        {
            rightStyled = "";
            rightW = 0;
            avail = W - 2;
        }
        plain = AnsiText.Truncate(plain, avail);
        int pad = Math.Max(1, W - 1 - AnsiText.Width(plain) - rightW - 1);
        return $"\x1b[{H};1H{Dim}{plain}{Reset}{new string(' ', pad)}{rightStyled}\x1b[K";
    }
}
