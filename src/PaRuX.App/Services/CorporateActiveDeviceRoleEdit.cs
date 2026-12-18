using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using PaRuX.Contracts;

namespace PaRuX.Services;

/// <summary>One active local pairing and the exact saved/default role the owner saw.</summary>
internal sealed class CorporateActiveDeviceRoleEdit
{
    private readonly string _id;
    private readonly DateTime _createdUtc;
    private readonly CorporateDevicePolicyDecision _expectedDecision;
    private readonly string _requestedRole;
    private readonly CorporateDevicePolicyDecision _requestedDecision;
    internal bool IsExplicitBlockPin { get; }

    private string Principal => "device:" + _id;

    private CorporateActiveDeviceRoleEdit(PairedDeviceInfo device, string? savedRole, string requestedRole, bool pin)
    {
        _id = device.Id;
        _createdUtc = device.CreatedUtc;
        _expectedDecision = savedRole is null ? CorporateDevicePolicyDecision.DefaultBlock : Decision(savedRole);
        _requestedRole = requestedRole;
        _requestedDecision = Decision(requestedRole);
        IsExplicitBlockPin = pin;
    }

    internal static CorporateActiveDeviceRoleEdit? TryCreate(PairedDeviceInfo device,
        PrincipalRolePolicyStatus policy, PrincipalRoleEntry? saved, string target, bool pin = false)
    {
        if (!Healthy(policy) || device.Expired || !CorporateExpiredPairingInventory.IsCanonicalIdentifier(device.Id) ||
            device.CreatedUtc == default || device.CreatedUtc.Kind != DateTimeKind.Utc ||
            !PrincipalRoles.IsValid(target) || (saved is not null &&
                (saved.PrincipalId != "device:" + device.Id || !PrincipalRoles.IsValid(saved.Role))))
            return null;
        if (pin ? target != PrincipalRoles.Blocked || !LocalDeviceBlockPolicy.CanPin(policy, saved, device.Expired)
                : target == (saved?.Role ?? PrincipalRoles.Blocked))
            return null;
        return new(device, saved?.Role, target, pin);
    }

    internal async Task<bool> ApplyAsync(
        Func<CorporateDeviceAccessReview, CancellationToken, Task<CorporateDeviceAccessExplanation>> read,
        Func<SetReviewedCorporateDeviceRoleRequest, CancellationToken, Task<List<PrincipalRoleEntry>>> write,
        Func<bool> isCurrent, CancellationToken ct)
    {
        bool Owns()
        {
            ct.ThrowIfCancellationRequested();
            return isCurrent();
        }

        if (!Owns()) return false;
        CorporateDeviceAccessReview before = Review();
        CorporateDeviceAccessExplanation old = await read(before, ct);
        if (!Owns() || !Matches(old, before, _expectedDecision)) return false;

        var request = new SetReviewedCorporateDeviceRoleRequest(before, old.PairingRevision, _expectedDecision, old.RoleRevision, _requestedRole);
        if (!request.IsValid()) return false;

        // Only the dedicated route can save against a reviewed pairing and exact role revision.
        // An older Core never receives an unconditional fallback write.
        List<PrincipalRoleEntry> changed = await write(request, ct);
        if (!Owns() || !LocalDeviceBlockPolicy.ConfirmsRoleChange(changed, Principal, _requestedRole)) return false;

        CorporateDeviceAccessReview after = Review();
        CorporateDeviceAccessExplanation fresh = await read(after, ct);
        return Owns() && Matches(fresh, after, _requestedDecision);
    }

    internal bool ConfirmsRefreshedInventory(IReadOnlyList<PairedDeviceInfo> devices,
        PrincipalRolePolicyStatus policy, IReadOnlyList<PrincipalRoleEntry> roles)
    {
        if (!Healthy(policy) || policy.PairedDevicePolicy is not { } stored ||
            !PairedDeviceInventoryText.MatchesCorporateRoleInventory(devices, policy, roles) ||
            !LocalDeviceBlockPolicy.ConfirmsRoleChange(roles, Principal, _requestedRole) ||
            !devices.Any(device => device.Id == _id && !device.Expired &&
                device.CreatedUtc.Kind == DateTimeKind.Utc && device.CreatedUtc == _createdUtc))
            return false;

        // Effective Block is the same for absent and explicit rules. Verify the
        // stored-rule summary as well; do not certify a torn three-read inventory.
        var rules = roles.Where(row => row.PrincipalId.StartsWith("device:", StringComparison.Ordinal))
            .ToDictionary(row => row.PrincipalId, row => row.Role, StringComparer.Ordinal);
        int explicitlyBlocked = 0, defaultBlocked = 0, expiredWithRule = 0, matchingRules = 0;
        foreach (var device in devices)
        {
            bool hasRule = rules.TryGetValue("device:" + device.Id, out string? savedRole);
            if (hasRule) matchingRules++;
            if (device.Expired)
            {
                if (hasRule) expiredWithRule++;
            }
            else if (!hasRule) defaultBlocked++;
            else if (savedRole == PrincipalRoles.Blocked) explicitlyBlocked++;
        }
        return stored == new PairedDevicePolicySummary(explicitlyBlocked, defaultBlocked, expiredWithRule, rules.Count - matchingRules);
    }

    private CorporateDeviceAccessReview Review() => new(Guid.NewGuid().ToString("N"), _id, _createdUtc);

    private static bool Healthy(PrincipalRolePolicyStatus policy) =>
        policy is { Corporate: true, StoreHealthy: true, DefaultRole: PrincipalRoles.Blocked };

    private static bool Matches(CorporateDeviceAccessExplanation observation, CorporateDeviceAccessReview review,
        CorporateDevicePolicyDecision decision) =>
        observation.Matches(review) && !observation.Expired && observation.Decision == decision;

    private static CorporateDevicePolicyDecision Decision(string role) => role switch
    {
        PrincipalRoles.Blocked => CorporateDevicePolicyDecision.ExplicitBlock,
        PrincipalRoles.Viewer => CorporateDevicePolicyDecision.ExplicitViewer,
        PrincipalRoles.Operator => CorporateDevicePolicyDecision.ExplicitOperator,
        _ => CorporateDevicePolicyDecision.Unknown
    };
}
