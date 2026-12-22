using PaRuX.Contracts;

namespace PaRuX.Server.Workflow;

/// <summary>Owner-only projection; no collection text in the inventory itself.</summary>
internal static class GoalResearchScheduleView
{
    internal static IReadOnlyList<GoalResearchScheduleOverview> List(GoalResearchApprovalStore approvals, GoalResearchScheduleStore schedules)
    {
        var items = new List<GoalResearchScheduleOverview>();
        foreach (var revision in approvals.ListRevisions())
        {
            if (approvals.Read(revision) is not { } approval) continue;
            bool localDraft = approvals.ReadDraftRecipe(revision) is not null;
            try
            {
                items.Add(Overview(approval, schedules.Read(revision), localDraft));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                // An unreadable schedule must neither strand other approvals nor
                // masquerade as paused. Exact details still verify the journal.
                items.Add(Overview(approval, null, localDraft) with { StateUnavailable = true });
            }
        }
        return items.OrderByDescending(row => row.Approval.ApprovedUtc).ThenBy(row => row.Approval.Revision, StringComparer.Ordinal).ToArray();
    }

    internal static GoalResearchScheduleDetails? Read(GoalResearchApprovalStore approvals,
        GoalResearchScheduleStore schedules, string revision) =>
        ReadForOwnerReview(approvals, schedules, revision)?.Details;

    internal static (GoalResearchScheduleDetails Details, long PolicyRevision)? ReadForOwnerReview(
        GoalResearchApprovalStore approvals, GoalResearchScheduleStore schedules, string revision)
    {
        if (approvals.Read(revision) is not { } approval) return null;
        var state = schedules.Read(revision);
        return (Details(approval, state, approvals.ReadDraftRecipe(revision), schedules.ObjectsDirectory(revision)),
            state?.PolicyRevision ?? 0);
    }

    internal static GoalResearchScheduleDetails? SetEnabled(GoalResearchApprovalStore approvals,
        GoalResearchScheduleStore schedules, string revision, SetGoalResearchScheduleRequest? request)
    {
        if (request?.Enabled is not { } enabled || enabled && !request.ConfirmEnable)
            throw new InvalidGoalResearchRequestException("Review the exact saved revision before enabling its schedule.");
        return approvals.Read(revision) is { } approval
            ? Details(approval, schedules.SetEnabled(revision, enabled), approvals.ReadDraftRecipe(revision), schedules.ObjectsDirectory(revision)) : null;
    }

    internal static IReadOnlyList<MobileGoalResearchOverview> ListForPhone(GoalResearchApprovalStore approvals,
        GoalResearchScheduleStore schedules, string deviceId, bool canChange)
    {
        var items = new List<MobileGoalResearchOverview>();
        foreach (var revision in schedules.ListRevisions())
        {
            try
            {
                if (schedules.ReadForPhone(revision, deviceId) is not { } state
                    || approvals.Read(revision) is not { } approval)
                    continue;
                bool localDraft = approvals.ReadDraftRecipe(revision) is not null;
                items.Add(new(MobileOverview(approval, state, localDraft),
                    canChange, state.ShareDraftWithPhone));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                // A failed record cannot prove a grant. Do not count, identify or
                // disclose it to this phone, and do not strand other verified rows.
                // Exact detail and mutation calls still verify their own record.
            }
        }
        return items.OrderByDescending(item => item.Schedule.Approval.ApprovedUtc)
            .ThenBy(item => item.Schedule.Approval.Revision, StringComparer.Ordinal).ToArray();
    }

    internal static MobileGoalResearchDetails? ReadForPhone(GoalResearchApprovalStore approvals, GoalResearchScheduleStore schedules,
        string revision, string deviceId, bool canChange) =>
        approvals.Read(revision) is { } approval && schedules.ReadForPhone(revision, deviceId) is { } state
            ? MobileDetails(approval, state, canChange, approvals.ReadDraftRecipe(revision) is not null,
                exposeReviewedPolicy: canChange) : null;

    internal static MobileGoalResearchDetails? SetEnabledFromPhone(GoalResearchApprovalStore approvals, GoalResearchScheduleStore schedules,
        string revision, string deviceId, SetGoalResearchScheduleRequest? request, CancellationToken ct)
    {
        if (request?.Enabled is not { } enabled || enabled && !request.ConfirmEnable)
            throw new InvalidGoalResearchRequestException("Review the exact saved revision before enabling its schedule.");
        return approvals.Read(revision) is { } approval && schedules.SetEnabledFromPhone(revision, deviceId, enabled, ct) is { } state
            ? MobileDetails(approval, state, true, approvals.ReadDraftRecipe(revision) is not null) : null;
    }

    private static MobileGoalResearchDetails MobileDetails(GoalResearchScopeApproval approval,
        GoalResearchScheduleState state, bool canChange, bool localDraft, bool exposeReviewedPolicy = false)
    {
        var details = Details(approval, state);
        bool share = state.ShareDraftWithPhone;
        return new(new(MobileOverview(approval, state, localDraft), canChange, share), details.LastCollection,
            share ? ProjectDraft(state.LastCollection) : null,
            exposeReviewedPolicy ? ReviewedMobileGoalResearchScheduleChange.Version : null,
            exposeReviewedPolicy ? state.PolicyRevision : null);
    }

    private static GoalResearchScheduleOverview MobileOverview(GoalResearchScopeApproval approval,
        GoalResearchScheduleState state, bool localDraft)
    {
        var overview = Overview(approval, state, localDraft, includeCheckpoint: false);
        if (overview.LastOutcome != "draft_ready") return overview;
        bool ready = state.ShareDraftWithPhone &&
            state.LastCollection is { DraftResult: { Outcome: GoalResearchDraftOutcome.Ready, Draft: not null } } receipt &&
            state.LastSettledRun == receipt.Run;
        return ready ? overview : overview with { LastOutcome = "draft_finished" };
    }

    private static GoalResearchScheduleOverview Overview(GoalResearchScopeApproval approval,
        GoalResearchScheduleState? state, bool localDraft = false, bool includeCheckpoint = true) =>
        new(approval, state?.Enabled == true, state?.NextDueUtc, state?.ActiveRun is not null,
            state?.LastOutcome switch
            {
                GoalResearchRunOutcome.Completed => localDraft ? "draft_ready" : "collected",
                GoalResearchRunOutcome.Failed => "failed",
                GoalResearchRunOutcome.Interrupted => "interrupted",
                _ => null
            }, state?.ActiveRun?.RunId, state?.StopRequestedRunId is not null, state?.LastSettledRun?.RunId, localDraft,
            WaitingToResume: state?.ParkedForAvailability == true,
            LastCompletedCheckpoint: includeCheckpoint ? LastCheckpoint(state) : null);

    private static string? LastCheckpoint(GoalResearchScheduleState? state)
    {
        if (state?.ActiveRun is not { } active) return null;
        if (state.StagedDraft is { } draft && draft.Run == active)
        {
            if (draft.Draft.PrintableDesignRequested) return GoalResearchCheckpointNames.PrintableDraftSaved;
            if (state.StopRequestedRunId != active.RunId) return GoalResearchCheckpointNames.TextDraftSaved;
        }
        if (state.StagedExtraction?.Run == active) return GoalResearchCheckpointNames.EvidenceSelected;
        if (state.StagedCollection?.Run == active) return GoalResearchCheckpointNames.SourcesSaved;
        return null;
    }

    private static GoalResearchScheduleDetails Details(GoalResearchScopeApproval approval,
        GoalResearchScheduleState? state, GoalResearchDraftRecipe? recipe = null, string? objectsFolder = null)
    {
        var result = state?.LastCollection;
        var ownerDraft = recipe is null ? null : new GoalResearchOwnerDraft(recipe.PrivateGoal, recipe.MaximumIdeas,
            ProjectDraft(result, objectsFolder, includePrivateRouteEvidence: true), recipe.OutputFormat);
        return new(Overview(approval, state, recipe is not null),
            result is null ? null : new(result.Run.RunId, result.SavedUtc, result.Result), ownerDraft);
    }

    // The folder is given for the Desktop owner only: a phone never receives paths of this PC.
    private static GoalResearchSavedDraft? ProjectDraft(GoalResearchCollectionReceipt? latest, string? objectsFolder = null,
        bool includePrivateRouteEvidence = false)
    {
        if (latest?.DraftResult is not { } result) return null;
        var draft = result.Draft;
        string? localObjects = draft?.Ideas.Any(idea => idea.StlFile is not null) == true
            ? ExistingObjectsDirectory(objectsFolder) : null;
        return new(latest.Run.RunId, result.Outcome switch
        {
            GoalResearchDraftOutcome.Ready => "ready",
            GoalResearchDraftOutcome.NoEvidence => "no_evidence",
            GoalResearchDraftOutcome.ModelUnavailable => "model_unavailable",
            _ => "rejected"
        },
        draft?.Evidence.Select(quote => new GoalResearchDraftQuoteView(quote.SourceIndex, quote.Quote)).ToArray(),
        draft is null ? null : draft.Ideas.Select(idea => new GoalResearchDraftIdeaView(idea.Idea, idea.Uncertainty, idea.EvidenceIds,
            AvailablePrintablePair(localObjects, idea.StlFile), objectsFolder is null ? null : idea.SocialPost,
            idea.Design is { } design ? design with { Route = ProjectRoute(design.Route, includePrivateRouteEvidence) } : null,
            PrintablePairRecorded: idea.StlFile is not null,
            CitedHostCount: CountCitedHosts(idea.EvidenceIds, draft.Evidence, latest.Result.Pages))).ToArray(),
        draft?.ExtractionModel, draft?.SynthesisModel, draft?.ExtractionUsedFallback ?? false,
        draft?.SynthesisUsedFallback ?? false, ProjectRoute(draft?.ExtractionRoute, includePrivateRouteEvidence),
        ProjectRoute(draft?.SynthesisRoute, includePrivateRouteEvidence), draft?.PrintableDesignRequested ?? false,
        SocialDraftOnly: draft?.Ideas.Any(idea => idea.SocialPost is not null) == true);
    }

    private static string? ExistingObjectsDirectory(string? folder)
    {
        if (folder is null) return null;
        try
        {
            return GoalResearchApprovalStore.CheckDirectory(folder,
                () => new InvalidOperationException("The private generated output folder could not be verified."))
                ? folder : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return null;
        }
    }

    private static string? AvailablePrintablePair(string? folder, string? file)
    {
        if (folder is null || file is null || !GoalResearchObjects.IsFileName(file)) return null;
        string stl = Path.Combine(folder, file);
        try
        {
            return IsNonemptyOrdinaryFile(stl)
                && IsNonemptyOrdinaryFile(Path.ChangeExtension(stl, ".png")) ? stl : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static bool IsNonemptyOrdinaryFile(string path)
    {
        var info = new FileInfo(path);
        return info.Exists && (info.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == 0
            && info.Length > 0;
    }

    private static GoalResearchStageRouteView? ProjectRoute(GoalResearchStageRouteView? route, bool includePrivateEvidence) =>
        includePrivateEvidence || route is null ? route
            : route with { LaunchConfigurationFingerprint = null, VerifiedAtLaunchModelSha256 = null };

    // Count distinct hosts behind admitted citations, not distinct publishers
    // or independent confirmations. A larger count never proves a trend.
    internal static int? CountCitedHosts(IReadOnlyList<int> ids, IReadOnlyList<GoalResearchDraftQuote> quotes,
        IReadOnlyList<GoalResearchPage> pages)
    {
        if (ids.Count is < 1 or > 4) return null;
        var hosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (int id in ids)
        {
            if (id < 1 || id > quotes.Count) return null;
            int index = quotes[id - 1].SourceIndex;
            if (index < 1 || index > pages.Count || !Uri.TryCreate(pages[index - 1].Url, UriKind.Absolute, out Uri? uri)
                || uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort || uri.UserInfo.Length != 0
                || !GoalResearchDiscovery.TryNormalizeHost(uri.IdnHost, out string host))
                return null;
            hosts.Add(host);
        }
        return hosts.Count;
    }

}
