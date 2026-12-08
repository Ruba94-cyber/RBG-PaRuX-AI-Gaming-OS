using PaRuX.Contracts;
using PaRuX.Server;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

/// <summary>Findings of the independent review of the guided media setup, pinned as tests.</summary>
public sealed class MediaSetupHardeningTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "parux-hardening-" + Guid.NewGuid().ToString("N"));

    public MediaSetupHardeningTests() => Directory.CreateDirectory(_dir);

    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    // ---- companions: "nothing missing" must be a fact, not an absent size ----

    private static MediaCompanionPlan CompanionPlan(string support, params long?[] missingSizes)
    {
        var plan = new MediaCompanionPlan { Support = support };
        foreach (long? size in missingSizes)
            plan.Missing.Add(new MediaCompanionItem { FileName = "x.safetensors", PinnedSizeBytes = size });
        return plan;
    }

    [Fact]
    public void An_unsupported_or_unidentified_family_is_unknown_not_zero_missing_bytes()
    {
        Assert.Null(MediaSetupFacts.CompanionBytes(CompanionPlan("unidentified")));
        Assert.Null(MediaSetupFacts.CompanionBytes(CompanionPlan("resolver_only")));
    }

    [Fact]
    public void A_supported_family_with_nothing_missing_is_zero_and_a_missing_file_without_a_size_is_still_pending()
    {
        Assert.Equal(0, MediaSetupFacts.CompanionBytes(CompanionPlan("supported")));
        Assert.Equal(1, MediaSetupFacts.CompanionBytes(CompanionPlan("supported", (long?)null)));
        Assert.Equal(300, MediaSetupFacts.CompanionBytes(CompanionPlan("supported", 100L, 200L)));
    }

    // ---- checkpoint placement: never leave a truncated file where a finished one is expected ----

    private string File_(string name, int length)
    {
        string path = Path.Combine(_dir, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, new byte[length]);
        return path;
    }

    private static string Digest(int length) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(new byte[length]));

    [Fact]
    public async Task Placement_copies_a_verified_download_without_removing_a_source_of_unknown_ownership()
    {
        string source = File_("models/a.safetensors", 100);
        string destination = Path.Combine(_dir, "diffusion_models", "a.safetensors");

        await MediaCheckpointPlacement.CopyVerifiedIntoPlaceAsync(source, destination, 100, Digest(100), CancellationToken.None);

        Assert.Equal(File.ReadAllBytes(source), File.ReadAllBytes(destination));
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(destination)!));
    }

    [Fact]
    public async Task Placement_refuses_a_wrong_sized_download_and_preserves_its_source()
    {
        string source = File_("models/b.safetensors", 50);
        string destination = Path.Combine(_dir, "diffusion_models", "b.safetensors");

        await Assert.ThrowsAsync<IOException>(() => MediaCheckpointPlacement.CopyVerifiedIntoPlaceAsync(source, destination, 100, Digest(100), CancellationToken.None));

        Assert.False(File.Exists(destination));
        Assert.True(File.Exists(source));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(destination)!));
    }

    [Fact]
    public async Task Placement_checks_digests_even_when_local_files_are_the_expected_size()
    {
        string source = File_("models/c.safetensors", 100);
        string destination = File_("diffusion_models/c.safetensors", 100);
        byte[] otherBytes = Enumerable.Repeat((byte)1, 100).ToArray();
        File.WriteAllBytes(destination, otherBytes);

        await Assert.ThrowsAsync<IOException>(() => MediaCheckpointPlacement.CopyVerifiedIntoPlaceAsync(source, destination, 100, Digest(100), CancellationToken.None));
        Assert.Equal(otherBytes, File.ReadAllBytes(destination));
        Assert.True(File.Exists(source));

        File.Delete(destination);
        File.WriteAllBytes(source, otherBytes);
        await Assert.ThrowsAsync<IOException>(() => MediaCheckpointPlacement.CopyVerifiedIntoPlaceAsync(source, destination, 100, Digest(100), CancellationToken.None));
        Assert.Equal(otherBytes, File.ReadAllBytes(source));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(destination)!));
    }

    [Fact]
    public async Task Matching_existing_destination_can_be_reused_but_cancellation_is_not_success()
    {
        string destination = File_("diffusion_models/d.safetensors", 100);
        string missingSource = Path.Combine(_dir, "missing.safetensors");
        await MediaCheckpointPlacement.CopyVerifiedIntoPlaceAsync(missingSource, destination, 100, Digest(100), CancellationToken.None);
        Assert.Equal(new byte[100], File.ReadAllBytes(destination));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => MediaCheckpointPlacement.CopyVerifiedIntoPlaceAsync(
            missingSource, destination, 100, Digest(100), new CancellationToken(canceled: true)));
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(destination)!));
    }

    // ---- planner: only checkpoints with a pinned digest are offered ----

    [Fact]
    public void The_proposed_checkpoint_carries_a_pinned_sha256()
    {
        MediaSetupPlan plan = MediaSetupPlanner.Plan(MediaCatalogue.Shipped, new MediaHardware(16L << 30, 64L << 30),
            new MediaSetupFacts(true, true, new HashSet<string>()), _ => null);

        MediaSetupStep checkpoint = plan.Steps.Single(s => s.Id == "image-checkpoint");
        Assert.Matches("^[0-9a-f]{64}$", checkpoint.Sha256 ?? string.Empty);
    }

    // ---- the fresh-model queue must expire so one stuck entry cannot shorten the idle gate forever ----

    [Fact]
    public void A_queued_model_older_than_a_day_is_dropped()
    {
        using IDisposable state = LocalAiPaths.UseStateDirForTests(Path.Combine(_dir, "state"));
        string model = File_("m.gguf", 4);
        DateTime now = new(2026, 10, 27, 12, 0, 0, DateTimeKind.Utc);
        var queue = new PostDownloadOptimizationQueue(() => now);
        queue.Enqueue(model);

        Assert.Equal(new[] { model }, new PostDownloadOptimizationQueue(() => now.AddHours(23)).Pending());
        Assert.Empty(new PostDownloadOptimizationQueue(() => now.AddHours(25)).Pending());
    }

    // ---- the Create card while another media setup runs ----

    [Fact]
    public void While_another_setup_runs_the_card_waits_instead_of_offering_a_button_that_would_cancel_it()
    {
        var status = new MediaSetupStatus { State = "waiting", Message = "Another media setup (image) is running; wait for it to finish." };

        MediaSetupCardModel card = MediaSetupPresenter.Present(status, "video generation");

        Assert.True(card.Visible);
        Assert.False(card.ButtonEnabled);
        Assert.Contains("Another media setup (image)", card.Detail);
    }
}

public sealed class MediaSetupAssistantRevisionRegressionTests
{
    [Fact]
    public void The_assistant_download_passes_the_pinned_revision_the_download_service_requires()
    {
        System.IO.DirectoryInfo? d = new(System.AppContext.BaseDirectory);
        while (d is not null && !System.IO.File.Exists(System.IO.Path.Combine(d.FullName, "PaRuX.sln"))) d = d.Parent;
        string source = System.IO.File.ReadAllText(System.IO.Path.Combine(d!.FullName, "src", "PaRuX.Server", "MediaSetupService.cs"));
        int plan = source.IndexOf("PlanModelDownloadAsync(step.RepoId!", System.StringComparison.Ordinal);
        int start = source.IndexOf("expectedRevision: plan.Revision", System.StringComparison.Ordinal);
        Assert.True(plan >= 0 && start > plan, "Media setup must read the plan and pass its revision to StartModelDownloadPlanAsync.");
    }
}
