using System.Diagnostics;
using System.Linq;
using System.Text;
using Ctv;

Console.OutputEncoding = Encoding.UTF8;

foreach (var a in args)
{
    if (a is "--version" or "-v")
    {
        Console.WriteLine($"ctv {Updater.CurrentVersion}");
        return 0;
    }
    if (a is "--help" or "-h")
    {
        Console.WriteLine($"ctv {Updater.CurrentVersion} - cool terminal vibe client");
        Console.WriteLine("Usage: ctv [--help] [--version]");
        Console.WriteLine();
        Console.WriteLine("Start ctv in an interactive terminal and type /help for in-app slash commands.");
        return 0;
    }
}

if (Console.IsInputRedirected || Console.IsOutputRedirected)
{
    Console.Error.WriteLine("ctv needs an interactive terminal (stdin and stdout must not be redirected).");
    return 1;
}

var cfg = ConfigStore.Load();

var history = new List<ChatMessage>();
try
{
    var current = Sessions.Load("current");
    if (current is not null)
    {
        foreach (var m in current) history.Add(m);
        Todos.Load("current");
        Questions.Load("current");
    }
}
catch (Exception)
{
    // A damaged saved session must not stop ctv from starting.
    history.Clear();
}

CancellationTokenSource? gen = null;
bool exitRequested = false;
long lastCtrlC = 0;

AppDomain.CurrentDomain.ProcessExit += (_, _) =>
{
    McpManager.StopAll();
    VibeScreen.ExitAltScreen();
};
VibeScreen.EnterAltScreen();
VibeScreen.RedrawScreen(cfg);

// Esc while busy cancels the running request.
VibeScreen.CancelAction = () =>
{
    try { gen?.Cancel(); } catch (ObjectDisposedException) { }
};

// Ctrl+C: stops a running request; while idle the prompt box asks for a second press to quit.
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    var g = gen;
    if (g is null)
    {
        VibeScreen.NotifyCtrlC();
        return;
    }

    long now = Environment.TickCount64;
    if (now - lastCtrlC < 1500)
    {
        // Cancel and leave at the next loop boundary so correlated tool results can be saved.
        exitRequested = true;
        try { g.Cancel(); } catch (ObjectDisposedException) { }
        return;
    }
    lastCtrlC = now;
    try { g.Cancel(); } catch (ObjectDisposedException) { }
};

try
{
    VibeScreen.Capture(() => Ui.Banner(cfg));
    foreach (var m in history) VibeScreen.AddMessage(m, cfg);

    if (cfg.Providers.Count == 0)
    {
        VibeScreen.AddMessage(new ChatMessage("system", "No provider configured yet - let's add one."), cfg);
        RunCaptured(() => Commands.AddProvider(cfg));
    }

    // ── MCP servers ─────────────────────────────────────────────────────
    var mcpServers = McpManager.Servers(cfg);
    if (mcpServers.Count > 0)
    {
        try
        {
            McpManager.StartAll(cfg);
            var allTools = McpManager.AllTools();
            if (allTools.Count > 0)
            {
                var toolList = string.Join(", ", allTools.Keys.Select(k => k.Replace("mcp:", "")));
                VibeScreen.AddMessage(new ChatMessage("system", $"MCP tools available: {toolList}"), cfg);
            }
        }
        catch (Exception ex)
        {
            VibeScreen.AddMessage(new ChatMessage("system", $"MCP startup error: {ex.Message}"), cfg);
        }
    }

    // ── background auto-update ───────────────────────────────────────────
    bool updateNoticeShown = false;
    var updateTask = Updater.CheckAndApplyAsync(cfg, manual: false, CancellationToken.None);
    _ = updateTask.ContinueWith(t =>
    {
        if (t.Status == TaskStatus.RanToCompletion && (t.Result.Updated || t.Result.HasNotice))
            VibeScreen.Flash(t.Result.Message, 8000);
    });

    while (true)
    {
        if (exitRequested) break;
        var line = VibeScreen.ReadComposer(cfg);
        if (line is null) break;
        if (!updateNoticeShown && updateTask.IsCompletedSuccessfully && (updateTask.Result.Updated || updateTask.Result.HasNotice))
        {
            VibeScreen.AddMessage(new ChatMessage("system", updateTask.Result.Message), cfg);
            updateNoticeShown = true;
        }
        if (line.Length == 0) continue;

        // ── slash commands ──────────────────────────────────────────────
        if (line.StartsWith('/'))
        {
            VibeScreen.AddCommandEcho(line);
            var cmd = line.Split(' ', 2)[0].ToLowerInvariant();

            if (cmd == "/clear")
            {
                history.Clear();
                Todos.Clear();
                Questions.Clear();
                SafetyGate.ClearSession();
                Sessions.Save("current", history);
                Todos.Save("current");
                Questions.Save("current");
                VibeScreen.ClearTranscript();
                VibeScreen.Capture(() => Ui.Banner(cfg));
                continue;
            }

            if (cmd == "/questions")
            {
                if (!Questions.Current.Any(q => !string.IsNullOrEmpty(q.Question)))
                {
                    VibeScreen.AddMessage(new ChatMessage("system", "No pending questions."), cfg);
                    continue;
                }

                var answers = QuestionCommands.Run();
                if (answers is not null) await Send(answers);
                continue;
            }

            bool keepGoing = true;
            RunCaptured(() => keepGoing = Commands.Handle(line, cfg, history));
            if (!keepGoing) break;

            if (cmd == "/load")
            {
                VibeScreen.Rebuild(history, cfg);
                VibeScreen.AddMessage(new ChatMessage("system", $"Conversation loaded ({history.Count} messages)."), cfg);
            }

            var extPrompt = Commands.ConsumePendingPrompt();
            if (extPrompt is not null) await Send(extPrompt);
            continue;
        }

        // ── !shell commands ─────────────────────────────────────────────
        if (line.StartsWith('!'))
        {
            VibeScreen.AddCommandEcho(line);
            var cts = new CancellationTokenSource();
            gen = cts;
            VibeScreen.SetBusy("running command");
            string? prompt = null;
            try
            {
                prompt = await VibeScreen.CaptureAsync<string?>(() => ToolRunner.TryRunAsync(line, cfg, cts.Token));
            }
            catch (OperationCanceledException)
            {
                VibeScreen.AddMessage(new ChatMessage("system", "(interrupted)"), cfg);
            }
            catch (Exception ex)
            {
                VibeScreen.AddMessage(new ChatMessage("system", $"Error: {ex.Message}"), cfg);
            }
            finally
            {
                gen = null;
                cts.Dispose();
                VibeScreen.SetBusy(null);
            }

            if (prompt is not null) await Send(prompt);
            continue;
        }

        // ── normal message (with @file attachments) ─────────────────────
        string? processed = line;
        RunCaptured(() => processed = FileAttachment.ProcessAttachments(line, cfg));
        if (processed is null) continue;

        await Send(processed);
    }
}
catch (Exception ex)
{
    McpManager.StopAll();
    VibeScreen.ExitAltScreen();
    Console.Error.WriteLine($"ctv crashed: {ex}");
    return 1;
}

McpManager.StopAll();
VibeScreen.ExitAltScreen();
Console.WriteLine("bye 👋");
return 0;

// ── helpers ─────────────────────────────────────────────────────────────────

// Runs code that prints with Spectre/Console (or opens dialogs) and puts its output into the transcript.
void RunCaptured(Action action)
{
    try
    {
        VibeScreen.Capture(action);
    }
    catch (OperationCanceledException)
    {
        VibeScreen.AddMessage(new ChatMessage("system", "(cancelled)"), cfg);
    }
    catch (Exception ex)
    {
        VibeScreen.AddMessage(new ChatMessage("system", $"Error: {ex.Message}"), cfg);
    }
}

// One line the model reads at the end of every tool result: how many steps it has used and how many are left.
string StepStatus(int step, int maxSteps)
{
    int used = step + 1;
    if (maxSteps <= 0)
        return $"[Agent status: step {used}. No step limit is set.]";

    int left = maxSteps - used;
    if (left <= 0)
        return $"[Agent status: step {used} of {maxSteps}. The step limit was reached, so you are paused until the user sends another message (they can raise the limit in /settings).]";

    string tail = left == 1 ? " You get one more step after this one, so finish up or summarize what is left." : "";
    return $"[Agent status: step {used} of {maxSteps}, {left} left before you are paused.{tail}]";
}

async Task Send(string text)
{
    if (exitRequested) return;
    var pc = cfg.Active();
    if (pc is null)
    {
        VibeScreen.AddMessage(new ChatMessage("system", "No active provider. Use /login"), cfg);
        return;
    }

    var userMsg = new ChatMessage("user", text);
    history.Add(userMsg);
    VibeScreen.AddMessage(userMsg, cfg);

    var systemPrompt = SystemPrompts.Build(cfg);

    // Append MCP tool descriptions so the AI knows what MCP tools are available
    var mcpTools = McpManager.AllTools();
    if (mcpTools.Count > 0)
    {
        var mcpToolList = string.Join("\n", mcpTools.Select(kv =>
            $"- {kv.Key}: {kv.Value.Tool.Description}"));
        var mcpHint = "\n" + "\n" + "AVAILABLE MCP TOOLS:" + "\n" + mcpToolList + "\n" + "Use <mcp_call server='name' tool='toolname'><arg key='value'/></mcp_call> to call them.";
        systemPrompt += mcpHint;
    }

    int maxSteps = Math.Max(0, cfg.MaxSteps); // 0 = no limit (set in /settings)
    bool limited = maxSteps > 0;
    for (int step = 0; !limited || step < maxSteps; step++)
    {
        var answer = new StringBuilder();
        var cts = new CancellationTokenSource();
        gen = cts;
        bool canceled = false;
        bool failed = false;
        var nativeCalls = new List<AgentToolCall>();
        var live = VibeScreen.BeginAssistant(cfg);
        VibeScreen.SetBusy(step == 0 ? "thinking" : "working");

        try
        {
            var attempts = new List<(ProviderConfig Account, string EffectiveModel)> { (pc, pc.Model) };
            attempts.AddRange(AccountRouter.GetFailoverCandidates(cfg, pc));

            Exception? lastError = null;
            for (int attemptIdx = 0; attemptIdx < attempts.Count; attemptIdx++)
            {
                var (candidate, effectiveModel) = attempts[attemptIdx];
                var attemptConfig = candidate.Model == effectiveModel
                    ? candidate
                    : new ProviderConfig
                    {
                        Id = candidate.Id,
                        Name = candidate.Name,
                        Kind = candidate.Kind,
                        BaseUrl = candidate.BaseUrl,
                        ApiKey = candidate.ApiKey,
                        Model = effectiveModel,
                        ProfileDir = candidate.ProfileDir,
                        Temperature = candidate.Temperature,
                        TopP = candidate.TopP,
                        MaxTokens = candidate.MaxTokens,
                    };

                try
                {
                    var provider = Providers.Create(attemptConfig);
                    var providerHistory = cfg.MaxContextTokens > 0
                        ? ChatCompressor.Compress(history, cfg.MaxContextTokens)
                        : history;
                    bool first = true;
                    var clock = Stopwatch.StartNew();
                    long lastPaint = 0;

                    void ActivateResponse()
                    {
                        if (!first) return;
                        if (attemptIdx > 0)
                        {
                            var prevName = pc.Name;
                            candidate.Model = effectiveModel;
                            pc = candidate;
                            cfg.ActiveProvider = candidate.Id;
                            ConfigStore.Save(cfg);
                            VibeScreen.RedrawScreen(cfg);
                            VibeScreen.Flash($"Quota reached on {prevName} → switched to {candidate.Name} ({effectiveModel})", 6000);
                        }
                        VibeScreen.SetBusy("writing");
                        first = false;
                    }

                    void AppendDelta(string delta)
                    {
                        answer.Append(delta);
                        ActivateResponse();
                        if (clock.ElapsedMilliseconds - lastPaint >= 50)
                        {
                            VibeScreen.UpdateAssistant(live, answer.ToString());
                            lastPaint = clock.ElapsedMilliseconds;
                        }
                    }

                    if (provider is IChatProviderWithTools structuredProvider)
                    {
                        const string nativePrompt = "\n\nNATIVE TOOL CALLING: Use the provided structured tools for local actions. Do not emit XML tool tags when a structured tool is available. Tool results will be returned with their call IDs.";
                        await using var e = structuredProvider.StreamWithToolsAsync(
                            providerHistory,
                            systemPrompt + nativePrompt,
                            AgentToolCatalog.Create(),
                            cts.Token).GetAsyncEnumerator(cts.Token);
                        while (await e.MoveNextAsync())
                        {
                            if (!string.IsNullOrEmpty(e.Current.TextDelta)) AppendDelta(e.Current.TextDelta);
                            if (e.Current.ToolCalls is { Count: > 0 })
                            {
                                ActivateResponse();
                                nativeCalls.AddRange(e.Current.ToolCalls);
                            }
                        }
                    }
                    else
                    {
                        var legacyHistory = NativeAgentRuntime.ForLegacyProvider(history);
                        if (cfg.MaxContextTokens > 0)
                            legacyHistory = ChatCompressor.Compress(legacyHistory, cfg.MaxContextTokens);
                        await using var e = provider.StreamAsync(
                            legacyHistory, systemPrompt, cts.Token).GetAsyncEnumerator(cts.Token);
                        while (await e.MoveNextAsync()) AppendDelta(e.Current);
                    }

                    lastError = null;
                    break;
                }
                catch (Exception ex) when (
                    ex is not OperationCanceledException &&
                    answer.Length == 0 &&
                    nativeCalls.Count == 0 &&
                    attemptIdx < attempts.Count - 1 &&
                    AccountRouter.IsQuotaOrRateLimitError(ex))
                {
                    lastError = ex;
                    VibeScreen.SetBusy($"quota hit on {candidate.Name}, trying {attempts[attemptIdx + 1].Account.Name}");
                }
            }

            if (lastError is not null)
                throw lastError;
        }
        catch (OperationCanceledException)
        {
            canceled = true;
        }
        catch (Exception ex)
        {
            failed = true;
            VibeScreen.AddMessage(new ChatMessage("system", $"Error: {ex.Message}"), cfg);
        }
        finally
        {
            gen = null;
            cts.Dispose();
            VibeScreen.SetBusy(null);
        }

        var fullAnswer = answer.ToString();

        if (failed)
        {
            VibeScreen.EndAssistant(live, keep: false);
            if (step == 0) history.RemoveAt(history.Count - 1);
            break;
        }

        if (canceled)
        {
            VibeScreen.UpdateAssistant(live, fullAnswer);
            VibeScreen.EndAssistant(live, keep: fullAnswer.Length > 0);
            if (fullAnswer.Length > 0) history.Add(new ChatMessage("assistant", fullAnswer));
            else if (step == 0) history.RemoveAt(history.Count - 1);
            VibeScreen.AddMessage(new ChatMessage("system", "(interrupted)"), cfg);
            Sessions.Save("current", history);
                Todos.Save("current");
                Questions.Save("current");
            break;
        }

        if (fullAnswer.Length == 0 && nativeCalls.Count == 0)
        {
            VibeScreen.EndAssistant(live, keep: false);
            if (step == 0) history.RemoveAt(history.Count - 1);
            VibeScreen.AddMessage(new ChatMessage("system", "The model returned an empty answer."), cfg);
            break;
        }

        if (nativeCalls.Count > 0) VibeScreen.MarkAssistantToolCalls(live);
        VibeScreen.UpdateAssistant(live, fullAnswer);
        VibeScreen.EndAssistant(live, keep: true);
        var assistantMessage = nativeCalls.Count > 0
            ? NativeAgentRuntime.ToAssistantMessage(fullAnswer, nativeCalls)
            : new ChatMessage("assistant", fullAnswer);
        history.Add(assistantMessage);
        bool hasToolResponse = nativeCalls.Count > 0 || AgentToolCallParser.HasToolCalls(fullAnswer);

        // Tool responses are persisted only after correlated results exist. A forced exit during
        // tool execution must not leave an unmatched native tool_call in current.json.
        if (!hasToolResponse)
        {
            Sessions.Save("current", history);
            Todos.Save("current");
            Questions.Save("current");
        }
        CodeBlocks.Parse(fullAnswer);

        // ── questions the AI wants answered ─────────────────────────────
        var newQuestions = !hasToolResponse
            ? QuestionTools.ParseQuestions(fullAnswer)
            : new List<PendingQuestion>();
        foreach (var q in newQuestions) Questions.Add(q);
        Questions.Save("current");

        if (newQuestions.Count > 0)
        {
            var answers = QuestionCommands.Run();
            if (answers is null)
            {
                VibeScreen.AddMessage(
                    new ChatMessage("system", $"{newQuestions.Count} question(s) pending - use /questions to answer."), cfg);
                break;
            }

            var answerMsg = new ChatMessage("user", answers);
            history.Add(answerMsg);
            VibeScreen.AddMessage(answerMsg, cfg);
            Sessions.Save("current", history);
                Todos.Save("current");
                Questions.Save("current");
            continue;
        }

        // ── tool calls (files, shell, git, MCP) ─────────────────────────
        if (!hasToolResponse) break;

        var toolCts = new CancellationTokenSource();
        gen = toolCts;
        VibeScreen.SetBusy("running tools");
        AgentToolBatch? batch = null;
        bool toolsFailed = false;
        bool toolsCancelled = false;
        IReadOnlyList<AgentToolCall> callsForBatch = nativeCalls.Count > 0
            ? nativeCalls
            : AgentToolCallParser.Parse(fullAnswer);
        try
        {
            batch = nativeCalls.Count > 0
                ? await VibeScreen.CaptureAsync(
                    () => NativeAgentRuntime.ExecuteCallsAsync(
                        nativeCalls, cfg, Math.Max(0, cfg.MaxToolCallsPerTurn), toolCts.Token))
                : await VibeScreen.CaptureAsync(
                    () => NativeAgentRuntime.ExecuteAsync(
                        fullAnswer, cfg, Math.Max(0, cfg.MaxToolCallsPerTurn), toolCts.Token));
        }
        catch (OperationCanceledException)
        {
            toolsCancelled = true;
            batch = NativeAgentRuntime.CreateCancelledBatch(callsForBatch, "Tool execution interrupted.");
            VibeScreen.AddMessage(new ChatMessage("system", "(tool execution interrupted)"), cfg);
        }
        catch (Exception ex)
        {
            toolsFailed = true;
            batch = NativeAgentRuntime.CreateCancelledBatch(callsForBatch, $"Tool execution failed: {ex.Message}");
            VibeScreen.AddMessage(new ChatMessage("system", $"Error: tool execution failed: {ex.Message}"), cfg);
        }
        finally
        {
            gen = null;
            toolCts.Dispose();
            VibeScreen.SetBusy(null);
        }

        if (batch is null || batch.Calls.Count == 0) break;
        if (batch.Results.Count == 0)
            batch = NativeAgentRuntime.CreateCancelledBatch(callsForBatch, "No tool calls were executed.");

        if (nativeCalls.Count > 0)
        {
            for (int i = 0; i < batch.Results.Count; i++)
            {
                var toolMsg = NativeAgentRuntime.ToToolMessage(batch.Results[i]);
                if (i == batch.Results.Count - 1 && !batch.Cancelled)
                    toolMsg = toolMsg with { Content = toolMsg.Content + "\n\n" + StepStatus(step, maxSteps) };
                history.Add(toolMsg);
                VibeScreen.AddMessage(toolMsg, cfg);
            }
            if (batch.Truncated)
                VibeScreen.AddMessage(new ChatMessage("system", "Tool call budget reached; remaining calls were not executed."), cfg);
        }
        else
        {
            // Legacy providers receive the same ordered results as a normal user/context message.
            string toolResults = NativeAgentRuntime.FormatResults(batch) + "\n\n" + StepStatus(step, maxSteps);
            var toolMsg = new ChatMessage("user", toolResults);
            history.Add(toolMsg);
            VibeScreen.AddMessage(toolMsg, cfg);
        }

        Sessions.Save("current", history);
        Todos.Save("current");
        Questions.Save("current");

        if (batch.Cancelled && !toolsCancelled && !toolsFailed)
            VibeScreen.AddMessage(new ChatMessage("system", "(tool execution interrupted)"), cfg);
        if (toolsFailed || toolsCancelled || batch.Cancelled) break;

        if (limited && step == maxSteps - 1)
            VibeScreen.AddMessage(new ChatMessage("system", $"Stopped after {maxSteps} steps (change the limit in /settings). Send a message to continue."), cfg);
        // otherwise loop: the model reads the tool results and answers
    }
}
