using System;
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
    private async Task ShowComicStoryboardCopyAsync(ChatMessage message)
    {
        var session = ChatSession.Current;
        var owner = session.Conversation;
        var visit = _boundAttachmentVisit;
        var gaming = GamingManager.Current;
        if (XamlRoot is not { } root || !IsLoaded || !OwnsComposerVisit(owner, visit)
            || session.PrepareComicStoryboardCopy(message) is not { } selection)
        {
            ShowTransientStatus(T("Open a current comic and a storyboard with a scene on the same pinned character. Finish or discard any pending render review first.",
                "Apri un fumetto corrente e uno storyboard con una scena sullo stesso personaggio fissato. Prima completa o scarta eventuali rendering in sospeso."));
            return;
        }

        var panel = new ComboBox { Header = T("Comic panel", "Vignetta"), HorizontalAlignment = HorizontalAlignment.Stretch };
        var scene = new ComboBox { Header = T("Storyboard scene", "Scena dello storyboard"), HorizontalAlignment = HorizontalAlignment.Stretch };
        foreach (var item in selection.Draft.Panels) panel.Items.Add(T("Panel ", "Vignetta ") + item.Number);
        for (int i = 0; i < selection.Board.Scenes.Count; i++)
            scene.Items.Add((i + 1) + ". " + selection.Board.Scenes[i].Title);
        AutomationProperties.SetAutomationId(panel, "Chat_ComicStoryboard_Panel");
        AutomationProperties.SetAutomationId(scene, "Chat_ComicStoryboard_Scene");
        var preview = new TextBlock { TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = false };
        AutomationProperties.SetLiveSetting(preview, AutomationLiveSetting.Polite);
        AutomationProperties.SetAutomationId(preview, "Chat_ComicStoryboard_Preview");
        var dialog = new ContentDialog
        {
            XamlRoot = root,
            Title = T("Use a comic description in your storyboard", "Usa la descrizione di una vignetta nello storyboard"),
            PrimaryButtonText = T("Replace scene still prompt", "Sostituisci la descrizione della scena"),
            CloseButtonText = T("Cancel", "Annulla"),
            DefaultButton = ContentDialogButton.Close,
            IsPrimaryButtonEnabled = false,
            Content = new StackPanel
            {
                Spacing = 8,
                Children = { panel, scene, new ScrollViewer { MaxHeight = 340, Content = preview } }
            }
        };
        AutomationProperties.SetAutomationId(dialog, "Chat_ComicStoryboard_Dialog");
        int retired = 0;
        bool OwnsReview() => Volatile.Read(ref retired) == 0 && IsLoaded && XamlRoot == root
            && !gaming.IsActive && OwnsComposerVisit(owner, visit);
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
        void Refresh()
        {
            shown = OwnsReview() ? ComicStoryboardBridge.Select(selection.Draft, selection.Board,
                panel.SelectedIndex + 1, scene.SelectedIndex + 1) : null;
            preview.Text = shown is { } reviewed
                ? T("Storyboard: ", "Storyboard: ") + reviewed.BoardTitle + "\n\n"
                    + T("Current still prompt", "Descrizione attuale") + "\n" + reviewed.Scene.Still + "\n\n"
                    + T("Comic description to use", "Descrizione della vignetta da usare") + "\n" + reviewed.Panel.ImagePrompt + "\n\n"
                    + T("This edit does not replace the previous scene’s files. The new scene revision needs its own media. Nothing is rendered.",
                        "Questa modifica non sostituisce i file della scena precedente. La nuova revisione della scena richiede i propri media. Non viene eseguito alcun rendering.")
                : T("Choose one panel and one scene. Identical descriptions or descriptions that do not fit a storyboard prompt cannot be copied.",
                    "Scegli una vignetta e una scena. Le descrizioni identiche o non compatibili con un prompt dello storyboard non possono essere copiate.");
            dialog.IsPrimaryButtonEnabled = shown is not null;
        }
        panel.SelectionChanged += (_, _) => Refresh();
        scene.SelectionChanged += (_, _) => Refresh();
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
            if (!OwnsReview()) return;
            ContentDialogResult result = await dialog.ShowAsync();
            if (result != ContentDialogResult.Primary || !OwnsReview() || confirmed is null || !ReferenceEquals(shown, confirmed)) return;
            if (!session.SaveComicStoryboardCopy(selection, confirmed, OwnsReview) && OwnsReview())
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
}
