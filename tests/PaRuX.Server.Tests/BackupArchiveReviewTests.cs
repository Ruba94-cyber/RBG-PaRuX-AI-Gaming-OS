using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class BackupArchiveReviewTests
{
    [Fact]
    public void Reads_only_grouped_confirmed_presence_not_declared_record_counts_or_raw_fields()
    {
        const string manifest = """
            {"formatVersion":1,"machineName":"not for the summary","appVersion":"not a category",
             "contents":{"conversationsIncluded":true,"conversationCount":9999,"memoryIncluded":true,
             "ragSourcesIncluded":true,"pairedDevicesIncluded":true,"visualContextIncluded":false,
             "visualContextBackupPolicy":"not for the summary"}}
            """;
        using var zip = Make(manifest, "conversations.db", "memory.db", "rag-sources.json", "paired-devices.json");
        zip.Position = 5;
        var evidence = Assert.IsType<BackupArchiveReview.Summary>(BackupArchiveReview.Inspect(zip, default).Contents);
        Assert.Equal(5, zip.Position);
        Assert.Equal([
            new(BackupArchiveReview.Category.Conversations, 1),
            new(BackupArchiveReview.Category.MemoryAndDocuments, 2),
            new(BackupArchiveReview.Category.SecuritySettingsNotApplied, 1)
        ], evidence.Counts);
        var decision = BackupRestoreDecisionPresenter.ConfirmRestoreWithArchiveReview("Selected.zip", evidence, italian: false);
        Assert.True(decision.IsDestructive);
        Assert.Contains("Security settings not applied (1)", decision.Body);
        Assert.Contains("does not verify data, privacy, or restorability", decision.Body);
        Assert.DoesNotContain("not for the summary", decision.Body);
        Assert.DoesNotContain("9999", decision.Body);
        Assert.DoesNotContain("paired-devices.json", decision.Body);
        Assert.DoesNotContain("machineName", decision.Body);
    }

    [Theory]
    [InlineData("{\"contents\":{}}", "")]
    [InlineData("{\"formatVersion\":2,\"contents\":{}}", "")]
    [InlineData("{\"formatVersion\":1,\"FormatVersion\":1,\"contents\":{}}", "")]
    [InlineData("{\"formatVersion\":1,\"contents\":{\"settingsIncluded\":true,\"SettingsIncluded\":false}}", "settings.json")]
    [InlineData("{\"formatVersion\":1,\"contents\":{\"conversationsIncluded\":true}}", "")]
    [InlineData("{\"formatVersion\":1,\"contents\":{\"conversationsIncluded\":false}}", "conversations.db")]
    [InlineData("{\"formatVersion\":1,\"contents\":{\"settingsIncluded\":\"true\"}}", "settings.json")]
    [InlineData("{\"formatVersion\":1,\"contents\":{\"visualContextIncluded\":true}}", "")]
    [InlineData("{\"formatVersion\":1,\"contents\":{}}", "unknown-private-artifact.bin")]
    [InlineData("{\"formatVersion\":1,\"contents\":{}}", "manifest.json")]
    [InlineData("{\"formatVersion\":1,\"contents\":{}}", "Manifest.json")]
    [InlineData("{\"formatVersion\":1,\"contents\":{}} garbage", "")]
    public void Ambiguous_unsupported_or_mismatched_metadata_is_unavailable_not_an_approval(string manifest, string file)
    {
        using var zip = Make(manifest, file.Length == 0 ? [] : [file]);
        Assert.Null(BackupArchiveReview.Inspect(zip, default).Contents);
        var decision = BackupRestoreDecisionPresenter.ConfirmRestoreWithArchiveReview("Selected.zip", null, italian: true);
        Assert.True(decision.IsDestructive);
        Assert.Contains("Riepilogo locale non disponibile", decision.Body);
        Assert.DoesNotContain("unknown-private-artifact.bin", decision.Body);
    }

    [Fact]
    public void Rejects_oversized_manifest_directory_or_entries_malformed_zip_and_cancellation()
    {
        using var giantManifest = Make("{\"formatVersion\":1,\"contents\":{},\"padding\":\"" + new string('x', 65536) + "\"}");
        Assert.Null(BackupArchiveReview.Inspect(giantManifest, default).Contents);
        using var many = Make("{\"formatVersion\":1,\"contents\":{}}",
            Enumerable.Range(0, 64).Select(i => "synthetic-" + i).ToArray());
        Assert.Null(BackupArchiveReview.Inspect(many, default).Contents);
        using var ordinary = Make("{\"formatVersion\":1,\"contents\":{\"settingsIncluded\":true}}", "settings.json");
        var tooMuchDirectory = ordinary.ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(tooMuchDirectory.AsSpan(tooMuchDirectory.Length - 10), 256 * 1024 + 1);
        Assert.Null(BackupArchiveReview.Inspect(new MemoryStream(tooMuchDirectory), default).Contents);
        Assert.Null(BackupArchiveReview.Inspect(new MemoryStream(ordinary.ToArray()[..^1]), default).Contents);
        Assert.ThrowsAny<OperationCanceledException>(() => BackupArchiveReview.Inspect(ordinary, new CancellationToken(true)));
    }

    [Fact]
    public async Task Reviews_and_digests_the_exact_held_source_not_a_substituted_path()
    {
        using var first = Make("{\"formatVersion\":1,\"contents\":{\"conversationsIncluded\":true}}", "conversations.db");
        using var second = Make("{\"formatVersion\":1,\"contents\":{\"settingsIncluded\":true}}", "settings.json");
        var root = Directory.CreateTempSubdirectory("parux-backup-review-");
        try
        {
            string path = Path.Combine(root.FullName, "selected.zip");
            byte[] original = first.ToArray();
            await File.WriteAllBytesAsync(path, original);
            using var held = BackupRestoreUpload.Open(path);
            if (!OperatingSystem.IsWindows())
            {
                File.Move(path, Path.Combine(root.FullName, "formerly-selected.zip"));
                await File.WriteAllBytesAsync(path, second.ToArray());
            }
            var (digest, archive) = await held.ReviewAsync(default);
            Assert.Equal(Convert.ToHexString(SHA256.HashData(original)).ToLowerInvariant(), digest);
            if (!OperatingSystem.IsWindows()) Assert.Null(archive); // No native custody witness; digest remains available.
            if (archive is not null)
                Assert.Equal(BackupArchiveReview.Category.Conversations, Assert.Single(archive.Counts).Category);
            using var upload = held.CreateReviewedContent(digest!);
            Assert.Equal(original, await upload.ReadAsByteArrayAsync());
            using var substituted = BackupRestoreUpload.Open(path);
            if (!OperatingSystem.IsWindows())
            {
                Assert.NotEqual(digest, await substituted.ReadDigestAsync(default));
                using var refusal = substituted.CreateReviewedContent(digest!);
                await Assert.ThrowsAsync<HttpRequestException>(() => refusal.ReadAsByteArrayAsync());
            }
        }
        finally { root.Delete(recursive: true); }
    }

    [Theory]
    [InlineData("ordinary", true, 2, true)]
    [InlineData("network-drive", false, 0, false)]
    [InlineData("redirected-parent", false, 0, false)]
    [InlineData("offline-parent", false, 0, false)]
    [InlineData("recall-parent", false, 0, false)]
    [InlineData("missing-parent", false, 0, false)]
    [InlineData("unconfirmed-leaf", false, 1, false)]
    [InlineData("retired-held-path", false, 2, true)]
    [InlineData("retired-parent", false, 1, true)]
    [InlineData("unc-name", false, 0, false)]
    [InlineData("alternate-stream", false, 0, false)]
    public void The_preview_reads_no_archive_bytes_before_fixed_ordinary_ancestors_and_the_same_held_leaf(
        string scenario, bool accepted, int leafObservations, bool readArchive)
    {
        using var zip = Make("{\"formatVersion\":1,\"contents\":{\"settingsIncluded\":true}}", "settings.json");
        using var instrumented = new ObservedStream(zip.ToArray());
        var readDirectories = new List<string>();
        string ancestor = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "fixture-parent"));
        string child = Path.Combine(ancestor, "child");
        const string ordinary = @"C:\fixture-parent\child\selected.zip";
        string selectedPath = scenario switch
        {
            "unc-name" => @"\\fixture\share\selected.zip",
            "alternate-stream" => ordinary + ":unknown",
            _ => ordinary
        };
        int drive = 0, chains = 0, leaves = 0;
        var evidence = BackupArchiveReview.InspectVerifiedWindowsSelection(instrumented, selectedPath, root =>
        {
            drive++;
            Assert.Equal(@"C:\", root);
            return scenario == "network-drive" ? DriveType.Network : DriveType.Fixed;
        }, parent =>
        {
            chains++;
            Assert.Equal(@"C:\fixture-parent\child", parent);
            return CorporatePackagePathObservation.InspectDirectoryChain(child, path =>
            {
                readDirectories.Add(path);
                if (path == ancestor)
                {
                    if (scenario == "missing-parent") throw new DirectoryNotFoundException();
                    if (scenario == "redirected-parent" || (scenario == "retired-parent" && chains == 2))
                        return FileAttributes.Directory | FileAttributes.ReparsePoint;
                    if (scenario == "offline-parent") return FileAttributes.Directory | FileAttributes.Offline;
                    if (scenario == "recall-parent") return FileAttributes.Directory | (FileAttributes)0x00400000;
                }
                return FileAttributes.Directory;
            });
        }, verifiedPath =>
        {
            leaves++;
            Assert.Equal(ordinary, verifiedPath);
            Assert.Equal(leaves > 1, instrumented.Reads > 0);
            if (scenario == "unconfirmed-leaf" || (scenario == "retired-held-path" && leaves == 2))
                throw new IOException("Synthetic no-recall held witness refusal.");
        }, default);

        Assert.Equal(accepted, evidence.Manifest == BackupArchiveReview.ManifestPresence.Present);
        Assert.Equal(leafObservations, leaves);
        Assert.Equal(readArchive, instrumented.Reads > 0);
        if (scenario is "unc-name" or "alternate-stream") Assert.Equal(0, drive);
        if (scenario is "redirected-parent" or "offline-parent" or "recall-parent" or "missing-parent")
            Assert.DoesNotContain(child, readDirectories);
        if (accepted)
            Assert.Equal(BackupArchiveReview.Category.Settings, Assert.Single(evidence.Contents!.Counts).Category);
    }

    [Theory]
    [InlineData("ordinary")]
    [InlineData("changed-held-path")]
    [InlineData("case-alias")]
    [InlineData("nested")]
    [InlineData("corrupt-end")]
    [InlineData("unsupported-version")]
    public async Task Only_a_current_exact_ordinary_roster_without_manifest_skips_the_digest(string scenario)
    {
        string[] names = scenario switch
        {
            "case-alias" => ["Manifest.json"],
            "nested" => ["folder/manifest.json"],
            "unsupported-version" => ["manifest.json"],
            _ => ["unrelated-project.txt"]
        };
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
            foreach (string name in names)
            {
                using var writer = new StreamWriter(zip.CreateEntry(name).Open(), new UTF8Encoding(false));
                writer.Write(scenario == "unsupported-version" ? """{"formatVersion":2,"contents":{}}""" : "private fixture");
            }
        byte[] bytes = buffer.ToArray();
        if (scenario == "corrupt-end") bytes = bytes[..^1];

        using var held = new ObservedStream(bytes);
        int leafCalls = 0;
        var evidence = BackupArchiveReview.InspectVerifiedWindowsSelection(held, @"C:\fixture\selected.zip",
            _ => DriveType.Fixed, _ => DirectoryObservation.Ordinary, _ =>
            {
                leafCalls++;
                if (leafCalls == 2 && scenario == "changed-held-path") throw new IOException("Synthetic change.");
            }, default);
        Assert.Equal(0, held.Position);
        bool missing = scenario == "ordinary";
        Assert.Equal(missing ? BackupArchiveReview.ManifestPresence.Missing
            : BackupArchiveReview.ManifestPresence.Unavailable, evidence.Manifest);
        Assert.Equal(scenario is "ordinary" or "changed-held-path" ? 2 : 1, leafCalls);
        var (digest, contents) = await BackupRestoreUpload.FinishReviewAsync(held, bytes.LongLength, evidence, default);
        Assert.Null(contents);
        Assert.Equal(missing ? null : Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(), digest);
        Assert.Equal(missing ? 0 : bytes.LongLength, held.Position);
    }

    private sealed class ObservedStream(byte[] bytes) : MemoryStream(bytes, writable: false)
    {
        internal int Reads;
        public override int Read(byte[] buffer, int offset, int count) { Reads++; return base.Read(buffer, offset, count); }
        public override int Read(Span<byte> buffer) { Reads++; return base.Read(buffer); }
        public override int ReadByte() { Reads++; return base.ReadByte(); }
    }

    private static MemoryStream Make(string manifest, params string[] entries)
    {
        var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            Write("manifest.json", manifest);
            foreach (string entry in entries) Write(entry, "synthetic placeholder, never open as store data");
            void Write(string name, string text)
            {
                using Stream entry = zip.CreateEntry(name).Open();
                entry.Write(Encoding.UTF8.GetBytes(text));
            }
        }
        stream.Position = 0;
        return stream;
    }
}
