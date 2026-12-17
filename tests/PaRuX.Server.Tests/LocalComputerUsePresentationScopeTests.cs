using PaRuX.Contracts;
using PaRuX.Models;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class LocalComputerUsePresentationScopeTests
{
    [Theory]
    [InlineData("message-id")]
    [InlineData("conversation-id")]
    [InlineData("conversation")]
    [InlineData("reply")]
    [InlineData("role")]
    [InlineData("streaming")]
    [InlineData("incognito")]
    [InlineData("text")]
    [InlineData("receipt")]
    [InlineData("detached")]
    public void The_same_visible_scope_alone_keeps_a_previous_receipt_presentation(string change)
    {
        var owner = new Conversation { Id = Guid.NewGuid().ToString("N") };
        var reply = new ChatMessage
        {
            Role = "assistant", MessageId = Guid.NewGuid().ToString("N"), Content = "synthetic reply"
        };
        var outcome = new LocalChatComputerUseOutcome(Guid.NewGuid(), "{}")
        { CompletedReplyScope = ChatComputerUseReceipt.BoundCompletedReplyId(owner.Id, reply.MessageId, reply.Content) };
        reply.LocalComputerUseReceipt = outcome;
        owner.Messages.Add(reply);
        var scope = new ChatComputerUseReceipt.PresentationScope(owner, reply, outcome);
        Assert.True(scope.Matches(owner, reply));

        switch (change)
        {
            case "message-id": reply.MessageId = Guid.NewGuid().ToString("N"); break;
            case "conversation-id": owner.Id = Guid.NewGuid().ToString("N"); break;
            case "conversation": owner = new Conversation { Id = owner.Id }; break;
            case "reply":
                reply = new ChatMessage
                {
                    Role = reply.Role, MessageId = reply.MessageId, Content = reply.Content,
                    LocalComputerUseReceipt = outcome
                };
                break;
            case "role": reply.Role = "user"; break;
            case "streaming": reply.IsStreaming = true; break;
            case "incognito": owner.IsIncognito = true; break;
            case "text": reply.Content += " revised"; break;
            case "receipt": reply.LocalComputerUseReceipt = outcome with { }; break;
            case "detached": owner.Messages.Remove(reply); break;
        }
        Assert.False(scope.Matches(owner, reply));
        Assert.Equal(change is not ("role" or "streaming" or "incognito"),
            ChatComputerUseReceipt.IsEligibleForPresentation(owner, reply));
        Assert.Equal(change is not ("role" or "streaming" or "incognito" or "detached" or "reply" or "conversation"),
            ChatComputerUseReceipt.OwnsDisplayedReceipt(owner, reply));
    }
}
