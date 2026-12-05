using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using PaRuX.Server;
using PaRuX.Server.Orchestration.Gaming;
using PaRuX.Server.Orchestration.Gaming.Downloads;
using Xunit;
using Journal = PaRuX.Server.Orchestration.Gaming.Downloads.PortableGameInstallIntentJournal;

namespace PaRuX.Server.Tests;

public sealed class PortableGameInstallRecoveryEndpointTests : IDisposable
{
    private const string Route = "/api/v1/gaming/downloads/portable/recovery";
    private readonly string _sandbox = Directory.CreateTempSubdirectory("parux-portable-review-").FullName;
    private string Managed => Path.Combine(_sandbox, "managed");
    private ManualGameLibrary Library => new(Path.Combine(_sandbox, "library.json"));
    private bool _gaming;

    [Fact]
    public async Task Actual_owner_route_is_bounded_noncacheable_and_never_exposes_paths_or_mutates()
    {
        using var baseFactory = new ApiSecurityTests.PaRuXFactory();
        using var factory = baseFactory.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.AddSingleton<IStartupFilter, Loopback>();
            services.RemoveAll<PortableGameInstallService>();
            services.AddSingleton(new PortableGameInstallService(Library, () => _gaming, () => default, Managed));
        }));
        using HttpClient client = factory.CreateClient();
        using var denied = await client.GetAsync(Route);
        Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);
        Assert.False(PairedDeviceEndpointPolicy.IsAllowed("GET", Route));
        client.DefaultRequestHeaders.Add("X-PaRuX-Token", factory.Services.GetRequiredService<ServerState>().Token);
        using var empty = await client.GetAsync(Route);
        Assert.Equal(HttpStatusCode.OK, empty.StatusCode);
        Assert.True(empty.Headers.CacheControl?.NoStore);
        using (JsonDocument body = JsonDocument.Parse(await empty.Content.ReadAsByteArrayAsync()))
        {
            Assert.Equal(0, body.RootElement.GetProperty("entries").GetArrayLength());
            Assert.False(body.RootElement.GetProperty("truncated").GetBoolean());
        }
        Assert.False(Directory.Exists(Managed));

        Directory.CreateDirectory(Managed);
        string leasePath = Path.Combine(Managed, ".parux-portable.lock");
        File.WriteAllBytes(leasePath, Array.Empty<byte>());
        Guid operation = Guid.NewGuid();
        Journal.Prepare(Managed, operation, new string('9', 64), 120, "bin/Fixture.exe", default);
        string journalDir = Path.Combine(Managed, ".parux-portable-intents");
        string before = File.ReadAllText(Assert.Single(Directory.GetFiles(journalDir)));
        string legacy = Directory.CreateDirectory(Path.Combine(Managed, "game-legacy")).FullName;
        string sentinel = Path.Combine(legacy, "keep.txt");
        File.WriteAllText(sentinel, "unaltered prior fixture");
        using (File.Open(leasePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            using var busy = await client.GetAsync(Route);
            Assert.Equal(HttpStatusCode.Conflict, busy.StatusCode);
        }
        using var actual = await client.GetAsync(Route);
        Assert.Equal(HttpStatusCode.OK, actual.StatusCode);
        string json = await actual.Content.ReadAsStringAsync();
        Assert.DoesNotContain(_sandbox, json, StringComparison.Ordinal);
        Assert.DoesNotContain("Fixture.exe", json, StringComparison.Ordinal);
        Assert.DoesNotContain(new string('9', 64), json, StringComparison.Ordinal);
        using (JsonDocument body = JsonDocument.Parse(json))
        {
            JsonElement entry = Assert.Single(body.RootElement.GetProperty("entries").EnumerateArray());
            Assert.Equal(operation.ToString("N"), entry.GetProperty("operationId").GetString());
            Assert.Equal("PreparedNoFilesystemObserved", entry.GetProperty("state").GetString());
        }
        Assert.Equal(before, File.ReadAllText(Assert.Single(Directory.GetFiles(journalDir))));
        Assert.Equal("unaltered prior fixture", File.ReadAllText(sentinel));
        Assert.Empty(Library.List());

        _gaming = true;
        using var deferred = await client.GetAsync(Route);
        Assert.Equal(HttpStatusCode.Conflict, deferred.StatusCode);
    }

    [Fact]
    public void Journal_review_caps_both_observations_and_non_matching_envelopes()
    {
        Directory.CreateDirectory(Managed);
        for (int i = 0; i < 40; i++)
            Journal.Prepare(Managed, Guid.NewGuid(), new string('9', 64), 120, "Fixture.exe", default);
        var review = Journal.Review(Managed, Library, default);
        Assert.True(review.Truncated);
        Assert.Equal(32, review.Entries.Count);
        Assert.All(review.Entries, row => Assert.Equal("PreparedNoFilesystemObserved", row.State));

        string other = Directory.CreateDirectory(Path.Combine(_sandbox, "other")).FullName;
        string journal = Directory.CreateDirectory(Path.Combine(other, ".parux-portable-intents")).FullName;
        for (int i = 0; i < 257; i++) File.WriteAllText(Path.Combine(journal, $"ordinary-{i}.txt"), "unchanged");
        var cappedNoise = Journal.Review(other, Library, default);
        Assert.Empty(cappedNoise.Entries);
        Assert.True(cappedNoise.Truncated);
        Assert.Equal(257, Directory.GetFiles(journal).Length);
    }

    public void Dispose() => Directory.Delete(_sandbox, recursive: true);

    private sealed class Loopback : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use(async (context, continuation) =>
            {
                context.Connection.RemoteIpAddress = IPAddress.Loopback;
                await continuation();
            });
            next(app);
        };
    }
}
