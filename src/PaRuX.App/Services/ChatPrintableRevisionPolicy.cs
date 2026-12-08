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

    // Implicit references never scan older turns. The only exception is the immediately preceding app
    // clarification that is explicitly bound to its request and the STL directly before it.
    internal static (ChatMessage? Target, bool NeedsPosition) InspectFollowUp(Conversation owner, string? text)
    {
        if (text is null || text.Length > 80) return default;
        bool needsPosition = !PrintableHoleRevision.IsSupportedRevision(text);
        if (needsPosition && !UnplacedHole.IsMatch(text.Trim().TrimEnd('.', '!').Trim()))
            return default;

        ChatMessage? last = owner.Messages.LastOrDefault();
        if (!needsPosition && PrintableHoleRevision.TryParse(text, out _)
            && last is { Role: "assistant", IsStreaming: false, IsError: false, TextInterruption: null }
            && !string.IsNullOrEmpty(last.PrintableRevisionTargetId)
            && string.Equals(last.PrintableRecipeOwnerId, owner.Id, StringComparison.Ordinal)
            && owner.Messages.Count >= 3)
        {
            ChatMessage request = owner.Messages[^2], target = owner.Messages[^3];
            if (request.Role == "user" && request.Content is { Length: > 0 and <= 80 } incomplete
                && UnplacedHole.IsMatch(incomplete.Trim().TrimEnd('.', '!').Trim())
                && string.Equals(request.PrintableRecipeOwnerId, owner.Id, StringComparison.Ordinal)
                && string.Equals(request.PrintableRevisionTargetId, last.PrintableRevisionTargetId, StringComparison.Ordinal)
                && string.Equals(target.MessageId, last.PrintableRevisionTargetId, StringComparison.Ordinal)
                && IsImmediateRevisionTarget(owner, target))
                return (target, false);
        }
        if (last == null || !IsImmediateRevisionTarget(owner, last)) return default;

        return (last, needsPosition);
    }

    private static bool IsImmediateRevisionTarget(Conversation owner, ChatMessage target) =>
        IsSelectable(owner, target)
        && Guid.TryParseExact(target.MessageId, "N", out _)
        && owner.Messages.Count(m => string.Equals(m.MessageId, target.MessageId, StringComparison.Ordinal)) == 1;

    internal static bool IsSelectable(Conversation owner, ChatMessage target) =>
        target.Role == "assistant" && !target.IsStreaming && !target.IsError && target.TextInterruption == null
        && owner.Messages.Contains(target)
        && string.Equals(target.PrintableRecipeOwnerId, owner.Id, StringComparison.Ordinal)
        && target.PrintableRecipeJson is { Length: > 0 and <= PrintableHeightRevision.MaximumRecipeCharacters }
        && target.Attachments?.Count(a => a?.MediaType == "model/stl") == 1;

    internal static string? Resolve(Conversation owner, ChatMessage request) =>
        ResolveTarget(owner, request)?.PrintableRecipeJson;

    internal static ChatMessage? ResolveTarget(Conversation owner, ChatMessage request)
    {
        if (request.Role != "user" || !PrintableHoleRevision.IsSupportedRevision(request.Content)
            || !string.Equals(request.PrintableRecipeOwnerId, owner.Id, StringComparison.Ordinal)
            || !Guid.TryParseExact(request.PrintableRevisionTargetId, "N", out _))
            return null;

        int requestIndex = owner.Messages.IndexOf(request);
        if (requestIndex < 1) return null;
        ChatMessage[] matches = owner.Messages.Take(requestIndex)
            .Where(m => string.Equals(m.MessageId, request.PrintableRevisionTargetId, StringComparison.Ordinal)).Take(2).ToArray();
        return matches.Length == 1 && IsSelectable(owner, matches[0]) ? matches[0] : null;
    }
}
