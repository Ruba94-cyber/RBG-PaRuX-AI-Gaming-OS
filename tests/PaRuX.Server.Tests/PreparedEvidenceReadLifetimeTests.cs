using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class PreparedEvidenceReadLifetimeTests
{
    [Fact]
    public async Task Explicit_stop_cancels_only_the_exact_transport_and_drops_a_late_reply()
    {
        using var view = new CancellationTokenSource();
        using var exact = new PreparedEvidenceReadLifetime(view.Token, Timeout.InfiniteTimeSpan);
        using var other = new PreparedEvidenceReadLifetime(view.Token, Timeout.InfiniteTimeSpan);
        var pending = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<string?> read = CandidateUtilityReadFence.ReadAsync(
            ct =>
            {
                Assert.Equal(exact.Token, ct);
                return pending.Task;
            }, exact.Token, () => true);
        Assert.False(exact.TryStopFromOwner(ownsCurrentRead: false));
        Assert.False(exact.Token.IsCancellationRequested);
        Assert.True(exact.TryStopFromOwner(ownsCurrentRead: true));
        Assert.True(exact.OwnerStopRequested);
        Assert.True(exact.Token.IsCancellationRequested);
        Assert.False(exact.TryStopFromOwner(ownsCurrentRead: true));
        Assert.False(other.Token.IsCancellationRequested);
        Assert.False(view.IsCancellationRequested);
        pending.SetResult("late result after cancellation");
        Assert.Null(await read);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Automatic_retirement_cannot_be_claimed_as_an_owner_stop(bool cancelOriginalView)
    {
        using var view = new CancellationTokenSource();
        using var reader = new PreparedEvidenceReadLifetime(view.Token, Timeout.InfiniteTimeSpan);
        if (cancelOriginalView) view.Cancel();
        else reader.Retire();

        Assert.True(reader.Token.IsCancellationRequested);
        Assert.False(reader.TryStopFromOwner(ownsCurrentRead: true));
        Assert.False(reader.OwnerStopRequested);
    }

    [Fact]
    public void Saved_evidence_read_uses_the_rendered_inventory_peer_and_never_starts_Core()
    {
        string client = Source("Services", "ModelDownloadClient.cs");
        int start = client.IndexOf("Task<CandidatePreparedEvaluationRead> ReadPreparedCandidateEvaluationAsync(", StringComparison.Ordinal);
        int end = client.IndexOf("public Task<CandidateUtilityPolicyStatus>", start, StringComparison.Ordinal);
        string read = client[start..end];
        Assert.DoesNotContain("EnsureRunningAsync", read);
        int pre = read.IndexOf("TryReadReviewedCoreIdentity() != reviewedCore", StringComparison.Ordinal);
        int send = read.IndexOf("reviewedCore, \"/api/v1/models/candidate-utility/prepared-evaluation\"", StringComparison.Ordinal);
        int after = read.IndexOf("TryReadReviewedCoreIdentity() == reviewedCore", StringComparison.Ordinal);
        Assert.True(pre >= 0 && send > pre && after > send);
        Assert.Contains("maximumResponseBytes: 8192, timeout: TimeSpan.FromSeconds(30)", read);
    }

    [Fact]
    public void Saved_evidence_card_requires_its_inventory_peer_at_publication()
    {
        string view = Source("Views", "ModelHubView.PreparedEvidence.cs");
        Assert.Contains("TryGetShortlistInventoryPeer() is not { } core", view);
        Assert.Contains("ReadPreparedCandidateEvaluationAsync(selection, review.Core, ct)", view);
        int changed = view.IndexOf("TryReadReviewedCoreIdentity() != review.Core", StringComparison.Ordinal);
        int display = view.IndexOf("CandidatePreparedEvaluationPresentation.Match", StringComparison.Ordinal);
        Assert.True(changed >= 0 && changed < display);
        Assert.Contains("status.Text = refreshCore;", view[changed..display]);
    }

    [Fact]
    public void Prepared_pair_is_an_explicit_read_only_review_with_exact_selection_and_core_fences()
    {
        string view = Source("Views", "ModelHubView.PreparedEvidencePair.cs");
        Assert.Contains("trigger.Click += async (_, _) => await ReviewPreparedEvidencePairAsync", view);
        Assert.Contains("SelectedIndex = -1", view);
        Assert.Contains("chooserRevision == acceptedChooserRevision", view);
        Assert.Contains("PaRuXServerController.TryReadReviewedCoreIdentity() == core", view);
        Assert.Contains("TimeSpan.FromSeconds(32)", view);
        int consent = view.IndexOf("await dialog.ShowAsync() != ContentDialogResult.Primary", StringComparison.Ordinal);
        int dispatch = view.IndexOf("ReadPreparedCandidateEvaluationAsync(selection, peer, ct)", StringComparison.Ordinal);
        Assert.True(consent >= 0 && dispatch > consent);
        Assert.Contains("ReadAsync(policy, OwnsRead", view[consent..dispatch]);
        Assert.Contains("if (!OwnsRead())", view[dispatch..]);
        foreach (string forbidden in new[] { "DownloadAsync", "UseCandidateInChat", "EnsureStarted", "StartCandidateEvaluation" })
            Assert.DoesNotContain(forbidden, view);
    }

    private static string Source(string folder, string file)
    {
        for (DirectoryInfo? directory = new(AppContext.BaseDirectory); directory != null; directory = directory.Parent)
        {
            string path = Path.Combine(directory.FullName, "src", "PaRuX.App", folder, file);
            if (File.Exists(Path.Combine(directory.FullName, "PaRuX.sln")) && File.Exists(path))
                return File.ReadAllText(path);
        }
        throw new DirectoryNotFoundException("PaRuX checkout not found.");
    }
}
