using System.Text.Json;
using PaRuX.Contracts;
using PaRuX.Server;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CorporateAuditExactEarlierEntryTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("parux-audit-find-entry-").FullName;
    private string LogPath => Path.Combine(_root, "audit.jsonl");
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly JsonSerializerOptions ReviewedWire = new(Json)
    {
        AllowDuplicateProperties = false,
        PropertyNameCaseInsensitive = false,
        RespectRequiredConstructorParameters = true
    };

    [Theory]
    [InlineData("42", 42)]
    [InlineData("#125", 125)]
    [InlineData("#1", 1)]
    public void Redacted_entry_is_bound_to_the_same_exact_verified_checkpoint_and_not_a_new_paging_position(
        string query, int expected)
    {
        var log = Seed(300);
        var latest = log.ReviewRecent(100);
        string before = File.ReadAllText(LogPath);
        string checkpoint = File.ReadAllText(LogPath + ".head");
        var recent = AuditHistoryCursor.FromLatest(latest)!;
        var summary = AuditVerifiedCategorySummary.FromLatest(latest)!;
        Assert.Equal(201, recent.BeforeSequence);

        var selection = Assert.IsType<AuditExactEarlierEntry>(AuditExactEarlierEntry.Create(recent, query));
        Assert.Equal(expected + 1, selection.Cursor.BeforeSequence);
        Assert.Equal(recent.HeadHash, selection.Cursor.HeadHash);
        Assert.Equal(recent.HeadSequence, selection.Cursor.HeadSequence);
        string wire = JsonSerializer.Serialize(log.ReviewEarlier(selection.Cursor), Json);
        var answer = Assert.IsType<AuditVerifiedHistoryRow>(
            selection.Select(JsonSerializer.Deserialize<AuditVerifiedHistoryPage>(wire, ReviewedWire)));
        Assert.Equal(expected, answer.Sequence);
        Assert.Equal(expected % 2 == 0 ? AuditHistoryCategory.RoleChanged : AuditHistoryCategory.Runtime, answer.Category);
        Assert.Equal(DateTimeKind.Utc, answer.TimestampUtc.Kind);
        Assert.DoesNotContain("synthetic private field", wire);
        Assert.DoesNotContain("role.set", wire);
        Assert.Equal(100, summary.ReviewedCount);
        Assert.Equal(201, recent.BeforeSequence);
        Assert.Equal(before, File.ReadAllText(LogPath));
        Assert.Equal(checkpoint, File.ReadAllText(LogPath + ".head"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("#")]
    [InlineData("0")]
    [InlineData(" 12")]
    [InlineData("01")]
    [InlineData("２０１")]
    [InlineData("201")]
    [InlineData("300")]
    [InlineData("9223372036854775807")]
    public void Empty_malformed_or_recent_row_numbers_cannot_start_an_older_read(string? query)
    {
        Assert.Null(AuditExactEarlierEntry.Create(new(300, new string('a', 64), 201), query));
    }

    [Fact]
    public void Contradictory_or_terminal_without_cursor_reply_cannot_confirm_any_number()
    {
        var log = Seed(300);
        var first = AuditHistoryCursor.FromLatest(log.ReviewRecent(100))!;
        var exact = AuditExactEarlierEntry.Create(first, "#3")!;
        var page = log.ReviewEarlier(exact.Cursor)!;
        Assert.Null(exact.Select(page with { TerminalCursor = null }));
        Assert.Null(exact.Select(page with { Rows = page.Rows.Reverse().ToArray() }));
        Assert.Null(exact.Select(page with { TerminalCursor = exact.Cursor with { HeadHash = new string('f', 64) } }));
        Assert.Null(exact.Select(log.ReviewEarlier(first)));
        Assert.Null(exact.Select(null));
        Assert.Null(AuditExactEarlierEntry.Create(first with { HeadHash = "short" }, "3"));
        log.Append("role.set", "synthetic");
        Assert.Null(log.ReviewEarlier(exact.Cursor));
    }

    [Fact]
    public async Task Returning_to_the_same_visual_root_cannot_publish_a_retired_entry_response()
    {
        var log = Seed(102);
        var request = AuditExactEarlierEntry.Create(AuditHistoryCursor.FromLatest(log.ReviewRecent(100))!, "1")!;
        var verified = log.ReviewEarlier(request.Cursor)!;
        var visits = new AuditReviewVisit();
        object root = new();
        var first = visits.Begin(root)!;
        var delayed = new TaskCompletionSource<AuditVerifiedHistoryPage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = visits.ReadIfCurrentAsync(first, () => root, _ => delayed.Task);

        visits.Retire();
        Assert.NotNull(visits.Begin(root));
        delayed.SetResult(verified);
        Assert.Null(request.Select(await pending));
    }

    private AuditLogService Seed(int count)
    {
        string previous = string.Empty;
        using (var writer = new StreamWriter(LogPath))
        {
            for (int number = 1; number <= count; number++)
            {
                var row = new AuditEntry
                {
                    Sequence = number,
                    TimestampUtc = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(number),
                    Action = number % 2 == 0 ? "role.set" : "runtime.action.request",
                    Subject = "synthetic private field", Detail = "synthetic private field", PreviousHash = previous
                };
                previous = row.Hash = AuditLogService.ComputeHash(row);
                writer.WriteLine(JsonSerializer.Serialize(row, Json));
            }
        }
        File.WriteAllText(LogPath + ".head", JsonSerializer.Serialize(new { sequence = count, hash = previous }, Json));
        return new AuditLogService(LogPath);
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
