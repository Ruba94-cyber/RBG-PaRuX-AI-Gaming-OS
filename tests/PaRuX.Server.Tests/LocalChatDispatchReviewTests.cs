using System.Security.Cryptography;
using System.Text.Json.Nodes;
using PaRuX.Contracts;
using PaRuX.Models;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class LocalChatDispatchReviewTests
{
    [Fact]
    public void Exact_signed_chat_reply_shows_only_the_verified_redacted_dispatch()
    {
        var (owner, reply) = Fixture();
        using ECDsa signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var now = DateTimeOffset.UtcNow;
        reply.LocalComputerUseReceipt = Signed(owner, reply, signer, now);
        int summaryChecks = 0, actionChecks = 0;
        string? summary = ChatComputerUseReceipt.BuildLine(owner, reply, reply.LocalComputerUseReceipt,
            (scope, attempt, json) =>
            {
                summaryChecks++;
                return ComputerUseRunAttestation.Verify(signer, scope, json, now, out _, attempt);
            });
        Assert.Equal(1, summaryChecks);
        Assert.Contains("dispatch signatures require a separate check", summary);
        Assert.DoesNotContain("Verified attempt signatures", summary);
        var review = Assert.IsType<ChatComputerUseReceipt.DispatchReview>(
            ChatComputerUseReceipt.CaptureDispatchReview(owner, reply));
        Assert.True(review.Matches(owner, reply));

        Assert.Equal(0, actionChecks);
        var verified = review.Verify((scope, attempt, json) =>
        {
            actionChecks++;
            return ComputerUseRunAttestation.VerifyActionDispatches(signer, scope, json, now, attempt);
        });
        Assert.Equal(1, actionChecks);
        string text = ComputerUseGuiReceiptPresenter.BuildVerifiedDispatchReview(verified, false);
        Assert.Contains("Verified attempt signatures: 1.", text, StringComparison.Ordinal);
        Assert.Contains("Attempt 1: dispatch recorded by the executor", text, StringComparison.Ordinal);
        Assert.Contains("not OS effects or goal completion", text, StringComparison.Ordinal);
        Assert.DoesNotContain("private synthetic reply", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Changed_text_conversation_reply_or_exact_archive_receipt_invalidates_review()
    {
        var (owner, reply) = Fixture();
        using ECDsa signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var outcome = Signed(owner, reply, signer, DateTimeOffset.UtcNow);
        reply.LocalComputerUseReceipt = outcome;
        var review = ChatComputerUseReceipt.CaptureDispatchReview(owner, reply)!;
        Assert.False(review.Matches(new Conversation { Id = owner.Id }, reply));
        Assert.False(review.Matches(owner, new ChatMessage { MessageId = reply.MessageId, Content = reply.Content }));
        reply.Content = "edited";
        Assert.False(review.Matches(owner, reply));
        reply.Content = "private synthetic reply";
        reply.LocalComputerUseReceipt = outcome with { };
        Assert.False(review.Matches(owner, reply));
        reply.LocalComputerUseReceipt = outcome;
        reply.IsStreaming = true;
        Assert.False(review.Matches(owner, reply));
        Assert.Null(ChatComputerUseReceipt.CaptureDispatchReview(owner, reply));
        reply.IsStreaming = false;
        owner.IsIncognito = true;
        Assert.False(review.Matches(owner, reply));
        Assert.Null(ChatComputerUseReceipt.CaptureDispatchReview(owner, reply));
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("null")]
    [InlineData("empty")]
    [InlineData("wrong count")]
    [InlineData("object")]
    public void Historical_receipts_remain_readable_without_an_action_review(string shape)
    {
        var (owner, reply) = Fixture();
        using ECDsa signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var outcome = Signed(owner, reply, signer, DateTimeOffset.UtcNow);
        var json = JsonNode.Parse(outcome.ResultJson)!.AsObject();
        switch (shape)
        {
            case "missing": json.Remove("guiActionAttestations"); break;
            case "null": json["guiActionAttestations"] = null; break;
            case "empty": json["guiActionAttestations"] = new JsonArray(); break;
            case "object": json["guiActionAttestations"] = new JsonObject(); break;
            case "wrong count":
                var actions = json["guiActionAttestations"]!.AsArray();
                actions.Add(actions[0]!.DeepClone());
                break;
        }
        reply.LocalComputerUseReceipt = outcome with { ResultJson = json.ToJsonString() };
        Assert.Null(ChatComputerUseReceipt.CaptureDispatchReview(owner, reply));
        Assert.NotNull(ComputerUseGuiReceiptPresenter.BuildLine("computer-use", reply.LocalComputerUseReceipt.ResultJson));
    }

    [Fact]
    public void Invalid_action_signature_cannot_display_even_one_verified_ordinal()
    {
        var (owner, reply) = Fixture();
        using ECDsa signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var now = DateTimeOffset.UtcNow;
        var outcome = Signed(owner, reply, signer, now);
        var json = JsonNode.Parse(outcome.ResultJson)!.AsObject();
        json["guiActionAttestations"]![0]!["signature"] = new string('A', 88);
        reply.LocalComputerUseReceipt = outcome with { ResultJson = json.ToJsonString() };
        var review = ChatComputerUseReceipt.CaptureDispatchReview(owner, reply)!;
        var verified = review.Verify((scope, attempt, input) =>
            ComputerUseRunAttestation.VerifyActionDispatches(signer, scope, input, now, attempt));
        Assert.Null(verified);
        Assert.Equal("Action signatures unverified.", ComputerUseGuiReceiptPresenter.BuildVerifiedDispatchReview(verified, false));
    }

    [Fact]
    public void A_removed_or_value_equivalent_replaced_reply_cannot_keep_a_dispatch_review()
    {
        var (owner, reply) = Fixture();
        using ECDsa signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        reply.LocalComputerUseReceipt = Signed(owner, reply, signer, DateTimeOffset.UtcNow);
        var review = Assert.IsType<ChatComputerUseReceipt.DispatchReview>(
            ChatComputerUseReceipt.CaptureDispatchReview(owner, reply));
        owner.Messages.Clear();
        owner.Messages.Add(new ChatMessage { MessageId = reply.MessageId, Role = reply.Role, Content = reply.Content,
            LocalComputerUseReceipt = reply.LocalComputerUseReceipt });
        Assert.False(review.Matches(owner, reply));
        Assert.Null(ChatComputerUseReceipt.CaptureDispatchReview(owner, reply));
    }

    [Theory]
    [InlineData(1, 0u)]
    [InlineData(2, 1u)]
    [InlineData(1, 2u)]
    public void A_mismatched_aggregate_from_the_verifier_cannot_display_verified_ordinals(int attempted, uint mask)
    {
        var (owner, reply) = Fixture();
        using ECDsa signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        reply.LocalComputerUseReceipt = Signed(owner, reply, signer, DateTimeOffset.UtcNow);
        var review = Assert.IsType<ChatComputerUseReceipt.DispatchReview>(
            ChatComputerUseReceipt.CaptureDispatchReview(owner, reply));
        var inconsistent = review.Verify((_, _, _) => new(attempted, mask));
        Assert.Null(inconsistent);
        Assert.Equal("Action signatures unverified.",
            ComputerUseGuiReceiptPresenter.BuildVerifiedDispatchReview(inconsistent, false));
    }

    [Fact]
    public void Reading_the_saved_summary_does_not_run_the_per_action_verifier_or_publish_ordinals()
    {
        const string relative = "src/PaRuX.App/Services/ChatComputerUseReceipt.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string service = File.ReadAllText(Path.Combine(root.FullName, relative));
        int a = service.IndexOf("internal static string? BuildLine(", StringComparison.Ordinal);
        Assert.True(a >= 0);
        string summary = service[a..];
        Assert.Contains("WindowsComputerUseReceiptKey.TryVerify(", summary);
        Assert.DoesNotContain("TryVerifyActions", summary);
        Assert.DoesNotContain("TryVerifyActionDispatches", summary);
        string view = File.ReadAllText(Path.Combine(root.FullName, "src", "PaRuX.App", "Views", "ChatView.xaml.cs"));
        int b = view.IndexOf("private void AddLocalComputerUseReview(", StringComparison.Ordinal);
        string details = view[b..view.IndexOf("private void SyncStreamingChrome(", b, StringComparison.Ordinal)];
        Assert.Contains("check.Click += async", details);
        Assert.Contains("Task.Run(() => review.Verify())", details);
        Assert.Contains("if (!IsCurrent()) return;", details);
    }

    [Theory]
    [InlineData("missing-scope")]
    [InlineData("malformed-scope")]
    [InlineData("mismatched-scope")]
    [InlineData("duplicate")]
    [InlineData("case-alias")]
    [InlineData("branch-duplicate")]
    public void Unbound_or_ambiguous_saved_reply_never_requests_a_positive_verification(string variant)
    {
        var (owner, reply) = Fixture();
        // Ensure that the alias fixture has at least one case-sensitive letter.
        if (variant == "case-alias") reply.MessageId = new string('a', 32);
        using ECDsa syntheticSigner = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var exact = Signed(owner, reply, syntheticSigner, DateTimeOffset.UtcNow);
        reply.LocalComputerUseReceipt = exact;
        var cached = new ChatComputerUseReceipt.PresentationScope(owner, reply, exact);
        var actionReview = ChatComputerUseReceipt.CaptureDispatchReview(owner, reply);
        Assert.True(cached.Matches(owner, reply));
        Assert.NotNull(actionReview);
        switch (variant)
        {
            case "missing-scope": reply.LocalComputerUseReceipt = exact with { CompletedReplyScope = null }; break;
            case "malformed-scope": reply.LocalComputerUseReceipt = exact with { CompletedReplyScope = "bad" }; break;
            case "mismatched-scope": reply.LocalComputerUseReceipt = exact with { CompletedReplyScope = Guid.NewGuid().ToString("N") }; break;
            case "duplicate": owner.Messages.Add(new() { MessageId = reply.MessageId, Role = "user" }); break;
            case "case-alias": owner.Messages.Add(new() { MessageId = new string('A', 32), Role = "assistant" }); break;
            case "branch-duplicate":
                owner.Branches.Add(new ConversationBranch { Messages = [new() { MessageId = reply.MessageId }] });
                break;
        }

        Assert.False(cached.Matches(owner, reply));
        Assert.Null(ChatComputerUseReceipt.BuildLine(owner, reply, reply.LocalComputerUseReceipt,
            (_, _, _) => throw new InvalidOperationException("Summary verifier must not run.")));
        Assert.Null(ChatComputerUseReceipt.CaptureDispatchReview(owner, reply));
        Assert.Null(actionReview.Verify((_, _, _) => throw new InvalidOperationException("Action verifier must not run.")));
    }

    [Fact]
    public void Positive_summary_is_discarded_if_the_exact_reply_becomes_ambiguous_during_the_check()
    {
        var (owner, reply) = Fixture();
        using ECDsa syntheticSigner = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        reply.LocalComputerUseReceipt = Signed(owner, reply, syntheticSigner, DateTimeOffset.UtcNow);
        int checks = 0;
        Assert.Null(ChatComputerUseReceipt.BuildLine(owner, reply, reply.LocalComputerUseReceipt, (_, _, _) =>
        {
            checks++;
            owner.Messages.Add(new ChatMessage { MessageId = reply.MessageId });
            return true;
        }));
        Assert.Equal(1, checks);
    }

    [Fact]
    public void Verified_action_set_is_discarded_if_scope_retires_during_the_check()
    {
        var (owner, reply) = Fixture();
        using ECDsa syntheticSigner = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        reply.LocalComputerUseReceipt = Signed(owner, reply, syntheticSigner, DateTimeOffset.UtcNow);
        var review = Assert.IsType<ChatComputerUseReceipt.DispatchReview>(
            ChatComputerUseReceipt.CaptureDispatchReview(owner, reply));
        int checks = 0;
        Assert.Null(review.Verify((_, _, _) =>
        {
            checks++;
            reply.LocalComputerUseReceipt = reply.LocalComputerUseReceipt! with { CompletedReplyScope = null };
            return new(1, 1u);
        }));
        Assert.Equal(1, checks);
    }

    private static (Conversation, ChatMessage) Fixture()
    {
        var owner = new Conversation { Id = Guid.NewGuid().ToString("N") };
        var reply = new ChatMessage { MessageId = Guid.NewGuid().ToString("N"), Role = "assistant", Content = "private synthetic reply" };
        owner.Messages.Add(reply);
        return (owner, reply);
    }

    private static LocalChatComputerUseOutcome Signed(Conversation owner, ChatMessage reply, ECDsa signer, DateTimeOffset now)
    {
        var attempt = Guid.NewGuid();
        var scope = ChatComputerUseReceipt.BoundCompletedReplyId(owner.Id, reply.MessageId, reply.Content)!;
        var receipt = ComputerUseGuiRunTrace.LocalLaunchDispatch(true);
        var signed = ComputerUseRunAttestation.Sign(signer, scope, attempt, now, receipt)!;
        return new(attempt, ChatComputerUseReceipt.Serialize(receipt,
            new(signed, ComputerUseRunAttestation.SignActions(signer, scope, signed, receipt))))
        { CompletedReplyScope = scope };
    }
}
