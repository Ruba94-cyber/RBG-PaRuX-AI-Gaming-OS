using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using PaRuX.Contracts;

namespace PaRuX.Services;

internal static class PairedDeviceInventoryText
{
    // A pairing record reports history only. Null does not prove that the
    // device never connected, and a clock contradiction must stay unknown.
    internal static string DescribeRecordedActivity(PairedDeviceInfo device, DateTime observedUtc, CultureInfo culture,
        bool italian)
    {
        if (device.LastSeenUtc is not { } last)
            return italian ? "Nessuna attività registrata" : "No recorded activity";
        if (!IsObservedUtc(last) || !IsObservedUtc(device.CreatedUtc) || !IsObservedUtc(observedUtc)
            || last < device.CreatedUtc || last > observedUtc)
            return italian ? "Ora dell’attività registrata non disponibile" : "Recorded activity time unavailable";
        // Core initializes the sliding clock at pairing time. That value
        // does not distinguish any later authenticated device activity.
        if (last == device.CreatedUtc)
            return italian ? "Nessuna attività registrata dopo l’abbinamento" : "No recorded activity after pairing";
        string time = last.ToLocalTime().ToString("g", culture);
        return (italian ? "Ultima attività registrata: " : "Last recorded activity: ") + time;
    }

    private static bool IsObservedUtc(DateTime timestamp) => timestamp.Kind == DateTimeKind.Utc && timestamp != default;

    // Three owner reads can observe different registry/policy versions. Equal
    // role/expiry counts are a consistency check, not an identity witness.
    internal static bool MatchesCorporateRoleInventory(IReadOnlyList<PairedDeviceInfo> devices,
        PrincipalRolePolicyStatus policy, IReadOnlyList<PrincipalRoleEntry> roles)
    {
        if (!policy.Corporate) return true;
        if (policy.PairedDeviceRoles is not { } expected
            || policy.DefaultRole != PrincipalRoles.Blocked
            || devices.Count > CorporateExpiredPairingInventory.MaxPairings
            || roles.Count > CorporateExpiredPairingInventory.MaxPairings)
            return false;

        var deviceRoles = new Dictionary<string, string>(StringComparer.Ordinal);
        if (policy.StoreHealthy)
            foreach (var role in roles)
            {
                if (role is null || string.IsNullOrEmpty(role.PrincipalId)) return false;
                if (role.PrincipalId.StartsWith("device:", StringComparison.Ordinal)
                    && (!PrincipalRoles.IsValid(role.Role) || !deviceRoles.TryAdd(role.PrincipalId, role.Role)))
                    return false;
            }

        var ids = new HashSet<string>(StringComparer.Ordinal);
        int operators = 0, viewers = 0, blocks = 0, expired = 0;
        foreach (var device in devices)
        {
            if (device is null || !CorporateExpiredPairingInventory.IsCanonicalIdentifier(device.Id) || !ids.Add(device.Id))
                return false;
            if (device.Expired)
            {
                expired++;
                continue;
            }

            switch (deviceRoles.GetValueOrDefault("device:" + device.Id, PrincipalRoles.Blocked))
            {
                case PrincipalRoles.Operator: operators++; break;
                case PrincipalRoles.Viewer: viewers++; break;
                case PrincipalRoles.Blocked: blocks++; break;
            }
        }

        return expected == new PairedDeviceRoleSummary(operators, viewers, blocks, expired);
    }

    // Call only after a healthy Corporate role inventory has agreed. Effective
    // roles alone cannot distinguish default blocks or unmatched saved rules.
    internal static bool MatchesStoredRules(IReadOnlyList<PairedDeviceInfo> devices,
        IReadOnlyList<PrincipalRoleEntry> roles, PairedDevicePolicySummary stored)
    {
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

    internal static string DescribeStoredRules(PairedDevicePolicySummary? summary, bool italian)
    {
        if (summary is null)
            return italian ? "Riepilogo delle regole salvate non disponibile."
                : "Saved device rules summary unavailable.";

        return italian
            ? $"Abbinamenti non scaduti: blocco esplicito {summary.ExplicitlyBlocked}, blocco predefinito {summary.BlockedByDefault}. "
                + $"Abbinamenti scaduti con una regola salvata: {summary.ExpiredWithStoredRule}. Regole senza abbinamento: {summary.StoredRulesWithoutPairing}. "
                + "Le regole senza abbinamento non indicano connessioni attive né, da sole, un problema di sicurezza."
            : $"Unexpired pairings: explicitly blocked {summary.ExplicitlyBlocked}, blocked by default {summary.BlockedByDefault}. "
                + $"Expired pairings with a saved rule: {summary.ExpiredWithStoredRule}. Saved rules without a pairing: {summary.StoredRulesWithoutPairing}. "
                + "Unpaired rules do not indicate active connections or, by themselves, a security issue.";
    }

    internal static string? DescribeEmptyList(int listedDevices, bool corporate,
        PairedDeviceRoleSummary? summary, bool italian)
    {
        if (listedDevices != 0) return null;
        // An unreadable Corporate registry can produce both an empty fallback list
        // and no aggregate. Never confuse that with verified account absence.
        if (corporate && summary is not { Operator: 0, Viewer: 0, Blocked: 0, Expired: 0 })
            return italian
                ? "L’elenco dei dispositivi abbinati non è confermato. Aggiorna per riprovare."
                : "The paired device list is not confirmed. Refresh to try again.";
        return italian ? "Nessun dispositivo abbinato." : "No paired devices.";
    }
}
