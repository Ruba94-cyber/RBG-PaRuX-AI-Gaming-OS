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
    private bool _textCharacterHandoffReviewOpen;

    private async Task ReviewTextCharacterHandoffAsync(Conversation owner, string command)
    {
        if (_textCharacterHandoffReviewOpen) return;
        var session = ChatSession.Current;
        var composer = _boundAttachmentVisit;
        var gaming = GamingManager.Current;
        if (XamlRoot is not { } root || !IsLoaded || !OwnsComposerVisit(owner, composer)
            || InputBox.Text != command || _pendingAttachments.Count != 0
            || session.PrepareTextCharacterHandoff(owner) is not { } prepared)
        {
            ShowTransientStatus(T("Use the original saved text storyboard chat with an existing pinned reference and no character storyboard or pending render.",
                "Usa la chat originale dello storyboard testuale salvato con un riferimento già fissato, senza storyboard del personaggio o generazioni in sospeso."));
            return;
        }

        var body = new StackPanel { Spacing = 8 };
        body.Children.Add(new TextBlock
        {
            Text = T("A separate character storyboard will be created from this exact order. The original draft stays saved and unchanged. General storyboard commands will target the character storyboard in this chat. To read the draft, say Show the saved text storyboard. Nothing will render.",
                "Verrà creato uno storyboard separato del personaggio in questo ordine. La bozza originale resta salvata e invariata. I comandi generici useranno lo storyboard del personaggio in questa chat. Per leggere la bozza, scrivi Mostra lo storyboard testuale salvato. Nessuna generazione verrà avviata."),
            TextWrapping = TextWrapping.Wrap
        });
        body.Children.Add(new TextBlock { Text = prepared.Review.Draft.Title, TextWrapping = TextWrapping.Wrap });
        for (int i = 0; i < prepared.Review.Draft.Scenes.Count; i++)
        {
            var scene = prepared.Review.Draft.Scenes[i];
            body.Children.Add(new TextBlock
            {
                Text = $"{i + 1}. {scene.Title}\n{T("Image description: ", "Descrizione immagine: ")}{scene.Still}\n{T("Movement: ", "Movimento: ")}{scene.Motion}",
                TextWrapping = TextWrapping.Wrap
            });
        }
        var dialog = new ContentDialog
        {
            XamlRoot = root,
            Title = T("Review the character storyboard", "Rivedi lo storyboard del personaggio"),
            PrimaryButtonText = T("Create character storyboard", "Crea storyboard del personaggio"),
            CloseButtonText = T("Cancel", "Annulla"),
            DefaultButton = ContentDialogButton.Close,
            Content = CreateComicTextReviewScroll(body, T("Saved draft and scene order", "Bozza salvata e ordine delle scene"),
                "Chat_TextCharacterHandoff_Review")
        };
        AutomationProperties.SetAutomationId(dialog, "Chat_TextCharacterHandoff_Dialog");
        int retired = 0;
        bool Current() => Volatile.Read(ref retired) == 0 && IsLoaded && XamlRoot == root
            && !gaming.IsActive && OwnsComposerVisit(owner, composer)
            && InputBox.Text == command && _pendingAttachments.Count == 0;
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
        void RetireOnDraftEdit(object sender, TextChangedEventArgs args) => Retire();

        _textCharacterHandoffReviewOpen = true;
        session.ConversationChanged += Retire;
        Unloaded += RetireOnUnload;
        gaming.StateChanged += RetireOnGaming;
        InputBox.TextChanged += RetireOnDraftEdit;
        try
        {
            if (!Current() || await dialog.ShowAsync() != ContentDialogResult.Primary || !Current()) return;
            if (!session.SaveTextCharacterHandoff(prepared, Current))
            {
                if (Current())
                    ShowTransientStatus(T("The saved draft, pin or storyboard state could not be confirmed. Nothing changed.",
                        "Non è stato possibile confermare lo stato della bozza, del riferimento o dello storyboard. Nessuna modifica effettuata."));
                return;
            }
            if (Current())
            {
                ChatDraftCoordinator.Current.ClearDraft(owner.Id);
                InputBox.Text = string.Empty;
                SetRoutePreview(null);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            if (Current()) ShowTransientStatus(T("The storyboard review could not be completed.",
                "Non è stato possibile completare la revisione dello storyboard."));
        }
        finally
        {
            InputBox.TextChanged -= RetireOnDraftEdit;
            gaming.StateChanged -= RetireOnGaming;
            Unloaded -= RetireOnUnload;
            session.ConversationChanged -= Retire;
            _textCharacterHandoffReviewOpen = false;
        }
    }
}
