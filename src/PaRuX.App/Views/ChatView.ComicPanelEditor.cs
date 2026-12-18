using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using PaRuX.Contracts;
using PaRuX.Models;
using PaRuX.Services;

namespace PaRuX.Views;

public sealed partial class ChatView
{
    private async Task ShowComicPanelEditorAsync(ChatMessage message, Button trigger)
    {
        ChatSession session = ChatSession.Current;
        Conversation owner = session.Conversation;
        var visit = _boundAttachmentVisit;
        var gaming = GamingManager.Current;
        long revision = session.ConversationRevision;
        if (XamlRoot is not { } root || !IsLoaded || !trigger.IsLoaded || trigger.XamlRoot != root
            || Visibility != Visibility.Visible || trigger.Visibility != Visibility.Visible || gaming.IsActive
            || !OwnsComposerVisit(owner, visit)
            || session.PrepareComicPanelEdit(message) is not { } selection || message.ComicStory is not { } draft)
        {
            ShowTransientStatus(T("Choose the current story in this chat to edit a panel.",
                "Scegli la storia corrente di questa chat per modificare una vignetta."));
            return;
        }

        var panel = new ComboBox { Header = T("Panel", "Vignetta"), HorizontalAlignment = HorizontalAlignment.Stretch };
        foreach (ComicStoryPanel item in draft.Panels)
            panel.Items.Add(item.Number.ToString(System.Globalization.CultureInfo.CurrentCulture));
        bool canAppend = draft.Panels.Length < ComicStoryDraft.MaximumPanels;
        if (canAppend) panel.Items.Add(T("Add a new panel", "Aggiungi una vignetta"));
        var field = new ComboBox { Header = T("Panel action", "Azione sulla vignetta"), HorizontalAlignment = HorizontalAlignment.Stretch };
        field.Items.Add(T("Caption", "Didascalia"));
        field.Items.Add(T("Image description", "Descrizione dell’immagine"));
        field.Items.Add(T("Caption and image description", "Didascalia e descrizione dell’immagine"));
        bool canMove = draft.Panels.Length > 1;
        if (canMove) field.Items.Add(T("Move to another position", "Sposta in un’altra posizione"));
        if (canMove) field.Items.Add(T("Remove from this draft", "Rimuovi da questa bozza"));
        int insertionAction = canAppend ? field.Items.Count : -1;
        if (canAppend) field.Items.Add(T("Insert before this panel", "Inserisci prima di questa vignetta"));
        int swapVisualAction = canMove ? field.Items.Count : -1;
        if (canMove) field.Items.Add(T("Swap image descriptions with another panel", "Scambia le descrizioni con un’altra vignetta"));
        var position = new ComboBox
        {
            Header = T("New position", "Nuova posizione"), HorizontalAlignment = HorizontalAlignment.Stretch,
            Visibility = Visibility.Collapsed
        };
        foreach (ComicStoryPanel item in draft.Panels)
            position.Items.Add(item.Number.ToString(System.Globalization.CultureInfo.CurrentCulture));
        AutomationProperties.SetAutomationId(position, "Chat_ComicPanel_Move_Position");
        var removalPreview = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed
        };
        AutomationProperties.SetAutomationId(removalPreview, "Chat_ComicPanel_Remove_Preview");
        var swapPreview = new TextBlock { TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
        AutomationProperties.SetAutomationId(swapPreview, "Chat_ComicPanel_Swap_Preview");
        AutomationProperties.SetLiveSetting(swapPreview, AutomationLiveSetting.Polite);
        var box = new TextBox { Header = T("Replacement text", "Testo sostitutivo"), TextWrapping = TextWrapping.Wrap };
        var appendedImage = new TextBox
        {
            Header = T("Image description", "Descrizione dell’immagine"),
            MaxLength = ComicStoryDraft.PanelFieldLimit(ComicPanelField.ImagePrompt),
            TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed
        };
        AutomationProperties.SetAutomationId(appendedImage, "Chat_ComicPanel_Append_ImageText");
        AutomationProperties.SetAutomationId(panel, "Chat_ComicPanel_Edit_Number");
        AutomationProperties.SetAutomationId(field, "Chat_ComicPanel_Edit_Field");
        AutomationProperties.SetAutomationId(box, "Chat_ComicPanel_Edit_Text");

        var dialog = new ContentDialog
        {
            Title = T("Edit comic panel", "Modifica vignetta"),
            XamlRoot = root,
            Content = new ScrollViewer
            {
                Content = new StackPanel
                {
                    Spacing = 8,
                    Children = { panel, field, position, removalPreview, swapPreview, box, appendedImage,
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

        bool Appending() => canAppend && panel.SelectedIndex == draft.Panels.Length;

        bool Inserting() => canAppend && !Appending() && field.SelectedIndex == insertionAction;

        bool EditingBoth() => !Appending() && field.SelectedIndex == 2;

        bool Moving() => !Appending() && canMove && field.SelectedIndex == 3;

        bool Removing() => !Appending() && canMove && field.SelectedIndex == 4;

        bool SwappingVisuals() => !Appending() && canMove && field.SelectedIndex == swapVisualAction;

        ComicPanelImageSwapReview? displayedSwap = null;
        long swapReviewVersion = 0;
        void UpdateCanSave()
        {
            bool swapping = SwappingVisuals();
            var currentSwap = swapping ? draft.ReviewPanelImageSwap(panel.SelectedIndex + 1, position.SelectedIndex + 1) : null;
            if (displayedSwap != currentSwap)
            {
                displayedSwap = currentSwap;
                swapReviewVersion++;
            }
            swapPreview.Visibility = swapping ? Visibility.Visible : Visibility.Collapsed;
            swapPreview.Text = !swapping ? string.Empty
                : displayedSwap?.Format(ChatItalian) ?? (position.SelectedIndex < 0
                    ? T("Choose the other panel to review both descriptions.", "Scegli l’altra vignetta per rivedere entrambe le descrizioni.")
                    : T("Choose a different panel with a different description.", "Scegli un’altra vignetta con una descrizione diversa."));
            dialog.IsPrimaryButtonEnabled = Appending()
                ? draft.AppendPanel(box.Text.Trim(), appendedImage.Text.Trim()) is not null
                : Inserting()
                    ? draft.InsertPanelBefore(panel.SelectedIndex + 1, box.Text.Trim(), appendedImage.Text.Trim()) is not null
                    : Removing()
                        ? draft.RemovePanel(panel.SelectedIndex + 1) is not null
                        : Moving()
                            ? draft.MovePanel(panel.SelectedIndex + 1, position.SelectedIndex + 1) is not null
                            : SwappingVisuals()
                                ? displayedSwap is not null
                                : EditingBoth()
                                    ? draft.EditPanelText(panel.SelectedIndex + 1, box.Text.Trim(), appendedImage.Text.Trim()) is not null
                                    : draft.EditPanel(panel.SelectedIndex + 1, SelectedField(), box.Text.Trim()) is not null;
        }

        void RefreshOriginal()
        {
            bool appending = Appending();
            field.Visibility = appending ? Visibility.Collapsed : Visibility.Visible;
            bool adding = appending || Inserting();
            bool editingBoth = EditingBoth();
            bool moving = Moving();
            bool swappingVisuals = SwappingVisuals();
            position.Visibility = moving || swappingVisuals ? Visibility.Visible : Visibility.Collapsed;
            position.Header = swappingVisuals ? T("Swap with panel", "Scambia con la vignetta")
                : T("New position", "Nuova posizione");
            bool removing = Removing();
            box.Visibility = moving || removing || swappingVisuals ? Visibility.Collapsed : Visibility.Visible;
            removalPreview.Visibility = removing ? Visibility.Visible : Visibility.Collapsed;
            removalPreview.Text = removing && panel.SelectedIndex >= 0 && panel.SelectedIndex < draft.Panels.Length
                ? T("This panel will be removed from the new draft. You can restore the previous draft.",
                    "Questa vignetta verrà rimossa dalla nuova bozza. Potrai ripristinare la bozza precedente.")
                    + "\n" + draft.Panels[panel.SelectedIndex].Caption
                : string.Empty;
            dialog.PrimaryButtonText = removing ? T("Remove and save draft", "Rimuovi e salva bozza")
                : T("Save draft", "Salva bozza");
            appendedImage.Visibility = adding || editingBoth ? Visibility.Visible : Visibility.Collapsed;
            box.Header = adding || editingBoth ? T("Caption", "Didascalia") : T("Replacement text", "Testo sostitutivo");
            position.SelectedIndex = -1;
            if (moving || removing || swappingVisuals)
            {
                UpdateCanSave();
                return;
            }
            if (adding)
            {
                box.MaxLength = ComicStoryDraft.PanelFieldLimit(ComicPanelField.Caption);
                box.Text = string.Empty;
                appendedImage.Text = string.Empty;
                UpdateCanSave();
                return;
            }

            ComicPanelField currentField = SelectedField();
            if ((!editingBoth && currentField == ComicPanelField.None) || panel.SelectedIndex < 0 || panel.SelectedIndex >= draft.Panels.Length)
            {
                UpdateCanSave();
                dialog.IsPrimaryButtonEnabled = false;
                return;
            }
            ComicStoryPanel current = draft.Panels[panel.SelectedIndex];
            box.MaxLength = ComicStoryDraft.PanelFieldLimit(editingBoth ? ComicPanelField.Caption : currentField);
            box.Text = editingBoth || currentField == ComicPanelField.Caption ? current.Caption : current.ImagePrompt;
            appendedImage.Text = editingBoth ? current.ImagePrompt : string.Empty;
            UpdateCanSave();
            dialog.IsPrimaryButtonEnabled = false;
        }

        panel.SelectionChanged += (_, _) => RefreshOriginal();
        field.SelectionChanged += (_, _) => RefreshOriginal();
        position.SelectionChanged += (_, _) => UpdateCanSave();
        box.TextChanged += (_, _) => UpdateCanSave();
        appendedImage.TextChanged += (_, _) => UpdateCanSave();
        panel.SelectedIndex = 0;
        field.SelectedIndex = 0;
        int retired = 0;
        bool OwnsEditor() => Volatile.Read(ref retired) == 0 && IsLoaded && trigger.IsLoaded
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
                    dialog.IsPrimaryButtonEnabled = false;
                    dialog.Content = null;
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException) { }
                try { dialog.Hide(); }
                catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException) { }
            }
            if (DispatcherQueue.HasThreadAccess) HideRetired();
            else DispatcherQueue.TryEnqueue(HideRetired);
        }
        void OnUnloaded(object? sender, RoutedEventArgs args) => Retire();
        void RetireOnGaming(object? sender, EventArgs args) { if (gaming.IsActive) Retire(); }
        bool confirmedAsSwap = false;
        ComicPanelImageSwapReview? confirmedSwap = null;
        long confirmedVersion = -1;
        dialog.PrimaryButtonClick += (_, args) =>
        {
            confirmedAsSwap = SwappingVisuals();
            confirmedSwap = confirmedAsSwap ? displayedSwap : null;
            confirmedVersion = swapReviewVersion;
            if (!OwnsEditor() || (confirmedAsSwap && confirmedSwap is null)) args.Cancel = true;
        };

        long? viewVisibility = null, triggerVisibility = null;
        session.ConversationChanged += Retire;
        Unloaded += OnUnloaded;
        trigger.Unloaded += OnUnloaded;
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
            if (!OwnsEditor()) return;
            ContentDialogResult result;
            try { result = await dialog.ShowAsync(); }
            catch (Exception)
            {
                if (OwnsEditor())
                    ShowTransientStatus(T("The panel editor could not open.", "Non è stato possibile aprire l’editor della vignetta."));
                return;
            }
            if (result == ContentDialogResult.Primary && OwnsEditor())
            {
                if (confirmedAsSwap || SwappingVisuals())
                {
                    if (confirmedSwap is not { } swap || confirmedVersion != swapReviewVersion
                        || !SwappingVisuals() || swap != displayedSwap
                        || swap != draft.ReviewPanelImageSwap(panel.SelectedIndex + 1, position.SelectedIndex + 1))
                        return;
                    if (!session.SavePreparedComicPanelImageSwap(selection, swap.First.Number, swap.Second.Number))
                        ShowTransientStatus(T("The draft or its reference changed. No descriptions were swapped.",
                            "La bozza o il riferimento è cambiato. Nessuna descrizione è stata scambiata."));
                    return;
                }

                bool saved = Appending()
                    ? session.SavePreparedComicPanelAppend(selection, box.Text, appendedImage.Text)
                    : Inserting()
                        ? session.SavePreparedComicPanelInsertionBefore(selection, panel.SelectedIndex + 1, box.Text, appendedImage.Text)
                        : Removing()
                            ? session.SavePreparedComicPanelRemoval(selection, panel.SelectedIndex + 1)
                            : Moving()
                                ? session.SavePreparedComicPanelMove(selection, panel.SelectedIndex + 1, position.SelectedIndex + 1)
                                : EditingBoth()
                                    ? session.SavePreparedComicPanelText(selection, panel.SelectedIndex + 1, box.Text, appendedImage.Text)
                                    : session.SavePreparedComicPanelEdit(selection, panel.SelectedIndex + 1, SelectedField(), box.Text);
                if (!saved) ShowTransientStatus(T("The draft could not be saved. Check that the selected story and its reference are still current.",
                    "Impossibile salvare la bozza. Verifica che la storia selezionata e il suo riferimento siano ancora attuali."));
            }
        }
        finally
        {
            Interlocked.Exchange(ref retired, 1);
            if (viewVisibility is long viewCallback) UnregisterPropertyChangedCallback(VisibilityProperty, viewCallback);
            if (triggerVisibility is long triggerCallback) trigger.UnregisterPropertyChangedCallback(VisibilityProperty, triggerCallback);
            Unloaded -= OnUnloaded;
            trigger.Unloaded -= OnUnloaded;
            gaming.StateChanged -= RetireOnGaming;
            session.ConversationChanged -= Retire;
        }
    }
}
