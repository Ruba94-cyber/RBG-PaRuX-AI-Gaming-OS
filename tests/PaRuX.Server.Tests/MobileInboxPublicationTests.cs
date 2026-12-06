using System.Text;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class MobileInboxPublicationTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("parux-mobile-inbox-").FullName;
    private string Inbox => Path.Combine(_root, MobileRuntimeDocumentEndpoints.InboxFolderName);
    private string Staging => Path.Combine(_root, MobileRuntimeDocumentEndpoints.StagingFolderName);

    public MobileInboxPublicationTests()
    {
        PaRuX.Server.Knowledge.LocalFileProtection.RestrictToCurrentUser(_root);
    }

    [Theory]
    [InlineData("POST", "/api/v2/mobile/documents", true)]
    [InlineData("GET", "/api/v2/mobile/documents/inbox-id/status", true)]
    [InlineData("PUT", "/api/v2/mobile/documents", false)]
    [InlineData("DELETE", "/api/v2/mobile/documents/inbox-id/status", false)]
    [InlineData("GET", "/api/v2/mobile/documents/inbox-id/file/status", false)]
    public void Paired_scope_remains_existing_exact_upload_and_folder_status_routes(string method, string path, bool allowed)
        => Assert.Equal(allowed, PairedDeviceEndpointPolicy.IsAllowed(method, path));

    [Fact]
    public async Task Concurrent_same_name_uploads_never_replace_an_existing_file_or_each_other()
    {
        Directory.CreateDirectory(Inbox);
        string previous = Path.Combine(Inbox, "notes.txt");
        await File.WriteAllTextAsync(previous, "older accepted document");

        int arrivals = 0;
        using var release = new ManualResetEventSlim();
        void AwaitBothFullyStaged()
        {
            if (Interlocked.Increment(ref arrivals) == 2)
            {
                try
                {
                    Assert.Equal(2, Directory.GetFiles(Staging).Length);
                    // Both writers have flushed but neither can publish yet. A folder scan
                    // sees only the older final file, not even a partial name.
                    Assert.Equal(previous, Assert.Single(Directory.GetFileSystemEntries(Inbox)));
                }
                finally { release.Set(); }
            }
            Assert.True(release.Wait(TimeSpan.FromSeconds(10)));
        }

        Task<string> one = Task.Run(() => Publish("first ordinary upload", AwaitBothFullyStaged));
        Task<string> two = Task.Run(() => Publish("second ordinary upload", AwaitBothFullyStaged));
        string[] names = await Task.WhenAll(one, two);

        Assert.Equal(new[] { "notes (2).txt", "notes (3).txt" }, names.Order(StringComparer.Ordinal));
        Assert.Equal("older accepted document", await File.ReadAllTextAsync(previous));
        Assert.Equal("first ordinary upload", await File.ReadAllTextAsync(Path.Combine(Inbox, names[0])));
        Assert.Equal("second ordinary upload", await File.ReadAllTextAsync(Path.Combine(Inbox, names[1])));
        Assert.Empty(Directory.GetFileSystemEntries(Staging));
    }

    [Fact]
    public async Task Cancellation_after_staging_leaves_no_final_or_owned_partial_and_preserves_older_files()
    {
        Directory.CreateDirectory(Inbox);
        string previous = Path.Combine(Inbox, "older.txt");
        await File.WriteAllTextAsync(previous, "keep older file");
        using var stop = new CancellationTokenSource();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Publish("complete but not published", () =>
        {
            string pending = Assert.Single(Directory.GetFiles(Staging));
            Assert.Equal("complete but not published", File.ReadAllText(pending));
            Assert.Equal(previous, Assert.Single(Directory.GetFiles(Inbox)));
            stop.Cancel();
        }, stop.Token));

        Assert.Equal(previous, Assert.Single(Directory.GetFileSystemEntries(Inbox)));
        Assert.Equal("keep older file", await File.ReadAllTextAsync(previous));
        Assert.Empty(Directory.GetFileSystemEntries(Staging));
    }

    [Fact]
    public async Task An_occupied_directory_name_does_not_get_overwritten()
    {
        string existing = Directory.CreateDirectory(Path.Combine(Inbox, "notes.txt")).FullName;
        Assert.Equal("notes (2).txt", await Publish("normal document"));
        Assert.True(Directory.Exists(existing));
        Assert.Equal("normal document", await File.ReadAllTextAsync(Path.Combine(Inbox, "notes (2).txt")));
    }

    [Fact]
    public async Task Unexpected_inbox_file_is_left_intact_and_upload_refused()
    {
        await File.WriteAllTextAsync(Inbox, "this is not the expected inbox folder");
        await Assert.ThrowsAsync<IOException>(() => Publish("unused"));
        Assert.Equal("this is not the expected inbox folder", await File.ReadAllTextAsync(Inbox));
        Assert.False(Directory.Exists(Staging));
    }

    [Fact]
    public async Task Published_file_remains_saved_if_folder_registration_or_start_fails()
    {
        string name = await Publish("saved even if indexing fails");
        Assert.Equal((string.Empty, false), MobileRuntimeDocumentEndpoints.TryStartInboxIndexing(
            () => throw new IOException("fixture"), _ => throw new InvalidOperationException()));
        Assert.Equal(("inbox-source", false), MobileRuntimeDocumentEndpoints.TryStartInboxIndexing(
            () => "inbox-source", _ => throw new InvalidOperationException("fixture")));
        Assert.Equal(("inbox-source", true), MobileRuntimeDocumentEndpoints.TryStartInboxIndexing(
            () => "inbox-source", id => id == "inbox-source"));
        Assert.Equal("saved even if indexing fails", await File.ReadAllTextAsync(Path.Combine(Inbox, name)));
    }

    private Task<string> Publish(string contents, Action? staged = null, CancellationToken ct = default) =>
        MobileRuntimeDocumentEndpoints.PublishUploadAsync(_root, "notes.txt", Encoding.UTF8.GetBytes(contents), ct, staged);

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
