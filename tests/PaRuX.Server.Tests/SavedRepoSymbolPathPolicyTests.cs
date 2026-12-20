using System.Buffers;
using System.Globalization;
using System.Text;
using PaRuX.Contracts;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class SavedRepoSymbolPathPolicyTests
{
    [Fact]
    public void Segment_delimiters_and_malformed_unicode_match_the_previous_path_policy()
    {
        string[] components = ["", ".", "..", "...", ".ok", "a", "Ω", "😀", "a b", " ", "\t",
            "\u00A0", "\u2003", "\u3000", "\u2028", "\u2029", "\u200D", "\uD800", "\uDC00",
            "\uDC00\uD800", "\uD800\uD800\uDC00", "a:b", "a\\b", "a/b", "a\0b"];
        Check(null);
        foreach (var first in components)
        foreach (var second in components)
        {
            Check(first + "/" + second);
            Check(first + "//" + second);
            Check("src/" + first + "/" + second + "/item.cs");
        }
        for (int length = SavedRepoSymbolSearchPolicy.MaximumPathLength - 2;
            length <= SavedRepoSymbolSearchPolicy.MaximumPathLength + 2; length++)
        {
            Check(new string('a', length));
            Check("a/" + new string('b', length - 2));
            Check(new string('a', length - 1) + "/");
        }
    }

    [Fact]
    public void Every_utf16_code_unit_matches_the_previous_whitespace_and_unicode_policy()
    {
        for (int value = char.MinValue; value <= char.MaxValue; value++)
        {
            char unit = (char)value;
            Check($"left/{unit}/right");
            Check($"left/A{unit}B/right");
        }
    }

    private static void Check(string? path)
        => Assert.Equal(PreviousPathPolicy(path), SavedRepoSymbolSearchPolicy.IsSafeRelativePath(path));

    private static bool PreviousPathPolicy(string? path)
    {
        if (path is not { Length: > 0 and <= SavedRepoSymbolSearchPolicy.MaximumPathLength }
            || path.Contains('\\') || path.Contains(':')
            || !path.Split('/').All(part => !string.IsNullOrWhiteSpace(part) && part is not ("." or "..")))
            return false;
        ReadOnlySpan<char> remaining = path;
        while (!remaining.IsEmpty)
        {
            if (Rune.DecodeFromUtf16(remaining, out Rune rune, out int consumed) != OperationStatus.Done
                || Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format
                    or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator) return false;
            remaining = remaining[consumed..];
        }
        return true;
    }
}
