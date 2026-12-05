using PaRuX.Contracts;
using System.Security.Cryptography;
using System.Text.Json;

namespace PaRuX.Server.Workflow;

/// <summary>Private immutable approvals, separate from generic paired workflow records.
/// An approval does not start a run; scheduling must bind to its exact revision.</summary>
internal sealed class GoalResearchApprovalStore
{
    internal const int MinIntervalMinutes = 60;
    internal const int MaxIntervalMinutes = 30 * 24 * 60;
    private const int MaximumReceiptBytes = 8192;
    internal const int MaximumApprovals = 64;
    private readonly string _directory;
    private readonly object _gate = new();

    public GoalResearchApprovalStore() : this(Path.Combine(ServerState.StateDirectory, "goal-research-approvals")) { }
    internal GoalResearchApprovalStore(string directory) => _directory = Path.GetFullPath(directory);

    internal GoalResearchScopeApproval Approve(ApproveGoalResearchScopeRequest? request)
    {
        if (request is not { ConfirmStandingScope: true }
            || request.IntervalMinutes is < MinIntervalMinutes or > MaxIntervalMinutes)
            throw new InvalidGoalResearchRequestException("Confirm the standing source scope and an interval from one hour to thirty days.");
        GoalResearchScope scope = GoalResearchBatch.ValidateScope(request.Scope);
        int intervalMinutes = request.IntervalMinutes;
        string revision = ComputeRevision(scope, intervalMinutes);
        var approval = new GoalResearchScopeApproval(revision, scope, intervalMinutes, DateTimeOffset.UtcNow);
        string destination = ReceiptPath(revision);
        lock (_gate)
        {
            var extant = Read(revision);
            if (extant is not null) return extant;
            Directory.CreateDirectory(_directory);
            if (!CheckDirectory()) throw InvalidReceipt();
            using var lease = AcquireLease();
            // The on-disk lease serializes the cap and create across Core instances.
            extant = Read(revision);
            if (extant is not null) return extant;
            if (Directory.EnumerateFiles(_directory, "*.json").Take(MaximumApprovals).Count() >= MaximumApprovals)
                throw new InvalidOperationException("The saved approval limit was reached.");
            string temporary = Path.Combine(_directory, ".scope-" + Guid.NewGuid().ToString("N") + ".tmp");
            bool owned = false;
            try
            {
                using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    owned = true;
                    JsonSerializer.Serialize(stream, approval);
                    stream.Flush(flushToDisk: true);
                }
                File.Move(temporary, destination, overwrite: false);
                owned = false;
            }
            finally
            {
                if (owned)
                    try { File.Delete(temporary); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
        return approval;
    }

    private FileStream AcquireLease()
    {
        string path = Path.Combine(_directory, ".approval-lease");
        try
        {
            if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
                throw new InvalidOperationException("The approval lease is not a regular file.");
        }
        catch (FileNotFoundException) { }
        return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    internal IReadOnlyList<string> ListRevisions()
    {
        if (!CheckDirectory()) return [];
        var files = Directory.EnumerateFiles(_directory, "*.json").Take(MaximumApprovals + 1).ToArray();
        if (files.Length > MaximumApprovals) throw InvalidReceipt();
        return files.Select(Path.GetFileNameWithoutExtension).OfType<string>().Where(IsRevision).ToArray();
    }

    internal GoalResearchScopeApproval? Read(string revision)
    {
        if (!IsRevision(revision))
            throw new InvalidGoalResearchRequestException("Invalid approval revision.");
        if (!CheckDirectory()) return null;
        string path = ReceiptPath(revision);
        FileAttributes attributes;
        try { attributes = File.GetAttributes(path); }
        catch (FileNotFoundException) { return null; }
        if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
            throw InvalidReceipt();
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        long length = stream.Length;
        if (length is <= 0 or > MaximumReceiptBytes) throw InvalidReceipt();
        byte[] bytes = new byte[(int)length];
        stream.ReadExactly(bytes);
        if (stream.ReadByte() != -1) throw InvalidReceipt();

        try
        {
            GoalResearchScopeApproval approval = JsonSerializer.Deserialize<GoalResearchScopeApproval>(bytes) ?? throw InvalidReceipt();
            GoalResearchScope scope = GoalResearchBatch.ValidateScope(approval.Scope);
            if (approval.ApprovedUtc == default || approval.IntervalMinutes is < MinIntervalMinutes or > MaxIntervalMinutes
                || revision != approval.Revision || revision != ComputeRevision(scope, approval.IntervalMinutes))
                throw InvalidReceipt();
            return approval with { Scope = scope };
        }
        catch (Exception ex) when (ex is JsonException or InvalidGoalResearchRequestException)
        { throw InvalidReceipt(); }
    }

    private bool CheckDirectory() => CheckDirectory(_directory, InvalidReceipt);

    internal static bool CheckDirectory(string directory, Func<InvalidOperationException> invalid)
    {
        // Check existing ancestors even when the new store directory does not yet exist.
        bool missing = false;
        for (string? path = directory; path is not null; path = Path.GetDirectoryName(path))
        {
            FileAttributes attributes;
            try { attributes = File.GetAttributes(path); }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                missing = true;
                continue;
            }
            if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
                throw invalid();
        }
        return !missing;
    }

    internal static bool IsRevision(string revision) =>
        revision is { Length: 64 } && revision.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    private string ReceiptPath(string revision) => Path.Combine(_directory, revision + ".json");
    private static InvalidOperationException InvalidReceipt() =>
        new("The saved research approval could not be verified and was not changed.");

    private static string ComputeRevision(GoalResearchScope scope, int intervalMinutes) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
            new { Version = 1, Scope = scope, IntervalMinutes = intervalMinutes }))).ToLowerInvariant();
}
