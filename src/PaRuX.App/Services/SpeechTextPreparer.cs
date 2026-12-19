using System;
using System.Text;
using System.Text.RegularExpressions;

namespace PaRuX.Services
{
    /// <summary>
    /// Pure helper that turns a markdown chat reply into plain prose a TTS engine can read aloud:
    /// code blocks, URLs and markdown symbols are removed and the result is cut at a sentence
    /// boundary below a safe length.
    /// </summary>
    public static class SpeechTextPreparer
    {
        public const int DefaultMaxChars = 1500;

        private static readonly Regex InlineCode = new Regex(@"`([^`\n]*)`", RegexOptions.Compiled);
        private static readonly Regex Image = new Regex(@"!\[([^\]]*)\]\([^)]*\)", RegexOptions.Compiled);
        private static readonly Regex Link = new Regex(@"\[([^\]]+)\]\([^)]*\)", RegexOptions.Compiled);
        private static readonly Regex BareUrl = new Regex(@"(https?://|www\.)\S+", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex Html = new Regex(@"<[^>\n]+>", RegexOptions.Compiled);
        private static readonly Regex LineMarkers = new Regex(@"^[ \t]*(#{1,6}[ \t]+|>+[ \t]?|[-*+][ \t]+|\d+[.)][ \t]+)", RegexOptions.Multiline | RegexOptions.Compiled);
        private static readonly Regex Rules = new Regex(@"^[ \t]*([-*_=]{3,}|\|?[ \t]*:?-{2,}:?[ \t]*(\|[ \t]*:?-{2,}:?[ \t]*)*\|?)[ \t]*$", RegexOptions.Multiline | RegexOptions.Compiled);
        private static readonly Regex Emphasis = new Regex(@"(\*\*|__|\*|~~)", RegexOptions.Compiled);
        private static readonly Regex Spaces = new Regex(@"[ \t]+", RegexOptions.Compiled);

        /// <summary>Returns speakable text, or an empty string when nothing speakable remains.</summary>
        public static string Prepare(string? markdown, int maxChars = DefaultMaxChars) =>
            PrepareForPlayback(markdown, maxChars).Text;

        internal readonly record struct PreparedSpeech(string Text, bool Truncated);

        internal static PreparedSpeech PrepareForPlayback(string? markdown, int maxChars = DefaultMaxChars)
        {
            if (string.IsNullOrWhiteSpace(markdown)) return new(string.Empty, false);
            if (maxChars < 20) maxChars = 20;

            string t = markdown.Replace("\r\n", "\n").Replace('\r', '\n');
            t = StripFencedBlocks(t);
            t = StripThinking(t);
            t = Rules.Replace(t, string.Empty);
            t = Image.Replace(t, "$1");
            t = Link.Replace(t, "$1");
            t = BareUrl.Replace(t, " ");
            t = InlineCode.Replace(t, "$1");
            t = Html.Replace(t, " ");
            t = LineMarkers.Replace(t, string.Empty);
            t = Emphasis.Replace(t, string.Empty);
            t = t.Replace("|", " ").Replace("#", " ");

            // Line breaks become sentence pauses so list items and headings are not run together.
            var sb = new StringBuilder();
            foreach (string raw in t.Split('\n'))
            {
                string line = Spaces.Replace(raw, " ").Trim();
                if (line.Length == 0) continue;
                if (sb.Length > 0) sb.Append(' ');
                sb.Append(line);
                char last = line[line.Length - 1];
                if (last != '.' && last != '!' && last != '?' && last != ':' && last != ';' && last != '…') sb.Append('.');
            }
            string spoken = Spaces.Replace(sb.ToString(), " ").Trim();
            return spoken.Length > maxChars ? new(Truncate(spoken, maxChars), true) : new(spoken, false);
        }

        // A fence is a line marker; a run in prose or a shorter run inside
        // a code example cannot close the block and expose later code to TTS.
        private static string StripFencedBlocks(string text)
        {
            if (!text.Contains('`') && !text.Contains('~')) return text;
            var spoken = new StringBuilder();
            char marker = '\0';
            int minimum = 0;
            int thinkingDepth = 0;
            ReadOnlySpan<char> remaining = text.AsSpan();
            while (!remaining.IsEmpty)
            {
                int newline = remaining.IndexOf('\n');
                ReadOnlySpan<char> line = newline < 0 ? remaining : remaining[..newline];
                remaining = newline < 0 ? default : remaining[(newline + 1)..];
                ReadOnlySpan<char> markerLine = line.TrimStart();
                while (!markerLine.IsEmpty && markerLine[0] == '>')
                    markerLine = markerLine[1..].TrimStart();

                // A fence may begin in the opening line of a list item.
                // Inside an open example, a list marker is code, not a closer.
                if (minimum == 0) markerLine = SkipOpeningListMarkers(markerLine);

                int run = 0;
                char candidate = markerLine.IsEmpty ? '\0' : markerLine[0];
                if (candidate is '`' or '~')
                    while (run < markerLine.Length && markerLine[run] == candidate) run++;

                if (minimum > 0)
                {
                    if (candidate == marker && run >= minimum && markerLine[run..].Trim().IsEmpty)
                        minimum = 0;
                    continue;
                }

                if (thinkingDepth == 0 && run >= 3 && (candidate != '`' || !markerLine[run..].Contains('`')))
                {
                    marker = candidate;
                    minimum = run;
                    continue;
                }

                spoken.Append(line);
                if (newline >= 0) spoken.Append('\n');
                // A fence in suppressed reasoning must not swallow a visible
                // answer after </think>. A tag inside a real fence is ignored.
                ReadOnlySpan<char> tags = line;
                while (TryFindThinkingTag(tags, out int at, out int length, out bool opening))
                {
                    if (opening) thinkingDepth++;
                    else if (thinkingDepth > 0) thinkingDepth--;
                    tags = tags[(at + length)..];
                }
            }
            return spoken.ToString();
        }

        private static string StripThinking(string text)
        {
            if (!text.Contains("<think>", StringComparison.OrdinalIgnoreCase)) return text;

            var spoken = new StringBuilder();
            ReadOnlySpan<char> remaining = text.AsSpan();
            int depth = 0;
            while (TryFindThinkingTag(remaining, out int at, out int length, out bool opening))
            {
                if (depth == 0)
                {
                    spoken.Append(remaining[..at]);
                    // Keep the surrounding words separate; an unmatched closing
                    // tag is ordinary markup and does not change reasoning depth.
                    spoken.Append(' ');
                }
                if (opening) depth++;
                else if (depth > 0) depth--;
                remaining = remaining[(at + length)..];
            }
            if (depth == 0) spoken.Append(remaining);
            return spoken.ToString();
        }

        private static bool TryFindThinkingTag(ReadOnlySpan<char> text, out int at, out int length, out bool opening)
        {
            int offset = 0;
            while ((at = text[offset..].IndexOf('<')) >= 0)
            {
                at += offset;
                ReadOnlySpan<char> tag = text[at..];
                if (tag.StartsWith("<think>", StringComparison.OrdinalIgnoreCase))
                {
                    length = 7; opening = true; return true;
                }
                if (tag.StartsWith("</think>", StringComparison.OrdinalIgnoreCase))
                {
                    length = 8; opening = false; return true;
                }
                offset = at + 1;
            }
            length = 0; opening = false; return false;
        }

        private static ReadOnlySpan<char> SkipOpeningListMarkers(ReadOnlySpan<char> line)
        {
            while (!line.IsEmpty)
            {
                int end = 0;
                if (line[0] is '-' or '+' or '*') end = 1;
                else
                {
                    while (end < line.Length && end < 9 && char.IsAsciiDigit(line[end])) end++;
                    if (end == 0 || end >= line.Length || line[end] is not ('.' or ')')) break;
                    end++;
                }

                if (end >= line.Length || line[end] is not (' ' or '\t')) break;
                line = line[end..].TrimStart();
            }
            return line;
        }

        private static string Truncate(string text, int maxChars)
        {
            for (int i = maxChars - 1; i >= maxChars / 3 - 1; i--)
            {
                char c = text[i];
                if ((c == '.' || c == '!' || c == '?' || c == '…') && char.IsWhiteSpace(text[i + 1]))
                    return text[..(i + 1)].Trim();
            }

            // Reserve room for the ellipsis and never cut a surrogate pair.
            int budget = maxChars - 1;
            if (char.IsHighSurrogate(text[budget - 1]) && char.IsLowSurrogate(text[budget])) budget--;
            int space = text.AsSpan(0, budget).LastIndexOf(' ');
            return text[..(space > 0 ? space : budget)].TrimEnd() + "…";
        }
    }
}
