using System;
using System.Linq;
using System.Text.RegularExpressions;
using PaRuX.Contracts;
using PaRuX.Models;

namespace PaRuX.Services;

internal static class ChatPrintableRevisionPolicy
{
    private static readonly Regex UnplacedHole = new(
        @"^(?:add (?:a )?[0-9]{1,2}(?:[.,][0-9])?\s*mm (?:through[- ])?hole|(?:aggiungi (?:un )?)?foro(?: passante)? da [0-9]{1,2}(?:[.,][0-9])?\s*mm)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // Implicit references never search backward: even a failed/newer turn cuts off the prior STL.
    internal static (ChatMessage? Target, bool NeedsPosition) InspectFollowUp(Conversation owner, string? text)
    {
        if (text is null || text.Length > 80) return default;
        bool needsPosition = !PrintableHoleRevision.IsSupportedRevision(text);
        if (needsPosition && !UnplacedHole.IsMatch(text.Trim().TrimEnd('.', '!').Trim()))
            return default;

        ChatMessage? last = owner.Messages.LastOrDefault();
        if (last == null || !IsSelectable(owner, last)
            || last.TextInterruption != null
            || last.Attachments.Count(a => a.MediaType == "model/stl") != 1
            || !Guid.TryParseExact(last.MessageId, "N", out _)
            || owner.Messages.Count(m => string.Equals(m.MessageId, last.MessageId, StringComparison.Ordinal)) != 1)
            return default;

        return (last, needsPosition);
    }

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
