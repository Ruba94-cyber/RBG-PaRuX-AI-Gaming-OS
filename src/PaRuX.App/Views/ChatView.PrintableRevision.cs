using System;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using PaRuX.Contracts;
using PaRuX.Models;
using PaRuX.Services;

namespace PaRuX.Views;

public sealed partial class ChatView
{
    private void AddPrintableRevisionAction(MenuFlyout flyout, ChatMessage message)
    {
        if (message.Role != "assistant") return;
        var viewport = new MenuFlyoutItem
        {
            Text = T("Inspect and edit this STL…", "Esamina e modifica questo STL…"),
            Visibility = Visibility.Collapsed
        };
        AutomationProperties.SetAutomationId(viewport, "Chat_Printable_Viewport_Item");
        flyout.Items.Add(viewport);
        flyout.Opening += (_, _) =>
        {
            ChatSession session = ChatSession.Current;
            viewport.Visibility = !session.IsBusy && ChatPrintableRevisionPolicy.IsSelectable(session.Conversation, message)
                ? Visibility.Visible : Visibility.Collapsed;
        };
        viewport.Click += async (_, _) => await ShowPrintableViewportAsync(message);
        AddOption("Chat_Printable_MakeTaller_Item", T("Change STL height…", "Modifica altezza STL…"), hole: false);
        AddOption("Chat_Printable_CenteredHole_Item", T("Add a through hole…", "Aggiungi un foro passante…"), hole: true);
        AddOption("Chat_Printable_RemoveBore_Item", T("Remove the last added through hole…", "Rimuovi l’ultimo foro passante aggiunto…"),
            hole: true, initial: T("Remove the last added through hole", "Rimuovi l’ultimo foro passante aggiunto"));

        void AddOption(string automationId, string label, bool hole, string? initial = null)
        {
            var item = new MenuFlyoutItem { Text = label, Visibility = Visibility.Collapsed };
            AutomationProperties.SetAutomationId(item, automationId);
            flyout.Items.Add(item);
            flyout.Opening += (_, _) =>
            {
                ChatSession session = ChatSession.Current;
                item.Visibility = !session.IsBusy && ChatPrintableRevisionPolicy.IsSelectable(session.Conversation, message)
                    ? Visibility.Visible : Visibility.Collapsed;
            };
            item.Click += async (_, _) => await ShowPrintableRevisionAsync(message, hole, initial);
        }
    }

    private async Task ShowPrintableRevisionAsync(ChatMessage message, bool hole, string? initialInstruction = null)
    {
        using var scope = TryCapturePrintableRevision(message);
        if (scope != null) await ShowPrintableRevisionAsync(scope, hole, initialInstruction);
    }

    private async Task ShowPrintableRevisionAsync(PrintableRevisionScope scope, bool hole, string? initialInstruction = null)
    {
        if (!scope.IsCurrent()) return;
        var input = new TextBox
        {
            Header = T("Revision instruction", "Istruzione per la modifica"),
            Text = initialInstruction ?? (hole
                ? T("Add a centered 5 mm through hole", "Aggiungi un foro passante centrato da 5 mm")
                : T("Make it taller", "Fallo più alto")),
            MaxLength = hole ? PrintableHoleRevision.MaximumCombinedBoreInstructionLength : 80
        };
        AutomationProperties.SetAutomationId(input,
            hole ? "Chat_Printable_Hole_Instruction" : "Chat_Printable_Height_Instruction");
        var content = new StackPanel { Spacing = 8 };
        content.Children.Add(new TextBlock
        {
            Text = hole
                ? T("Choose a vertical hole of 4–20 mm. For an offset from the STL bounding box center, try: Add a 5 mm through hole at X=-6 Y=3 mm. The cut is refused if clearance cannot be proved. To change only the diameter of the last added hole, try: Resize the last added through hole to 6 mm. Move the last added through hole to X=6 Y=-25 mm keeps its diameter. Remove the last added through hole closes it in a separate copy. For a reference phone stand only, try: Move and resize the last added through hole to X=6 Y=-25 mm, diameter 6 mm. These edits require a verified reference shape.",
                    "Scegli un foro verticale da 4 a 20 mm. Per spostarlo rispetto al centro dell’ingombro dello STL, prova: Aggiungi un foro passante da 5 mm a X=-6 Y=3 mm. Il foro viene rifiutato se non c’è spazio verificabile. Per cambiare solo il diametro dell’ultimo foro, prova: Ridimensiona l’ultimo foro passante aggiunto a 6 mm. Sposta l’ultimo foro passante aggiunto a X=6 Y=-25 mm mantiene il diametro. Rimuovi l’ultimo foro passante aggiunto lo chiude in una copia separata. Solo per il supporto di riferimento, prova: Sposta e ridimensiona l’ultimo foro a X=6 Y=-25 mm, diametro 6 mm. Queste modifiche richiedono un modello di riferimento verificato.")
                : T("‘Make it taller’ adds 10%. For a target, try ‘Set height to 42 mm’. For a previously enlarged reference cable clip or phone stand, try ‘Make it 2 mm shorter’. Use ‘Restore the original height’ to keep the current shape and remove its height scaling. The original file stays unchanged.",
                    "«Fallo più alto» aggiunge il 10%. Per una misura precisa, prova «Imposta l’altezza a 42 mm». Per una clip per cavi o un supporto per telefono di riferimento già alzati, prova «Abbassalo di 2 mm». Usa «Ripristina l’altezza iniziale» per mantenere la forma corrente ed eliminare la modifica in altezza. Il file originale non cambia."),
            TextWrapping = TextWrapping.Wrap
        });
        content.Children.Add(input);
        var validation = new TextBlock { TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
        AutomationProperties.SetAutomationId(validation, "Chat_Printable_RevisionValidation");
        AutomationProperties.SetLiveSetting(validation, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
        content.Children.Add(validation);
        var dialog = new ContentDialog
        {
            XamlRoot = scope.Root, Title = T("Revise this STL", "Modifica questo STL"),
            Content = content, PrimaryButtonText = T("Create revised STL", "Crea STL modificato"),
            CloseButtonText = T("Cancel", "Annulla"), DefaultButton = ContentDialogButton.Close
        };
        bool Supported(string text) => hole
            ? PrintableHoleRevision.TryParse(text, out _) || PrintableHoleRevision.IsRemoveLatestBore(text)
                || PrintableHoleRevision.TryResizeLatestBore(text, out _)
                || PrintableHoleRevision.TryMoveLatestBore(text, out _, out _)
                || PrintableHoleRevision.TryMoveResizeLatestBore(text, out _)
            : PrintableHeightRevision.IsSupported(text);
        void RefreshValidation()
        {
            bool valid = Supported(input.Text);
            dialog.IsPrimaryButtonEnabled = valid;
            validation.Visibility = valid ? Visibility.Collapsed : Visibility.Visible;
            validation.Text = valid ? string.Empty : hole
                ? T("Specify a centered through hole or an exact X/Y offset, with a diameter of 4–20 mm, or resize, move or remove the last added through hole.",
                    "Specifica un foro passante centrato oppure coordinate X/Y esatte, con diametro da 4 a 20 mm, oppure ridimensiona, sposta o rimuovi l’ultimo foro passante aggiunto.")
                : T("Change the height in millimetres or use ‘Restore the original height’.", "Modifica l’altezza in millimetri oppure usa «Ripristina l’altezza iniziale».");
        }

        string? instruction = null;
        input.TextChanged += (_, _) => RefreshValidation();
        dialog.PrimaryButtonClick += (_, args) =>
        {
            string proposed = input.Text;
            if (!scope.IsCurrent() || !Supported(proposed))
            {
                instruction = null;
                args.Cancel = true;
                RefreshValidation();
                return;
            }
            instruction = proposed;
        };
        RefreshValidation();
        try
        {
            if (await scope.ShowAsync(dialog) != ContentDialogResult.Primary
                || instruction is null || !scope.IsCurrent()) return;
        }
        catch (OperationCanceledException) when (scope.Token.IsCancellationRequested) { return; }
        catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            if (scope.IsCurrent())
                ShowTransientStatus(T("The revision dialog could not be opened.", "Impossibile aprire la finestra della modifica."));
            return;
        }
        if (!await scope.Session.RevisePrintableAsync(scope.Owner, scope.Message, instruction, scope.IsCurrent) && scope.IsCurrent())
            ShowTransientStatus(T("That STL is no longer an available revision target in this chat.",
                "Questo STL non è più disponibile per la modifica in questa chat."));
    }
}
