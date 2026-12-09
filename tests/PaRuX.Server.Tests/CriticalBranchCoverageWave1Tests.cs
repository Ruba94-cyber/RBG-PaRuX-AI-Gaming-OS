using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using PaRuX.Contracts;
using PaRuX.Server.Knowledge;
using PaRuX.Server.Orchestration.Gaming;
using PaRuX.Server.Orchestration.Gaming.Downloads;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CriticalBranchCoverageWave1Tests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("parux-wave1-cov-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    // -------------------------------------------------------------------------
    // 1. ManagedSourceArchive
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData("", "repo", "0123456789abcdef0123456789abcdef01234567")]
    [InlineData("owner/bad", "repo", "0123456789abcdef0123456789abcdef01234567")]
    [InlineData("owner", "repo space", "0123456789abcdef0123456789abcdef01234567")]
    [InlineData("owner", "repo", "0123456789abcdef")]
    [InlineData("owner", "repo", "0123456789abcdef0123456789abcdef0123456z")]
    public async Task ManagedSourceArchive_rejects_invalid_identity(string owner, string repo, string sha)
    {
        string dest = Path.Combine(_root, "src-invalid");
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            ManagedSourceArchive.EnsureGithubCommitAsync(owner, repo, sha, dest, CancellationToken.None));
    }

    [Fact]
    public async Task ManagedSourceArchive_returns_early_when_destination_is_already_non_empty()
    {
        string dest = Path.Combine(_root, "existing-src");
        Directory.CreateDirectory(dest);
        await File.WriteAllTextAsync(Path.Combine(dest, "README.md"), "cached");

        await ManagedSourceArchive.EnsureGithubCommitAsync(
            "owner", "repo", "0123456789abcdef0123456789abcdef01234567", dest, CancellationToken.None);

        Assert.True(File.Exists(Path.Combine(dest, "README.md")));
    }

    [Fact]
    public async Task ManagedSourceArchive_rejects_root_destination_without_parent()
    {
        // Use a non-existent root drive letter so Directory.Exists is false and Path.GetDirectoryName returns null.
        string nonExistentRoot = OperatingSystem.IsWindows() ? @"Q:\" : "/";
        if (Directory.Exists(nonExistentRoot)) return;
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            ManagedSourceArchive.EnsureGithubCommitAsync(
                "owner", "repo", "0123456789abcdef0123456789abcdef01234567", nonExistentRoot, CancellationToken.None));
    }

    [Fact]
    public void ManagedSourceArchive_promote_replaces_existing_and_rolls_back_on_move_failure()
    {
        string newTree = Path.Combine(_root, "new-tree");
        string dest = Path.Combine(_root, "dest-tree");
        Directory.CreateDirectory(newTree);
        Directory.CreateDirectory(dest);
        File.WriteAllText(Path.Combine(newTree, "a.txt"), "new");
        File.WriteAllText(Path.Combine(dest, "old.txt"), "old");

        // Trigger rollback by deleting newTree inside the test hook after old is moved aside.
        Assert.Throws<DirectoryNotFoundException>(() =>
            ManagedSourceArchive.Promote(newTree, dest, () => Directory.Delete(newTree, recursive: true)));

        Assert.True(File.Exists(Path.Combine(dest, "old.txt")));

        // Now test clean promotion over existing destination.
        string newTree2 = Path.Combine(_root, "new-tree-2");
        Directory.CreateDirectory(newTree2);
        File.WriteAllText(Path.Combine(newTree2, "b.txt"), "fresh");
        ManagedSourceArchive.Promote(newTree2, dest);
        Assert.True(File.Exists(Path.Combine(dest, "b.txt")));
        Assert.False(File.Exists(Path.Combine(dest, "old.txt")));
    }

    // -------------------------------------------------------------------------
    // 2. SafeArchiveExtractor
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("   ", false)]
    [InlineData("a\nb.txt", false)]
    [InlineData("a/../b.txt", false)]
    [InlineData("dir /file.txt", false)]
    [InlineData("dir./file.txt", false)]
    [InlineData("CON.txt", false)]
    [InlineData("a//b.txt", false)]
    [InlineData("/abs/file.txt", false)]
    [InlineData("dir/sub/", true)]
    [InlineData("dir/file.txt", true)]
    public void SafeArchiveExtractor_validates_portable_entry_names(string? name, bool expected)
    {
        Assert.Equal(expected, SafeArchiveExtractor.IsSafePortableEntryName(name));
    }

    [Fact]
    public async Task SafeArchiveExtractor_enforces_argument_and_quota_bounds()
    {
        string zipPath = CreateZip("bounds.zip", ("a.txt", "hello"), ("b.txt", "world"));
        string dest = Path.Combine(_root, "extract-bounds");

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            SafeArchiveExtractor.ExtractAsync(zipPath, dest, CancellationToken.None, maxExtractedBytes: 0));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            SafeArchiveExtractor.ExtractAsync(zipPath, dest, CancellationToken.None, maxEntries: 0));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            SafeArchiveExtractor.ExtractAsync(zipPath, dest, CancellationToken.None, maxCompressionRatio: 0));

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            SafeArchiveExtractor.ExtractAsync(zipPath, dest, CancellationToken.None, maxEntries: 1));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            SafeArchiveExtractor.ExtractAsync(zipPath, dest, CancellationToken.None, maxExtractedBytes: 3));
    }

    [Fact]
    public async Task SafeArchiveExtractor_extracts_directories_skips_case_duplicates_and_honors_cancellation()
    {
        string zipPath = Path.Combine(_root, "dup.zip");
        using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            zip.CreateEntry("sub/");
            WriteEntry(zip, "sub/File.txt", "first");
            WriteEntry(zip, "sub/file.txt", "second");
        }

        string strictDest = Path.Combine(_root, "extract-strict");
        await Assert.ThrowsAsync<IOException>(() =>
            SafeArchiveExtractor.ExtractAsync(zipPath, strictDest, CancellationToken.None));

        string lenientDest = Path.Combine(_root, "extract-lenient");
        var skipped = new List<string>();
        await SafeArchiveExtractor.ExtractAsync(zipPath, lenientDest, CancellationToken.None, skippedEntries: skipped);
        Assert.Single(skipped);
        Assert.Equal("first", await File.ReadAllTextAsync(Path.Combine(lenientDest, "sub", "File.txt")));

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            SafeArchiveExtractor.ExtractAsync(zipPath, Path.Combine(_root, "extract-cancel"), cts.Token));
    }

    // -------------------------------------------------------------------------
    // 3. WindowsContainedArchiveWorkerLauncher
    // -------------------------------------------------------------------------

    [Fact]
    public void WindowsContainedArchiveWorkerLauncher_scrubs_environment_without_resolving_a_host()
    {
        Dictionary<string, string> env = WindowsContainedArchiveWorkerLauncher.BuildScrubbedEnvironmentMap();
        Assert.Equal("0", env["DOTNET_EnableDiagnostics"]);
        Assert.Equal("1", env["PARUX_CORPORATE"]);
        Assert.Equal("1", env["PARUX_ARCHIVE_WORKER"]);
        Assert.False(env.ContainsKey("OPENAI_API_KEY"));
    }

    [WindowsFact("The installed Windows archive worker command must be confirmed on a native Windows host.")]
    public void WindowsContainedArchiveWorkerLauncher_resolves_the_native_command()
    {
        Assert.True(WindowsContainedArchiveWorkerLauncher.TryResolveWorkerCommand(out string exe, out string args));
        Assert.True(File.Exists(exe));
        Assert.Contains("--archive-worker", args);
    }

    [Fact]
    public void Archive_worker_command_selection_quotes_the_dll_and_prefers_a_self_contained_host()
    {
        string baseDir = Path.Combine(_root, "staged worker");
        Directory.CreateDirectory(baseDir);
        string dll = Path.Combine(baseDir, "PaRuX.Server.dll");
        string selfContained = Path.Combine(baseDir, "PaRuX.Server.exe");
        string dotnet = Path.Combine(_root, "dotnet.exe");
        // These are inert fixtures for argument selection, never executables.
        File.WriteAllText(dll, "test marker");
        Assert.False(WindowsContainedArchiveWorkerLauncher.TryResolveWorkerCommand(baseDir, () => null,
            out string missingExe, out string missingArgs));
        Assert.Empty(missingExe);
        Assert.Empty(missingArgs);
        Assert.True(WindowsContainedArchiveWorkerLauncher.TryResolveWorkerCommand(baseDir, () => dotnet,
            out string argsHost, out string quotedArgs));
        Assert.Equal(dotnet, argsHost);
        Assert.Equal("\"" + dll + "\" --archive-worker", quotedArgs);

        File.WriteAllText(selfContained, "test marker");
        Assert.True(WindowsContainedArchiveWorkerLauncher.TryResolveWorkerCommand(baseDir,
            () => throw new InvalidOperationException("The standalone app does not search for dotnet."),
            out string localHost, out string localArgs));
        Assert.Equal(selfContained, localHost);
        Assert.Equal("--archive-worker", localArgs);
    }

    [Fact]
    public async Task WindowsContainedArchiveWorkerLauncher_honors_cancellation_and_gaming_guard()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var cancelledHandoff = new ArchiveWorkerHandoff(Guid.NewGuid(), cts.Token);
        using var cleanupCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        ArchiveWorkerLaunchOutcome cancelledOutcome = await WindowsContainedArchiveWorkerLauncher.Shared.LaunchAsync(
            Guid.NewGuid(), cancelledHandoff, cts.Token, cleanupCts.Token);
        Assert.Equal(ArchiveWorkerLaunchOutcome.RefusedCleanly, cancelledOutcome);

        using var scope = new GamingChildScope("wave1-gaming", () => true, null);
        using (GamingChildGate.UseForCurrentFlow(scope))
        {
            var gamingHandoff = new ArchiveWorkerHandoff(Guid.NewGuid(), CancellationToken.None);
            ArchiveWorkerLaunchOutcome gamingOutcome = await WindowsContainedArchiveWorkerLauncher.Shared.LaunchAsync(
                Guid.NewGuid(), gamingHandoff, CancellationToken.None, cleanupCts.Token);
            Assert.Equal(ArchiveWorkerLaunchOutcome.RefusedCleanly, gamingOutcome);
        }
    }

    // -------------------------------------------------------------------------
    // 4. PortableGameInstallIntentJournal
    // -------------------------------------------------------------------------

    [Fact]
    public void PortableGameInstallIntentJournal_validates_roots_records_and_completion()
    {
        string managed = Path.Combine(_root, "journal-root");
        Directory.CreateDirectory(managed);
        string validSha = new('a', 64);
        Guid id = Guid.NewGuid();

        Assert.False(PortableGameInstallIntentJournal.HasReviewJournal(managed));
        Assert.Throws<InvalidDataException>(() =>
            PortableGameInstallIntentJournal.Prepare("relative/path", id, validSha, 100, "game.exe", CancellationToken.None));
        Assert.Throws<InvalidDataException>(() =>
            PortableGameInstallIntentJournal.Prepare(@"\\server\share\root", id, validSha, 100, "game.exe", CancellationToken.None));
        Assert.Throws<InvalidDataException>(() =>
            PortableGameInstallIntentJournal.Prepare(Path.GetPathRoot(_root)!, id, validSha, 100, "game.exe", CancellationToken.None));
        Assert.Throws<InvalidDataException>(() =>
            PortableGameInstallIntentJournal.Prepare(managed, Guid.Empty, validSha, 100, "game.exe", CancellationToken.None));
        Assert.Throws<InvalidDataException>(() =>
            PortableGameInstallIntentJournal.Prepare(managed, id, "not-a-sha", 100, "game.exe", CancellationToken.None));
        Assert.Throws<InvalidDataException>(() =>
            PortableGameInstallIntentJournal.Prepare(managed, id, validSha, 0, "game.exe", CancellationToken.None));

        var intent = PortableGameInstallIntentJournal.Prepare(managed, id, validSha, 512, "bin/game.exe", CancellationToken.None);
        Assert.True(PortableGameInstallIntentJournal.HasReviewJournal(managed));

        var reviewBefore = PortableGameInstallIntentJournal.Review(managed, () => [], CancellationToken.None);
        Assert.Single(reviewBefore.Entries);
        Assert.Equal("PreparedNoFilesystemObserved", reviewBefore.Entries[0].State);

        // Complete fails when executable does not exist yet or libraryId is invalid.
        Assert.Throws<InvalidDataException>(() =>
            PortableGameInstallIntentJournal.Complete(managed, intent, "bad-id", CancellationToken.None));
        Assert.Throws<InvalidDataException>(() =>
            PortableGameInstallIntentJournal.Complete(managed, intent, Guid.NewGuid().ToString("N"), CancellationToken.None));

        string installedDir = Path.Combine(managed, intent.InstalledLeaf);
        Directory.CreateDirectory(Path.Combine(installedDir, "bin"));
        File.WriteAllText(Path.Combine(installedDir, "bin", "game.exe"), "mz");
        string libId = Guid.NewGuid().ToString("N");
        PortableGameInstallIntentJournal.Complete(managed, intent, libId, CancellationToken.None);

        var reviewAfter = PortableGameInstallIntentJournal.Review(managed, () => [], CancellationToken.None);
        Assert.Empty(reviewAfter.Entries);
    }

    // -------------------------------------------------------------------------
    // 5. PortableGameInstallService
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("C:\\game.exe", false)]
    [InlineData("/game.exe", false)]
    [InlineData("readme.txt", false)]
    [InlineData("setup.exe", false)]
    [InlineData("sub/../game.exe", false)]
    [InlineData("bin/game.exe", true)]
    public void PortableGameInstallService_validates_entry_points(string? entry, bool expected)
    {
        Assert.Equal(expected, PortableGameInstallService.ValidPortableEntryPoint(entry));
    }

    [Fact]
    public async Task PortableGameInstallService_handles_invalid_inputs_missing_exe_and_review()
    {
        string root = Path.Combine(_root, "portable-svc");
        var library = new ManualGameLibrary(Path.Combine(_root, "manual-games.json"));
        bool gaming = false;
        var svc = new PortableGameInstallService(library, () => gaming, () => CancellationToken.None, root,
            TimeSpan.FromMilliseconds(50));

        Assert.Empty(svc.ReviewInterruptedInstalls(CancellationToken.None).Entries);

        string zipPath = CreateZip("game.zip", ("bin/other.exe", "mz"));
        string sha = Convert.ToHexStringLower(SHA256.HashData(await File.ReadAllBytesAsync(zipPath)));

        await Assert.ThrowsAsync<ArgumentException>(() =>
            svc.InstallAsync(zipPath, "bad", "bin/game.exe", "My Game", CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            svc.InstallAsync(zipPath, sha, "setup.exe", "My Game", CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            svc.InstallAsync(zipPath, sha, "bin/game.exe", "   ", CancellationToken.None));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            svc.InstallAsync(Path.Combine(_root, "not-a-zip.rar"), sha, "bin/game.exe", "My Game", CancellationToken.None));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            svc.InstallAsync(zipPath, new string('0', 64), "bin/game.exe", "My Game", CancellationToken.None));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            svc.InstallAsync(zipPath, sha, "bin/game.exe", "My Game", CancellationToken.None));

        gaming = true;
        Assert.Throws<InvalidOperationException>(() => svc.ReviewInterruptedInstalls(CancellationToken.None));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            svc.InstallAsync(zipPath, sha, "bin/game.exe", "My Game", CancellationToken.None));
    }

    // -------------------------------------------------------------------------
    // 6. StreamingMcpToolLoop
    // -------------------------------------------------------------------------

    [Fact]
    public async Task StreamingMcpToolLoop_handles_failures_repeated_calls_and_usage_frames()
    {
        var tools = new JsonArray
        {
            new JsonObject
            {
                ["type"] = "function",
                ["function"] = new JsonObject
                {
                    ["name"] = "echo",
                    ["parameters"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["properties"] = new JsonObject
                        {
                            ["text"] = new JsonObject { ["type"] = "string" }
                        }
                    }
                }
            }
        };

        int round = 0;
        var frames = new List<string>();
        var payload = new JsonObject
        {
            ["messages"] = new JsonArray { new JsonObject { ["role"] = "user", ["content"] = "hi" } }
        };

        var loop = new StreamingMcpToolLoop(
            payload,
            tools,
            (_, _) =>
            {
                round++;
                string sse = round switch
                {
                    1 => ": keepalive\n\n" +
                         "data: {\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"c1\",\"function\":{\"name\":\"echo\",\"arguments\":\"{\\\"text\\\":\\\"a\\\"}\"}}]},\"finish_reason\":\"tool_calls\"}],\"usage\":{\"prompt_tokens\":10,\"completion_tokens\":5}}\n\n" +
                         "data: [DONE]\n\n",
                    2 => "data: {\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"c2\",\"function\":{\"name\":\"echo\",\"arguments\":\"{\\\"text\\\":\\\"a\\\"}\"}},{\"index\":1,\"id\":\"c3\",\"function\":{\"name\":\"missing_tool\",\"arguments\":\"{}\"}}]},\"finish_reason\":\"tool_calls\"}],\"usage\":{\"prompt_tokens\":3,\"completion_tokens\":1}}\n\n" +
                         "data: [DONE]\n\n",
                    _ => "data: {\"choices\":[{\"delta\":{\"content\":\"done\"},\"finish_reason\":\"stop\"}],\"usage\":{\"prompt_tokens\":4,\"completion_tokens\":2}}\n\n" +
                         "data: [DONE]\n\n"
                };
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
                });
            },
            (name, _, _) => Task.FromResult(name == "echo" ? "Tool reported an error: boom" : "ok"),
            (frame, _) => { frames.Add(frame); return Task.CompletedTask; },
            maxCallsPerRound: 4,
            maxCallsPerTurn: 8,
            maxToolResultCharactersPerTurn: 2048);

        using HttpResponseMessage? first = await loop.OpenFirstAsync(CancellationToken.None);
        Assert.NotNull(first);
        bool ok = await loop.RunAsync(first!, CancellationToken.None);
        Assert.True(ok);
        Assert.Contains(frames, f => f.Contains("\"prompt_tokens\":17", StringComparison.Ordinal));
        Assert.Contains(frames, f => f == "data: [DONE]\n\n");
    }

    [Fact]
    public async Task StreamingMcpToolLoop_handles_http_error_on_followup_round_and_route_change()
    {
        var tools = new JsonArray();
        var frames = new List<string>();
        int round = 0;
        var loop = new StreamingMcpToolLoop(
            new JsonObject { ["messages"] = new JsonArray() },
            tools,
            (_, _) =>
            {
                round++;
                if (round == 1)
                {
                    string sse = "data: {\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"c1\",\"function\":{\"name\":\"unknown\",\"arguments\":\"{}\"}}]},\"finish_reason\":\"tool_calls\"}]}\n\n";
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
                    });
                }
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadGateway)
                {
                    Content = new StringContent("upstream bad gateway", Encoding.UTF8, "text/plain")
                });
            },
            (_, _, _) => Task.FromResult("ok"),
            (frame, _) => { frames.Add(frame); return Task.CompletedTask; },
            maxCallsPerRound: 2,
            maxCallsPerTurn: 4,
            maxToolResultCharactersPerTurn: 1024);

        using HttpResponseMessage? first = await loop.OpenFirstAsync(CancellationToken.None);
        Assert.NotNull(first);
        bool ok = await loop.RunAsync(first!, CancellationToken.None);
        Assert.False(ok);
        Assert.Contains(frames, f => f.Contains("HTTP 502", StringComparison.Ordinal));
    }

    private string CreateZip(string name, params (string Entry, string Content)[] entries)
    {
        string path = Path.Combine(_root, name);
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach ((string entry, string content) in entries)
            WriteEntry(zip, entry, content);
        return path;
    }

    private static void WriteEntry(ZipArchive zip, string entry, string content)
    {
        ZipArchiveEntry item = zip.CreateEntry(entry);
        using var writer = new StreamWriter(item.Open(), Encoding.UTF8);
        writer.Write(content);
    }
}
