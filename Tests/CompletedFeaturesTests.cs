using Xunit;
using Ctv;

namespace ctv.Tests;

public class CompletedFeaturesTests : IDisposable
{
    readonly string _tmpConfig;
    readonly string? _oldXdg;

    public CompletedFeaturesTests()
    {
        _oldXdg = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        _tmpConfig = Path.Combine(Path.GetTempPath(), $"ctv-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tmpConfig);
        Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", _tmpConfig);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", _oldXdg);
        try
        {
            if (Directory.Exists(_tmpConfig))
                Directory.Delete(_tmpConfig, recursive: true);
        }
        catch { }
    }

    [Fact]
    public void Skills_InstallLoadRemoveClear_RoundTripsAndInjectsIntoSystemPrompt()
    {
        var skillSrc = Path.Combine(_tmpConfig, "SKILL.md");
        File.WriteAllText(skillSrc, "Always write concise, well-tested C#.");

        Assert.True(Skills.Install("csharp-style", skillSrc));
        var loaded = Skills.LoadAll();
        Assert.Single(loaded);
        Assert.Equal("csharp-style", loaded[0].Name);

        var prompt = SystemPrompts.Build(new AppConfig());
        Assert.Contains("INSTALLED SKILLS:", prompt);
        Assert.Contains("### Skill: csharp-style", prompt);
        Assert.Contains("Always write concise, well-tested C#.", prompt);

        Assert.True(Skills.Remove("csharp-style"));
        Assert.Empty(Skills.LoadAll());
    }

    [Fact]
    public void SystemPrompts_DocumentsGitTodosAndAskQuestionTools()
    {
        var prompt = SystemPrompts.Build(new AppConfig());
        Assert.Contains("<git_status />", prompt);
        Assert.Contains("<todo_add>", prompt);
        Assert.Contains("<ask_question", prompt);
        Assert.Contains("<remember>", prompt);
    }

    [Fact]
    public void Memories_AddAndRemoveAt_UpdatesPersistedList()
    {
        Memories.Clear();
        Memories.Add("fact one");
        Memories.Add("fact two");

        Assert.True(Memories.RemoveAt(1));
        var list = Memories.Load();
        Assert.Single(list);
        Assert.Equal("fact two", list[0]);
        Assert.False(Memories.RemoveAt(99));
    }

    [Fact]
    public void Sessions_Delete_AlsoDeletesTodosAndQuestions()
    {
        Sessions.Save("work", new List<ChatMessage> { new("user", "hi") });
        Todos.Clear();
        Todos.Add("ship feature");
        Todos.Save("work");
        Questions.Clear();
        Questions.Add(new PendingQuestion("q1", "Ready?", new List<string>(), true));
        Questions.Save("work");

        Assert.True(File.Exists(Sessions.PathFor("work")));
        Assert.True(File.Exists(Todos.PathFor("work")));
        Assert.True(File.Exists(Questions.PathFor("work")));

        Sessions.Delete("work");

        Assert.False(File.Exists(Sessions.PathFor("work")));
        Assert.False(File.Exists(Todos.PathFor("work")));
        Assert.False(File.Exists(Questions.PathFor("work")));
    }

    [Fact]
    public void TrustFolders_TrustIsTrustedUntrust_RoundTrips()
    {
        var extraDir = Path.Combine(_tmpConfig, "trusted-proj");
        Directory.CreateDirectory(extraDir);

        TrustFolders.Trust(extraDir);
        Assert.True(TrustFolders.IsTrusted(extraDir));

        TrustFolders.Untrust(extraDir);
        Assert.False(TrustFolders.IsTrusted(extraDir));
    }

    [Fact]
    public void Auth_SignOut_TargetedProviderOnlyClearsThatProvider()
    {
        var cfg = new AppConfig
        {
            Providers = new List<ProviderConfig>
            {
                new() { Id = "openai", Name = "OpenAI", ApiKey = "sk-1" },
                new() { Id = "mistral", Name = "Mistral", ApiKey = "mk-2" },
            }
        };

        Assert.True(Auth.SignOut(cfg, "openai"));
        Assert.Equal("", cfg.Providers[0].ApiKey);
        Assert.Equal("mk-2", cfg.Providers[1].ApiKey);
    }
}
