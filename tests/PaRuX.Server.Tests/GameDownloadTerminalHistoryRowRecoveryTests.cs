using System.Text;
using System.Text.Json;
using PaRuX.Contracts;
using PaRuX.Server.Orchestration.Gaming.Downloads;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class GameDownloadTerminalHistoryRowRecoveryTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("parux-download-history-recovery-").FullName;
    private string HistoryPath => Path.Combine(_root, "history.json");

    [Fact]
    public void Wrong_legacy_scalar_type_does_not_hide_valid_siblings_or_cause_a_rewrite_on_load()
    {
        string legacy = JsonSerializer.Serialize(new[]
        {
            Row("before", "fixture.invalid", 100), Row("incompatible", "discarded.invalid", "100"),
            Row("after", "fixture.invalid", 200)
        });
        // Some old locally saved files use a BOM-encoded representation.
        File.WriteAllText(HistoryPath, legacy, Encoding.Unicode);
        byte[] original = File.ReadAllBytes(HistoryPath);

        using (var manager = Open())
        {
            Assert.Equal(new[] { "after", "before" }, manager.List().Select(row => row.Id).Order(StringComparer.Ordinal));
            Assert.Equal(original, File.ReadAllBytes(HistoryPath));
            Assert.True(manager.CancelOrRemove("before"));
        }

        using var restarted = Open();
        GameDownloadDto remaining = Assert.Single(restarted.List());
        Assert.Equal("after", remaining.Id);
        Assert.Equal(200, remaining.BytesDone);
        Assert.Equal("fixture.invalid", remaining.Source);
        Assert.DoesNotContain("discarded.invalid", File.ReadAllText(HistoryPath), StringComparison.Ordinal);
        Assert.DoesNotContain("incompatible", File.ReadAllText(HistoryPath), StringComparison.Ordinal);
    }

    [Fact]
    public void Intentional_redaction_of_a_valid_row_still_rewrites_only_valid_rows()
    {
        string legacy = JsonSerializer.Serialize(new[]
        {
            Row("before", "fixture.invalid", 100), Row("incompatible", "discarded.invalid", "100"),
            Row("after", "fixture.invalid/old-label", 200)
        });
        File.WriteAllText(HistoryPath, legacy);
        using var manager = Open();

        Assert.Equal(2, manager.List().Count);
        Assert.All(manager.List(), row => Assert.Equal("fixture.invalid", row.Source));
        string rewritten = File.ReadAllText(HistoryPath);
        Assert.DoesNotContain("old-label", rewritten, StringComparison.Ordinal);
        Assert.DoesNotContain("discarded.invalid", rewritten, StringComparison.Ordinal);
        Assert.DoesNotContain("incompatible", rewritten, StringComparison.Ordinal);
    }

    [Fact]
    public void Incomplete_json_does_not_admit_even_the_well_formed_prefix_or_rewrite()
    {
        string incomplete = "[" + JsonSerializer.Serialize(Row("before", "fixture.invalid", 100)) + ",";
        File.WriteAllText(HistoryPath, incomplete);
        using var manager = Open();

        Assert.Empty(manager.List());
        Assert.Equal(incomplete, File.ReadAllText(HistoryPath));
    }

    [Fact]
    public void Rows_beyond_the_existing_history_limit_are_not_read_in_to_replace_invalid_rows()
    {
        string value = JsonSerializer.Serialize(Enumerable.Repeat(Row("incompatible", "discarded.invalid", "100"),
            GameDownloadManager.MaxHistory).Append(Row("outside-limit", "fixture.invalid", 100)));
        File.WriteAllText(HistoryPath, value);
        using var manager = Open();

        Assert.Empty(manager.List());
        Assert.Equal(value, File.ReadAllText(HistoryPath));
    }

    private static object Row(string id, string source, object bytesDone) => new
    {
        Id = id, FileName = id + ".zip", Source = source, State = GameDownloadStates.Completed,
        Kind = GameDownloadKinds.Http, BytesDone = bytesDone, CreatedUtc = DateTime.UnixEpoch,
        FinishedUtc = DateTime.UnixEpoch
    };

    private GameDownloadManager Open() =>
        new(new HttpClient(new OfflineHandler()), () => false, _ => long.MaxValue,
            historyPath: HistoryPath, retryDelays: []);

    private sealed class OfflineHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Terminal history must not contact any source.");
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
