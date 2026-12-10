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

        void AddOption(string automationId, string label, bool hole)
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
            item.Click += async (_, _) => await ShowPrintableRevisionAsync(message, hole);
        }
    }

    private async Task ShowPrintableRevisionAsync(ChatMessage message, bool hole)
    {
        using var scope = TryCapturePrintableRevision(message);
        if (scope != null) await ShowPrintableRevisionAsync(scope, hole);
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
            MaxLength = 80
        };
        AutomationProperties.SetAutomationId(input,
            hole ? "Chat_Printable_Hole_Instruction" : "Chat_Printable_Height_Instruction");
        var content = new StackPanel { Spacing = 8 };
        content.Children.Add(new TextBlock
        {
            Text = hole
                ? T("Choose a vertical hole of 4–20 mm. For an offset from the STL bounding box center, try: Add a 5 mm through hole at X=-6 Y=3 mm. The cut is refused if clearance cannot be proved.",
                    "Scegli un foro verticale da 4 a 20 mm. Per spostarlo rispetto al centro dell’ingombro dello STL, prova: Aggiungi un foro passante da 5 mm a X=-6 Y=3 mm. Il foro viene rifiutato se non c’è spazio verificabile.")
                : T("‘Make it taller’ adds 10%. For a target, try ‘Set height to 42 mm’. For a previously enlarged reference cable clip or phone stand, try ‘Make it 2 mm shorter’. Use ‘Restore the original height’ to keep the current shape and remove its height scaling. The original file stays unchanged.",
                    "«Fallo più alto» aggiunge il 10%. Per una misura precisa, prova «Imposta l’altezza a 42 mm». Per una clip per cavi o un supporto per telefono di riferimento già alzati, prova «Abbassalo di 2 mm». Usa «Ripristina l’altezza iniziale» per mantenere la forma corrente ed eliminare la modifica in altezza. Il file originale non cambia."),
            TextWrapping = TextWrapping.Wrap
        });
        content.Children.Add(input);
        var dialog = new ContentDialog
        {
            XamlRoot = scope.Root, Title = T("Revise this STL", "Modifica questo STL"),
            Content = content, PrimaryButtonText = T("Create revised STL", "Crea STL modificato"),
            CloseButtonText = T("Cancel", "Annulla"), DefaultButton = ContentDialogButton.Close
        };
        try
        {
            if (await scope.ShowAsync(dialog) != ContentDialogResult.Primary || !scope.IsCurrent()) return;
        }
        catch (OperationCanceledException) when (scope.Token.IsCancellationRequested) { return; }
        catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            if (scope.IsCurrent())
                ShowTransientStatus(T("The revision dialog could not be opened.", "Impossibile aprire la finestra della modifica."));
            return;
        }
        string instruction = input.Text;
        bool supported = hole ? PrintableHoleRevision.TryDiameter(instruction, out _) : PrintableHeightRevision.IsSupported(instruction);
        if (!supported)
        {
            ShowTransientStatus(hole
                ? T("Specify a centered through hole or an exact X/Y offset, with a diameter of 4–20 mm.",
                    "Specifica un foro passante centrato oppure coordinate X/Y esatte, con diametro da 4 a 20 mm.")
                : T("Change the height in millimetres or use ‘Restore the original height’.", "Modifica l’altezza in millimetri oppure usa «Ripristina l’altezza iniziale»."));
            return;
        }
        if (!scope.IsCurrent()) return;
        if (!await scope.Session.RevisePrintableAsync(scope.Owner, scope.Message, instruction, scope.IsCurrent) && scope.IsCurrent())
            ShowTransientStatus(T("That STL is no longer an available revision target in this chat.",
                "Questo STL non è più disponibile per la modifica in questa chat."));
    }
}
