using Xunit;
using Ctv;

namespace ctv.Tests;

public class MultiAccountAndGeminiTests
{
    [Fact]
    public void AllocateAccountIdentity_KeepsMultipleAccountsDistinct()
    {
        var cfg = new AppConfig();

        var first = AccountRouter.AllocateAccountIdentity(cfg, "gemini", "Google Gemini (API Key)", null);
        Assert.Equal("gemini", first.Id);
        Assert.Equal("Google Gemini (API Key)", first.Name);
        cfg.Providers.Add(new ProviderConfig { Id = first.Id, Name = first.Name, Kind = "gemini" });

        var secondAuto = AccountRouter.AllocateAccountIdentity(cfg, "gemini", "Google Gemini (API Key)", null);
        Assert.Equal("gemini-2", secondAuto.Id);
        Assert.Equal("Google Gemini (API Key) #2", secondAuto.Name);
        cfg.Providers.Add(new ProviderConfig { Id = secondAuto.Id, Name = secondAuto.Name, Kind = "gemini" });

        var labeled = AccountRouter.AllocateAccountIdentity(cfg, "gemini", "Google Gemini (API Key)", "Work");
        Assert.Equal("gemini-work", labeled.Id);
        Assert.Equal("Google Gemini (API Key) (Work)", labeled.Name);
    }

    [Fact]
    public void IsQuotaOrRateLimitError_Detects429AndResourceExhausted()
    {
        Assert.True(AccountRouter.IsQuotaOrRateLimitError(new InvalidOperationException("HTTP 429: RESOURCE_EXHAUSTED")));
        Assert.True(AccountRouter.IsQuotaOrRateLimitError(new InvalidOperationException("You exceeded your current quota")));
        Assert.True(AccountRouter.IsQuotaOrRateLimitError(new InvalidOperationException("rate_limit_error: too many requests")));
        Assert.False(AccountRouter.IsQuotaOrRateLimitError(new InvalidOperationException("HTTP 401: Invalid API key")));
    }

    [Fact]
    public void GetFailoverCandidates_PrioritizesSameKindThenGeminiFamilyThenOthers()
    {
        var primary = new ProviderConfig { Id = "gemini-1", Name = "Gemini 1", Kind = "gemini", ApiKey = "AIza-1", Model = "gemini-2.5-pro" };
        var otherOpenAi = new ProviderConfig { Id = "nvidia", Name = "NVIDIA", Kind = "openai", BaseUrl = "https://integrate.api.nvidia.com/v1", ApiKey = "nvapi-1", Model = "nemotron" };
        var secondGemini = new ProviderConfig { Id = "gemini-2", Name = "Gemini 2", Kind = "gemini", ApiKey = "AIza-2", Model = "gemini-2.5-flash" };

        var cfg = new AppConfig
        {
            ActiveProvider = "gemini-1",
            Providers = new List<ProviderConfig> { primary, otherOpenAi, secondGemini }
        };

        var failovers = AccountRouter.GetFailoverCandidates(cfg, primary);

        Assert.Equal(2, failovers.Count);
        // Same kind (gemini-2) comes first and inherits primary's requested model
        Assert.Equal("gemini-2", failovers[0].Account.Id);
        Assert.Equal("gemini-2.5-pro", failovers[0].EffectiveModel);
        // Different kind (nvidia) comes second and uses its own configured model
        Assert.Equal("nvidia", failovers[1].Account.Id);
        Assert.Equal("nemotron", failovers[1].EffectiveModel);
    }

    [Fact]
    public async Task ListAllAccountModelsAsync_IncludesModelsFromAllConfiguredAccounts()
    {
        var acct1 = new ProviderConfig { Id = "g1", Name = "Gemini Personal", Kind = "gemini-cli", BaseUrl = "gemini", Model = "gemini-2.5-pro" };
        var acct2 = new ProviderConfig { Id = "g2", Name = "Gemini Work", Kind = "gemini-cli", BaseUrl = "gemini", Model = "gemini-2.5-flash", ProfileDir = "/tmp/p2" };

        var cfg = new AppConfig
        {
            ActiveProvider = "g2",
            Providers = new List<ProviderConfig> { acct1, acct2 }
        };

        var (entries, _) = await AccountRouter.ListAllAccountModelsAsync(cfg);

        Assert.Contains(entries, e => e.Account.Id == "g1");
        Assert.Contains(entries, e => e.Account.Id == "g2");
        // Active account ("g2") entries appear first
        Assert.Equal("g2", entries[0].Account.Id);
    }

    [Fact]
    public void ParseModelsResponse_Gemini_FiltersOutEmbeddingOnlyModels()
    {
        var json = """
        {
          "models": [
            {
              "name": "models/gemini-2.5-pro",
              "supportedGenerationMethods": ["generateContent", "countTokens"]
            },
            {
              "name": "models/text-embedding-004",
              "supportedGenerationMethods": ["embedContent"]
            },
            {
              "name": "models/gemini-2.5-flash",
              "supportedGenerationMethods": ["generateContent"]
            }
          ]
        }
        """;

        var models = Providers.ParseModelsResponse("gemini", json);

        Assert.Equal(2, models.Count);
        Assert.Contains("gemini-2.5-pro", models);
        Assert.Contains("gemini-2.5-flash", models);
        Assert.DoesNotContain("text-embedding-004", models);
    }

    [Fact]
    public void GeminiCli_ParseOutputLine_HandlesStreamJsonAndPlainText()
    {
        var jsonMsg = GeminiCli.ParseOutputLine("""{"type":"message","role":"assistant","content":"Hello from Gemini CLI"}""");
        Assert.Equal("Hello from Gemini CLI", jsonMsg.Text);
        Assert.Null(jsonMsg.Error);

        var errMsg = GeminiCli.ParseOutputLine("""{"error":{"message":"Quota exceeded"}}""");
        Assert.Null(errMsg.Text);
        Assert.Equal("Quota exceeded", errMsg.Error);

        var plain = GeminiCli.ParseOutputLine("Plain output line");
        Assert.Equal("Plain output line\n", plain.Text);
        Assert.Null(plain.Error);
    }
}
