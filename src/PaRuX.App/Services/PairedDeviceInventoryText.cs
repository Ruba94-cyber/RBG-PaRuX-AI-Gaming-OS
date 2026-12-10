using PaRuX.Contracts;

namespace PaRuX.Services;

internal static class PairedDeviceInventoryText
{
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
