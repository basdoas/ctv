namespace Ctv;

/// <summary>One selectable model entry associated with a specific logged-in account.</summary>
public sealed record AccountModelEntry(
    ProviderConfig Account,
    string Model,
    bool IsActiveAccount)
{
    public string DisplayLabel => $"{Model}  ·  {Account.Name}";
}

/// <summary>
/// Multi-account model discovery and automatic quota/rate-limit failover across all logged-in accounts.
/// </summary>
public static class AccountRouter
{
    static readonly string[] QuotaKeywords =
    {
        "HTTP 429",
        "429",
        "RESOURCE_EXHAUSTED",
        "rate_limit",
        "rate limit",
        "ratelimit",
        "quota",
        "insufficient_quota",
        "too many requests",
        "capacity",
        "overloaded",
        "exhausted",
        "credits",
    };

    /// <summary>Returns true when an exception indicates account quota, credit exhaustion, or rate limiting.</summary>
    public static bool IsQuotaOrRateLimitError(Exception ex)
    {
        var msg = ex.Message;
        if (string.IsNullOrWhiteSpace(msg)) return false;
        foreach (var kw in QuotaKeywords)
        {
            if (msg.Contains(kw, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    /// <summary>
    /// Fetches available models across ALL configured accounts in parallel (with a short per-account timeout).
    /// Accounts whose live model list cannot be fetched still contribute their configured model so every
    /// logged-in account is always visible in <c>/model</c>.
    /// </summary>
    public static async Task<(List<AccountModelEntry> Entries, List<string> Warnings)> ListAllAccountModelsAsync(
        AppConfig cfg,
        CancellationToken ct = default)
    {
        var active = cfg.Active();
        var entries = new List<AccountModelEntry>();
        var warnings = new List<string>();

        var tasks = cfg.Providers.Select(async account =>
        {
            bool isActive = account == active;
            var status = Auth.StatusFor(account);
            if (!status.CanUse && account.Kind != "openai")
            {
                var fallback = !string.IsNullOrWhiteSpace(account.Model)
                    ? new List<string> { account.Model }
                    : new List<string>();
                return (account, isActive, Models: fallback, Warning: $"{account.Name}: {status.Message}");
            }

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(8));
            try
            {
                var models = await Providers.ListModelsAsync(account, timeoutCts.Token);
                if (models.Count == 0 && !string.IsNullOrWhiteSpace(account.Model))
                    models.Add(account.Model);
                return (account, isActive, Models: models, Warning: (string?)null);
            }
            catch (Exception ex)
            {
                var fallback = !string.IsNullOrWhiteSpace(account.Model)
                    ? new List<string> { account.Model }
                    : new List<string>();
                var shortErr = ex.Message.Length > 100 ? ex.Message[..100] + "…" : ex.Message;
                return (account, isActive, Models: fallback, Warning: $"{account.Name}: {shortErr}");
            }
        }).ToList();

        var results = await Task.WhenAll(tasks);

        // Put active account's models first, followed by all other accounts in order.
        foreach (var r in results.OrderByDescending(x => x.isActive))
        {
            if (!string.IsNullOrEmpty(r.Warning))
                warnings.Add(r.Warning);

            foreach (var model in r.Models)
            {
                entries.Add(new AccountModelEntry(r.account, model, r.isActive));
            }
        }

        return (entries, warnings);
    }

    /// <summary>
    /// Returns ordered backup accounts to try when <paramref name="primary"/> hits a quota or rate-limit error.
    /// Prioritizes:
    ///   1. Same provider Kind (or Gemini API Key ↔ Gemini CLI)
    ///   2. Other usable accounts in configuration order
    /// </summary>
    public static List<(ProviderConfig Account, string EffectiveModel)> GetFailoverCandidates(
        AppConfig cfg,
        ProviderConfig primary)
    {
        var candidates = new List<(ProviderConfig Account, string EffectiveModel, int Priority)>();

        foreach (var p in cfg.Providers)
        {
            if (p.Id == primary.Id) continue;

            var status = Auth.StatusFor(p);
            // Local OpenAI-compatible endpoints (e.g. Ollama) can have empty API keys
            bool usable = status.CanUse ||
                          (p.Kind == "openai" && p.BaseUrl.Contains("localhost", StringComparison.OrdinalIgnoreCase));
            if (!usable) continue;

            bool sameKind = string.Equals(p.Kind, primary.Kind, StringComparison.OrdinalIgnoreCase);
            bool bothGemini = IsGeminiFamily(p.Kind) && IsGeminiFamily(primary.Kind);

            int priority = sameKind ? 0 : bothGemini ? 1 : 2;
            string modelToUse = sameKind && !string.IsNullOrWhiteSpace(primary.Model)
                ? primary.Model
                : p.Model;

            if (string.IsNullOrWhiteSpace(modelToUse)) continue;
            candidates.Add((p, modelToUse, priority));
        }

        return candidates
            .OrderBy(c => c.Priority)
            .Select(c => (c.Account, c.EffectiveModel))
            .ToList();
    }

    static bool IsGeminiFamily(string kind) =>
        kind is "gemini" or "gemini-cli";

    /// <summary>Generates a unique account ID and display name so new logins never overwrite existing accounts.</summary>
    public static (string Id, string Name) AllocateAccountIdentity(
        AppConfig cfg,
        string baseId,
        string baseName,
        string? accountLabel)
    {
        var cleanLabel = accountLabel?.Trim() ?? "";
        if (cleanLabel.Length > 0)
        {
            var slug = Slugify(cleanLabel);
            var candidateId = $"{baseId}-{slug}";
            int n = 2;
            while (cfg.Providers.Any(p => string.Equals(p.Id, candidateId, StringComparison.OrdinalIgnoreCase)))
                candidateId = $"{baseId}-{slug}-{n++}";
            return (candidateId, $"{baseName} ({cleanLabel})");
        }

        if (!cfg.Providers.Any(p => string.Equals(p.Id, baseId, StringComparison.OrdinalIgnoreCase)))
            return (baseId, baseName);

        int idx = 2;
        while (cfg.Providers.Any(p => string.Equals(p.Id, $"{baseId}-{idx}", StringComparison.OrdinalIgnoreCase)))
            idx++;
        return ($"{baseId}-{idx}", $"{baseName} #{idx}");
    }

    static string Slugify(string text)
    {
        var chars = text.ToLowerInvariant()
            .Select(c => char.IsLetterOrDigit(c) ? c : '-')
            .ToArray();
        var s = new string(chars).Trim('-');
        return s.Length > 0 ? s : "acct";
    }
}
