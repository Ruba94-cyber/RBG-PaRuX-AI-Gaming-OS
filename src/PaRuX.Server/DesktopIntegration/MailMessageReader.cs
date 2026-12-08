using System.Collections.Specialized;
using System.Globalization;
using System.Net.Mime;
using System.Text;
using System.Text.RegularExpressions;

namespace PaRuX.Server.DesktopIntegration;

/// <summary>
/// Reads mail out of the two formats desktop clients actually leave on disk: individual RFC 5322
/// <c>.eml</c> files, and mbox files (Thunderbird's mail store, and what most clients export).
///
/// This does the unglamorous parts on purpose, because skipping them is the difference between
/// "reads mail" and "reads mail correctly":
///
/// <list type="bullet">
/// <item><b>Header unfolding.</b> A long Subject is split across lines with leading whitespace. A
/// naive line-per-header parser silently truncates it.</item>
/// <item><b>Encoded words</b> (RFC 2047). A subject with an accent arrives as
/// <c>=?UTF-8?B?...?=</c>. Without decoding, a search for "prenotazione" never matches the mail
/// that is about exactly that.</item>
/// <item><b>Transfer encodings.</b> quoted-printable and base64 bodies are gibberish undecoded.</item>
/// <item><b>multipart/alternative.</b> The text/plain part is preferred; where only HTML exists the
/// tags are stripped rather than handed to a model as markup.</item>
/// </list>
///
/// It is a reader, not a mail library: no attachments, no signature verification, no threading. What
/// it must never do is write, and it never opens a file except read-only and read-shared, because
/// the client that owns it is usually running.
/// </summary>
internal static class MailMessageReader
{
    private static readonly Regex EncodedWord = new(
        @"=\?(?<charset>[^?]+)\?(?<encoding>[BbQq])\?(?<text>[^?]*)\?=",
        RegexOptions.Compiled);

    private static readonly Regex HtmlTag = new("<[^>]+>", RegexOptions.Compiled);

    /// <summary>Reads one .eml file. Returns null when the file is unreadable or not a message.</summary>
    internal static DesktopItem? ReadEmlFile(string sourceId, string path, DesktopReadLimits limits)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length == 0 || info.Length > limits.MaxFileBytes) return null;

            using FileStream stream = OpenShared(path);
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            return ParseMessage(sourceId, path, path, reader.ReadToEnd(), limits);
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    /// <summary>
    /// Splits an mbox into messages and parses each. The separator is a line beginning "From "
    /// at the start of a message; a body line that would look like one is escaped to "&gt;From " by
    /// every writer, which is why the check is anchored and why leading '&gt;' is restored below.
    /// </summary>
    internal static IEnumerable<DesktopItem> ReadMbox(string sourceId, string path, DesktopReadLimits limits)
    {
        List<DesktopItem> items = new();
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length == 0) return items;

            using FileStream stream = OpenShared(path);
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);

            var current = new StringBuilder();
            int index = 0;
            string? line;
            while ((line = reader.ReadLine()) != null)
            {
                if (line.StartsWith("From ", StringComparison.Ordinal))
                {
                    if (current.Length > 0)
                    {
                        DesktopItem? item = ParseMessage(
                            sourceId, path + "#" + index, path, current.ToString(), limits);
                        if (item != null) items.Add(item);
                        if (items.Count >= limits.MaxItems) return items;
                        index++;
                        current.Clear();
                    }
                    continue;
                }

                // ">From " at the start of a body line is an escaped "From " - restore it, or every
                // quoted message in a reply comes back subtly corrupted.
                current.AppendLine(
                    line.StartsWith(">From ", StringComparison.Ordinal) ? line[1..] : line);

                if (current.Length > limits.MaxFileBytes) current.Length = limits.MaxFileBytes;
            }

            if (current.Length > 0)
            {
                DesktopItem? item = ParseMessage(sourceId, path + "#" + index, path, current.ToString(), limits);
                if (item != null) items.Add(item);
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return items;
    }

    internal static DesktopItem? ParseMessage(
        string sourceId, string id, string location, string raw, DesktopReadLimits limits)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;

        (Dictionary<string, string> headers, string body) = SplitHeadersAndBody(raw);
        if (headers.Count == 0) return null;

        string subject = DecodeEncodedWords(Header(headers, "subject"));
        string from = DecodeEncodedWords(Header(headers, "from"));
        string to = DecodeEncodedWords(Header(headers, "to"));
        DateTimeOffset? sent = ParseDate(Header(headers, "date"));

        string text = ExtractText(headers, body, limits);

        // A message with neither a subject nor a body is not worth indexing, and a mailbox has
        // plenty of those (delivery receipts, calendar stubs).
        if (string.IsNullOrWhiteSpace(subject) && string.IsNullOrWhiteSpace(text)) return null;

        string subtitle = string.IsNullOrWhiteSpace(from)
            ? (string.IsNullOrWhiteSpace(to) ? string.Empty : "To " + to)
            : "From " + from + (string.IsNullOrWhiteSpace(to) ? string.Empty : " · To " + to);

        return new DesktopItem(
            sourceId,
            DesktopItem.KindMail,
            id,
            string.IsNullOrWhiteSpace(subject) ? "(no subject)" : subject,
            string.IsNullOrWhiteSpace(subtitle) ? null : subtitle,
            sent,
            text,
            location);
    }

    private static FileStream OpenShared(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

    private static string Header(Dictionary<string, string> headers, string name) =>
        headers.TryGetValue(name, out string? value) ? value.Trim() : string.Empty;

    /// <summary>
    /// Splits at the first blank line and unfolds continuation lines. Unfolding is not optional:
    /// RFC 5322 lets any header wrap onto lines that begin with whitespace, and a long subject
    /// almost always does.
    /// </summary>
    private static (Dictionary<string, string> Headers, string Body) SplitHeadersAndBody(string raw)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string[] lines = raw.Replace("\r\n", "\n").Split('\n');

        string? name = null;
        var value = new StringBuilder();
        int index = 0;

        void Commit()
        {
            if (name == null) return;
            // First occurrence wins: a forged duplicate header appended later must not override the
            // one the client itself displayed.
            if (!headers.ContainsKey(name)) headers[name] = value.ToString();
            else if (name.Equals("Content-Type", StringComparison.OrdinalIgnoreCase)
                || name.Equals("Content-Disposition", StringComparison.OrdinalIgnoreCase)
                || name.Equals("Content-Transfer-Encoding", StringComparison.OrdinalIgnoreCase))
                headers[name] = "\0"; // Ambiguous MIME metadata cannot authorize body decoding.
            name = null;
            value.Clear();
        }

        for (; index < lines.Length; index++)
        {
            string line = lines[index];
            if (line.Length == 0) { index++; break; }

            if (line[0] is ' ' or '\t')
            {
                if (name != null) value.Append(' ').Append(line.Trim());
                continue;
            }

            int colon = line.IndexOf(':');
            if (colon <= 0)
            {
                // Not a header at all. An mbox chunk that starts with body text is not a message.
                if (headers.Count == 0 && name == null) return (headers, raw);
                continue;
            }

            Commit();
            name = line[..colon].Trim();
            value.Append(line[(colon + 1)..].Trim());
        }
        Commit();

        string body = index < lines.Length ? string.Join("\n", lines[index..]) : string.Empty;
        return (headers, body);
    }

    /// <summary>
    /// Decodes RFC 2047 encoded words. Adjacent encoded words separated only by whitespace are one
    /// logical run and the whitespace between them is dropped, which is what makes a subject split
    /// mid-word reassemble correctly instead of gaining a space.
    /// </summary>
    internal static string DecodeEncodedWords(string value)
    {
        if (string.IsNullOrEmpty(value) || !value.Contains("=?", StringComparison.Ordinal)) return value;

        var result = new StringBuilder();
        int position = 0;
        bool previousWasEncoded = false;

        foreach (Match match in EncodedWord.Matches(value))
        {
            string between = value[position..match.Index];
            if (!(previousWasEncoded && string.IsNullOrWhiteSpace(between))) result.Append(between);

            result.Append(DecodeEncodedWord(
                match.Groups["charset"].Value, match.Groups["encoding"].Value, match.Groups["text"].Value));

            position = match.Index + match.Length;
            previousWasEncoded = true;
        }

        result.Append(value[position..]);
        return result.ToString();
    }

    private static string DecodeEncodedWord(string charset, string encoding, string text)
    {
        try
        {
            Encoding target = ResolveEncoding(charset);
            if (encoding is "B" or "b") return target.GetString(Convert.FromBase64String(text));

            // Q encoding: '_' is a space, "=XX" is a byte. Decoded to bytes first and then through
            // the charset, because a multi-byte character arrives as several =XX in sequence.
            var bytes = new List<byte>(text.Length);
            for (int i = 0; i < text.Length; i++)
            {
                if (text[i] == '_') { bytes.Add((byte)' '); continue; }
                if (text[i] == '=' && i + 2 < text.Length
                    && byte.TryParse(text.AsSpan(i + 1, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte b))
                {
                    bytes.Add(b);
                    i += 2;
                    continue;
                }
                bytes.Add((byte)text[i]);
            }
            return target.GetString(bytes.ToArray());
        }
        catch (FormatException) { return text; }
        // DecoderFallbackException is an ArgumentException, so this one clause covers both a bad
        // base64 payload and a byte sequence the declared charset cannot represent.
        catch (ArgumentException) { return text; }
    }

    private static Encoding ResolveEncoding(string charset)
    {
        try { return Encoding.GetEncoding(charset); }
        catch (ArgumentException) { return Encoding.UTF8; }
        catch (NotSupportedException) { return Encoding.UTF8; }
    }

    private const int MaximumMimeDepth = 4;
    private const int MaximumMimeParts = 128;

    /// <summary>Read only the inline message body, never attachment or forwarded-message content.</summary>
    private static string ExtractText(Dictionary<string, string> headers, string body, DesktopReadLimits limits)
    {
        int visited = 0;
        var found = SelectInlineBody(headers, body, depth: 0, ref visited);
        return Trim(found?.Text ?? string.Empty, limits.MaxBodyCharacters);
    }

    private sealed record InlineBody(string Text, bool Plain);

    private static InlineBody? SelectInlineBody(Dictionary<string, string> headers, string body, int depth, ref int visited)
    {
        if (depth > MaximumMimeDepth || ++visited > MaximumMimeParts) return null;
        var typeHeader = Header(headers, "content-type");
        var dispositionHeader = Header(headers, "content-disposition");
        var encoding = Header(headers, "content-transfer-encoding").ToLowerInvariant();
        if (typeHeader.Contains('\0') || dispositionHeader.Contains('\0') || encoding.Contains('\0')) return null;
        try
        {
            if (headers.ContainsKey("content-disposition"))
            {
                if (dispositionHeader.Length == 0) return null;
                var disposition = new ContentDisposition(dispositionHeader);
                if (!disposition.DispositionType.Equals("inline", StringComparison.OrdinalIgnoreCase)
                    || HasFileName(disposition.Parameters)) return null;
            }

            if (headers.ContainsKey("content-type") && typeHeader.Length == 0) return null;
            var contentType = new ContentType(typeHeader.Length == 0 ? "text/plain" : typeHeader);
            if (HasFileName(contentType.Parameters)) return null;
            string mediaType = contentType.MediaType.ToLowerInvariant();
            if (mediaType is "multipart/mixed" or "multipart/alternative")
            {
                if (encoding is not ("" or "7bit" or "8bit" or "binary")
                    || contentType.Boundary is not { Length: > 0 and <= 70 } boundary
                    || !TrySplitParts(body, boundary, out var parts)) return null;

                InlineBody? html = null;
                foreach (string part in parts)
                {
                    if (visited >= MaximumMimeParts) return null;
                    var (partHeaders, partBody) = SplitHeadersAndBody(part);
                    if (partHeaders.Count == 0 && !part.StartsWith('\n')) continue;
                    var candidate = SelectInlineBody(partHeaders, partBody, depth + 1, ref visited);
                    if (candidate is null) continue;
                    if (mediaType == "multipart/mixed" || candidate.Plain) return candidate;
                    html ??= candidate;
                }
                return html;
            }

            if (mediaType is not ("text/plain" or "text/html")) return null;
            Encoding charset = contentType.CharSet is { Length: > 0 } name ? ResolveEncoding(name) : Encoding.UTF8;
            string? decoded = encoding switch
            {
                "" or "7bit" or "8bit" or "binary" => body,
                "base64" => charset.GetString(Convert.FromBase64String(body)),
                "quoted-printable" => DecodeQuotedPrintable(body, charset),
                _ => null
            };
            if (decoded is null) return null;
            string text = mediaType == "text/html" ? StripHtml(decoded) : decoded;
            return string.IsNullOrWhiteSpace(text) ? null : new(text, mediaType == "text/plain");
        }
        catch (FormatException) { return null; }
        catch (ArgumentException) { return null; }
    }

    private static bool HasFileName(StringDictionary parameters) =>
        parameters.Keys.Cast<string>().Any(key => key.Equals("name", StringComparison.OrdinalIgnoreCase)
            || key.StartsWith("name*", StringComparison.OrdinalIgnoreCase)
            || key.Equals("filename", StringComparison.OrdinalIgnoreCase)
            || key.StartsWith("filename*", StringComparison.OrdinalIgnoreCase));

    // A boundary is a whole MIME delimiter line, never a substring of body text.
    // Parse the full frame first so a malformed/truncated message cannot become visible body text.
    private static bool TrySplitParts(string body, string boundary, out List<string> parts)
    {
        parts = new List<string>();
        string marker = "--" + boundary;
        string closing = marker + "--";
        using var reader = new StringReader(body);
        StringBuilder? part = null;
        while (reader.ReadLine() is { } line)
        {
            string delimiter = line.TrimEnd(' ', '\t');
            if (delimiter == marker || delimiter == closing)
            {
                if (part is not null)
                {
                    if (parts.Count >= MaximumMimeParts) return false;
                    parts.Add(part.ToString());
                }
                if (delimiter == closing) return part is not null && parts.Count > 0;
                part = new StringBuilder();
            }
            else if (part is not null)
            {
                part.Append(line).Append('\n');
            }
        }
        return false;
    }

    internal static string DecodeQuotedPrintable(string body, Encoding charset)
    {
        var bytes = new List<byte>(body.Length);
        string[] lines = body.Replace("\r\n", "\n").Split('\n');

        for (int line = 0; line < lines.Length; line++)
        {
            string text = lines[line];
            bool softBreak = text.EndsWith('=');
            if (softBreak) text = text[..^1];

            for (int i = 0; i < text.Length; i++)
            {
                if (text[i] == '=' && i + 2 < text.Length
                    && byte.TryParse(text.AsSpan(i + 1, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte b))
                {
                    bytes.Add(b);
                    i += 2;
                    continue;
                }
                bytes.AddRange(charset.GetBytes(text[i].ToString()));
            }

            // A soft line break means the line was wrapped by the encoder and is not a real newline.
            if (!softBreak && line < lines.Length - 1) bytes.Add((byte)'\n');
        }

        try { return charset.GetString(bytes.ToArray()); }
        catch (DecoderFallbackException) { return body; }
    }

    internal static string StripHtml(string html)
    {
        string text = Regex.Replace(html, @"<(script|style)\b[^>]*>.*?</\1>", " ",
            RegexOptions.IgnoreCase | RegexOptions.Singleline);
        text = Regex.Replace(text, @"<br\s*/?>|</p>|</div>|</tr>", "\n", RegexOptions.IgnoreCase);
        text = HtmlTag.Replace(text, string.Empty);
        text = System.Net.WebUtility.HtmlDecode(text);
        text = Regex.Replace(text, @"[ \t]+", " ");
        text = Regex.Replace(text, @"\n{3,}", "\n\n");
        return text.Trim();
    }

    private static DateTimeOffset? ParseDate(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        // Trailing "(CEST)"-style comments are legal and defeat the parser.
        value = Regex.Replace(value, @"\s*\([^)]*\)\s*$", string.Empty).Trim();
        return DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out DateTimeOffset parsed)
            ? parsed
            : null;
    }

    private static string Trim(string value, int max)
    {
        value = (value ?? string.Empty).Trim();
        return value.Length <= max ? value : value[..max] + "…";
    }
}
