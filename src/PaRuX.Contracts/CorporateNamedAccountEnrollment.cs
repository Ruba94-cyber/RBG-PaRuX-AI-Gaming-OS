using System.Text;
using System.Text.Json.Serialization;

namespace PaRuX.Contracts;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record CorporateNamedAccountEnrollment(string State, string? Review)
{
    internal const string Route = "/api/v2/corporate/named-accounts/enroll-disabled";
    internal const string ReceiptCapabilityHeader = "X-PaRuX-Named-Enrollment-Receipt";
    internal const string Ready = "ready";
    internal const string Duplicate = "duplicate-name";
    internal const string Created = "created-disabled";
    internal const string InvalidPassword = "invalid-password";
    internal const int MaximumResponseBytes = 256;
    internal const int MaximumRequestBytes = 1024;

    internal static string? NormalizeDisplayName(string? value)
    {
        if (value is not { Length: > 0 and <= 160 }) return null;
        try
        {
            string normalized = value.Trim().Normalize(NormalizationForm.FormC);
            return CorporateNamedAccountReview.IsDisplayNameSafe(normalized) ? normalized : null;
        }
        catch (ArgumentException) { return null; }
    }

    internal static bool IsRole(string? role) => role is CorporateNamedAccountReview.Viewer or CorporateNamedAccountReview.Operator;
}

internal sealed record CorporateEnrollmentProposal(string DisplayName, string Role)
{
    public override string ToString() => nameof(CorporateEnrollmentProposal);
}

internal sealed record CorporateEnrollmentConfirmation(string Review, string Password)
{
    public override string ToString() => nameof(CorporateEnrollmentConfirmation);
}

internal sealed record CorporateEnrollmentReceiptRequest(string CheckReceipt)
{
    public override string ToString() => nameof(CorporateEnrollmentReceiptRequest);
}
