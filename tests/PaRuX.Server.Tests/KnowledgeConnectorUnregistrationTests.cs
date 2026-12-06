using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using PaRuX.Contracts;
using PaRuX.Server.Knowledge;
using PaRuX.Server.Meetings;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class KnowledgeConnectorUnregistrationTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "parux-connector-unregister-" + Guid.NewGuid().ToString("N"));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Connector_owner_HTTP_busy_retains_registered_source_and_connector_assets(bool meeting)
    {
        using Rig rig = CreateRig();
        string manifests = Path.Combine(_root, "manifests");
        var watched = new WatchedFolderStore(Path.Combine(_root, "watch.json"));
        using var watcher = new KnowledgeFolderWatcher(_ => { }, () => false);
        var web = new WebKnowledgeSources(manifests, Path.Combine(_root, "web"),
            folder => rig.Sources.AddSource(folder).Id, rig.Service.UnregisterSource, _ => false);
        string? meetingSource = null;
        var meetingSettings = new MeetingSettingsStore(Path.Combine(_root, "meeting-state"));
        meetingSettings.Set(true, MeetingSettingsStore.RequiredConsentVersion);
        var meetings = new MeetingAssistantService(Path.Combine(_root, "meetings"), meetingSettings,
            (_, _) => Task.FromResult(new TranscribeResponse { Text = "Synthetic transcript for the notes fixture." }),
            completion: null, gamingActive: () => false, registerKnowledge: folder => meetingSource = rig.Sources.AddSource(folder).Id,
            unregisterKnowledge: rig.Service.UnregisterSource);
        string folder;
        string persisted;
        string sourceId;
        string route;
        if (meeting)
        {
            MeetingInfo session = meetings.Start("Fixture notes", "en");
            await meetings.AddChunkAsync(session.Id, [1, 2, 3, 4, 5, 6, 7, 8], "fixture.wav", 0, CancellationToken.None);
            await meetings.FinishAsync(session.Id, addToKnowledge: true, CancellationToken.None);
            sourceId = Assert.IsType<string>(meetingSource);
            folder = Assert.Single(rig.Sources.ListSources()).FolderPath;
            persisted = Path.Combine(folder, "transcript.md");
            route = "/api/v1/meetings/" + session.Id;
        }
        else
        {
            folder = Path.Combine(_root, "web", "saved");
            Directory.CreateDirectory(folder);
            persisted = Path.Combine(folder, "saved.md");
            File.WriteAllText(persisted, "A locally seeded web document; no fetch is performed.");
            sourceId = rig.Sources.AddSource(folder).Id;
            Directory.CreateDirectory(manifests);
            var manifest = new WebSourceManifest { Id = sourceId, Folder = folder, Url = "https://example.invalid/fixture" };
            manifest.Pages[manifest.Url] = new WebPageRecord
            {
                FileName = "saved.md",
                WrittenSha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(persisted))).ToLowerInvariant()
            };
            File.WriteAllText(Path.Combine(manifests, new string(sourceId.Where(char.IsLetterOrDigit).ToArray()) + ".json"), JsonSerializer.Serialize(manifest));
            watched.Set(sourceId, true);
            route = "/api/v1/knowledge/web-sources/" + sourceId;
        }

        byte[] original = File.ReadAllBytes(persisted);
        Assert.True(rig.Service.Start(sourceId));
        await WaitForState(rig.Service, sourceId, "done");
        int previousFiles = rig.Index.Stats(sourceId).files;
        Assert.True(previousFiles > 0);
        File.WriteAllText(Path.Combine(folder, "held.txt"), "A separate controlled document indexed by the held fixture.");
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Provider.OnBatch = () =>
        {
            entered.TrySetResult();
            release.Wait(TimeSpan.FromSeconds(8));
        };
        rig.Service.DeletionStopTimeout = TimeSpan.Zero;

        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(rig.Sources);
        builder.Services.AddSingleton(web);
        builder.Services.AddSingleton(watched);
        builder.Services.AddSingleton(watcher);
        builder.Services.AddSingleton(meetings);
        await using WebApplication app = builder.Build();
        app.Use(async (context, next) =>
        {
            context.Connection.RemoteIpAddress = IPAddress.Loopback;
            context.Items["PaRuXOwner"] = "desktop";
            await next();
        });
        KnowledgeWebWatchEndpoints.MapKnowledgeWebWatchEndpoints(app);
        MeetingEndpoints.MapMeetingEndpoints(app);
        await app.StartAsync();
        using HttpClient client = app.GetTestClient();

        Assert.True(rig.Service.Start(sourceId));
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(8));
            using HttpResponseMessage busy = await client.DeleteAsync(route);
            Assert.Equal(HttpStatusCode.Conflict, busy.StatusCode);
            using JsonDocument body = JsonDocument.Parse(await busy.Content.ReadAsStringAsync());
            Assert.Equal("knowledge_index_busy", body.RootElement.GetProperty("code").GetString());
            Assert.Equal(sourceId, Assert.Single(rig.Sources.ListSources()).Id);
            Assert.Equal(previousFiles, rig.Index.Stats(sourceId).files);
            Assert.Equal(original, File.ReadAllBytes(persisted));
            if (!meeting)
            {
                Assert.Contains(sourceId, watched.Get());
                Assert.NotNull(web.Get(sourceId));
            }
            else Assert.Single(meetings.List());
        }
        finally { release.Set(); }

        await WaitForState(rig.Service, sourceId, "cancelled");
        using HttpResponseMessage removed = await client.DeleteAsync(route);
        Assert.Equal(HttpStatusCode.NoContent, removed.StatusCode);
        Assert.Empty(rig.Sources.ListSources());
        Assert.Equal(0, rig.Index.Stats(sourceId).files);
        Assert.False(rig.Service.Start(sourceId));
        if (!meeting)
        {
            Assert.DoesNotContain(sourceId, watched.Get());
            Assert.Null(web.Get(sourceId));
            Assert.True(File.Exists(Path.Combine(folder, "held.txt"))); // not owned by the connector
        }
        else Assert.Empty(meetings.List());
    }

    [Fact]
    public async Task Registration_storage_failure_after_scrub_is_distinct_from_busy_and_retryable()
    {
        using Rig rig = CreateRig();
        string docs = Path.Combine(_root, "docs");
        Directory.CreateDirectory(docs);
        File.WriteAllText(Path.Combine(docs, "fixture.txt"), "Cooling inspection worksheet.");
        string id = rig.Sources.AddSource(docs).Id;
        Assert.True(rig.Service.Start(id));
        await WaitForState(rig.Service, id, "done");
        string registry = Path.Combine(_root, "rag", "rag.db");
        string saved = registry + ".saved";
        SqlitePoolIsolation.ClearDatabasePools(registry);
        File.Move(registry, saved);
        Directory.CreateDirectory(registry);
        try
        {
            var partial = Assert.Throws<KnowledgeSourceRemovalIncompleteException>(() => rig.Service.UnregisterSource(id));
            Assert.Equal("knowledge_source_unregister_incomplete", partial.Code);
            Assert.Equal(0, rig.Index.Stats(id).files);
            Assert.True(File.Exists(Path.Combine(docs, "fixture.txt")));
        }
        finally
        {
            Directory.Delete(registry);
            File.Move(saved, registry);
        }
        Assert.Equal(id, Assert.Single(rig.Sources.ListSources()).Id);
        rig.Service.UnregisterSource(id);
        Assert.Empty(rig.Sources.ListSources());
    }

    private static async Task WaitForState(KnowledgeJobService service, string id, string expected)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        while (true)
        {
            string? state = service.Status(id)?.State;
            if (state == expected) return;
            Assert.NotEqual("failed", state);
            await Task.Delay(10, timeout.Token);
        }
    }

    private Rig CreateRig()
    {
        Directory.CreateDirectory(_root);
        var provider = new FixtureEmbedder();
        var sources = new RagStore(new EmbeddingService(Path.Combine(_root, "embed")), Path.Combine(_root, "rag"));
        var index = new KnowledgeIndex(Path.Combine(_root, "index.db"), new KnowledgeIndexOptions(), provider);
        var settings = new KnowledgeSettingsStore(Path.Combine(_root, "settings.json"));
        settings.Save(new KnowledgeSettings { Profile = KnowledgeProfile.Performance });
        var service = new KnowledgeJobService(sources, settings,
            index: index, ocr: new UnavailableOcrEngine("fixture"), embedder: provider) { GamingActive = () => false };
        return new Rig(service, index, provider, sources);
    }

    public void Dispose()
    {
        SqlitePoolIsolation.ClearDatabasePools(Path.Combine(_root, "index.db"));
        SqlitePoolIsolation.ClearDatabasePools(Path.Combine(_root, "rag", "rag.db"));
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    private sealed record Rig(KnowledgeJobService Service, KnowledgeIndex Index, FixtureEmbedder Provider, RagStore Sources) : IDisposable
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
