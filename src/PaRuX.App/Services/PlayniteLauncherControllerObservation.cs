using System;
using System.Collections.Generic;

namespace PaRuX.Services;

/// <summary>A one-time observation of XInput slot presence, not a Playnite or physical-device attestation.</summary>
internal static class PlayniteLauncherControllerObservation
{
    private const int SlotCount = 4;
    private const uint Success = 0;
    private const uint DeviceNotConnected = 1167;

    internal static string Describe(Func<int, uint>? readSlot, Func<string, string, string> t)
    {
        if (readSlot is null) return Unavailable(t);
        var visible = new List<int>(SlotCount);
        int answered = 0;
        for (int slot = 0; slot < SlotCount; slot++)
        {
            uint result;
            try { result = readSlot(slot); }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
            {
                break;
            }
            if (result == Success)
            {
                visible.Add(slot + 1);
                answered++;
            }
            else if (result == DeviceNotConnected) answered++;
        }

        string scope = t("Other controller types and Playnite input were not tested.",
            "Gli altri tipi di controller e l’input in Playnite non sono stati verificati.");
        if (visible.Count == 0)
            return answered == SlotCount
                ? t("No XInput controllers were detected.", "Nessun controller XInput rilevato.") + " " + scope
                : Unavailable(t);
        return t("XInput slots detected: ", "Slot XInput rilevati: ") + string.Join(", ", visible) + ". "
            + (answered == SlotCount ? string.Empty
                : t("Some slots could not be checked. ", "Impossibile verificare alcuni slot. ")) + scope;
    }

    private static string Unavailable(Func<string, string, string> t) =>
        t("XInput controller availability could not be verified.", "Impossibile verificare la disponibilità dei controller XInput.");
}
