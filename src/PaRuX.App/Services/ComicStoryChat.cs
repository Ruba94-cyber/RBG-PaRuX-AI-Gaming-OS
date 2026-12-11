using System;
using System.Globalization;
using System.Text.RegularExpressions;
using PaRuX.Contracts;

namespace PaRuX.Services;

internal sealed record ComicStoryCommand(string Text, int Count, bool Discuss, bool Valid, bool ReviseEnding = false);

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
