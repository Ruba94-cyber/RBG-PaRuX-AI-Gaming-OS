using System;

namespace PaRuX.Contracts;

/// <summary>Shared text-only input contract. Only Core can attest the selected graph accepts it.</summary>
internal static class MediaNegativePromptInput
{
    internal const int MaximumCharacters = 2000;
    internal const string UnsupportedGraphMessage =
        "The selected image model does not expose active negative conditioning (for example a CFG=1 distilled model). Choose a compatible image model on the PC or leave the negative prompt blank.";

    internal static bool TryNormalize(string? text, out string? normalized)
    {
        normalized = null;
        if (text == null) return true;
        if (text.Length > MaximumCharacters) return false;
        for (int i = 0; i < text.Length; i++)
        {
            char character = text[i];
            if (char.IsControl(character) && character is not ('\r' or '\n' or '\t')) return false;
            if (char.IsHighSurrogate(character))
            {
                if (++i >= text.Length || !char.IsLowSurrogate(text[i])) return false;
            }
            else if (char.IsLowSurrogate(character)) return false;
        }
        if (!string.IsNullOrWhiteSpace(text)) normalized = text.Trim();
        return true;
    }

    internal static bool IsGraphRefusal(MediaJobRequest? request, string? error) =>
        request?.Type == "image" && !string.IsNullOrEmpty(request.NegativePrompt)
        && string.Equals(error, UnsupportedGraphMessage, StringComparison.Ordinal);
}
