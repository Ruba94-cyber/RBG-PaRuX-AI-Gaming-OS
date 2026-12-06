using PaRuX.Contracts;
using System.Security.Cryptography;
using System.Text.Json;

namespace PaRuX.Server.Workflow;

/// <summary>Bounded local inbox. Only an explicit Desktop review can turn a proposal into a
/// standing approval. Nothing in this store can grant phone access or start a schedule.</summary>
internal sealed class GoalResearchProposalStore
{
    private const int Capacity = 16;
    private const int PerPhoneCapacity = 4;
    private const int RecentCapacity = 64;
    private const int PerPhoneRecentCapacity = 16;
    private const int MaximumBytes = Capacity * 16_384 + RecentCapacity * 512;
    private static readonly TimeSpan Lifetime = TimeSpan.FromHours(24);
    private readonly string _directory;
    private readonly TimeProvider _clock;
    private readonly object _gate = new();

    public GoalResearchProposalStore()
        : this(Path.Combine(ServerState.StateDirectory, "goal-research-proposals"), TimeProvider.System) { }
    internal GoalResearchProposalStore(string directory, TimeProvider clock)
    {
        _directory = Path.GetFullPath(directory);
        _clock = clock;
    }

    private sealed record Entry(string Id, string DeviceId, DateTimeOffset SubmittedUtc,
        SubmitGoalResearchProposalRequest? Request, Guid? ReviewedRequestId = null)
    {
        internal Guid RequestId => Request?.RequestId ?? ReviewedRequestId.GetValueOrDefault();
        internal DateTimeOffset ExpiresUtc => SubmittedUtc.Add(Lifetime);
    }

    internal GoalResearchProposalReceipt Submit(string deviceId, SubmitGoalResearchProposalRequest request, CancellationToken ct)
    {
        if (!GoalResearchScheduleStore.IsDeviceId(deviceId))
            throw new InvalidGoalResearchRequestException("A currently paired operator is required.");
        request = Validate(request);
        return WithInbox(true, (entries, now) =>
        {
            ct.ThrowIfCancellationRequested();
            var existing = entries.Find(row => row.DeviceId == deviceId && row.RequestId == request.RequestId);
            if (existing is not null)
            {
                if (existing.ReviewedRequestId.HasValue)
                    throw new InvalidGoalResearchRequestException("That request ID is no longer pending review.");
                if (existing.Id != ComputeId(deviceId, request, existing.SubmittedUtc)) throw new InvalidGoalResearchRequestException("That request ID already belongs to a different proposal.");
                if (existing.ExpiresUtc <= now) throw new InvalidGoalResearchRequestException("That proposal expired.");
                return Receipt(existing);
            }
            // There is no background job. Prune expirations on the next accepted submission.
            var recent = entries.Where(row => row.ExpiresUtc > now).ToList();
            if (recent.Count >= RecentCapacity || recent.Count(row => row.DeviceId == deviceId) >= PerPhoneRecentCapacity
                || recent.Count(row => row.Request is not null) >= Capacity
                || recent.Count(row => row.Request is not null && row.DeviceId == deviceId) >= PerPhoneCapacity)
                throw new InvalidOperationException("The proposal inbox is full.");
            var next = new Entry(ComputeId(deviceId, request, now), deviceId, now, request);
            recent.Add(next);
            Write(recent, ct);
            return Receipt(next);
        });
    }

    internal IReadOnlyList<GoalResearchProposalReview> ListForOwner() =>
        WithInbox(false, (entries, now) => entries.Where(row => row.Request is not null && row.ExpiresUtc > now)
            .OrderByDescending(row => row.SubmittedUtc).ThenBy(row => row.Id, StringComparer.Ordinal).Select(row =>
                new GoalResearchProposalReview(row.Id, row.DeviceId, row.SubmittedUtc, row.ExpiresUtc, row.Request!.Scope,
                    row.Request.IntervalMinutes, row.Request.PrivateGoal, row.Request.MaximumIdeas)).ToArray());

    internal GoalResearchProposalDecision? Review(string id, ReviewGoalResearchProposalRequest request,
        Func<string, bool> currentOperator, GoalResearchApprovalStore approvals, CancellationToken ct)
    {
        if (!GoalResearchApprovalStore.IsRevision(id) || request is not { ConfirmReview: true, Approve: { } accept })
            throw new InvalidGoalResearchRequestException("Review this exact pending proposal before deciding.");
        return WithInbox<GoalResearchProposalDecision?>(false, (entries, now) =>
        {
            ct.ThrowIfCancellationRequested();
            int index = entries.FindIndex(row => row.Id == id && row.Request is not null && row.ExpiresUtc > now);
            if (index < 0) return null;
            Entry chosen = entries[index];
            string? revision = null;
            if (accept)
            {
                if (!currentOperator(chosen.DeviceId))
                    throw new InvalidGoalResearchRequestException("The proposing phone is no longer an active operator.");
                var details = chosen.Request!;
                ct.ThrowIfCancellationRequested();
                revision = approvals.ApproveDraft(new(details.Scope, details.IntervalMinutes, true),
                    new(GoalResearchDraftRecipe.CurrentVersion, details.PrivateGoal, details.MaximumIdeas), true).Revision;
            }
            // Replace the private proposal with an expiring request ID in the same atomic
            // write. A lost HTTP response must not reopen an owner-reviewed decision.
            // If this write fails after approval, that immutable revision is idempotent.
            entries[index] = chosen with { Request = null, ReviewedRequestId = chosen.RequestId };
            Write(entries, ct);
            return new(id, accept ? "approved" : "dismissed", revision);
        });
    }

    private string InboxPath => Path.Combine(_directory, "inbox.json");

    private T WithInbox<T>(bool create, Func<List<Entry>, DateTimeOffset, T> act)
    {
        lock (_gate)
        {
            if (!GoalResearchApprovalStore.CheckDirectory(_directory, InvalidInbox))
            {
                if (!create) return act([], _clock.GetUtcNow());
                Directory.CreateDirectory(_directory);
                if (!GoalResearchApprovalStore.CheckDirectory(_directory, InvalidInbox)) throw InvalidInbox();
            }
            string lease = Path.Combine(_directory, ".inbox-lease");
            IsRegular(lease);
            using var guard = new FileStream(lease, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            return act(Read(), _clock.GetUtcNow());
        }
    }

    private List<Entry> Read()
    {
        if (!IsRegular(InboxPath)) return [];
        using var file = new FileStream(InboxPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (file.Length is <= 0 or > MaximumBytes) throw InvalidInbox();
        byte[] bytes = new byte[file.Length];
        file.ReadExactly(bytes);
        if (file.ReadByte() != -1) throw InvalidInbox();
        try
        {
            var entries = JsonSerializer.Deserialize<List<Entry>>(bytes) ?? throw InvalidInbox();
            if (entries.Count > RecentCapacity) throw InvalidInbox();
            var ids = new HashSet<(string, Guid)>();
            var receiptIds = new HashSet<string>(StringComparer.Ordinal);
            int pending = 0;
            for (int i = 0; i < entries.Count; i++)
            {
                var row = entries[i];
                if (row is null || !GoalResearchScheduleStore.IsDeviceId(row.DeviceId)
                    || row.SubmittedUtc == default || row.SubmittedUtc > DateTimeOffset.MaxValue - Lifetime
                    || !GoalResearchApprovalStore.IsRevision(row.Id) || !receiptIds.Add(row.Id)
                    || row.RequestId == Guid.Empty || !ids.Add((row.DeviceId, row.RequestId)))
                    throw InvalidInbox();
                if (row.ReviewedRequestId.HasValue)
                {
                    if (row.Request is not null) throw InvalidInbox();
                    continue;
                }
                var request = Validate(row.Request);
                if (++pending > Capacity || row.Id != ComputeId(row.DeviceId, request, row.SubmittedUtc)) throw InvalidInbox();
                entries[i] = row with { Request = request };
            }
            return entries;
        }
        catch (Exception ex) when (ex is JsonException or InvalidGoalResearchRequestException) { throw InvalidInbox(); }
    }

    private void Write(List<Entry> entries, CancellationToken ct)
    {
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(entries);
        if (bytes.Length > MaximumBytes) throw InvalidInbox();
        string temp = Path.Combine(_directory, ".research-proposal-" + Guid.NewGuid().ToString("N") + ".tmp");
        bool owned = false;
        try
        {
            using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                owned = true;
                file.Write(bytes);
                file.Flush(flushToDisk: true);
            }
            ct.ThrowIfCancellationRequested();
            File.Move(temp, InboxPath, overwrite: true);
            owned = false;
        }
        finally
        {
            if (owned)
                try { File.Delete(temp); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    private static SubmitGoalResearchProposalRequest Validate(SubmitGoalResearchProposalRequest? request)
    {
        if (request is null || request.RequestId == Guid.Empty ||
            request.IntervalMinutes is < GoalResearchApprovalStore.MinIntervalMinutes or > GoalResearchApprovalStore.MaxIntervalMinutes)
            throw new InvalidGoalResearchRequestException("Check the proposed request and its cadence.");
        GoalResearchApprovalStore.ValidateRecipe(new(GoalResearchDraftRecipe.CurrentVersion, request.PrivateGoal, request.MaximumIdeas));
        return request with { Scope = GoalResearchBatch.ValidateScope(request.Scope) };
    }

    private static GoalResearchProposalReceipt Receipt(Entry row) =>
        new(row.RequestId, row.Id, "pending_review", row.ExpiresUtc);

    private static string ComputeId(string deviceId, SubmitGoalResearchProposalRequest request, DateTimeOffset submittedUtc) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { Version = 1, DeviceId = deviceId, SubmittedUtc = submittedUtc, Request = request })))
            .ToLowerInvariant();

    private static bool IsRegular(string path)
    {
        try
        {
            if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
                throw InvalidInbox();
            return true;
        }
        catch (FileNotFoundException) { return false; }
    }

    private static InvalidOperationException InvalidInbox() => new("The research proposal inbox could not be verified.");
}
