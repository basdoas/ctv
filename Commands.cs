using Spectre.Console;

namespace Ctv;

public static class Commands
{
    static string? _pendingPrompt;

    /// <summary>Returns and clears any AI prompt queued by an extension command with SendToAi.</summary>
    public static string? ConsumePendingPrompt()
    {
        var p = _pendingPrompt;
        _pendingPrompt = null;
        return p;
    }

    /// <summary>Every slash command (used for Tab completion and the footer hints).</summary>
    public static readonly string[] Names =
    {
        "/help", "/login", "/logout", "/signout", "/provider", "/model", "/theme", "/system", "/config", "/permissions",
        "/trust", "/todos", "/memories", "/mcp", "/skills", "/extensions", "/marketplace",
        "/save", "/load", "/sessions", "/delete-session", "/questions", "/artifacts", "/auth",
        "/settings", "/update", "/clear", "/quit", "/vibe", "/easter",
    };

    /// <summary>
    /// Handles a slash command. Returns false when the app should quit.
    /// Output printed here is captured into the transcript; prompts are native dialogs
    /// (they throw OperationCanceledException when the user presses Esc).
    /// </summary>
    public static bool Handle(string line, AppConfig cfg, List<ChatMessage> history)
    {
        var parts = line.Split(' ', 2, StringSplitOptions.TrimEntries);
        var cmd = parts[0].ToLowerInvariant();
        var arg = parts.Length > 1 ? parts[1] : "";

        switch (cmd)
        {
            case "/quit":
            case "/exit":
                return false;

            case "/help":
                ShowHelp();
                break;

            case "/login":
                AddProvider(cfg);
                break;

            case "/provider":
                SwitchProvider(cfg);
                break;

            case "/model":
                {
                    var p = cfg.Active();
                    if (p is null) { AnsiConsole.MarkupLine("[red]No provider yet.[/] Use /login"); break; }
                    if (arg.Length > 0)
                    {
                        p.Model = arg;
                        ConfigStore.Save(cfg);
                        AnsiConsole.MarkupLine($"Model set to [bold]{Markup.Escape(p.Model)}[/]");
                    }
                    else PickModel(p, cfg);
                    break;
                }

            case "/theme":
                {
                    var name = Ui.Choose("Theme", Ui.Themes.Select(x => x.Name));
                    if (name == cfg.Theme) break;
                    // Live preview: render banner with new theme before saving
                    var preview = cfg.Theme;
                    cfg.Theme = name;
                    VibeScreen.RedrawScreen(cfg);
                    AnsiConsole.MarkupLine($"Previewing theme [bold]{Markup.Escape(name)}[/] · Enter confirm · Esc cancel");
                    var confirm = Ui.Choose("Keep this theme?", new[] { "Yes", "No" });
                    if (confirm == "Yes")
                    {
                        ConfigStore.Save(cfg);
                        AnsiConsole.MarkupLine($"Theme set to [bold]{Markup.Escape(name)}[/]");
                    }
                    else
                    {
                        cfg.Theme = preview;
                        VibeScreen.RedrawScreen(cfg);
                        AnsiConsole.MarkupLine("[dim]Theme unchanged.[/]");
                    }
                    break;
                }

            case "/system":
                cfg.SystemPrompt = Ui.Ask("System prompt", cfg.SystemPrompt);
                ConfigStore.Save(cfg);
                AnsiConsole.MarkupLine("[dim]System prompt updated.[/]");
                break;

            case "/config":
                ShowConfig(cfg);
                break;

            case "/clear":
                history.Clear();
                SafetyGate.ClearSession();
                break;

            case "/settings":
            case "/prefs":
            case "/preferences":
                ShowSettings(cfg);
                break;

            case "/update":
                {
                    var r = Ui.Busy("checking for updates",
                        () => Updater.CheckAndApplyAsync(cfg, manual: true, CancellationToken.None).GetAwaiter().GetResult());
                    AnsiConsole.MarkupLine(r.Updated
                        ? $"[green]{Markup.Escape(r.Message)}[/]"
                        : Markup.Escape(r.Message));
                    break;
                }

            case "/permissions":
                ShowPermissions(cfg);
                break;

            case "/save":
                {
                    if (string.IsNullOrWhiteSpace(arg))
                    {
                        AnsiConsole.MarkupLine("[red]Usage:[/] /save <name>");
                        break;
                    }
                    Sessions.Save(arg, history);
                    Todos.Save(arg);
                    Questions.Save(arg);
                    AnsiConsole.MarkupLine($"[green]Saved session '{Markup.Escape(arg)}' ({history.Count} messages).[/]");
                    break;
                }

            case "/load":
                {
                    if (string.IsNullOrWhiteSpace(arg))
                    {
                        AnsiConsole.MarkupLine("[red]Usage:[/] /load <name>");
                        break;
                    }
                    var loaded = Sessions.Load(arg);
                    if (loaded is null)
                    {
                        AnsiConsole.MarkupLine($"[yellow]Session '{Markup.Escape(arg)}' not found.[/]");
                        break;
                    }
                    history.Clear();
                    foreach (var m in loaded) history.Add(m);
                    Todos.Load(arg);
                    Questions.Load(arg);
                    AnsiConsole.MarkupLine($"[green]Loaded session '{Markup.Escape(arg)}' ({history.Count} messages).[/]");
                    break;
                }

            case "/sessions":
                {
                    var list = Sessions.List();
                    if (list.Count == 0)
                    {
                        AnsiConsole.MarkupLine("[dim]No saved sessions.[/]");
                        break;
                    }
                    var st = new Table().RoundedBorder().AddColumn("name").AddColumn("messages");
                    foreach (var sessionName in list)
                    {
                        var loaded = Sessions.Load(sessionName);
                        st.AddRow(Markup.Escape(sessionName), loaded?.Count.ToString() ?? "0");
                    }
                    AnsiConsole.Write(st);
                    break;
                }

            case "/delete-session":
            case "/rm-session":
                {
                    if (string.IsNullOrWhiteSpace(arg))
                    {
                        AnsiConsole.MarkupLine("[red]Usage:[/] /delete-session <name>");
                        break;
                    }
                    Sessions.Delete(arg);
                    AnsiConsole.MarkupLine($"[dim]Deleted session '{Markup.Escape(arg)}'.[/]");
                    break;
                }

            case "/logout":
            case "/signout":
                {
                    if (string.IsNullOrWhiteSpace(arg))
                    {
                        Auth.InteractiveSignOut(cfg);
                    }
                    else if (Auth.SignOut(cfg, arg.Trim()))
                    {
                        AnsiConsole.MarkupLine($"[dim]Signed out from '{Markup.Escape(arg.Trim())}'.[/]");
                    }
                    else
                    {
                        AnsiConsole.MarkupLine($"[yellow]No stored API key found for '{Markup.Escape(arg.Trim())}'.[/]");
                    }
                    break;
                }

            case "/memories":
                HandleMemories(arg);
                break;

            case "/todos":
            case "/todo":
                HandleTodos(arg);
                break;

            case "/mcp":
                HandleMcp(arg, cfg);
                break;

            case "/trust":
                HandleTrust(arg);
                break;

            case "/skills":
                HandleSkills(arg);
                break;

            case "/extensions":
                {
                    var cmds = Extensions.GetAllCommands();
                    if (cmds.Count == 0)
                    {
                        AnsiConsole.MarkupLine("[dim]No extensions installed. Add JSON manifests to ~/.config/ctv/extensions/[/]");
                        break;
                    }
                    var t = new Table().RoundedBorder().AddColumn("command").AddColumn("description").AddColumn("shell command");
                    foreach (var c in cmds)
                        t.AddRow(Markup.Escape(c.Name), Markup.Escape(c.Description), Markup.Escape(c.ShellCommand));
                    AnsiConsole.Write(t);
                    break;
                }

            case "/auth":
                {
                    var statuses = Auth.StatusAll(cfg);
                    if (statuses.Count == 0)
                    {
                        AnsiConsole.MarkupLine("[dim]No providers configured.[/]");
                        break;
                    }
                    var t = new Table().RoundedBorder().AddColumn("provider").AddColumn("kind").AddColumn("state").AddColumn("key source");
                    foreach (var s in statuses)
                    {
                        string state = s.State switch
                        {
                            AuthStateKind.Authenticated => "[green]authenticated[/]",
                            AuthStateKind.FromEnvironment => "[green]from env[/]",
                            _ => "[red]not configured[/]",
                        };
                        t.AddRow(Markup.Escape(s.ProviderName), s.Kind, state, Markup.Escape(s.KeySource ?? "-"));
                    }
                    AnsiConsole.Write(t);
                    break;
                }

            case "/artifacts":
                {
                    var blocks = CodeBlocks.Last;
                    if (blocks.Count == 0)
                    {
                        AnsiConsole.MarkupLine("[dim]No code blocks in the last response.[/]");
                        break;
                    }

                    var artifactBlocks = blocks.Select(b => (b.Language, b.Code)).ToList();
                    var modal = new VibeScreen.ArtifactModal(artifactBlocks);
                    VibeScreen.RunModal(modal);

                    if (!modal.Cancelled && modal.Result.Length > 0)
                    {
                        bool copied = Platform.SetClipboard(modal.Result);
                        if (copied)
                            AnsiConsole.MarkupLine($"[green]Artifact {modal.SelectedIndex + 1} copied to clipboard ({modal.Result.Length} chars).[/]");
                        else
                            AnsiConsole.MarkupLine($"[yellow]Artifact {modal.SelectedIndex + 1} selected ({modal.Result.Length} chars), but clipboard tool is unavailable.[/]");
                    }
                    break;
                }

            case "/marketplace":
                {
                    if (arg.Length == 0)
                    {
                        var t = new Table().RoundedBorder().AddColumn("command").AddColumn("what it does");
                        t.AddRow("/marketplace add <name> <url>", "Register a marketplace (git URL or local path)");
                        t.AddRow("/marketplace list", "List registered marketplaces");
                        t.AddRow("/marketplace browse", "Browse plugins from all marketplaces");
                        t.AddRow("/marketplace install <plugin>@<marketplace>", "Install a plugin (adds MCP servers, commands, and skills)");
                        t.AddRow("/marketplace remove <name>", "Remove a marketplace");
                        AnsiConsole.Write(t);
                        AnsiConsole.MarkupLine("[dim]Marketplaces are compatible with Claude Code's marketplace.json format[/]");
                        break;
                    }

                    var sub = arg.Split(' ', 2)[0].ToLowerInvariant();
                    var subArg = arg.Length > sub.Length + 1 ? arg[(sub.Length + 1)..] : "";

                    if (sub == "add")
                    {
                        var addParts = subArg.Split(' ', 2);
                        if (addParts.Length < 2)
                        {
                            AnsiConsole.MarkupLine("[red]Usage:[/] /marketplace add <name> <url>");
                            break;
                        }
                        var ok = MarketplaceManager.Add(addParts[0], addParts[1]);
                        var mpName = Markup.Escape(addParts[0]);
                        AnsiConsole.MarkupLine(ok ? $"[green]Marketplace '{mpName}' added.[/]" : $"[red]Failed to add marketplace '{mpName}'.[/]");
                    }
                    else if (sub == "list")
                    {
                        var list = MarketplaceManager.List();
                        if (list.Count == 0)
                        {
                            AnsiConsole.MarkupLine("[dim]No marketplaces registered.[/]");
                            break;
                        }
                        var t = new Table().RoundedBorder().AddColumn("name").AddColumn("url").AddColumn("enabled");
                        foreach (var m in list)
                            t.AddRow(Markup.Escape(m.Name), Markup.Escape(m.Url), m.Enabled ? "[green]yes[/]" : "[dim]no[/]");
                        AnsiConsole.Write(t);
                    }
                    else if (sub == "browse")
                    {
                        var plugins = MarketplaceManager.BrowseAll();
                        if (plugins.Count == 0)
                        {
                            AnsiConsole.MarkupLine("[dim]No plugins found in marketplaces.[/]");
                            break;
                        }
                        var t = new Table().RoundedBorder().AddColumn("plugin").AddColumn("version").AddColumn("category").AddColumn("description");
                        foreach (var p in plugins)
                            t.AddRow(Markup.Escape(p.Name), Markup.Escape(p.Version), Markup.Escape(p.Category), Markup.Escape(p.Description));
                        AnsiConsole.Write(t);
                        AnsiConsole.MarkupLine("[dim]Install with: /marketplace install <plugin>@<marketplace>[/]");
                    }
                    else if (sub == "install")
                    {
                        var installParts = subArg.Split('@', 2);
                        if (installParts.Length < 2)
                        {
                            AnsiConsole.MarkupLine("[red]Usage:[/] /marketplace install <plugin>@<marketplace>");
                            break;
                        }
                        var ok = MarketplaceManager.Install(installParts[0], installParts[1], cfg);
                        var pluginName = Markup.Escape(installParts[0]);
                        var mpName = Markup.Escape(installParts[1]);
                        AnsiConsole.MarkupLine(ok ? $"[green]Plugin '{pluginName}' installed from '{mpName}'.[/]" : $"[red]Failed to install '{pluginName}' from '{mpName}'.[/]");
                    }
                    else if (sub == "remove")
                    {
                        var ok = MarketplaceManager.Remove(subArg.Trim());
                        AnsiConsole.MarkupLine(ok ? $"[green]Marketplace '{subArg.Trim()}' removed.[/]" : $"[red]Marketplace '{subArg.Trim()}' not found.[/]");
                    }
                    else
                    {
                        AnsiConsole.MarkupLine($"[yellow]Unknown subcommand:[/] {sub}");
                    }
                    break;
                }

            default:
                if (EasterEggs.TryHandle(line, out var egg) && egg is not null)
                {
                    AnsiConsole.Markup(egg);
                    if (!egg.EndsWith('\n')) AnsiConsole.WriteLine();
                    break;
                }
                var extName = cmd.TrimStart('/');
                var extCmd = Extensions.GetAllCommands()
                    .FirstOrDefault(c => string.Equals(c.Name, extName, StringComparison.OrdinalIgnoreCase));
                if (extCmd is not null && !string.IsNullOrWhiteSpace(extCmd.ShellCommand))
                {
                    var fullShell = string.IsNullOrWhiteSpace(arg) ? extCmd.ShellCommand : $"{extCmd.ShellCommand} {arg}";
                    var (allowed, exitCode, output) = ToolRunner.ExecuteCommandAsync(fullShell, cfg, CancellationToken.None).GetAwaiter().GetResult();
                    if (allowed)
                    {
                        AnsiConsole.MarkupLine($"[dim]Extension '{Markup.Escape(extCmd.Name)}' exited with code {exitCode}.[/]");
                        var sendFlag = extCmd.SendToAi?.Trim();
                        if (!string.IsNullOrEmpty(sendFlag) &&
                            !sendFlag.Equals("false", StringComparison.OrdinalIgnoreCase) &&
                            !sendFlag.Equals("0", StringComparison.Ordinal) &&
                            !sendFlag.Equals("no", StringComparison.OrdinalIgnoreCase))
                        {
                            bool isBoolTrue = sendFlag.Equals("true", StringComparison.OrdinalIgnoreCase) ||
                                              sendFlag.Equals("1", StringComparison.Ordinal) ||
                                              sendFlag.Equals("yes", StringComparison.OrdinalIgnoreCase);
                            var instruction = isBoolTrue
                                ? "Please review this extension command output and respond concisely."
                                : sendFlag;
                            _pendingPrompt =
                                $"Extension command `/{extCmd.Name}` ran `{fullShell}` (exit code {exitCode}):\n```\n{output.TrimEnd()}\n```\n\n{instruction}";
                        }
                    }
                    break;
                }
                AnsiConsole.MarkupLine($"[yellow]Unknown command[/] {Markup.Escape(cmd)} - try /help");
                break;
        }
        return true;
    }

    static void ShowHelp()
    {
        var t = new Table().RoundedBorder().AddColumn("command").AddColumn("what it does");
        t.AddRow("/login", "add or update a provider (OpenAI, Claude, Gemini, NVIDIA, Mistral, Ollama, custom...)");
        t.AddRow("/logout [[id]]", "clear stored API key for a provider (or pick interactively)");
        t.AddRow("/auth", "show authentication status for all configured providers");
        t.AddRow("/provider", "switch the active provider");
        t.AddRow("/model [[name]]", "browse the provider's models, or set one directly: /model name");
        t.AddRow("/theme", "pick a color theme");
        t.AddRow("/system", "edit the system prompt");
        t.AddRow("/config", "show config file, version, and configured providers");
        t.AddRow("/settings", "settings & preferences menu (theme, step limit, auto-approve, auto-update, model...)");
        t.AddRow("/update", "check for a new ctv version and install it now");
        t.AddRow("/permissions", "view and manage the safety allow-list");
        t.AddRow("/trust [[add|remove|clear]]", "manage trusted directories outside the working folder");
        t.AddRow("/todos [[add|done|undo|rm|clear]]", "view and manage the session todo list");
        t.AddRow("/memories [[add|rm|clear]]", "view and manage persistent memories injected into prompts");
        t.AddRow("/mcp [[add|remove|toggle|reload]]", "manage Model Context Protocol (MCP) tool servers");
        t.AddRow("/skills [[remove|clear]]", "list or remove installed Agent Skills (SKILL.md)");
        t.AddRow("/extensions", "list custom slash commands from ~/.config/ctv/extensions/");
        t.AddRow("/marketplace", "browse and install MCP servers, commands, and skills");
        t.AddRow("/save <name>", "save the current conversation");
        t.AddRow("/load <name>", "load a saved conversation");
        t.AddRow("/sessions", "list saved conversations");
        t.AddRow("/delete-session <name>", "remove a saved conversation");
        t.AddRow("/questions", "answer questions the AI asked earlier");
        t.AddRow("/artifacts", "browse and copy code blocks from the last assistant response");
        t.AddRow("/clear", "clear the conversation and session permissions");
        t.AddRow("/quit", "exit");
        AnsiConsole.Write(t);
        AnsiConsole.MarkupLine("[dim]@path  attach a file          !command  run a shell command (add two spaces + a question to ask about it)[/]");
        AnsiConsole.MarkupLine("[dim]Alt+Enter  new line · PgUp/PgDn  scroll · Tab  complete · Esc  cancel a running answer · Ctrl+C twice  quit[/]");
    }

    public static void AddProvider(AppConfig cfg)
    {
        const string custom = "Custom (OpenAI-compatible)";
        var choice = Ui.Choose("Choose a provider", Presets.All.Select(x => x.Name).Append(custom));
        var preset = Presets.All.FirstOrDefault(x => x.Name == choice);

        var pc = new ProviderConfig();
        if (preset is null)
        {
            pc.Id = Ui.Ask("Short id (e.g. mylab)");
            pc.Name = pc.Id;
            pc.Kind = "openai";
            pc.BaseUrl = Ui.Ask("Base URL (e.g. http://localhost:8000/v1)");
            pc.Model = Ui.Ask("Model");
        }
        else
        {
            pc.Id = preset.Id;
            pc.Name = preset.Name;
            pc.Kind = preset.Kind;
            pc.BaseUrl = preset.BaseUrl;
            pc.Model = Ui.Ask("Model", preset.Model);
        }

        if (preset is null || preset.KeyEnv is not null)
        {
            var env = preset?.KeyEnv;
            if (env is not null && !string.IsNullOrEmpty(Environment.GetEnvironmentVariable(env)))
            {
                AnsiConsole.MarkupLine($"[green]Found ${env} in your environment - using it.[/]");
                pc.ApiKey = "env:" + env;
            }
            else
            {
                pc.ApiKey = Ui.Ask("API key (or env:VAR_NAME)", secret: true, allowEmpty: true);
            }
        }

        cfg.Providers.RemoveAll(x => x.Id == pc.Id);
        cfg.Providers.Add(pc);
        cfg.ActiveProvider = pc.Id;
        ConfigStore.Save(cfg);
        AnsiConsole.MarkupLine($"[green]Saved.[/] Active provider: [bold]{Markup.Escape(pc.Name)}[/] / {Markup.Escape(pc.Model)}");
        AnsiConsole.MarkupLine("[dim]tip: /model lists the models your provider currently offers[/]");
    }

    static void PickModel(ProviderConfig p, AppConfig cfg)
    {
        List<string> models;
        try
        {
            models = Ui.Busy("fetching models", () => Providers.ListModelsAsync(p).GetAwaiter().GetResult());
        }
        catch (Exception ex)
        {
            var msg = ex.Message.Length > 200 ? ex.Message[..200] + "…" : ex.Message;
            AnsiConsole.MarkupLine($"[yellow]Couldn't list models:[/] {Markup.Escape(msg)}");
            models = new List<string>();
        }

        string chosen = models.Count == 0
            ? Ui.Ask("Model", p.Model)
            : Ui.Choose($"Model for {p.Name}", models);

        p.Model = chosen;
        ConfigStore.Save(cfg);
        AnsiConsole.MarkupLine($"Model set to [bold]{Markup.Escape(p.Model)}[/]");
    }

    static void SwitchProvider(AppConfig cfg)
    {
        const string add = "+ add a provider";
        if (cfg.Providers.Count == 0) { AddProvider(cfg); return; }
        var choice = Ui.Choose("Active provider", cfg.Providers.Select(p => p.Name).Append(add));
        if (choice == add) { AddProvider(cfg); return; }
        cfg.ActiveProvider = cfg.Providers.First(p => p.Name == choice).Id;
        ConfigStore.Save(cfg);
        AnsiConsole.MarkupLine($"Active provider: [bold]{Markup.Escape(choice)}[/]");
    }

    static void ShowConfig(AppConfig cfg)
    {
        AnsiConsole.MarkupLine($"[dim]{Markup.Escape(ConfigStore.FilePath)}[/]");
        var t = new Table().RoundedBorder()
            .AddColumn("").AddColumn("provider").AddColumn("kind").AddColumn("model").AddColumn("key");
        var active = cfg.Active();
        foreach (var p in cfg.Providers)
        {
            string key = p.ApiKey.StartsWith("env:", StringComparison.Ordinal) ? p.ApiKey
                : p.ApiKey.Length == 0 ? "none"
                : "set";
            t.AddRow(p == active ? "●" : "", Markup.Escape(p.Name), p.Kind, Markup.Escape(p.Model), Markup.Escape(key));
        }
        AnsiConsole.Write(t);
        AnsiConsole.MarkupLine($"theme: [bold]{Markup.Escape(cfg.Theme)}[/]");
        AnsiConsole.MarkupLine($"version: [bold]{Updater.CurrentVersion}[/]");
    }

    // ── settings & preferences ──────────────────────────────────────────────────────────────────
    static string StepsText(int steps) => steps <= 0 ? "off (unlimited)" : steps.ToString();

    /// <summary>The /settings menu: stays open after every change so several things can be adjusted in one go.</summary>
    static void ShowSettings(AppConfig cfg)
    {
        if (!VibeScreen.Active)
        {
            AnsiConsole.MarkupLine("[yellow]The settings menu needs the full-screen UI.[/]");
            return;
        }

        int selected = 0;
        while (true)
        {
            var active = cfg.Active();
            var items = new List<VibeScreen.MenuItem>
            {
                new("Provider", active?.Name ?? "none", "The service your messages are sent to. Add more with /login."),
                new("Model", active?.Model ?? "-", "Browse the models your provider offers, or type a model name."),
                new("Theme", cfg.Theme, "Colors of the banner, borders and accents. You can preview a theme before keeping it."),
                new("Max agent steps", StepsText(cfg.MaxSteps), "How many tool rounds the agent may run for one message before it pauses and waits for you. The agent is told this number and its progress. Default: 8."),
                new("Temperature", FormatTemp(cfg), "Sampling randomness (0.0-2.0). Lower = more deterministic. Higher = more creative."),
                new("Top P", FormatTopP(cfg), "Nucleus sampling (0.0-1.0). Limits token selection to top probability mass."),
                new("Max tokens", FormatMaxTokens(cfg), "Maximum tokens to generate per response."),
                new("Auto-approve", cfg.AutoApprove ? "on" : "off", "When on, file edits, shell commands and git actions run without asking. Only turn it on if you trust the model and the folder."),
                new("Auto-update", cfg.AutoUpdate ? "on" : "off", "Check GitHub for a new ctv release once a day and install it in the background. Takes effect the next time you start ctv."),
                new("Allow-list", $"{cfg.AllowedActions.Count} saved", "Actions you chose to always allow. Review or remove them here."),
                new("System prompt", AnsiText.Truncate(cfg.SystemPrompt.Replace('\n', ' '), 30), "Instructions that shape how the assistant behaves in every conversation."),
                new("Config file", Path.GetFileName(ConfigStore.FilePath), "Where these settings are stored: " + ConfigStore.FilePath),
                new("Reset preferences", "", "Restore the theme, step limit and system prompt to their defaults. Providers, keys and the allow-list are kept."),
            };

            int? pick = VibeScreen.Menu("Settings & preferences", items, selected);
            if (pick is null) return;
            selected = pick.Value;

            try
            {
                ApplySetting(items[selected].Label, cfg);
            }
            catch (OperationCanceledException)
            {
                // Esc inside a sub-dialog: just go back to the menu.
            }
        }
    }

    static void ApplySetting(string label, AppConfig cfg)
    {
        switch (label)
        {
            case "Provider":
                SwitchProvider(cfg);
                break;

            case "Model":
                {
                    var p = cfg.Active();
                    if (p is null) VibeScreen.Flash("Add a provider first (/login)");
                    else PickModel(p, cfg);
                    break;
                }

            case "Temperature":
                SetTemperature(cfg);
                break;

            case "Top P":
                SetTopP(cfg);
                break;

            case "Max tokens":
                SetMaxTokens(cfg);
                break;

            case "Theme":
                {
                    var name = Ui.Choose("Theme", Ui.Themes.Select(x => x.Name));
                    if (name == cfg.Theme) break;

                    var previous = cfg.Theme;
                    cfg.Theme = name;
                    VibeScreen.RedrawScreen(cfg); // live preview: borders and accents change right away
                    bool keep = false;
                    try
                    {
                        keep = Ui.Choose($"Keep the {name} theme?", new[] { "Yes, keep it", "No, go back" })
                            .StartsWith("Yes", StringComparison.Ordinal);
                    }
                    finally
                    {
                        if (keep)
                        {
                            ConfigStore.Save(cfg);
                            VibeScreen.Flash($"Theme: {name}");
                        }
                        else
                        {
                            cfg.Theme = previous;
                            VibeScreen.RedrawScreen(cfg);
                        }
                    }
                    break;
                }

            case "Max agent steps":
                SetMaxSteps(cfg);
                break;

            case "Auto-approve":
                {
                    if (cfg.AutoApprove)
                    {
                        SafetyGate.DisableAutoApprove(cfg);
                        VibeScreen.Flash("Auto-approve is off");
                    }
                    else
                    {
                        var ok = Ui.Choose("Let the agent run commands and edit files without asking?",
                            new[] { "No, keep asking", "Yes, turn auto-approve on" });
                        if (ok.StartsWith("Yes", StringComparison.Ordinal))
                        {
                            cfg.AutoApprove = true;
                            ConfigStore.Save(cfg);
                            VibeScreen.Flash("Auto-approve is on");
                        }
                    }
                    break;
                }

            case "Auto-update":
                cfg.AutoUpdate = !cfg.AutoUpdate;
                ConfigStore.Save(cfg);
                VibeScreen.Flash(cfg.AutoUpdate ? "Auto-update is on" : "Auto-update is off");
                break;

            case "Allow-list":
                ManageAllowList(cfg);
                break;

            case "System prompt":
                cfg.SystemPrompt = Ui.Ask("System prompt", cfg.SystemPrompt);
                ConfigStore.Save(cfg);
                VibeScreen.Flash("System prompt updated");
                break;

            case "Config file":
                VibeScreen.Flash(ConfigStore.FilePath, 6000);
                break;

            case "Reset preferences":
                {
                    var sure = Ui.Choose("Reset theme, step limit and system prompt to their defaults?",
                        new[] { "No, keep my settings", "Yes, reset" });
                    if (sure.StartsWith("Yes", StringComparison.Ordinal))
                    {
                        var defaults = new AppConfig();
                        cfg.Theme = defaults.Theme;
                        cfg.MaxSteps = defaults.MaxSteps;
                        cfg.SystemPrompt = defaults.SystemPrompt;
                        ConfigStore.Save(cfg);
                        VibeScreen.RedrawScreen(cfg);
                        VibeScreen.Flash("Preferences reset to defaults");
                    }
                    break;
                }
        }
    }

    static void SetMaxSteps(AppConfig cfg)
    {
        const string off = "Off (no limit)";
        const string custom = "Custom number…";
        string current = cfg.MaxSteps <= 0 ? off : cfg.MaxSteps.ToString();
        var choice = Ui.Choose($"Max agent steps per message (now: {current})",
            new[] { "4", "8 (default)", "16", "32", "64", off, custom });

        int value;
        if (choice == off)
        {
            value = 0;
        }
        else if (choice == custom)
        {
            while (true)
            {
                var text = Ui.Ask("Max steps (1-1000, or 0 for no limit)", cfg.MaxSteps.ToString());
                if (int.TryParse(text, out var n) && n >= 0 && n <= 1000)
                {
                    value = n;
                    break;
                }
                VibeScreen.Flash("Enter a whole number from 0 to 1000");
            }
        }
        else
        {
            value = int.Parse(choice.Split(' ')[0]);
        }

        cfg.MaxSteps = value;
        ConfigStore.Save(cfg);
        VibeScreen.Flash(value == 0 ? "Step limit is off" : $"Step limit: {value} per message");
    }

    // ── model parameter formatting helpers ───────────────────────────────
    static string FormatTemp(AppConfig cfg)
    {
        var p = cfg.Active();
        if (p is null || !p.Temperature.HasValue) return "default";
        return p.Temperature.Value.ToString("0.##");
    }

    static string FormatTopP(AppConfig cfg)
    {
        var p = cfg.Active();
        if (p is null || !p.TopP.HasValue) return "default";
        return p.TopP.Value.ToString("0.##");
    }

    static string FormatMaxTokens(AppConfig cfg)
    {
        var p = cfg.Active();
        if (p is null || !p.MaxTokens.HasValue) return "default";
        return p.MaxTokens.Value.ToString();
    }

    static void SetTemperature(AppConfig cfg)
    {
        var p = cfg.Active();
        if (p is null) { VibeScreen.Flash("Add a provider first (/login)"); return; }
        var text = Ui.Ask("Temperature (0.0-2.0, or blank for default)", p.Temperature?.ToString("0.##") ?? "");
        if (string.IsNullOrWhiteSpace(text)) { p.Temperature = null; }
        else if (double.TryParse(text, out var v) && v >= 0 && v <= 2) { p.Temperature = v; }
        else { VibeScreen.Flash("Enter a number from 0.0 to 2.0"); return; }
        ConfigStore.Save(cfg);
        VibeScreen.Flash($"Temperature: {p.Temperature?.ToString("0.##") ?? "default"}");
    }

    static void SetTopP(AppConfig cfg)
    {
        var p = cfg.Active();
        if (p is null) { VibeScreen.Flash("Add a provider first (/login)"); return; }
        var text = Ui.Ask("Top P (0.0-1.0, or blank for default)", p.TopP?.ToString("0.##") ?? "");
        if (string.IsNullOrWhiteSpace(text)) { p.TopP = null; }
        else if (double.TryParse(text, out var v) && v >= 0 && v <= 1) { p.TopP = v; }
        else { VibeScreen.Flash("Enter a number from 0.0 to 1.0"); return; }
        ConfigStore.Save(cfg);
        VibeScreen.Flash($"Top P: {p.TopP?.ToString("0.##") ?? "default"}");
    }

    static void SetMaxTokens(AppConfig cfg)
    {
        var p = cfg.Active();
        if (p is null) { VibeScreen.Flash("Add a provider first (/login)"); return; }
        var text = Ui.Ask("Max tokens (blank for default)", p.MaxTokens?.ToString() ?? "");
        if (string.IsNullOrWhiteSpace(text)) { p.MaxTokens = null; }
        else if (int.TryParse(text, out var v) && v > 0) { p.MaxTokens = v; }
        else { VibeScreen.Flash("Enter a positive integer"); return; }
        ConfigStore.Save(cfg);
        VibeScreen.Flash($"Max tokens: {p.MaxTokens ?? 0}");
    }

    static void ManageAllowList(AppConfig cfg)
    {
        if (cfg.AllowedActions.Count == 0)
        {
            VibeScreen.Flash("The allow-list is empty");
            return;
        }

        const string clearAll = "Clear the whole allow-list";
        const string back = "Back";
        var options = cfg.AllowedActions.ToList();
        options.Add(clearAll);
        options.Add(back);

        var pick = Ui.Choose("Allow-list · choose an entry to remove", options);
        if (pick == back) return;
        if (pick == clearAll)
        {
            cfg.AllowedActions.Clear();
            ConfigStore.Save(cfg);
            VibeScreen.Flash("Allow-list cleared");
            return;
        }

        SafetyGate.RemoveAllowedAction(pick, cfg);
        VibeScreen.Flash($"Removed: {pick}");
    }

    static void ShowPermissions(AppConfig cfg)
    {
        AnsiConsole.MarkupLine($"[bold]Auto-approve:[/] {(cfg.AutoApprove ? "[green]on[/]" : "[dim]off[/]")}");

        if (cfg.AllowedActions.Count == 0)
        {
            AnsiConsole.MarkupLine("[dim]No persistent allow-list entries.[/]");
        }
        else
        {
            var t = new Table().RoundedBorder()
                .AddColumn("#").AddColumn("allowed action");
            for (int i = 0; i < cfg.AllowedActions.Count; i++)
                t.AddRow((i + 1).ToString(), Markup.Escape(cfg.AllowedActions[i]));
            AnsiConsole.Write(t);
        }

        const string toggleAuto = "Toggle auto-approve";
        const string removeEntry = "Remove an allow-list entry";
        const string clearAll = "Clear entire allow-list";
        const string manageTrusted = "Manage trusted folders";
        const string done = "Done";

        var action = Ui.Choose("What would you like to do?", [toggleAuto, removeEntry, clearAll, manageTrusted, done]);

        switch (action)
        {
            case toggleAuto:
                if (cfg.AutoApprove) SafetyGate.DisableAutoApprove(cfg);
                else { cfg.AutoApprove = true; ConfigStore.Save(cfg); }
                AnsiConsole.MarkupLine($"Auto-approve is now [bold]{(cfg.AutoApprove ? "on" : "off")}[/].");
                break;

            case removeEntry when cfg.AllowedActions.Count > 0:
                var pick = Ui.Choose("Remove which entry?", cfg.AllowedActions.ToList());
                SafetyGate.RemoveAllowedAction(pick, cfg);
                AnsiConsole.MarkupLine($"[dim]Removed: {Markup.Escape(pick)}[/]");
                break;

            case removeEntry:
                AnsiConsole.MarkupLine("[dim]Allow-list is already empty.[/]");
                break;

            case clearAll:
                cfg.AllowedActions.Clear();
                ConfigStore.Save(cfg);
                AnsiConsole.MarkupLine("[dim]Allow-list cleared.[/]");
                break;

            case manageTrusted:
                HandleTrust("");
                break;
        }
    }

    static void HandleMemories(string arg)
    {
        var parts = arg.Split(' ', 2, StringSplitOptions.TrimEntries);
        var sub = parts[0].ToLowerInvariant();
        var rest = parts.Length > 1 ? parts[1] : "";

        switch (sub)
        {
            case "":
            case "list":
                {
                    var mems = Memories.Load();
                    if (mems.Count == 0)
                    {
                        AnsiConsole.MarkupLine("[dim]No persistent memories yet. Add one with /memories add <fact>[/]");
                        return;
                    }
                    var t = new Table().RoundedBorder().AddColumn("#").AddColumn("memory");
                    for (int i = 0; i < mems.Count; i++)
                        t.AddRow((i + 1).ToString(), Markup.Escape(mems[i]));
                    AnsiConsole.Write(t);
                    AnsiConsole.MarkupLine("[dim]Manage: /memories add <fact> · /memories rm <#> · /memories clear[/]");
                    return;
                }

            case "add":
                if (string.IsNullOrWhiteSpace(rest))
                {
                    AnsiConsole.MarkupLine("[red]Usage:[/] /memories add <fact>");
                    return;
                }
                Memories.Add(rest.Trim());
                AnsiConsole.MarkupLine($"[green]Saved memory:[/] {Markup.Escape(rest.Trim())}");
                return;

            case "rm":
            case "remove":
            case "del":
                if (!int.TryParse(rest, out var idx) || !Memories.RemoveAt(idx))
                {
                    AnsiConsole.MarkupLine("[red]Usage:[/] /memories rm <#> (see /memories for numbers)");
                    return;
                }
                AnsiConsole.MarkupLine($"[dim]Removed memory #{idx}.[/]");
                return;

            case "clear":
                Memories.Clear();
                AnsiConsole.MarkupLine("[dim]All persistent memories cleared.[/]");
                return;

            default:
                AnsiConsole.MarkupLine("[red]Usage:[/] /memories [[add <fact> | rm <#> | clear]]");
                return;
        }
    }

    static void HandleTodos(string arg)
    {
        var parts = arg.Split(' ', 2, StringSplitOptions.TrimEntries);
        var sub = parts[0].ToLowerInvariant();
        var rest = parts.Length > 1 ? parts[1] : "";

        switch (sub)
        {
            case "":
            case "list":
                {
                    if (Todos.Current.Count == 0)
                    {
                        AnsiConsole.MarkupLine("[dim]No todos in this session. Add one with /todos add <task>[/]");
                        return;
                    }
                    var t = new Table().RoundedBorder().AddColumn("#").AddColumn("status").AddColumn("task");
                    foreach (var item in Todos.Current)
                    {
                        var st = item.IsDone ? "[green]✓ done[/]" : "[yellow]pending[/]";
                        var txt = item.IsDone ? $"[dim]{Markup.Escape(item.Text)}[/]" : Markup.Escape(item.Text);
                        t.AddRow(item.Id.ToString(), st, txt);
                    }
                    AnsiConsole.Write(t);
                    AnsiConsole.MarkupLine("[dim]Manage: /todos add <task> · /todos done <#> · /todos undo <#> · /todos rm <#> · /todos clear[/]");
                    return;
                }

            case "add":
                if (string.IsNullOrWhiteSpace(rest))
                {
                    AnsiConsole.MarkupLine("[red]Usage:[/] /todos add <task>");
                    return;
                }
                Todos.Add(rest.Trim());
                Todos.Save("current");
                AnsiConsole.MarkupLine($"[green]Added todo #{Todos.Current.Last().Id}:[/] {Markup.Escape(rest.Trim())}");
                return;

            case "done":
            case "check":
                if (!int.TryParse(rest, out var checkId) || !Todos.Current.Any(x => x.Id == checkId))
                {
                    AnsiConsole.MarkupLine("[red]Usage:[/] /todos done <id>");
                    return;
                }
                Todos.Check(checkId);
                Todos.Save("current");
                AnsiConsole.MarkupLine($"[green]Marked todo #{checkId} as done.[/]");
                return;

            case "undo":
            case "uncheck":
                if (!int.TryParse(rest, out var uncheckId) || !Todos.Current.Any(x => x.Id == uncheckId))
                {
                    AnsiConsole.MarkupLine("[red]Usage:[/] /todos undo <id>");
                    return;
                }
                Todos.Uncheck(uncheckId);
                Todos.Save("current");
                AnsiConsole.MarkupLine($"[dim]Marked todo #{uncheckId} as pending.[/]");
                return;

            case "rm":
            case "remove":
            case "del":
                if (!int.TryParse(rest, out var rmId) || !Todos.Current.Any(x => x.Id == rmId))
                {
                    AnsiConsole.MarkupLine("[red]Usage:[/] /todos rm <id>");
                    return;
                }
                Todos.Remove(rmId);
                Todos.Save("current");
                AnsiConsole.MarkupLine($"[dim]Removed todo #{rmId}.[/]");
                return;

            case "clear":
                Todos.Clear();
                Todos.Save("current");
                AnsiConsole.MarkupLine("[dim]Cleared session todos.[/]");
                return;

            default:
                AnsiConsole.MarkupLine("[red]Usage:[/] /todos [[add <task> | done <id> | undo <id> | rm <id> | clear]]");
                return;
        }
    }

    static void HandleMcp(string arg, AppConfig cfg)
    {
        var parts = arg.Split(' ', 2, StringSplitOptions.TrimEntries);
        var sub = parts[0].ToLowerInvariant();
        var rest = parts.Length > 1 ? parts[1] : "";

        switch (sub)
        {
            case "":
            case "list":
                {
                    if (cfg.Mcp.Servers.Count == 0)
                    {
                        AnsiConsole.MarkupLine("[dim]No MCP servers configured. Add one with /mcp add[/]");
                        return;
                    }
                    var toolsByServer = McpManager.AllTools().Keys
                        .Select(k => k.Split(':', 3))
                        .Where(p => p.Length == 3)
                        .GroupBy(p => p[1], StringComparer.OrdinalIgnoreCase)
                        .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);

                    var t = new Table().RoundedBorder()
                        .AddColumn("name").AddColumn("command").AddColumn("enabled").AddColumn("connected tools");
                    foreach (var s in cfg.Mcp.Servers)
                    {
                        var cmdStr = s.Args.Count > 0 ? $"{s.Command} {string.Join(' ', s.Args)}" : s.Command;
                        var en = s.Enabled ? "[green]yes[/]" : "[dim]no[/]";
                        var cnt = toolsByServer.TryGetValue(s.Name, out var n) ? $"[green]{n}[/]" : "[dim]0[/]";
                        t.AddRow(Markup.Escape(s.Name), Markup.Escape(cmdStr), en, cnt);
                    }
                    AnsiConsole.Write(t);
                    AnsiConsole.MarkupLine("[dim]Manage: /mcp add · /mcp toggle <name> · /mcp remove <name> · /mcp reload[/]");
                    return;
                }

            case "add":
                {
                    var name = Ui.Ask("MCP server name (e.g. filesystem)");
                    var command = Ui.Ask("Executable / command (e.g. npx)");
                    var rawArgs = Ui.Ask("Arguments (space-separated, optional)", allowEmpty: true);
                    var argsList = string.IsNullOrWhiteSpace(rawArgs)
                        ? new List<string>()
                        : rawArgs.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();

                    cfg.Mcp.Servers.RemoveAll(s => string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase));
                    cfg.Mcp.Servers.Add(new McpServerConfig
                    {
                        Name = name,
                        Command = command,
                        Args = argsList,
                        Enabled = true,
                    });
                    ConfigStore.Save(cfg);
                    McpManager.StopAll();
                    McpManager.StartAll(cfg);
                    AnsiConsole.MarkupLine($"[green]Added MCP server '{Markup.Escape(name)}'.[/]");
                    return;
                }

            case "remove":
            case "rm":
                {
                    if (string.IsNullOrWhiteSpace(rest))
                    {
                        AnsiConsole.MarkupLine("[red]Usage:[/] /mcp remove <name>");
                        return;
                    }
                    int removed = cfg.Mcp.Servers.RemoveAll(s =>
                        string.Equals(s.Name, rest.Trim(), StringComparison.OrdinalIgnoreCase));
                    if (removed == 0)
                    {
                        AnsiConsole.MarkupLine($"[yellow]MCP server '{Markup.Escape(rest.Trim())}' not found.[/]");
                        return;
                    }
                    ConfigStore.Save(cfg);
                    McpManager.StopAll();
                    McpManager.StartAll(cfg);
                    AnsiConsole.MarkupLine($"[dim]Removed MCP server '{Markup.Escape(rest.Trim())}'.[/]");
                    return;
                }

            case "toggle":
                {
                    var srv = cfg.Mcp.Servers.FirstOrDefault(s =>
                        string.Equals(s.Name, rest.Trim(), StringComparison.OrdinalIgnoreCase));
                    if (srv is null)
                    {
                        AnsiConsole.MarkupLine("[red]Usage:[/] /mcp toggle <name>");
                        return;
                    }
                    srv.Enabled = !srv.Enabled;
                    ConfigStore.Save(cfg);
                    McpManager.StopAll();
                    McpManager.StartAll(cfg);
                    AnsiConsole.MarkupLine($"MCP server '{Markup.Escape(srv.Name)}' is now [bold]{(srv.Enabled ? "enabled" : "disabled")}[/].");
                    return;
                }

            case "reload":
                McpManager.StopAll();
                McpManager.StartAll(cfg);
                AnsiConsole.MarkupLine($"[green]MCP servers reloaded ({McpManager.AllTools().Count} tools active).[/]");
                return;

            default:
                AnsiConsole.MarkupLine("[red]Usage:[/] /mcp [[add | toggle <name> | remove <name> | reload]]");
                return;
        }
    }

    static void HandleTrust(string arg)
    {
        var parts = arg.Split(' ', 2, StringSplitOptions.TrimEntries);
        var sub = parts[0].ToLowerInvariant();
        var rest = parts.Length > 1 ? parts[1] : "";

        switch (sub)
        {
            case "":
            case "list":
                {
                    var folders = TrustFolders.Load();
                    var cwd = Directory.GetCurrentDirectory();
                    AnsiConsole.MarkupLine($"[dim]Working directory:[/] {Markup.Escape(cwd)} [dim](always allowed)[/]");
                    if (folders.Count == 0)
                    {
                        AnsiConsole.MarkupLine("[dim]No extra trusted folders configured. Add one with /trust add [[path]][/]");
                        return;
                    }
                    var t = new Table().RoundedBorder().AddColumn("#").AddColumn("trusted folder");
                    for (int i = 0; i < folders.Count; i++)
                        t.AddRow((i + 1).ToString(), Markup.Escape(folders[i]));
                    AnsiConsole.Write(t);
                    AnsiConsole.MarkupLine("[dim]Manage: /trust add [[path]] · /trust remove <#|path> · /trust clear[/]");
                    return;
                }

            case "add":
                {
                    var target = string.IsNullOrWhiteSpace(rest)
                        ? Directory.GetCurrentDirectory()
                        : Platform.ResolvePath(rest);
                    if (string.IsNullOrEmpty(target) || !Directory.Exists(target))
                    {
                        AnsiConsole.MarkupLine($"[red]Directory not found:[/] {Markup.Escape(rest)}");
                        return;
                    }
                    TrustFolders.Trust(target);
                    AnsiConsole.MarkupLine($"[green]Trusted folder:[/] {Markup.Escape(Path.GetFullPath(target))}");
                    return;
                }

            case "remove":
            case "rm":
            case "untrust":
                {
                    if (string.IsNullOrWhiteSpace(rest))
                    {
                        AnsiConsole.MarkupLine("[red]Usage:[/] /trust remove <#|path>");
                        return;
                    }
                    var folders = TrustFolders.Load();
                    string target = int.TryParse(rest, out var idx) && idx >= 1 && idx <= folders.Count
                        ? folders[idx - 1]
                        : Platform.ResolvePath(rest);
                    TrustFolders.Untrust(target);
                    AnsiConsole.MarkupLine($"[dim]Removed trusted folder:[/] {Markup.Escape(target)}");
                    return;
                }

            case "clear":
                TrustFolders.Clear();
                AnsiConsole.MarkupLine("[dim]Cleared all trusted folders.[/]");
                return;

            default:
                AnsiConsole.MarkupLine("[red]Usage:[/] /trust [[add [[path]] | remove <#|path> | clear]]");
                return;
        }
    }

    static void HandleSkills(string arg)
    {
        var parts = arg.Split(' ', 2, StringSplitOptions.TrimEntries);
        var sub = parts[0].ToLowerInvariant();
        var rest = parts.Length > 1 ? parts[1] : "";

        switch (sub)
        {
            case "":
            case "list":
                {
                    var skills = Skills.LoadAll();
                    if (skills.Count == 0)
                    {
                        AnsiConsole.MarkupLine($"[dim]No Agent Skills installed. Install via /marketplace or drop *.md files into {Markup.Escape(Skills.Dir)}[/]");
                        return;
                    }
                    var t = new Table().RoundedBorder().AddColumn("skill").AddColumn("size").AddColumn("file");
                    foreach (var s in skills)
                        t.AddRow(Markup.Escape(s.Name), $"{s.Content.Length} chars", Markup.Escape(s.FilePath));
                    AnsiConsole.Write(t);
                    AnsiConsole.MarkupLine("[dim]Manage: /skills remove <name> · /skills clear[/]");
                    return;
                }

            case "remove":
            case "rm":
                if (string.IsNullOrWhiteSpace(rest) || !Skills.Remove(rest))
                {
                    AnsiConsole.MarkupLine("[red]Usage:[/] /skills remove <name>");
                    return;
                }
                AnsiConsole.MarkupLine($"[dim]Removed skill '{Markup.Escape(rest.Trim())}'.[/]");
                return;

            case "clear":
                Skills.Clear();
                AnsiConsole.MarkupLine("[dim]Cleared all installed skills.[/]");
                return;

            default:
                AnsiConsole.MarkupLine("[red]Usage:[/] /skills [[remove <name> | clear]]");
                return;
        }
    }
}
