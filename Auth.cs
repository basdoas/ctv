using Spectre.Console;

namespace Ctv;

/// <summary>Authentication state for a provider.</summary>
public enum AuthStateKind
{
    /// <summary>No API key configured at all.</summary>
    NotConfigured,
    /// <summary>API key is set and usable.</summary>
    Authenticated,
    /// <summary>Key read from environment variable.</summary>
    FromEnvironment,
}

/// <summary>Snapshot of a provider's auth status.</summary>
public sealed record AuthStatus(
    string ProviderId,
    string ProviderName,
    string Kind,
    AuthStateKind State,
    string? KeySource,   // "env:VAR", "file", or null
    bool CanUse,
    string? Message
);

/// <summary>
/// Authentication helpers: check auth state per provider and sign out (clear stored API keys).
/// </summary>
public static class Auth
{
    /// <summary>Assess auth state for every configured provider.</summary>
    public static List<AuthStatus> StatusAll(AppConfig cfg) =>
        cfg.Providers.Select(StatusFor).ToList();

    public static AuthStatus StatusFor(ProviderConfig p)
    {
        if (string.Equals(p.Kind, "antigravity", StringComparison.OrdinalIgnoreCase))
        {
            var bin = AntigravityCli.ResolveBinary(p);
            if (!AntigravityCli.IsInstalled(bin))
                return new AuthStatus(p.Id, p.Name, p.Kind, AuthStateKind.NotConfigured, "agy cli", false, $"'{bin}' CLI not found on PATH");

            var who = AntigravityCli.GetSignedInAccount(p);
            return who is not null
                ? new AuthStatus(p.Id, p.Name, p.Kind, AuthStateKind.Authenticated, $"agy ({who})", true, $"Signed in as {who}")
                : new AuthStatus(p.Id, p.Name, p.Kind, AuthStateKind.NotConfigured, "agy cli", false, "Not signed in — run /login or 'agy login'");
        }

        if (string.Equals(p.Kind, "gemini-cli", StringComparison.OrdinalIgnoreCase))
        {
            var bin = GeminiCli.ResolveBinary(p);
            if (!GeminiCli.IsInstalled(bin))
                return new AuthStatus(p.Id, p.Name, p.Kind, AuthStateKind.NotConfigured, "gemini cli", false, $"'{bin}' CLI not found (npm i -g @google/gemini-cli)");

            bool hasOauth = GeminiCli.HasCachedOAuth(p);
            var profileSource = string.IsNullOrWhiteSpace(p.ProfileDir) ? "~/.gemini" : $"profile:{Path.GetFileName(p.ProfileDir)}";
            return hasOauth
                ? new AuthStatus(p.Id, p.Name, p.Kind, AuthStateKind.Authenticated, $"oauth ({profileSource})", true, $"Google OAuth ready ({profileSource})")
                : new AuthStatus(p.Id, p.Name, p.Kind, AuthStateKind.Authenticated, $"cli ({profileSource})", true, $"Uses '{bin}' CLI ({profileSource})");
        }

        var key = p.ApiKey;
        if (string.IsNullOrEmpty(key))
        {
            // Local Ollama / custom localhost OpenAI-compatible servers don't need an API key,
            // and Gemini can automatically pick up GEMINI_API_KEY / GOOGLE_API_KEY from environment.
            var resolved = ConfigStore.ResolveKey(p);
            if (!string.IsNullOrEmpty(resolved))
                return new AuthStatus(p.Id, p.Name, p.Kind, AuthStateKind.FromEnvironment, "env:GEMINI/GOOGLE_API_KEY", true, "Key from environment");
            if (p.Kind == "openai" && (p.BaseUrl.Contains("localhost", StringComparison.OrdinalIgnoreCase) || p.BaseUrl.Contains("127.0.0.1", StringComparison.Ordinal)))
                return new AuthStatus(p.Id, p.Name, p.Kind, AuthStateKind.Authenticated, "local", true, "Local endpoint (no key required)");

            return new AuthStatus(p.Id, p.Name, p.Kind, AuthStateKind.NotConfigured, null, false, "No API key configured");
        }

        if (key.StartsWith("env:", StringComparison.OrdinalIgnoreCase))
        {
            var envName = key[4..];
            var value = ConfigStore.ResolveKey(p);
            if (string.IsNullOrEmpty(value))
                return new AuthStatus(p.Id, p.Name, p.Kind, AuthStateKind.NotConfigured, $"env:{envName}", false, $"Environment variable {envName} is not set");
            return new AuthStatus(p.Id, p.Name, p.Kind, AuthStateKind.FromEnvironment, $"env:{envName}", true, $"Key from ${envName}");
        }

        var src = key.StartsWith("ya29.", StringComparison.Ordinal) || key.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
            ? "oauth token"
            : "file";
        return new AuthStatus(p.Id, p.Name, p.Kind, AuthStateKind.Authenticated, src, true, "Key stored in config");
    }

    /// <summary>Sign out: clear stored API key for a provider (or all providers if id is null).</summary>
    public static bool SignOut(AppConfig cfg, string? providerId = null)
    {
        var removed = false;
        foreach (var p in cfg.Providers)
        {
            if (providerId is not null &&
                !string.Equals(p.Id, providerId, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(p.Name, providerId, StringComparison.OrdinalIgnoreCase))
                continue;

            if (!string.IsNullOrEmpty(p.ApiKey) && !p.ApiKey.StartsWith("env:", StringComparison.OrdinalIgnoreCase))
            {
                p.ApiKey = "";
                removed = true;
            }
        }
        if (removed) ConfigStore.Save(cfg);
        return removed;
    }

    /// <summary>Interactive sign-out picker when multiple providers are configured.</summary>
    public static void InteractiveSignOut(AppConfig cfg)
    {
        var withStoredKeys = cfg.Providers
            .Where(p => !string.IsNullOrEmpty(p.ApiKey) && !p.ApiKey.StartsWith("env:", StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (withStoredKeys.Count == 0)
        {
            AnsiConsole.MarkupLine("[dim]No stored API keys to clear (environment variable keys are not stored in config).[/]");
            return;
        }

        if (withStoredKeys.Count == 1)
        {
            SignOut(cfg, withStoredKeys[0].Id);
            AnsiConsole.MarkupLine($"[dim]Signed out from [bold]{Markup.Escape(withStoredKeys[0].Name)}[/].[/]");
            return;
        }

        const string all = "All providers";
        var choice = Ui.Choose("Sign out from which provider?",
            withStoredKeys.Select(p => p.Name).Append(all));

        if (choice == all)
        {
            SignOut(cfg);
            AnsiConsole.MarkupLine("[dim]Signed out from all providers. Stored API keys cleared.[/]");
            return;
        }

        var provider = withStoredKeys.First(x => x.Name == choice);
        SignOut(cfg, provider.Id);
        AnsiConsole.MarkupLine($"[dim]Signed out from [bold]{Markup.Escape(provider.Name)}[/].[/]");
    }
}
