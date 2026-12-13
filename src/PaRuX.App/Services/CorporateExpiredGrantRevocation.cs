using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using PaRuX.Contracts;

namespace PaRuX.Services;

/// <summary>One reviewed Corporate pairing and its existing stored grant. This desktop flow can only block it.</summary>
internal sealed class CorporateExpiredGrantRevocation
{
    private readonly string _pairingId;
    private readonly DateTime _createdUtc;
    private readonly string _expectedRole;

    private CorporateExpiredGrantRevocation(string pairingId, DateTime createdUtc, string expectedRole) =>
        (_pairingId, _createdUtc, _expectedRole) = (pairingId, createdUtc, expectedRole);

    private string Principal => "device:" + _pairingId;

    internal static CorporateExpiredGrantRevocation? TryCreate(
        PairedDeviceInfo device, PrincipalRolePolicyStatus policy, PrincipalRoleEntry? saved) =>
        IsHealthyCorporatePolicy(policy) && device.Expired &&
        CorporateExpiredPairingInventory.IsCanonicalIdentifier(device.Id) &&
        device.CreatedUtc != default && device.CreatedUtc.Kind == DateTimeKind.Utc &&
        saved is { Role: PrincipalRoles.Operator or PrincipalRoles.Viewer } &&
        saved.PrincipalId == "device:" + device.Id
            ? new(device.Id, device.CreatedUtc, saved.Role) : null;

    internal async Task<bool> BlockAsync(
        Func<CorporateDeviceAccessReview, CancellationToken, Task<CorporateDeviceAccessExplanation>> read,
        Func<string, string, string, CancellationToken, Task<List<PrincipalRoleEntry>>> write,
        Func<bool> isCurrent, CancellationToken ct)
    {
        bool OwnsAction()
        {
            ct.ThrowIfCancellationRequested();
            return isCurrent();
        }

        if (!OwnsAction()) return false;
        CorporateDeviceAccessReview before = NewReview();
        CorporateDeviceAccessExplanation observed = await read(before, ct);
        CorporateDevicePolicyDecision expected = _expectedRole == PrincipalRoles.Operator
            ? CorporateDevicePolicyDecision.ExplicitOperator : CorporateDevicePolicyDecision.ExplicitViewer;
        if (!OwnsAction() || !observed.Matches(before) || !observed.Expired || observed.Decision != expected)
            return false;

        // The owner API already compares the effective role before writing;
        // it does not take this separately read pairing snapshot as authority.
        List<PrincipalRoleEntry> updated = await write(Principal, PrincipalRoles.Blocked, _expectedRole, ct);
        if (!OwnsAction() || !LocalDeviceBlockPolicy.ConfirmsPin(updated, Principal)) return false;

        CorporateDeviceAccessReview after = NewReview();
        CorporateDeviceAccessExplanation confirmed = await read(after, ct);
        return OwnsAction() && confirmed.Matches(after) && confirmed.Expired
            && confirmed.Decision == CorporateDevicePolicyDecision.ExplicitBlock;
    }

    internal bool ConfirmsRefreshedInventory(IReadOnlyList<PairedDeviceInfo> devices,
        PrincipalRolePolicyStatus policy, IReadOnlyList<PrincipalRoleEntry> roles)
    {
        if (!IsHealthyCorporatePolicy(policy) || policy.PairedDevicePolicy is not { } stored
            || !PairedDeviceInventoryText.MatchesCorporateRoleInventory(devices, policy, roles)
            || !devices.Any(device => device.Id == _pairingId && device.Expired
                && device.CreatedUtc.Kind == DateTimeKind.Utc && device.CreatedUtc == _createdUtc)
            || !LocalDeviceBlockPolicy.ConfirmsPin(roles, Principal))
            return false;

        // The effective counts alone cannot check a stored rule on an expired
        // pairing. Require the separate saved-rule count to agree as well.
        var principals = roles.Select(role => role.PrincipalId).ToHashSet(StringComparer.Ordinal);
        return stored.ExpiredWithStoredRule == devices.Count(device => device.Expired
            && principals.Contains("device:" + device.Id));
    }

    private CorporateDeviceAccessReview NewReview() =>
        new(Guid.NewGuid().ToString("N"), _pairingId, _createdUtc);

    private static bool IsHealthyCorporatePolicy(PrincipalRolePolicyStatus policy) =>
        policy is { Corporate: true, StoreHealthy: true, DefaultRole: PrincipalRoles.Blocked };
}
