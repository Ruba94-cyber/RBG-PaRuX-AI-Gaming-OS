using System;
using System.Linq;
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
    private async Task ShowCurrentComicPanelTextAsync(Conversation owner, int? number, string exactCommand,
        int? second = null, bool compareStory = false)
    {
        var session = ChatSession.Current;
        var gaming = GamingManager.Current;
        var visit = _boundAttachmentVisit;
        if (!IsLoaded || XamlRoot is not { } root) return;
        int retired = 0;
        bool Current() => Volatile.Read(ref retired) == 0 && IsLoaded && XamlRoot == root && !gaming.IsActive
            && !owner.IsIncognito && OwnsComposerVisit(owner, visit) && _pendingAttachments.Count == 0
            && InputBox.Text == exactCommand;
        if (!Current()) return;
        bool showStory = number is null && !compareStory;
        var changes = compareStory ? session.CompareCurrentSavedComicStory(owner) : null;
        var story = showStory ? session.ReadCurrentSavedComicStory(owner) : null;
        var pair = number is { } first && second is { } other ? session.ReadCurrentSavedComicPanels(owner, first, other) : null;
        var firstPanel = second.HasValue ? pair?.First
            : number is { } panelNumber ? session.ReadCurrentSavedComicPanel(owner, panelNumber) : null;
        if (!Current()) return;
        if (compareStory ? changes is null : showStory ? story is null : firstPanel is null)
        {
            ShowTransientStatus(compareStory
                ? T("No exact preceding saved revision is available for this comic. Nothing changed.",
                    "Non è disponibile una revisione salvata precedente certa per questo fumetto. Nessuna modifica effettuata.")
                : showStory
                ? T("No exact saved comic story is available in this chat. Nothing changed.",
                    "In questa chat non è disponibile una storia salvata del fumetto. Nessuna modifica effettuata.")
                : second.HasValue
                ? T("Both panels must be available in the exact current saved comic. Nothing changed.",
                    "Entrambe le vignette devono essere disponibili nel fumetto salvato corrente. Nessuna modifica effettuata.")
                : T("That panel is unavailable in the exact current saved comic. Nothing changed.",
                    "La vignetta non è disponibile nel fumetto salvato corrente. Nessuna modifica effettuata."));
            return;
        }

        string PanelText(ComicStoryPanel panel) => T("Caption", "Didascalia") + "\n" + panel.Caption
            + "\n\n" + T("Image description", "Descrizione dell’immagine") + "\n" + panel.ImagePrompt;
        string StoryField(ComicStoryTextField field) => field switch
        {
            ComicStoryTextField.Title => T("Title", "Titolo"),
            ComicStoryTextField.Narrative => T("Story text", "Testo del racconto"),
            ComicStoryTextField.Continuity => T("Continuity", "Continuità"),
            _ => string.Empty
        };
        string content = changes is { Length: 0 }
            ? T("The title, story text and continuity are unchanged in this revision. Panels are not compared here.",
                "Titolo, testo del racconto e continuità non cambiano in questa revisione. Le vignette non sono confrontate qui.")
            : changes is not null
            ? string.Join("\n\n", changes.Select(change => StoryField(change.Field)
                + "\n" + T("Previous", "Prima") + "\n" + change.Previous
                + "\n" + T("Current", "Adesso") + "\n" + change.Current))
            : story is not null
            ? story.Title + "\n\n" + story.Narrative + "\n\n"
                + T("Continuity", "Continuità") + "\n" + story.Continuity + "\n\n"
                + string.Join("\n\n", story.Captions.Select((caption, index) =>
                    T($"Panel {index + 1}", $"Vignetta {index + 1}") + "\n" + caption))
            : pair is { } comparison
            ? T($"Panel {number}", $"Vignetta {number}") + "\n" + PanelText(comparison.First)
                + "\n\n" + T($"Panel {second}", $"Vignetta {second}") + "\n" + PanelText(comparison.Second)
            : PanelText(firstPanel!);
        var dialog = new ContentDialog
        {
            XamlRoot = root,
            Title = compareStory ? T("Compare saved story text", "Confronta il testo salvato del racconto")
                : showStory ? T("Saved comic story", "Storia salvata del fumetto")
                : second.HasValue
                ? T("Compare saved comic panels", "Confronta vignette salvate")
                : T($"Comic panel {number}: saved text", $"Vignetta {number}: testo salvato"),
            CloseButtonText = T("Close", "Chiudi"),
            DefaultButton = ContentDialogButton.Close,
            Content = CreateComicTextReviewScroll(new TextBlock
            {
                Text = content, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true
            }, compareStory ? T("Saved story text changes", "Modifiche del testo salvato")
                : showStory ? T("Saved story and captions", "Storia e didascalie salvate")
                : second.HasValue ? T("Saved panel comparison", "Confronto vignette salvate")
                : T("Current saved panel text", "Testo salvato attuale della vignetta"), compareStory ? "Chat_ComicSavedStoryComparison_Scroll"
                    : showStory ? "Chat_ComicStorySavedReading_Scroll" : "Chat_ComicPanelCurrentText_Scroll")
        };
        AutomationProperties.SetAutomationId(dialog, compareStory ? "Chat_ComicSavedStoryComparison"
            : showStory ? "Chat_ComicStorySavedReading" : "Chat_ComicPanelCurrentText");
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
        session.ConversationChanged += Retire;
        Unloaded += RetireOnUnload;
        gaming.StateChanged += RetireOnGaming;
        try
        {
            if (!Current()) return;
            await dialog.ShowAsync();
            if (!Current()) return;
            ChatDraftCoordinator.Current.ClearDraft(owner.Id);
            InputBox.Text = string.Empty;
            SetRoutePreview(null);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            if (Current())
                ShowTransientStatus(T("The saved comic text could not open.", "Non è stato possibile aprire il testo salvato del fumetto."));
        }
        finally
        {
            session.ConversationChanged -= Retire;
            Unloaded -= RetireOnUnload;
            gaming.StateChanged -= RetireOnGaming;
        }
    }
}
