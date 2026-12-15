using System.Linq;
using PaRuX.Intelligence;
using PaRuX.Models;

namespace PaRuX.Services;

internal static class ChatUsageReportPresenter
{
    internal static string Build(Conversation? conversation, bool italian)
    {
        // A local storyboard notice is not a provider reply with missing data.
        // Preserve observed usage and legacy replies with no explicit local marker.
        var replies = conversation?.Messages
            .Where(m => m.Role == "assistant" && !m.IsError && !m.IsStreaming && m.TextInterruption == null
                && (m.Usage is not null || m.CharacterReferenceAction != ChatCharacterReferencePolicy.StorySummary))
            .Select(m => m.Usage)
            .ToArray() ?? System.Array.Empty<ChatTokenUsage?>();

        // Missing data on the last completed reply must not resolve to an earlier one.
        return ChatTokenUsageFormatter.BuildReport(ChatTokenUsageFormatter.Summarize(replies),
            replies.LastOrDefault(), italian);
    }
}
