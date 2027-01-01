using System.Text;

namespace Ctv;

/// <summary>Builds a bounded, temporary model context without destroying the saved transcript.</summary>
public static class ChatCompressor
{
    /// <summary>
    /// Returns the original history when it fits, or a new compressed context when it does not.
    /// The input list and its messages are never modified.
    /// </summary>
    public static List<ChatMessage> Compress(List<ChatMessage> history, int maxTokens)
    {
        if (maxTokens <= 0 || Tokenizer.EstimateHistory(history) <= maxTokens) return history;
        if (history.Count == 0) return history;
        // Never split an assistant tool_call chain from its correlated results. A text-only
        // projection is safe for every provider and preserves the information in a summary.
        if (history.Any(x => x.Role == "tool" || x.ToolCalls is { Count: > 0 }))
            return Compress(NativeAgentRuntime.ForLegacyProvider(history), maxTokens);
        if (history.Count <= 2) return FitWithoutSummary(history, maxTokens);

        const int keepHead = 1;
        const int desiredTail = 3;
        var middle = history.Skip(keepHead)
            .Take(Math.Max(0, history.Count - keepHead - desiredTail))
            .ToList();
        if (middle.Count == 0) return FitWithoutSummary(history, maxTokens);

        string summary = BuildSummary(middle);
        var compressed = new List<ChatMessage>
        {
            history[0],
            new("user", summary),
        };
        compressed.AddRange(history.TakeLast(desiredTail));

        // Prefer retaining recent messages; drop older tail entries before shortening the summary.
        while (Tokenizer.EstimateHistory(compressed) > maxTokens && compressed.Count > 3)
            compressed.RemoveAt(2);

        var overhead = new List<ChatMessage>();
        for (int i = 0; i < compressed.Count; i++)
            if (i != 1) overhead.Add(compressed[i]);
        int availableTokens = maxTokens - (Tokenizer.EstimateHistory(overhead) + 4);
        int maxSummaryChars = availableTokens <= 0 ? 0 : availableTokens * 4;
        compressed[1] = new ChatMessage("user", Truncate(compressed[1].Content, maxSummaryChars));
        if (Tokenizer.EstimateHistory(compressed) <= maxTokens) return compressed;

        // Extremely small budgets may not fit even the first message and summary. Keep a useful
        // summary-only context rather than exceeding the provider limit.
        var fallback = new List<ChatMessage> { new("user", Truncate(summary, maxSummaryChars)) };
        return Tokenizer.EstimateHistory(fallback) <= maxTokens ? fallback : new List<ChatMessage>();
    }

    static string BuildSummary(IReadOnlyList<ChatMessage> middle)
    {
        var summary = new StringBuilder();
        summary.AppendLine("[Previous conversation summary]");
        var userMessages = middle.Where(x => x.Role == "user").Select(x => x.Content).ToList();
        var assistantMessages = middle.Where(x => x.Role == "assistant").Select(x => x.Content).ToList();
        var toolMessages = middle.Where(x => x.Role == "tool").Select(x => x.Content).ToList();
        AppendMessages(summary, "User asked about:", userMessages);
        AppendMessages(summary, "Assistant responded:", assistantMessages);
        AppendMessages(summary, "Tool context:", toolMessages);
        summary.AppendLine($"[{middle.Count} messages compressed into this summary]");
        return summary.ToString();
    }

    static void AppendMessages(StringBuilder summary, string label, IEnumerable<string> messages)
    {
        var values = messages.Take(5).ToArray();
        if (values.Length == 0) return;
        summary.AppendLine(label);
        foreach (string value in values) summary.AppendLine("- " + Tokenizer.Truncate(value, 100));
    }

    static List<ChatMessage> FitWithoutSummary(IReadOnlyList<ChatMessage> history, int maxTokens)
    {
        var result = history.Select(x => x with { }).ToList();
        while (result.Count > 1 && Tokenizer.EstimateHistory(result) > maxTokens) result.RemoveAt(0);
        if (result.Count == 0) return result;

        int availableTokens = maxTokens - 4; // one message's role/formatting overhead
        int maxChars = availableTokens <= 0 ? 0 : availableTokens * 4;
        result[^1] = result[^1] with { Content = Truncate(result[^1].Content, maxChars) };
        return Tokenizer.EstimateHistory(result) <= maxTokens ? result : new List<ChatMessage>();
    }

    static string Truncate(string value, int maxChars)
    {
        if (maxChars <= 0) return "";
        if (value.Length <= maxChars) return value;
        if (maxChars <= 3) return new string('.', maxChars);
        return value[..(maxChars - 3)] + "...";
    }
}
