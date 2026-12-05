using PaRuX.Contracts;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace PaRuX.Server.Workflow;

internal enum GoalResearchRunOutcome { Completed = 1, Failed, Interrupted }

internal sealed record GoalResearchRunClaim(string Revision, Guid RunId, DateTimeOffset ClaimedUtc);
internal sealed record GoalResearchScheduleState(
    [property: JsonRequired] int Schema, [property: JsonRequired] string Revision, [property: JsonRequired] bool Enabled,
    [property: JsonRequired] DateTimeOffset? NextDueUtc, [property: JsonRequired] GoalResearchRunClaim? ActiveRun,
    [property: JsonRequired] GoalResearchRunOutcome? LastOutcome);
internal sealed record ClaimedGoalResearchRun(GoalResearchScopeApproval Approval, GoalResearchRunClaim Claim);

/// <summary>Private recurring schedule and claim journal. Does not dispatch I/O or recover an
/// orphaned claim: completion and recovery require proof of exact run ownership.</summary>
internal sealed class GoalResearchScheduleStore
{
    private const int Schema = 1;
    private const int MaximumStateBytes = 4096;
    private readonly GoalResearchApprovalStore _approvals;
    private readonly string _directory;
    private readonly TimeProvider _clock;
    private readonly object _gate = new();

    public GoalResearchScheduleStore(GoalResearchApprovalStore approvals)
        : this(approvals, Path.Combine(ServerState.StateDirectory, "goal-research-schedules"), TimeProvider.System) { }

    internal GoalResearchScheduleStore(GoalResearchApprovalStore approvals, string directory, TimeProvider clock)
    {
        _approvals = approvals;
        _directory = Path.GetFullPath(directory);
        _clock = clock;
    }

    internal GoalResearchScheduleState? Read(string revision) =>
        WithSchedule(revision, create: false, (_, state) => state);

    internal GoalResearchScheduleState SetEnabled(string revision, bool enabled) =>
        WithSchedule(revision, create: enabled, (approval, state) =>
        {
            state ??= new(Schema, revision, false, null, null, null);
            if (state.Enabled == enabled) return state; // Retrying enable must not move the next due time.
            var changed = state with
            {
                Enabled = enabled,
                NextDueUtc = enabled ? _clock.GetUtcNow().AddMinutes(approval.IntervalMinutes) : null,
            };
            // Pausing prevents new claims, but does not assert an in-flight run has stopped.
            Write(changed);
            return changed;
        });

    internal ClaimedGoalResearchRun? TryClaim(string revision) =>
        WithSchedule<ClaimedGoalResearchRun?>(revision, create: false, (approval, state) =>
        {
            var now = _clock.GetUtcNow();
            if (state is not { Enabled: true, ActiveRun: null, NextDueUtc: { } due } || now < due)
                return null;
            var claim = new GoalResearchRunClaim(revision, Guid.NewGuid(), now);
            // Collapse missed slots into one claim. Persist before returning any scope to run.
            Write(state with { ActiveRun = claim, NextDueUtc = now.AddMinutes(approval.IntervalMinutes), LastOutcome = null });
            return new(approval, claim);
        });

    internal bool TryComplete(GoalResearchRunClaim claim, GoalResearchRunOutcome outcome)
    {
        if (!Enum.IsDefined(outcome)) throw new ArgumentOutOfRangeException(nameof(outcome));
        return WithSchedule(claim.Revision, create: false, (_, state) =>
        {
            if (state?.ActiveRun != claim) return false;
            Write(state with { ActiveRun = null, LastOutcome = outcome });
            return true;
        });
    }

    private T WithSchedule<T>(string revision, bool create,
        Func<GoalResearchScopeApproval, GoalResearchScheduleState?, T> act)
    {
        lock (_gate)
        {
            var approval = _approvals.Read(revision)
                ?? throw new InvalidGoalResearchRequestException("No saved approval matches this revision.");
            if (!GoalResearchApprovalStore.CheckDirectory(_directory, InvalidState))
            {
                if (!create) return act(approval, null);
                Directory.CreateDirectory(_directory);
                if (!GoalResearchApprovalStore.CheckDirectory(_directory, InvalidState)) throw InvalidState();
            }

            // Serialize read/modify/write across Core instances. Never unlink the lease.
            string leasePath = Path.Combine(_directory, ".schedule-lease");
            IsRegularFile(leasePath);
            using var lease = new FileStream(leasePath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            return act(approval, ReadState(revision));
        }
    }

    private GoalResearchScheduleState? ReadState(string revision)
    {
        string path = StatePath(revision);
        if (!IsRegularFile(path)) return null;
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        long length = stream.Length;
        if (length is <= 0 or > MaximumStateBytes) throw InvalidState();
        byte[] bytes = new byte[(int)length];
        stream.ReadExactly(bytes);
        if (stream.ReadByte() != -1) throw InvalidState();
        GoalResearchScheduleState? state;
        try { state = JsonSerializer.Deserialize<GoalResearchScheduleState>(bytes); }
        catch (JsonException) { throw InvalidState(); }
        if (state is null || state.Schema != Schema || state.Revision != revision ||
            state.Enabled != state.NextDueUtc.HasValue || state.NextDueUtc == default(DateTimeOffset) ||
            state.LastOutcome is { } outcome && !Enum.IsDefined(outcome) ||
            state.ActiveRun is { } claim && (claim.Revision != revision || claim.RunId == Guid.Empty ||
                claim.ClaimedUtc == default || state.LastOutcome is not null))
            throw InvalidState();
        return state;
    }

    private void Write(GoalResearchScheduleState state)
    {
        string temporary = Path.Combine(_directory, ".schedule-" + Guid.NewGuid().ToString("N") + ".tmp");
        bool owned = false;
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                owned = true;
                JsonSerializer.Serialize(stream, state);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, StatePath(state.Revision), overwrite: true);
            owned = false;
        }
        finally
        {
            if (owned)
                try { File.Delete(temporary); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    private string StatePath(string revision) => Path.Combine(_directory, revision + ".json");

    private static bool IsRegularFile(string path)
    {
        FileAttributes attributes;
        try { attributes = File.GetAttributes(path); }
        catch (FileNotFoundException) { return false; }
        if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
            throw InvalidState();
        return true;
    }

    private static InvalidOperationException InvalidState() =>
        new("The saved research schedule could not be verified and was not changed.");
}
