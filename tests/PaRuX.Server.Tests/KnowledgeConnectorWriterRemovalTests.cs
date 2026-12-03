using System.Text.Json;
using PaRuX.Contracts;
using PaRuX.Server.Knowledge;
using PaRuX.Server.Meetings;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class KnowledgeConnectorWriterRemovalTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "parux-connector-writer-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task Web_removal_neither_unregisters_nor_cancels_an_active_fixture_fetch()
    {
        string root = Path.Combine(_root, "web");
        string folder = Path.Combine(root, "source");
        string manifests = Path.Combine(_root, "manifests");
        Directory.CreateDirectory(folder);
        Directory.CreateDirectory(manifests);
        string file = Path.Combine(folder, "doc.txt");
        File.WriteAllText(file, "Existing locally saved fixture notes.");
        string id = "webfixture";
        string manifestPath = Path.Combine(manifests, id + ".json");
        File.WriteAllText(manifestPath, JsonSerializer.Serialize(new WebSourceManifest
        {
            Id = id, Folder = folder, Url = "https://example.invalid/fixture"
        }));
        byte[] previousManifest = File.ReadAllBytes(manifestPath);
        int unregistrations = 0;
        using var releaseFetch = new ManualResetEventSlim();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var unregistrationEntered = new ManualResetEventSlim();
        using var releaseUnregistration = new ManualResetEventSlim();
        var web = new WebKnowledgeSources(manifests, root,
            _ => throw new InvalidOperationException("No live source registration."),
            _ =>
            {
                Interlocked.Increment(ref unregistrations);
                unregistrationEntered.Set();
                releaseUnregistration.Wait(TimeSpan.FromSeconds(8));
            },
            _ => false, offlineBlocked: () => false, gamingActive: () => false,
            crawlerFactory: _ =>
            {
                started.TrySetResult();
                releaseFetch.Wait(TimeSpan.FromSeconds(8));
                // Stop at the controlled factory; no crawler, network or external asset is used.
                throw new IOException("Fixture transport was not started.");
            });

        Assert.NotNull(web.Resync(id));
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(8));
            Assert.Throws<KnowledgeIndexBusyException>(() => web.Remove(id));
            Assert.Equal(0, unregistrations);
            Assert.Equal(previousManifest, File.ReadAllBytes(manifestPath));
            Assert.Equal("Existing locally saved fixture notes.", File.ReadAllText(file));
        }
        finally { releaseFetch.Set(); }
        await web.WaitAsync(id).WaitAsync(TimeSpan.FromSeconds(8));

        Task<bool> removal = Task.Run(() => web.Remove(id));
        try
        {
            Assert.True(unregistrationEntered.Wait(TimeSpan.FromSeconds(8)));
            Assert.Throws<KnowledgeIndexBusyException>(() => web.Resync(id));
            Assert.Throws<KnowledgeIndexBusyException>(() => web.Remove(id));
        }
        finally { releaseUnregistration.Set(); }

        Assert.True(await removal.WaitAsync(TimeSpan.FromSeconds(8)));
        Assert.Equal(1, unregistrations);
        Assert.False(File.Exists(manifestPath));
        Assert.True(File.Exists(file)); // unowned file remains
    }

    [Fact]
    public async Task Meeting_delete_does_not_cancel_a_held_writer_or_remove_its_folder_until_retry()
    {
        var settings = new MeetingSettingsStore(Path.Combine(_root, "settings"));
        settings.Set(true, MeetingSettingsStore.RequiredConsentVersion);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        string meetings = Path.Combine(_root, "meetings");
        var service = new MeetingAssistantService(meetings, settings, async (_, ct) =>
        {
            entered.SetResult();
            await release.Task.WaitAsync(ct);
            return new TranscribeResponse { Text = "Local fake transcript contents." };
        }, completion: null, gamingActive: () => false);
        MeetingInfo session = service.Start("Fixture", "en");
        Task<MeetingInfo> write = service.AddChunkAsync(session.Id, [1, 2, 3, 4], "fixture.wav", 0, CancellationToken.None);

        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(8));
            Assert.Throws<KnowledgeIndexBusyException>(() => service.Delete(session.Id));
            Assert.True(Directory.Exists(Path.Combine(meetings, session.Id)));
            Assert.Equal("recording", Assert.Single(service.List()).State);
        }
        finally { release.TrySetResult(); }

        await write.WaitAsync(TimeSpan.FromSeconds(8));
        Assert.Contains("Local fake transcript contents.", service.Read(session.Id)!.Value.Transcript);
        Assert.True(service.Delete(session.Id));
        Assert.Empty(service.List());
        Assert.False(Directory.Exists(Path.Combine(meetings, session.Id)));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }
}
