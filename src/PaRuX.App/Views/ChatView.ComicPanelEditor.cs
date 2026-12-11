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
    private async Task ShowComicPanelEditorAsync(ChatMessage message)
    {
        ChatSession session = ChatSession.Current;
        if (session.PrepareComicPanelEdit(message) is not { } selection || message.ComicStory is not { } draft
            || XamlRoot is not { } root)
        {
            ShowTransientStatus(T("Choose the current story in this chat to edit a panel.",
                "Scegli la storia corrente di questa chat per modificare una vignetta."));
            return;
        }

        var panel = new ComboBox { Header = T("Panel", "Vignetta"), HorizontalAlignment = HorizontalAlignment.Stretch };
        foreach (ComicStoryPanel item in draft.Panels)
            panel.Items.Add(item.Number.ToString(System.Globalization.CultureInfo.CurrentCulture));
        var field = new ComboBox { Header = T("Text to edit", "Testo da modificare"), HorizontalAlignment = HorizontalAlignment.Stretch };
        field.Items.Add(T("Caption", "Didascalia"));
        field.Items.Add(T("Image description", "Descrizione dell’immagine"));
        var box = new TextBox { Header = T("Replacement text", "Testo sostitutivo"), TextWrapping = TextWrapping.Wrap };
        AutomationProperties.SetAutomationId(panel, "Chat_ComicPanel_Edit_Number");
        AutomationProperties.SetAutomationId(field, "Chat_ComicPanel_Edit_Field");
        AutomationProperties.SetAutomationId(box, "Chat_ComicPanel_Edit_Text");

        var dialog = new ContentDialog
        {
            Title = T("Edit comic panel text", "Modifica testo vignetta"),
            XamlRoot = root,
            Content = new ScrollViewer
            {
                Content = new StackPanel
                {
                    Spacing = 8,
                    Children = { panel, field, box,
                        new TextBlock { TextWrapping = TextWrapping.Wrap,
                            Text = T("Saves a new draft. Does not generate or change images.",
                                "Salva una nuova bozza. Non genera né modifica immagini.") } }
                }
            },
            PrimaryButtonText = T("Save draft", "Salva bozza"),
            CloseButtonText = T("Cancel", "Annulla"),
            DefaultButton = ContentDialogButton.Close,
            IsPrimaryButtonEnabled = false
        };
        AutomationProperties.SetAutomationId(dialog, "Chat_ComicPanel_Edit_Dialog");

        ComicPanelField SelectedField() => field.SelectedIndex switch
        {
            0 => ComicPanelField.Caption,
            1 => ComicPanelField.ImagePrompt,
            _ => ComicPanelField.None
        };

        void RefreshOriginal()
        {
            ComicPanelField currentField = SelectedField();
            if (currentField == ComicPanelField.None || panel.SelectedIndex < 0 || panel.SelectedIndex >= draft.Panels.Length)
            {
                dialog.IsPrimaryButtonEnabled = false;
                return;
            }
            ComicStoryPanel current = draft.Panels[panel.SelectedIndex];
            box.MaxLength = ComicStoryDraft.PanelFieldLimit(currentField);
            box.Text = currentField == ComicPanelField.Caption ? current.Caption : current.ImagePrompt;
            dialog.IsPrimaryButtonEnabled = false;
        }

        panel.SelectionChanged += (_, _) => RefreshOriginal();
        field.SelectionChanged += (_, _) => RefreshOriginal();
        box.TextChanged += (_, _) => dialog.IsPrimaryButtonEnabled =
            draft.EditPanel(panel.SelectedIndex + 1, SelectedField(), box.Text.Trim()) is not null;
        panel.SelectedIndex = 0;
        field.SelectedIndex = 0;
        ContentDialogResult result;
        try { result = await dialog.ShowAsync(); }
        catch (Exception)
        {
            ShowTransientStatus(T("The panel editor could not open.", "Non è stato possibile aprire l’editor della vignetta."));
            return;
        }
        if (result == ContentDialogResult.Primary && XamlRoot == root
            && !session.SavePreparedComicPanelEdit(selection, panel.SelectedIndex + 1, SelectedField(), box.Text))
            ShowTransientStatus(T("The draft could not be saved. Check that the selected story and its reference are still current.",
                "Impossibile salvare la bozza. Verifica che la storia selezionata e il suo riferimento siano ancora attuali."));
    }
}
