using Spectre.Console;

namespace Ctv;

/// <summary>Returned by <see cref="SafetyGate.RequestApproval"/>.</summary>
public enum PermissionOutcome { Allow, Deny }

/// <summary>
/// Central permission gate for file reads and shell commands.
///
/// Permission levels (checked in order):
///   1. AutoApprove flag in config  → always allow
///   2. Session-allow-all           → always allow (until process exits)
///   3. Persistent AllowedActions   → allow if action key is in the list
///   4. Session allow-list          → allow if added earlier this session
///   5. Interactive prompt          → ask the user, record the answer
/// </summary>
public static class SafetyGate
{
    // In-memory, cleared on /clear or process exit.
    static readonly HashSet<string> _sessionAllowed =
        new(StringComparer.Ordinal);
    static readonly HashSet<string> _turnAllowed =
        new(StringComparer.Ordinal);
    static bool _sessionAllowAll;

    // ── Action key helpers ─────────────────────────────────────────────────
    /// <summary>Legacy key retained for reading old configuration files.</summary>
    public const string FileReadKey = "file:read";
    /// <summary>Key for a specific canonical file path.</summary>
    public static string FileReadPathKey(string fullPath) => $"file:read:{fullPath}";
    /// <summary>Key for a specific shell command string.</summary>
    public static string ShellKey(string cmd) => $"shell:{cmd}";

    // ── Main entry point ──────────────────────────────────────────────────
    /// <param name="action">Normalised key string stored in the allow-list.</param>
    /// <param name="label">Human-readable description shown in the prompt.</param>
    /// <param name="forceApproval">Require a fresh decision even when auto-approve or an allow-list entry exists.</param>
    public static PermissionOutcome RequestApproval(
        string action, string label, AppConfig cfg, bool forceApproval = false)
    {
        // Fast-path checks (no UI). Dangerous operations opt out of these paths.
        if (!forceApproval)
        {
            if (cfg.AutoApprove || _sessionAllowAll) return PermissionOutcome.Allow;
            if (cfg.AllowedActions.Contains(action, StringComparer.Ordinal))
                return PermissionOutcome.Allow;
            if (_sessionAllowed.Contains(action) || _turnAllowed.Contains(action))
                return PermissionOutcome.Allow;
        }

        if (Console.IsInputRedirected)
        {
            // Non-interactive fallback: never approve implicitly.
            return PermissionOutcome.Deny;
        }

        return VibeScreen.ShowApprovalModal(action, label, cfg);
    }

    // ── Session management ────────────────────────────────────────────────
    /// <summary>Resets turn-scoped permissions at the start of an agent step.</summary>
    public static void ResetTurn()
    {
        _turnAllowed.Clear();
    }

    /// <summary>Remembers an action for the rest of this session ("Allow for this session").</summary>
    public static void AllowForSession(string action) => _sessionAllowed.Add(action);

    /// <summary>Drops all session-scoped permissions (called by /clear).</summary>
    public static void ClearSession()
    {
        _turnAllowed.Clear();
        _sessionAllowed.Clear();
        _sessionAllowAll = false;
    }

    /// <summary>Remove one entry from the persistent allow-list.</summary>
    public static void RemoveAllowedAction(string action, AppConfig cfg)
    {
        cfg.AllowedActions.RemoveAll(a =>
            string.Equals(a, action, StringComparison.OrdinalIgnoreCase));
        ConfigStore.Save(cfg);
    }

    /// <summary>Disable AutoApprove and persist.</summary>
    public static void DisableAutoApprove(AppConfig cfg)
    {
        cfg.AutoApprove = false;
        ConfigStore.Save(cfg);
        _sessionAllowAll = false;
    }
}
