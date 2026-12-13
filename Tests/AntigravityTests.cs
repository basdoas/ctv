using Xunit;
using Ctv;

namespace ctv.Tests;

public class AntigravityTests
{
    [Fact]
    public void ParseModelsOutput_ExtractsSortedUniqueSlugs()
    {
        var raw = """
            gemini-4-neon-high	Gemini 4 Neon (High)
            claude-opus-5-5-medium	Claude Opus 5.5 (Medium)
            gemini-4-hydrogen-low   Gemini 4 Hydrogen (Low)
            gemini-4-neon-high	Duplicate
            """;

        var models = AntigravityCli.ParseModelsOutput(raw);

        Assert.Equal(3, models.Count);
        Assert.Equal("claude-opus-5-5-medium", models[0]);
        Assert.Equal("gemini-4-hydrogen-low", models[1]);
        Assert.Equal("gemini-4-neon-high", models[2]);
    }

    [Fact]
    public void ExtractStreamEvent_ParsesAgentResponseDelta_AndResult()
    {
        var deltaEv = AntigravityCli.ExtractStreamEvent(
            """{"event":"step_update","step_update":{"step_index":1,"state":"ACTIVE","step_type":"agent_response","text_delta":"Hello "}}""");
        Assert.Equal("Hello ", deltaEv.TextDelta);
        Assert.False(deltaEv.IsDone);
        Assert.Null(deltaEv.Error);

        var toolEv = AntigravityCli.ExtractStreamEvent(
            """{"event":"step_update","step_update":{"step_index":2,"state":"DONE","step_type":"tool","tool_name":"view_file"}}""");
        Assert.Null(toolEv.TextDelta);
        Assert.False(toolEv.IsDone);

        var okResult = AntigravityCli.ExtractStreamEvent(
            """{"event":"result","result":{"status":"SUCCESS","response":"Hello world"}}""");
        Assert.True(okResult.IsDone);
        Assert.Null(okResult.Error);
        Assert.Equal("Hello world", okResult.FallbackResponse);

        var errResult = AntigravityCli.ExtractStreamEvent(
            """{"event":"result","result":{"status":"ERROR","error":"authentication required"}}""");
        Assert.True(errResult.IsDone);
        Assert.Equal("authentication required", errResult.Error);
    }

    [Fact]
    public void BuildTurnPrompt_IncludesSystemHistoryAndCurrentMessage()
    {
        var history = new List<ChatMessage>
        {
            new("user", "first turn"),
            new("assistant", "first reply"),
            new("user", "second turn"),
        };

        var prompt = AntigravityCli.BuildTurnPrompt(history, "Custom system rule");

        Assert.Contains("[System Instructions]", prompt);
        Assert.Contains("Custom system rule", prompt);
        Assert.Contains("[Conversation History]", prompt);
        Assert.Contains("first turn", prompt);
        Assert.Contains("first reply", prompt);
        Assert.Contains("[Current User Message]", prompt);
        Assert.EndsWith("second turn", prompt);
    }

    [Fact]
    public void ProvidersCreate_AndPresets_IncludeAntigravity()
    {
        Assert.Contains(Presets.All, p => p.Id == "antigravity" && p.Kind == "antigravity");

        var provider = Providers.Create(new ProviderConfig { Kind = "antigravity", BaseUrl = "agy" });
        Assert.NotNull(provider);
    }

    [Fact]
    public void AuthStatusFor_Antigravity_ChecksBinaryPath()
    {
        var missing = Auth.StatusFor(new ProviderConfig
        {
            Id = "antigravity",
            Name = "Google Antigravity (agy)",
            Kind = "antigravity",
            BaseUrl = "/definitely/not/installed/agy-bin"
        });
        Assert.Equal(AuthStateKind.NotConfigured, missing.State);
        Assert.False(missing.CanUse);
    }

    [Fact]
    public void WorkspaceRulesAndSkills_DiscoveredFromGeminiMdAgentsMdAndDotAgents()
    {
        var tmpWs = Path.Combine(Path.GetTempPath(), $"ctv-agy-ws-{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(Path.Combine(tmpWs, ".git"));
            File.WriteAllText(Path.Combine(tmpWs, "GEMINI.md"), "Follow Gemini workspace rule.");
            Directory.CreateDirectory(Path.Combine(tmpWs, ".agents", "rules"));
            File.WriteAllText(Path.Combine(tmpWs, ".agents", "rules", "style.md"), "Use 4-space indentation.");
            Directory.CreateDirectory(Path.Combine(tmpWs, ".agents", "skills", "deploy"));
            File.WriteAllText(Path.Combine(tmpWs, ".agents", "skills", "deploy", "SKILL.md"), "Deploy via release tag.");

            var subDir = Path.Combine(tmpWs, "src");
            Directory.CreateDirectory(subDir);
            File.WriteAllText(Path.Combine(subDir, "AGENTS.md"), "Subdir agent instruction.");

            var prompt = SystemPrompts.Build(new AppConfig(), subDir);

            Assert.Contains("Follow Gemini workspace rule.", prompt);
            Assert.Contains("Use 4-space indentation.", prompt);
            Assert.Contains("Subdir agent instruction.", prompt);
            Assert.Contains("### Skill: deploy", prompt);
            Assert.Contains("Deploy via release tag.", prompt);
        }
        finally
        {
            if (Directory.Exists(tmpWs))
                Directory.Delete(tmpWs, recursive: true);
        }
    }
}
