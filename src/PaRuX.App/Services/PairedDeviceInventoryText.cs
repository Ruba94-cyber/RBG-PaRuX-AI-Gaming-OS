using PaRuX.Contracts;

namespace PaRuX.Services;

internal static class PairedDeviceInventoryText
{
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
