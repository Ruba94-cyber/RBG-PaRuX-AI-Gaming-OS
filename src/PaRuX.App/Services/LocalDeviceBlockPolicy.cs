using System.Collections.Generic;
using System.Linq;
using PaRuX.Contracts;

namespace PaRuX.Services;

internal static class LocalDeviceBlockPolicy
{
    internal static bool CanPin(PrincipalRolePolicyStatus policy, PrincipalRoleEntry? saved, bool expired) =>
        policy.Corporate && policy.StoreHealthy && policy.DefaultRole == PrincipalRoles.Blocked && saved is null && !expired;

    internal static bool ConfirmsPin(IEnumerable<PrincipalRoleEntry> rows, string principal) =>
        ConfirmsExactRole(rows, principal, PrincipalRoles.Blocked);

    internal static bool ConfirmsRoleChange(IEnumerable<PrincipalRoleEntry> rows, string principal,
        string requestedRole) =>
        PrincipalRoles.IsValid(requestedRole) && ConfirmsExactRole(rows, principal, requestedRole);

    private static bool ConfirmsExactRole(IEnumerable<PrincipalRoleEntry> rows, string principal, string requestedRole)
    {
        PrincipalRoleEntry[] matches = rows.Where(row => row.PrincipalId == principal).Take(2).ToArray();
        // Missing rows can be valid defaults, but a prior Settings policy read
        // does not establish that the PUT resolved to the same Core/profile.
        return matches.Length == 1 && matches[0].Role == requestedRole;
    }
}
