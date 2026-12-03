using System.Net.Http;
using System.Text.Json;
using PaRuX.Contracts;
using PaRuX.Server.Orchestration.Gaming.Downloads;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class GameDownloadTerminalHistoryRoutingIdTests
{
    [Fact]
    public void History_omits_unaddressable_rows_without_rewriting_or_losing_valid_neighbors()
    {
        DirectoryInfo temp = Directory.CreateTempSubdirectory("parux-download-history-id-");
        try
        {
            string path = Path.Combine(temp.FullName, "history.json");
            const string first = "valid-legacy-first", second = "valid-legacy-second";
            string source = JsonSerializer.Serialize(new object?[]
            {
                Row(first, "first.zip"),
                null,
                Row(null, "old-null-id.zip"),
                Row("", "old-empty-id.zip"),
                Row(" \t ", "old-whitespace-id.zip"),
                Row(second, "second.zip")
            });
            File.WriteAllText(path, source);

            using (var manager = Open(path))
            {
                Assert.Equal(new[] { first, second }, manager.List().Select(row => row.Id).Order(StringComparer.Ordinal));
                Assert.All(manager.List(), row => Assert.Equal("fixture.invalid", row.Source));
                Assert.Equal(source, File.ReadAllText(path)); // Merely skipping rows is not a reason to rewrite.
                Assert.True(manager.CancelOrRemove(first));
                Assert.Equal(second, Assert.Single(manager.List()).Id);
            }

            using var reloaded = Open(path);
            var remaining = Assert.Single(reloaded.List());
            Assert.Equal(second, remaining.Id);
            Assert.Equal("second.zip", remaining.FileName);
            Assert.Equal(GameDownloadStates.Completed, remaining.State);
            Assert.Equal("fixture.invalid", remaining.Source);
        }
        finally { temp.Delete(recursive: true); }
    }

    private static object Row(string? id, string filename) => new
    {
        Id = id, FileName = filename, Source = "fixture.invalid", State = GameDownloadStates.Completed,
        Kind = GameDownloadKinds.Http, CreatedUtc = DateTime.UnixEpoch, FinishedUtc = DateTime.UnixEpoch
    };

    private static GameDownloadManager Open(string path) =>
        new(new HttpClient(new OfflineHandler()), () => false, _ => long.MaxValue,
            historyPath: path, retryDelays: []);

    private sealed class OfflineHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Loading or deleting terminal history must not contact any source.");
    }
}
