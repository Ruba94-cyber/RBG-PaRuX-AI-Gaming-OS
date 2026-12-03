using PaRuX.Models;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class DesktopChatWireHistoryTests
{
    [Theory]
    [InlineData("cancelled", false)]
    [InlineData("failed", false)]
    [InlineData("restart", false)]
    [InlineData(null, true)]
    public void Ordinary_history_keeps_completed_answers_and_user_questions_without_sending_partial_text(
        string? interruption, bool streaming)
    {
        var previous = new ChatMessage { Role = "user", Content = "Describe the report." };
        var completed = new ChatMessage { Role = "assistant", Content = "One completed summary." };
        var question = new ChatMessage { Role = "user", Content = "Now describe the appendix." };
        var incomplete = new ChatMessage
        {
            Role = "Assistant", Content = "This draft is unfinished", TextInterruption = interruption, IsStreaming = streaming
        };
        var followUp = new ChatMessage { Role = "user", Content = "Please list the headings." };
        ChatMessage[] history = [previous, completed, question, incomplete, followUp];

        Assert.Equal(new[] { previous, completed, question, followUp },
            DesktopChatWireHistory.Select(history, continueFinalMessage: false));
        Assert.Equal("This draft is unfinished", history[3].Content);
        Assert.Equal(interruption, history[3].TextInterruption);
        Assert.Equal(streaming, history[3].IsStreaming);
    }

    [Fact]
    public void An_ineligible_final_message_does_not_allow_continuing_an_older_valid_answer()
    {
        var prior = new ChatMessage { Role = "assistant", Content = "Earlier valid text" };
        Assert.False(DesktopChatWireHistory.HasUsableContinuation([]));
        Assert.False(DesktopChatWireHistory.HasUsableContinuation([prior,
            new ChatMessage { Role = "assistant", Content = "  " }]));
        Assert.False(DesktopChatWireHistory.HasUsableContinuation([prior,
            new ChatMessage { Role = "assistant", Content = "Error notice", IsError = true }]));
        Assert.False(DesktopChatWireHistory.HasUsableContinuation([prior,
            new ChatMessage { Role = "user", Content = "New question" }]));
        Assert.True(DesktopChatWireHistory.HasUsableContinuation([prior,
            new ChatMessage { Role = "assistant", Content = "Reviewed draft", TextInterruption = "cancelled" }]));
    }

    [Theory]
    [InlineData("cancelled")]
    [InlineData(null)]
    public void Explicit_continuation_keeps_exact_final_prefix_and_required_user_but_not_older_drafts(string? selectedInterruption)
    {
        var older = new ChatMessage { Role = "assistant", Content = "Do not send", TextInterruption = "failed" };
        var question = new ChatMessage { Role = "user", Content = "Describe the report." };
        // Desktop sets IsStreaming on the selected reply before calling ContinueAsync.
        var selected = new ChatMessage
        {
            Role = "assistant", Content = "The reviewed prefix", TextInterruption = selectedInterruption, IsStreaming = true
        };
        ChatMessage[] history = [older, question, selected];
        Assert.Equal(new[] { question, selected }, DesktopChatWireHistory.Select(history, continueFinalMessage: true));
        Assert.Equal(new[] { question }, DesktopChatWireHistory.Select(history, continueFinalMessage: false));

        var unrelated = new ChatMessage { Role = "user", Content = "New question" };
        Assert.Equal(new[] { question, unrelated },
            DesktopChatWireHistory.Select([older, question, selected, unrelated], continueFinalMessage: true));
    }
}
