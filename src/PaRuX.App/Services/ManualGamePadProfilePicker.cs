using System;
using System.Collections.Generic;
using PaRuX.Contracts;

namespace PaRuX.Services;

/// <summary>Presentation only. Listing an entry is not approval to launch, arm, or switch mappings.</summary>
public static class ManualGamePadProfilePicker
{
    public static string Help(bool italian) => italian
        ? "PaRuX cambia profilo automaticamente solo dopo un avvio verificato dalla libreria manuale, con ritorno automatico all’IA abilitato e inoltro del controller già attivato. Gli avvii tramite client degli store, Playnite o emulatore alternativo e le applicazioni non cambiano profilo automaticamente. Puoi comunque scegliere una voce prima di avviare l’inoltro manualmente."
        : "PaRuX switches profiles automatically only after a verified launch from your manual games library, with automatic return to AI enabled and controller forwarding already turned on. Store-client handoffs, Playnite, alternate-emulator launches and applications do not switch profiles automatically. You can still choose an entry before starting forwarding yourself.";

    public static string ChoiceLabel(ManualGameDto entry, bool italian)
    {
        if (string.Equals(entry.Kind, ManualEntryKinds.Game, StringComparison.OrdinalIgnoreCase))
            return entry.Name;
        if (string.Equals(entry.Kind, ManualEntryKinds.Application, StringComparison.OrdinalIgnoreCase))
            return entry.Name + (italian ? " (applicazione: solo selezione manuale)" : " (application: manual selection only)");
        return entry.Name + (italian ? " (solo selezione manuale)" : " (manual selection only)");
    }

    /// <summary>The first picker item is always the controller's default mapping.</summary>
    public static int SelectionIndex(IReadOnlyList<ManualGameDto> entries, string? selectedId)
    {
        if (!string.IsNullOrEmpty(selectedId))
            for (int i = 0; i < entries.Count; i++)
                if (string.Equals(entries[i].Id, selectedId, StringComparison.Ordinal))
                    return i + 1;
        return 0;
    }

    public static string ListStatus(bool loaded, int count, bool italian) => (loaded, count > 0) switch
    {
        (false, _) => italian ? "Impossibile aggiornare le voci salvate." : "Could not refresh the saved entries.",
        (true, false) => italian ? "Non ci sono voci nella libreria manuale." : "There are no entries in the manual library.",
        _ => italian ? "Scegli una voce per caricare o salvare il suo profilo." : "Choose an entry to load or save its profile."
    };
}
