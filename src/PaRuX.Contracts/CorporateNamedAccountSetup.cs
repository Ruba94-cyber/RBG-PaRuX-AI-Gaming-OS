using System.Text.Json.Serialization;

namespace PaRuX.Contracts;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record CorporateNamedAccountSetup(string State, string? Review)
{
    internal const string Route = "/api/v2/corporate/named-accounts/setup";
    internal const string Installation = "installation";
    internal const string EmptyVault = "empty-vault";
    internal const string Published = "published";
    internal const string Changed = "review-changed";
    internal const string Unavailable = "unavailable";
    internal const int MaximumBytes = 256;

    internal static bool IsStep(string? step) => step is Installation or EmptyVault;
    internal static bool IsReview(string? value) => value is { Length: 32 } && value.All(char.IsAsciiHexDigit);
}

internal sealed record CorporateNamedAccountSetupCommand(string Step, string? Review);
