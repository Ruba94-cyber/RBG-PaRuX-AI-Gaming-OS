using System.Text.Json;
using PaRuX.Models;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

/// <summary>Local conversation checkpoint semantics. No model or agent is invoked.</summary>
public sealed class TextGenerationRecoveryTests
{
    private static ChatMessage Partial(string content = "First part") => new()
    {
        Role = "assistant",
        TextGenerationId = "generation-1",
        Content = content,
        Reasoning = "partial reasoning",
        IsStreaming = true
    };

    [Fact]
    public void Reopened_checkpoint_keeps_exact_partial_content_without_restarting_any_work()
    {
        var original = new Conversation();
        original.Messages.Add(new ChatMessage { Role = "user", Content = "Explain this." });
        original.Messages.Add(Partial());
        string json = JsonSerializer.Serialize(original);
        Conversation loaded = JsonSerializer.Deserialize<Conversation>(json)!;
        Assert.True(loaded.Messages[1].IsStreaming); // raw document is still an in-flight snapshot
        loaded.RecoverInterruptedText();
        ChatMessage recovered = loaded.Messages[1];
        Assert.Equal("First part", recovered.Content);
        Assert.Equal("partial reasoning", recovered.Reasoning);
        Assert.Equal("generation-1", recovered.TextGenerationId);
        Assert.Equal("restart", recovered.TextInterruption);
        Assert.False(recovered.IsStreaming);
        Assert.False(recovered.RecoverInterruptedText()); // idempotent
        Assert.True(original.Messages[1].IsStreaming); // detached recovery never mutates the live message
    }

    [Fact]
    public void Checkpoint_extension_matches_only_same_generation_with_unchanged_prefix()
    {
        ChatMessage before = Partial();
        ChatMessage after = Partial("First part, followed by more.");
        after.Reasoning += " continued";
        Assert.True(ChatMessage.IsTextCheckpointExtension(before, after));
        after.IsStreaming = false;
        Assert.True(ChatMessage.IsTextCheckpointExtension(before, after)); // final commit
        before.RecoverInterruptedText();
        Assert.True(ChatMessage.IsTextCheckpointExtension(before, after)); // explicitly resumed prefix
        after.TextGenerationId = "generation-2";
        Assert.False(ChatMessage.IsTextCheckpointExtension(before, after)); // independent regeneration
        after.TextGenerationId = before.TextGenerationId;
        after.Content = "Different answer";
        Assert.False(ChatMessage.IsTextCheckpointExtension(before, after)); // real edit
        after.Content = before.Content;
        after.Reasoning = "different reasoning";
        Assert.False(ChatMessage.IsTextCheckpointExtension(before, after));
    }

    [Fact]
    public void Completed_reply_cannot_be_mistaken_for_a_stream_checkpoint()
    {
        ChatMessage before = Partial();
        before.IsStreaming = false;
        Assert.False(before.RecoverInterruptedText());
        Assert.Null(before.TextInterruption);
        Assert.False(ChatMessage.IsTextCheckpointExtension(before, Partial("First part, more")));
    }

    [Fact]
    public void Legacy_and_media_jobs_are_not_reclassified_as_interrupted_text()
    {
        var old = JsonSerializer.Deserialize<ChatMessage>(
            """{"Role":"assistant","IsStreaming":true,"Content":"legacy"}""")!;
        var media = new ChatMessage { Role = "assistant", IsStreaming = true,
            MediaJobId = "media-1", MediaJobState = "running" };
        Assert.False(old.RecoverInterruptedText());
        Assert.False(media.RecoverInterruptedText());
        Assert.Equal("running", media.MediaJobState);
        Assert.Null(media.TextInterruption);
    }

    [Fact]
    public void Copy_of_checkpoint_is_a_detached_interrupted_reply_not_a_fake_live_stream()
    {
        var source = new Conversation();
        source.Messages.Add(Partial());
        Conversation copy = ConversationBranching.Duplicate(source);
        ChatMessage copied = Assert.Single(copy.Messages);
        Assert.False(copied.IsStreaming);
        Assert.Equal("restart", copied.TextInterruption);
        Assert.Equal("First part", copied.Content);
        Assert.True(source.Messages[0].IsStreaming);
    }

    [Fact]
    public void Retained_branch_checkpoint_is_normalized_when_opening_history()
    {
        var conversation = new Conversation();
        conversation.Branches.Add(new ConversationBranch { Messages = new List<ChatMessage> { Partial() } });
        conversation.RecoverInterruptedText();
        ChatMessage recovered = Assert.Single(conversation.Branches[0].Messages);
        Assert.False(recovered.IsStreaming);
        Assert.Equal("restart", recovered.TextInterruption);
        Assert.Equal("First part", recovered.Content);
    }
}
