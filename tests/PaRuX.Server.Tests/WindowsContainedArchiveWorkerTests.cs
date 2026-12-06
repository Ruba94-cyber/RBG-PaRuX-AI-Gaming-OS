using System.IO.Compression;
using System.Text;
using PaRuX.Server.Knowledge;
using SharpCompress.Writers.SevenZip;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class WindowsContainedArchiveWorkerTests
{
    [Fact]
    public async Task Contained_worker_extracts_real_7z_via_supervisor_and_preserves_member_coordinates()
    {
        if (!OperatingSystem.IsWindows()) return;

        byte[] archiveBytes = CreateTestSevenZip();
        var supervisor = new ArchiveWorkerSupervisor(TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(3));
        ArchiveWorkerSupervisorResult result = await supervisor.RunAsync(
            WindowsContainedArchiveWorkerLauncher.Shared,
            archiveBytes,
            CancellationToken.None);

        Assert.Equal(ArchiveWorkerSupervisorStatus.Published, result.Status);
        Assert.Equal(ArchiveWorkerStatus.Complete, result.WorkerStatus);
        Assert.Collection(result.Records,
            literal =>
            {
                Assert.Equal(new ArchiveWorkerMemberPath("notes.txt"), literal.MemberPath);
                Assert.Contains("Contained worker literal note.", literal.Text, StringComparison.Ordinal);
            },
            nested =>
            {
                Assert.Equal(new ArchiveWorkerMemberPath("inner.zip", "docs/report.txt"), nested.MemberPath);
                Assert.Contains("Contained worker nested note.", nested.Text, StringComparison.Ordinal);
            });
    }

    [Fact]
    public void Contained_worker_scrubs_parent_secrets_and_enforces_corporate_offline_env()
    {
        const string secretName = "PARUX_ARCHIVE_WORKER_TEST_SECRET";
        string? prior = Environment.GetEnvironmentVariable(secretName);
        Environment.SetEnvironmentVariable(secretName, "top-secret-value");
        try
        {
            Dictionary<string, string> env = WindowsContainedArchiveWorkerLauncher.BuildScrubbedEnvironmentMap();
            Assert.False(env.ContainsKey(secretName));
            Assert.False(env.ContainsKey("USERPROFILE"));
            Assert.False(env.ContainsKey("APPDATA"));
            Assert.Equal("1", env["PARUX_CORPORATE"]);
            Assert.Equal("1", env["PARUX_ARCHIVE_WORKER"]);
            Assert.Equal("0", env["DOTNET_EnableDiagnostics"]);
            Assert.Equal("1", env["DOTNET_CLI_TELEMETRY_OPTOUT"]);
        }
        finally
        {
            Environment.SetEnvironmentVariable(secretName, prior);
        }
    }

    [Fact]
    public async Task Contained_worker_rejects_launch_while_gaming_active()
    {
        if (!OperatingSystem.IsWindows()) return;

        using var scope = new GamingChildScope("archive-worker-test", () => true, null);
        using (GamingChildGate.UseForCurrentFlow(scope))
        {
            var handoff = new ArchiveWorkerHandoff(Guid.NewGuid(), CancellationToken.None);
            using var cleanupCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            ArchiveWorkerLaunchOutcome outcome = await WindowsContainedArchiveWorkerLauncher.Shared.LaunchAsync(
                Guid.NewGuid(),
                handoff,
                CancellationToken.None,
                cleanupCts.Token);

            Assert.Equal(ArchiveWorkerLaunchOutcome.RefusedCleanly, outcome);
        }
    }

    [Fact]
    public async Task Contained_worker_rejects_corrupt_non_7z_payload_cleanly()
    {
        if (!OperatingSystem.IsWindows()) return;

        byte[] corruptBytes = "NOT-A-7Z-ARCHIVE"u8.ToArray();
        var supervisor = new ArchiveWorkerSupervisor(TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(2));
        ArchiveWorkerSupervisorResult result = await supervisor.RunAsync(
            WindowsContainedArchiveWorkerLauncher.Shared,
            corruptBytes,
            CancellationToken.None);

        Assert.NotEqual(ArchiveWorkerSupervisorStatus.Published, result.Status);
        Assert.Empty(result.Records);
    }

    [Fact]
    public void ArchiveExtractor_extracts_7z_in_worker_helper_roundtrip()
    {
        byte[] archiveBytes = CreateTestSevenZip();
        ExtractedDocument doc = ArchiveExtractor.ExtractSevenZipBytesInWorker(archiveBytes, CancellationToken.None);

        Assert.Equal(DocumentTier.Structured, doc.Tier);
        Assert.Contains(doc.Segments, s => s.Text.Contains("Contained worker literal note.", StringComparison.Ordinal));
        Assert.Contains(doc.Segments, s => s.Text.Contains("Contained worker nested note.", StringComparison.Ordinal));
    }

    private static byte[] CreateTestSevenZip()
    {
        using MemoryStream nestedZip = new();
        using (var zip = new ZipArchive(nestedZip, ZipArchiveMode.Create, leaveOpen: true))
        using (var writer = new StreamWriter(zip.CreateEntry("docs/report.txt").Open(), Encoding.UTF8))
            writer.Write("Contained worker nested note.");

        using MemoryStream archive = new();
        using (var sz = new SevenZipWriter(archive, new SevenZipWriterOptions()))
        {
            using (var literal = new MemoryStream(Encoding.UTF8.GetBytes("Contained worker literal note.")))
                sz.Write("notes.txt", literal, DateTime.UtcNow);
            using (var inner = new MemoryStream(nestedZip.ToArray()))
                sz.Write("inner.zip", inner, DateTime.UtcNow);
        }
        return archive.ToArray();
    }
}
