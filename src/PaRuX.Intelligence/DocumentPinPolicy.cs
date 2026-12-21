using System.Text;

namespace PaRuX.Intelligence;

public sealed record PinCandidate(string Name, string? Text, bool Found)
{
    public bool Ambiguous { get; init; }
    public bool PreviousIndexedVersion { get; init; }
    public bool IndexedPrefixClipped { get; init; }
    public bool ConflictingIndex { get; init; }
    public bool ScopeUnconfirmed { get; init; }
    public bool ExactPinRetired { get; init; }
}

public sealed record PinnedDocumentPlan(string Name, bool Included, bool Truncated, int Tokens, string Text, string? Problem);

public sealed record DocumentPinPlan(
    IReadOnlyList<PinnedDocumentPlan> Documents, int BudgetTokens, int UsedTokens, bool ExceedsBudget, bool TokensEstimated);

/// <summary>
/// Pins documents into a workspace prompt under a hard token budget. Documents are taken in pin order;
/// one that does not fit is truncated to the remaining budget (when enough remains to be useful) or left
/// out, and the plan says so (ExceedsBudget) so the UI can warn instead of silently dropping text.
/// </summary>
public static class DocumentPinPolicy
{
    public const int DefaultBudgetTokens = 2_000;
    public const int MinBudgetTokens = 256;
    public const int MaxBudgetTokens = 32_000;
    public const int MaxPins = 5;
    public const int MinUsefulTokens = 120;

    public static int ClampBudget(int? requested) =>
        Math.Clamp(requested ?? DefaultBudgetTokens, MinBudgetTokens, MaxBudgetTokens);

    /// <param name="countTokens">Real tokenizer when available; null falls back to the planner's estimate and flags the plan as estimated.</param>
    public static DocumentPinPlan Plan(IReadOnlyList<PinCandidate> pins, int budgetTokens, Func<string, int>? countTokens = null)
    {
        int budget = ClampBudget(budgetTokens);
        Func<string, int> count = countTokens ?? ConversationWindowPlanner.EstimateTokens;
        var docs = new List<PinnedDocumentPlan>();
        int used = 0;
        bool exceeds = pins.Count > MaxPins;
        foreach (PinCandidate pin in pins.Take(MaxPins))
        {
            if (pin.ScopeUnconfirmed || pin.ExactPinRetired || pin.Ambiguous || pin.PreviousIndexedVersion || pin.ConflictingIndex || !pin.Found || string.IsNullOrWhiteSpace(pin.Text))
            {
                docs.Add(new PinnedDocumentPlan(pin.Name, false, false, 0, string.Empty,
                    pin.ScopeUnconfirmed ? "pin_scope_unconfirmed" : pin.ExactPinRetired ? "exact_pin_retired" : pin.Ambiguous ? "ambiguous_name" : pin.PreviousIndexedVersion ? "previous_indexed_version"
                        : pin.ConflictingIndex ? "conflicting_index" : pin.Found ? "empty" : "not_found"));
                continue;
            }
            int remaining = budget - used;
            int full = count(pin.Text);
            if (full <= remaining)
            {
                docs.Add(new PinnedDocumentPlan(pin.Name, true, pin.IndexedPrefixClipped, full, pin.Text,
                    pin.IndexedPrefixClipped ? "indexed_excerpt_limit" : null));
                used += full;
                continue;
            }
            exceeds = true;
            if (remaining < MinUsefulTokens)
            {
                docs.Add(new PinnedDocumentPlan(pin.Name, false, false, 0, string.Empty, "over_budget"));
                continue;
            }
            string cut = CutToTokens(pin.Text, remaining, count);
            int cutTokens = count(cut);
            docs.Add(new PinnedDocumentPlan(pin.Name, cut.Length > 0, true, cutTokens, cut,
                cut.Length > 0 && pin.IndexedPrefixClipped ? "indexed_excerpt_and_token_limit" : "truncated"));
            used += cutTokens;
        }
        return new DocumentPinPlan(docs, budget, used, exceeds, countTokens == null);
    }

    private static string CutToTokens(string text, int maxTokens, Func<string, int> count)
    {
        int lo = 0, hi = text.Length;
        while (lo < hi)
        {
            int mid = (lo + hi + 1) / 2;
            int prefix = mid < text.Length && char.IsHighSurrogate(text[mid - 1]) ? mid - 1 : mid;
            if (count(text.Substring(0, prefix)) <= maxTokens) lo = mid; else hi = mid - 1;
        }
        if (lo > 0 && lo < text.Length && char.IsHighSurrogate(text[lo - 1])) lo--;
        return text.Substring(0, lo).TrimEnd();
    }

    public static string? FormatWarning(DocumentPinPlan plan, bool italian)
    {
        if (!plan.ExceedsBudget && plan.Documents.All(d => d.Problem == null)) return null;
        var sb = new StringBuilder();
        string approx = plan.TokensEstimated ? "~" : string.Empty;
        var culture = System.Globalization.CultureInfo.GetCultureInfo(italian ? "it-IT" : "en-US");
        if (plan.ExceedsBudget)
            sb.Append(italian
                ? string.Create(culture, $"I documenti fissati superano il budget di {plan.BudgetTokens:N0} token ({approx}{plan.UsedTokens:N0} usati): ")
                : string.Create(culture, $"Pinned documents exceed the {plan.BudgetTokens:N0}-token budget ({approx}{plan.UsedTokens:N0} used): "));
        var notes = new List<string>();
        if (plan.Documents.Any(d => d.Problem == "pin_scope_unconfirmed"))
            notes.Add(italian
                ? "Documenti fissati non inclusi: non è stato possibile confermare le fonti selezionate; riprova"
                : "Pinned documents withheld: the selected sources could not be confirmed; retry");
        foreach (PinnedDocumentPlan d in plan.Documents)
        {
            switch (d.Problem)
            {
                case "truncated": notes.Add(italian ? d.Name + " troncato" : d.Name + " truncated"); break;
                case "indexed_excerpt_limit": notes.Add(italian
                    ? d.Name + ": è incluso solo un estratto dell’indice; il testo successivo non è stato verificato"
                    : d.Name + ": only a bounded indexed excerpt is included; later text was not checked"); break;
                case "indexed_excerpt_and_token_limit": notes.Add(italian
                    ? d.Name + ": estratto dell’indice ridotto per il budget di token; il testo fuori dall’estratto non è stato verificato"
                    : d.Name + ": bounded indexed excerpt shortened to fit the token budget; text outside the excerpt was not checked"); break;
                case "exact_pin_retired": notes.Add(italian
                    ? d.Name + " escluso: la copia indicizzata non coincide più con quella selezionata; selezionala di nuovo"
                    : d.Name + " left out: the indexed copy no longer matches the selected copy; select it again"); break;
                case "conflicting_index": notes.Add(italian
                    ? d.Name + " escluso: i passaggi indicizzati non concordano; ripeti la scansione della fonte"
                    : d.Name + " left out: indexed passages disagree; rescan the source"); break;
                case "over_budget": notes.Add(italian ? d.Name + " escluso" : d.Name + " left out"); break;
                case "not_found": notes.Add(italian ? d.Name + " non trovato nell'indice" : d.Name + " not found in the index"); break;
                case "ambiguous_name": notes.Add(italian
                    ? d.Name + " escluso: più documenti indicizzati hanno questo nome nella fonte scelta"
                    : d.Name + " left out: more than one indexed document in the selected source has that name"); break;
                case "previous_indexed_version": notes.Add(italian
                    ? d.Name + " escluso: è rimasta solo la versione indicizzata precedente; ripeti la scansione della fonte"
                    : d.Name + " left out: only the previous indexed version is available; rescan the source"); break;
                case "empty": notes.Add(italian ? d.Name + " vuoto" : d.Name + " is empty"); break;
            }
        }
        sb.Append(string.Join("; ", notes)).Append('.');
        if (plan.TokensEstimated) sb.Append(italian ? " (conteggio stimato)" : " (estimated count)");
        return sb.ToString();
    }
}
