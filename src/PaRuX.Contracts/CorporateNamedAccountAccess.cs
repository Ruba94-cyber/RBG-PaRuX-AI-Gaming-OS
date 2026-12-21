using System.Text.Json.Serialization;

namespace PaRuX.Contracts;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record CorporateNamedAccountAccess(string State, string? Review)
{
    internal const string Route = "/api/v2/corporate/named-accounts/reviewed-access";
    internal const string Change = "change-saved-access";
    internal const string Revoke = "revoke-prior-sessions";
    internal const string Recover = "reset-credential";
    internal const string Rename = "rename-account";
    internal const string RenameCapabilityHeader = "X-PaRuX-Named-Rename";
    internal const string Ready = "ready";
    internal const string Applied = "applied";
    internal const string Busy = "busy";
    internal const int MaximumResponseBytes = 256;
    internal const int MaximumRequestBytes = 1024;
    // Two 80-code-unit safe names can expand beyond the ordinary limit in JSON.
    internal const int MaximumRenameRequestBytes = 2048;

    public override string ToString() => nameof(CorporateNamedAccountAccess);
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record CorporateNamedAccountAccessSnapshot(CorporateNamedAccountReview Review, string? Selection)
{
    [JsonIgnore]
    internal bool RenameSupported { get; init; }

    [JsonIgnore]
    internal bool EnrollmentReceiptSupported { get; init; }

    [JsonIgnore]
    internal bool OwnerActivitySupported { get; init; }

    internal bool IsDisplayable() => Review is not null && Review.IsDisplayable()
        && (Review.State == CorporateNamedAccountReview.Reviewed
            ? CorporateNamedAccountSetup.IsReview(Selection) : Selection is null);

    public override string ToString() => nameof(CorporateNamedAccountAccessSnapshot);
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record CorporateNamedAccessProposal(string Selection, string Name, string CurrentRole, bool CurrentEnabled,
    string Action, string? NewRole, bool? NewEnabled,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? NewName = null)
{
    internal bool IsValid() => CorporateNamedAccountSetup.IsReview(Selection) && CorporateNamedAccountReview.IsDisplayNameSafe(Name)
        && CorporateNamedAccountEnrollment.IsRole(CurrentRole)
        && (Action is (CorporateNamedAccountAccess.Revoke or CorporateNamedAccountAccess.Recover)
                && NewRole is null && NewEnabled is null && NewName is null
            || Action == CorporateNamedAccountAccess.Change && CorporateNamedAccountEnrollment.IsRole(NewRole)
                && NewEnabled is not null && (CurrentRole != NewRole || CurrentEnabled != NewEnabled) && NewName is null
            || Action == CorporateNamedAccountAccess.Rename && NewRole is null && NewEnabled is null
                && CorporateNamedAccountReview.IsDisplayNameSafe(NewName) && Name != NewName);
    public override string ToString() => nameof(CorporateNamedAccessProposal);
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record CorporateNamedAccessConfirmation(string Review)
{
    public override string ToString() => nameof(CorporateNamedAccessConfirmation);
}


[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record CorporateNamedCredentialConfirmation(string Review, string Password)
{
    public override string ToString() => nameof(CorporateNamedCredentialConfirmation);
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record CorporateNamedAccessReceiptRequest(string CheckReceipt)
{
    public override string ToString() => nameof(CorporateNamedAccessReceiptRequest);
}
