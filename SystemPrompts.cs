
namespace Ctv;

public static class SystemPrompts
{
    public static string Build(AppConfig cfg, string? workspaceDir = null)
    {
        var basePrompt = string.IsNullOrWhiteSpace(cfg.SystemPrompt)
            ? "You are ctv, a helpful and concise assistant living in the user's terminal."
            : cfg.SystemPrompt;

        var cwd = string.IsNullOrWhiteSpace(workspaceDir) ? Directory.GetCurrentDirectory() : Path.GetFullPath(workspaceDir);

        var memories = Memories.Load();
        var memoryBlock = memories.Count > 0
            ? $"\nPERSISTENT MEMORIES:\n" + string.Join("\n", memories.Select(m => $"- {m}"))
            : "";

        var rules = LoadWorkspaceRules(cwd);
        var rulesBlock = rules.Count > 0
            ? "\nWORKSPACE RULES (Antigravity / GEMINI.md / AGENTS.md):\n" + string.Join("\n\n", rules.Select(r =>
                $"### {r.Label}\n{(r.Content.Length > 4000 ? r.Content[..4000] + "\n... [truncated]" : r.Content)}"))
            : "";

        var skills = Skills.LoadAll(cwd);
        var skillsBlock = skills.Count > 0
            ? "\nINSTALLED SKILLS:\n" + string.Join("\n\n", skills.Select(s =>
                $"### Skill: {s.Name}\n{(s.Content.Length > 4000 ? s.Content[..4000] + "\n... [truncated]" : s.Content)}"))
            : "";

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var desktop = Environment.GetFolderPath(Environment.SpecialFolder.Desktop);
        if (string.IsNullOrEmpty(desktop) || !Directory.Exists(desktop))
        {
            var turkish = Path.Combine(home, "Masaüstü");
            desktop = Directory.Exists(turkish) ? turkish : Path.Combine(home, "Desktop");
        }

        var os = OperatingSystem.IsLinux() ? "Linux" : OperatingSystem.IsWindows() ? "Windows" : "macOS";

        var steps = Math.Max(0, cfg.MaxSteps);
        var stepBlock = steps > 0
            ? $"- You may run at most {steps} tool round(s) per user message (a round is one reply that contains tool tags). After every tool result you get a line like [Agent status: step 3 of {steps}, ...]. When only a few steps are left, wrap up: say what is done, what is left, and that the user can continue or raise the limit in /settings."
            : "- There is no step limit right now, but only keep going while it is useful. Every tool result ends with an [Agent status: ...] line.";
        var toolCalls = Math.Max(0, cfg.MaxToolCallsPerTurn);
        var toolCallBlock = toolCalls > 0
            ? $"- A single model response may contain at most {toolCalls} individual tool calls. Calls are executed in source order; any calls beyond the budget are not executed."
            : "- There is no per-response tool-call limit, but keep each response focused and bounded.";

        return $$"""
{{basePrompt}}

ENVIRONMENT:
- Operating System: {{Environment.OSVersion}} ({{os}})
- Current Working Directory: {{cwd}}
- Home Directory (~): {{home}}
- Desktop Directory: {{desktop}}

BEHAVIOR & CONVERSATION:
- If the user is greeting you (e.g. "hi", "hello"), asking general questions, or having a discussion, respond politely and conversationally in plain text.
- DO NOT run any tools or inspect directories on a greeting or general question.
- ONLY invoke tools when the user specifically requests an action (e.g., create a file, read a file, edit code, run a command, inspect git/status) or when answering their question requires checking local files.

AGENTIC CAPABILITIES & TOOLS:
When you need to interact with the local machine, use the provided structured tools when available, or these XML tags for compatibility:

1. Execute a shell command:
<bash>
command here
</bash>

2. Read a file:
<read_file path="path/to/file" />

3. Write or create a file:
<write_file path="path/to/file">
file content here
</write_file>

4. Edit an existing file:
<edit_file path="path/to/file">
<old>exact text to replace</old>
<new>replacement text</new>
</edit_file>

5. Save a persistent memory across sessions:
<remember>fact or preference to remember</remember>

6. Git operations (gated independently from shell):
<git_status />
<git_diff path="optional/file.cs" />
<git_log count="10" />
<git_branch />
<git_add>.</git_add>
<git_commit>commit message</git_commit>
<git_push />
<git_pull />

7. Session todo tracking:
<todo_add>task description</todo_add>
<todo_check id="1" />
<todo_uncheck id="1" />
<todo_remove id="1" />
<todo_list />

8. Explore the workspace with read-only tools:
<list_dir path="." />
<grep path="src" pattern="literal text to find" />
<glob path="." pattern="**/*.cs" />

9. Ask the user a structured clarifying question (pauses and opens a native picker/input dialog):
<ask_question id="q1" type="choice">
  <question>Which option do you prefer?</question>
  <option label="Option A">Description of A</option>
  <option label="Option B">Description of B</option>
  <other>true</other>
</ask_question>

RULES:
- When asked to perform an action on the machine, output the appropriate tool tag.
- NEVER pretend an action succeeded before you receive the tool execution result from the system.
- Once you receive the tool execution result, review it and give a concise response to the user.
- Desktop paths can be referenced as '~/Desktop' or '{{desktop}}'.

STEP BUDGET:
{{stepBlock}}
{{toolCallBlock}}
{{memoryBlock}}{{rulesBlock}}{{skillsBlock}}
""";
    }

    public static List<(string Label, string FilePath, string Content)> LoadWorkspaceRules(string workspaceDir)
    {
        var list = new List<(string Label, string FilePath, string Content)>();
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Apply from repository root down to workspaceDir so deeper rules appear after root rules.
        var ancestors = Skills.EnumerateWorkspaceAncestors(workspaceDir);
        ancestors.Reverse();

        foreach (var dir in ancestors)
        {
            foreach (var fileName in new[] { "GEMINI.md", "AGENTS.md" })
            {
                TryAddRuleFile(Path.Combine(dir, fileName), fileName, seenPaths, list);
            }

            foreach (var agentFolder in new[] { ".agents", ".agent", "_agents", "_agent" })
            {
                var rulesDir = Path.Combine(dir, agentFolder, "rules");
                if (!Directory.Exists(rulesDir)) continue;
                foreach (var ruleFile in Directory.GetFiles(rulesDir, "*.md").OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
                {
                    TryAddRuleFile(ruleFile, $"{agentFolder}/rules/{Path.GetFileName(ruleFile)}", seenPaths, list);
                }
            }
        }

        return list;
    }

    static void TryAddRuleFile(
        string path,
        string label,
        HashSet<string> seenPaths,
        List<(string Label, string FilePath, string Content)> list)
    {
        if (!File.Exists(path)) return;
        try
        {
            var full = Path.GetFullPath(path);
            if (!seenPaths.Add(full)) return;
            var content = File.ReadAllText(full).Trim();
            if (!string.IsNullOrEmpty(content))
                list.Add((label, full, content));
        }
        catch { /* skip unreadable rule file */ }
    }
}

