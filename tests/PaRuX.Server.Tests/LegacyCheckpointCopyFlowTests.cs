using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class LegacyCheckpointCopyFlowTests
{
    private static readonly LegacyCheckpointInventoryItem Selected = new("legacy.safetensors", "z-image", 123);
    private static readonly LegacyCheckpointReview Exact = new("0123456789abcdef0123456789abcdef", Selected.FileName,
        Selected.SizeBytes, new string('a', 64), Selected.FamilyId, "diffusion_models");

    [Theory]
    [InlineData("name")]
    [InlineData("size")]
    [InlineData("family")]
    [InlineData("destination")]
    [InlineData("digest")]
    public async Task A_review_cannot_substitute_the_selected_local_file(string mismatch)
    {
        var flow = new LegacyCheckpointCopyFlow();
        var reply = mismatch switch
        {
            "name" => Exact with { FileName = "LEGACY.safetensors" },
            "size" => Exact with { SizeBytes = Exact.SizeBytes + 1 },
            "family" => Exact with { Family = "sdxl" },
            "destination" => Exact with { DestinationFolder = "..\\models" },
            _ => Exact with { Sha256 = new string('z', 64) }
        };
        var result = await flow.RunAsync(Selected, (_, _) => Task.FromResult(reply),
            _ => throw new InvalidOperationException("The substituted review must not open a dialog."),
            _ => throw new InvalidOperationException("The substituted review must not send a copy."),
            () => true, default);
        Assert.Equal(LegacyCheckpointCopyResult.ReviewUnavailable, result);
    }

    [Theory]
    [InlineData("prepare", nameof(LegacyCheckpointCopyResult.Superseded))]
    [InlineData("dialog", nameof(LegacyCheckpointCopyResult.Superseded))]
    [InlineData("close", nameof(LegacyCheckpointCopyResult.Declined))]
    public async Task Superseded_or_declined_scope_does_not_dispatch_copy(string stage, string expected)
    {
        var flow = new LegacyCheckpointCopyFlow();
        bool current = true;
        int dialogs = 0, copies = 0;
        var result = await flow.RunAsync(Selected, (_, _) =>
        {
            if (stage == "prepare") current = false;
            return Task.FromResult(Exact);
        }, _ =>
        {
            dialogs++;
            if (stage == "dialog") current = false;
            return Task.FromResult(stage != "close");
        }, _ =>
        {
            copies++;
            return Task.FromResult(new LegacyCheckpointCopyReply("copied", "original_preserved"));
        }, () => current, default);
        Assert.Equal(expected, result.ToString());
        Assert.Equal(stage == "prepare" ? 0 : 1, dialogs);
        Assert.Equal(0, copies);
    }

    [Fact]
    public async Task Lost_copy_reply_is_unconfirmed_and_duplicate_cannot_dispatch()
    {
        var flow = new LegacyCheckpointCopyFlow();
        var dispatched = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int copies = 0, reviews = 0;
        using var visibility = new CancellationTokenSource();
        Task<LegacyCheckpointCopyResult> Start() => flow.RunAsync(Selected, (_, _) =>
        {
            reviews++;
            return Task.FromResult(Exact);
        }, _ => Task.FromResult(true), async id =>
        {
            Assert.Equal(Exact.ReviewId, id);
            copies++;
            dispatched.TrySetResult();
            await release.Task.WaitAsync(TimeSpan.FromSeconds(5));
            throw new HttpRequestException("Synthetic lost acknowledgment.");
        }, () => true, visibility.Token);

        Task<LegacyCheckpointCopyResult> first = Start();
        try
        {
            await dispatched.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(LegacyCheckpointCopyResult.Busy, await Start());
            visibility.Cancel(); // Leaving does not reinterpret or retry a dispatched write.
        }
        finally { release.TrySetResult(); }
        Assert.Equal(LegacyCheckpointCopyResult.Unconfirmed, await first);
        Assert.Equal(1, reviews);
        Assert.Equal(1, copies);
        Assert.False(flow.IsBusy);
    }

    [Theory]
    [InlineData("copied", "original_preserved", null, nameof(LegacyCheckpointCopyResult.Copied))]
    [InlineData("already_installed", "exact_bytes_already_present", null, nameof(LegacyCheckpointCopyResult.AlreadyInstalled))]
    [InlineData("refused", "review_expired", null, nameof(LegacyCheckpointCopyResult.Refused))]
    [InlineData(null, null, "checkpoint_migration_paused_for_gaming", nameof(LegacyCheckpointCopyResult.Refused))]
    [InlineData("copied", "unknown", null, nameof(LegacyCheckpointCopyResult.Unconfirmed))]
    public async Task Only_recognized_Core_receipts_claim_copy_outcome(
        string? status, string? reason, string? error, string expected)
    {
        var flow = new LegacyCheckpointCopyFlow();
        var result = await flow.RunAsync(Selected, (_, _) => Task.FromResult(Exact), _ => Task.FromResult(true),
            id =>
            {
                Assert.Equal(Exact.ReviewId, id);
                return Task.FromResult(new LegacyCheckpointCopyReply(status, reason, error));
            }, () => true, default);
        Assert.Equal(expected, result.ToString());
    }

    [Fact]
    public void Desktop_only_sets_async_feedback_for_the_origination_scope()
    {
        string app = FindApp();
        string view = File.ReadAllText(Path.Combine(app, "Views", "ModelHubView.LegacyCheckpointCopy.cs"));
        int afterCopy = view.IndexOf("}, Current, scope.Token);", StringComparison.Ordinal);
        Assert.True(afterCopy >= 0);
        string completedReview = view[afterCopy..];
        int guard = completedReview.IndexOf("if (!Current()) return;", StringComparison.Ordinal);
        int feedback = completedReview.IndexOf("feedback.Text = result switch", StringComparison.Ordinal);
        Assert.True(guard >= 0 && feedback > guard);

        string list = view[view.IndexOf("private async Task ListLegacyCheckpointChoicesAsync()", StringComparison.Ordinal)
            ..view.IndexOf("private async Task ReviewLegacyCheckpointAsync()", StringComparison.Ordinal)];
        Assert.Contains("if (!OwnsLegacyCheckpointScope(scope)) return;", list, StringComparison.Ordinal);
        Assert.Contains("finally { EndLegacyCheckpointScope(scope); }", list, StringComparison.Ordinal);
        Assert.DoesNotContain("Local file listing closed", list, StringComparison.Ordinal);
        Assert.Contains("A requested copy may still finish", view, StringComparison.Ordinal);
    }

    [Fact]
    public void Desktop_confirmation_requires_the_original_core_and_an_attested_connection()
    {
        string app = FindApp();
        string client = File.ReadAllText(Path.Combine(app, "Services", "MediaCheckpointsClient.cs"));
        int start = client.IndexOf("internal async Task<(LegacyCheckpointReview Review, WorkflowQueueIdentity Identity)>", StringComparison.Ordinal);
        int end = client.IndexOf("private static async Task<T> SendAsync<T>", StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start);
        string reviewedClient = client[start..end];
        Assert.Contains("TryReadReviewedCoreIdentity() != reviewedCore", reviewedClient, StringComparison.Ordinal);
        Assert.Contains("SendReviewedAsync<LegacyCheckpointCopyReply>(reviewedCore,", reviewedClient, StringComparison.Ordinal);
        Assert.Contains("new ExpectedPeerIdentity(identity.ProcessId, identity.ProcessStartUtcTicks, identity.ImagePath)", reviewedClient, StringComparison.Ordinal);
        Assert.Contains("allowUnattestedWhenPlatformUnsupported: false", reviewedClient, StringComparison.Ordinal);
        Assert.DoesNotContain("EnsureRunningAsync", reviewedClient, StringComparison.Ordinal);
        Assert.DoesNotContain("RestartAsync", reviewedClient, StringComparison.Ordinal);
    }

    [Fact]
    public void Desktop_wiring_uses_the_two_narrow_routes_and_explicit_approval_only()
    {
        string app = FindApp();
        string client = File.ReadAllText(Path.Combine(app, "Services", "MediaCheckpointsClient.cs"));
        Assert.Contains("/api/v1/media/checkpoints/misplaced/copy-review\"", client, StringComparison.Ordinal);
        Assert.Contains("/api/v1/media/checkpoints/misplaced/copy-reviewed\"", client, StringComparison.Ordinal);
        Assert.Contains("new { selected.FileName, selected.SizeBytes }", client, StringComparison.Ordinal);
        Assert.Contains("new { reviewId }", client, StringComparison.Ordinal);
        Assert.DoesNotContain("/api/v1/media/checkpoints/misplaced/migrate", client, StringComparison.Ordinal);
        Assert.DoesNotContain("IncludeUserManaged", client, StringComparison.Ordinal);
        string view = File.ReadAllText(Path.Combine(app, "Views", "ModelHubView.LegacyCheckpointCopy.cs"));
        Assert.Contains("_legacyCheckpointList.Click +=", view, StringComparison.Ordinal);
        Assert.Contains("_legacyCheckpointReview.Click +=", view, StringComparison.Ordinal);
        Assert.Contains("await dialog.ShowAsync() == ContentDialogResult.Primary", view, StringComparison.Ordinal);
        Assert.Contains("DefaultButton = ContentDialogButton.Close", view, StringComparison.Ordinal);
        Assert.Contains("Copy not confirmed", view, StringComparison.Ordinal);
    }

    private static string FindApp()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        return Path.Combine(root.FullName, "src", "PaRuX.App");
    }
}
