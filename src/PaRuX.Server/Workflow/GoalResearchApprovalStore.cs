using PaRuX.Contracts;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace PaRuX.Server.Workflow;

/// <summary>Private immutable approvals, separate from generic paired workflow records.
/// An approval does not start a run; scheduling must bind to its exact revision.</summary>
internal sealed class GoalResearchApprovalStore
{
    internal const int MinIntervalMinutes = 60;
    internal const int MaxIntervalMinutes = 30 * 24 * 60;
    private const int MaximumReceiptBytes = 16_384;
    internal const int MaximumApprovals = 64;
    private readonly string _directory;
    private readonly object _gate = new();

    public GoalResearchApprovalStore() : this(Path.Combine(ServerState.StateDirectory, "goal-research-approvals")) { }
    internal GoalResearchApprovalStore(string directory) => _directory = Path.GetFullPath(directory);

    // Only the private server-side receipt carries the goal. The existing public-scope
    // projection is shared with the page collector and paired-phone routes.
    private sealed record StoredApproval(string Revision, GoalResearchScope Scope, int IntervalMinutes,
        DateTimeOffset ApprovedUtc, GoalResearchDraftRecipe? Recipe = null)
    {
        internal GoalResearchScopeApproval ToPublicScope() => new(Revision, Scope, IntervalMinutes, ApprovedUtc);
    }

    internal GoalResearchScopeApproval Approve(ApproveGoalResearchScopeRequest? request) =>
        ApproveCore(request, null).ToPublicScope();

    internal GoalResearchScopeApproval ApproveDraft(ApproveGoalResearchScopeRequest? request,
        GoalResearchDraftRecipe recipe, bool confirmLocalDraft, Func<string, IDisposable>? acquireFreshScheduleLease = null)
    {
        if (!confirmLocalDraft)
            throw new InvalidGoalResearchRequestException("Review the private goal and local-only draft before saving.");
        return ApproveCore(request, ValidateRecipe(recipe), acquireFreshScheduleLease).ToPublicScope();
    }

    private StoredApproval ApproveCore(ApproveGoalResearchScopeRequest? request, GoalResearchDraftRecipe? recipe,
        Func<string, IDisposable>? acquireFreshScheduleLease = null)
    {
        if (request is not { ConfirmStandingScope: true }
            || request.IntervalMinutes is < MinIntervalMinutes or > MaxIntervalMinutes)
            throw new InvalidGoalResearchRequestException("Confirm the standing source scope and an interval from one hour to thirty days.");
        GoalResearchScope scope = GoalResearchBatch.ValidateScope(request.Scope);
        int intervalMinutes = request.IntervalMinutes;
        string revision = ComputeRevision(scope, intervalMinutes, recipe);
        var approval = new StoredApproval(revision, scope, intervalMinutes, DateTimeOffset.UtcNow, recipe);
        string destination = ReceiptPath(revision);
        lock (_gate)
        {
            var extant = ReadStored(revision);
            if (extant is not null) return ReuseOrRefuse(extant);
            Directory.CreateDirectory(_directory);
            if (!CheckDirectory()) throw InvalidReceipt();
            using var lease = AcquireLease();
            // The on-disk lease serializes the cap and create across Core instances.
            extant = ReadStored(revision);
            if (extant is not null) return ReuseOrRefuse(extant);
            using var freshSchedule = acquireFreshScheduleLease?.Invoke(revision);
            if (Directory.EnumerateFiles(_directory, "*.json").Take(MaximumApprovals).Count() >= MaximumApprovals)
                throw new InvalidOperationException("The saved approval limit was reached.");
            string temporary = Path.Combine(_directory, ".scope-" + Guid.NewGuid().ToString("N") + ".tmp");
            bool owned = false;
            try
            {
                using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    owned = true;
                    byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(approval);
                    if (bytes.Length > MaximumReceiptBytes)
                        throw new InvalidGoalResearchRequestException("The approved scope and private goal are too large to store.");
                    stream.Write(bytes);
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

        // A revision editor cannot inherit the schedule, outputs, or phone grant of an
        // earlier exact approval by accidentally reusing its digest.
        StoredApproval ReuseOrRefuse(StoredApproval existing) => acquireFreshScheduleLease is not null
            ? throw new InvalidOperationException("The exact draft revision is already approved.")
            : existing;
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

    internal GoalResearchScopeApproval? Read(string revision) => ReadStored(revision)?.ToPublicScope();

    internal GoalResearchDraftRecipe? ReadDraftRecipe(string revision) => ReadStored(revision)?.Recipe;

    private StoredApproval? ReadStored(string revision)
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
            StoredApproval approval = JsonSerializer.Deserialize<StoredApproval>(bytes) ?? throw InvalidReceipt();
            GoalResearchDraftRecipe? recipe = approval.Recipe is null ? null : ValidateRecipe(approval.Recipe);
            GoalResearchScope scope = GoalResearchBatch.ValidateScope(approval.Scope);
            if (approval.ApprovedUtc == default || approval.IntervalMinutes is < MinIntervalMinutes or > MaxIntervalMinutes
                || revision != approval.Revision || revision != ComputeRevision(scope, approval.IntervalMinutes, recipe))
                throw InvalidReceipt();
            return approval with { Scope = scope, Recipe = recipe };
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

    internal static GoalResearchDraftRecipe ValidateRecipe(GoalResearchDraftRecipe? recipe)
    {
        if (recipe is { OutputFormat: not (null or ApproveGoalResearchDraftRequest.SocialPostFormat) })
            throw new InvalidGoalResearchRequestException("Choose ideas or a local social-post draft.");
        if (recipe is null || recipe.Version != GoalResearchDraftRecipe.CurrentVersion
            || string.IsNullOrWhiteSpace(recipe.PrivateGoal) || recipe.PrivateGoal.Length > ApproveGoalResearchDraftRequest.MaximumPrivateGoalCharacters
            || recipe.MaximumIdeas is < 1 or > 10
            || recipe.PrivateGoal.Any(c => char.IsControl(c) && c is not ('\r' or '\n' or '\t')))
            throw new InvalidGoalResearchRequestException("Use a supported local draft with 1 to 10 ideas and a private goal up to 1024 characters.");
        // Reject unpaired surrogates rather than collapsing distinct goals to replacement characters
        // in JSON. Exact authored text, including whitespace, is bound by the approved revision.
        for (int i = 0; i < recipe.PrivateGoal.Length; i++)
        {
            if (!char.IsSurrogate(recipe.PrivateGoal[i])) continue;
            if (i + 1 >= recipe.PrivateGoal.Length || !char.IsSurrogatePair(recipe.PrivateGoal, i))
                throw new InvalidGoalResearchRequestException("The private goal contains unsupported text.");
            i++;
        }
        return recipe;
    }

    private static string ComputeRevision(GoalResearchScope scope, int intervalMinutes,
        GoalResearchDraftRecipe? recipe)
    {
        // Preserve the exact digest format of existing collection-only approvals.
        byte[] bytes = recipe is null
            ? JsonSerializer.SerializeToUtf8Bytes(new { Version = 1, Scope = scope, IntervalMinutes = intervalMinutes })
            : JsonSerializer.SerializeToUtf8Bytes(new { Version = 2, Scope = scope, IntervalMinutes = intervalMinutes, Recipe = recipe });
        return Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    }
}

/// <summary>Private input for a fixed read-only local drafting flow. It cannot grant permissions.</summary>
internal sealed record GoalResearchDraftRecipe(int Version, string PrivateGoal, int MaximumIdeas,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? OutputFormat = null)
{
    internal const int CurrentVersion = 1;
    internal bool IsSocial => OutputFormat == ApproveGoalResearchDraftRequest.SocialPostFormat;
}
