using System;
using System.Globalization;
using System.Text.RegularExpressions;
using PaRuX.Contracts;

namespace PaRuX.Services;

internal sealed record ComicStoryCommand(string Text, int Count, bool Discuss, bool Valid, bool ReviseEnding = false, ComicPanelField EditPanelField = ComicPanelField.None, bool ReviseNarrative = false);

internal enum ComicDiscussionControl { None, Enter, Exit }

internal static class ComicStoryChat
{
    private static readonly Regex Create = new(
        @"\A(?:(?:creami|crea) una storia su (?<topic>.+?) con (?<count>[^ ]+) immagin[ei] a fumetto|(?:create|make)(?: me)? a story about (?<topic>.+?) with (?<count>[^ ]+) comic (?:panels?|images?))[.!]?\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(50));

    private static readonly string[] English =
        ["one", "two", "three", "four", "five", "six", "seven", "eight", "nine", "ten", "eleven", "twelve"];
    private static readonly string[] Italian =
        ["una", "due", "tre", "quattro", "cinque", "sei", "sette", "otto", "nove", "dieci", "undici", "dodici"];

    internal static ComicDiscussionControl DiscussionControl(string text) => text.Trim().ToLowerInvariant() switch
    {
        "discuss the comic story" or "parliamo del fumetto" => ComicDiscussionControl.Enter,
        "end comic discussion" or "fine discussione fumetto" => ComicDiscussionControl.Exit,
        _ => ComicDiscussionControl.None
    };

    internal static ComicStoryCommand? Parse(string text)
    {
        text = text.Trim();
        foreach (var (prefix, field, words) in new[]
        {
            ("Cambia la descrizione della vignetta ", ComicPanelField.ImagePrompt, Italian),
            ("Cambia la didascalia della vignetta ", ComicPanelField.Caption, Italian),
            ("Change comic panel ", ComicPanelField.None, English)
        })
        {
            if (!text.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
            if (text.Length > 700)
                return new(string.Empty, 0, false, false, EditPanelField: field == ComicPanelField.None ? ComicPanelField.Caption : field);
            int colon = text.IndexOf(':', prefix.Length);
            if (colon < 0) return new(string.Empty, 0, false, false, EditPanelField: field == ComicPanelField.None ? ComicPanelField.Caption : field);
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
                else return new(string.Empty, 0, false, false, EditPanelField: ComicPanelField.Caption);
            }

            if (!int.TryParse(target, NumberStyles.None, CultureInfo.InvariantCulture, out int ordinal))
                ordinal = Array.IndexOf(words, target.ToLowerInvariant()) + 1;
            string value = text[(colon + 1)..].Trim();
            return new(value, ordinal, false, ordinal is >= 1 and <= ComicStoryDraft.MaximumPanels
                && ComicStoryDraft.ValidLine(value, ComicStoryDraft.PanelFieldLimit(selected)), EditPanelField: selected);
        }

        foreach (var prefix in new[] { "Rewrite the comic story text", "Rielabora il racconto del fumetto", "Riscrivi il racconto del fumetto" })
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

        foreach (var prefix in new[] { "Discuss the comic story:", "Parliamo del fumetto:" })
            if (text.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                string question = text[prefix.Length..].Trim();
                return new(question, 0, true, ComicStoryDraft.ValidLine(question, 600));
            }

        bool italian = Starts("creami una storia su ") || Starts("crea una storia su ");
        bool english = Starts("create a story about ") || Starts("create me a story about ")
            || Starts("make a story about ") || Starts("make me a story about ");
        if ((!italian || !text.Contains("fumetto", StringComparison.OrdinalIgnoreCase))
            && (!english || !text.Contains("comic", StringComparison.OrdinalIgnoreCase))) return null;

        if (text.Length > 700) return new(string.Empty, 0, false, false);
        Match match;
        try { match = Create.Match(text); }
        catch (RegexMatchTimeoutException) { return new(string.Empty, 0, false, false); }
        if (!match.Success) return new(string.Empty, 0, false, false);
        string word = match.Groups["count"].Value.ToLowerInvariant();
        if (!int.TryParse(word, NumberStyles.None, CultureInfo.InvariantCulture, out int count))
            count = word == "un" && italian ? 1 : Array.IndexOf(italian ? Italian : English, word) + 1;
        string topic = match.Groups["topic"].Value;
        return new(topic, count, false, count is >= 1 and <= ComicStoryDraft.MaximumPanels && ComicStoryDraft.ValidLine(topic, 600));

        bool Starts(string prefix) => text.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }
}
