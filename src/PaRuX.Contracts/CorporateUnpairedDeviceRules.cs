namespace PaRuX.Contracts;

/// <summary>Aggregate recorded policy only. No identifiers, names, credentials or live connection state.</summary>
public sealed record CorporateUnpairedRuleGroup(
    [property: System.Text.Json.Serialization.JsonRequired] int Count,
    [property: System.Text.Json.Serialization.JsonRequired] int ConfirmedDates,
    DateTime? EarliestConfirmedUtc)
{
    public bool IsValid() => Count is >= 0 and <= 500 && ConfirmedDates >= 0 && ConfirmedDates <= Count
        && (ConfirmedDates == 0 ? EarliestConfirmedUtc is null
            : EarliestConfirmedUtc is { Kind: DateTimeKind.Utc } date && date != default);
}

public sealed record CorporateUnpairedDeviceRules(
    CorporateUnpairedRuleGroup Operator, CorporateUnpairedRuleGroup Viewer, CorporateUnpairedRuleGroup Blocked)
{
    public bool IsValid() => Operator?.IsValid() == true && Viewer?.IsValid() == true && Blocked?.IsValid() == true
        && Operator.Count + Viewer.Count + Blocked.Count <= 500;
}
