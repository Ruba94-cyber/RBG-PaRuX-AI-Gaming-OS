using System;
using System.Collections.Generic;

namespace PaRuX.Services;

/// <summary>A one-time observation of XInput slot presence, not a Playnite or physical-device attestation.</summary>
internal static class PlayniteLauncherControllerObservation
{
    private const int SlotCount = 4;
    private const uint Success = 0;
    private const uint DeviceNotConnected = 1167;

    internal static string Describe(Func<int, uint>? readSlot, Func<string, string, string> t) =>
        DescribeSlots(readSlot, t, includeLegacyScope: true);

    internal static string DescribeBoth(Func<int, uint>? readSlot,
        Func<(int Count, bool Complete)>? readRawInventory, Func<string, string, string> t)
    {
        string xinput = DescribeSlots(readSlot, t, includeLegacyScope: false);
        (int count, bool complete) = (0, false);
        if (readRawInventory is not null)
        {
            try { (count, complete) = readRawInventory(); }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // A failed raw inventory is unknown, not an XInput failure.
            }
        }
        string raw = count is < 0 or > 16 || (count == 0 && !complete)
            ? t("Windows raw controller availability could not be verified.", "Impossibile verificare la disponibilità dei controller raw di Windows.")
            : count == 0
                ? t("No Windows raw controllers matched PaRuX’s inventory filters.", "Nessun controller raw di Windows corrisponde ai filtri di PaRuX.")
                : t($"Windows raw controllers detected for PaRuX: {count}.", $"Controller raw di Windows rilevati per PaRuX: {count}.")
                    + (complete ? string.Empty : t(" The inventory check was incomplete.", " La verifica dell’inventario è incompleta."));
        return xinput + Environment.NewLine + raw + Environment.NewLine
            + t("These inventories can include the same device. Button bindings and Playnite input were not tested.",
                "I due inventari possono includere lo stesso dispositivo. Le assegnazioni dei pulsanti e l’input in Playnite non sono stati verificati.");
    }

    private static string DescribeSlots(Func<int, uint>? readSlot, Func<string, string, string> t, bool includeLegacyScope)
    {
        if (readSlot is null) return Unavailable(t);
        var visible = new List<int>(SlotCount);
        int answered = 0;
        for (int slot = 0; slot < SlotCount; slot++)
        {
            uint result;
            try { result = readSlot(slot); }
            catch (Exception ex) when (ex is not OutOfMemoryException)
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

        string scope = includeLegacyScope
            ? " " + t("Other controller types and Playnite input were not tested.",
                "Gli altri tipi di controller e l’input in Playnite non sono stati verificati.")
            : string.Empty;
        if (visible.Count == 0)
            return answered == SlotCount
                ? t("No XInput controllers were detected.", "Nessun controller XInput rilevato.") + scope
                : Unavailable(t);
        return t("XInput slots detected: ", "Slot XInput rilevati: ") + string.Join(", ", visible) + "."
            + (answered == SlotCount ? string.Empty
                : t(" Some slots could not be checked.", " Impossibile verificare alcuni slot.")) + scope;
    }

    private static string Unavailable(Func<string, string, string> t) =>
        t("XInput controller availability could not be verified.", "Impossibile verificare la disponibilità dei controller XInput.");
}
