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
