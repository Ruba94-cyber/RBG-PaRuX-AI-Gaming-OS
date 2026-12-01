using System.Text.Json;
using PaRuX.Contracts;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

/// <summary>Disk-only history acceptance: no model loads, GPU leases or network.</summary>
public sealed class GroupChatHistoryStoreTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "parux-group-history-" + Guid.NewGuid().ToString("N"));
    private GroupChatHistoryStore Store() => new(_directory);

    private static GroupChatHistoryStore.Record Record(string status = "running")
    {
        var s = new GroupChatStatus
        {
            Id = Guid.NewGuid().ToString("N"), Status = status, Stage = "Testing",
            CreatedUtc = DateTime.UtcNow, UpdatedUtc = DateTime.UtcNow,
            Turns = new() { new() { Label = "Model A", Response = "First response" } }
        };
        return new(s, "Owner question", "Explicit reference",
            new() { new("a.gguf", "Model A"), new("b.gguf", "Model B") });
    }

    [Theory]
    [InlineData("queued")]
    [InlineData("running")]
    [InlineData("restoring")]
    public void Restart_preserves_completed_speakers_and_marks_interrupted(string phase)
    {
        var record = Record(phase);
        Store().Save(record, create: true);
        var restored = Assert.Single(Store().Load());
        Assert.Equal(record.Status.Id, restored.Status.Id);
        Assert.Equal("failed", restored.Status.Status);
        Assert.Contains("Interrupted", restored.Status.Stage);
        Assert.Equal("First response", Assert.Single(restored.Status.Turns).Response);
        Assert.Equal(record.Prompt, restored.Prompt);
        Assert.Equal(record.SharedContext, restored.SharedContext);
        Assert.Equal(new[] { "Model A", "Model B" }, restored.Participants.Select(p => p.Label));
    }

    [Fact]
    public void Completed_verdict_and_stale_state_round_trip_without_replaying_models()
    {
        var record = Record("completed");
        record.Status.Turns.Add(new() { Label = "Model B", Response = "Second response" });
        record.Status.Verdict = new() { Answer = "Combined", Disagreements = new() { "Tradeoff" }, SupportedBy = new() { "Model A" } };
        Store().Save(record, create: true);
        var result = Assert.Single(Store().Load());
        Assert.Equal("completed", result.Status.Status);
        Assert.Equal("Combined", result.Status.Verdict!.Answer);
        Assert.Equal("Tradeoff", Assert.Single(result.Status.Verdict.Disagreements));
        record.Status.Verdict = null;
        record.Status.Turns[1].Stale = true;
        Store().Save(record);
        result = Assert.Single(Store().Load());
        Assert.Null(result.Status.Verdict);
        Assert.True(result.Status.Turns[1].Stale);
    }

    [Fact]
    public void Oversize_write_does_not_replace_last_valid_checkpoint()
    {
        var record = Record();
        Store().Save(record, create: true);
        record.Status.Turns[0].Response = new string('x', GroupChatHistoryStore.MaxRecordBytes + 1);
        Assert.Throws<IOException>(() => Store().Save(record));
        Assert.Equal("First response", Assert.Single(Assert.Single(Store().Load()).Status.Turns).Response);
    }

    [Fact]
    public void Invalid_record_does_not_hide_valid_history_or_get_silently_deleted()
    {
        var record = Record();
        Store().Save(record, create: true);
        string broken = Path.Combine(_directory, Guid.NewGuid().ToString("N") + ".json");
        File.WriteAllText(broken, "{broken");
        Assert.Equal(record.Status.Id, Assert.Single(Store().Load()).Status.Id);
        Assert.True(File.Exists(broken));
    }

    [Fact]
    public void Delete_is_durable_and_invalid_ids_cannot_escape_the_archive()
    {
        var record = Record("cancelled");
        Store().Save(record, create: true);
        Assert.Throws<InvalidDataException>(() => Store().Delete("../outside"));
        Store().Delete(record.Status.Id);
        Assert.Empty(Store().Load());
    }

    [Fact]
    public void Existing_id_cannot_be_overwritten_by_create()
    {
        var record = Record();
        Store().Save(record, create: true);
        Assert.Throws<InvalidOperationException>(() => Store().Save(record, create: true));
        Assert.Equal(record.Status.Id, Assert.Single(Store().Load()).Status.Id);
    }

    public void Dispose()
    {
        try { Directory.Delete(_directory, recursive: true); } catch { }
    }
}
