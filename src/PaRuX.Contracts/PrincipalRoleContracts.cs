namespace PaRuX.Contracts;

/// <summary>Roles the owner can give a paired device or a browser session. The desktop owner is always the owner.</summary>
public static class PrincipalRoles
{
    /// <summary>Everything a paired device or browser session could already do (the default; nothing gets more rights than before).</summary>
    public const string Operator = "operator";
    /// <summary>Read only: it can look at chats, jobs and the library, and change nothing and start nothing.</summary>
    public const string Viewer = "viewer";

    /// <summary>No access through this authenticated principal until the desktop owner grants a role.</summary>
    public const string Blocked = "blocked";

    public static readonly string[] All = { Operator, Viewer, Blocked };

    public static bool IsValid(string? role) => role is Operator or Viewer or Blocked;
}

public sealed class PrincipalRoleEntry
{
    /// <summary>"device:&lt;id&gt;" or "web:&lt;id&gt;", the same identifiers the Core already uses for these principals.</summary>
    public string PrincipalId { get; set; } = string.Empty;
    public string Role { get; set; } = PrincipalRoles.Operator;
    public DateTime GrantedUtc { get; set; }
}

public sealed class SetPrincipalRoleRequest
{
    public string PrincipalId { get; set; } = string.Empty;
    public string Role { get; set; } = string.Empty;
    /// <summary>Optional role shown to the owner before the edit, including the default effective role.</summary>
    public string? ExpectedCurrentRole { get; set; }
}

/// <summary>Effective policy metadata for the owner UI; never grants access.</summary>
public sealed record PrincipalRolePolicyStatus(bool Corporate, bool StoreHealthy, string DefaultRole)
{
    /// <summary>Null when not Corporate, or when the device inventory could not be reviewed completely.</summary>
    public PairedDeviceRoleSummary? PairedDeviceRoles { get; init; }

    /// <summary>Null without a complete pairing snapshot and readable Corporate role policy.</summary>
    public PairedDevicePolicySummary? PairedDevicePolicy { get; init; }
}

/// <summary>Aggregate recorded-pairing status. This is not a connection or end-user account check.</summary>
public sealed record PairedDeviceRoleSummary(int Operator, int Viewer, int Blocked, int Expired);

/// <summary>Recorded device-rule provenance only. Unexpired means a pairing has not expired, not that it is connected.
/// Stored rules without a recorded pairing establish neither active access nor a policy defect.</summary>
public sealed record PairedDevicePolicySummary(int ExplicitlyBlocked, int BlockedByDefault,
    int ExpiredWithStoredRule, int StoredRulesWithoutPairing);
