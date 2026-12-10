using System;
using System.Globalization;

namespace PaRuX.Services;

internal static class CreateImageSeed
{
    // Match the existing image job contract: only positive signed Int64 values are fixed.
    // In particular, never parse through a double (e.g. a NumberBox).
    internal static bool TryRead(string? text, out long seed)
    {
        seed = -1;
        ReadOnlySpan<char> digits = text.AsSpan().Trim();
        if (digits.IsEmpty) return true;
        if (digits.Length > 19) return false;
        foreach (char digit in digits)
            if (digit is < '0' or > '9') return false;
        if (!long.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out long value) || value <= 0)
            return false;
        seed = value;
        return true;
    }
}
