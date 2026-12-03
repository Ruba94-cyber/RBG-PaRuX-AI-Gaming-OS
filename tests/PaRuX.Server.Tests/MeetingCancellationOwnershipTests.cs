using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using PaRuX.Contracts;
using PaRuX.Server.Meetings;
using PaRuX.Server.Orchestration;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class MeetingCancellationOwnershipTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "parux-meeting-cancel-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task Owner_HTTP_discard_reports_pending_and_signals_held_speech_without_removing_live_files()
    {
        var entered = NewSignal();
        var notified = NewSignal();
        var release = NewSignal();
        MeetingAssistantService meetings = Create(async (_, ct) =>
        {
            using var registration = ct.Register(() => notified.TrySetResult());
            entered.SetResult();
            await release.Task; // deliberately non-cooperative; no runtime/provider invoked
            return new TranscribeResponse { Text = "This late synthetic text must not publish." };
        });
        MeetingInfo m = meetings.Start("Held chunk", "en");
        string folder = Path.Combine(_root, "meetings", m.Id);
        await using WebApplication app = await Host(meetings);
        using HttpClient client = app.GetTestClient();
        string resource = "/api/v1/meetings/" + m.Id;
        Task<MeetingInfo> write = meetings.AddChunkAsync(m.Id, [1, 2, 3, 4], "fixture.wav", 0, CancellationToken.None);

        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(8));
            using HttpResponseMessage pending = await client.PostAsync(resource + "/cancel", null).WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal(HttpStatusCode.Accepted, pending.StatusCode);
            using JsonDocument body = JsonDocument.Parse(await pending.Content.ReadAsStringAsync());
            Assert.Equal("cancelling", body.RootElement.GetProperty("state").GetString());
            await notified.Task.WaitAsync(TimeSpan.FromSeconds(8));
            Assert.True(Directory.Exists(folder));
            Assert.Equal("cancelling", Assert.Single(meetings.List()).State);
            using HttpResponseMessage repeated = await client.PostAsync(resource + "/cancel", null);
            Assert.Equal(HttpStatusCode.Accepted, repeated.StatusCode);
            using HttpResponseMessage deletion = await client.DeleteAsync(resource);
            Assert.Equal(HttpStatusCode.Conflict, deletion.StatusCode);
            Assert.Equal("already_recording", Assert.Throws<MeetingException>(() => meetings.Start("Blocked", "en")).Code);
        }
        finally { release.TrySetResult(); }

        MeetingException cancelled = await Assert.ThrowsAsync<MeetingException>(() => write);
        Assert.Equal("cancelled", cancelled.Code);
        await WaitForNoMeetings(meetings);
        Assert.False(Directory.Exists(folder));

        MeetingInfo idle = meetings.Start("Idle", "en");
        using HttpResponseMessage done = await client.PostAsync("/api/v1/meetings/" + idle.Id + "/cancel", null);
        Assert.Equal(HttpStatusCode.NoContent, done.StatusCode);
        Assert.False(Directory.Exists(Path.Combine(_root, "meetings", idle.Id)));
    }

    [Fact]
    public async Task Discarded_notes_in_flight_cannot_register_a_source_or_publish_a_finished_meeting()
    {
        var model = new HeldCompletion();
        int registrations = 0;
        MeetingAssistantService meetings = Create((_, _) => Task.FromResult(new TranscribeResponse { Text = "Synthetic report." }),
            model, _ => { Interlocked.Increment(ref registrations); return "fixture-source"; });
        MeetingInfo m = meetings.Start("Held notes", "en");
        await meetings.AddChunkAsync(m.Id, [1, 2, 3, 4], "fixture.wav", 0, CancellationToken.None);
        string folder = Path.Combine(_root, "meetings", m.Id);
        Task<MeetingInfo> finish = meetings.FinishAsync(m.Id, true, CancellationToken.None);
        try
        {
            await model.Started.Task.WaitAsync(TimeSpan.FromSeconds(8));
            Assert.Equal(MeetingCancellationOutcome.Pending, meetings.Cancel(m.Id));
            await model.Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(8));
            Assert.True(Directory.Exists(folder));
            Assert.Equal(0, registrations);
        }
        finally { model.Release.TrySetResult(); }

        Assert.Equal("cancelled", (await Assert.ThrowsAsync<MeetingException>(() => finish)).Code);
        await WaitForNoMeetings(meetings);
        Assert.False(Directory.Exists(folder));
        Assert.Equal(0, registrations);
    }

    [Fact]
    public async Task Finish_registration_barrier_refuses_discard_without_claiming_finished_data_removed()
    {
        var entered = NewSignal();
        using var release = new ManualResetEventSlim();
        MeetingAssistantService meetings = Create((_, _) => Task.FromResult(new TranscribeResponse { Text = "Synthetic report." }),
            register: _ => { entered.SetResult(); release.Wait(TimeSpan.FromSeconds(8)); return "owned-source"; });
        MeetingInfo m = meetings.Start("Publishing", "en");
        await meetings.AddChunkAsync(m.Id, [1, 2, 3, 4], "fixture.wav", 0, CancellationToken.None);
        Task<MeetingInfo> finish = Task.Run(() => meetings.FinishAsync(m.Id, true, CancellationToken.None));
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(8));
            Assert.Equal("meeting_busy", Assert.Throws<MeetingException>(() => meetings.Cancel(m.Id)).Code);
            Assert.True(Directory.Exists(Path.Combine(_root, "meetings", m.Id)));
        }
        finally { release.Set(); }
        Assert.Equal("owned-source", (await finish).KnowledgeSourceId);
        Assert.Equal(MeetingCancellationOutcome.NotFound, meetings.Cancel(m.Id));
    }

    [Fact]
    public async Task A_disposable_filesystem_obstruction_returns_partial_failure_and_retry_confirms_cleanup()
    {
        MeetingAssistantService meetings = Create((_, _) => Task.FromResult(new TranscribeResponse { Text = "Fixture." }));
        MeetingInfo m = meetings.Start("Failed discard", "en");
        string folder = Path.Combine(_root, "meetings", m.Id);
        string saved = folder + ".saved";
        Directory.Move(folder, saved);
        File.WriteAllText(folder, "Unrelated inert obstruction.");
        await using WebApplication app = await Host(meetings);
        using HttpClient client = app.GetTestClient();
        string cancel = "/api/v1/meetings/" + m.Id + "/cancel";
        try
        {
            using HttpResponseMessage failed = await client.PostAsync(cancel, null);
            Assert.Equal(HttpStatusCode.InternalServerError, failed.StatusCode);
            using JsonDocument body = JsonDocument.Parse(await failed.Content.ReadAsStringAsync());
            Assert.Equal("meeting_discard_incomplete", body.RootElement.GetProperty("code").GetString());
            Assert.Equal("cancel_cleanup_failed", Assert.Single(meetings.List()).State);
            Assert.Equal("Unrelated inert obstruction.", File.ReadAllText(folder));
            Assert.True(Directory.Exists(saved));
        }
        finally
        {
            File.Delete(folder);
            Directory.Move(saved, folder);
        }
        using HttpResponseMessage retried = await client.PostAsync(cancel, null);
        Assert.Equal(HttpStatusCode.NoContent, retried.StatusCode);
        Assert.Empty(meetings.List());
        Assert.False(Directory.Exists(folder));
    }

    private MeetingAssistantService Create(Func<TranscribeRequest, CancellationToken, Task<TranscribeResponse>> speech,
        ILocalCompletionClient? model = null, Func<string, string?>? register = null)
    {
        var settings = new MeetingSettingsStore(Path.Combine(_root, "settings"));
        settings.Set(true, MeetingSettingsStore.RequiredConsentVersion);
        return new MeetingAssistantService(Path.Combine(_root, "meetings"), settings, speech, model,
            gamingActive: () => false, registerKnowledge: register);
    }

    private static async Task<WebApplication> Host(MeetingAssistantService meetings)
    {
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(meetings);
        WebApplication app = builder.Build();
        app.Use(async (context, next) =>
        {
            context.Connection.RemoteIpAddress = IPAddress.Loopback;
            context.Items["PaRuXOwner"] = "desktop";
            await next();
        });
        MeetingEndpoints.MapMeetingEndpoints(app);
        await app.StartAsync();
        return app;
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static async Task WaitForNoMeetings(MeetingAssistantService meetings)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        while (meetings.List().Count != 0) await Task.Delay(10, timeout.Token);
    }

    private sealed class HeldCompletion : ILocalCompletionClient
    {
        public TaskCompletionSource Started { get; } = NewSignal();
        public TaskCompletionSource Cancelled { get; } = NewSignal();
        public TaskCompletionSource Release { get; } = NewSignal();

        public async Task<CompletionResult> CompleteAsync(string systemPrompt, string userPrompt, CancellationToken ct)
        {
            using var registration = ct.Register(() => Cancelled.TrySetResult());
            Started.SetResult();
            await Release.Task;
            return CompletionResult.Ok("Late inert notes");
        }
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }
}
