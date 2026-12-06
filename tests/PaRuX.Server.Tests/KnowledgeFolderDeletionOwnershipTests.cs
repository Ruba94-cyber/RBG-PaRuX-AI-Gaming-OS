using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using PaRuX.Server.Knowledge;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class KnowledgeFolderDeletionOwnershipTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "parux-folder-delete-" + Guid.NewGuid().ToString("N"));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Held_worker_yields_busy_without_removing_committed_data_and_retry_succeeds(bool deleteAll)
    {
        using Rig rig = CreateRig();
        Assert.True(rig.Service.Start(rig.SourceId));
        await WaitForState(rig.Service, rig.SourceId, "done");
        Assert.Equal(1, rig.Index.Stats(rig.SourceId).files);

        string added = Path.Combine(rig.Documents, "pending.txt");
        File.WriteAllText(added, "Independent exhaust temperature procedure.");
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Provider.OnBatch = () =>
        {
            entered.TrySetResult();
            release.Wait(TimeSpan.FromSeconds(8));
        };
        rig.Service.DeletionStopTimeout = TimeSpan.Zero;

        Assert.True(rig.Service.Start(rig.SourceId));
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(8));
            Assert.Throws<KnowledgeIndexBusyException>(() => Delete(rig, deleteAll));
            Assert.Equal(1, rig.Index.Stats(rig.SourceId).files);
            Assert.Single(rig.Sources.ListSources());
            Assert.True(File.Exists(added));
        }
        finally { release.Set(); }

        await WaitForState(rig.Service, rig.SourceId, "cancelled");
        rig.Service.DeletionStopTimeout = TimeSpan.FromSeconds(5);
        SecureDeletionResult result = Delete(rig, deleteAll);
        Assert.True(result.FilesRemoved >= 1);
        Assert.Equal(0, rig.Index.Stats(rig.SourceId).files);
        Assert.Equal(deleteAll ? 0 : 1, rig.Sources.ListSources().Count);
        Assert.Equal("Coolant pump inspection report.", File.ReadAllText(Path.Combine(rig.Documents, "report.txt")));
        Assert.Equal("Independent exhaust temperature procedure.", File.ReadAllText(added));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Reservation_stays_held_through_index_mutation_and_blocks_only_its_ordinary_scope(bool deleteAll)
    {
        using Rig rig = CreateRig();
        string otherFolder = Path.Combine(_root, "other");
        Directory.CreateDirectory(otherFolder);
        File.WriteAllText(Path.Combine(otherFolder, "brake.txt"), "Brake inspection fixture document.");
        string otherSource = rig.Sources.AddSource(otherFolder).Id;

        Assert.True(rig.Service.Start(rig.SourceId));
        await WaitForState(rig.Service, rig.SourceId, "done");
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Index.ConfigureConnectionForTests = _ =>
        {
            entered.TrySetResult();
            release.Wait(TimeSpan.FromSeconds(8));
        };

        Task<SecureDeletionResult> deletion = Task.Run(() => Delete(rig, deleteAll));
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(8));
            Assert.False(rig.Service.Start(rig.SourceId));
            Assert.True(rig.Service.IsDeleting(rig.SourceId));
            Assert.Equal(deleteAll, rig.Service.IsDeleting(otherSource));
            Assert.Equal(!deleteAll, rig.Service.Start(otherSource));
            Assert.False(rig.Service.TryAutoRecoverTick());
            Assert.Throws<KnowledgeIndexBusyException>(() => rig.Service.DeleteEverything());
            Assert.False(rig.Service.StartReembed(out string? refusal));
            Assert.Equal("knowledge_index_busy", refusal);
        }
        finally { release.Set(); }

        Assert.Equal(1, (await deletion.WaitAsync(TimeSpan.FromSeconds(8))).FilesRemoved);
        Assert.False(rig.Service.IsDeleting(rig.SourceId));
        Assert.Equal(0, rig.Index.Stats(rig.SourceId).files);
        if (deleteAll)
        {
            Assert.False(rig.Service.Start(otherSource));
            Assert.Empty(rig.Sources.ListSources());
        }
        else
        {
            await WaitForState(rig.Service, otherSource, "done");
            Assert.Equal(1, rig.Index.Stats(otherSource).files);
        }
    }

    [Fact]
    public async Task Owner_HTTP_delete_returns_conflict_until_worker_stops_and_retry_preserves_source_files()
    {
        using Rig rig = CreateRig();
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(rig.Service);
        builder.Services.AddSingleton(new WebKnowledgeSources(Path.Combine(_root, "manifests"), Path.Combine(_root, "web"),
            _ => throw new InvalidOperationException("Web registration is outside this fixture."),
            _ => throw new InvalidOperationException("Web removal is outside this fixture."),
            _ => throw new InvalidOperationException("Web indexing is outside this fixture.")));
        await using WebApplication app = builder.Build();
        app.Use(async (context, next) =>
        {
            // TestServer has no peer socket. Map fixture principals exactly as the route-owner tests do.
            context.Connection.RemoteIpAddress = IPAddress.Loopback;
            context.Items["PaRuXOwner"] = context.Request.Headers["X-Owner"].ToString();
            await next();
        });
        KnowledgeEndpoints.MapKnowledgeEndpoints(app);
        await app.StartAsync();
        using HttpClient client = app.GetTestClient();
        client.DefaultRequestHeaders.Add("X-Owner", "desktop");
        string route = "/api/v1/knowledge/sources/" + rig.SourceId;

        using (HttpResponseMessage start = await client.PostAsync(route + "/index", null))
            Assert.Equal(HttpStatusCode.Accepted, start.StatusCode);
        await WaitForState(rig.Service, rig.SourceId, "done");

        string added = Path.Combine(rig.Documents, "held.txt");
        File.WriteAllText(added, "Fixture note held during indexing.");
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Provider.OnBatch = () =>
        {
            entered.TrySetResult();
            release.Wait(TimeSpan.FromSeconds(8));
        };
        rig.Service.DeletionStopTimeout = TimeSpan.Zero;
        using (HttpResponseMessage restart = await client.PostAsync(route + "/index", null))
            Assert.Equal(HttpStatusCode.Accepted, restart.StatusCode);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(8));
            using var paired = new HttpRequestMessage(HttpMethod.Delete, route);
            paired.Headers.Add("X-Owner", "device:fixture");
            using HttpResponseMessage denied = await client.SendAsync(paired);
            Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
            using HttpResponseMessage busy = await client.DeleteAsync(route);
            Assert.Equal(HttpStatusCode.Conflict, busy.StatusCode);
            using JsonDocument body = JsonDocument.Parse(await busy.Content.ReadAsStringAsync());
            Assert.Equal("knowledge_index_busy", body.RootElement.GetProperty("code").GetString());
            Assert.Equal(1, rig.Index.Stats(rig.SourceId).files);
        }
        finally { release.Set(); }

        await WaitForState(rig.Service, rig.SourceId, "cancelled");
        rig.Service.DeletionStopTimeout = TimeSpan.FromSeconds(5);
        using HttpResponseMessage deleted = await client.DeleteAsync(route);
        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        Assert.Equal(0, rig.Index.Stats(rig.SourceId).files);
        Assert.Equal("Coolant pump inspection report.", File.ReadAllText(Path.Combine(rig.Documents, "report.txt")));
        Assert.Equal("Fixture note held during indexing.", File.ReadAllText(added));
    }

    private static SecureDeletionResult Delete(Rig rig, bool all) =>
        all ? rig.Service.DeleteEverything() : rig.Service.Remove(rig.SourceId);

    private static async Task WaitForState(KnowledgeJobService service, string sourceId, string expected)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        while (true)
        {
            string? state = service.Status(sourceId)?.State;
            if (state == expected) return;
            Assert.NotEqual("failed", state);
            await Task.Delay(10, timeout.Token);
        }
    }

    private Rig CreateRig()
    {
        string docs = Path.Combine(_root, "documents");
        Directory.CreateDirectory(docs);
        File.WriteAllText(Path.Combine(docs, "report.txt"), "Coolant pump inspection report.");
        var provider = new FixtureEmbedder();
        var sources = new RagStore(new EmbeddingService(Path.Combine(_root, "embed")), Path.Combine(_root, "rag"));
        var index = new KnowledgeIndex(Path.Combine(_root, "index.db"), new KnowledgeIndexOptions(), provider);
        var settings = new KnowledgeSettingsStore(Path.Combine(_root, "settings.json"));
        settings.Save(new KnowledgeSettings { Profile = KnowledgeProfile.Performance });
        var service = new KnowledgeJobService(sources, settings,
            index: index, ocr: new UnavailableOcrEngine("fixture"), embedder: provider)
        {
            GamingActive = () => false
        };
        return new Rig(service, index, provider, sources, docs, sources.AddSource(docs).Id);
    }

    public void Dispose()
    {
        SqlitePoolIsolation.ClearDatabasePools(Path.Combine(_root, "index.db"));
        SqlitePoolIsolation.ClearDatabasePools(Path.Combine(_root, "rag", "rag.db"));
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    private sealed record Rig(KnowledgeJobService Service, KnowledgeIndex Index, FixtureEmbedder Provider,
        RagStore Sources, string Documents, string SourceId) : IDisposable
    {
        public void Dispose() => Service.Dispose();
    }

    private sealed class FixtureEmbedder : IRetrievalEmbeddingProvider
    {
        public Action? OnBatch { get; set; }
        public RetrievalEmbeddingIdentity Identity { get; } = new("fixture", "fixture", "1", 3, "none");
        public bool IsAvailable => true;
        public float RelevanceThreshold => 0.05f;
        public float[]? TryEmbed(string text) => [1f, 0f, 0f];
        public IReadOnlyList<float[]?> TryEmbedBatch(IReadOnlyList<string> texts)
        {
            OnBatch?.Invoke();
            return texts.Select(TryEmbed).ToArray();
        }
    }
}
