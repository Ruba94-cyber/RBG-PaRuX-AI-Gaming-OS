using System;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using PaRuX.Contracts;

namespace PaRuX.Services;

internal sealed record ComicStoryCommand(string Text, int Count, bool Discuss, bool Valid, bool ReviseEnding = false, ComicPanelField EditPanelField = ComicPanelField.None, bool ReviseNarrative = false, int? MovePanelTo = null, bool RemovePanel = false, bool AppendPanel = false, string? AppendImagePrompt = null, ComicPanelRevision? PanelRevision = null, int? DiscussPanel = null, bool RestorePreviousDraft = false, bool RenameTitle = false, bool EditContinuity = false, int? InsertAfter = null, bool ReplaceNarrative = false, int? SwapPanelWith = null, int? InsertBefore = null, int? CopyCaptionTo = null, bool SwapOnlyImagePrompts = false, bool RestorePanelFieldFromPrevious = false, string? PairedImagePrompt = null, bool SwapOnlyCaptions = false, int? InsertCopiedCaptionAfter = null, bool RequireSavedCharacter = false, bool DuplicatePanelWithVisualChange = false, int? ReuseVisualPromptIn = null, bool ReplaceEnding = false, ComicPanelSplit.Edit? SplitPanel = null)
{
    internal bool RevisesText => ReviseEnding || ReviseNarrative || PanelRevision is not null;
    internal bool EditsPanels => EditPanelField != ComicPanelField.None || MovePanelTo.HasValue || SwapPanelWith.HasValue || CopyCaptionTo.HasValue || ReuseVisualPromptIn.HasValue || InsertCopiedCaptionAfter.HasValue || PairedImagePrompt is not null || RemovePanel || AppendPanel || SplitPanel is not null;
    internal bool RevisesSavedDraft => RevisesText || EditsPanels || RestorePreviousDraft || RenameTitle || EditContinuity || ReplaceNarrative || ReplaceEnding;
}

internal enum ComicDiscussionControl { None, Enter, Exit }

internal static class ComicStoryChat
{
    // A count is one terminal token. Earlier “in” or “with” in the topic must not consume the actual count clause.
    private static readonly Regex Create = new(
        @"\A(?:(?:creami|crea|scrivimi|scrivi|inventami|inventa) una storia su (?<topic>.+?) (?:con|in) (?:un['’](?=immagine)|(?<count>[^\s]+) )(?:immagin[ei] a fumetto|vignett[ae])|(?:create|make|write)(?: me)? a story about (?<topic>.+?) (?:with|in) (?<count>[^\s]+) comic (?:panels?|images?))[.!?]?\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(50));

    // Common direct comic wording uses the same saved text-draft route. Detect
    // malformed forms separately so an ambiguous count cannot fall through as Chat.
    private static readonly Regex DirectComic = new(
        @"\A(?:(?:creami|crea|scrivimi|scrivi|inventami|inventa) un fumetto su (?<topic>.+?) (?:con|in) (?<count>[^\s]+) vignett[ae]|(?:create|make|write)(?: me)? a comic about (?<topic>.+?) (?:with|in) (?<count>[^\s]+) (?:comic )?(?:panels?|images?))[.!?]?\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(50));

    private static readonly Regex CountedComic = new(
        @"\A(?:create|make|write)(?: me)? a (?<count>[^\s]+)-panel comic about (?<topic>.+?)[.!?]?\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(50));

    private static readonly Regex CountedComicPrefix = new(
        @"\A(?:create|make|write)(?: me)? a [^\s]+(?: or [^\s]+)?-panel comic about(?: |\z)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    private static readonly Regex RepeatedCountedComicClause = new(
        @"(?:\A| )(?:with|in) [^\s]+ (?:comic )?(?:panels?|images?)[.!?]?\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(50));

    private static readonly Regex MovePanel = new(
        @"\A(?:move comic panel (?<from>[1-9][0-9]?) to position (?<to>[1-9][0-9]?)|sposta la vignetta (?<from>[1-9][0-9]?) del fumetto alla posizione (?<to>[1-9][0-9]?))\.?\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    private static readonly Regex SwapPanels = new(
        @"\A(?:swap comic panels (?<first>[1-9][0-9]?) and (?<second>[1-9][0-9]?)|scambia le vignette (?<first>[1-9][0-9]?) e (?<second>[1-9][0-9]?) del fumetto)\.?\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    private static readonly Regex SwapImagePrompts = new(
        @"\A(?:swap image descriptions for comic panels (?<first>[1-9][0-9]?) and (?<second>[1-9][0-9]?)|scambia le descrizioni delle vignette (?<first>[1-9][0-9]?) e (?<second>[1-9][0-9]?) del fumetto)\.?\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    private static readonly Regex SwapCaptions = new(
        @"\A(?:swap captions for comic panels (?<first>[1-9][0-9]?) and (?<second>[1-9][0-9]?)|scambia le didascalie delle vignette (?<first>[1-9][0-9]?) e (?<second>[1-9][0-9]?) del fumetto)\.?\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    private static readonly Regex EditPanelPairTarget = new(
        @"\A(?:update the text of comic panel (?<number>[1-9][0-9]?)|aggiorna il testo della vignetta (?<number>[1-9][0-9]?) del fumetto)\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(50));

    private static readonly Regex CopyCaption = new(
        @"\A(?:copy the caption from comic panel (?<from>[1-9][0-9]?) to panel (?<to>[1-9][0-9]?)|copia la didascalia della vignetta (?<from>[1-9][0-9]?) del fumetto nella vignetta (?<to>[1-9][0-9]?))\.?\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    private static readonly Regex InsertCopiedCaption = new(
        @"\A(?:reuse the caption from comic panel (?<source>[1-9][0-9]?) in a new panel after (?<after>[1-9][0-9]?)|riusa la didascalia della vignetta (?<source>[1-9][0-9]?) del fumetto in una nuova vignetta dopo la vignetta (?<after>[1-9][0-9]?))\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    private static readonly Regex DuplicatePanel = new(
        @"\A(?:duplicate comic panel (?<source>[1-9][0-9]?) after panel (?<after>[1-9][0-9]?) with this visual change|duplica la vignetta (?<source>[1-9][0-9]?) del fumetto dopo la vignetta (?<after>[1-9][0-9]?) con questa modifica visiva)\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    private static readonly Regex RemovePanel = new(
        @"\A(?:remove comic panel (?<number>[1-9][0-9]?)|rimuovi la vignetta (?<number>[1-9][0-9]?) dal fumetto)\.?\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    private static readonly Regex InsertPanel = new(
        @"\A(?:insert a comic panel after (?<number>[1-9][0-9]?)|inserisci una vignetta del fumetto dopo la vignetta (?<number>[1-9][0-9]?))\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    private static readonly Regex InsertPanelBefore = new(
        @"\A(?:insert a comic panel before (?<number>[1-9][0-9]?)|inserisci una vignetta del fumetto prima della vignetta (?<number>[1-9][0-9]?))\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    private static readonly string[] English =
        ["one", "two", "three", "four", "five", "six", "seven", "eight", "nine", "ten", "eleven", "twelve"];
    private static readonly string[] Italian =
        ["una", "due", "tre", "quattro", "cinque", "sei", "sette", "otto", "nove", "dieci", "undici", "dodici"];

    internal const string RewriteNarrativeEnglish = "Rewrite the comic story text:";
    internal const string RewriteNarrativeItalian = "Rielabora il racconto del fumetto:";

    internal static ComicDiscussionControl DiscussionControl(string text) => text.Trim().ToLowerInvariant() switch
    {
        "discuss the comic story" or "parliamo del fumetto" => ComicDiscussionControl.Enter,
        "end comic discussion" or "fine discussione fumetto" => ComicDiscussionControl.Exit,
        _ => ComicDiscussionControl.None
    };

    internal static bool IsSavedStoryReading(string? text)
    {
        if (text is null || text.Length > 120 || text.Any(char.IsControl)) return false;
        string request = text.Trim();
        if (request.Length > 0 && request[^1] is '.' or '?' or '!') request = request[..^1];
        return request.Equals("Show the saved comic story", StringComparison.OrdinalIgnoreCase)
            || request.Equals("Mostra la storia salvata del fumetto", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsSavedStoryComparison(string? text)
    {
        if (text is null || text.Length > 120 || text.Any(char.IsControl)) return false;
        string request = text.Trim();
        if (request.Length > 0 && request[^1] is '.' or '?' or '!') request = request[..^1];
        return request.Equals("Compare the current and previous comic story", StringComparison.OrdinalIgnoreCase)
            || request.Equals("Confronta la storia attuale e precedente del fumetto", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsDraftRouteReview(string? text)
    {
        if (text is null || text.Length > 90 || text.Any(char.IsControl)) return false;
        string request = text.Trim();
        if (request.Length != 0 && request[^1] is '.' or '?') request = request[..^1];
        return request.Equals("Review comic draft routing", StringComparison.OrdinalIgnoreCase)
            || request.Equals("Mostra il percorso del modello del fumetto", StringComparison.OrdinalIgnoreCase);
    }

    // null is ordinary Chat; zero is a recognized local review with an unsupported ordinal.
    internal static int? ComparePreviousPanelNumber(string? text)
    {
        if (text is null || text.Length > 120 || text.Any(char.IsControl)) return null;
        string request = text.Trim();
        if (request.Length != 0 && request[^1] is '.' or '?' or '!') request = request[..^1];
        return Match("Compare the previous text of comic panel ") ?? Match("Confronta il testo precedente della vignetta ");

        int? Match(string prefix)
        {
            if (!request.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return null;
            var ordinal = request.AsSpan(prefix.Length);
            if (ordinal.IsEmpty) return null;
            foreach (char ch in ordinal)
                if (ch is < '0' or > '9') return null; // A continued sentence stays in general Chat.
            // A well-formed but unsupported number is still a local review request.
            // Refuse it rather than sending it on an ordinary model route.
            if (ordinal[0] == '0' || !int.TryParse(ordinal, NumberStyles.None, CultureInfo.InvariantCulture, out int number))
                return 0;
            return number <= ComicStoryDraft.MaximumPanels ? number : 0;
        }
    }

    // A continued sentence is ordinary Chat, not a local read command.
    internal static int? CurrentPanelNumber(string? text)
    {
        if (text is null || text.Length > 120 || text.Any(char.IsControl)) return null;
        string request = text.Trim();
        if (request.Length > 0 && request[^1] is '.' or '?' or '!') request = request[..^1];
        foreach (string prefix in new[] { "Show comic panel ", "Show the comic panel " })
            if (request.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return Ordinal(request.AsSpan(prefix.Length));

        const string italianStart = "Mostra la vignetta ";
        const string italianEnd = " del fumetto";
        return request.StartsWith(italianStart, StringComparison.OrdinalIgnoreCase)
            && request.EndsWith(italianEnd, StringComparison.OrdinalIgnoreCase)
            && request.Length > italianStart.Length + italianEnd.Length
            ? Ordinal(request.AsSpan(italianStart.Length, request.Length - italianStart.Length - italianEnd.Length)) : null;

        static int? Ordinal(ReadOnlySpan<char> value)
        {
            if (value.IsEmpty) return null;
            foreach (char ch in value)
                if (ch is < '0' or > '9') return null;
            return value[0] != '0' && int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int number)
                && number <= ComicStoryDraft.MaximumPanels ? number : 0;
        }
    }

    private static readonly Regex CompareCurrentPanels = new(
        @"\A(?:compare comic panels (?<first>[0-9]+) and (?<second>[0-9]+)|confronta le vignette (?<first>[0-9]+) e (?<second>[0-9]+) del fumetto)[.!?]?\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    // Non-numeric or continued questions stay in general Chat; numbered but
    // invalid selections are consumed locally and cannot reach a model.
    internal static (int First, int Second)? CurrentPanelPair(string? text)
    {
        if (text is null || text.Length > 120 || text.Any(char.IsControl)) return null;
        Match match = CompareCurrentPanels.Match(text.Trim());
        if (!match.Success) return null;
        int first = Ordinal(match.Groups["first"].ValueSpan);
        int second = Ordinal(match.Groups["second"].ValueSpan);
        return first == second || first == 0 || second == 0 ? (0, 0) : (first, second);

        static int Ordinal(ReadOnlySpan<char> value) =>
            value[0] != '0' && int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int number)
            && number <= ComicStoryDraft.MaximumPanels ? number : 0;
    }

    // A draft's panel array is mutable even though the records and their text are not.
    // Send an independent request copy and fence the exact reviewed text until publication.
    internal static ComicStoryDraft? CaptureRequestDraft(ComicStoryDraft? draft) =>
        draft is null ? null : draft with { Panels = draft.Panels.ToArray() };

    internal static bool MatchesRequestDraft(ComicStoryDraft? current, ComicStoryDraft? snapshot) =>
        current is null ? snapshot is null
            : snapshot is not null && current.Title == snapshot.Title && current.Narrative == snapshot.Narrative
                && current.Continuity == snapshot.Continuity && current.Panels.SequenceEqual(snapshot.Panels);

    private static ComicStoryCommand ParsePanelAddition(string text, int colon, int? after, int? before = null)
    {
        ComicStoryCommand Invalid() => new(string.Empty, 0, false, false, AppendPanel: true,
            InsertAfter: after, InsertBefore: before);
        if (text.Length <= colon + 1 || text.Length > 700 || after > ComicStoryDraft.MaximumPanels
            || before > ComicStoryDraft.MaximumPanels)
            return Invalid();
        if (!TrySplitPanelFields(text[(colon + 1)..], out string caption, out string prompt)) return Invalid();
        return new(caption, 0, false,
            ComicStoryDraft.ValidLine(caption, ComicStoryDraft.PanelFieldLimit(ComicPanelField.Caption))
            && ComicStoryDraft.ValidLine(prompt, ComicStoryDraft.PanelFieldLimit(ComicPanelField.ImagePrompt)),
            AppendPanel: true, AppendImagePrompt: prompt, InsertAfter: after, InsertBefore: before);
    }

    internal static ComicStoryCommand? ParseCaptionInsertion(string text)
    {
        text = text.Trim();
        string exact = text.TrimEnd('.');
        foreach (string prefix in new[] { "Reuse the caption from comic panel", "Riusa la didascalia della vignetta" })
        {
            if (!exact.Equals(prefix, StringComparison.OrdinalIgnoreCase) && !text.StartsWith(prefix + " ", StringComparison.OrdinalIgnoreCase)) continue;
            if (prefix.StartsWith("Riusa", StringComparison.Ordinal) && !text.Contains(" del fumetto", StringComparison.OrdinalIgnoreCase))
                continue;
            int colon = text.IndexOf(':');
            Match? target = text.Length <= 700 && colon >= 0 ? InsertCopiedCaption.Match(text[..colon]) : null;
            if (target?.Success != true)
                return new(string.Empty, 0, false, false, InsertCopiedCaptionAfter: 0);
            int source = int.Parse(target.Groups["source"].Value, CultureInfo.InvariantCulture);
            int after = int.Parse(target.Groups["after"].Value, CultureInfo.InvariantCulture);
            string prompt = text[(colon + 1)..].Trim();
            return new(string.Empty, source, false, source <= ComicStoryDraft.MaximumPanels && after <= ComicStoryDraft.MaximumPanels
                && ComicStoryDraft.ValidLine(prompt, ComicStoryDraft.PanelFieldLimit(ComicPanelField.ImagePrompt)),
                AppendImagePrompt: prompt, InsertCopiedCaptionAfter: after);
        }
        return null;
    }

    internal static ComicStoryCommand? ParseDuplicatePanel(string text)
    {
        text = text.Trim();
        bool Begins(string prefix) => text.TrimEnd('.', '?').Equals(prefix, StringComparison.OrdinalIgnoreCase)
            || text.StartsWith(prefix + " ", StringComparison.OrdinalIgnoreCase);
        if (!Begins("Duplicate comic panel")
            && !(Begins("Duplica la vignetta") && text.Contains(" del fumetto", StringComparison.OrdinalIgnoreCase)))
            return null;
        ComicStoryCommand Invalid() => new(string.Empty, 0, false, false, InsertCopiedCaptionAfter: 0, DuplicatePanelWithVisualChange: true);
        int colon = text.IndexOf(':');
        if (text.Length > 500 || colon < 0 || text.Any(char.IsControl) || text.IndexOfAny(['\u2028', '\u2029']) >= 0)
            return Invalid();
        Match target = DuplicatePanel.Match(text[..colon]);
        if (!target.Success) return Invalid();
        int source = int.Parse(target.Groups["source"].Value, CultureInfo.InvariantCulture);
        int after = int.Parse(target.Groups["after"].Value, CultureInfo.InvariantCulture);
        string visualChange = text[(colon + 1)..].Trim();
        return new(string.Empty, source, false, source <= ComicStoryDraft.MaximumPanels && after <= ComicStoryDraft.MaximumPanels
            && ComicStoryDraft.ValidLine(visualChange, ComicStoryDraft.PanelFieldLimit(ComicPanelField.ImagePrompt)),
            AppendImagePrompt: visualChange, InsertCopiedCaptionAfter: after, DuplicatePanelWithVisualChange: true);
    }

    private static bool TrySplitPanelFields(string arguments, out string caption, out string prompt)
    {
        caption = prompt = string.Empty;
        int separator = arguments.IndexOf('|');
        if (separator < 0 || arguments.LastIndexOf('|') != separator || arguments.Any(char.IsControl)) return false;
        caption = arguments[..separator].Trim();
        prompt = arguments[(separator + 1)..].Trim();
        return true;
    }

    internal static ComicStoryCommand? ParsePreviousPanelField(string text)
    {
        text = text.Trim();
        foreach (var (prefix, field) in new[]
        {
            ("Restore the previous caption for comic panel", ComicPanelField.Caption),
            ("Restore the previous image description for comic panel", ComicPanelField.ImagePrompt),
            ("Ripristina la didascalia precedente della vignetta", ComicPanelField.Caption),
            ("Ripristina la descrizione precedente della vignetta", ComicPanelField.ImagePrompt)
        })
        {
            if (!text.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
            var suffix = text.AsSpan(prefix.Length);
            if (!suffix.IsEmpty && suffix[0] is not (' ' or ':' or '.')) continue;
            if (!suffix.IsEmpty && suffix[^1] == '.') suffix = suffix[..^1];
            int number = 0;
            bool valid = suffix.Length is 2 or 3 && suffix[0] == ' ' && suffix[1] is >= '1' and <= '9'
                && (suffix.Length == 2 || suffix[2] is >= '0' and <= '9')
                && int.TryParse(suffix[1..], NumberStyles.None, CultureInfo.InvariantCulture, out number)
                && number <= ComicStoryDraft.MaximumPanels;
            return new(string.Empty, number, false, valid, EditPanelField: field, RestorePanelFieldFromPrevious: true);
        }
        return null;
    }

    internal static ComicStoryDraft? EditPanelWithSavedCharacter(ComicStoryDraft? draft, int number, string caption,
        string? prompt, bool hasVerifiedPin, string? selectedId, string? selectedDigest, string? draftId,
        string? draftDigest, out bool matchesReference)
    {
        matchesReference = hasVerifiedPin && !string.IsNullOrEmpty(selectedId) && !string.IsNullOrEmpty(selectedDigest)
            && selectedId == draftId && selectedDigest == draftDigest;
        return matchesReference && prompt is not null ? draft?.EditPanelText(number, caption, prompt) : null;
    }

    internal static ComicStoryCommand? ParseLiteralPanelPair(string text)
    {
        text = text.Trim();
        const string pairEnglish = "Update the text of comic panel";
        const string pairItalian = "Aggiorna il testo della vignetta";
        bool requireSavedCharacter = StripSavedCharacterPrefix("Using the same saved character, ", pairEnglish)
            || StripSavedCharacterPrefix("Con lo stesso personaggio salvato, ", pairItalian);

        bool StripSavedCharacterPrefix(string prefix, string pair)
        {
            if (!text.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return false;
            ReadOnlySpan<char> candidate = text.AsSpan(prefix.Length);
            if (!candidate.StartsWith(pair, StringComparison.OrdinalIgnoreCase)
                || (candidate.Length != pair.Length && candidate[pair.Length] is not (' ' or ':' or '.')))
                return false;
            text = text[prefix.Length..];
            return true;
        }

        string exact = text.EndsWith('.') ? text[..^1] : text;
        bool Starts(string prefix) => text.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
        if (exact.Equals(pairEnglish, StringComparison.OrdinalIgnoreCase) || Starts(pairEnglish + " ") || Starts(pairEnglish + ":")
            || (Starts(pairItalian + " ") && text.Contains(" del fumetto", StringComparison.OrdinalIgnoreCase))
            || requireSavedCharacter)
        {
            ComicStoryCommand InvalidPair() => new(string.Empty, 0, false, false, PairedImagePrompt: string.Empty, RequireSavedCharacter: requireSavedCharacter);
            int colon = text.IndexOf(':');
            if (text.Length > 700 || colon < 0 || text.IndexOfAny(['\u2028', '\u2029']) >= 0)
                return InvalidPair();
            Match target = EditPanelPairTarget.Match(text[..colon]);
            if (!target.Success || !TrySplitPanelFields(text[(colon + 1)..], out string caption, out string prompt))
                return InvalidPair();
            int number = int.Parse(target.Groups["number"].Value, CultureInfo.InvariantCulture);
            bool valid = number <= ComicStoryDraft.MaximumPanels
                && ComicStoryDraft.ValidLine(caption, ComicStoryDraft.PanelFieldLimit(ComicPanelField.Caption))
                && ComicStoryDraft.ValidLine(prompt, ComicStoryDraft.PanelFieldLimit(ComicPanelField.ImagePrompt));
            return new(caption, number, false, valid, PairedImagePrompt: prompt, RequireSavedCharacter: requireSavedCharacter);
        }
        return null;
    }

    private static readonly Regex ReuseVisualTarget = new(
        @"\A(?:reuse the image description from comic panel (?<from>[0-9]{1,2}) in panel (?<to>[0-9]{1,2}) with this visual change|riusa la descrizione dell['’]immagine della vignetta (?<from>[0-9]{1,2})(?: del fumetto)? nella vignetta (?<to>[0-9]{1,2}) con questa modifica visiva)\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    internal static ComicStoryCommand? ParseVisualPromptReuse(string text)
    {
        text = text.Trim();
        if (!text.StartsWith("Reuse the image description from comic panel ", StringComparison.OrdinalIgnoreCase)
            && !text.StartsWith("Riusa la descrizione dell’immagine della vignetta ", StringComparison.OrdinalIgnoreCase)
            && !text.StartsWith("Riusa la descrizione dell'immagine della vignetta ", StringComparison.OrdinalIgnoreCase))
            return null;
        ComicStoryCommand Invalid() => new(string.Empty, 0, Discuss: false, Valid: false, ReuseVisualPromptIn: 0);
        int colon = text.IndexOf(':');
        if (text.Length > 550 || colon < 0) return Invalid();
        Match match = ReuseVisualTarget.Match(text[..colon]);
        if (!match.Success || match.Groups["from"].Value[0] == '0' || match.Groups["to"].Value[0] == '0')
            return Invalid();
        int from = int.Parse(match.Groups["from"].Value, CultureInfo.InvariantCulture);
        int to = int.Parse(match.Groups["to"].Value, CultureInfo.InvariantCulture);
        string change = text[(colon + 1)..].Trim();
        return new(change, from, Discuss: false, Valid: from != to && from <= ComicStoryDraft.MaximumPanels
            && to <= ComicStoryDraft.MaximumPanels && ComicVisualReuse.ValidDirection(change), ReuseVisualPromptIn: to);
    }

    internal const string ReplaceEndingEnglish = "Replace the comic ending";
    internal const string ReplaceEndingItalian = "Sostituisci il finale del fumetto";

    internal static ComicStoryCommand? ParseLiteralEnding(string text)
    {
        text = text.Trim();
        foreach (string prefix in new[] { ReplaceEndingEnglish, ReplaceEndingItalian })
        {
            if (text.Equals(prefix, StringComparison.OrdinalIgnoreCase)
                || text.Equals(prefix + ".", StringComparison.OrdinalIgnoreCase))
                return new(string.Empty, 0, false, false, ReplaceEnding: true);
            if (!text.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
            int separator = prefix.Length;
            bool vertical = false;
            while (separator < text.Length && char.IsWhiteSpace(text[separator]))
            {
                char c = text[separator++];
                vertical |= c != '\t' && char.GetUnicodeCategory(c) != UnicodeCategory.SpaceSeparator;
            }
            if (separator == text.Length || text[separator] is not (':' or '：')) continue;
            // Keep a malformed explicit local command out of ordinary model routing.
            if (vertical || separator - prefix.Length > 8
                || text.Length > separator + ComicStoryDraft.MaximumEndingLength + 2)
                return new(string.Empty, 0, false, false, ReplaceEnding: true);
            string ending = text[(separator + 1)..].Trim();
            return new(ending, 0, false, ComicStoryDraft.ValidReplacementEnding(ending), ReplaceEnding: true);
        }
        return null;
    }

    internal static ComicStoryCommand? ParseLiteralPanelSplit(string text) =>
        ComicPanelSplit.Parse(text) is { } split
            ? new(string.Empty, split.Panel, Discuss: false, Valid: ComicPanelSplit.Valid(split), SplitPanel: split) : null;

    internal static ComicStoryCommand? Parse(string text)
    {
        if (ParseLiteralPanelSplit(text) is { } split) return split;
        text = text.Trim();
        if (ParseLiteralEnding(text) is { } replaceEnding) return replaceEnding;
        if (ParseVisualPromptReuse(text) is { } reuseVisual) return reuseVisual;
        if (ParsePreviousPanelField(text) is { } restoreField) return restoreField;
        string exact = text.EndsWith('.') ? text[..^1] : text;
        if (exact.Equals("Restore the previous comic draft", StringComparison.OrdinalIgnoreCase)
            || exact.Equals("Ripristina la bozza precedente del fumetto", StringComparison.OrdinalIgnoreCase))
            return new(string.Empty, 0, Discuss: false, Valid: true, RestorePreviousDraft: true);
        if (ParseLiteralPanelPair(text) is { } literalPair) return literalPair;
        foreach (string prefix in new[] { "Rename the comic", "Rinomina il fumetto" })
        {
            if (exact.Equals(prefix, StringComparison.OrdinalIgnoreCase))
                return new(string.Empty, 0, false, false, RenameTitle: true);
            if (!Starts(prefix + ":")) continue;
            string title = text[(prefix.Length + 1)..].Trim();
            return new(title, 0, false, ComicStoryDraft.ValidReplacementTitle(title), RenameTitle: true);
        }
        foreach (string prefix in new[] { "Change comic continuity", "Cambia la continuità del fumetto" })
        {
            if (exact.Equals(prefix, StringComparison.OrdinalIgnoreCase))
                return new(string.Empty, 0, false, false, EditContinuity: true);
            if (!Starts(prefix + ":")) continue;
            string continuity = text[(prefix.Length + 1)..].Trim();
            return new(continuity, 0, false, ComicStoryDraft.ValidReplacementContinuity(continuity), EditContinuity: true);
        }
        if (Starts("Insert a comic panel after ") || Starts("Inserisci una vignetta del fumetto dopo la vignetta ")
            || Starts("Insert a comic panel after:") || Starts("Inserisci una vignetta del fumetto dopo la vignetta:")
            || exact.Equals("Insert a comic panel after", StringComparison.OrdinalIgnoreCase)
            || exact.Equals("Inserisci una vignetta del fumetto dopo la vignetta", StringComparison.OrdinalIgnoreCase))
        {
            int colon = text.IndexOf(':');
            Match? target = text.Length <= 700 && colon >= 0 ? InsertPanel.Match(text[..colon]) : null;
            if (target?.Success != true)
                return new(string.Empty, 0, false, false, AppendPanel: true, InsertAfter: 0);
            int after = int.Parse(target.Groups["number"].Value, CultureInfo.InvariantCulture);
            return ParsePanelAddition(text, colon, after);
        }
        foreach (string prefix in new[] { "Insert a comic panel before", "Inserisci una vignetta del fumetto prima della vignetta" })
        {
            if (!exact.Equals(prefix, StringComparison.OrdinalIgnoreCase) && !Starts(prefix + " ") && !Starts(prefix + ":"))
                continue;
            int colon = text.IndexOf(':');
            Match? target = text.Length <= 700 && colon >= 0 ? InsertPanelBefore.Match(text[..colon]) : null;
            if (target?.Success != true)
                return new(string.Empty, 0, false, false, AppendPanel: true, InsertBefore: 0);
            int before = int.Parse(target.Groups["number"].Value, CultureInfo.InvariantCulture);
            return ParsePanelAddition(text, colon, after: null, before: before);
        }
        foreach (string prefix in new[] { "Add a comic panel", "Aggiungi una vignetta al fumetto" })
        {
            if (!text.Equals(prefix, StringComparison.OrdinalIgnoreCase) && !Starts(prefix + ":")) continue;
            return ParsePanelAddition(text, prefix.Length, after: null);
        }

        if (ParseDuplicatePanel(text) is { } duplicatePanel) return duplicatePanel;
        if (ParseCaptionInsertion(text) is { } captionInsertion) return captionInsertion;

        foreach (string prefix in new[] { "Copy the caption from comic panel", "Copia la didascalia della vignetta" })
        {
            if (!exact.Equals(prefix, StringComparison.OrdinalIgnoreCase) && !Starts(prefix + " ")) continue;
            if (prefix.StartsWith("Copia", StringComparison.Ordinal) && !text.Contains(" del fumetto", StringComparison.OrdinalIgnoreCase))
                continue;
            Match? positions = text.Length <= 128 ? CopyCaption.Match(text) : null;
            if (positions?.Success != true)
                return new(string.Empty, 0, false, false, CopyCaptionTo: 0);
            int from = int.Parse(positions.Groups["from"].Value, CultureInfo.InvariantCulture);
            int to = int.Parse(positions.Groups["to"].Value, CultureInfo.InvariantCulture);
            return new(string.Empty, from, false, from <= ComicStoryDraft.MaximumPanels
                && to <= ComicStoryDraft.MaximumPanels && from != to, CopyCaptionTo: to);
        }

        const string swapDescriptions = "Swap image descriptions for comic panels";
        bool swapOnlyImagePrompts = Starts(swapDescriptions + " ") ||
            exact.Equals(swapDescriptions, StringComparison.OrdinalIgnoreCase) ||
            (Starts("Scambia le descrizioni delle vignette ") && text.Contains(" del fumetto", StringComparison.OrdinalIgnoreCase));
        const string swapCaptions = "Swap captions for comic panels";
        bool swapOnlyCaptions = Starts(swapCaptions + " ")
            || exact.Equals(swapCaptions, StringComparison.OrdinalIgnoreCase)
            || (Starts("Scambia le didascalie delle vignette ") && text.Contains(" del fumetto", StringComparison.OrdinalIgnoreCase));
        if (swapOnlyCaptions || swapOnlyImagePrompts || Starts("Swap comic panels ") || exact.Equals("Swap comic panels", StringComparison.OrdinalIgnoreCase)
            || (Starts("Scambia le vignette ") && text.Contains(" del fumetto", StringComparison.OrdinalIgnoreCase)))
        {
            Match? pair = text.Length <= (swapOnlyImagePrompts || swapOnlyCaptions ? 128 : 96)
                ? (swapOnlyCaptions ? SwapCaptions : swapOnlyImagePrompts ? SwapImagePrompts : SwapPanels).Match(text) : null;
            if (pair?.Success != true)
                return new(string.Empty, 0, false, false, SwapPanelWith: 0, SwapOnlyImagePrompts: swapOnlyImagePrompts, SwapOnlyCaptions: swapOnlyCaptions);
            int first = int.Parse(pair.Groups["first"].Value, CultureInfo.InvariantCulture);
            int second = int.Parse(pair.Groups["second"].Value, CultureInfo.InvariantCulture);
            return new(string.Empty, first, false, first <= ComicStoryDraft.MaximumPanels
                && second <= ComicStoryDraft.MaximumPanels && first != second, SwapPanelWith: second, SwapOnlyImagePrompts: swapOnlyImagePrompts, SwapOnlyCaptions: swapOnlyCaptions);
        }

        if (Starts("Move comic panel ") || (Starts("Sposta la vignetta ")
            && text.Contains(" del fumetto", StringComparison.OrdinalIgnoreCase)))
        {
            Match? positions = text.Length <= 96 ? MovePanel.Match(text) : null;
            if (positions?.Success != true)
                return new(string.Empty, 0, false, false, MovePanelTo: 0);
            int from = int.Parse(positions.Groups["from"].Value, CultureInfo.InvariantCulture);
            int to = int.Parse(positions.Groups["to"].Value, CultureInfo.InvariantCulture);
            return new(string.Empty, from, false, from <= ComicStoryDraft.MaximumPanels
                && to <= ComicStoryDraft.MaximumPanels && from != to, MovePanelTo: to);
        }

        if (Starts("Remove comic panel ") || text.Equals("Remove comic panel", StringComparison.OrdinalIgnoreCase)
            || (Starts("Rimuovi la vignetta ")
            && text.Contains(" dal fumetto", StringComparison.OrdinalIgnoreCase)))
        {
            Match? number = text.Length <= 96 ? RemovePanel.Match(text) : null;
            if (number?.Success != true)
                return new(string.Empty, 0, false, false, RemovePanel: true);
            int ordinal = int.Parse(number.Groups["number"].Value, CultureInfo.InvariantCulture);
            return new(string.Empty, ordinal, false, ordinal <= ComicStoryDraft.MaximumPanels, RemovePanel: true);
        }

        foreach (var (prefix, field, words, rewrite) in new[]
        {
            ("Cambia la descrizione della vignetta ", ComicPanelField.ImagePrompt, Italian, false),
            ("Cambia la didascalia della vignetta ", ComicPanelField.Caption, Italian, false),
            ("Change comic panel ", ComicPanelField.None, English, false),
            ("Riscrivi la descrizione della vignetta ", ComicPanelField.ImagePrompt, Italian, true),
            ("Riscrivi la didascalia della vignetta ", ComicPanelField.Caption, Italian, true),
            ("Rewrite comic panel ", ComicPanelField.None, English, true)
        })
        {
            if (!Starts(prefix) && !(rewrite && text.Equals(prefix.TrimEnd(), StringComparison.OrdinalIgnoreCase))) continue;
            ComicStoryCommand Invalid() => rewrite
                ? new(string.Empty, 0, false, false, PanelRevision: new(0, field))
                : new(string.Empty, 0, false, false, EditPanelField: field == ComicPanelField.None ? ComicPanelField.Caption : field);
            if (text.Length > 700) return Invalid();
            int colon = text.IndexOf(':');
            if (colon < prefix.Length) return Invalid();
            string target = text[prefix.Length..colon].Trim();
            ComicPanelField selected = field;
            if (selected == ComicPanelField.None)
            {
                const string caption = " caption", description = " image description";
                if (target.EndsWith(caption, StringComparison.OrdinalIgnoreCase))
                {
                    target = target[..^caption.Length];
                    selected = ComicPanelField.Caption;
                }
                else if (target.EndsWith(description, StringComparison.OrdinalIgnoreCase))
                {
                    target = target[..^description.Length];
                    selected = ComicPanelField.ImagePrompt;
                }
                else return Invalid();
            }

            if (!int.TryParse(target, NumberStyles.None, CultureInfo.InvariantCulture, out int ordinal))
                ordinal = Array.IndexOf(words, target.ToLowerInvariant()) + 1;
            string value = text[(colon + 1)..].Trim();
            bool valid = ordinal is >= 1 and <= ComicStoryDraft.MaximumPanels && ComicStoryDraft.ValidLine(value,
                rewrite ? ComicStoryDraft.MaximumQuestionLength : ComicStoryDraft.PanelFieldLimit(selected));
            return rewrite ? new(value, ordinal, false, valid, PanelRevision: new(ordinal, selected))
                : new(value, ordinal, false, valid, EditPanelField: selected);
        }

        foreach (string prefix in new[] { "Replace the comic story text", "Sostituisci il racconto del fumetto" })
        {
            if (exact.Equals(prefix, StringComparison.OrdinalIgnoreCase))
                return new(string.Empty, 0, false, false, ReplaceNarrative: true);
            if (!Starts(prefix + ":")) continue;
            if (text.Length > prefix.Length + ComicStoryDraft.MaximumNarrativeLength + 2)
                return new(string.Empty, 0, false, false, ReplaceNarrative: true);
            string prose = text[(prefix.Length + 1)..].Trim();
            return new(prose, 0, false, ComicStoryDraft.ValidLine(prose, ComicStoryDraft.MaximumNarrativeLength)
                && prose.Any(char.IsLetterOrDigit), ReplaceNarrative: true);
        }

        foreach (var prefix in new[] { RewriteNarrativeEnglish[..^1], RewriteNarrativeItalian[..^1], "Riscrivi il racconto del fumetto" })
        {
            if (text.Equals(prefix, StringComparison.OrdinalIgnoreCase))
                return new(string.Empty, 0, false, false, ReviseNarrative: true);
            if (text.StartsWith(prefix + ":", StringComparison.OrdinalIgnoreCase))
            {
                string guidance = text[(prefix.Length + 1)..].Trim();
                return new(guidance, 0, false, ComicStoryDraft.ValidLine(guidance, ComicStoryDraft.MaximumQuestionLength),
                    ReviseNarrative: true);
            }
        }

        foreach (var prefix in new[] { "Rewrite the comic ending:", "Riscrivi il finale del fumetto:" })
            if (text.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                string guidance = text[prefix.Length..].Trim();
                return new(guidance, 0, false, ComicStoryDraft.ValidLine(guidance, 600), ReviseEnding: true);
            }

        foreach (var (prefix, words) in new[]
        {
            ("Discuss comic panel ", English), ("Parliamo della vignetta ", Italian)
        })
        {
            if (!Starts(prefix) && !text.Equals(prefix.TrimEnd(), StringComparison.OrdinalIgnoreCase)) continue;
            int colon = text.IndexOf(':');
            if (colon < prefix.Length || text.Length > 700) return new("", 0, true, false, DiscussPanel: 0);
            string number = text[prefix.Length..colon].Trim();
            if (!int.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out int ordinal))
                ordinal = Array.IndexOf(words, number.ToLowerInvariant()) + 1;
            string question = text[(colon + 1)..].Trim();
            return new(question, 0, true, ordinal is >= 1 and <= ComicStoryDraft.MaximumPanels
                && ComicStoryDraft.ValidLine(question, ComicStoryDraft.MaximumQuestionLength), DiscussPanel: ordinal);
        }

        foreach (var prefix in new[] { "Discuss the comic story:", "Parliamo del fumetto:" })
            if (text.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                string question = text[prefix.Length..].Trim();
                return new(question, 0, true, ComicStoryDraft.ValidLine(question, 600));
            }

        bool directItalian = Starts("creami un fumetto su ") || Starts("crea un fumetto su ")
            || Starts("scrivimi un fumetto su ") || Starts("scrivi un fumetto su ")
            || Starts("inventami un fumetto su ") || Starts("inventa un fumetto su ");
        bool directEnglish = Starts("create a comic about ") || Starts("create me a comic about ")
            || Starts("make a comic about ") || Starts("make me a comic about ")
            || Starts("write a comic about ") || Starts("write me a comic about ");
        bool countedEnglish = CountedComicPrefix.IsMatch(text);
        if (directItalian || directEnglish || countedEnglish)
        {
            if (text.Length > 700) return InvalidCreation();
            try
            {
                Regex form = countedEnglish ? CountedComic : DirectComic;
                Match direct = form.Match(text);
                if (!direct.Success) return InvalidCreation();
                Group subject = direct.Groups["topic"];
                string value = subject.Value;
                if (countedEnglish)
                {
                    if (RepeatedCountedComicClause.IsMatch(value)) return InvalidCreation();
                }
                else
                {
                    string leading = text[..(subject.Index + subject.Length)].TrimEnd(',', ';', ' ');
                    string conjunction = directItalian ? " e" : " and";
                    if (leading.EndsWith(conjunction, StringComparison.OrdinalIgnoreCase))
                        leading = leading[..^conjunction.Length].TrimEnd(',', ';', ' ');
                    if (DirectComic.IsMatch(leading)) return InvalidCreation();
                }
                return Creation(value, direct.Groups["count"].Value, directItalian);
            }
            catch (RegexMatchTimeoutException) { return InvalidCreation(); }
        }

        bool existingItalian = Starts("creami una storia su ") || Starts("crea una storia su ");
        bool existingEnglish = Starts("create a story about ") || Starts("create me a story about ")
            || Starts("make a story about ") || Starts("make me a story about ");
        bool italian = existingItalian || Starts("scrivimi una storia su ") || Starts("scrivi una storia su ")
            || Starts("inventami una storia su ") || Starts("inventa una storia su ");
        bool english = existingEnglish || Starts("write a story about ") || Starts("write me a story about ");
        bool newItalianForm = italian && HasPanelClause(" con ", " in ", " immagine a fumetto", " immagini a fumetto",
            " un'immagine a fumetto", " un’immagine a fumetto", " vignetta", " vignette");
        bool newEnglishForm = english && HasPanelClause(" with ", " in ", " comic image", " comic images", " comic panel", " comic panels");
        if (!(italian && (newItalianForm || (existingItalian && text.Contains("fumetto", StringComparison.OrdinalIgnoreCase))))
            && !(english && (newEnglishForm || (existingEnglish && text.Contains("comic", StringComparison.OrdinalIgnoreCase)))))
            return null;

        if (text.Length > 700) return new(string.Empty, 0, false, false);
        Match match;
        try
        {
            match = Create.Match(text);
            if (match.Success)
            {
                // Refuse two complete consecutive count clauses rather than silently
                // treating the first as story content. An ordinary topic mentioning
                // panels without a complete preceding count remains eligible.
                Group topicGroup = match.Groups["topic"];
                string leadingRequest = text[..(topicGroup.Index + topicGroup.Length)];
                string join = italian ? " e" : " and";
                if (leadingRequest.EndsWith(join, StringComparison.OrdinalIgnoreCase))
                    leadingRequest = leadingRequest[..^join.Length];
                if (Create.IsMatch(leadingRequest.TrimEnd(',', ';', ' ')))
                    return new(string.Empty, 0, false, false);
            }
        }
        catch (RegexMatchTimeoutException) { return new(string.Empty, 0, false, false); }
        if (!match.Success) return new(string.Empty, 0, false, false);
        return Creation(match.Groups["topic"].Value,
            match.Groups["count"].Success ? match.Groups["count"].Value : "un", italian);

        static ComicStoryCommand InvalidCreation() => new(string.Empty, 0, false, false);
        static ComicStoryCommand Creation(string topic, string rawCount, bool isItalian)
        {
            string word = rawCount.ToLowerInvariant();
            if (!int.TryParse(word, NumberStyles.None, CultureInfo.InvariantCulture, out int count))
                count = word == "un" && isItalian ? 1 : Array.IndexOf(isItalian ? Italian : English, word) + 1;
            return new(topic, count, false, count is >= 1 and <= ComicStoryDraft.MaximumPanels
                && ComicStoryDraft.ValidLine(topic, 600));
        }

        bool HasPanelClause(string first, string second, params string[] forms)
        {
            int boundary = text.IndexOf(first, StringComparison.OrdinalIgnoreCase);
            int other = text.IndexOf(second, StringComparison.OrdinalIgnoreCase);
            if (boundary < 0 || (other >= 0 && other < boundary)) boundary = other;
            if (boundary < 0) return false;
            foreach (string form in forms)
            {
                int offset = boundary;
                while ((offset = text.IndexOf(form, offset, StringComparison.OrdinalIgnoreCase)) >= 0)
                {
                    offset += form.Length;
                    if (offset == text.Length || char.IsWhiteSpace(text[offset]) || char.IsPunctuation(text[offset]))
                        return true;
                }
            }
            return false;
        }
        bool Starts(string prefix) => text.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }
}
