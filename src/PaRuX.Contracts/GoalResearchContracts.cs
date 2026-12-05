namespace PaRuX.Contracts;

/// <summary>Exact public search text and domain reviewed by the Desktop owner. No goal or private inputs.</summary>
public sealed record GoalResearchDiscoveryRequest(string SearchPhrase, string ApprovedHost, bool ConfirmPublicSearch);

public sealed record GoalResearchLead(string Title, string Url, string Snippet);

/// <summary>Candidate links only. RetrievedUtc is not a publication date or proof of a trend.</summary>
public sealed record GoalResearchDiscoveryResult(string ApprovedHost, DateTimeOffset RetrievedUtc,
    IReadOnlyList<GoalResearchLead> Leads);

/// <summary>One reviewed candidate URL. Confirmation permits that GET only, not a redirect.</summary>
public sealed record GoalResearchPageRequest(string ApprovedHost, string Url, bool ConfirmPageRead);

/// <summary>Observed page text only. RetrievedUtc is not a publication date.</summary>
public sealed record GoalResearchPage(string Url, string Title, string Excerpt, bool Truncated, DateTimeOffset RetrievedUtc);

/// <summary>Exact outward-facing parameters of a research run. Never carries the private goal.</summary>
public sealed record GoalResearchScope(string SearchPhrase, IReadOnlyList<string> ApprovedHosts, int MaxPages);

/// <summary>Immediate execution after review. Recurring jobs must use a saved owner-approved revision, not this flag.</summary>
public sealed record GoalResearchBatchRequest(GoalResearchScope Scope, bool ConfirmScopedRead);

public sealed record GoalResearchBatchResult(IReadOnlyList<GoalResearchPage> Pages, int AttemptedPages,
    int DuplicateExcerpts, int UnavailableHosts, int UnreadablePages);

/// <summary>Owner reviews one exact recurring research scope. Saving approval never enables a schedule.</summary>
public sealed record ApproveGoalResearchScopeRequest(GoalResearchScope Scope, int IntervalMinutes, bool ConfirmStandingScope);

public sealed record GoalResearchScopeApproval(string Revision, GoalResearchScope Scope,
    int IntervalMinutes, DateTimeOffset ApprovedUtc);
