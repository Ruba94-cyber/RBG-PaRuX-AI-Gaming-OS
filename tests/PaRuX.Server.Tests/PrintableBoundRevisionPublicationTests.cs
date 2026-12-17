using PaRuX.Models;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class PrintableBoundRevisionPublicationTests
{
    private sealed class Rig
    {
        public Conversation Owner = new();
        public ChatMessage Target = new()
        {
            Role = "assistant", MessageId = Guid.NewGuid().ToString("N"), PrintableRecipeJson = "{}",
            PrintableStlSha256 = new('A', 64)
        };
        public ChatAttachment Source = new() { MediaType = "model/stl", LocalPath = "inert-reference.stl" };
        public ChatMessage Request = new() { Role = "user", Content = "Make it 2 mm taller" };
        public ChatMessage Reply = new() { Role = "assistant", IsStreaming = true };
        public Conversation Active;
        public long Visit = 1;
        public ChatPrintableRevisionPolicy.RevisionSource Receipt;

        public Rig()
        {
            Active = Owner;
            Target.Attachments.Add(Source);
            Target.PrintableRecipeOwnerId = Request.PrintableRecipeOwnerId = Owner.Id;
            Request.PrintableRevisionTargetId = Target.MessageId;
            Owner.Messages.Add(Target);
            Owner.Messages.Add(Request);
            Owner.Messages.Add(Reply);
            Receipt = ChatPrintableRevisionPolicy.CaptureRevisionSource(Owner, Visit, Request, Reply)!;
            Assert.NotNull(Receipt);
        }

        public bool Current() => Receipt.Matches(Active, Visit);
    }

    [Theory]
    [InlineData("other-visit")]
    [InlineData("leave-and-return")]
    [InlineData("private")]
    [InlineData("replace-same-path")]
    [InlineData("different-path")]
    [InlineData("different-digest")]
    [InlineData("different-recipe")]
    [InlineData("different-prompt")]
    [InlineData("request-removed")]
    [InlineData("reply-removed")]
    [InlineData("newer-message")]
    [InlineData("same")]
    public async Task Only_the_exact_current_revision_can_survive_a_delayed_source_check(string change)
    {
        var rig = new Rig();
        var verified = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var verification = rig.Receipt.VerifyAsync(rig.Current, (path, digest, _) =>
        {
            Assert.Equal(rig.Source.LocalPath, path);
            Assert.Equal(rig.Target.PrintableStlSha256, digest);
            return verified.Task;
        }, default);
        switch (change)
        {
            case "other-visit": rig.Active = new Conversation(); break;
            case "leave-and-return": rig.Visit += 2; break;
            case "private": rig.Owner.IsIncognito = true; break;
            case "replace-same-path":
                rig.Target.Attachments[0] = new ChatAttachment { MediaType = "model/stl", LocalPath = rig.Source.LocalPath };
                break;
            case "different-path": rig.Source.LocalPath = "inert-changed.stl"; break;
            case "different-digest": rig.Target.PrintableStlSha256 = new('B', 64); break;
            case "different-recipe": rig.Target.PrintableRecipeJson = "{ }"; break;
            case "different-prompt": rig.Request.Content = "Make it 3 mm taller"; break;
            case "request-removed": rig.Owner.Messages.Remove(rig.Request); break;
            case "reply-removed": rig.Owner.Messages.Remove(rig.Reply); break;
            case "newer-message": rig.Owner.Messages.Add(new ChatMessage { Role = "user", Content = "Change topic" }); break;
        }
        verified.SetResult(true);
        Assert.Equal(change == "same", await verification);
        Assert.Equal(change == "same", rig.Current());
    }

    [Fact]
    public async Task Same_path_with_failed_recheck_and_canceled_check_do_not_admit_publication()
    {
        var rig = new Rig();
        Assert.True(rig.Current());
        Assert.False(await rig.Receipt.VerifyAsync(rig.Current, (_, _, _) => Task.FromResult(false), default));

        using var cancellation = new CancellationTokenSource();
        var delayed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = rig.Receipt.VerifyAsync(rig.Current, (_, _, _) => delayed.Task, cancellation.Token);
        cancellation.Cancel();
        delayed.SetResult(true);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await pending);
    }
}
