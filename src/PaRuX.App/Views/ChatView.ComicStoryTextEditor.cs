using System;
using System.Collections.Generic;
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
            PrimaryButtonText = T("Save story changes", "Salva le modifiche alla storia"),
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

        // A reset affects only the selected field; Save reviews every changed field together.
        string[] original = [draft.Title, draft.Narrative, draft.Continuity];
        string[] replacements = (string[])original.Clone();
        ComicStoryTextField[] fields = [ComicStoryTextField.Title, ComicStoryTextField.Narrative, ComicStoryTextField.Continuity];
        int[] limits = [ComicStoryDraft.MaximumTitleLength, ComicStoryDraft.MaximumNarrativeLength,
            ComicStoryDraft.MaximumContinuityLength];
        ComicStoryTextChanges? confirmed = null;
        int selected = -1;
        bool switching = false;

        string? ReplacementAt(int index)
        {
            string replacement = replacements[index].Trim();
            return string.Equals(replacement, original[index], StringComparison.Ordinal) ? null : replacement;
        }
        ComicStoryTextChanges CurrentChanges() => new(ReplacementAt(0), ReplacementAt(1), ReplacementAt(2));

        bool OwnsConfirmedReview() => OwnsReview() && selected >= 0
            && confirmed is { } accepted && accepted == CurrentChanges();

        void RefreshActions()
        {
            bool current = OwnsReview() && selected >= 0;
            reset.IsEnabled = current && box.Text != original[selected];
            dialog.IsPrimaryButtonEnabled = false;
            if (!current) return;

            ComicStoryTextChanges changes = CurrentChanges();
            if (changes.FieldMask == 0)
            {
                notice.Text = T("Choose a field to edit. All changed fields will appear here before you save.",
                    "Scegli un campo da modificare. Prima di salvare vedrai qui tutte le modifiche.");
                return;
            }

            var review = new List<string>(4);
            for (int i = 0; i < replacements.Length; i++)
            {
                if (ReplacementAt(i) is not { } replacement) continue;
                review.Add(fieldLabels[i] + "\n" + T("Before: ", "Prima: ") + original[i]
                    + "\n" + T("After: ", "Dopo: ") + replacement
                    + (draft.EditStoryText(fields[i], replacement) is not null ? string.Empty
                        : "\n" + T("Invalid text for this field.", "Testo non valido per questo campo.")));
            }
            if (changes.ApplyTo(draft) is not null)
            {
                dialog.IsPrimaryButtonEnabled = true;
                review.Add(changes.Narrative is not null
                    ? T("This saves one revision. Images are unchanged. Existing panels may no longer fit the story.",
                        "Verrà salvata una sola revisione. Le immagini non cambiano. Le vignette esistenti potrebbero non corrispondere al nuovo racconto.")
                    : T("This saves one revision. The reference, panels and images stay unchanged.",
                        "Verrà salvata una sola revisione. Riferimento, vignette e immagini non cambiano."));
            }
            else
                review.Add(T("Correct or reset the invalid text before saving. No fields will be saved separately.",
                    "Correggi o ripristina il testo non valido prima di salvare. I campi non verranno salvati separatamente."));
            notice.Text = string.Join("\n\n", review);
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
            confirmed = dialog.IsPrimaryButtonEnabled ? CurrentChanges() : null;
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

            if (!session.SavePreparedComicStoryTextChanges(selection, accepted, OwnsConfirmedReview) && OwnsReview())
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
