using System.Text.Json;
using PaRuX.Contracts;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CorporateAuditEarlierHistoryTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("parux-older-audit-").FullName;
    private string LogPath => Path.Combine(_root, "audit.jsonl");
    private string Checkpoint => LogPath + ".head";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    [Fact]
    public void Exact_checkpoint_returns_two_older_redacted_windows_without_writes()
    {
        var log = Seed(205);
        var head = File.ReadAllBytes(Checkpoint);
        var original = File.ReadAllBytes(LogPath);
        var latest = log.ReviewRecent(100);
        var cursor = AuditHistoryCursor.FromLatest(latest)!;
        Assert.Equal(106, cursor.BeforeSequence);
        var previous = log.ReviewEarlier(cursor)!;
        Assert.True(previous.Matches(cursor));
        Assert.Equal(Enumerable.Range(6, 100).Reverse(), previous.Rows.Select(row => row.Sequence));
        Assert.Contains(previous.Rows, item => item.Category == AuditHistoryCategory.RoleChanged);
        var last = log.ReviewEarlier(previous.Next!)!;
        Assert.True(last.Matches(previous.Next!));
        Assert.Equal(new[] {5, 4, 3, 2, 1}, last.Rows.Select(row => row.Sequence));
        Assert.Null(last.Next);
        string payload = JsonSerializer.Serialize(previous, Json);
        Assert.DoesNotContain("unapproved synthetic subject", payload, StringComparison.Ordinal);
        Assert.DoesNotContain("unapproved synthetic detail", payload, StringComparison.Ordinal);
        Assert.DoesNotContain("role.set", payload, StringComparison.Ordinal);
        Assert.Equal(head, File.ReadAllBytes(Checkpoint));
        Assert.Equal(original, File.ReadAllBytes(LogPath));
    }

    [Fact]
    public void Terminal_wire_page_repeats_only_the_verified_request_cursor_without_redaction_loss()
    {
        var log = Seed(205);
        var initial = AuditHistoryCursor.FromLatest(log.ReviewRecent(100))!;
        var earlier = log.ReviewEarlier(initial)!;
        var final = log.ReviewEarlier(earlier.Next!)!;
        Assert.DoesNotContain("terminalCursor", JsonSerializer.Serialize(earlier, Json), StringComparison.Ordinal);

        string wire = JsonSerializer.Serialize(final, Json);
        var decoded = JsonSerializer.Deserialize<AuditVerifiedHistoryPage>(wire, Json)!;
        Assert.Equal(earlier.Next, decoded.TerminalCursor);
        Assert.True(decoded.Matches(earlier.Next!));
        Assert.DoesNotContain("unapproved synthetic subject", wire, StringComparison.Ordinal);
        Assert.DoesNotContain("unapproved synthetic detail", wire, StringComparison.Ordinal);
        Assert.DoesNotContain("role.set", wire, StringComparison.Ordinal);
    }

    [Fact]
    public void Later_committed_append_invalidates_original_checkpoint_without_rewriting_it()
    {
        var log = Seed(102);
        var cursor = AuditHistoryCursor.FromLatest(log.ReviewRecent(100))!;
        log.Append("role.set", "synthetic", null);
        var head = File.ReadAllBytes(Checkpoint);
        Assert.Null(log.ReviewEarlier(cursor));
        Assert.NotNull(log.ReviewEarlier(AuditHistoryCursor.FromLatest(log.ReviewRecent(100))!));
        Assert.Equal(head, File.ReadAllBytes(Checkpoint));
    }

    [Fact]
    public void A_corrupt_row_outside_the_requested_page_blocks_the_entire_response()
    {
        var log = Seed(205);
        var cursor = AuditHistoryCursor.FromLatest(log.ReviewRecent(100))!;
        string[] lines = File.ReadAllLines(LogPath);
        lines[^1] = "unreadable synthetic record";
        File.WriteAllLines(LogPath, lines);
        Assert.Null(log.ReviewEarlier(cursor));
        Assert.Contains("unreadable synthetic record", File.ReadAllText(LogPath), StringComparison.Ordinal);
    }

    [Fact]
    public void Invalid_cursor_and_incomplete_checkpoint_cannot_return_older_rows()
    {
        var log = Seed(102);
        var cursor = AuditHistoryCursor.FromLatest(log.ReviewRecent(100))!;
        Assert.Null(log.ReviewEarlier(cursor with { HeadHash = new string('0', 64) }));
        Assert.Null(log.ReviewEarlier(cursor with { BeforeSequence = int.MaxValue }));
        Assert.Null(log.ReviewEarlier(cursor with { BeforeSequence = 1 }));
        File.Delete(Checkpoint);
        Assert.Null(AuditHistoryCursor.FromLatest(log.ReviewRecent(100)));
        Assert.Null(log.ReviewEarlier(cursor));
    }

    [Fact]
    public void Client_will_not_accept_out_of_order_rows_or_a_replacement_head()
    {
        var log = Seed(205);
        var cursor = AuditHistoryCursor.FromLatest(log.ReviewRecent(100))!;
        var earlier = log.ReviewEarlier(cursor)!;
        Assert.False((earlier with { Rows = earlier.Rows.Reverse().ToArray() }).Matches(cursor));
        Assert.False((earlier with { Next = earlier.Next! with { HeadHash = new string('0', 64) } }).Matches(cursor));
        Assert.False((earlier with { Rows = [] }).Matches(cursor));
    }

    private AuditLogService Seed(int count)
    {
        string previous = string.Empty;
        using (var writer = new StreamWriter(LogPath))
        {
            for (int i = 1; i <= count; i++)
            {
                var row = new AuditEntry
                {
                    Sequence = i, TimestampUtc = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(i),
                    Action = (i % 2 == 0) ? "role.set" : "runtime.action.request",
                    Subject = "unapproved synthetic subject", Detail = "unapproved synthetic detail", PreviousHash = previous
                };
                previous = row.Hash = AuditLogService.ComputeHash(row);
                writer.WriteLine(JsonSerializer.Serialize(row, Json));
            }
        }
        File.WriteAllText(Checkpoint, JsonSerializer.Serialize(new { sequence = count, hash = previous }, Json));
        return new AuditLogService(LogPath);
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
