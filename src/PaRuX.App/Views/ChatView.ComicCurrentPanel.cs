using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using PaRuX.Models;
using PaRuX.Services;

namespace PaRuX.Views;

public sealed partial class ChatView
{
    private async Task ShowCurrentComicPanelTextAsync(Conversation owner, int number, string exactCommand)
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
        var panel = session.ReadCurrentSavedComicPanel(owner, number);
        if (!Current()) return;
        if (panel is null)
        {
            ShowTransientStatus(T("That panel is unavailable in the exact current saved comic. Nothing changed.",
                "La vignetta non è disponibile nel fumetto salvato corrente. Nessuna modifica effettuata."));
            return;
        }

        string content = T("Caption", "Didascalia") + "\n" + panel.Caption
            + "\n\n" + T("Image description", "Descrizione dell’immagine") + "\n" + panel.ImagePrompt;
        var dialog = new ContentDialog
        {
            XamlRoot = root,
            Title = T($"Comic panel {number}: saved text", $"Vignetta {number}: testo salvato"),
            CloseButtonText = T("Close", "Chiudi"),
            DefaultButton = ContentDialogButton.Close,
            Content = CreateComicTextReviewScroll(new TextBlock
            {
                Text = content, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true
            }, T("Current saved panel text", "Testo salvato attuale della vignetta"), "Chat_ComicPanelCurrentText_Scroll")
        };
        AutomationProperties.SetAutomationId(dialog, "Chat_ComicPanelCurrentText");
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
                ShowTransientStatus(T("The comic panel could not open.", "Non è stato possibile aprire la vignetta del fumetto."));
        }
        finally
        {
            session.ConversationChanged -= Retire;
            Unloaded -= RetireOnUnload;
            gaming.StateChanged -= RetireOnGaming;
        }
    }
}
