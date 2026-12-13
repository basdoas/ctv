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
        var key = p.ApiKey;
        if (string.IsNullOrEmpty(key))
            return new AuthStatus(p.Id, p.Name, p.Kind, AuthStateKind.NotConfigured, null, false, "No API key configured");

        if (key.StartsWith("env:", StringComparison.OrdinalIgnoreCase))
        {
            var envName = key[4..];
            var value = Environment.GetEnvironmentVariable(envName);
            if (string.IsNullOrEmpty(value))
                return new AuthStatus(p.Id, p.Name, p.Kind, AuthStateKind.NotConfigured, $"env:{envName}", false, $"Environment variable {envName} is not set");
            return new AuthStatus(p.Id, p.Name, p.Kind, AuthStateKind.FromEnvironment, $"env:{envName}", true, $"Key from ${envName}");
        }

        return new AuthStatus(p.Id, p.Name, p.Kind, AuthStateKind.Authenticated, "file", true, "Key stored in config");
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
