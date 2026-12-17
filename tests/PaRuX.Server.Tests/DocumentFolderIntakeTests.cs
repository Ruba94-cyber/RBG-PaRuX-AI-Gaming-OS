using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class DocumentFolderIntakeTests : IDisposable
{
    private const string SourceId = "cce8bdff785349e78285e519ab8e937a";
    private readonly DirectoryInfo _fixture = Directory.CreateTempSubdirectory("parux-folder-intake-");
    private readonly DocumentFolderIntakeVisit _visits = new();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Exact_folder_remains_bound_through_optional_review_and_indexes_only_its_acknowledged_id(bool expectsConsent)
    {
        string path = _fixture.CreateSubdirectory("selected").FullName;
        using var visit = _visits.Begin(() => true)!;
        int registered = 0, consented = 0, indexed = 0;
        var result = await DocumentFolderIntake.RunAsync(path + Path.DirectorySeparatorChar, visit,
            (requested, consent, ct) =>
            {
                Assert.Equal(path, requested);
                Assert.Equal(visit.Token, ct);
                Assert.Equal(registered > 0, consent);
                if (registered++ == 0 && expectsConsent) throw new SensitiveFolderException("consent_required", "Synthetic folder");
                return Task.FromResult(Source(path));
            },
            (reviewed, reason, ct) =>
            {
                Assert.Equal(path, reviewed);
                Assert.Equal("Synthetic folder", reason);
                Assert.Equal(visit.Token, ct);
                consented++;
                return Task.FromResult(true);
            },
            (id, ct) =>
            {
                Assert.Equal(SourceId, id);
                Assert.Equal(visit.Token, ct);
                indexed++;
                return Task.CompletedTask;
            });
        Assert.Equal(DocumentFolderIntakeResult.IndexAcknowledged, result);
        Assert.Equal(expectsConsent ? 2 : 1, registered);
        Assert.Equal(expectsConsent ? 1 : 0, consented);
        Assert.Equal(1, indexed);
    }

    [Theory]
    [InlineData("before-registration")]
    [InlineData("registration")]
    [InlineData("consent")]
    [InlineData("confirmed-registration")]
    [InlineData("index-accepted")]
    public async Task Old_folder_intake_cannot_dispatch_or_publish_after_hide_and_reopen(string phase)
    {
        string path = _fixture.CreateSubdirectory("selected").FullName;
        using var lease = _visits.Begin(() => true)!;
        DocumentFolderIntakeVisit.Lease? newer = null;
        void Replace()
        {
            _visits.Retire();
            Assert.True(lease.Token.IsCancellationRequested);
            newer = _visits.Begin(() => true);
            Assert.NotNull(newer);
        }
        int registered = 0, consented = 0, indexed = 0;
        if (phase == "before-registration") Replace();
        try
        {
            var result = await DocumentFolderIntake.RunAsync(path, lease,
                (_, consent, _) =>
                {
                    registered++;
                    if (phase == "registration" || (phase == "confirmed-registration" && consent)) Replace();
                    if ((phase is "consent" or "confirmed-registration") && !consent)
                        throw new SensitiveFolderException("consent_required", "Synthetic");
                    return Task.FromResult(Source(path));
                },
                (_, _, _) =>
                {
                    consented++;
                    if (phase == "consent") Replace();
                    return Task.FromResult(true);
                },
                (_, _) =>
                {
                    indexed++;
                    if (phase == "index-accepted") Replace();
                    return Task.CompletedTask;
                });
            Assert.Equal(DocumentFolderIntakeResult.Retired, result);
            Assert.Equal(phase == "before-registration" ? 0 : phase == "confirmed-registration" ? 2 : 1, registered);
            Assert.Equal(phase is "consent" or "confirmed-registration" ? 1 : 0, consented);
            Assert.Equal(phase == "index-accepted" ? 1 : 0, indexed);
            Assert.NotNull(newer);

            lease.Dispose(); // the old callback must not release the new visit
            Assert.True(newer.IsCurrent());
            Assert.Null(_visits.Begin(() => true));
        }
        finally { newer?.Dispose(); }
    }

    [Theory]
    [InlineData("changed-path", (int)DocumentFolderIntakeResult.RegistrationUnconfirmed)]
    [InlineData("missing-id", (int)DocumentFolderIntakeResult.RegistrationUnconfirmed)]
    [InlineData("disabled", (int)DocumentFolderIntakeResult.RegisteredDisabled)]
    [InlineData("start-unavailable", (int)DocumentFolderIntakeResult.RegisteredIndexUnconfirmed)]
    [InlineData("blocked", (int)DocumentFolderIntakeResult.Blocked)]
    [InlineData("declined", (int)DocumentFolderIntakeResult.Cancelled)]
    public async Task Refused_or_unconfirmed_work_never_retries_or_claims_index_completion(
        string scenario, int expected)
    {
        string path = _fixture.CreateSubdirectory("selected").FullName;
        string other = _fixture.CreateSubdirectory("other").FullName;
        using var lease = _visits.Begin(() => true)!;
        int registrationCalls = 0, indexCalls = 0;
        var result = await DocumentFolderIntake.RunAsync(path, lease,
            (_, consent, _) =>
            {
                Assert.False(consent);
                registrationCalls++;
                var returned = Source(path);
                switch (scenario)
                {
                    case "changed-path": returned.FolderPath = other; break;
                    case "missing-id": returned.Id = ""; break;
                    case "disabled": returned.Enabled = false; break;
                    case "blocked": throw new SensitiveFolderException("sensitive_blocked", "Synthetic");
                    case "declined": throw new SensitiveFolderException("consent_required", "Synthetic");
                }
                return Task.FromResult(returned);
            },
            (_, _, _) => Task.FromResult(false),
            (_, _) =>
            {
                indexCalls++;
                throw new IOException("Synthetic start cannot be confirmed.");
            });
        Assert.Equal((DocumentFolderIntakeResult)expected, result);
        Assert.Equal(1, registrationCalls);
        Assert.Equal(scenario == "start-unavailable" ? 1 : 0, indexCalls);
    }

    [Fact]
    public async Task A_relative_picker_result_cannot_be_reinterpreted_under_the_current_directory()
    {
        using var lease = _visits.Begin(() => true)!;
        var result = await DocumentFolderIntake.RunAsync("relative-folder", lease,
            (_, _, _) => throw new InvalidOperationException("Unexpected registration."),
            (_, _, _) => throw new InvalidOperationException("Unexpected consent."),
            (_, _) => throw new InvalidOperationException("Unexpected indexing."));
        Assert.Equal(DocumentFolderIntakeResult.Invalid, result);
    }

    [Fact]
    public async Task Late_acknowledged_registration_after_navigation_never_starts_or_publishes()
    {
        using var lease = _visits.Begin(() => true)!;
        var pending = new TaskCompletionSource<RagSourceDto>(TaskCreationOptions.RunContinuationsAsynchronously);
        int starts = 0;
        var task = DocumentFolderIntake.RunAsync(_fixture.FullName, lease, (_, _, _) => pending.Task,
            (_, _, _) => throw new InvalidOperationException("Unexpected separate consent."),
            (_, _) => { starts++; return Task.CompletedTask; });
        Assert.False(task.IsCompleted);
        _visits.Retire();
        using var newVisit = _visits.Begin(() => true)!;
        pending.SetResult(Source(_fixture.FullName));
        Assert.Equal(DocumentFolderIntakeResult.Retired, await task);
        Assert.Equal(0, starts);
        Assert.True(newVisit.IsCurrent());
    }

    private static RagSourceDto Source(string path) => new() { Id = SourceId, FolderPath = path, Enabled = true };

    public void Dispose() => _fixture.Delete(recursive: true);
}
