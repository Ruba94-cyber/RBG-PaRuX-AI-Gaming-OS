using System.Globalization;
using System.Text;
using System.Text.Json;

namespace PaRuX.Intelligence;

/// <summary>
/// Token usage of ONE reply exactly as the model server reported it (OpenAI-style "usage" frame and/or
/// llama.cpp "timings"). Nothing here is estimated: a field the server did not send stays null and is
/// never filled from a guess.
/// </summary>
public sealed record ChatTokenUsage
{
    public int? PromptTokens { get; init; }
    public int? CompletionTokens { get; init; }
    /// <summary>Prompt cache tokens explicitly reported by the provider or by llama.cpp timings.</summary>
    public int? CachedPromptTokens { get; init; }
    public double? CompletionTokensPerSecond { get; init; }
    public double? PromptTokensPerSecond { get; init; }

    public int? TotalTokens => PromptTokens is { } p && CompletionTokens is { } c
        && p >= 0 && c >= 0 && (long)p + c <= int.MaxValue ? p + c : null;
    public bool HasAnyData => PromptTokens != null || CompletionTokens != null
        || CompletionTokensPerSecond != null || PromptTokensPerSecond != null;
}

internal readonly record struct ExplicitUsageSnapshot(bool Invalid, int? Prompt, int? Completion, int? Total,
    bool CacheInvalid = false, int? ExplicitCache = null, int? TimingCache = null, bool TimingPromptWithoutCache = false)
{
    internal bool HasCounts => Prompt.HasValue || Completion.HasValue || Total.HasValue;
}

public static class ChatTokenUsageParser
{
    /// <summary>
    /// Reads one SSE data payload. Returns null when it carries neither "usage" nor "timings".
    /// When both are present token counts come from "usage" (the server's own total) and speeds from "timings".
    /// </summary>
    public static ChatTokenUsage? TryParse(string? dataJson) => Observe(dataJson, out _);

    internal static ChatTokenUsage? Observe(string? dataJson, out ExplicitUsageSnapshot reported)
    {
        reported = default;
        if (string.IsNullOrWhiteSpace(dataJson)
            || (!dataJson.Contains("\"usage\"", StringComparison.OrdinalIgnoreCase)
                && !dataJson.Contains("\"timings\"", StringComparison.Ordinal)
                && !dataJson.Contains("\\u", StringComparison.Ordinal)))
            return null;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(dataJson);
            return ObserveElement(doc.RootElement, out reported);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            if (dataJson.Contains("\"usage\"", StringComparison.OrdinalIgnoreCase)) reported = new(true, null, null, null);
            return null;
        }
    }

    // The stream reader already parses structured frames to classify them.
    // Reuse that exact parse; ordinary token deltas incur no extra parsing.
    internal static ChatTokenUsage? ObserveElement(JsonElement root, out ExplicitUsageSnapshot reported)
    {
        reported = default;
        if (root.ValueKind != JsonValueKind.Object) return null;
        if (!TryUniqueProperty(root, "usage", out JsonElement usage, rejectCaseAlias: true))
        {
            reported = new(true, null, null, null);
            return null;
        }
        int? usagePrompt = null, usageCompletion = null;
        if (usage.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
        {
            if (usage.ValueKind != JsonValueKind.Object || !HasUniqueProperties(usage, except: "prompt_tokens_details")
                || !TryReportedCount(usage, "prompt_tokens", out usagePrompt)
                || !TryReportedCount(usage, "completion_tokens", out usageCompletion)
                || !TryReportedCount(usage, "total_tokens", out int? total)
                || (total is int statedTotal && ((usagePrompt ?? 0) > statedTotal
                    || (usageCompletion ?? 0) > statedTotal
                    || (usagePrompt is int knownPrompt && usageCompletion is int knownCompletion
                        && (long)knownPrompt + knownCompletion != statedTotal))))
            {
                reported = new(true, null, null, null);
                return null;
            }
            reported = new(false, usagePrompt, usageCompletion, total);
        }
        var (explicitCache, cacheInvalid) = ReadExplicitCache(usage, usagePrompt);
        bool explicitCacheObserved = explicitCache.HasValue || cacheInvalid;
        bool timingsUsable = TryUniqueProperty(root, "timings", out JsonElement timings)
            && (timings.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null
                || (timings.ValueKind == JsonValueKind.Object
                    && HasUniqueProperties(timings, except: explicitCacheObserved ? "cache_n" : null)));
        if (!timingsUsable && !explicitCacheObserved) return null;
        if (!timingsUsable) cacheInvalid = true;

        int? timingsPrompt = null, timingsCompletion = null, cached = null;
        bool timingPromptWithoutCache = false;
        double? genSpeed = null, promptSpeed = null;
        if (timingsUsable && timings.ValueKind == JsonValueKind.Object)
        {
            int? promptN = ReadCount(timings, "prompt_n");
            // A case alias is contradictory evidence, not an omitted cache prefix.
            if (!TryUniqueProperty(timings, "cache_n", out _, rejectCaseAlias: true)
                || !TryReportedCount(timings, "cache_n", out cached)
                || (explicitCache is int stated && cached is int measured && stated != measured))
                cacheInvalid = true;
            // llama.cpp reports only the freshly evaluated prompt tokens in prompt_n; the cached prefix is separate.
            if (!cacheInvalid && promptN is int p && (long)p + (cached ?? 0) <= int.MaxValue)
            {
                timingsPrompt = p + (cached ?? 0);
                timingPromptWithoutCache = !timings.TryGetProperty("cache_n", out _);
            }
            timingsCompletion = ReadCount(timings, "predicted_n");
            genSpeed = ReadRate(timings, "predicted_per_second");
            promptSpeed = ReadRate(timings, "prompt_per_second");
        }

        reported = reported with { CacheInvalid = cacheInvalid, ExplicitCache = explicitCache,
            TimingCache = cached, TimingPromptWithoutCache = timingPromptWithoutCache };
        var result = new ChatTokenUsage
        {
            PromptTokens = usagePrompt ?? timingsPrompt,
            CompletionTokens = usageCompletion ?? timingsCompletion,
            CachedPromptTokens = cacheInvalid ? null : explicitCache ?? cached,
            CompletionTokensPerSecond = genSpeed,
            PromptTokensPerSecond = promptSpeed
        };
        return result.HasAnyData ? result : null;
    }

    /// <summary>Folds a later frame into an earlier one: later non-null values win.</summary>
    public static ChatTokenUsage Merge(ChatTokenUsage? earlier, ChatTokenUsage later) => earlier == null ? later : new ChatTokenUsage
    {
        PromptTokens = later.PromptTokens ?? earlier.PromptTokens,
        CompletionTokens = later.CompletionTokens ?? earlier.CompletionTokens,
        CachedPromptTokens = later.CachedPromptTokens ?? earlier.CachedPromptTokens,
        CompletionTokensPerSecond = later.CompletionTokensPerSecond ?? earlier.CompletionTokensPerSecond,
        PromptTokensPerSecond = later.PromptTokensPerSecond ?? earlier.PromptTokensPerSecond
    };

    private static bool TryUniqueProperty(JsonElement obj, string name, out JsonElement value,
        bool rejectCaseAlias = false)
    {
        value = default;
        foreach (JsonProperty property in obj.EnumerateObject())
        {
            if (!property.NameEquals(name))
            {
                if (rejectCaseAlias && property.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) return false;
                continue;
            }
            if (value.ValueKind != JsonValueKind.Undefined) return false;
            value = property.Value;
        }
        return true;
    }

    private static (int? Count, bool Invalid) ReadExplicitCache(JsonElement usage, int? prompt)
    {
        if (usage.ValueKind != JsonValueKind.Object) return (null, false);
        if (!TryUniqueProperty(usage, "prompt_tokens_details", out JsonElement details, rejectCaseAlias: true)) return (null, true);
        if (details.ValueKind == JsonValueKind.Undefined) return (null, false);
        if (details.ValueKind != JsonValueKind.Object || !HasUniqueProperties(details)
            || !TryUniqueProperty(details, "cached_tokens", out _, rejectCaseAlias: true)
            || !TryReportedCount(details, "cached_tokens", out int? cache)) return (null, true);
        if (cache is null) return (null, false);
        return prompt is int input && cache <= input ? (cache, false) : (null, true);
    }

    private static bool HasUniqueProperties(JsonElement obj, string? except = null)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (JsonProperty property in obj.EnumerateObject())
            if ((except is null || !property.NameEquals(except)) && !names.Add(property.Name)) return false;
        return true;
    }

    private static bool TryReportedCount(JsonElement obj, string name, out int? count)
    {
        count = null;
        if (!TryUniqueProperty(obj, name, out JsonElement value, rejectCaseAlias: true)) return false;
        if (value.ValueKind == JsonValueKind.Undefined) return true;
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out int number) || number < 0)
            return false;
        count = number;
        return true;
    }

    private static int? ReadCount(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out JsonElement v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out int n) && n >= 0 ? n : null;

    private static double? ReadRate(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out JsonElement v) && v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out double d)
            && double.IsFinite(d) && d > 0 ? d : null;
}

public sealed record ChatUsageSummary(int Replies, int RepliesWithUsage, long PromptTokens, long CompletionTokens)
{
    public int RepliesWithPromptCount { get; init; }
    public int RepliesWithCompletionCount { get; init; }
}

public static class ChatTokenUsageFormatter
{
    /// <summary>One-line indicator under a reply, or null when the server reported nothing.</summary>
    public static string? FormatLine(ChatTokenUsage? usage, bool italian)
    {
        if (usage == null || !usage.HasAnyData) return null;
        var parts = new List<string>();
        if (usage.PromptTokens is { } p) parts.Add(N(p) + (italian ? " in ingresso" : " in"));
        if (usage.CompletionTokens is { } c) parts.Add(N(c) + (italian ? " in uscita" : " out"));
        if (usage.CompletionTokensPerSecond is { } s) parts.Add(s.ToString("0.0", CultureInfo.InvariantCulture) + " tok/s");
        else if (usage.PromptTokensPerSecond is { } promptRate)
            parts.Add(promptRate.ToString("0.0", CultureInfo.InvariantCulture) + (italian ? " tok/s sul prompt" : " prompt tok/s"));
        if (usage.CachedPromptTokens is { } k && k > 0) parts.Add(N(k) + (italian ? " dalla cache" : " cached"));
        return string.Join(" · ", parts);
    }

    public static ChatUsageSummary Summarize(IEnumerable<ChatTokenUsage?> repliesInOrder)
    {
        int replies = 0, withUsage = 0, withPrompt = 0, withCompletion = 0;
        long prompt = 0, completion = 0;
        foreach (ChatTokenUsage? u in repliesInOrder)
        {
            replies++;
            if (u == null || !u.HasAnyData) continue;
            withUsage++;
            if (u.PromptTokens is int p) { prompt += p; withPrompt++; }
            if (u.CompletionTokens is int c) { completion += c; withCompletion++; }
        }
        return new ChatUsageSummary(replies, withUsage, prompt, completion)
        {
            RepliesWithPromptCount = withPrompt,
            RepliesWithCompletionCount = withCompletion
        };
    }

    /// <summary>Text for the /usage command. Says plainly when the server reported no data.</summary>
    public static string BuildReport(ChatUsageSummary summary, ChatTokenUsage? last, bool italian)
    {
        var sb = new StringBuilder();
        if (summary.Replies == 0)
            return italian ? "Nessuna risposta completata in questa chat." : "No completed replies in this chat.";

        sb.Append(italian ? "Ultima risposta completata: " : "Last completed reply: ");
        string? lastLine = FormatLine(last, italian);
        if (last is { PromptTokens: null, CompletionTokens: null })
        {
            sb.Append(italian ? "conteggi dei token non riportati" : "token counts not reported");
            if (lastLine != null) sb.Append(" · ").Append(lastLine);
        }
        else
            sb.Append(lastLine ?? (italian ? "nessun dato riportato dal server" : "no data reported by the server"));
        sb.Append('\n');
        if (summary.RepliesWithUsage == 0)
        {
            sb.Append(italian
                ? "Nessun dato sull'uso dei token: il server del modello non ne ha riportati per le risposte di questa chat (alcuni provider non inviano i conteggi)."
                : "No token usage yet: the model server reported none for the replies in this chat (some providers do not send counts).");
            return sb.ToString();
        }
        // A provider can report only completion counts, or only timings.
        // Never render an absent prompt/completion count as a measured zero.
        sb.Append(italian ? "Questa chat: " : "This chat: ");
        if (summary.RepliesWithPromptCount > 0)
            sb.Append(N(summary.PromptTokens)).Append(italian ? " token in ingresso" : " tokens in");
        else
            sb.Append(italian ? "token in ingresso non riportati" : "input token counts not reported");
        if (summary.RepliesWithPromptCount > 0 && summary.RepliesWithPromptCount < summary.Replies)
            sb.Append(" (").Append(summary.RepliesWithPromptCount).Append('/').Append(summary.Replies)
                .Append(italian ? " risposte)" : " replies)");
        sb.Append(", ");
        if (summary.RepliesWithCompletionCount > 0)
            sb.Append(N(summary.CompletionTokens)).Append(italian ? " in uscita" : " out");
        else
            sb.Append(italian ? "token in uscita non riportati" : "output token counts not reported");
        if (summary.RepliesWithCompletionCount > 0 && summary.RepliesWithCompletionCount < summary.Replies)
            sb.Append(" (").Append(summary.RepliesWithCompletionCount).Append('/').Append(summary.Replies)
                .Append(italian ? " risposte)" : " replies)");
        sb.Append(italian ? ", su " : ", over ")
          .Append(summary.RepliesWithUsage).Append(italian ? " risposte con dati" : " replies with data");
        if (summary.RepliesWithUsage < summary.Replies)
            sb.Append(italian ? " (" + (summary.Replies - summary.RepliesWithUsage) + " senza dati dal server)" : " (" + (summary.Replies - summary.RepliesWithUsage) + " without server data)");
        sb.Append(italian ? ". Valori riportati dal server, non stimati." : ". Values reported by the server, not estimated.");
        return sb.ToString();
    }

    private static string N(long n) => n.ToString("N0", CultureInfo.InvariantCulture);
}
