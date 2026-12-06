using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using PaRuX.Contracts;
using PaRuX.Server.Orchestration.Gaming;
using PaRuX.Server.Orchestration.Gaming.Downloads;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CriticalBranchCoverageWave6GamingAndLoopTests : IDisposable
{
    private readonly string _root;

    public CriticalBranchCoverageWave6GamingAndLoopTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "parux-wave6-gl-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    [Fact]
    public async Task StreamingMcpToolLoop_covers_throw_admission_budget_malformed_args_and_sse_edges()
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

        // 1. invokeTool throws > 400-char exception; malformed JSON args; 2nd call hits _toolResultCharactersRemaining <= 0; undeclared tool hits !admission.Allowed
        int round1 = 0;
        var frames1 = new List<string>();
        var loop1 = new StreamingMcpToolLoop(
            new JsonObject { ["messages"] = new JsonArray() },
            (JsonArray)tools.DeepClone(),
            (_, _) =>
            {
                round1++;
                string sse = round1 switch
                {
                    1 => "data: {\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"c1\",\"function\":{\"name\":\"echo\",\"arguments\":\"{bad\"}},{\"index\":1,\"id\":\"c2\",\"function\":{\"name\":\"unknown_tool\",\"arguments\":null}}]},\"finish_reason\":\"tool_calls\"}]}\n\n",
                    _ => "data: {\"choices\":[{\"delta\":{\"content\":\"done\"},\"finish_reason\":\"stop\"}]}\n\n"
                };
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
                });
            },
            (_, _, _) => throw new InvalidOperationException(new string('e', 500)),
            (f, _) => { frames1.Add(f); return Task.CompletedTask; },
            maxCallsPerRound: 4,
            maxCallsPerTurn: 10,
            maxToolResultCharactersPerTurn: 5);

        using var f1 = await loop1.OpenFirstAsync(CancellationToken.None);
        Assert.NotNull(f1);
        Assert.True(await loop1.RunAsync(f1!, CancellationToken.None));

        // 2. Content delta (holding) followed by error chunk -> ReleaseHeldAsync + Errored
        var frames2 = new List<string>();
        var loop2 = new StreamingMcpToolLoop(
            new JsonObject { ["messages"] = new JsonArray() },
            (JsonArray)tools.DeepClone(),
            (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    "data: {\"choices\":[{\"delta\":{\"content\":\"partial\"}}]}\n\n" +
                    "data: {\"timings\":{\"prompt_n\":1}}\n\n" +
                    "data: {\"choices\":null}\n\n" +
                    "data: {\"error\":{\"message\":\"fail\"}}\n\n",
                    Encoding.UTF8, "text/event-stream")
            }),
            (_, _, _) => Task.FromResult("ok"),
            (f, _) => { frames2.Add(f); return Task.CompletedTask; },
            maxCallsPerRound: 2,
            maxCallsPerTurn: 10,
            maxToolResultCharactersPerTurn: 100);
        using var f2 = await loop2.OpenFirstAsync(CancellationToken.None);
        Assert.NotNull(f2);
        Assert.False(await loop2.RunAsync(f2!, CancellationToken.None));

        // 3. Non-string finish_reason + non-int index "abc" -> Failed
        var loop3 = new StreamingMcpToolLoop(
            new JsonObject { ["messages"] = new JsonArray() },
            (JsonArray)tools.DeepClone(),
            (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    "data: {\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":\"abc\",\"id\":\"c1\",\"function\":{\"name\":\"echo\",\"arguments\":\"{}\"}}]},\"finish_reason\":123}]}\n\n",
                    Encoding.UTF8, "text/event-stream")
            }),
            (_, _, _) => Task.FromResult("ok"),
            (_, _) => Task.CompletedTask,
            maxCallsPerRound: 2,
            maxCallsPerTurn: 10,
            maxToolResultCharactersPerTurn: 100);
        using var f3 = await loop3.OpenFirstAsync(CancellationToken.None);
        Assert.NotNull(f3);
        Assert.False(await loop3.RunAsync(f3!, CancellationToken.None));
    }

    [Fact]
    public async Task GameDownloadManager_covers_SafeFileName_UniquePath_Retry_and_HistoryValidation()
    {
        // 1. Seed history JSON with invalid rows (bad state, bad source, bad host) -> gracefully filtered
        string historyPath = Path.Combine(_root, "bad-rows-history.json");
        string longSource = "https://example.com/" + new string('x', 2060);
        await File.WriteAllTextAsync(historyPath, $$"""
            [
              { "Id": "1", "FileName": "a.bin", "Source": "https://example.com/a.bin", "State": "{{new string('s', 40)}}", "Reason": "", "BytesDone": 0, "TotalBytes": 0, "UpdatedUtc": "2026-01-01T00:00:00Z" },
              { "Id": "2", "FileName": "b.bin", "Source": "{{longSource}}", "State": "Failed", "Reason": "", "BytesDone": 0, "TotalBytes": 0, "UpdatedUtc": "2026-01-01T00:00:00Z" },
              { "Id": "3", "FileName": "c.bin", "Source": "not-a-uri", "State": "Failed", "Reason": "", "BytesDone": 0, "TotalBytes": 0, "UpdatedUtc": "2026-01-01T00:00:00Z" }
            ]
            """);
        using var http = new HttpClient();
        using var mgrHist = new GameDownloadManager(http, () => false, _ => 10L * 1024 * 1024 * 1024, historyPath, Array.Empty<TimeSpan>());
        Assert.Empty(mgrHist.List());

        // 2. Local HttpListener for SafeFileName, UniquePath collision, and RetryPortableInstallAsync
        HttpListener? bound = null;
        int port;
        while (true)
        {
            port = Random.Shared.Next(25000, 58000);
            var candidate = new HttpListener();
            try
            {
                candidate.Prefixes.Add($"http://127.0.0.1:{port}/");
                candidate.Start();
                bound = candidate;
                break;
            }
            catch (HttpListenerException)
            {
                try { candidate.Close(); } catch { }
            }
        }
        using HttpListener listener = bound;
        using var stopCts = new CancellationTokenSource();
        Task serverTask = Task.Run(async () =>
        {
            while (!stopCts.IsCancellationRequested)
            {
                HttpListenerContext ctx;
                try { ctx = await listener.GetContextAsync(); }
                catch { break; }
                byte[] body = "PAYLOAD"u8.ToArray();
                ctx.Response.StatusCode = 200;
                ctx.Response.ContentLength64 = body.Length;
                await ctx.Response.OutputStream.WriteAsync(body);
                ctx.Response.Close();
            }
        });

        try
        {
            string dest = Path.Combine(_root, "dl");
            Directory.CreateDirectory(dest);
            await File.WriteAllBytesAsync(Path.Combine(dest, "dup.bin"), [1]);
            await File.WriteAllBytesAsync(Path.Combine(dest, "dup (1).bin"), [1]);

            using var mgr = new GameDownloadManager(http, () => false, _ => 10L * 1024 * 1024 * 1024, Path.Combine(_root, "h2.json"), Array.Empty<TimeSpan>());
            var job1 = mgr.Enqueue(new GameDownloadRequest($"http://127.0.0.1:{port}/a.bin", dest, "???"));
            await WaitTerminalAsync(mgr, job1.Id);
            var job2 = mgr.Enqueue(new GameDownloadRequest($"http://127.0.0.1:{port}/b.bin", dest, new string('x', 210)));
            await WaitTerminalAsync(mgr, job2.Id);
            var job3 = mgr.Enqueue(new GameDownloadRequest($"http://127.0.0.1:{port}/a.bin", dest, "dup.bin"));
            var done3 = await WaitTerminalAsync(mgr, job3.Id);
            Assert.NotNull(done3);
            Assert.Equal(GameDownloadStates.Completed, done3!.State);

            // RetryPortableInstallAsync when _portableInstaller is null -> InvalidOperationException
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                mgr.RetryPortableInstallAsync(done3.Id, CancellationToken.None));

            // RetryPortableInstallAsync when _portableInstaller is present but AutoInstallPortable == false -> InvalidOperationException
            var lib = new ManualGameLibrary(Path.Combine(_root, "lib.json"));
            var installer = new PortableGameInstallService(lib, () => false, () => CancellationToken.None, Path.Combine(_root, "portable"));
            using var mgrWithInstaller = new GameDownloadManager(http, () => false, _ => 10L * 1024 * 1024 * 1024,
                Path.Combine(_root, "h3.json"), Array.Empty<TimeSpan>(), portableInstaller: installer);
            var job4 = mgrWithInstaller.Enqueue(new GameDownloadRequest($"http://127.0.0.1:{port}/a.bin", dest, "plain.bin"));
            var done4 = await WaitTerminalAsync(mgrWithInstaller, job4.Id);
            Assert.NotNull(done4);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                mgrWithInstaller.RetryPortableInstallAsync(done4!.Id, CancellationToken.None));
        }
        finally
        {
            stopCts.Cancel();
            listener.Stop();
            await serverTask;
        }
    }

    private static async Task<GameDownloadDto?> WaitTerminalAsync(GameDownloadManager mgr, string id)
    {
        for (int i = 0; i < 60; i++)
        {
            var hit = mgr.List().FirstOrDefault(x => x.Id == id);
            if (hit is not null && GameDownloadStates.IsTerminal(hit.State)) return hit;
            await Task.Delay(50);
        }
        return mgr.List().FirstOrDefault(x => x.Id == id);
    }

    [Fact]
    public async Task ManagedSourceArchive_covers_SafeSlug_and_null_parent_destination()
    {
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            ManagedSourceArchive.EnsureGithubCommitAsync("good-owner_1.0", "bad@repo", new string('a', 40),
                Path.Combine(_root, "dest"), CancellationToken.None));
    }
}
