using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using PaRuX.Contracts;
using PaRuX.Server.Orchestration.Gaming;
using PaRuX.Server.Orchestration.Gaming.Downloads;
using PaRuX.Server.Orchestration.Gaming.Playnite;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CriticalBranchCoverageWave5GamingAndLoopTests : IDisposable
{
    private readonly string _root;

    public CriticalBranchCoverageWave5GamingAndLoopTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "parux-wave5-gam-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    [Fact]
    public async Task PortableGameInstallService_and_Journal_cover_remaining_validation_and_corrupt_states()
    {
        string root = Path.Combine(_root, "portable");
        var library = new ManualGameLibrary(Path.Combine(_root, "lib.json"));
        bool gaming = true;
        var svc = new PortableGameInstallService(library, () => gaming, () => CancellationToken.None, root, TimeSpan.FromMilliseconds(50));

        // ReviewInterruptedInstalls & InstallAsync while gaming == true
        Assert.Throws<InvalidOperationException>(() => svc.ReviewInterruptedInstalls(CancellationToken.None));
        string dummyZip = Path.Combine(_root, "g.zip");
        using (var zip = ZipFile.Open(dummyZip, ZipArchiveMode.Create))
        {
            var e = zip.CreateEntry("bin/game.exe");
            using var w = new StreamWriter(e.Open(), Encoding.UTF8);
            w.Write("MZ");
        }
        string sha = Convert.ToHexStringLower(SHA256.HashData(await File.ReadAllBytesAsync(dummyZip)));
        await Assert.ThrowsAsync<OperationCanceledException>(() => svc.InstallAsync(dummyZip, sha, "bin/game.exe", "Game", CancellationToken.None));

        gaming = false;
        // Bad relative exe / bad title
        Assert.False(PortableGameInstallService.ValidPortableEntryPoint(""));
        await Assert.ThrowsAsync<ArgumentException>(() => svc.InstallAsync(dummyZip, sha, "bin/game.exe", "   ", CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => svc.InstallAsync(dummyZip, sha, "../bad.exe", "Game", CancellationToken.None));

        // Symlink entry in zip (ExternalAttributes 0xA000 << 16)
        string symZip = Path.Combine(_root, "sym.zip");
        using (var zip = ZipFile.Open(symZip, ZipArchiveMode.Create))
        {
            var e = zip.CreateEntry("bin/game.exe");
            e.ExternalAttributes = 0xA000 << 16;
            using var w = new StreamWriter(e.Open(), Encoding.UTF8);
            w.Write("target");
        }
        string symSha = Convert.ToHexStringLower(SHA256.HashData(await File.ReadAllBytesAsync(symZip)));
        await Assert.ThrowsAsync<InvalidDataException>(() => svc.InstallAsync(symZip, symSha, "bin/game.exe", "Game", CancellationToken.None));

        // Missing exe in zip -> InvalidDataException
        string noExeZip = Path.Combine(_root, "noexe.zip");
        using (var zip = ZipFile.Open(noExeZip, ZipArchiveMode.Create))
        {
            var e = zip.CreateEntry("readme.txt");
            using var w = new StreamWriter(e.Open(), Encoding.UTF8);
            w.Write("hi");
        }
        string noExeSha = Convert.ToHexStringLower(SHA256.HashData(await File.ReadAllBytesAsync(noExeZip)));
        await Assert.ThrowsAsync<InvalidDataException>(() => svc.InstallAsync(noExeZip, noExeSha, "bin/game.exe", "Game", CancellationToken.None));

        // UNC root rejection in PortableGameInstallIntentJournal
        Assert.Throws<InvalidDataException>(() =>
            PortableGameInstallIntentJournal.Prepare(@"\\server\share\root", Guid.NewGuid(), sha, 10, "bin/game.exe", CancellationToken.None));

        // Journal edge cases: Guid.Empty, relative root, volume root, "null" JSON, oversized record > 4096 bytes
        string jRoot = Path.Combine(_root, "jroot");
        Directory.CreateDirectory(jRoot);
        Assert.Throws<InvalidDataException>(() =>
            PortableGameInstallIntentJournal.Prepare(jRoot, Guid.Empty, sha, 10, "bin/game.exe", CancellationToken.None));
        Assert.Throws<InvalidDataException>(() =>
            PortableGameInstallIntentJournal.Prepare("relative-dir", Guid.NewGuid(), sha, 10, "bin/game.exe", CancellationToken.None));
        if (OperatingSystem.IsWindows())
        {
            Assert.Throws<InvalidDataException>(() =>
                PortableGameInstallIntentJournal.Prepare(@"C:\", Guid.NewGuid(), sha, 10, "bin/game.exe", CancellationToken.None));
        }

        Guid opId = Guid.NewGuid();
        _ = PortableGameInstallIntentJournal.Prepare(jRoot, opId, sha, 10, "bin/game.exe", CancellationToken.None);
        string jDir = Path.Combine(jRoot, ".parux-portable-intents");
        string prepPath = Path.Combine(jDir, opId.ToString("N") + ".prepared.json");

        // "null" JSON -> UnknownPreserve
        await File.WriteAllTextAsync(prepPath, "null");
        var revNull = PortableGameInstallIntentJournal.Review(jRoot, () => [], CancellationToken.None);
        Assert.Single(revNull.Entries);
        Assert.Equal("UnknownPreserve", revNull.Entries[0].State);

        // Oversized > 4096 bytes -> UnknownPreserve
        await File.WriteAllTextAsync(prepPath, new string(' ', 4100));
        var revBig = PortableGameInstallIntentJournal.Review(jRoot, () => [], CancellationToken.None);
        Assert.Single(revBig.Entries);
        Assert.Equal("UnknownPreserve", revBig.Entries[0].State);
    }

    [Fact]
    public async Task PlayniteThemeArchive_covers_segments_yaml_quotes_and_zip_limits()
    {
        Assert.False(PlayniteThemeArchive.IsSafeEntryName("./a.txt"));
        Assert.False(PlayniteThemeArchive.IsSafeEntryName("a/../b.txt"));
        Assert.False(PlayniteThemeArchive.IsSafeEntryName("dir./file.txt"));
        Assert.False(PlayniteThemeArchive.IsSafeEntryName("dir /file.txt"));

        // Unclosed quote & single-char quote -> null
        Assert.Null(PlayniteThemeArchive.ParseThemeYaml("Id: \"abc\nName: N\nMode: Fullscreen"));
        Assert.Null(PlayniteThemeArchive.ParseThemeYaml("Id: \"\nName: N\nMode: Fullscreen"));
        Assert.NotNull(PlayniteThemeArchive.ParseThemeYaml("Id: 'abc'\nName: \"Aniki ReMake\"\nMode: Fullscreen"));

        // Empty theme.yaml (0 bytes) -> error
        string emptyYamlZip = Path.Combine(_root, "empty-yaml.zip");
        using (var zip = ZipFile.Open(emptyYamlZip, ZipArchiveMode.Create))
        {
            zip.CreateEntry("subdir/");
            zip.CreateEntry("theme.yaml");
        }
        using (var fs = File.OpenRead(emptyYamlZip))
        using (var zip = new ZipArchive(fs, ZipArchiveMode.Read))
        {
            var (_, err) = await PlayniteThemeArchive.ValidateAsync(zip, CancellationToken.None);
            Assert.NotNull(err);
        }
    }

    [Fact]
    public async Task GameDownloadManager_covers_inspect_retry_history_and_enqueue_rejections()
    {
        string historyPath = Path.Combine(_root, "history.json");
        // Non-array JSON history -> gracefully ignored
        await File.WriteAllTextAsync(historyPath, "{\"not\":\"an-array\"}");

        bool gaming = true;
        using var http = new HttpClient();
        var mgr = new GameDownloadManager(http, () => gaming, _ => 10L * 1024 * 1024 * 1024, historyPath, Array.Empty<TimeSpan>());

        // Enqueue invalid URI / empty-host URI
        await Assert.ThrowsAsync<GameDownloadException>(() =>
            Task.FromResult(mgr.Enqueue(new GameDownloadRequest("http:///path", _root, "a.bin"))));

        // InspectCompletedAsync while gaming == true -> InvalidOperationException
        var inspector = new GameInstallerInspectionService(() => gaming);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            mgr.InspectCompletedAsync("missing", inspector, CancellationToken.None));

        // RetryPortableInstallAsync -> missing job & null portableInstaller
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            mgr.RetryPortableInstallAsync("missing", CancellationToken.None));

        // HashFileAsync while gaming == true
        string sample = Path.Combine(_root, "sample.bin");
        await File.WriteAllBytesAsync(sample, [1, 2, 3]);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            GameDownloadManager.HashFileAsync(sample, () => true, CancellationToken.None));

        // History file > 4 MB -> skipped cleanly
        string bigHistory = Path.Combine(_root, "big-history.json");
        using (var fs = File.Create(bigHistory))
        {
            fs.SetLength(4 * 1024 * 1024 + 10);
        }
        using var mgr2 = new GameDownloadManager(http, () => false, _ => 10L * 1024 * 1024 * 1024, bigHistory, Array.Empty<TimeSpan>());
        Assert.Empty(mgr2.List());

        mgr.Dispose();
    }

    [Fact]
    public async Task StreamingMcpToolLoop_covers_error_chunks_usage_only_invalid_index_and_empty_rounds()
    {
        var tools = new JsonArray
        {
            new JsonObject
            {
                ["type"] = "function",
                ["function"] = new JsonObject
                {
                    ["name"] = "echo",
                    ["parameters"] = new JsonObject { ["type"] = "object" }
                }
            }
        };

        // 1. SSE with usage-only chunk, error chunk -> Errored = true
        var frames1 = new List<string>();
        var loopError = new StreamingMcpToolLoop(
            new JsonObject { ["messages"] = new JsonArray() },
            tools,
            (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    "data: {\"usage\":{\"prompt_tokens\":3,\"completion_tokens\":1}}\n\n" +
                    "data: {\"error\":{\"message\":\"boom\"}}\n\n",
                    Encoding.UTF8, "text/event-stream")
            }),
            (_, _, _) => Task.FromResult("ok"),
            (f, _) => { frames1.Add(f); return Task.CompletedTask; },
            maxCallsPerRound: 2,
            maxCallsPerTurn: 10,
            maxToolResultCharactersPerTurn: 1000);
        using var firstErr = await loopError.OpenFirstAsync(CancellationToken.None);
        Assert.NotNull(firstErr);
        Assert.False(await loopError.RunAsync(firstErr!, CancellationToken.None));
        Assert.Contains(frames1, f => f.Contains("\"error\"", StringComparison.Ordinal));

        // 2. SSE with negative tool index -> Failed = true
        var frames2 = new List<string>();
        var loopBadIdx = new StreamingMcpToolLoop(
            new JsonObject { ["messages"] = new JsonArray() },
            (JsonArray)tools.DeepClone(),
            (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    "data: {\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":-1,\"id\":\"c1\",\"function\":{\"name\":\"echo\",\"arguments\":\"{}\"}}]}}]}\n\n",
                    Encoding.UTF8, "text/event-stream")
            }),
            (_, _, _) => Task.FromResult("ok"),
            (f, _) => { frames2.Add(f); return Task.CompletedTask; },
            maxCallsPerRound: 2,
            maxCallsPerTurn: 10,
            maxToolResultCharactersPerTurn: 1000);
        using var firstBad = await loopBadIdx.OpenFirstAsync(CancellationToken.None);
        Assert.NotNull(firstBad);
        Assert.False(await loopBadIdx.RunAsync(firstBad!, CancellationToken.None));
    }
}
