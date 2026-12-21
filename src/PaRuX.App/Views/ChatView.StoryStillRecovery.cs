using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using PaRuX.Models;
using PaRuX.Services;
using Windows.Storage.Pickers;

namespace PaRuX.Views;

public sealed partial class ChatView
{
    private bool _missingStillReviewOpen;

    private async Task ReviewMissingStoryboardStillAsync(Conversation owner, int number, string originalText)
    {
        if (_missingStillReviewOpen) return;
        var origin = _boundAttachmentVisit;
        var session = ChatSession.Current;
        var gaming = GamingManager.Current;
        if (XamlRoot is not { } root || App.MainWin is not { } window || origin is null
            || !IsLoaded || Visibility != Visibility.Visible || !OwnsComposerVisit(owner, origin)
            || session.PrepareMissingStoryboardStill(owner, number) is not { } review)
        {
            ShowTransientStatus(T("Only a positively missing, directly rendered image in the current saved storyboard can be restored. Nothing changed.",
                "Si può ripristinare solo un’immagine direttamente generata e confermata mancante nello storyboard salvato corrente. Nulla è cambiato."));
            return;
        }

        using var lifetime = new CancellationTokenSource();
        bool Owns() => !lifetime.IsCancellationRequested && !gaming.IsActive && IsLoaded
            && Visibility == Visibility.Visible && ReferenceEquals(XamlRoot, root) && OwnsComposerVisit(owner, origin)
            && _pendingAttachments.Count == 0 && InputBox.Text == originalText && session.OwnsMissingStoryboardStill(owner, review);
        ContentDialog? consent = null;
        void Retire()
        {
            try { lifetime.Cancel(); }
            catch (Exception ex) when (ex is ObjectDisposedException or AggregateException) { }
            void Hide()
            {
                try { consent?.Hide(); }
                catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException) { }
            }
            if (DispatcherQueue.HasThreadAccess) Hide(); else DispatcherQueue.TryEnqueue(Hide);
        }
        void RetireUnloaded(object sender, RoutedEventArgs args) => Retire();
        void RetireGaming(object? sender, EventArgs args) { if (gaming.IsActive) Retire(); }
        _missingStillReviewOpen = true;
        session.ConversationChanged += Retire;
        Unloaded += RetireUnloaded;
        gaming.StateChanged += RetireGaming;
        long? visibilityToken = null;
        try
        {
            visibilityToken = RegisterPropertyChangedCallback(VisibilityProperty, (_, _) =>
            {
                if (Visibility != Visibility.Visible) Retire();
            });
            var picker = new FileOpenPicker
            {
                SuggestedStartLocation = PickerLocationId.PicturesLibrary,
                ViewMode = PickerViewMode.List
            };
            picker.FileTypeFilter.Add(".png");
            WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(window));
            if (!Owns()) return;
            var selected = await picker.PickSingleFileAsync();
            if (selected is null || !Owns()) return;
            string source = selected.Path;
            await using var held = StoryNarrationWav.OpenOrdinaryWindowsStageRead(source);
            var verified = await ChatCharacterReferencePolicy.VerifyMissingStoryboardStillAsync(held, review.Exact, Owns, lifetime.Token);
            if (!Owns()) return;
            if (verified is null)
            {
                ShowTransientStatus(T("This PNG does not match the saved render byte for byte. Nothing was restored.",
                    "Questo PNG non corrisponde byte per byte all’immagine salvata. Nulla è stato ripristinato."));
                return;
            }

            consent = new ContentDialog
            {
                XamlRoot = root,
                Title = T("Restore the exact saved image?", "Ripristinare l’immagine salvata esatta?"),
                Content = new TextBlock
                {
                    TextWrapping = TextWrapping.Wrap,
                    Text = T($"The selected PNG matches the saved render for scene {number}. Restore only that missing copy. The chosen file and chat history stay unchanged; no rendering starts.",
                        $"Il PNG selezionato corrisponde all’immagine salvata della scena {number}. Verrà ripristinata solo la copia mancante. Il file scelto e la cronologia non cambiano; nessuna generazione verrà avviata.")
                },
                PrimaryButtonText = T("Restore matching PNG", "Ripristina PNG corrispondente"),
                CloseButtonText = T("Cancel", "Annulla"),
                DefaultButton = ContentDialogButton.Close
            };
            consent.PrimaryButtonClick += (_, args) => { if (!Owns()) args.Cancel = true; };
            if (!Owns() || await consent.ShowAsync() != ContentDialogResult.Primary || !Owns()) return;
            bool stored = await session.RestoreMissingStoryboardStillAsync(owner, review, source, held, Owns, lifetime.Token);
            if (!Owns()) return;
            if (stored)
            {
                ChatDraftCoordinator.Current.ClearDraft(owner.Id);
                InputBox.Text = string.Empty;
                SetRoutePreview(null);
                ShowTransientStatus(T("The original scene image was restored from the matching PNG. No rendering started.",
                    "L’immagine originale della scena è stata ripristinata dal PNG corrispondente. Nessuna generazione è stata avviata."));
            }
            else ShowTransientStatus(T("The exact missing copy was not restored. The chosen PNG and history were left unchanged.",
                "La copia mancante non è stata ripristinata. Il PNG scelto e la cronologia non sono stati modificati."));
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or ArgumentException or InvalidOperationException or UnauthorizedAccessException
            or NotSupportedException or System.Security.SecurityException or System.Runtime.InteropServices.COMException)
        {
            if (Owns()) ShowTransientStatus(T("The selected local PNG could not be verified and restored safely.",
                "Non è stato possibile verificare e ripristinare in sicurezza il PNG locale selezionato."));
        }
        finally
        {
            if (visibilityToken is long callback) UnregisterPropertyChangedCallback(VisibilityProperty, callback);
            gaming.StateChanged -= RetireGaming;
            Unloaded -= RetireUnloaded;
            session.ConversationChanged -= Retire;
            _missingStillReviewOpen = false;
        }
    }
}
