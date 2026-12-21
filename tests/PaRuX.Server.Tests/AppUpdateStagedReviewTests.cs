using PaRuX.Services;
using System.Security.Cryptography;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class AppUpdateStagedReviewTests : IDisposable
{
    private readonly DirectoryInfo _fixture = Directory.CreateTempSubdirectory("parux-staged-review-");
    private static readonly byte[] Package = [17, 18, 19, 20];
    private static readonly byte[] Envelope = [21, 22, 23];
    private static string Digest(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
    private readonly SignedAppUpdateManifest _manifest = new()
    {
        Version = "6.0.0", PackageSizeBytes = Package.Length, PackageSha256 = Digest(Package)
    };
    private string Root => Path.Combine(_fixture.FullName, "data");
    private string Msi => AppUpdateClient.ManagedMsiCachePath(Root, _manifest);
    private string Slot => Path.GetDirectoryName(Msi)!;
    private string EnvelopePath => Path.Combine(Slot, "envelope-" + Digest(Envelope) + ".json");

    [Theory]
    [InlineData(false, false, "NothingStaged")]
    [InlineData(true, true, "VerifiedPair")]
    [InlineData(true, false, "VerifiedMsiOnly")]
    [InlineData(false, true, "ExactEnvelopeOnly")]
    public async Task Readback_distinguishes_the_exact_partial_and_complete_cache_slots(bool msi, bool envelope, string expected)
    {
        if (msi || envelope) Directory.CreateDirectory(Slot);
        if (msi) await File.WriteAllBytesAsync(Msi, Package);
        if (envelope) await File.WriteAllBytesAsync(EnvelopePath, Envelope);

        Assert.Equal(Enum.Parse<StagedMsiReviewState>(expected), await Observe());
        if (!msi && !envelope) Assert.False(Directory.Exists(Root));
        else Assert.Equal((msi ? 1 : 0) + (envelope ? 1 : 0), Directory.GetFiles(Slot).Length);
        if (msi) Assert.Equal(Package, await File.ReadAllBytesAsync(Msi));
        if (envelope) Assert.Equal(Envelope, await File.ReadAllBytesAsync(EnvelopePath));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Held_package_or_envelope_byte_mismatch_is_distinct_and_no_leaf_is_repaired(bool wrongEnvelope)
    {
        Directory.CreateDirectory(Slot);
        byte[] selectedMsi = wrongEnvelope ? Package : [17, 18, 19, 99];
        byte[] selectedEnvelope = wrongEnvelope ? [21, 22, 99] : Envelope;
        await File.WriteAllBytesAsync(Msi, selectedMsi);
        await File.WriteAllBytesAsync(EnvelopePath, selectedEnvelope);

        Assert.Equal(wrongEnvelope ? StagedMsiReviewState.EnvelopeMismatch : StagedMsiReviewState.PackageMismatch, await Observe());
        Assert.Equal(selectedMsi, await File.ReadAllBytesAsync(Msi));
        Assert.Equal(selectedEnvelope, await File.ReadAllBytesAsync(EnvelopePath));
    }

    [Fact]
    public async Task Different_envelope_and_abandoned_pending_files_do_not_count_as_the_reviewed_envelope()
    {
        Directory.CreateDirectory(Slot);
        await File.WriteAllBytesAsync(Msi, Package);
        await File.WriteAllBytesAsync(Path.Combine(Slot, "envelope-" + Digest([1, 2, 3]) + ".json"), [1, 2, 3]);
        await File.WriteAllBytesAsync(Path.Combine(Slot, ".pending-previous.msi"), Package);
        Assert.Equal(StagedMsiReviewState.VerifiedMsiOnly, await Observe());
        Assert.Equal(3, Directory.GetFiles(Slot).Length);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Unable_to_attest_directory_or_exact_leaf_is_not_clean_absence(bool blockedDirectory)
    {
        if (blockedDirectory)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Slot)!);
            await File.WriteAllBytesAsync(Slot, [47]);
        }
        else
        {
            Directory.CreateDirectory(Slot);
            Directory.CreateDirectory(EnvelopePath);
        }
        Assert.Equal(StagedMsiReviewState.Unconfirmed, await Observe());
        Assert.Equal(blockedDirectory, File.Exists(Slot));
        Assert.Equal(!blockedDirectory, Directory.Exists(EnvelopePath));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Held_scope_does_not_upgrade_stale_absence_or_unconfirmed_reopen(bool appears)
    {
        Directory.CreateDirectory(Slot);
        await File.WriteAllBytesAsync(Msi, Package);
        await File.WriteAllBytesAsync(EnvelopePath, Envelope);
        int envelopeVisits = 0;
        var state = await AppUpdateClient.ObserveHeldStagedFilesAsync(Open, "msi", "envelope", _manifest, Envelope, default);
        Assert.Equal(StagedMsiReviewState.Unconfirmed, state);
        Assert.Equal(2, envelopeVisits);

        FileStream? Open(string name, CancellationToken _)
        {
            if (name == "msi") return File.OpenRead(Msi);
            if (++envelopeVisits == 1) return null;
            if (appears) return File.OpenRead(EnvelopePath);
            throw new UnauthorizedAccessException("Synthetic inability to attest the leaf.");
        }
    }

    [Theory]
    [InlineData("size", "PackageMismatch")]
    [InlineData("digest", "PackageMismatch")]
    [InlineData("read-failure", "Unconfirmed")]
    [InlineData("unexpected-eof", "Unconfirmed")]
    [InlineData("size-changed", "Unconfirmed")]
    [InlineData("invalid-expected-length", "Unconfirmed")]
    [InlineData("invalid-expected-digest", "Unconfirmed")]
    public async Task Held_cache_only_reports_a_positive_byte_mismatch(string scenario, string expected)
    {
        Directory.CreateDirectory(Slot);
        byte[] existing = scenario == "size" ? [17, 18, 19] : scenario == "digest" ? [17, 18, 19, 99] : Package;
        await File.WriteAllBytesAsync(Msi, existing);
        await File.WriteAllBytesAsync(EnvelopePath, Envelope);
        var manifest = new SignedAppUpdateManifest
        {
            Version = _manifest.Version,
            PackageSizeBytes = scenario == "invalid-expected-length" ? 0 : _manifest.PackageSizeBytes,
            PackageSha256 = scenario == "invalid-expected-digest" ? "unavailable" : _manifest.PackageSha256
        };

        Assert.Equal(Enum.Parse<StagedMsiReviewState>(expected),
            await AppUpdateClient.ObserveHeldStagedFilesAsync((name, _) => name == "msi"
                ? new UnconfirmedFileRead(Msi, scenario) : File.OpenRead(EnvelopePath),
                "msi", "envelope", manifest, Envelope, default));
        if (scenario is "size" or "digest")
        {
            // The read-only result is not a new spelling for a verified package:
            // the existing installer-side byte verifier still rejects the same held bytes.
            await using var exact = File.OpenRead(Msi);
            var rejected = await Assert.ThrowsAsync<InvalidDataException>(() =>
                MsiAppUpdatePackage.VerifyHeldPackageAsync(exact, manifest, default));
            Assert.Contains(scenario == "size" ? "size does not match" : "SHA-256 does not match", rejected.Message);
        }
        Assert.Equal(existing, await File.ReadAllBytesAsync(Msi));
        Assert.Equal(Envelope, await File.ReadAllBytesAsync(EnvelopePath));
    }

    [Theory]
    [InlineData("different", "EnvelopeMismatch")]
    [InlineData("short-file", "Unconfirmed")]
    [InlineData("read-failure", "Unconfirmed")]
    [InlineData("unexpected-eof", "Unconfirmed")]
    [InlineData("size-changed", "Unconfirmed")]
    public async Task Held_envelope_mismatch_requires_complete_stable_exact_frame_and_does_not_read_msi(
        string scenario, string expectedState)
    {
        Directory.CreateDirectory(Slot);
        byte[] existing = scenario == "short-file" ? [21, 22] : [21, 22, 99];
        await File.WriteAllBytesAsync(Msi, Package);
        await File.WriteAllBytesAsync(EnvelopePath, existing);
        Assert.Equal(Enum.Parse<StagedMsiReviewState>(expectedState),
            await AppUpdateClient.ObserveHeldStagedFilesAsync((name, _) => name == "msi"
                ? new UnconfirmedFileRead(Msi, "read-failure") : new UnconfirmedFileRead(EnvelopePath, scenario),
                "msi", "envelope", _manifest, Envelope, default));
        Assert.Equal(Package, await File.ReadAllBytesAsync(Msi));
        Assert.Equal(existing, await File.ReadAllBytesAsync(EnvelopePath));
    }

    private sealed class UnconfirmedFileRead(string path, string scenario)
        : FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read)
    {
        private int _lengthReads;
        public override long Length => scenario == "size-changed" && ++_lengthReads == 1 ? base.Length + 1 : base.Length;
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) => scenario switch
        {
            "unexpected-eof" => ValueTask.FromResult(0),
            "read-failure" => ValueTask.FromException<int>(new IOException("fixture read refused")),
            _ => base.ReadAsync(buffer, ct)
        };
    }

    [Fact]
    public async Task Cancellation_while_hashing_the_held_exact_file_is_never_certified()
    {
        Directory.CreateDirectory(Slot);
        await File.WriteAllBytesAsync(Msi, Package);
        await File.WriteAllBytesAsync(EnvelopePath, Envelope);
        using var cancel = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<StagedMsiReviewState> read = AppUpdateClient.ObserveHeldStagedFilesAsync(
            (name, _) => name == "msi" ? new InterruptedRead(Msi, entered) : File.OpenRead(EnvelopePath),
            "msi", "envelope", _manifest, Envelope, cancel.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read);
        Assert.Equal(Package, await File.ReadAllBytesAsync(Msi));
        Assert.Equal(Envelope, await File.ReadAllBytesAsync(EnvelopePath));
    }

    private sealed class InterruptedRead(string path, TaskCompletionSource entered)
        : FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read)
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            entered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            throw new InvalidOperationException("The read is a cancellation test.");
        }
    }

    private Task<StagedMsiReviewState> Observe() => AppUpdateClient.ObserveStagedFilesAsync(Root, _manifest, Envelope, default);
    public void Dispose() => _fixture.Delete(recursive: true);
}
