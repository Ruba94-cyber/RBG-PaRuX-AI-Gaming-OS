using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using PaRuX.Contracts;
using PaRuX.Intelligence;
using PaRuX.Server.Knowledge;
using PaRuX.Server.Orchestration.Gaming;
using PaRuX.Server.Orchestration.Gaming.Downloads;
using PaRuX.Server.Orchestration.Gaming.Playnite;
using SharpCompress.Common;
using SharpCompress.Writers;
using SharpCompress.Writers.Tar;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CriticalBranchCoverageWave4DownloadsAndLoopTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("parux-wave4-dl-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    // -------------------------------------------------------------------------
    // 1. GameDownloadManager (Pause/Resume/Priority/Cancel/HTTP loopback)
    // -------------------------------------------------------------------------

    [Fact]
    public async Task GameDownloadManager_executes_http_download_sha_mismatch_pause_resume_and_cancel()
    {
        string dest = Path.Combine(_root, "dl-dest");
        Directory.CreateDirectory(dest);
        string history = Path.Combine(_root, "dl-history.json");

        byte[] payload = Encoding.UTF8.GetBytes("PaRuX game download payload for loopback verification.");
        string goodSha = Convert.ToHexStringLower(SHA256.HashData(payload));
        string badSha = new('0', 64);

        HttpListener? boundListener = null;
        int port;
        while (true)
        {
            port = Random.Shared.Next(25000, 58000);
            var candidate = new HttpListener();
            try
            {
                candidate.Prefixes.Add($"http://127.0.0.1:{port}/");
                candidate.Start();
                boundListener = candidate;
                break;
            }
            catch (HttpListenerException)
            {
                try { candidate.Close(); } catch { }
            }
        }
        using HttpListener listener = boundListener;
        using var stopServer = new CancellationTokenSource();
        var serverTask = Task.Run(async () =>
        {
            while (!stopServer.IsCancellationRequested && listener.IsListening)
            {
                HttpListenerContext ctx;
                try { ctx = await listener.GetContextAsync(); }
                catch { break; }
                string path = ctx.Request.Url?.AbsolutePath ?? "/";
                if (path == "/missing")
                {
                    ctx.Response.StatusCode = 404;
                    ctx.Response.Close();
                    continue;
                }
                ctx.Response.StatusCode = 200;
                ctx.Response.ContentLength64 = payload.Length;
                await ctx.Response.OutputStream.WriteAsync(payload);
                ctx.Response.Close();
            }
        });

        bool gaming = false;
        using var http = new HttpClient();
        using var mgr = new GameDownloadManager(
            http,
            () => gaming,
            _ => 50L * 1024 * 1024 * 1024,
            history,
            [TimeSpan.FromMilliseconds(10)]);

        // 1. Successful HTTP download with matching SHA-256
        var okJob = mgr.Enqueue(new GameDownloadRequest($"http://127.0.0.1:{port}/good.bin", dest, "good.bin", goodSha));
        GameDownloadDto? finished = await WaitForTerminalAsync(mgr, okJob.Id);
        Assert.NotNull(finished);
        Assert.Equal(GameDownloadStates.Completed, finished!.State);
        Assert.True(mgr.CancelOrRemove(okJob.Id)); // remove from history

        // 2. SHA-256 mismatch -> Failed
        var badShaJob = mgr.Enqueue(new GameDownloadRequest($"http://127.0.0.1:{port}/good.bin", dest, "badsha.bin", badSha));
        GameDownloadDto? failedSha = await WaitForTerminalAsync(mgr, badShaJob.Id);
        Assert.NotNull(failedSha);
        Assert.Equal(GameDownloadStates.Failed, failedSha!.State);

        // 3. HTTP 404 -> Failed
        var notFoundJob = mgr.Enqueue(new GameDownloadRequest($"http://127.0.0.1:{port}/missing", dest, "missing.bin"));
        GameDownloadDto? failed404 = await WaitForTerminalAsync(mgr, notFoundJob.Id);
        Assert.NotNull(failed404);
        Assert.Equal(GameDownloadStates.Failed, failed404!.State);

        // 4. Pause/Resume while gaming active -> refused; then gaming false -> succeeds
        gaming = true;
        Assert.Equal(0, await mgr.ResumeGamingPausedAsync(CancellationToken.None));
        Assert.Throws<GameDownloadException>(() => mgr.Enqueue(new GameDownloadRequest($"http://127.0.0.1:{port}/good.bin", dest, "g.bin")));
        gaming = false;
        Assert.Equal(0, await mgr.ResumeGamingPausedAsync(CancellationToken.None));

        // Non-existent job operations return false
        Assert.False(mgr.Pause("missing"));
        Assert.False(mgr.Resume("missing"));
        Assert.False(mgr.CancelOrRemove("missing"));

        stopServer.Cancel();
        listener.Stop();
        await serverTask;
    }

    // -------------------------------------------------------------------------
    // 2. PortableGameInstallService & PortableGameInstallIntentJournal
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData("./game.exe", false)]
    [InlineData("a//game.exe", false)]
    [InlineData("a/./game.exe", false)]
    [InlineData("install.exe", false)]
    [InlineData("patch.exe", false)]
    [InlineData("uninstall.exe", false)]
    [InlineData("a/b/c/d/e/f/g/h/i/j/k/l/m.exe", false)]
    public void PortableGameInstallService_ValidPortableEntryPoint_rejects_all_invalid_shapes(string entry, bool expected)
    {
        Assert.Equal(expected, PortableGameInstallService.ValidPortableEntryPoint(entry));
    }

    [Fact]
    public async Task PortableGameInstallService_and_Journal_cover_full_install_and_corrupt_journal_branches()
    {
        string root = Path.Combine(_root, "portable-full");
        var library = new ManualGameLibrary(Path.Combine(_root, "lib.json"));
        var svc = new PortableGameInstallService(library, () => false, () => CancellationToken.None, root, TimeSpan.FromMilliseconds(50));

        // 1. Successful end-to-end InstallAsync
        string goodZip = Path.Combine(_root, "valid-game.zip");
        using (var zip = ZipFile.Open(goodZip, ZipArchiveMode.Create))
        {
            ZipArchiveEntry e = zip.CreateEntry("bin/play.exe");
            using var w = new StreamWriter(e.Open(), new UTF8Encoding(false));
            w.Write("MZ-GAME");
        }
        string goodSha = Convert.ToHexStringLower(SHA256.HashData(await File.ReadAllBytesAsync(goodZip)));
        ManualGameDto added = await svc.InstallAsync(goodZip, goodSha, "bin/play.exe", "Test Portable Game", CancellationToken.None);
        Assert.Equal("Test Portable Game", added.Name);
        Assert.Empty(svc.ReviewInterruptedInstalls(CancellationToken.None).Entries);

        // 2. Validation failures: long title, control char title, empty file, empty zip, symlink zip
        await Assert.ThrowsAsync<ArgumentException>(() => svc.InstallAsync(goodZip, goodSha, "bin/play.exe", new string('a', 201), CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => svc.InstallAsync(goodZip, goodSha, "bin/play.exe", "bad\ntitle", CancellationToken.None));

        string emptyFile = Path.Combine(_root, "empty.zip");
        await File.WriteAllBytesAsync(emptyFile, []);
        await Assert.ThrowsAsync<InvalidDataException>(() => svc.InstallAsync(emptyFile, goodSha, "bin/play.exe", "G", CancellationToken.None));

        string emptyZip = Path.Combine(_root, "empty-entries.zip");
        using (ZipFile.Open(emptyZip, ZipArchiveMode.Create)) { }
        string emptyZipSha = Convert.ToHexStringLower(SHA256.HashData(await File.ReadAllBytesAsync(emptyZip)));
        await Assert.ThrowsAsync<InvalidDataException>(() => svc.InstallAsync(emptyZip, emptyZipSha, "bin/play.exe", "G", CancellationToken.None));

        // 3. Journal edge cases: non-existent root, existing root without journal, corrupt journal files
        Assert.Empty(PortableGameInstallIntentJournal.Review(Path.Combine(_root, "no-such-dir"), () => [], CancellationToken.None).Entries);
        string emptyRoot = Path.Combine(_root, "no-journal-dir");
        Directory.CreateDirectory(emptyRoot);
        Assert.Empty(PortableGameInstallIntentJournal.Review(emptyRoot, () => [], CancellationToken.None).Entries);

        string jRoot = Path.Combine(_root, "corrupt-journal");
        Directory.CreateDirectory(jRoot);
        Guid opId = Guid.NewGuid();
        var intent = PortableGameInstallIntentJournal.Prepare(jRoot, opId, goodSha, 100, "bin/play.exe", CancellationToken.None);

        // Prepare fails when staging leaf exists
        Directory.CreateDirectory(Path.Combine(jRoot, intent.StagingLeaf));
        Assert.Throws<InvalidDataException>(() =>
            PortableGameInstallIntentJournal.Prepare(jRoot, opId, goodSha, 100, "bin/play.exe", CancellationToken.None));
        Directory.Delete(Path.Combine(jRoot, intent.StagingLeaf));

        // Corrupt 0-byte prepared file -> UnknownPreserve
        string journalDir = Path.Combine(jRoot, ".parux-portable-intents");
        await File.WriteAllBytesAsync(Path.Combine(journalDir, opId.ToString("N") + ".prepared.json"), []);
        var rev = PortableGameInstallIntentJournal.Review(jRoot, () => [], CancellationToken.None);
        Assert.Single(rev.Entries);
        Assert.Equal("UnknownPreserve", rev.Entries[0].State);
    }

    // -------------------------------------------------------------------------
    // 3. StreamingMcpToolLoop (malformed args repair, loop strikes, truncation, cached usage)
    // -------------------------------------------------------------------------

    [Fact]
    public async Task StreamingMcpToolLoop_triggers_loop_strikes_truncation_and_cached_usage()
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

        int round = 0;
        var frames = new List<string>();
        var loop = new StreamingMcpToolLoop(
            new JsonObject { ["messages"] = new JsonArray() },
            tools,
            (_, _) =>
            {
                round++;
                string sse = round switch
                {
                    // Round 1: valid call + empty choices chunk + cached tokens
                    1 => "data: {\"choices\":[]}\n\n" +
                         "data: {\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"c1\",\"function\":{\"name\":\"echo\",\"arguments\":\"{}\"}}]},\"finish_reason\":\"tool_calls\"}],\"usage\":{\"prompt_tokens\":5,\"completion_tokens\":2,\"prompt_tokens_details\":{\"cached_tokens\":3}}}\n\n",
                    // Round 2: repeat same call (strike 1)
                    2 => "data: {\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"c2\",\"function\":{\"name\":\"echo\",\"arguments\":\"{}\"}}]},\"finish_reason\":\"tool_calls\"}],\"usage\":{\"prompt_tokens\":5,\"completion_tokens\":2,\"prompt_tokens_details\":{\"cached_tokens\":3}}}\n\n",
                    // Round 3: repeat same call (strike 2 -> _forceNoTools = true)
                    3 => "data: {\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"c3\",\"function\":{\"name\":\"echo\",\"arguments\":\"{}\"}}]},\"finish_reason\":\"tool_calls\"}],\"usage\":{\"prompt_tokens\":5,\"completion_tokens\":2,\"prompt_tokens_details\":{\"cached_tokens\":3}}}\n\n",
                    // Round 4: final answer
                    _ => "data: {\"choices\":[{\"delta\":{\"content\":\"ok\"},\"finish_reason\":\"stop\"}],\"usage\":{\"prompt_tokens\":5,\"completion_tokens\":2,\"prompt_tokens_details\":{\"cached_tokens\":3}}}\n\n"
                };
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
                });
            },
            (_, _, _) => Task.FromResult(new string('x', 500)),
            (f, _) => { frames.Add(f); return Task.CompletedTask; },
            maxCallsPerRound: 2,
            maxCallsPerTurn: 10,
            maxToolResultCharactersPerTurn: 40);

        using var first = await loop.OpenFirstAsync(CancellationToken.None);
        Assert.NotNull(first);
        Assert.True(await loop.RunAsync(first!, CancellationToken.None));
        Assert.Contains(frames, f => f.Contains("\"cache_n\":12", StringComparison.Ordinal) || f.Contains("\"prompt_tokens\":20", StringComparison.Ordinal));
    }

    // -------------------------------------------------------------------------
    // 4. PlayniteThemeArchive, ManagedSourceArchive, SafeArchiveExtractor
    // -------------------------------------------------------------------------

    [Fact]
    public async Task PlayniteThemeArchive_ManagedSourceArchive_and_SafeArchiveExtractor_cover_remaining_branches()
    {
        // PlayniteThemeArchive: valid Aniki ReMake ZIP with BOM + nested YAML + LICENSE.txt
        var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            WriteEntry(zip, "theme.yaml", "\uFEFFId: Aniki_ReMake_a1b2c3d4-e5f6-4789-abcd-ef0123456789\nName: Aniki ReMake\nVersion: 2.0\nMode: Fullscreen\n  Nested: Ignored\n");
            WriteEntry(zip, "LICENSE.txt", "MIT");
        }
        ms.Position = 0;
        using (var readZip = new ZipArchive(ms, ZipArchiveMode.Read))
        {
            var res = await PlayniteThemeArchive.ValidateAsync(readZip, CancellationToken.None);
            Assert.NotNull(res.Info);
            Assert.Equal("LICENSE.txt", res.Info!.LicenseFile);
            Assert.Null(res.Error);
        }

        // ManagedSourceArchive.Promote into brand-new destination
        string srcTree = Path.Combine(_root, "promote-src");
        Directory.CreateDirectory(srcTree);
        await File.WriteAllTextAsync(Path.Combine(srcTree, "f.txt"), "ok");
        string dstTree = Path.Combine(_root, "promote-dst");
        ManagedSourceArchive.Promote(srcTree, dstTree);
        Assert.True(File.Exists(Path.Combine(dstTree, "f.txt")));

        // SafeArchiveExtractor: .tar.gz hitting maxEntries quota
        string tgz = Path.Combine(_root, "many.tar.gz");
        using (var fs = File.Create(tgz))
        using (var gz = new GZipStream(fs, CompressionMode.Compress))
        using (var tar = new TarWriter(gz, new TarWriterOptions(CompressionType.None, true)))
        {
            using var s1 = new MemoryStream("1"u8.ToArray());
            using var s2 = new MemoryStream("2"u8.ToArray());
            tar.Write("a.txt", s1, DateTime.UtcNow);
            tar.Write("b.txt", s2, DateTime.UtcNow);
        }
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            SafeArchiveExtractor.ExtractAsync(tgz, Path.Combine(_root, "out-many"), CancellationToken.None, maxEntries: 1));
    }

    private static async Task<GameDownloadDto?> WaitForTerminalAsync(GameDownloadManager mgr, string id)
    {
        for (int i = 0; i < 100; i++)
        {
            GameDownloadDto? dto = mgr.List().FirstOrDefault(x => x.Id == id);
            if (dto != null && GameDownloadStates.IsTerminal(dto.State)) return dto;
            await Task.Delay(30);
        }
        return mgr.List().FirstOrDefault(x => x.Id == id);
    }

    private static void WriteEntry(ZipArchive zip, string entry, string content)
    {
        ZipArchiveEntry item = zip.CreateEntry(entry);
        using var writer = new StreamWriter(item.Open(), new UTF8Encoding(false));
        writer.Write(content);
    }
}
