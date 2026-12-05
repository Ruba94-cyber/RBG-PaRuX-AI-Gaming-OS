namespace PaRuX.Contracts;

/// <summary>Exact public search text and domain reviewed by the Desktop owner. No goal or private inputs.</summary>
public sealed record GoalResearchDiscoveryRequest(string SearchPhrase, string ApprovedHost, bool ConfirmPublicSearch);

public sealed record GoalResearchLead(string Title, string Url, string Snippet);

/// <summary>Candidate links only. RetrievedUtc is not a publication date or proof of a trend.</summary>
public sealed record GoalResearchDiscoveryResult(string ApprovedHost, DateTimeOffset RetrievedUtc,
    IReadOnlyList<GoalResearchLead> Leads);
