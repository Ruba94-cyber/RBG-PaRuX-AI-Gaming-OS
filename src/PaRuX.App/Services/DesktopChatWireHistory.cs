using System;
using System.Collections.Generic;
using PaRuX.Models;

namespace PaRuX.Services
{
    internal static class DesktopChatWireHistory
    {
        internal static bool HasUsableContinuation(IReadOnlyList<ChatMessage> history) =>
            history.Count > 0 && !ChatCharacterReferencePolicy.IsLocalTurn(history[^1]) &&
            string.Equals(history[^1].Role, "assistant", StringComparison.OrdinalIgnoreCase) &&
            !history[^1].IsError && !string.IsNullOrWhiteSpace(history[^1].Content);

        internal static IEnumerable<ChatMessage> Select(
            IReadOnlyList<ChatMessage> history, bool continueFinalMessage)
        {
            for (int index = 0; index < history.Count; index++)
            {
                ChatMessage message = history[index];
                if (ChatCharacterReferencePolicy.IsLocalTurn(message)) continue;
                if (string.Equals(message.Role, "assistant", StringComparison.OrdinalIgnoreCase) &&
                    (message.IsStreaming || message.TextInterruption != null) &&
                    !(continueFinalMessage && index == history.Count - 1))
                    continue;

                // ChatMessage has no reliable answer-to-question link. Preserve the original
                // user context rather than inferring ownership by adjacency.
                yield return message;
            }
        }
    }
}
