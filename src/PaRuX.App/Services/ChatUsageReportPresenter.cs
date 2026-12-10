using System.Linq;
using PaRuX.Intelligence;
using PaRuX.Models;

namespace PaRuX.Services;

internal static class ChatUsageReportPresenter
{
    internal static string Build(Conversation? conversation, bool italian)
    {
        // Keep the historical report's definition of a completed reply unchanged.
        var replies = conversation?.Messages
            .Where(m => m.Role == "assistant" && !m.IsError && !m.IsStreaming && m.TextInterruption == null)
            .Select(m => m.Usage)
            .ToArray() ?? System.Array.Empty<ChatTokenUsage?>();

        // Missing data on the last completed reply must not resolve to an earlier one.
        return ChatTokenUsageFormatter.BuildReport(ChatTokenUsageFormatter.Summarize(replies),
            replies.LastOrDefault(), italian);
    }
}
