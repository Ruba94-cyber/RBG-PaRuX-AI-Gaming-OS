using System;
using System.IO;
using System.Linq;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class MediaJobStoreLoadTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "parux-media-store-tests-" + Guid.NewGuid().ToString("N"));

    public MediaJobStoreLoadTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    [Fact]
    public void Malformed_json_is_moved_aside_and_loads_as_empty()
    {
        var store = new MediaJobStore(_root);
        File.WriteAllText(store.FilePath, "{ not json");

        Assert.Empty(store.Load());
        Assert.False(File.Exists(store.FilePath));
        Assert.Single(Directory.GetFiles(_root, MediaJobStore.FileName + ".damaged-*.bak"));
    }

    [Fact]
    public void A_locked_file_is_reported_unavailable_and_save_is_refused_without_changing_bytes()
    {
        var store = new MediaJobStore(_root);
        store.Save(() => new[] { Record("job-kept") });
        byte[] original = File.ReadAllBytes(store.FilePath);

        using (new FileStream(store.FilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.Throws<MediaJobStoreUnavailableException>(() => store.Load());
        }

        bool snapshotRead = false;
        Assert.Throws<MediaJobStoreUnavailableException>(() => store.Save(() =>
        {
            snapshotRead = true;
            return Array.Empty<MediaJobRecord>();
        }));

        Assert.False(snapshotRead);
        Assert.Equal(original, File.ReadAllBytes(store.FilePath));
        Assert.Empty(Directory.GetFiles(_root, MediaJobStore.FileName + ".damaged-*.bak"));
    }

    [Fact]
    public void A_successful_retry_loads_records_and_allows_save_after_the_lock_is_released()
    {
        var store = new MediaJobStore(_root);
        store.Save(() => new[] { Record("job-kept") });

        using (new FileStream(store.FilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Assert.Throws<MediaJobStoreUnavailableException>(() => store.Load());

        var loaded = store.Load();
        Assert.Single(loaded);
        Assert.Equal("job-kept", loaded[0].Id);

        store.Save(() => loaded.Append(Record("job-added")));

        Assert.Equal(new[] { "job-added", "job-kept" }, store.Load().Select(record => record.Id).OrderBy(id => id));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("""{"Jobs":null}""")]
    [InlineData("""{"Version":2,"Jobs":[]}""")]
    [InlineData("""{"Version":1,"Jobs":[{"Id":"job-kept"},null]}""")]
    [InlineData("""{"Version":1,"Jobs":[{"Id":"job-kept"},{"Id":"job-kept"}]}""")]
    [InlineData("""{"Version":1,"Jobs":[{"Id":"job-kept"},{"Id":"JOB-KEPT"}]}""")]
    [InlineData("""{"Version":1,"Jobs":[{"Id":"job-kept"},{"Id":" "}]}""")]
    [InlineData("""{"Version":1,"Jobs":[{"Id":"job-kept"},{"Id":"clip","ClientIds":null}]}""")]
    [InlineData("""{"Version":1,"Jobs":[{"Id":"job-kept"},{"Id":"clip","PromptIds":null}]}""")]
    [InlineData("""{"Version":1,"Jobs":[{"Id":"job-kept"},{"Id":"clip","VideoClips":null}]}""")]
    [InlineData("""{"Version":1,"Jobs":[{"Id":"job-kept"},{"Id":"clip","VideoClips":[null]}]}""")]
    public void Inconsistent_journal_does_not_publish_partial_records_or_allow_saving(string invalid)
    {
        var store = new MediaJobStore(_root);
        store.Save(() => new[] { Record("job-kept") });
        byte[] reviewed = File.ReadAllBytes(store.FilePath);
        Assert.Equal("job-kept", Assert.Single(store.Load()).Id);

        File.WriteAllText(store.FilePath, invalid);
        byte[] interrupted = File.ReadAllBytes(store.FilePath);
        var rejected = Assert.Throws<MediaJobStoreUnavailableException>(() => store.Load());
        Assert.Contains("Recovery and saving are disabled", rejected.Message);
        Assert.DoesNotContain(_root, rejected.Message);
        Assert.Throws<MediaJobStoreUnavailableException>(() =>
            store.Save(() => throw new InvalidOperationException("The refused store must not read the new snapshot.")));
        Assert.Equal(interrupted, File.ReadAllBytes(store.FilePath));
        Assert.Empty(Directory.GetFiles(_root, MediaJobStore.FileName + ".damaged-*.bak"));
        Assert.False(File.Exists(store.FilePath + ".tmp"));

        File.WriteAllBytes(store.FilePath, reviewed);
        Assert.Equal("job-kept", Assert.Single(store.Load()).Id);
        store.Save(() => new[] { Record("job-after-valid-reread") });
        Assert.Equal("job-after-valid-reread", Assert.Single(store.Load()).Id);
    }

    [Fact]
    public void Legacy_records_and_explicit_empty_version_one_journals_remain_readable()
    {
        var store = new MediaJobStore(_root);
        File.WriteAllText(store.FilePath, """{"Jobs":[{"Id":"legacy","VideoClipSeeds":null},{"Id":"independent"}]}""");
        Assert.Equal(new[] { "legacy", "independent" }, store.Load().Select(r => r.Id));
        File.WriteAllText(store.FilePath, """{"Version":1,"Jobs":[]}""");
        Assert.Empty(store.Load());
        store.Save(() => new[] { Record("new") });
        Assert.Equal("new", Assert.Single(store.Load()).Id);
    }

    [Fact]
    public void The_writer_limit_round_trips_and_an_overfull_saved_batch_is_not_partially_recovered()
    {
        var store = new MediaJobStore(_root);
        var records = Enumerable.Range(1, MediaJobStore.MaximumRecords + 1).Select(i => Record("job-" + i)).ToArray();
        store.Save(() => records);
        Assert.Equal(MediaJobStore.MaximumRecords, store.Load().Count);
        File.WriteAllText(store.FilePath, System.Text.Json.JsonSerializer.Serialize(new { Version = 1, Jobs = records }));
        byte[] before = File.ReadAllBytes(store.FilePath);
        Assert.Throws<MediaJobStoreUnavailableException>(() => store.Load());
        Assert.Throws<MediaJobStoreUnavailableException>(() => store.Save(() => records));
        Assert.Equal(before, File.ReadAllBytes(store.FilePath));
    }

    private static MediaJobRecord Record(string id)
    {
        DateTime now = DateTime.UtcNow;
        return new MediaJobRecord
        {
            Id = id,
            Type = "image",
            Owner = "test",
            Status = "queued",
            CreatedUtc = now,
            UpdatedUtc = now
        };
    }
}
