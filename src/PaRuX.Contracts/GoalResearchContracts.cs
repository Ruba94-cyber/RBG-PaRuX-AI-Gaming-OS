using System.Text.Json.Serialization;

namespace PaRuX.Contracts;

/// <summary>Exact public search text and domain reviewed by the Desktop owner. No goal or private inputs.</summary>
public sealed record GoalResearchDiscoveryRequest(string SearchPhrase, string ApprovedHost, bool ConfirmPublicSearch);

public sealed record GoalResearchLead(string Title, string Url, string Snippet);

/// <summary>Candidate links only. RetrievedUtc is not a publication date or proof of a trend.</summary>
public sealed record GoalResearchDiscoveryResult(string ApprovedHost, DateTimeOffset RetrievedUtc,
    IReadOnlyList<GoalResearchLead> Leads);

/// <summary>One reviewed candidate URL. Confirmation permits that GET only, not a redirect.</summary>
public sealed record GoalResearchPageRequest(string ApprovedHost, string Url, bool ConfirmPageRead);

/// <summary>Date or UTC timestamp explicitly declared by the source, not a verified publication fact.</summary>
public sealed record GoalResearchDeclaredPublication(string Value, string Precision);

/// <summary>Observed page text. RetrievedUtc is never a substitute for the declared publication date.</summary>
public sealed record GoalResearchPage(string Url, string Title, string Excerpt, bool Truncated, DateTimeOffset RetrievedUtc,
    GoalResearchDeclaredPublication? DeclaredPublication = null);

/// <summary>Exact outward-facing parameters of a research run. Never carries the private goal.</summary>
public sealed record GoalResearchScope(string SearchPhrase, IReadOnlyList<string> ApprovedHosts, int MaxPages);

/// <summary>Immediate execution after review. Recurring jobs must use a saved owner-approved revision, not this flag.</summary>
public sealed record GoalResearchBatchRequest(GoalResearchScope Scope, bool ConfirmScopedRead);

public sealed record GoalResearchBatchResult(IReadOnlyList<GoalResearchPage> Pages, int AttemptedPages,
    int DuplicateExcerpts, int UnavailableHosts, int UnreadablePages);

/// <summary>Owner reviews one exact recurring research scope. Saving approval never enables a schedule.</summary>
public sealed record ApproveGoalResearchScopeRequest(GoalResearchScope Scope, int IntervalMinutes, bool ConfirmStandingScope);

/// <summary>Desktop owner only. The private goal is never used as the public query.</summary>
public sealed record ApproveGoalResearchDraftRequest(GoalResearchScope Scope, int IntervalMinutes,
    bool ConfirmStandingScope, string PrivateGoal, int MaximumIdeas, bool ConfirmLocalDraft,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? OutputFormat = null)
{
    public const int MaximumPrivateGoalCharacters = 1024;
    public const string SocialPostFormat = "social-post";
}

public sealed record GoalResearchScopeApproval(string Revision, GoalResearchScope Scope,
    int IntervalMinutes, DateTimeOffset ApprovedUtc);

/// <summary>Owner-only schedule overview. A paused schedule may still have an in-flight collection.
/// When StateUnavailable is true, the revision is verified but schedule fields are not evidence.</summary>
public sealed record GoalResearchScheduleOverview(GoalResearchScopeApproval Approval, bool Enabled,
    DateTimeOffset? NextDueUtc, bool Running, string? LastOutcome,
    Guid? ActiveRunId = null, bool StopRequested = false, Guid? LastSettledRunId = null, bool LocalDraft = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool WaitingToResume = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? LastCompletedCheckpoint = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool StateUnavailable = false);

/// <summary>Coarse Desktop-owner progress codes, not the private checkpoint contents or final run outcome.</summary>
public static class GoalResearchCheckpointNames
{
    public const string SourcesSaved = "sources_saved";
    public const string EvidenceSelected = "evidence_selected";
    public const string TextDraftSaved = "text_draft_saved";
    public const string PrintableDraftSaved = "printable_draft_saved";
}

/// <summary>Exact revision is taken from the route. An omitted Enabled value is not a pause.</summary>
public sealed record SetGoalResearchScheduleRequest(bool? Enabled, bool ConfirmEnable);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record ReviewedMobileGoalResearchScheduleChange(
    [property: JsonRequired] ReviewedGoalResearchScheduleChange? ReviewedPolicy)
{
    internal const int Version = 1;
    internal const int MaximumRequestBytes = 640;
}

/// <summary>One Desktop review of the policy and the exact schedule run seen in the dialog.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record ReviewedGoalResearchScheduleChange(
    [property: JsonRequired] long ObservedPolicyRevision, [property: JsonRequired] bool ObservedEnabled,
    [property: JsonRequired] Guid? ActiveRunId, [property: JsonRequired] Guid? LastSettledRunId,
    [property: JsonRequired] bool WaitingToResume, [property: JsonRequired] bool StopRequested,
    [property: JsonRequired] bool Enabled, [property: JsonRequired] bool ConfirmEnable)
{
    internal const string RevisionHeader = "X-PaRuX-Schedule-Policy-Revision";
    internal const string RouteSuffix = "/reviewed-policy";
    internal const int MaximumRequestBytes = 512;

    internal bool IsValid() => ObservedPolicyRevision >= 0
        && ActiveRunId != Guid.Empty && LastSettledRunId != Guid.Empty
        && (ActiveRunId is not null || !WaitingToResume && !StopRequested)
        && ConfirmEnable == Enabled;
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record ReviewedGoalResearchScheduleReceipt(string Revision, string Outcome, bool? Enabled, long? PolicyRevision)
{
    internal const string Applied = "applied";
    internal const string NoChange = "no-change";
    internal const string ReviewChanged = "review-changed";
    internal const int MaximumResponseBytes = 384;

    internal bool Matches(string revision, ReviewedGoalResearchScheduleChange request) =>
        string.Equals(Revision, revision, StringComparison.Ordinal) && (Outcome switch
        {
            Applied => request.Enabled != request.ObservedEnabled && Enabled == request.Enabled
                && request.ObservedPolicyRevision < long.MaxValue && PolicyRevision == request.ObservedPolicyRevision + 1,
            NoChange => request.Enabled == request.ObservedEnabled && Enabled == request.Enabled
                && PolicyRevision == request.ObservedPolicyRevision,
            ReviewChanged => Enabled is null && PolicyRevision is null,
            _ => false
        });
}

public sealed record GoalResearchSavedCollection(Guid RunId, DateTimeOffset SavedUtc, GoalResearchBatchResult Result);

/// <summary>StlPath is a printable file on the PC; it is sent to the Desktop owner only.</summary>
public sealed record GoalResearchSocialPostView(string Hook, string Body, string CallToAction);
public sealed record GoalResearchDraftIdeaView(string Idea, string Uncertainty, IReadOnlyList<int> EvidenceIds,
    string? StlPath = null, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] GoalResearchSocialPostView? SocialPost = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] GoalResearchDesignObservation? Design = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool PrintablePairRecorded = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? CitedHostCount = null);
/// <summary>Observed design provider for a successful pair, not a byte hash or performance measurement.</summary>
public sealed record GoalResearchDesignObservation(string Kind, string? ModelFile = null,
    bool UsedStandardFallback = false, GoalResearchStageRouteView? Route = null);
public sealed record GoalResearchDraftQuoteView(int SourceIndex, string Quote);
/// <summary>Route decision and managed runtime label for a successful local stage.
/// Optional owner-only evidence distinguishes launch flags from file bytes previously verified
/// for the same launch. Neither value measures throughput or proves GPU offload.</summary>
public sealed record GoalResearchStageRouteView(string RequestedRole, string ResolvedRole, string RuntimeBackend,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? LaunchConfigurationFingerprint = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? VerifiedAtLaunchModelSha256 = null);
public sealed record GoalResearchSavedDraft(Guid RunId, string Outcome, IReadOnlyList<GoalResearchDraftQuoteView>? Evidence = null,
    IReadOnlyList<GoalResearchDraftIdeaView>? Ideas = null, string? ExtractionModel = null, string? SynthesisModel = null,
    bool ExtractionUsedFallback = false, bool SynthesisUsedFallback = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] GoalResearchStageRouteView? ExtractionRoute = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] GoalResearchStageRouteView? SynthesisRoute = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool PrintableDesignRequested = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool SocialDraftOnly = false);
public sealed record GoalResearchOwnerDraft(string PrivateGoal, int MaximumIdeas, GoalResearchSavedDraft? LastDraft,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? OutputFormat = null);
public sealed record GoalResearchScheduleDetails(GoalResearchScheduleOverview Overview,
    GoalResearchSavedCollection? LastCollection, GoalResearchOwnerDraft? OwnerDraft = null);

/// <summary>Desktop-only sharing state. A null device removes access; no credentials are returned.</summary>
public sealed record SetGoalResearchPhoneRequest(string? DeviceId, bool ConfirmChange, bool ShareDraft = false);
public sealed record GoalResearchPhoneGrant(string? DeviceId, bool SharesDraft = false);

/// <summary>Projection for the one paired phone approved by Desktop for this revision.</summary>
public sealed record MobileGoalResearchOverview(GoalResearchScheduleOverview Schedule, bool CanChangeSchedule, bool CanReadDraft = false);
public sealed record MobileGoalResearchDetails(MobileGoalResearchOverview Overview, GoalResearchSavedCollection? LastCollection,
    GoalResearchSavedDraft? LastDraft = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? ReviewedPolicyVersion = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? PolicyRevision = null);


/// <summary>Stops only the reviewed in-flight collection, without changing its schedule.</summary>
public sealed record StopGoalResearchRunRequest(Guid RunId);
public sealed record StopGoalResearchRunReceipt(Guid RunId, string Status);

/// <summary>Paired operators may propose but never approve, activate or run a new scope.</summary>
public sealed record SubmitGoalResearchProposalRequest(Guid RequestId, GoalResearchScope Scope,
    int IntervalMinutes, string PrivateGoal, int MaximumIdeas);

public sealed record GoalResearchProposalReceipt(Guid RequestId, string ProposalId, string Status, DateTimeOffset ExpiresUtc);

public sealed record GoalResearchProposalReview(string ProposalId, string DeviceId,
    DateTimeOffset SubmittedUtc, DateTimeOffset ExpiresUtc, GoalResearchScope Scope, int IntervalMinutes,
    string PrivateGoal, int MaximumIdeas);

public sealed record ReviewGoalResearchProposalRequest(bool? Approve, bool ConfirmReview);
public sealed record GoalResearchProposalDecision(string ProposalId, string Status, string? ApprovalRevision);
