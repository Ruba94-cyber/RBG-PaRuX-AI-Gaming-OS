using System.Net;
using System.Security.Cryptography;
using System.Text;
using PaRuX.Contracts;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class HuggingFaceManagedModelUpdateSourceTests : IDisposable
{
    private const string RevisionA = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string RevisionB = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    private const string RevisionC = "cccccccccccccccccccccccccccccccccccccccc";
    private const string RevisionD = "dddddddddddddddddddddddddddddddddddddddd";
    private const string RevisionE = "eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee";
    private const string RevisionF = "ffffffffffffffffffffffffffffffffffffffff";
    private const string Revision1 = "1111111111111111111111111111111111111111";
    private const string Revision2 = "2222222222222222222222222222222222222222";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "parux-model-update-" + Guid.NewGuid().ToString("N"));

    private readonly InternetSettingsService _internet;

    public HuggingFaceManagedModelUpdateSourceTests()
    {
        Directory.CreateDirectory(_root);
        _internet = new InternetSettingsService(_root);
        _internet.SetEnabled(true);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); } catch { }
    }

    [Theory]
    [InlineData(""" "private":true,"gated":false, """, false)]
    [InlineData(""" "private":false,"gated":"auto", """, false)]
    [InlineData(""" "gated":"manual", """, false)]
    [InlineData(""" "gated":true, """, false)]
    [InlineData(""" "gated":{}, """, false)]
    [InlineData(""" "private":false,"gated":false, """, true)]
    public async Task Managed_update_refuses_explicit_publisher_access_restrictions(string metadata, bool allowed)
    {
        using var policy = ModelNetworkPolicy.OverrideForTests(false);
        var model = WriteModel("model.gguf", Encoding.UTF8.GetBytes("installed fixture"));
        string revisionPath = Path.Combine(_root, "revisions.json");
        var revisions = new ManagedModelRevisionStore(revisionPath);
        using var http = Client(Json(Revision2, "model.gguf", new string('b', 64)).Insert(1, metadata));
        var source = new HuggingFaceManagedModelUpdateSource(model, revisions, http, _internet);
        if (allowed)
        {
            var offer = await source.CheckAsync(CancellationToken.None);
            Assert.True(offer.UpdateAvailable);
            Assert.True(File.Exists(revisionPath));
        }
        else
        {
            var error = await Assert.ThrowsAsync<InvalidDataException>(() => source.CheckAsync(CancellationToken.None));
            Assert.Contains("restricted or its access is unverified", error.Message);
            Assert.False(File.Exists(revisionPath));
        }
    }

    [Theory]
    [InlineData("reviewed/model.gguf", "owner/repo", false, true)]
    [InlineData("replacement/model.gguf", "owner/repo", false, false)]
    [InlineData("reviewed/model.gguf", "owner/repo", true, false)]
    [InlineData("reviewed/model.gguf", "other/repo", false, false)]
    public async Task Update_inventory_keeps_recorded_publisher_identity_when_public_projection_has_no_pin(
        string upstreamPath, string pinRepo, bool replaceLocalBytes, bool expectedOffer)
    {
        byte[] installed = Encoding.UTF8.GetBytes("installed fixture");
        ManagedModelInfo model = WriteModel("model.gguf", installed);
        string digest = Sha(installed);
        ModelDownloadProvenanceManifestStore.Upsert(_root, model.FileName, new()
        {
            RepoId = pinRepo, Revision = RevisionA, RepoFilePath = "reviewed/model.gguf",
            ModelCardUrl = $"https://huggingface.co/{pinRepo}/tree/{RevisionA}",
            PinnedSourceUrl = HuggingFaceManagedModelUpdateSource.BuildResolveUrl(pinRepo, RevisionA, "reviewed/model.gguf"),
            ExpectedSha256 = digest, ComputedSha256 = digest, IntegrityStatus = "verified",
            SizeBytes = installed.Length, FileLastWriteUtc = DateTime.UtcNow.AddDays(-1), CompletedUtc = DateTime.UtcNow
        });
        if (replaceLocalBytes)
            File.WriteAllBytes(model.FilePath, Enumerable.Repeat((byte)1, installed.Length).ToArray());
        var revisions = new ManagedModelRevisionStore(Path.Combine(_root, "revisions.json"));
        using var http = Client(Json(RevisionB, upstreamPath, new string('c', 64)));
        IManagedAiUpdateSource source = Assert.Single(HuggingFaceManagedModelUpdateSources.BuildFromInventory(
            [model], _root, _internet, _internet.SwitchOffToken, revisions, http));
        if (replaceLocalBytes)
        {
            var ex = await Assert.ThrowsAsync<InvalidDataException>(() => source.CheckAsync(CancellationToken.None));
            Assert.Contains("saved publisher digest", ex.Message);
        }
        else
        {
            var result = await source.CheckAsync(CancellationToken.None);
            Assert.Equal(expectedOffer, result.UpdateAvailable);
            if (expectedOffer) Assert.EndsWith("/reviewed/model.gguf", result.SourceUri, StringComparison.Ordinal);
        }
        Assert.Equal(expectedOffer, revisions.Find(model.FileName, model.RepoId!) is not null);
        Assert.Null(model.Provenance);
    }

    [Fact]
    public async Task An_absent_sidecar_preserves_legacy_inventory_review()
    {
        ManagedModelInfo model = WriteModel("model.gguf", Encoding.UTF8.GetBytes("installed fixture"));
        using var http = Client(Json(RevisionB, model.FileName, new string('c', 64)));
        IManagedAiUpdateSource source = Assert.Single(HuggingFaceManagedModelUpdateSources.BuildFromInventory(
            [model], _root, _internet, _internet.SwitchOffToken, new ManagedModelRevisionStore(Path.Combine(_root, "rev.json")), http));
        Assert.True((await source.CheckAsync(CancellationToken.None)).UpdateAvailable);
    }

    [Fact]
    public async Task Unreadable_ownership_does_not_turn_into_legacy_basename_matching()
    {
        ManagedModelInfo model = WriteModel("model.gguf", Encoding.UTF8.GetBytes("installed fixture"));
        File.WriteAllText(Path.Combine(_root, ".model-provenance.json"), "{");
        using var http = Client("this response must not be used");
        IManagedAiUpdateSource source = Assert.Single(HuggingFaceManagedModelUpdateSources.BuildFromInventory(
            [model], _root, _internet, _internet.SwitchOffToken, new ManagedModelRevisionStore(Path.Combine(_root, "rev.json")), http));
        var result = await source.CheckAsync(CancellationToken.None);
        Assert.False(result.UpdateAvailable);
        Assert.Contains("unreadable", result.Message);
    }

    [Theory]
    [InlineData("partial", false)]
    [InlineData("range", false)]
    [InlineData("changed endpoint", false)]
    [InlineData("wrong length", false)]
    [InlineData("declared oversized", false)]
    [InlineData("unknown oversized", false)]
    [InlineData("whole", true)]
    public async Task Managed_update_admits_only_whole_bounded_publisher_metadata(string scenario, bool offered)
    {
        byte[] installed = Encoding.UTF8.GetBytes("installed fixture");
        ManagedModelInfo model = WriteModel("model.gguf", installed);
        string json = Json(RevisionB, model.FileName, new string('c', 64));
        var revisions = new ManagedModelRevisionStore(Path.Combine(_root, "revisions.json"));
        using var http = new HttpClient(new SnapshotHandler(scenario, json));
        var source = new HuggingFaceManagedModelUpdateSource(model, revisions, http, _internet);

        if (offered)
            Assert.True((await source.CheckAsync(default)).UpdateAvailable);
        else
            await Assert.ThrowsAsync<InvalidDataException>(() => source.CheckAsync(default));
        Assert.Equal(offered, revisions.Find(model.FileName, model.RepoId!) is not null);
    }

    private sealed class SnapshotHandler(string scenario, string json) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            HttpContent content = scenario == "unknown oversized"
                ? new StreamContent(new NonSeekableSnapshot(Encoding.UTF8.GetBytes(json.PadRight(6 * 1024 * 1024 + 8))))
                : new StringContent(json, Encoding.UTF8, "application/json");
            if (scenario == "range") content.Headers.ContentRange = new(0, json.Length - 1, json.Length + 1);
            if (scenario == "wrong length") content.Headers.ContentLength = json.Length + 1;
            if (scenario == "declared oversized") content.Headers.ContentLength = 6 * 1024 * 1024 + 1;
            return Task.FromResult(new HttpResponseMessage(
                scenario == "partial" ? HttpStatusCode.PartialContent : HttpStatusCode.OK)
            {
                RequestMessage = scenario == "changed endpoint"
                    ? new HttpRequestMessage(HttpMethod.Get, new Uri(request.RequestUri!, "/api/models/other/repo"))
                    : request,
                Content = content
            });
        }
    }

    private sealed class NonSeekableSnapshot(byte[] data) : MemoryStream(data)
    {
        public override bool CanSeek => false;
    }

    [Fact]
    public async Task Matching_lfs_sha_is_current_even_when_repo_revision_is_new()
    {
        byte[] bytes = Encoding.UTF8.GetBytes("same model bytes");
        ManagedModelInfo model = WriteModel("model-Q4_K_M.gguf", bytes);
        string sha = Sha(bytes);
        var http = Client(Json(RevisionC, model.FileName, sha, bytes.Length));
        var revisions = new ManagedModelRevisionStore(Path.Combine(_root, "revisions.json"));
        var source = new HuggingFaceManagedModelUpdateSource(model, revisions, http, _internet);

        ManagedAiUpdateCheckResult result = await source.CheckAsync(CancellationToken.None);

        Assert.False(result.UpdateAvailable);
        ManagedModelRevisionRecord? record = revisions.Find(model.FileName, model.RepoId!);
        Assert.NotNull(record);
        Assert.Equal(RevisionC, record!.RepoRevision);
        Assert.Equal(sha, record.LocalSha256);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Same_size_same_timestamp_replacement_is_rehashed_without_inheriting_old_revision(bool publisherMatchesReplacement)
    {
        byte[] oldBytes = Encoding.UTF8.GetBytes("installed-old");
        byte[] replacement = Encoding.UTF8.GetBytes("installed-new");
        ManagedModelInfo model = WriteModel("model.gguf", oldBytes);
        DateTime stamp = File.GetLastWriteTimeUtc(model.FilePath);
        var revisions = new ManagedModelRevisionStore(Path.Combine(_root, "revisions.json"));
        using var priorHttp = Client(Json(RevisionA, model.FileName, Sha(oldBytes), oldBytes.Length));
        var prior = new HuggingFaceManagedModelUpdateSource(model, revisions, priorHttp, _internet);
        Assert.False((await prior.CheckAsync(CancellationToken.None)).UpdateAvailable);
        File.WriteAllBytes(model.FilePath, replacement);
        File.SetLastWriteTimeUtc(model.FilePath, stamp);
        Assert.Equal(stamp, File.GetLastWriteTimeUtc(model.FilePath));
        Assert.Equal(oldBytes.Length, new FileInfo(model.FilePath).Length);

        byte[] publisher = publisherMatchesReplacement ? replacement : oldBytes;
        using var http = Client(Json(RevisionB, model.FileName, Sha(publisher), publisher.Length));
        var source = new HuggingFaceManagedModelUpdateSource(model, revisions, http, _internet);

        var result = await source.CheckAsync(CancellationToken.None);
        Assert.Equal(!publisherMatchesReplacement, result.UpdateAvailable);
        var checkedBytes = Assert.IsType<ManagedModelRevisionRecord>(revisions.Find(model.FileName, model.RepoId!));
        Assert.Equal(Sha(replacement), checkedBytes.LocalSha256);
        Assert.Equal(publisherMatchesReplacement ? RevisionB : null, checkedBytes.RepoRevision);
        Assert.Equal(publisherMatchesReplacement ? RevisionB : "artifact:" + Sha(replacement)[..12], result.InstalledVersion);
    }

    [Fact]
    public async Task Changed_bytes_under_a_verified_download_pin_do_not_replace_the_saved_revision()
    {
        byte[] pinned = Encoding.UTF8.GetBytes("installed-old");
        byte[] replacement = Encoding.UTF8.GetBytes("installed-new");
        ManagedModelInfo model = WriteModel("model.gguf", pinned);
        model.LastWriteTimeUtc = File.GetLastWriteTimeUtc(model.FilePath);
        model.Provenance = new()
        {
            RepoId = model.RepoId!, RepoFilePath = model.FileName, IntegrityStatus = "verified",
            ExpectedSha256 = Sha(pinned), ComputedSha256 = Sha(pinned)
        };
        string revisionPath = Path.Combine(_root, "revisions.json");
        var revisions = new ManagedModelRevisionStore(revisionPath);
        using var priorHttp = Client(Json(RevisionA, model.FileName, Sha(pinned), pinned.Length));
        var prior = new HuggingFaceManagedModelUpdateSource(model, revisions, priorHttp, _internet);
        Assert.False((await prior.CheckAsync(CancellationToken.None)).UpdateAvailable);
        byte[] before = File.ReadAllBytes(revisionPath);
        File.WriteAllBytes(model.FilePath, replacement);
        File.SetLastWriteTimeUtc(model.FilePath, model.LastWriteTimeUtc);

        using var http = Client(Json(RevisionB, model.FileName, Sha(replacement), replacement.Length));
        var source = new HuggingFaceManagedModelUpdateSource(model, revisions, http, _internet);

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => source.CheckAsync(CancellationToken.None));
        Assert.Contains("saved publisher digest", error.Message);
        Assert.Equal(before, File.ReadAllBytes(revisionPath));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Only_a_same_size_same_digest_receipt_retains_the_previous_revision(bool sameSize)
    {
        byte[] bytes = Encoding.UTF8.GetBytes("installed");
        ManagedModelInfo model = WriteModel("model.gguf", bytes);
        string digest = Sha(bytes);
        var revisions = new ManagedModelRevisionStore(Path.Combine(_root, "revisions.json"));
        revisions.Save(new ManagedModelRevisionRecord
        {
            FileName = model.FileName, RepoId = model.RepoId!, RepoRevision = RevisionA,
            LocalSha256 = digest, SizeBytes = sameSize ? bytes.Length : bytes.Length + 1,
            LastWriteTimeUtc = File.GetLastWriteTimeUtc(model.FilePath)
        });
        using var http = Client(Json(RevisionB, model.FileName, Sha(Encoding.UTF8.GetBytes("updated"))));
        var source = new HuggingFaceManagedModelUpdateSource(model, revisions, http, _internet);

        var result = await source.CheckAsync(CancellationToken.None);
        Assert.True(result.UpdateAvailable);
        Assert.Equal(sameSize ? RevisionA : "artifact:" + digest[..12], result.InstalledVersion);
        Assert.Equal(sameSize ? RevisionA : null, revisions.Find(model.FileName, model.RepoId!)!.RepoRevision);
    }

    [Fact]
    public async Task Different_lfs_sha_creates_real_model_update_notification_evidence()
    {
        byte[] local = Encoding.UTF8.GetBytes("old model bytes");
        byte[] remote = Encoding.UTF8.GetBytes("new model bytes");
        ManagedModelInfo model = WriteModel("model-Q4_K_M.gguf", local);
        string upstreamSha = Sha(remote);
        var source = new HuggingFaceManagedModelUpdateSource(
            model,
            new ManagedModelRevisionStore(Path.Combine(_root, "revisions.json")),
            Client(Json(RevisionB, model.FileName, upstreamSha)), _internet);

        ManagedAiUpdateCheckResult result = await source.CheckAsync(CancellationToken.None);

        Assert.True(result.UpdateAvailable);
        Assert.Equal(RevisionB, result.AvailableVersion);
        Assert.Equal(upstreamSha, result.ExpectedSha256);
        Assert.Contains("/resolve/" + RevisionB + "/", result.SourceUri, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(12, 12, false, true)]
    [InlineData(12, null, false, true)]
    [InlineData(null, 12, false, true)]
    [InlineData(null, null, false, true)]
    [InlineData(12, 13, false, false)]
    [InlineData(0, 12, false, false)]
    [InlineData(12, -1, false, false)]
    [InlineData(12, 12, true, false)]
    [InlineData(9, 9, true, true)]
    public async Task Selected_publisher_sizes_must_be_consistent_before_recording_an_observation(
        int? fileSize, int? lfsSize, bool sameDigest, bool expectedValid)
    {
        byte[] bytes = Encoding.UTF8.GetBytes("installed");
        ManagedModelInfo model = WriteModel("model.gguf", bytes);
        string digest = sameDigest ? Sha(bytes) : Sha(Encoding.UTF8.GetBytes("updated file"));
        string json = System.Text.Json.JsonSerializer.Serialize(new
        {
            sha = RevisionB,
            siblings = new[]
            {
                new { rfilename = model.FileName, size = fileSize, lfs = new { size = lfsSize, sha256 = digest } }
            }
        });
        var revisions = new ManagedModelRevisionStore(Path.Combine(_root, "revisions.json"));
        using var http = Client(json);
        var source = new HuggingFaceManagedModelUpdateSource(model, revisions, http, _internet);

        if (expectedValid)
        {
            Assert.Equal(!sameDigest, (await source.CheckAsync(CancellationToken.None)).UpdateAvailable);
            Assert.NotNull(revisions.Find(model.FileName, model.RepoId!));
        }
        else
        {
            var error = await Assert.ThrowsAsync<InvalidDataException>(() => source.CheckAsync(CancellationToken.None));
            Assert.Contains("size", error.Message);
            Assert.Null(revisions.Find(model.FileName, model.RepoId!));
        }
    }

    [Theory]
    [InlineData("reviewed/./model.gguf", false)]
    [InlineData("reviewed//model.gguf", false)]
    [InlineData("reviewed/../model.gguf", true)]
    [InlineData("reviewed\\model.gguf", true)]
    [InlineData("/reviewed/model.gguf", true)]
    public async Task Noncanonical_publisher_paths_cannot_create_or_replace_a_verification_receipt(
        string path, bool sameDigest)
    {
        byte[] bytes = Encoding.UTF8.GetBytes("installed");
        ManagedModelInfo model = WriteModel("model.gguf", bytes);
        string revisionPath = Path.Combine(_root, "revisions.json");
        var revisions = new ManagedModelRevisionStore(revisionPath);
        using var priorHttp = Client(Json(RevisionA, "reviewed/model.gguf", Sha(bytes), bytes.Length));
        var prior = new HuggingFaceManagedModelUpdateSource(model, revisions, priorHttp, _internet);
        Assert.False((await prior.CheckAsync(CancellationToken.None)).UpdateAvailable);
        byte[] before = File.ReadAllBytes(revisionPath);

        var remoteBytes = sameDigest ? bytes : Encoding.UTF8.GetBytes("publisher update");
        string json = System.Text.Json.JsonSerializer.Serialize(new
        {
            sha = RevisionB,
            siblings = new[]
            {
                new { rfilename = path, lfs = new { size = remoteBytes.Length, sha256 = Sha(remoteBytes) } }
            }
        });
        using var http = Client(json);
        var source = new HuggingFaceManagedModelUpdateSource(model, revisions, http, _internet);

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => source.CheckAsync(CancellationToken.None));
        Assert.Contains("exact repository path", error.Message);
        Assert.Equal(before, File.ReadAllBytes(revisionPath));
        Assert.Equal(RevisionA, revisions.Find(model.FileName, model.RepoId!)!.RepoRevision);
    }

    [Fact]
    public async Task Ambiguous_same_basename_never_guesses_an_update()
    {
        byte[] local = Encoding.UTF8.GetBytes("model");
        ManagedModelInfo model = WriteModel("model.gguf", local);
        string sha = Sha(local);
        string json = "{\"sha\":\"" + RevisionB + "\",\"siblings\":["
            + "{\"rfilename\":\"a/model.gguf\",\"lfs\":{\"sha256\":\"" + sha + "\"}},"
            + "{\"rfilename\":\"b/model.gguf\",\"lfs\":{\"sha256\":\"" + sha + "\"}}]}";
        var source = new HuggingFaceManagedModelUpdateSource(
            model,
            new ManagedModelRevisionStore(Path.Combine(_root, "revisions.json")),
            Client(json), _internet);

        ManagedAiUpdateCheckResult result = await source.CheckAsync(CancellationToken.None);

        Assert.False(result.UpdateAvailable);
        Assert.Contains("Multiple", result.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("different/model.gguf")]
    [InlineData("Reviewed/model.gguf")]
    public async Task Recorded_publisher_path_refuses_a_sole_replacement(string alternate)
    {
        ManagedModelInfo model = WriteModel("model.gguf", Encoding.UTF8.GetBytes("installed"));
        model.Provenance = new ModelDownloadProvenance { RepoId = model.RepoId!, RepoFilePath = "reviewed/model.gguf" };
        var revisions = new ManagedModelRevisionStore(Path.Combine(_root, "revisions.json"));
        using var http = Client(Json(RevisionB, alternate, Sha(Encoding.UTF8.GetBytes("different"))));
        var source = new HuggingFaceManagedModelUpdateSource(model, revisions, http, _internet);

        Assert.False((await source.CheckAsync(CancellationToken.None)).UpdateAvailable);
        Assert.Null(revisions.Find(model.FileName, model.RepoId!));
    }

    [Theory]
    [InlineData("other/model.gguf", true)]
    [InlineData("reviewed/model.gguf", false)]
    [InlineData("Reviewed/model.gguf", true)]
    public async Task Recorded_publisher_path_must_match_exactly_once(string additionalPath, bool expectedOffer)
    {
        ManagedModelInfo model = WriteModel("model.gguf", Encoding.UTF8.GetBytes("installed"));
        model.Provenance = new ModelDownloadProvenance { RepoId = model.RepoId!, RepoFilePath = "reviewed/model.gguf" };
        string expectedSha = Sha(Encoding.UTF8.GetBytes("updated"));
        string decoySha = Sha(Encoding.UTF8.GetBytes("decoy"));
        string json = System.Text.Json.JsonSerializer.Serialize(new
        {
            sha = RevisionB,
            siblings = new[]
            {
                new { rfilename = additionalPath, lfs = new { sha256 = decoySha } },
                new { rfilename = "reviewed/model.gguf", lfs = new { sha256 = expectedSha } }
            }
        });
        using var http = Client(json);
        var revisions = new ManagedModelRevisionStore(Path.Combine(_root, "revisions.json"));
        var source = new HuggingFaceManagedModelUpdateSource(model, revisions, http, _internet);

        var result = await source.CheckAsync(CancellationToken.None);
        Assert.Equal(expectedOffer, result.UpdateAvailable);
        if (expectedOffer)
        {
            Assert.Equal(expectedSha, result.ExpectedSha256);
            Assert.EndsWith("/reviewed/model.gguf", result.SourceUri, StringComparison.Ordinal);
        }
        else
            Assert.Null(revisions.Find(model.FileName, model.RepoId!));
    }

    [Theory]
    [InlineData("reviewed/model.gguf", RevisionB, true)]
    [InlineData("different/model.gguf", RevisionB, false)]
    [InlineData("Reviewed/model.gguf", RevisionB, false)]
    [InlineData("reviewed/model.gguf", RevisionA, false)]
    public void Stored_update_is_rechecked_against_the_current_publisher_path(string path, string revision, bool allowed)
    {
        var update = new ManagedAiUpdateRecord
        {
            Asset = new(ManagedAiAssetKind.Model, "owner/repo", "Model", VariantId: "model.gguf"),
            SourceRevision = RevisionB
        };
        var provenance = new ModelDownloadProvenance { RepoId = "owner/repo", RepoFilePath = "reviewed/model.gguf" };
        Uri uri = new(HuggingFaceManagedModelUpdateSource.BuildResolveUrl("owner/repo", revision, path));
        if (allowed)
            ManagedModelUpdateInstallJobService.ValidateRecordedPublisherSource(update, uri, provenance);
        else
            Assert.Throws<InvalidDataException>(() =>
                ManagedModelUpdateInstallJobService.ValidateRecordedPublisherSource(update, uri, provenance));
    }

    [Fact]
    public async Task Single_file_updater_refuses_split_parts_before_requesting_metadata()
    {
        ManagedModelInfo model = WriteModel("model-00001-of-00002.gguf", Encoding.UTF8.GetBytes("only one part"));
        using var http = Client("this would throw if requested");
        var source = new HuggingFaceManagedModelUpdateSource(model,
            new ManagedModelRevisionStore(Path.Combine(_root, "revisions.json")), http, _internet);

        Assert.False((await source.CheckAsync(CancellationToken.None)).UpdateAvailable);
        var update = new ManagedAiUpdateRecord { Asset = source.Asset };
        Uri uri = new(HuggingFaceManagedModelUpdateSource.BuildResolveUrl("owner/repo", RevisionB, model.FileName));
        Assert.Throws<InvalidDataException>(() =>
            ManagedModelUpdateInstallJobService.ValidateRecordedPublisherSource(update, uri, null));
    }

    [Fact]
    public void Previously_saved_wrong_path_is_rejected_before_queuing_install()
    {
        using var root = ModelDownloadService.UseModelsDirectoryForTests(_root);
        byte[] bytes = Encoding.UTF8.GetBytes("installed fixture");
        ManagedModelInfo model = WriteModel("model.gguf", bytes);
        string previous = new('a', 40);
        string current = new('b', 40);
        ModelDownloadProvenanceManifestStore.Upsert(_root, model.FileName, new ModelDownloadProvenance
        {
            RepoId = "owner/repo",
            Revision = previous,
            ModelCardUrl = "https://huggingface.co/owner/repo/tree/" + previous,
            RepoFilePath = "reviewed/model.gguf",
            PinnedSourceUrl = HuggingFaceManagedModelUpdateSource.BuildResolveUrl("owner/repo", previous, "reviewed/model.gguf"),
            ComputedSha256 = Sha(bytes),
            SizeBytes = bytes.Length,
            CompletedUtc = DateTime.UtcNow,
            FileLastWriteUtc = File.GetLastWriteTimeUtc(model.FilePath)
        });
        var store = new ManagedAiUpdateStore(Path.Combine(_root, "updates.json"));
        var asset = new ManagedAiAssetIdentity(ManagedAiAssetKind.Model, "owner/repo", "Model", VariantId: model.FileName);
        store.UpsertAvailable(asset, previous, current, current,
            HuggingFaceManagedModelUpdateSource.BuildResolveUrl("owner/repo", current, "different/model.gguf"), new string('c', 64));
        using var http = Client("{}");
        var jobs = new ManagedModelUpdateInstallJobService(store, httpClient: http);

        Assert.Contains("publisher file path", Assert.Throws<InvalidDataException>(() => jobs.Start(asset)).Message);
        Assert.Equal(ManagedAiUpdateState.Available, store.Find(asset)!.State);
        Assert.Single(Directory.EnumerateFiles(_root, "*.gguf"));
    }

    [Fact]
    public async Task Original_update_permission_is_retired_when_internet_is_disabled_and_reenabled()
    {
        using var root = ModelDownloadService.UseModelsDirectoryForTests(_root);
        using var policy = ModelNetworkPolicy.OverrideForTests(false);
        var internet = new InternetSettingsService(_root);
        var store = new ManagedAiUpdateStore(Path.Combine(_root, "updates.json"));
        var asset = new ManagedAiAssetIdentity(ManagedAiAssetKind.Model, "owner/repo", "Model", VariantId: "model.gguf");
        store.UpsertAvailable(asset, RevisionA, RevisionB, RevisionB,
            HuggingFaceManagedModelUpdateSource.BuildResolveUrl("owner/repo", RevisionB, "model.gguf"), new string('c', 64));
        var transport = new PendingUpdateHandler();
        using var http = new HttpClient(transport);
        var jobs = new ManagedModelUpdateInstallJobService(store, httpClient: http, internet: internet);

        internet.SetEnabled(false);
        Assert.Throws<InvalidOperationException>(() => jobs.Start(asset));
        Assert.False(transport.Entered.Task.IsCompleted);

        internet.SetEnabled(true);
        var job = jobs.Start(asset);
        await transport.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        internet.SetEnabled(false);
        internet.SetEnabled(true);
        await transport.Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (jobs.Get(job.Id)?.State != "cancelled")
            await Task.Delay(10, timeout.Token);
        Assert.Empty(Directory.EnumerateFiles(_root, "*.gguf"));
        Assert.Empty(Directory.EnumerateFiles(_root, "*.partial"));
    }

    private sealed class PendingUpdateHandler : HttpMessageHandler
    {
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Cancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Entered.TrySetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                throw new InvalidOperationException("The inert handler must stay pending.");
            }
            finally
            {
                if (cancellationToken.IsCancellationRequested) Cancelled.TrySetResult();
            }
        }
    }

    [Fact]
    public async Task Discovery_does_not_replace_the_original_permission_after_off_on()
    {
        using var policy = ModelNetworkPolicy.OverrideForTests(false);
        var model = WriteModel("model.gguf", Encoding.UTF8.GetBytes("installed fixture"));
        var revisionStore = new ManagedModelRevisionStore(Path.Combine(_root, "revisions.json"));
        var transport = new PendingUpdateHandler();
        using var http = new HttpClient(transport);

        CancellationToken prior = _internet.SwitchOffToken;
        _internet.SetEnabled(false);
        _internet.SetEnabled(true);
        var stale = new HuggingFaceManagedModelUpdateSource(model, revisionStore, http, _internet, prior);
        Assert.False((await stale.CheckAsync(CancellationToken.None)).UpdateAvailable);
        Assert.False(transport.Entered.Task.IsCompleted);

        var current = new HuggingFaceManagedModelUpdateSource(model, revisionStore, http, _internet, _internet.SwitchOffToken);
        var check = current.CheckAsync(CancellationToken.None);
        await transport.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        _internet.SetEnabled(false);
        _internet.SetEnabled(true);
        Assert.False((await check.WaitAsync(TimeSpan.FromSeconds(5))).UpdateAvailable);
        Assert.Null(revisionStore.Find(model.FileName, model.RepoId!));
    }

    [Fact]
    public void Unsafe_repo_id_is_rejected_before_network_use()
    {
        ManagedModelInfo model = WriteModel("model.gguf", Encoding.UTF8.GetBytes("x"));
        model.RepoId = "owner/../repo";

        Assert.Throws<InvalidDataException>(() => new HuggingFaceManagedModelUpdateSource(model));
    }

    [Theory]
    [InlineData("\"sha\":\"" + RevisionC + "\"", "\"sha\":\"" + RevisionD + "\",\"SHA\":\"" + RevisionC + "\"")]
    [InlineData("\"sha\":\"" + RevisionC + "\"", "\"sha\":\"" + RevisionD + "\",\"\\u0073ha\":\"" + RevisionC + "\"")]
    [InlineData("\"siblings\":", "\"siblings\":[],\"siblings\":")]
    [InlineData("\"rfilename\":", "\"rfilename\":\"other/model.gguf\",\"RFileName\":")]
    [InlineData("\"lfs\":", "\"lfs\":null,\"LFS\":")]
    [InlineData("\"sha256\":", "\"sha256\":\"FIRST_HASH\",\"SHA256\":")]
    [InlineData("\"sha256\":", "\"oid\":\"FIRST_HASH\",\"OID\":\"FIRST_HASH\",\"sha256\":")]
    [InlineData("\"size\":123", "\"size\":122,\"SIZE\":123")]
    public async Task Repeated_bound_members_do_not_replace_the_known_offer_or_revision(
        string original, string duplicate)
    {
        using var policy = ModelNetworkPolicy.OverrideForTests(false);
        var model = WriteModel("model.gguf", Encoding.UTF8.GetBytes("installed fixture"));
        model.Provenance = new ModelDownloadProvenance { RepoId = model.RepoId!, RepoFilePath = "reviewed/model.gguf" };
        string path = Path.Combine(_root, "revisions.json");
        var revisions = new ManagedModelRevisionStore(path);
        var offers = new ManagedAiUpdateStore(Path.Combine(_root, "updates.json"));
        string knownSha = new('a', 64);
        string nextSha = new('b', 64);
        using var installedHttp = Client(Json(RevisionE, "reviewed/model.gguf", Sha(File.ReadAllBytes(model.FilePath)), checked((int)new FileInfo(model.FilePath).Length)));
        var installed = new HuggingFaceManagedModelUpdateSource(model, revisions, installedHttp, _internet);
        Assert.False((await installed.CheckAsync(CancellationToken.None)).UpdateAvailable);
        Assert.Equal(RevisionE, revisions.Find(model.FileName, model.RepoId!)!.RepoRevision);
        using var firstHttp = Client(Json(RevisionF, "reviewed/model.gguf", knownSha));
        var first = new HuggingFaceManagedModelUpdateSource(model, revisions, firstHttp, _internet);
        var firstCheck = await new ManagedAiUpdateDiscoveryService(offers, [first]).CheckAllAsync(CancellationToken.None);
        Assert.Equal(1, firstCheck.UpdatesFound);
        Assert.Equal(RevisionF, offers.Find(first.Asset)!.SourceRevision);
        string priorRevisionCache = File.ReadAllText(path);

        string json = Json(RevisionC, "reviewed/model.gguf", nextSha)
            .Replace(original, duplicate.Replace("FIRST_HASH", knownSha, StringComparison.Ordinal), StringComparison.Ordinal);
        using var nextHttp = Client(json);
        var next = new HuggingFaceManagedModelUpdateSource(model, revisions, nextHttp, _internet);
        var nextCheck = await new ManagedAiUpdateDiscoveryService(offers, [next]).CheckAllAsync(CancellationToken.None);

        Assert.Single(nextCheck.Errors);
        Assert.Equal(0, nextCheck.UpdatesFound);
        Assert.Equal(RevisionF, offers.Find(first.Asset)!.SourceRevision);
        Assert.Equal(priorRevisionCache, File.ReadAllText(path));
        Assert.Equal(knownSha, revisions.Find(model.FileName, model.RepoId!)!.UpstreamArtifactSha256);
    }

    [Fact]
    public async Task One_case_compatible_bound_member_and_repeated_unknown_metadata_are_supported()
    {
        using var policy = ModelNetworkPolicy.OverrideForTests(false);
        var model = WriteModel("model.gguf", Encoding.UTF8.GetBytes("installed fixture"));
        model.Provenance = new ModelDownloadProvenance { RepoId = model.RepoId!, RepoFilePath = "reviewed/model.gguf" };
        string upstreamSha = new('a', 64);
        string json = Json(RevisionC, "reviewed/model.gguf", upstreamSha)
            .Replace("\"sha\":", "\"extra\":0,\"extra\":1,\"SHA\":", StringComparison.Ordinal)
            .Replace("\"siblings\":", "\"SIBLINGS\":", StringComparison.Ordinal)
            .Replace("\"rfilename\":", "\"RFileName\":", StringComparison.Ordinal)
            .Replace("\"sha256\":", "\"decoy\":{\"sha256\":0,\"sha256\":1},\"SHA256\":",
                StringComparison.Ordinal);
        using var http = Client(json);
        var revisions = new ManagedModelRevisionStore(Path.Combine(_root, "revisions.json"));
        var source = new HuggingFaceManagedModelUpdateSource(model, revisions, http, _internet);

        var result = await source.CheckAsync(CancellationToken.None);

        Assert.True(result.UpdateAvailable);
        Assert.Equal(RevisionC, result.SourceRevision);
        Assert.EndsWith("/reviewed/model.gguf", result.SourceUri, StringComparison.Ordinal);
        Assert.Equal(upstreamSha, result.ExpectedSha256);
    }

    [Theory]
    [InlineData("different", false)]
    [InlineData("malformed", false)]
    [InlineData("malformed-primary", false)]
    [InlineData("equal-prefixed", true)]
    [InlineData("oid-only", true)]
    [InlineData("sha-only", true)]
    public async Task Selected_publisher_file_needs_consistent_lfs_digest_evidence(string fields, bool admits)
    {
        using var policy = ModelNetworkPolicy.OverrideForTests(false);
        var model = WriteModel("model.gguf", Encoding.UTF8.GetBytes("installed fixture"));
        model.Provenance = new ModelDownloadProvenance { RepoId = model.RepoId!, RepoFilePath = "reviewed/model.gguf" };
        string revisionPath = Path.Combine(_root, "revisions.json");
        var revisions = new ManagedModelRevisionStore(revisionPath);
        var offers = new ManagedAiUpdateStore(Path.Combine(_root, "updates.json"));
        string known = new('a', 64);
        string next = new('b', 64);
        using var knownHttp = Client(Json(Revision1, "reviewed/model.gguf", known));
        var knownSource = new HuggingFaceManagedModelUpdateSource(model, revisions, knownHttp, _internet);
        Assert.Equal(1, (await new ManagedAiUpdateDiscoveryService(offers, [knownSource]).CheckAllAsync(CancellationToken.None)).UpdatesFound);
        byte[] before = File.ReadAllBytes(revisionPath);

        var lfs = fields switch
        {
            "different" => new { sha256 = (string?)next, oid = (string?)known },
            "malformed" => new { sha256 = (string?)next, oid = (string?)"not-a-digest" },
            "malformed-primary" => new { sha256 = (string?)"not-a-digest", oid = (string?)next },
            "equal-prefixed" => new { sha256 = (string?)next, oid = (string?)("sha256:" + next.ToUpperInvariant()) },
            "oid-only" => new { sha256 = (string?)null, oid = (string?)next },
            _ => new { sha256 = (string?)next, oid = (string?)null }
        };
        // A contradictory digest on an unselected same-basename sibling is not advice about this exact source.
        string json = System.Text.Json.JsonSerializer.Serialize(new
        {
            sha = Revision2,
            siblings = new[]
            {
                new { rfilename = "other/model.gguf", lfs = new { sha256 = (string?)known, oid = (string?)next } },
                new { rfilename = "reviewed/model.gguf", lfs }
            }
        });
        using var http = Client(json);
        var source = new HuggingFaceManagedModelUpdateSource(model, revisions, http, _internet);
        var check = await new ManagedAiUpdateDiscoveryService(offers, [source]).CheckAllAsync(CancellationToken.None);
        if (admits)
        {
            Assert.Empty(check.Errors);
            Assert.Equal(1, check.UpdatesFound);
            Assert.Equal(Revision2, offers.Find(source.Asset)!.SourceRevision);
            Assert.Equal(next, offers.Find(source.Asset)!.ExpectedSha256);
            return;
        }

        Assert.Equal(0, check.UpdatesFound);
        string error = Assert.Single(check.Errors);
        Assert.Contains("LFS digests", error);
        Assert.DoesNotContain(known, error);
        Assert.DoesNotContain(next, error);
        Assert.Equal(Revision1, offers.Find(source.Asset)!.SourceRevision);
        Assert.Equal(known, offers.Find(source.Asset)!.ExpectedSha256);
        Assert.Equal(before, File.ReadAllBytes(revisionPath));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("main")]
    [InlineData("release")]
    [InlineData("0123456789ab")]
    public async Task Discovery_does_not_replace_an_exact_saved_offer_with_a_mutable_revision(string? revision)
    {
        using var policy = ModelNetworkPolicy.OverrideForTests(false);
        var model = WriteModel("model.gguf", Encoding.UTF8.GetBytes("installed fixture"));
        model.Provenance = new ModelDownloadProvenance { RepoId = model.RepoId!, RepoFilePath = "reviewed/model.gguf" };
        string revisionPath = Path.Combine(_root, "revisions.json");
        var revisions = new ManagedModelRevisionStore(revisionPath);
        var offers = new ManagedAiUpdateStore(Path.Combine(_root, "updates.json"));
        string known = new('a', 64);
        using var knownHttp = Client(Json(RevisionA, "reviewed/model.gguf", known));
        var knownSource = new HuggingFaceManagedModelUpdateSource(model, revisions, knownHttp, _internet);
        Assert.Equal(1, (await new ManagedAiUpdateDiscoveryService(offers, [knownSource]).CheckAllAsync(CancellationToken.None)).UpdatesFound);
        var priorBytes = File.ReadAllBytes(revisionPath);

        var sibling = new { rfilename = "reviewed/model.gguf", lfs = new { sha256 = new string('b', 64) } };
        string json = revision == null
            ? System.Text.Json.JsonSerializer.Serialize(new { siblings = new[] { sibling } })
            : System.Text.Json.JsonSerializer.Serialize(new { sha = revision, siblings = new[] { sibling } });
        using var http = Client(json);
        var source = new HuggingFaceManagedModelUpdateSource(model, revisions, http, _internet);
        var check = await new ManagedAiUpdateDiscoveryService(offers, [source]).CheckAllAsync(CancellationToken.None);

        Assert.Contains("no immutable repository revision", Assert.Single(check.Errors));
        Assert.Equal(0, check.UpdatesFound);
        Assert.Equal(RevisionA, offers.Find(source.Asset)!.SourceRevision);
        Assert.Equal(known, offers.Find(source.Asset)!.ExpectedSha256);
        Assert.Equal(priorBytes, File.ReadAllBytes(revisionPath));
    }

    [Theory]
    [InlineData(null, "main", false)]
    [InlineData("main", "main", false)]
    [InlineData("release", "release", false)]
    [InlineData(RevisionA, "main", false)]
    [InlineData(RevisionA, RevisionB, false)]
    [InlineData("EEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEE",
        "eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee", true)]
    [InlineData(RevisionA, RevisionA, true)]
    public void A_saved_offer_requires_one_exact_immutable_url_revision_even_without_a_publisher_path(
        string? revision, string urlRevision, bool accepted)
    {
        var update = new ManagedAiUpdateRecord
        {
            Asset = new(ManagedAiAssetKind.Model, "owner/repo", "Model", VariantId: "model.gguf"),
            SourceRevision = revision,
            ExpectedSha256 = new string('a', 64)
        };
        Uri uri = new(HuggingFaceManagedModelUpdateSource.BuildResolveUrl("owner/repo", urlRevision, "model.gguf"));
        if (accepted)
            ManagedModelUpdateInstallJobService.ValidateRecordedPublisherSource(update, uri, null);
        else
            Assert.Throws<InvalidDataException>(() =>
                ManagedModelUpdateInstallJobService.ValidateRecordedPublisherSource(update, uri, null));
    }

    [Theory]
    [InlineData("model.gguf", true, true)]
    [InlineData("reviewed/model.gguf", true, true)]
    [InlineData("nested/My%20Models/model.gguf", true, true)]
    [InlineData("nested/%E2%9C%93/model.gguf", true, true)]
    [InlineData("model.gguf", false, false)]
    [InlineData("nested//model.gguf", true, false)]
    [InlineData("nested/./model.gguf", true, false)]
    [InlineData("nested/../model.gguf", true, false)]
    [InlineData("nested%2Fmodel.gguf", true, false)]
    [InlineData("nested%5Cmodel.gguf", true, false)]
    [InlineData("nested/%6Dodel.gguf", true, false)]
    [InlineData("nested/model.gguf?download=true", true, false)]
    [InlineData("nested/model.gguf#artifact", true, false)]
    [InlineData("nested/other.gguf", true, false)]
    public void Legacy_saved_offer_requires_canonical_object_url_and_publisher_sha(
        string path, bool hasDigest, bool accepted)
    {
        var update = new ManagedAiUpdateRecord
        {
            Asset = new(ManagedAiAssetKind.Model, "owner/repo", "Model", VariantId: "model.gguf"),
            SourceRevision = RevisionA,
            ExpectedSha256 = hasDigest ? new string('a', 64) : "invalid"
        };
        var uri = new Uri("https://huggingface.co/owner/repo/resolve/" + RevisionA + "/" + path);

        if (accepted)
            ManagedModelUpdateInstallJobService.ValidateRecordedPublisherSource(update, uri, null);
        else
            Assert.Throws<InvalidDataException>(() =>
                ManagedModelUpdateInstallJobService.ValidateRecordedPublisherSource(update, uri, null));
    }

    private ManagedModelInfo WriteModel(string name, byte[] bytes)
    {
        string path = Path.Combine(_root, name);
        File.WriteAllBytes(path, bytes);
        return new ManagedModelInfo
        {
            FileName = name,
            FilePath = path,
            SizeBytes = bytes.Length,
            RepoId = "owner/repo",
            Quantization = "Q4_K_M"
        };
    }

    private static HttpClient Client(string json) => new(new FakeHandler(json)) { Timeout = TimeSpan.FromSeconds(5) };

    private static string Json(string revision, string fileName, string sha, int size = 123) =>
        "{\"sha\":\"" + revision + "\",\"siblings\":[{\"rfilename\":\"" + fileName
        + "\",\"size\":" + size + ",\"lfs\":{\"sha256\":\"" + sha + "\",\"size\":" + size + "}}]}";

    private static string Sha(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private sealed class FakeHandler : HttpMessageHandler
    {
        private readonly string _json;
        public FakeHandler(string json) => _json = json;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal("huggingface.co", request.RequestUri!.Host);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = request,
                Content = new StringContent(_json, Encoding.UTF8, "application/json")
            });
        }
    }
}
