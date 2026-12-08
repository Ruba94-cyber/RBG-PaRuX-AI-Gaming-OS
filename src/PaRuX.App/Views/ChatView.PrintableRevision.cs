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
        AddOption("Chat_Printable_MakeTaller_Item", T("Make this STL taller…", "Fai questo STL più alto…"), hole: false);
        AddOption("Chat_Printable_CenteredHole_Item", T("Add a centered through hole…", "Aggiungi un foro passante centrato…"), hole: true);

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
        ChatSession session = ChatSession.Current;
        Conversation owner = session.Conversation;
        if (session.IsBusy || !ChatPrintableRevisionPolicy.IsSelectable(owner, message)) return;
        var input = new TextBox
        {
            Header = T("Revision instruction", "Istruzione per la modifica"),
            Text = hole
                ? T("Add a centered 5 mm through hole", "Aggiungi un foro passante centrato da 5 mm")
                : T("Make it taller", "Fallo più alto"),
            MaxLength = 80
        };
        AutomationProperties.SetAutomationId(input,
            hole ? "Chat_Printable_Hole_Instruction" : "Chat_Printable_Height_Instruction");
        var content = new StackPanel { Spacing = 8 };
        content.Children.Add(new TextBlock
        {
            Text = hole
                ? T("The hole is vertical and centered. Specify a diameter from 4 to 20 mm. If solid material cannot be verified in the center, no hole is placed.",
                    "Il foro è verticale e centrato. Indica un diametro da 4 a 20 mm. Se non è possibile verificare materiale pieno al centro, il foro non viene praticato.")
                : T("This increases height by 10% and keeps width and depth. The original STL stays unchanged.",
                    "L’altezza aumenta del 10%; larghezza e profondità restano uguali. Lo STL originale non cambia."),
            TextWrapping = TextWrapping.Wrap
        });
        content.Children.Add(input);
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot, Title = T("Revise this STL", "Modifica questo STL"),
            Content = content, PrimaryButtonText = T("Create revised STL", "Crea STL modificato"),
            CloseButtonText = T("Cancel", "Annulla"), DefaultButton = ContentDialogButton.Close
        };
        try
        {
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        }
        catch (InvalidOperationException)
        {
            ShowTransientStatus(T("The revision dialog could not be opened.", "Impossibile aprire la finestra della modifica."));
            return;
        }
        bool supported = hole ? PrintableHoleRevision.TryDiameter(input.Text, out _) : PrintableHeightRevision.IsHeightIncrease(input.Text);
        if (!supported)
        {
            ShowTransientStatus(hole
                ? T("Specify the centered through hole and a diameter of 4–20 mm.",
                    "Specifica un foro passante centrato con diametro da 4 a 20 mm.")
                : T("Only ‘Make it taller’ is supported here.", "Qui è supportata soltanto l’istruzione «Fallo più alto»."));
            return;
        }
        if (!await session.RevisePrintableAsync(owner, message, input.Text))
            ShowTransientStatus(T("That STL is no longer an available revision target in this chat.",
                "Questo STL non è più disponibile per la modifica in questa chat."));
    }
}
