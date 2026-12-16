using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using PaRuX.Models;
using PaRuX.Services;

namespace PaRuX.Views;

public sealed partial class ChatView
{
    private async Task ShowComicStoryboardCopyAsync(ChatMessage message,
        ChatSession.ComicStoryboardSelection? composerSelection = null, int? composerPanel = null, string? composerText = null)
    {
        var session = ChatSession.Current;
        var owner = session.Conversation;
        var visit = _boundAttachmentVisit;
        var gaming = GamingManager.Current;
        if (XamlRoot is not { } root || !IsLoaded || !OwnsComposerVisit(owner, visit)
            || (composerSelection ?? session.PrepareComicStoryboardCopy(message)) is not { } selection
            || !ReferenceEquals(owner, selection.Owner)
            || (composerPanel is { } number && (composerText is null || InputBox.Text != composerText
                || number < 1 || number > selection.Draft.Panels.Length
                || selection.Board.Scenes.Count >= ChatCharacterReferencePolicy.MaximumScenes)))
        {
            ShowTransientStatus(T("Open a current comic and a storyboard on the same pinned character. Finish or discard any pending render review first.",
                "Apri un fumetto corrente e uno storyboard sullo stesso personaggio fissato. Prima completa o scarta eventuali rendering in sospeso."));
            return;
        }

        var panel = new ComboBox { Header = T("Comic panel", "Vignetta"), HorizontalAlignment = HorizontalAlignment.Stretch };
        var scene = new ComboBox { Header = T("Storyboard scene", "Scena dello storyboard"), HorizontalAlignment = HorizontalAlignment.Stretch };
        foreach (var item in selection.Draft.Panels) panel.Items.Add(T("Panel ", "Vignetta ") + item.Number);
        for (int i = 0; i < selection.Board.Scenes.Count; i++)
            scene.Items.Add((i + 1) + ". " + selection.Board.Scenes[i].Title);
        panel.IsEnabled = scene.IsEnabled = composerPanel is null;
        int appendIndex = selection.Board.Scenes.Count;
        if (appendIndex < ChatCharacterReferencePolicy.MaximumScenes)
            scene.Items.Add(T("Add a new scene at the end", "Aggiungi una scena in coda"));
        var title = new TextBox { Header = T("New scene title", "Titolo della nuova scena"), MaxLength = 96, Visibility = Visibility.Collapsed };
        var motion = new TextBox
        {
            Header = T("New scene motion prompt", "Descrizione del movimento della nuova scena"),
            MaxLength = 1000, TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed
        };
        AutomationProperties.SetAutomationId(title, "Chat_ComicStoryboard_NewTitle");
        AutomationProperties.SetAutomationId(motion, "Chat_ComicStoryboard_NewMotion");
        AutomationProperties.SetAutomationId(panel, "Chat_ComicStoryboard_Panel");
        AutomationProperties.SetAutomationId(scene, "Chat_ComicStoryboard_Scene");
        var preview = new TextBlock { TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = false };
        AutomationProperties.SetLiveSetting(preview, AutomationLiveSetting.Polite);
        AutomationProperties.SetAutomationId(preview, "Chat_ComicStoryboard_Preview");
        var dialog = new ContentDialog
        {
            XamlRoot = root,
            Title = T("Use a comic description in your storyboard", "Usa la descrizione di una vignetta nello storyboard"),
            PrimaryButtonText = T("Use selected description", "Usa la descrizione selezionata"),
            CloseButtonText = T("Cancel", "Annulla"),
            DefaultButton = ContentDialogButton.Close,
            IsPrimaryButtonEnabled = false,
            Content = CreateComicTextReviewScroll(new StackPanel
            {
                Spacing = 8,
                Children = { panel, scene, title, motion, preview }
            }, T("Comic to storyboard review", "Riepilogo da fumetto a storyboard"), "Chat_ComicStoryboard_ReviewScroll")
        };
        AutomationProperties.SetAutomationId(dialog, "Chat_ComicStoryboard_Dialog");
        int retired = 0;
        bool OwnsReview() => Volatile.Read(ref retired) == 0 && IsLoaded && XamlRoot == root
            && !gaming.IsActive && OwnsComposerVisit(owner, visit)
            && (composerText is null || (InputBox.Text == composerText && _pendingAttachments.Count == 0));
        void Retire()
        {
            if (Interlocked.Exchange(ref retired, 1) != 0) return;
            DispatcherQueue.TryEnqueue(() =>
            {
                try { dialog.Hide(); }
                catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException) { }
            });
        }
        void RetireOnUnload(object sender, RoutedEventArgs args) => Retire();
        void RetireOnGaming(object? sender, EventArgs args) { if (gaming.IsActive) Retire(); }

        ComicStoryboardBridge.Review? shown = null, confirmed = null;
        ComicStoryboardBridge.AppendReview? appendShown = null, appendConfirmed = null;
        void Refresh()
        {
            bool append = scene.SelectedIndex == appendIndex;
            title.Visibility = motion.Visibility = append ? Visibility.Visible : Visibility.Collapsed;
            dialog.PrimaryButtonText = append ? T("Add scene", "Aggiungi scena")
                : scene.SelectedIndex >= 0 ? T("Replace scene still prompt", "Sostituisci la descrizione della scena")
                : T("Use selected description", "Usa la descrizione selezionata");
            shown = !append && OwnsReview() ? ComicStoryboardBridge.Select(selection.Draft, selection.Board,
                panel.SelectedIndex + 1, scene.SelectedIndex + 1) : null;
            appendShown = append && OwnsReview() ? ComicStoryboardBridge.SelectAppend(selection.Draft, selection.Board,
                panel.SelectedIndex + 1, title.Text, motion.Text) : null;
            preview.Text = appendShown is { } newScene
                ? T("Storyboard: ", "Storyboard: ") + newScene.BoardTitle + "\n\n"
                    + T($"New scene {newScene.Position}: ", $"Nuova scena {newScene.Position}: ") + newScene.Title + "\n\n"
                    + T("Exact comic image description", "Descrizione esatta della vignetta") + "\n" + newScene.Panel.ImagePrompt + "\n\n"
                    + T("Motion prompt", "Descrizione del movimento") + "\n" + newScene.Motion + "\n\n"
                    + T("Adds text only. Existing scenes and their files are unchanged. Nothing is rendered.",
                        "Aggiunge solo il testo. Le scene esistenti e i loro file non cambiano. Non viene eseguito alcun rendering.")
                : shown is { } reviewed
                    ? T("Storyboard: ", "Storyboard: ") + reviewed.BoardTitle + "\n\n"
                        + T("Current still prompt", "Descrizione attuale") + "\n" + reviewed.Scene.Still + "\n\n"
                        + T("Comic description to use", "Descrizione della vignetta da usare") + "\n" + reviewed.Panel.ImagePrompt + "\n\n"
                        + T("This edit does not replace the previous scene’s files. The new scene revision needs its own media. Nothing is rendered.",
                            "Questa modifica non sostituisce i file della scena precedente. La nuova revisione della scena richiede i propri media. Non viene eseguito alcun rendering.")
                    : append ? T("Choose a comic panel and enter a single-line title and motion description. Fields must fit without changes.",
                        "Scegli una vignetta e inserisci un titolo e una descrizione del movimento su una sola riga. I campi devono poter essere usati senza modifiche.")
                        : T("Choose one panel and one scene. Identical descriptions or descriptions that do not fit a storyboard prompt cannot be copied.",
                            "Scegli una vignetta e una scena. Le descrizioni identiche o non compatibili con un prompt dello storyboard non possono essere copiate.");
            dialog.IsPrimaryButtonEnabled = shown is not null || appendShown is not null;
        }
        panel.SelectionChanged += (_, _) => Refresh();
        scene.SelectionChanged += (_, _) => Refresh();
        title.TextChanged += (_, _) => Refresh();
        motion.TextChanged += (_, _) => Refresh();
        dialog.PrimaryButtonClick += (_, args) =>
        {
            confirmed = OwnsReview() ? shown : null;
            appendConfirmed = OwnsReview() ? appendShown : null;
            if (confirmed is null && appendConfirmed is null) args.Cancel = true;
        };
        if (composerPanel is { } selectedPanel)
        {
            panel.SelectedIndex = selectedPanel - 1;
            scene.SelectedIndex = appendIndex;
        }
        else if (appendIndex == 0) scene.SelectedIndex = 0;
        Refresh();
        session.ConversationChanged += Retire;
        Unloaded += RetireOnUnload;
        gaming.StateChanged += RetireOnGaming;
        try
        {
            if (!OwnsReview()) return;
            ContentDialogResult result = await dialog.ShowAsync();
            if (result != ContentDialogResult.Primary || !OwnsReview()) return;
            bool saved;
            if (appendConfirmed is not null && ReferenceEquals(appendShown, appendConfirmed))
                saved = session.SaveComicStoryboardAppend(selection, appendConfirmed, OwnsReview);
            else
            {
                if (confirmed is null || !ReferenceEquals(shown, confirmed)) return;
                saved = session.SaveComicStoryboardCopy(selection, confirmed, OwnsReview);
            }
            if (saved && composerText is not null && OwnsReview())
            {
                ChatDraftCoordinator.Current.ClearDraft(owner.Id);
                InputBox.Text = string.Empty;
                SetRoutePreview(null);
            }
            else if (!saved && OwnsReview())
                ShowTransientStatus(T("The comic, pinned reference or storyboard changed, or the draft could not be saved. No prompt was changed.",
                    "Il fumetto, il riferimento fissato o lo storyboard è cambiato, oppure non è stato possibile salvare la bozza. Nessuna descrizione è stata modificata."));
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            if (OwnsReview()) ShowTransientStatus(T("Could not open the storyboard review.", "Impossibile aprire l’anteprima dello storyboard."));
        }
        finally
        {
            session.ConversationChanged -= Retire;
            Unloaded -= RetireOnUnload;
            gaming.StateChanged -= RetireOnGaming;
        }
    }

    private Task ShowComicStoryboardBatchAppendAsync(ChatSession.ComicStoryboardSelection selection,
        ComicStoryboardBridge.PanelRange range, string composerText)
    {
        if (!range.Fits(selection.Draft, selection.Board)) return Task.CompletedTask;
        var session = ChatSession.Current;
        return ShowComicStoryboardBatchReviewAsync<ComicStoryboardBridge.BatchAppendReview>(selection.Owner, range, composerText,
            (number, includeContinuity) => ComicStoryboardBridge.BatchStillText(selection.Draft, number, includeContinuity),
            (inputs, includeContinuity) => ComicStoryboardBridge.SelectBatchAppendWithOptions(
                selection.Draft, selection.Board, range, inputs, includeContinuity),
            (confirmed, OwnsReview) => session.SaveComicStoryboardBatchAppend(selection, confirmed, OwnsReview),
            textOnly: false);
    }

    private Task ShowTextComicStoryboardBatchAppendAsync(ChatSession.TextComicBatchContext context, string composerText) =>
        ShowComicStoryboardBatchReviewAsync<TextComicBatchSelection>(context.Owner, context.Range, composerText,
            (number, _) => context.Panels[number - context.Range.First].ImagePrompt,
            (inputs, _) => context.Review(inputs),
            (confirmed, ownsReview) => ChatSession.Current.SaveTextComicStoryboardBatchAppend(context, confirmed, ownsReview),
            textOnly: true);

    private async Task ShowComicStoryboardBatchReviewAsync<TReview>(Conversation owner,
        ComicStoryboardBridge.PanelRange range, string composerText, Func<int, bool, string?> imageDescription,
        Func<(string Title, string Motion)[], bool, TReview?> prepare, Func<TReview, Func<bool>, bool> save, bool textOnly)
        where TReview : class
    {
        var session = ChatSession.Current;
        var visit = _boundAttachmentVisit;
        var gaming = GamingManager.Current;
        if (XamlRoot is not { } root) return;
        var fields = new StackPanel { Spacing = 8 };
        fields.Children.Add(new TextBlock
        {
            Text = T("Each panel keeps its exact image description. Enter motion for every scene. Only text will be added.",
                "Ogni vignetta conserva la descrizione esatta dell’immagine. Inserisci il movimento per ogni scena. Verrà aggiunto solo testo."),
            TextWrapping = TextWrapping.Wrap
        });
        CheckBox? continuity = null;
        if (!textOnly)
        {
            continuity = new CheckBox
            {
                IsChecked = false,
                Content = new TextBlock { Text = T("Include comic continuity notes in every scene",
                    "Includi le note di continuità del fumetto in ogni scena"), TextWrapping = TextWrapping.Wrap }
            };
            AutomationProperties.SetAutomationId(continuity, "Chat_ComicStoryboard_BatchContinuity");
            fields.Children.Add(continuity);
        }
        var inputs = Enumerable.Range(range.First, range.Last - range.First + 1).Select(number =>
        {
            var title = new TextBox { Header = T($"Scene title for panel {number}", $"Titolo scena per la vignetta {number}"),
                Text = T($"Panel {number}", $"Vignetta {number}"), MaxLength = 96 };
            var motion = new TextBox { Header = T($"Motion for panel {number}", $"Movimento per la vignetta {number}"),
                MaxLength = 1000, TextWrapping = TextWrapping.Wrap };
            fields.Children.Add(title);
            var preview = new TextBlock { TextWrapping = TextWrapping.Wrap };
            fields.Children.Add(preview);
            fields.Children.Add(motion);
            return (Number: number, Title: title, Motion: motion, Preview: preview);
        }).ToArray();
        var dialog = new ContentDialog
        {
            XamlRoot = root, Title = textOnly
                ? T("Review new text-only storyboard scenes", "Rivedi le nuove scene dello storyboard testuale")
                : T("Review new storyboard scenes", "Rivedi le nuove scene dello storyboard"),
            PrimaryButtonText = T("Add all selected scenes", "Aggiungi tutte le scene selezionate"),
            CloseButtonText = T("Cancel", "Annulla"), DefaultButton = ContentDialogButton.Close,
            IsPrimaryButtonEnabled = false, Content = new ScrollViewer { MaxHeight = 460, Content = fields }
        };
        AutomationProperties.SetAutomationId(dialog, "Chat_ComicStoryboard_BatchDialog");
        int retired = 0;
        bool OwnsReview() => Volatile.Read(ref retired) == 0 && IsLoaded && XamlRoot == root
            && !gaming.IsActive && OwnsComposerVisit(owner, visit) && !owner.IsIncognito
            && InputBox.Text == composerText && _pendingAttachments.Count == 0;
        void Retire()
        {
            if (Interlocked.Exchange(ref retired, 1) != 0) return;
            DispatcherQueue.TryEnqueue(() =>
            {
                try { dialog.Hide(); }
                catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException) { }
            });
        }
        void RetireOnUnload(object sender, RoutedEventArgs args) => Retire();
        void RetireOnGaming(object? sender, EventArgs args) { if (gaming.IsActive) Retire(); }

        TReview? shown = null, confirmed = null;
        void Refresh()
        {
            bool includeContinuity = continuity?.IsChecked == true;
            confirmed = null;
            foreach (var pair in inputs)
                pair.Preview.Text = imageDescription(pair.Number, includeContinuity)
                    ?? T("These notes or this description cannot be copied exactly. No scene will be added.",
                        "Queste note o questa descrizione non si possono copiare esattamente. Non verrà aggiunta alcuna scena.");
            shown = OwnsReview()
                ? prepare(inputs.Select(pair => (pair.Title.Text, pair.Motion.Text)).ToArray(), includeContinuity) : null;
            dialog.IsPrimaryButtonEnabled = shown is not null;
        }
        if (continuity is not null)
        {
            continuity.Checked += (_, _) => Refresh();
            continuity.Unchecked += (_, _) => Refresh();
        }
        foreach (var pair in inputs)
        {
            pair.Title.TextChanged += (_, _) => Refresh();
            pair.Motion.TextChanged += (_, _) => Refresh();
        }
        dialog.PrimaryButtonClick += (_, args) =>
        {
            confirmed = OwnsReview() ? shown : null;
            if (confirmed is null) args.Cancel = true;
        };

        Refresh();
        session.ConversationChanged += Retire;
        Unloaded += RetireOnUnload;
        gaming.StateChanged += RetireOnGaming;
        try
        {
            if (!OwnsReview() || await dialog.ShowAsync() != ContentDialogResult.Primary || !OwnsReview()
                || confirmed is null || !ReferenceEquals(confirmed, shown)) return;
            if (save(confirmed, OwnsReview) && OwnsReview())
            {
                ChatDraftCoordinator.Current.ClearDraft(owner.Id);
                InputBox.Text = string.Empty;
                SetRoutePreview(null);
            }
            else if (OwnsReview())
                ShowTransientStatus(T("The comic or storyboard changed, or the draft could not be saved. No scene was added.",
                    "Il fumetto o lo storyboard è cambiato, oppure non è stato possibile salvare la bozza. Non è stata aggiunta alcuna scena."));
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            if (OwnsReview()) ShowTransientStatus(T("Could not review those storyboard scenes.", "Impossibile rivedere queste scene dello storyboard."));
        }
        finally
        {
            session.ConversationChanged -= Retire;
            Unloaded -= RetireOnUnload;
            gaming.StateChanged -= RetireOnGaming;
        }
    }

}
