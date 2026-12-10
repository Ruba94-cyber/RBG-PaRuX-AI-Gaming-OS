using System.Collections.Generic;
using System.Linq;
using PaRuX.Contracts;

namespace PaRuX.Services;

internal static class LocalDeviceBlockPolicy
{
    internal static bool CanPin(PrincipalRolePolicyStatus policy, PrincipalRoleEntry? saved, bool expired) =>
        policy.Corporate && policy.StoreHealthy && policy.DefaultRole == PrincipalRoles.Blocked && saved is null && !expired;

    internal static bool ConfirmsPin(IEnumerable<PrincipalRoleEntry> rows, string principal)
    {
        PrincipalRoleEntry[] matches = rows.Where(row => row.PrincipalId == principal).Take(2).ToArray();
        return matches is [{ Role: PrincipalRoles.Blocked }];
    }
}
