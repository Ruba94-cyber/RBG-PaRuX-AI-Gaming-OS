using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ModelDownloadResumeCatalogTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "parux-model-resume-catalog-" + Guid.NewGuid().ToString("N"));

    public ModelDownloadResumeCatalogTests() => Directory.CreateDirectory(_directory);

    public void Dispose()
    {
        try { Directory.Delete(_directory, true); } catch { }
    }

    [Fact]
    public void Preserved_partial_reappears_after_catalog_reopen_and_resolves_to_stable_source_request()
    {
        const string fileName = "model-Q4_K_M.gguf";
        var request = new ModelDownloadRequest
        {
            RepoId = "owner/model",
            FileName = fileName,
            DownloadUrl = "https://huggingface.co/owner/model/resolve/main/model-Q4_K_M.gguf",
            SizeBytes = 10_000
        };

        var firstProcess = new ModelDownloadResumeCatalog(_directory);
        firstProcess.Remember(request);
        File.WriteAllBytes(Path.Combine(_directory, fileName + ".partial"), new byte[4096]);

        // New instance models the desktop/Core process coming back with no in-memory server jobs.
        var afterRestart = new ModelDownloadResumeCatalog(_directory);
        ModelDownloadStatus resumable = Assert.Single(afterRestart.ListResumable(Array.Empty<ModelDownloadStatus>()));
        Assert.StartsWith(ModelDownloadResumeCatalog.SyntheticIdPrefix, resumable.Id, StringComparison.Ordinal);
        Assert.Equal("cancelled", resumable.Status);
        Assert.Equal(fileName, resumable.FileName);
        Assert.Equal(4096, resumable.BytesDownloaded);
        Assert.Equal(10_000, resumable.TotalBytes);
        Assert.Contains("previous PaRuX Core session", resumable.Error, StringComparison.OrdinalIgnoreCase);

        Assert.True(afterRestart.TryResolve(resumable.Id, out ModelDownloadRequest restored));
        Assert.Equal(request.RepoId, restored.RepoId);
        Assert.Equal(request.FileName, restored.FileName);
        Assert.Equal(request.DownloadUrl, restored.DownloadUrl);
        Assert.Equal(request.SizeBytes, restored.SizeBytes);
        Assert.Null(restored.Revision); // Legacy catalog rows remain explicitly revision-unknown.
        Assert.Null(restored.ResumeFromDownloadId);
    }

    [Fact]
    public void Immutable_revision_survives_catalog_reopen_and_legacy_json_without_revision_stays_resumable()
    {
        const string fileName = "pinned-model.gguf";
        string revision = new string('a', 40);
        var pinned = new ModelDownloadRequest
        {
            RepoId = "owner/model",
            Revision = revision,
            FileName = fileName,
            DownloadUrl = $"https://huggingface.co/owner/model/resolve/{revision}/{fileName}",
            SizeBytes = 2048,
            LicenseEvidence = new ModelDownloadLicenseEvidence
            {
                MetadataStatus = ModelLicenseMetadataStatus.Declared,
                PublisherDeclaredLicense = "custom-research-only",
                MetadataObservedUtc = DateTime.UtcNow.AddMinutes(-1),
                ReviewRequired = true,
                ReviewAcknowledged = true,
                ReviewAcknowledgedUtc = DateTime.UtcNow
            }
        };
        var firstProcess = new ModelDownloadResumeCatalog(_directory);
        firstProcess.Remember(pinned);
        File.WriteAllBytes(Path.Combine(_directory, fileName + ".partial"), new byte[512]);

        var afterRestart = new ModelDownloadResumeCatalog(_directory);
        ModelDownloadStatus status = Assert.Single(afterRestart.ListResumable(Array.Empty<ModelDownloadStatus>()));
        Assert.Equal(revision, status.Revision);
        Assert.True(afterRestart.TryResolve(status.Id, out ModelDownloadRequest restored));
        Assert.Equal(revision, restored.Revision);
        Assert.Equal(pinned.DownloadUrl, restored.DownloadUrl);
        Assert.NotNull(restored.LicenseEvidence);
        Assert.Equal("custom-research-only", restored.LicenseEvidence!.PublisherDeclaredLicense);
        Assert.True(restored.LicenseEvidence.ReviewRequired);
        Assert.True(restored.LicenseEvidence.ReviewAcknowledged);
        Assert.Equal(pinned.LicenseEvidence.ReviewAcknowledgedUtc, restored.LicenseEvidence.ReviewAcknowledgedUtc);

        Directory.Delete(_directory, recursive: true);
        Directory.CreateDirectory(_directory);
        string legacyId = Guid.NewGuid().ToString("N");
        File.WriteAllText(Path.Combine(_directory, ".download-resume.json"),
            "[{\"id\":\"" + legacyId + "\",\"repoId\":\"owner/legacy\",\"fileName\":\"legacy.gguf\","
            + "\"downloadUrl\":\"https://huggingface.co/owner/legacy/resolve/main/legacy.gguf\",\"sizeBytes\":100}]");
        File.WriteAllBytes(Path.Combine(_directory, "legacy.gguf.partial"), new byte[25]);

        var legacyCatalog = new ModelDownloadResumeCatalog(_directory);
        ModelDownloadStatus legacyStatus = Assert.Single(legacyCatalog.ListResumable(Array.Empty<ModelDownloadStatus>()));
        Assert.Null(legacyStatus.Revision);
        Assert.True(legacyCatalog.TryResolve(legacyStatus.Id, out ModelDownloadRequest legacyRequest));
        Assert.Null(legacyRequest.Revision);
        Assert.Null(legacyRequest.LicenseEvidence);
        Assert.Contains("/resolve/main/", legacyRequest.DownloadUrl, StringComparison.Ordinal);
    }

    [Fact]
    public void Reviewed_digest_survives_desktop_catalog_restart_without_destructive_consent()
    {
        const string fileName = "confirmed.gguf";
        string digest = new('a', 64);
        var request = new ModelDownloadRequest
        {
            RepoId = "owner/model", Revision = new string('b', 40), FileName = fileName,
            DownloadUrl = "https://huggingface.co/owner/model/resolve/" + new string('b', 40) + "/" + fileName,
            SizeBytes = 100, ExpectedSha256 = digest.ToUpperInvariant(), DiscardPartial = true, ReplaceExisting = true
        };
        new ModelDownloadResumeCatalog(_directory).Remember(request);
        File.WriteAllBytes(Path.Combine(_directory, fileName + ".partial"), new byte[25]);
        var catalog = new ModelDownloadResumeCatalog(_directory);
        var status = Assert.Single(catalog.ListResumable(Array.Empty<ModelDownloadStatus>()));
        Assert.Equal("pending", status.VerificationStatus);
        Assert.Equal(digest, status.Sha256);
        Assert.True(catalog.TryResolve(status.Id, out var restored));
        Assert.Equal(digest, restored.ExpectedSha256);
        Assert.Equal(request.Revision, restored.Revision);
        Assert.False(restored.DiscardPartial);
        Assert.False(restored.ReplaceExisting);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not-a-hash")]
    public void Invalid_non_null_persisted_pin_never_becomes_a_legacy_unpinned_resume(string invalidDigest)
    {
        const string id = "exact-row";
        const string fileName = "invalid-pin.gguf";
        string journal = Path.Combine(_directory, ".download-resume.json");
        File.WriteAllText(journal, System.Text.Json.JsonSerializer.Serialize(new[]
        {
            new { id, repoId = "owner/model", fileName, expectedSha256 = invalidDigest,
                downloadUrl = "https://huggingface.co/owner/model/resolve/main/" + fileName, sizeBytes = 100 }
        }));
        string partial = Path.Combine(_directory, fileName + ".partial");
        File.WriteAllBytes(partial, new byte[25]);
        var catalog = new ModelDownloadResumeCatalog(_directory);
        Assert.Empty(catalog.ListResumable(Array.Empty<ModelDownloadStatus>()));
        Assert.False(catalog.TryResolve(ModelDownloadResumeCatalog.SyntheticIdPrefix + id, out _));
        Assert.True(File.Exists(journal));
        Assert.Equal(new byte[25], File.ReadAllBytes(partial));
    }

    [Theory]
    [InlineData("missing-pin")]
    [InlineData("different-pin")]
    [InlineData("malformed-pin")]
    [InlineData("malformed-with-discard")]
    [InlineData("unknown-length")]
    [InlineData("different-length")]
    [InlineData("different-revision")]
    [InlineData("different-repository")]
    public void Competing_same_name_offer_cannot_relabel_the_existing_reviewed_partial(string change)
    {
        ModelDownloadRequest original = PinnedOffer();
        ModelDownloadRequest incoming = PinnedOffer();
        switch (change)
        {
            case "missing-pin": incoming.ExpectedSha256 = null; break;
            case "different-pin": incoming.ExpectedSha256 = new string('c', 64); break;
            case "malformed-pin": incoming.ExpectedSha256 = "truncated"; break;
            case "malformed-with-discard": incoming.ExpectedSha256 = "truncated"; incoming.DiscardPartial = true; break;
            case "unknown-length": incoming.SizeBytes = 0; break;
            case "different-length": incoming.SizeBytes = 80; break;
            case "different-revision":
                string revision = new('d', 40);
                incoming.DownloadUrl = incoming.DownloadUrl.Replace(incoming.Revision!, revision, StringComparison.Ordinal);
                incoming.Revision = revision;
                break;
            case "different-repository":
                incoming.RepoId = "other/model";
                incoming.DownloadUrl = incoming.DownloadUrl.Replace("/owner/model/", "/other/model/", StringComparison.Ordinal);
                break;
        }

        var catalog = new ModelDownloadResumeCatalog(_directory);
        catalog.Remember(original);
        string partial = Path.Combine(_directory, original.FileName + ".partial");
        File.WriteAllBytes(partial, new byte[25]);
        var old = Assert.Single(catalog.ListResumable(Array.Empty<ModelDownloadStatus>()));
        catalog.Remember(incoming);

        var reopened = new ModelDownloadResumeCatalog(_directory);
        var status = Assert.Single(reopened.ListResumable(Array.Empty<ModelDownloadStatus>()));
        Assert.Equal(old.Id, status.Id);
        Assert.True(reopened.TryResolve(old.Id, out var restored));
        Assert.Equal(original.ExpectedSha256, restored.ExpectedSha256);
        Assert.Equal(original.Revision, restored.Revision);
        Assert.Equal(original.RepoId, restored.RepoId);
        Assert.Equal(original.DownloadUrl, restored.DownloadUrl);
        Assert.Equal(original.SizeBytes, restored.SizeBytes);
        Assert.Equal(new byte[25], File.ReadAllBytes(partial));
    }

    [Theory]
    [InlineData("same")]
    [InlineData("different-repository")]
    [InlineData("different-url")]
    [InlineData("different-revision")]
    [InlineData("new-checksum")]
    [InlineData("different-size")]
    [InlineData("explicit-discard")]
    [InlineData("no-partial")]
    public void A_saved_legacy_resume_id_cannot_be_rebound_to_another_source(string change)
    {
        ModelDownloadRequest old = PinnedOffer();
        old.ExpectedSha256 = null;
        var catalog = new ModelDownloadResumeCatalog(_directory);
        catalog.Remember(old);
        string partial = Path.Combine(_directory, old.FileName + ".partial");
        byte[] preserved = [1, 2, 3, 4];
        File.WriteAllBytes(partial, preserved);
        string oldId = Assert.Single(catalog.ListResumable([])).Id;

        ModelDownloadRequest next = PinnedOffer();
        if (change is not ("new-checksum" or "explicit-discard" or "no-partial")) next.ExpectedSha256 = null;
        switch (change)
        {
            case "different-repository":
                next.RepoId = "other/collection";
                next.DownloadUrl = next.DownloadUrl.Replace("/owner/model/", "/other/collection/", StringComparison.Ordinal);
                break;
            case "different-url": next.DownloadUrl += "?download=true"; break;
            case "different-revision":
                var revision = new string('d', 40);
                next.DownloadUrl = next.DownloadUrl.Replace(next.Revision!, revision, StringComparison.Ordinal);
                next.Revision = revision;
                break;
            case "different-size": next.SizeBytes++; break;
            case "explicit-discard": next.DiscardPartial = true; break;
            case "no-partial": File.Delete(partial); break;
        }

        catalog.Remember(next);
        var reopened = new ModelDownloadResumeCatalog(_directory);
        if (change == "no-partial")
        {
            // The replacement may accumulate its own bytes before any new
            // inventory scan; the old button still cannot resolve in that case.
            File.WriteAllBytes(partial, [5, 6]);
        }
        var visible = Assert.Single(reopened.ListResumable([]));
        if (change is "explicit-discard" or "no-partial")
        {
            Assert.NotEqual(oldId, visible.Id);
            Assert.False(reopened.TryResolve(oldId, out _));
            Assert.True(reopened.TryResolve(visible.Id, out var replacement));
            Assert.Equal(next.ExpectedSha256, replacement.ExpectedSha256);
            Assert.False(replacement.DiscardPartial);
        }
        else
        {
            Assert.Equal(oldId, visible.Id);
            Assert.True(reopened.TryResolve(oldId, out var retained));
            Assert.Equal(old.RepoId, retained.RepoId);
            Assert.Equal(old.DownloadUrl, retained.DownloadUrl);
            Assert.Equal(old.Revision, retained.Revision);
            Assert.Equal(old.SizeBytes, retained.SizeBytes);
            Assert.Null(retained.ExpectedSha256);
        }
        Assert.Equal(change == "no-partial" ? new byte[] {5, 6} : preserved, File.ReadAllBytes(partial));
    }

    [Fact]
    public void Exact_compatible_retry_keeps_old_id_but_explicit_discard_can_replace_metadata_with_a_fresh_id()
    {
        var catalog = new ModelDownloadResumeCatalog(_directory);
        ModelDownloadRequest original = PinnedOffer();
        catalog.Remember(original);
        string partial = Path.Combine(_directory, original.FileName + ".partial");
        File.WriteAllBytes(partial, new byte[25]);
        string old = Assert.Single(catalog.ListResumable(Array.Empty<ModelDownloadStatus>())).Id;

        ModelDownloadRequest compatible = PinnedOffer();
        compatible.ExpectedSha256 = compatible.ExpectedSha256!.ToUpperInvariant();
        catalog.Remember(compatible);
        Assert.True(catalog.TryResolve(old, out var restored));
        Assert.Equal(original.ExpectedSha256, restored.ExpectedSha256);

        ModelDownloadRequest replacement = PinnedOffer();
        replacement.ExpectedSha256 = new string('c', 64);
        replacement.DiscardPartial = true;
        catalog.Remember(replacement);
        Assert.False(catalog.TryResolve(old, out _));
        var latest = Assert.Single(catalog.ListResumable(Array.Empty<ModelDownloadStatus>()));
        Assert.NotEqual(old, latest.Id);
        Assert.True(catalog.TryResolve(latest.Id, out var replaced));
        Assert.Equal(replacement.ExpectedSha256, replaced.ExpectedSha256);
        Assert.False(replaced.DiscardPartial);
        Assert.False(replaced.ReplaceExisting);
        Assert.Equal(new byte[25], File.ReadAllBytes(partial)); // Journal does not perform the discard.
    }

    [Theory]
    [InlineData(true, 100, true)]
    [InlineData(true, 101, false)]
    [InlineData(false, 101, true)]
    public void Only_exact_pinned_oversize_is_hidden_and_refused_without_losing_metadata(bool pinned, int length, bool ready)
    {
        var catalog = new ModelDownloadResumeCatalog(_directory);
        ModelDownloadRequest request = PinnedOffer();
        if (!pinned) request.ExpectedSha256 = null;
        catalog.Remember(request);
        string partial = Path.Combine(_directory, request.FileName + ".partial");
        File.WriteAllBytes(partial, new byte[25]);
        string known = Assert.Single(catalog.ListResumable(Array.Empty<ModelDownloadStatus>())).Id;

        File.WriteAllBytes(partial, new byte[length]);
        Assert.Equal(ready, catalog.TryResolve(known, out _));
        var visible = catalog.ListResumable(Array.Empty<ModelDownloadStatus>());
        Assert.Equal(ready ? 1 : 0, visible.Count);
        Assert.Equal(length, new FileInfo(partial).Length);
        if (!ready)
        {
            File.WriteAllBytes(partial, new byte[25]);
            Assert.True(catalog.TryResolve(known, out _)); // Not removed just because it was ineligible.
        }
    }

    private static ModelDownloadRequest PinnedOffer()
    {
        string revision = new('b', 40);
        return new ModelDownloadRequest
        {
            RepoId = "owner/model", Revision = revision, FileName = "current.gguf",
            DownloadUrl = "https://huggingface.co/owner/model/resolve/" + revision + "/current.gguf",
            ExpectedSha256 = new string('a', 64), SizeBytes = 100
        };
    }

    [Fact]
    public void Live_server_job_suppresses_duplicate_synthetic_row_for_the_same_destination()
    {
        const string fileName = "same.gguf";
        var catalog = new ModelDownloadResumeCatalog(_directory);
        catalog.Remember(new ModelDownloadRequest
        {
            RepoId = "owner/same",
            FileName = fileName,
            DownloadUrl = "https://huggingface.co/owner/same/resolve/main/same.gguf",
            SizeBytes = 100
        });
        File.WriteAllBytes(Path.Combine(_directory, fileName + ".partial"), new byte[25]);

        var live = new[]
        {
            new ModelDownloadStatus
            {
                Id = "server-job",
                FileName = fileName,
                Status = "downloading",
                BytesDownloaded = 25,
                TotalBytes = 100,
                CreatedUtc = DateTime.UtcNow,
                UpdatedUtc = DateTime.UtcNow
            }
        };

        Assert.Empty(catalog.ListResumable(live));
    }

    [Fact]
    public void Completed_or_deleted_partial_is_pruned_and_cannot_be_resolved_later()
    {
        const string fileName = "done.gguf";
        var catalog = new ModelDownloadResumeCatalog(_directory);
        catalog.Remember(new ModelDownloadRequest
        {
            RepoId = "owner/done",
            FileName = fileName,
            DownloadUrl = "https://huggingface.co/owner/done/resolve/main/done.gguf",
            SizeBytes = 100
        });
        string partial = Path.Combine(_directory, fileName + ".partial");
        File.WriteAllBytes(partial, new byte[50]);

        ModelDownloadStatus synthetic = Assert.Single(catalog.ListResumable(Array.Empty<ModelDownloadStatus>()));
        File.Delete(partial);
        File.WriteAllBytes(Path.Combine(_directory, fileName), new byte[100]);

        Assert.Empty(catalog.ListResumable(Array.Empty<ModelDownloadStatus>()));
        Assert.False(catalog.TryResolve(synthetic.Id, out _));
    }

    [Theory]
    [InlineData("../escape.gguf")]
    [InlineData("subdir/model.gguf")]
    [InlineData("not-a-model.bin")]
    public void Unsafe_or_non_gguf_sources_are_not_journaled(string fileName)
    {
        var catalog = new ModelDownloadResumeCatalog(_directory);
        catalog.Remember(new ModelDownloadRequest
        {
            RepoId = "owner/model",
            FileName = fileName,
            DownloadUrl = "https://huggingface.co/owner/model/resolve/main/model.gguf",
            SizeBytes = 100
        });

        Assert.False(File.Exists(Path.Combine(_directory, ".download-resume.json")));
    }
}
