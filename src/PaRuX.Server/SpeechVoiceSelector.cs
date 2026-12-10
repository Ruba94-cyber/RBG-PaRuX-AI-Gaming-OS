using PaRuX.Contracts;
using System.Numerics;
using System.Text.RegularExpressions;

namespace PaRuX.Server;

/// <summary>
/// Picks a Kokoro voice for the text's language when the caller did not choose one. Every client
/// (desktop, Android, Live Voice) sends an empty voice, and the fixed "af_heart" default pushed
/// Italian through the English phonemizer: "Oggi il cielo è sereno" came back from PaRuX's own
/// transcriber as "Aghi il Silo Igrave Sereno" (live functional test). Kokoro's language is the
/// first letter of the voice id (a/b English, i Italian, e Spanish, f French, p Portuguese,
/// j Japanese, z Chinese, h Hindi).
/// </summary>
internal static class SpeechVoiceSelector
{
    internal const string EnglishVoice = LocalSpeechPreviewVoices.English;

    private static readonly (string Voice, string[] Words)[] LatinLanguages =
    {
        (LocalSpeechPreviewVoices.Italian, new[] { "il", "lo", "gli", "della", "delle", "che", "non", "sono", "è", "per", "una", "questo", "oggi", "ciao", "grazie", "anche", "molto", "come", "perché", "nel", "alla", "sei", "hai", "di", "e" }),
        (LocalSpeechPreviewVoices.Spanish, new[] { "el", "los", "las", "que", "del", "una", "por", "para", "está", "es", "hoy", "gracias", "muy", "pero", "como", "sí", "y" }),
        (LocalSpeechPreviewVoices.French, new[] { "le", "les", "des", "est", "une", "que", "pour", "pas", "avec", "je", "vous", "nous", "aujourd", "merci", "très", "dans", "et" }),
        (LocalSpeechPreviewVoices.Portuguese, new[] { "o", "os", "as", "que", "não", "uma", "para", "está", "hoje", "obrigado", "muito", "você", "com", "do", "da", "e" }),
        (EnglishVoice, new[] { "the", "and", "is", "are", "you", "this", "that", "with", "for", "not", "have", "today", "thanks", "what", "of", "to" })
    };

    private static readonly int MarkerLength = LatinLanguages.SelectMany(group => group.Words).Max(word => word.Length);
    private static readonly Dictionary<string, uint> MarkerVoices = BuildMarkerVoices();

    private static Dictionary<string, uint> BuildMarkerVoices()
    {
        var markers = new Dictionary<string, uint>(StringComparer.Ordinal);
        for (int i = 0; i < LatinLanguages.Length; i++)
            foreach (string word in LatinLanguages[i].Words)
                markers[word] = markers.GetValueOrDefault(word) | (1u << i);
        return markers;
    }

    private static readonly Regex Word = new(@"\p{L}+", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    internal static string Resolve(string? requestedVoice, string? text)
    {
        if (!string.IsNullOrWhiteSpace(requestedVoice)) return requestedVoice.Trim();
        return ForText(text ?? string.Empty);
    }

    /// <summary>Speech requests select named presets, not files. The legacy one-shot route supports blends.</summary>
    internal static string ResolvePreset(string? requestedVoice, string? text, bool allowBlend)
    {
        string voice = Resolve(requestedVoice, text);
        if (voice.Length > 80)
            throw new InvalidDataException("Choose a supported voice preset name.");
        string[] names = voice.Split(',', StringSplitOptions.TrimEntries);
        if (names.Length > (allowBlend ? 4 : 1)
            || names.Any(name => name.Length == 0
                || name.Any(ch => !char.IsAsciiLetterOrDigit(ch) && ch is not ('_' or '-'))))
            throw new InvalidDataException("Choose a supported voice preset name.");
        return string.Join(',', names);
    }

    internal static string ForText(string text)
    {
        int kana = 0, han = 0, devanagari = 0;
        foreach (char c in text)
        {
            if (c is >= '぀' and <= 'ヿ') kana++;
            else if (c is >= '一' and <= '鿿') han++;
            else if (c is >= 'ऀ' and <= 'ॿ') devanagari++;
        }
        if (kana > 0) return "jf_alpha";
        if (han > 0) return "zf_xiaobei";
        if (devanagari > 0) return "hf_alpha";

        Span<int> scores = stackalloc int[LatinLanguages.Length];
        scores.Clear();
        Span<char> loweredWord = stackalloc char[MarkerLength];
        var lookup = MarkerVoices.GetAlternateLookup<ReadOnlySpan<char>>();
        foreach (ValueMatch word in Word.EnumerateMatches(text.AsSpan()))
        {
            if (word.Length > loweredWord.Length) continue;
            int length = text.AsSpan(word.Index, word.Length).ToLowerInvariant(loweredWord);
            if (length < 0 || !lookup.TryGetValue(loweredWord[..length], out uint mask)) continue;
            while (mask != 0)
            {
                scores[BitOperations.TrailingZeroCount(mask)]++;
                mask &= mask - 1;
            }
        }

        string best = EnglishVoice;
        int bestScore = 0;
        for (int i = 0; i < scores.Length; i++)
            if (scores[i] > bestScore) { best = LatinLanguages[i].Voice; bestScore = scores[i]; }
        return best;
    }
}
