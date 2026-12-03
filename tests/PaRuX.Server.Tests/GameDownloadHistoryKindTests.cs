using System.Net;
using System.Text;
using System.Text.Json;
using PaRuX.Contracts;
using PaRuX.Server.Orchestration.Gaming.Downloads;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class GameDownloadHistoryKindTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("parux-history-kind-").FullName;
    private string HistoryPath => Path.Combine(_root, "game-downloads.json");
    private static readonly string MagnetDisplay = "magnet/" + new string('a', 40);

    [Fact]
    public void Existing_typed_terminal_kinds_survive_restart_and_history_rewrite_independently_of_display_label()
    {
        Seed(Row("magnet-row", MagnetDisplay, kind: "Magnet"),
            Row("torrent-row", "torrent-file", kind: " TORRENTFILE ", postInstall: GamePostInstallStates.Installing),
            Row("http-row", "torrent-file", kind: "http"), Row("remove", "sample.invalid", kind: "http"));
        using var http = new HttpClient(new InertHttp(fixtureBytes: null));
        using (var first = Open(http))
        {
            Assert.Equal(4, first.List().Count);
            Assert.True(first.CancelOrRemove("remove"));
            Assert.False(first.Resume("torrent-row"));
        }
        using (var restarted = Open(http))
        {
            Assert.Equal(3, restarted.List().Count);
            var torrent = Assert.Single(restarted.List(), item => item.Id == "torrent-row");
            Assert.Equal(GameDownloadStates.Completed, torrent.State);
            Assert.Equal(GamePostInstallStates.Interrupted, torrent.PostInstallState);
            Assert.Equal("torrent-file", torrent.Source);
        }
        var saved = LoadJson();
        Assert.Equal("magnet", saved["magnet-row"].GetProperty("Kind").GetString());
        Assert.Equal("torrentfile", saved["torrent-row"].GetProperty("Kind").GetString());
        Assert.Equal("http", saved["http-row"].GetProperty("Kind").GetString());
    }

    [Fact]
    public void Legacy_magnet_is_identified_but_colliding_label_stays_unknown_without_reintroducing_private_paths()
    {
        Seed(Row("magnet-row", MagnetDisplay),
            Row("uncertain", "torrent-file"),
            Row("legacy-private", "torrent-file/private-synthetic-segment?marker=fixture"),
            Row("ordinary", "sample.invalid/private-synthetic-segment?marker=fixture"),
            Row("unsupported", "sample.invalid", kind: "custom-private-kind"));
        using var http = new HttpClient(new InertHttp(fixtureBytes: null));
        using (var first = Open(http))
        {
            Assert.All(first.List(), item => Assert.DoesNotContain("private-synthetic", item.Source, StringComparison.Ordinal));
            Assert.Equal("torrent-file", Assert.Single(first.List(), item => item.Id == "legacy-private").Source);
        }
        string once = File.ReadAllText(HistoryPath);
        using (var restarted = Open(http)) Assert.Equal(5, restarted.List().Count);
        Assert.Equal(once, File.ReadAllText(HistoryPath));
        Assert.DoesNotContain("private-synthetic-segment", once, StringComparison.Ordinal);
        Assert.DoesNotContain("custom-private-kind", once, StringComparison.Ordinal);
        var saved = LoadJson();
        Assert.Equal("magnet", saved["magnet-row"].GetProperty("Kind").GetString());
        Assert.Equal("unknown", saved["uncertain"].GetProperty("Kind").GetString());
        Assert.Equal("unknown", saved["legacy-private"].GetProperty("Kind").GetString());
        Assert.Equal("unknown", saved["unsupported"].GetProperty("Kind").GetString());
        Assert.Equal("http", saved["ordinary"].GetProperty("Kind").GetString());
    }

    [Fact]
    public async Task Fresh_terminal_history_persists_the_normalized_kind_not_the_full_source()
    {
        byte[] content = Encoding.UTF8.GetBytes("plain inert bytes");
        using var http = new HttpClient(new InertHttp(content));
        using var manager = Open(http);
        var item = manager.Enqueue(new GameDownloadRequest(
            "https://sample.invalid/private-synthetic-segment?token=not-a-real-token", _root, "fixture.bin",
            Kind: " HTTP "));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!File.Exists(HistoryPath) || manager.List().Single().State != GameDownloadStates.Completed)
            await Task.Delay(10, deadline.Token);

        Assert.Equal("http", LoadJson()[item.Id].GetProperty("Kind").GetString());
        Assert.Equal("sample.invalid", manager.List().Single().Source);
        string raw = File.ReadAllText(HistoryPath);
        Assert.DoesNotContain("private-synthetic-segment", raw, StringComparison.Ordinal);
        Assert.DoesNotContain("not-a-real-token", raw, StringComparison.Ordinal);
        Assert.Equal(content, File.ReadAllBytes(Path.Combine(_root, "fixture.bin")));
    }

    private GameDownloadManager Open(HttpClient http) =>
        new(http, () => false, _ => long.MaxValue, HistoryPath, []);

    private static Dictionary<string, object?> Row(string id, string source, string? kind = null,
        string postInstall = GamePostInstallStates.None)
    {
        var timestamp = new DateTime(2025, 10, 10, 10, 0, 0, DateTimeKind.Utc);
        var row = new Dictionary<string, object?>
        {
            ["Id"] = id, ["FileName"] = "inert.bin", ["Source"] = source,
            ["State"] = GameDownloadStates.Completed, ["BytesDone"] = 7, ["TotalBytes"] = 7,
            ["Priority"] = 0, ["IntegrityChecked"] = false, ["CreatedUtc"] = timestamp,
            ["FinishedUtc"] = timestamp.AddMinutes(1), ["PostInstallState"] = postInstall,
        };
        if (kind is not null) row.Add("Kind", kind);
        return row;
    }

    private void Seed(params Dictionary<string, object?>[] items) => File.WriteAllText(HistoryPath, JsonSerializer.Serialize(items));

    private Dictionary<string, JsonElement> LoadJson()
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(HistoryPath));
        return doc.RootElement.EnumerateArray().ToDictionary(row => row.GetProperty("Id").GetString()!,
            row => row.Clone(), StringComparer.Ordinal);
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private sealed class InertHttp(byte[]? fixtureBytes) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (fixtureBytes is null) throw new InvalidOperationException("There is no transport attached to history.");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(fixtureBytes) });
        }
    }
}
