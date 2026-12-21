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
    private bool _fullNarrationCopyOpen;

    private async Task SaveFullStoryNarrationAsync(Button trigger, Conversation owner, ChatMessage marker,
        StoryNarrationReceipt receipt, ComposerAttachmentVisit? origin, long visit)
    {
        if (_fullNarrationCopyOpen || XamlRoot is not { } root || App.MainWin is not { } window
            || !trigger.IsEnabled || !trigger.IsLoaded || !ReferenceEquals(trigger.XamlRoot, root)
            || !IsLoaded || Visibility != Visibility.Visible || !OwnsComposerVisit(owner, origin)) return;

        var session = ChatSession.Current;
        if (session.PrepareFullNarrationCopy(owner, visit, marker, receipt) is not { } review)
        {
            ShowTransientStatus(T("The saved narration is no longer current.", "La narrazione salvata non è più quella corrente."));
            return;
        }
        var gaming = GamingManager.Current;
        using var lifetime = new CancellationTokenSource();
        bool Current() => !lifetime.IsCancellationRequested && !gaming.IsActive && IsLoaded
            && Visibility == Visibility.Visible && ReferenceEquals(XamlRoot, root) && trigger.IsLoaded
            && ReferenceEquals(trigger.XamlRoot, root) && OwnsComposerVisit(owner, origin)
            && session.OwnsFullNarrationCopy(owner, review);
        if (!Current()) return;

        var consent = new ContentDialog
        {
            XamlRoot = root,
            Title = T("Save the complete scene narration?", "Salvare la narrazione completa della scena?"),
            Content = new TextBlock
            {
                TextWrapping = TextWrapping.Wrap,
                Text = T($"Save the complete WAV already recorded for scene {review.Exact.Number}. The original and the storyboard stay unchanged. Choose a separate local folder that you do not sync.",
                    $"Salva il WAV completo già registrato per la scena {review.Exact.Number}. L’originale e lo storyboard non cambiano. Scegli una cartella locale separata che non sincronizzi.")
            },
            PrimaryButtonText = T("Choose local folder", "Scegli cartella locale"),
            CloseButtonText = T("Cancel", "Annulla"), DefaultButton = ContentDialogButton.Close
        };
        consent.PrimaryButtonClick += (_, args) => { if (!Current()) args.Cancel = true; };
        void Retire()
        {
            try { lifetime.Cancel(); }
            catch (Exception ex) when (ex is ObjectDisposedException or AggregateException) { }
            void Hide()
            {
                try { consent.Hide(); }
                catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException) { }
            }
            if (DispatcherQueue.HasThreadAccess) Hide(); else DispatcherQueue.TryEnqueue(Hide);
        }
        void RetireUnloaded(object sender, RoutedEventArgs args) => Retire();
        void RetireGaming(object? sender, EventArgs args) { if (gaming.IsActive) Retire(); }

        trigger.IsEnabled = false;
        _fullNarrationCopyOpen = true;
        session.ConversationChanged += Retire;
        gaming.StateChanged += RetireGaming;
        Unloaded += RetireUnloaded;
        trigger.Unloaded += RetireUnloaded;
        long? visibilityToken = null;
        try
        {
            visibilityToken = RegisterPropertyChangedCallback(VisibilityProperty, (_, _) =>
            {
                if (Visibility != Visibility.Visible) Retire();
            });
            if (!Current() || await consent.ShowAsync() != ContentDialogResult.Primary || !Current()) return;
            var picker = new FolderPicker { SuggestedStartLocation = PickerLocationId.DocumentsLibrary };
            picker.FileTypeFilter.Add("*");
            WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(window));
            if (!Current() || await picker.PickSingleFolderAsync() is not { } folder || !Current()) return;
            string? name = await session.SaveFullNarrationCopyAsync(owner, review, folder.Path, Current, lifetime.Token);
            if (!Current()) return;
            ShowTransientStatus(name is null
                ? T("The complete local WAV could not be verified and saved. The original was not changed.",
                    "Non è stato possibile verificare e salvare il WAV locale completo. L’originale non è cambiato.")
                : T($"Saved the separate complete narration: {name}", $"Copia completa della narrazione salvata: {name}"));
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or ArgumentException or InvalidOperationException
            or UnauthorizedAccessException or NotSupportedException or System.Security.SecurityException
            or System.Runtime.InteropServices.COMException)
        {
            if (Current()) ShowTransientStatus(T("The complete local WAV could not be saved safely.",
                "Non è stato possibile salvare in sicurezza il WAV locale completo."));
        }
        finally
        {
            if (visibilityToken is long callback) UnregisterPropertyChangedCallback(VisibilityProperty, callback);
            trigger.Unloaded -= RetireUnloaded;
            Unloaded -= RetireUnloaded;
            gaming.StateChanged -= RetireGaming;
            session.ConversationChanged -= Retire;
            _fullNarrationCopyOpen = false;
            if (trigger.IsLoaded) trigger.IsEnabled = true;
        }
    }
}
