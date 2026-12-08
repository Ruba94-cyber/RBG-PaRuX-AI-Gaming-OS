using System;
using System.Linq;
using PaRuX.Contracts;
using PaRuX.Models;

namespace PaRuX.Services;

internal static class ChatPrintableRevisionPolicy
{
    internal static bool IsSelectable(Conversation owner, ChatMessage target) =>
        target.Role == "assistant" && !target.IsStreaming && !target.IsError
        && owner.Messages.Contains(target)
        && string.Equals(target.PrintableRecipeOwnerId, owner.Id, StringComparison.Ordinal)
        && target.PrintableRecipeJson is { Length: > 0 and <= PrintableHeightRevision.MaximumRecipeCharacters }
        && target.Attachments?.Any(a => a.MediaType == "model/stl") == true;

    internal static string? Resolve(Conversation owner, ChatMessage request)
    {
        if (request.Role != "user" || !PrintableHoleRevision.IsSupportedRevision(request.Content)
            || !string.Equals(request.PrintableRecipeOwnerId, owner.Id, StringComparison.Ordinal)
            || !Guid.TryParseExact(request.PrintableRevisionTargetId, "N", out _))
            return null;

        int requestIndex = owner.Messages.IndexOf(request);
        if (requestIndex < 1) return null;
        ChatMessage[] matches = owner.Messages.Take(requestIndex)
            .Where(m => string.Equals(m.MessageId, request.PrintableRevisionTargetId, StringComparison.Ordinal)).Take(2).ToArray();
        return matches.Length == 1 && IsSelectable(owner, matches[0]) ? matches[0].PrintableRecipeJson : null;
    }
}
