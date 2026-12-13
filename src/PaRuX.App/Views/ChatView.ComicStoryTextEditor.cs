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
    private async Task ShowComicStoryTextEditorAsync(ChatMessage message)
    {
        ChatSession session = ChatSession.Current;
        if (session.PrepareComicPanelEdit(message) is not { } selection || message.ComicStory is not { } draft
            || XamlRoot is not { } root)
        {
            ShowTransientStatus(T("Choose the current story in this chat to edit its text.",
                "Scegli la storia corrente di questa chat per modificarne il testo."));
            return;
        }

        var field = new ComboBox
        {
            Header = T("Story field", "Campo del racconto"), HorizontalAlignment = HorizontalAlignment.Stretch,
            Items = { T("Title", "Titolo"), T("Story text", "Testo del racconto"),
                T("Visual continuity", "Continuità visiva") }
        };
        AutomationProperties.SetAutomationId(field, "Chat_ComicStoryText_Field");
        var box = new TextBox { Header = T("Replacement text", "Testo sostitutivo"), TextWrapping = TextWrapping.Wrap };
        AutomationProperties.SetAutomationId(box, "Chat_ComicStoryText_Replacement");
        var notice = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var dialog = new ContentDialog
        {
            Title = T("Edit story text directly", "Modifica direttamente il testo"),
            XamlRoot = root,
            Content = new ScrollViewer { Content = new StackPanel { Spacing = 8, Children = { field, box, notice } } },
            PrimaryButtonText = T("Save draft", "Salva bozza"),
            CloseButtonText = T("Cancel", "Annulla"),
            DefaultButton = ContentDialogButton.Close,
            IsPrimaryButtonEnabled = false
        };
        AutomationProperties.SetAutomationId(dialog, "Chat_ComicStoryText_Dialog");

        // Keep each unsaved field in this dialog only. Save applies just the selected field.
        string[] replacements = [draft.Title, draft.Narrative, draft.Continuity];
        ComicStoryTextField[] fields = [ComicStoryTextField.Title, ComicStoryTextField.Narrative, ComicStoryTextField.Continuity];
        int[] limits = [ComicStoryDraft.MaximumTitleLength, ComicStoryDraft.MaximumNarrativeLength,
            ComicStoryDraft.MaximumContinuityLength];
        int selected = -1;
        bool switching = false;
        void UpdateCanSave() =>
            dialog.IsPrimaryButtonEnabled = selected >= 0
                && draft.EditStoryText(fields[selected], box.Text.Trim()) is not null;

        field.SelectionChanged += (_, _) =>
        {
            if (field.SelectedIndex < 0 || field.SelectedIndex >= fields.Length)
            {
                selected = -1;
                dialog.IsPrimaryButtonEnabled = false;
                return;
            }

            switching = true;
            selected = field.SelectedIndex;
            box.MaxLength = limits[selected];
            box.Text = replacements[selected];
            notice.Text = fields[selected] == ComicStoryTextField.Narrative
                ? T("Saves just the story text. Existing panels may no longer fit. No images change.",
                    "Salva solo il testo del racconto. Le vignette esistenti potrebbero non corrispondere più. Nessuna immagine cambia.")
                : T("Saves only the selected field. The character reference, panels and images do not change.",
                    "Salva solo il campo selezionato. Riferimento del personaggio, vignette e immagini non cambiano.");
            switching = false;
            UpdateCanSave();
        };
        box.TextChanged += (_, _) =>
        {
            if (switching || selected < 0) return;
            replacements[selected] = box.Text;
            UpdateCanSave();
        };
        field.SelectedIndex = 1;

        ContentDialogResult result;
        try { result = await dialog.ShowAsync(); }
        catch (Exception)
        {
            ShowTransientStatus(T("The story text editor could not open.", "Non è stato possibile aprire l’editor del racconto."));
            return;
        }

        if (result == ContentDialogResult.Primary && XamlRoot == root && selected >= 0
            && !session.SavePreparedComicStoryText(selection, fields[selected], box.Text))
            ShowTransientStatus(T("The draft could not be saved. Check that the selected story and its reference are still current.",
                "Impossibile salvare la bozza. Verifica che la storia selezionata e il suo riferimento siano ancora attuali."));
    }
}
