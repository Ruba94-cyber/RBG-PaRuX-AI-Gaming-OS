using System;
using System.Threading;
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
    private async Task ShowComicStoryTextEditorAsync(ChatMessage message, Button trigger)
    {
        ChatSession session = ChatSession.Current;
        Conversation owner = session.Conversation;
        var visit = _boundAttachmentVisit;
        var gaming = GamingManager.Current;
        long revision = session.ConversationRevision;
        if (XamlRoot is not { } root || !IsLoaded || !trigger.IsLoaded || trigger.XamlRoot != root
            || Visibility != Visibility.Visible || !OwnsComposerVisit(owner, visit)
            || session.PrepareComicPanelEdit(message) is not { } selection || message.ComicStory is not { } draft)
        {
            ShowTransientStatus(T("Choose the current story in this chat to edit its text.",
                "Scegli la storia corrente di questa chat per modificarne il testo."));
            return;
        }

        string[] fieldLabels = [T("Title", "Titolo"), T("Story text", "Testo del racconto"),
            T("Visual continuity", "Continuità visiva")];
        var field = new ComboBox
        {
            Header = T("Story field", "Campo del racconto"), HorizontalAlignment = HorizontalAlignment.Stretch,
            ItemsSource = fieldLabels
        };
        AutomationProperties.SetAutomationId(field, "Chat_ComicStoryText_Field");
        var box = new TextBox { Header = T("Replacement text", "Testo sostitutivo"), TextWrapping = TextWrapping.Wrap };
        AutomationProperties.SetAutomationId(box, "Chat_ComicStoryText_Replacement");
        var notice = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var reset = new Button
        {
            Content = new TextBlock { Text = T("Reset selected field", "Ripristina campo selezionato"), TextWrapping = TextWrapping.Wrap },
            IsEnabled = false
        };
        AutomationProperties.SetAutomationId(reset, "Chat_ComicStoryText_ResetField");
        AutomationProperties.SetHelpText(reset, T("Restore only this field to its saved text. Other unsaved fields are kept.",
            "Ripristina solo questo campo al testo salvato. Gli altri campi non salvati restano invariati."));
        var dialog = new ContentDialog
        {
            Title = T("Edit story text directly", "Modifica direttamente il testo"),
            XamlRoot = root,
            Content = new ScrollViewer { Content = new StackPanel { Spacing = 8, Children = { field, box, reset, notice } } },
            PrimaryButtonText = T("Save this field", "Salva questo campo"),
            CloseButtonText = T("Cancel", "Annulla"),
            DefaultButton = ContentDialogButton.Close,
            IsPrimaryButtonEnabled = false
        };
        AutomationProperties.SetAutomationId(dialog, "Chat_ComicStoryText_Dialog");

        int retired = 0;
        bool OwnsReview() => Volatile.Read(ref retired) == 0 && IsLoaded && trigger.IsLoaded
            && XamlRoot == root && trigger.XamlRoot == root && Visibility == Visibility.Visible
            && trigger.Visibility == Visibility.Visible && !gaming.IsActive
            && session.ConversationRevision == revision && OwnsComposerVisit(owner, visit);
        void Retire()
        {
            if (Interlocked.Exchange(ref retired, 1) != 0) return;
            void HideRetired()
            {
                try
                {
                    dialog.IsPrimaryButtonEnabled = reset.IsEnabled = false;
                    dialog.Content = null;
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException) { }
                try { dialog.Hide(); }
                catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException) { }
            }
            if (DispatcherQueue.HasThreadAccess) HideRetired();
            else DispatcherQueue.TryEnqueue(HideRetired);
        }
        void RetireOnUnload(object sender, RoutedEventArgs args) => Retire();
        void RetireOnGaming(object? sender, EventArgs args) { if (gaming.IsActive) Retire(); }

        // Other unsaved fields stay in this dialog; reset/save affect only one.
        string[] original = [draft.Title, draft.Narrative, draft.Continuity];
        string[] replacements = (string[])original.Clone();
        ComicStoryTextField[] fields = [ComicStoryTextField.Title, ComicStoryTextField.Narrative, ComicStoryTextField.Continuity];
        int[] limits = [ComicStoryDraft.MaximumTitleLength, ComicStoryDraft.MaximumNarrativeLength,
            ComicStoryDraft.MaximumContinuityLength];
        (ComicStoryTextField Field, string Text)? confirmed = null;
        int selected = -1;
        bool switching = false;
        int OtherScratchField()
        {
            for (int i = 0; i < replacements.Length; i++)
                if (i != selected && !string.Equals(replacements[i].Trim(), original[i], StringComparison.Ordinal))
                    return i;
            return -1;
        }

        bool OwnsConfirmedReview() => OwnsReview() && selected >= 0 && OtherScratchField() < 0
            && confirmed is { } accepted && accepted.Field == fields[selected] && accepted.Text == box.Text;

        void RefreshActions()
        {
            bool current = OwnsReview() && selected >= 0;
            reset.IsEnabled = current && box.Text != original[selected];
            dialog.IsPrimaryButtonEnabled = false;
            if (!current) return;

            int other = OtherScratchField();
            if (other >= 0)
            {
                string pending = fieldLabels[other];
                notice.Text = box.Text.Trim() == original[selected]
                    ? T($"“{pending}” has unsaved changes. Select it to review those changes.",
                        $"«{pending}» contiene modifiche non salvate. Selezionalo per rivederle.")
                    : T($"“{pending}” also has unsaved changes. Reset the other edited fields before saving this one. Switching fields keeps unsaved changes here.",
                        $"Anche «{pending}» contiene modifiche non salvate. Ripristina gli altri campi modificati prima di salvare questo. Cambiare campo conserva qui le modifiche.");
                return;
            }

            notice.Text = fields[selected] == ComicStoryTextField.Narrative
                ? T("Saves just the story text. Existing panels may no longer fit. No images change.",
                    "Salva solo il testo del racconto. Le vignette esistenti potrebbero non corrispondere più. Nessuna immagine cambia.")
                : T("Saves only the selected field. The character reference, panels and images do not change.",
                    "Salva solo il campo selezionato. Riferimento del personaggio, vignette e immagini non cambiano.");
            dialog.IsPrimaryButtonEnabled = draft.EditStoryText(fields[selected], box.Text.Trim()) is not null;
        }

        field.SelectionChanged += (_, _) =>
        {
            if (!OwnsReview()) return;
            confirmed = null;
            if (field.SelectedIndex < 0 || field.SelectedIndex >= fields.Length)
            {
                selected = -1;
                RefreshActions();
                return;
            }

            switching = true;
            selected = field.SelectedIndex;
            box.MaxLength = limits[selected];
            box.Text = replacements[selected];
            switching = false;
            RefreshActions();
        };
        box.TextChanged += (_, _) =>
        {
            if (switching || selected < 0 || !OwnsReview()) return;
            if (box.Text == replacements[selected]) return;
            confirmed = null;
            replacements[selected] = box.Text;
            RefreshActions();
        };
        reset.Click += (_, _) =>
        {
            if (!OwnsReview() || !reset.IsEnabled || selected < 0) return;
            confirmed = null;
            replacements[selected] = original[selected];
            box.Text = original[selected];
            RefreshActions();
        };
        dialog.PrimaryButtonClick += (_, args) =>
        {
            RefreshActions();
            confirmed = dialog.IsPrimaryButtonEnabled ? (fields[selected], box.Text) : null;
            if (confirmed is null) args.Cancel = true;
        };

        long? viewVisibility = null, triggerVisibility = null;
        session.ConversationChanged += Retire;
        Unloaded += RetireOnUnload;
        trigger.Unloaded += RetireOnUnload;
        gaming.StateChanged += RetireOnGaming;
        try
        {
            viewVisibility = RegisterPropertyChangedCallback(VisibilityProperty, (_, _) =>
            {
                if (Visibility != Visibility.Visible) Retire();
            });
            triggerVisibility = trigger.RegisterPropertyChangedCallback(VisibilityProperty, (_, _) =>
            {
                if (trigger.Visibility != Visibility.Visible) Retire();
            });
            if (!OwnsReview()) return;
            field.SelectedIndex = 1;
            ContentDialogResult result = await dialog.ShowAsync();
            if (result != ContentDialogResult.Primary || !OwnsConfirmedReview() || confirmed is not { } accepted) return;

            if (!session.SavePreparedComicStoryText(selection, accepted.Field, accepted.Text, OwnsConfirmedReview) && OwnsReview())
                ShowTransientStatus(T("The draft could not be saved. Check that the selected story and its reference are still current.",
                    "Impossibile salvare la bozza. Verifica che la storia selezionata e il suo riferimento siano ancora attuali."));
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            if (OwnsReview())
                ShowTransientStatus(T("The story text editor could not open.", "Non è stato possibile aprire l’editor del racconto."));
        }
        finally
        {
            Interlocked.Exchange(ref retired, 1);
            if (viewVisibility is long viewCallback) UnregisterPropertyChangedCallback(VisibilityProperty, viewCallback);
            if (triggerVisibility is long triggerCallback) trigger.UnregisterPropertyChangedCallback(VisibilityProperty, triggerCallback);
            session.ConversationChanged -= Retire;
            Unloaded -= RetireOnUnload;
            trigger.Unloaded -= RetireOnUnload;
            gaming.StateChanged -= RetireOnGaming;
        }
    }
}
