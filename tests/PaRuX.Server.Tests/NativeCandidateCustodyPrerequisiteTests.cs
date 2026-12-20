using System.Runtime.InteropServices;
using System.Security.Cryptography;
using PaRuX.Contracts;
using Xunit;

namespace PaRuX.Server.Tests;

internal sealed class NativeCandidateCustodyPrerequisiteFactAttribute : FactAttribute
{
    internal const string OptIn = "PARUX_NATIVE_CANDIDATE_CUSTODY_PREREQUISITE";

    public NativeCandidateCustodyPrerequisiteFactAttribute()
    {
        if (!OperatingSystem.IsWindows() || RuntimeInformation.ProcessArchitecture != Architecture.X64
            || Environment.GetEnvironmentVariable(OptIn) != "1")
            Skip = "Requires explicit native Windows Candidate custody prerequisite run.";
    }
}

public sealed class NativeCandidateCustodyPrerequisiteTests
{
    [NativeCandidateCustodyPrerequisiteFact]
    public void Held_candidate_keeps_the_same_native_object_and_refuses_write_or_rename()
    {
        using var fixture = new Fixture();
        using var held = Assert.IsType<FileStream>(fixture.Open());
        var id = ExactCandidateFileCustody.Read(held, fixture.ModelPath);
        Assert.NotNull(id);
        Assert.Equal(fixture.Digest, Hash(held));
        Assert.True(ExactCandidateFileCustody.MatchesCurrentFile(held, fixture.ModelPath, id.Value, fixture.Open));

        File.Copy(fixture.ModelPath, fixture.OtherPath);
        File.SetLastWriteTimeUtc(fixture.OtherPath, fixture.WriteUtc);
        using var equal = new FileStream(fixture.OtherPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        Assert.Equal(fixture.Digest, Hash(equal));
        Assert.False(ExactCandidateFileId.Same(id, ExactCandidateFileCustody.Read(equal, fixture.OtherPath)));
        Assert.False(ExactCandidateFileCustody.MatchesPair(held, equal, fixture.ModelPath, id.Value));
        Assert.ThrowsAny<IOException>(() =>
        {
            using var refused = new FileStream(fixture.ModelPath, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
        });
        Assert.ThrowsAny<IOException>(() => File.Move(fixture.ModelPath, fixture.ModelPath + ".moved"));
        Assert.True(ExactCandidateFileCustody.MatchesCurrentFile(held, fixture.ModelPath, id.Value, fixture.Open));
    }

    [NativeCandidateCustodyPrerequisiteFact]
    public async Task Same_metadata_with_different_bytes_does_not_confirm_the_candidate()
    {
        using var fixture = new Fixture();
        using (var original = await fixture.Capture()) Assert.NotNull(original);

        byte[] replacement = new byte[fixture.Length];
        replacement[0] = 22;
        File.WriteAllBytes(fixture.ModelPath, replacement);
        File.SetLastWriteTimeUtc(fixture.ModelPath, fixture.WriteUtc);
        Assert.Equal(fixture.WriteUtc, File.GetLastWriteTimeUtc(fixture.ModelPath));
        Assert.Equal(fixture.Length, new FileInfo(fixture.ModelPath).Length);
        using (var held = Assert.IsType<FileStream>(fixture.Open())) Assert.NotEqual(fixture.Digest, Hash(held));
        Assert.Null(await fixture.Capture());
    }

    [NativeCandidateCustodyPrerequisiteFact]
    public async Task A_conflicting_writer_prevents_capture_without_replacing_the_file()
    {
        using var fixture = new Fixture();
        using (var writer = new FileStream(fixture.ModelPath, FileMode.Open, FileAccess.Write, FileShare.None))
        {
            Assert.Null(fixture.Open());
            Assert.Null(await fixture.Capture());
        }
        using var original = await fixture.Capture();
        Assert.NotNull(original);
    }

    [NativeCandidateCustodyPrerequisiteFact]
    public void Held_bytes_do_not_renew_a_retired_or_cancelled_owner_intent()
    {
        using var fixture = new Fixture();
        fixture.SaveManual(Fixture.IncumbentName);
        string stale = ChatRoutingPreferenceStore.ReadReviewedSelectionIntent(fixture.Preferences);
        using var held = Assert.IsType<FileStream>(fixture.Open());
        var id = ExactCandidateFileCustody.Read(held, fixture.ModelPath);
        Assert.NotNull(id);
        Assert.Equal(fixture.Digest, Hash(held));

        // Use the fixture's own routing sidecar and mirror only. A to B to A
        // still changes the owner's intent even though the same file is visible.
        fixture.SaveManual(Fixture.OtherName);
        fixture.SaveManual(Fixture.IncumbentName);
        string current = ChatRoutingPreferenceStore.ReadReviewedSelectionIntent(fixture.Preferences);
        Assert.NotEqual(stale, current);
        Assert.Throws<ReviewedLocalChatModelChangedException>(() => fixture.TryReview(stale, default));
        Assert.ThrowsAny<OperationCanceledException>(() => fixture.TryReview(current, new(true)));
        Assert.Equal(current, ChatRoutingPreferenceStore.ReadReviewedSelectionIntent(fixture.Preferences));
        Assert.Equal("parux-manual:" + Fixture.IncumbentName, ChatRoutingPreferenceStore.GetDto(fixture.Preferences).Selector);
        Assert.True(ExactCandidateFileCustody.MatchesCurrentFile(held, fixture.ModelPath, id.Value, fixture.Open));
        Assert.Equal(fixture.Digest, Hash(held));
    }

    private static string Hash(FileStream stream)
    {
        stream.Position = 0;
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    private sealed class Fixture : IDisposable
    {
        internal const string IncumbentName = "incumbent.gguf";
        internal const string OtherName = "other-manual.gguf";
        private const string Name = "fixture.gguf";
        internal int Length { get; } = 4096;
        private readonly DirectoryInfo _root;
        private readonly CandidateEvidenceService _evidence;
        private readonly string _key;
        internal string Models { get; }
        internal string Preferences { get; }
        internal string ModelPath => Path.Combine(Models, Name);
        internal string OtherPath => Path.Combine(Models, "an-identical-copy.gguf");
        internal DateTime WriteUtc { get; }
        internal string Digest { get; }

        internal Fixture()
        {
            _root = Directory.CreateTempSubdirectory("parux-native-candidate-fixture-");
            try
            {
                Models = Directory.CreateDirectory(Path.Combine(_root.FullName, "models")).FullName;
                Preferences = Directory.CreateDirectory(Path.Combine(_root.FullName, "preferences")).FullName;
                byte[] original = new byte[Length];
                original[0] = 11;
                File.WriteAllBytes(ModelPath, original);
                File.SetLastWriteTimeUtc(ModelPath, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));
                Assert.True(ExactCandidateFileCustody.IsEligibleLocalPath(ModelPath));
                WriteUtc = File.GetLastWriteTimeUtc(ModelPath);
                Digest = Convert.ToHexString(SHA256.HashData(original)).ToLowerInvariant();
                File.WriteAllBytes(Path.Combine(Models, IncumbentName), original);
                File.WriteAllBytes(Path.Combine(Models, OtherName), original);

                const string repository = "fixture/reference";
                const string filePath = "weights/" + Name;
                string revision = new('a', 40);
                string pinned = ModelDiscoveryIdentity.PinnedUrl(repository, revision, filePath);
                _key = ModelDiscoveryIdentity.Key(repository, revision, filePath);
                var catalog = new ModelDiscoveryCatalogStore(Preferences);
                catalog.Save(new ModelDiscoveryCatalog { Candidates = [new ModelDiscoveryCandidate
                {
                    Key = _key, RepoId = repository, Revision = revision, RepoFilePath = filePath, PinnedUrl = pinned,
                    PublicUngatedVerified = true, DeclaredSizeBytes = Length, DeclaredSha256 = Digest, DeclaredLicense = "MIT",
                    DeclaredPipelineTag = "text-generation", FirstSeenUtc = WriteUtc, LastSeenUtc = WriteUtc
                }] });
                ModelDownloadProvenanceManifestStore.Upsert(Models, Name, new ModelDownloadProvenance
                {
                    RepoId = repository, Revision = revision, RepoFilePath = filePath, PinnedSourceUrl = pinned,
                    ModelCardUrl = $"https://huggingface.co/{repository}/tree/{revision}",
                    LicenseMetadataStatus = ModelLicenseMetadataStatus.Declared, PublisherDeclaredLicense = "MIT",
                    MetadataObservedUtc = WriteUtc, SizeBytes = Length, FileLastWriteUtc = WriteUtc, CompletedUtc = WriteUtc,
                    ExpectedSha256 = Digest, ComputedSha256 = Digest, IntegrityStatus = "verified"
                });
                _evidence = new(catalog, new CandidateEvidenceStore(Preferences), Models, () => WriteUtc);
            }
            catch
            {
                _root.Delete(recursive: true);
                throw;
            }
        }

        internal FileStream? Open() => _evidence.TryOpenManagedFileReadLease(Name, Length, requireOrdinaryReviewedPath: true);

        internal Task<CandidateEvidenceIdentityReadLease?> Capture() =>
            _evidence.TryCaptureSnapshotReadLeaseAsync(_key, Name, default, requireOrdinaryReviewedPath: true);

        internal void SaveManual(string fileName) => ChatRoutingPreferenceStore.Set(
            new SetChatRoutingPreferenceRequest { Mode = RouteMode.Manual, ManualModelFileName = fileName }, Preferences, Models);

        internal void TryReview(string intent, CancellationToken ct) =>
            ChatRoutingPreferenceStore.ApplyReviewedSelectionIntent(new(Name, Length, WriteUtc, intent), Preferences, Models, ct);

        public void Dispose() => _root.Delete(recursive: true);
    }
}
