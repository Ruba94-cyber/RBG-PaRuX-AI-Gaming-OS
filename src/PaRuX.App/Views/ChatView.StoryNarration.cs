using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using PaRuX.Models;
using PaRuX.Services;
using Windows.Storage;
using Windows.Storage.Pickers;

namespace PaRuX.Views;

public sealed partial class ChatView
{
    private ChatMessage? _activeNarrationPlayback;

    private bool TryStartStoryNarrationPicker(string text)
    {
        if (_pendingAttachments.Count != 0
            || ChatCharacterReferencePolicy.Parse(text, RouteKind.ChatNormal) is not { Action: ChatCharacterReferencePolicy.Story } story)
            return false;
        var command = ChatCharacterReferencePolicy.ParseStoryCommand(story.Prompt);
        if (command.Operation != "narration") return false;
        var session = ChatSession.Current;
        Conversation owner = session.Conversation;
        var visit = _boundAttachmentVisit;
        if (XamlRoot is not { } root
            || !IsLoaded || Visibility != Visibility.Visible || !OwnsComposerVisit(owner, visit)
            || session.ChooseStoryNarrationPickerSelection(command.Number) is not { } selection)
        {
            ShowTransientStatus(T("Choose an existing scene in the current saved storyboard outside Gaming Mode. Incognito does not store narration.",
                "Scegli una scena esistente nello storyboard corrente fuori dalla modalità Gaming. La modalità in incognito non conserva la narrazione."));
            return true;
        }
        long revision = session.ConversationRevision;
        ChatDraftCoordinator.Current.ClearDraft(owner.Id);
        InputBox.Text = string.Empty;
        SetRoutePreview(null);
        _ = PickStoryNarrationWavAsync(owner, selection, root, visit, revision);
        return true;
    }

    private async Task PickStoryNarrationWavAsync(Conversation owner, ChatCharacterReferencePolicy.NarrationPickerSelection selection,
        XamlRoot root, ComposerAttachmentVisit? visit, long revision)
    {
        using var lifetime = new CancellationTokenSource();
        var session = ChatSession.Current;
        var gaming = GamingManager.Current;
        bool OwnsView() => !lifetime.IsCancellationRequested && !gaming.IsActive && IsLoaded
            && Visibility == Visibility.Visible && ReferenceEquals(XamlRoot, root) && session.ConversationRevision == revision
            && !owner.IsIncognito && OwnsComposerVisit(owner, visit);
        bool PickerSelectionIsCurrent() => session.CanReviewStoryNarrationPicker
            && ChatCharacterReferencePolicy.MatchesNarrationPickerSelection(owner, selection);
        void Retire()
        {
            try { lifetime.Cancel(); }
            catch (Exception ex) when (ex is ObjectDisposedException or AggregateException) { }
        }
        void RetireOnUnload(object sender, RoutedEventArgs args) => Retire();
        void RetireDuringGaming(object? sender, EventArgs args) { if (gaming.IsActive) Retire(); }
        if (!OwnsView() || !PickerSelectionIsCurrent()) return;
        session.ConversationChanged += Retire;
        Unloaded += RetireOnUnload;
        gaming.StateChanged += RetireDuringGaming;
        long? visibilityToken = null;
        try
        {
            visibilityToken = RegisterPropertyChangedCallback(VisibilityProperty, (_, _) =>
            {
                if (Visibility != Visibility.Visible) Retire();
            });
            var picker = new FileOpenPicker
            {
                SuggestedStartLocation = PickerLocationId.DocumentsLibrary,
                ViewMode = PickerViewMode.List
            };
            picker.FileTypeFilter.Add(".wav");
            WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(App.MainWin));
            if (!OwnsView() || !PickerSelectionIsCurrent()) return;
            StorageFile? file = await picker.PickSingleFileAsync();
            if (file != null && OwnsView() && PickerSelectionIsCurrent())
                await session.AttachStoryNarrationFromPickerAsync(owner, selection, file.Path, revision, OwnsView, lifetime.Token);
        }
        catch (Exception)
        {
            if (OwnsView())
                ShowTransientStatus(T("Couldn't open the local WAV picker.", "Impossibile aprire il selettore dei WAV locali."));
        }
        finally
        {
            if (visibilityToken is long callback) UnregisterPropertyChangedCallback(VisibilityProperty, callback);
            gaming.StateChanged -= RetireDuringGaming;
            Unloaded -= RetireOnUnload;
            session.ConversationChanged -= Retire;
        }
    }

    private FrameworkElement BuildStoryNarrationActions(ChatMessage marker)
    {
        Button play = BuildActionButton("", T("Play local narration", "Ascolta la narrazione locale"));
        AutomationProperties.SetAutomationId(play, "StoryNarrationPreview");
        var session = ChatSession.Current;
        Conversation owner = session.Conversation;
        play.Click += async (s, e) => await ToggleStoryNarrationAsync(play, owner, marker);
        if (owner.IsIncognito || marker.CharacterStoryNarration is not { } receipt) return play;

        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        row.Children.Add(play);
        var check = BuildActionButton("", T("Verify local narration", "Verifica la narrazione locale"));
        AutomationProperties.SetAutomationId(check, "StoryNarrationVerify");
        row.Children.Add(check);
        var visit = _boundAttachmentVisit;
        long revision = session.ConversationRevision;
        check.Click += async (_, _) =>
        {
            if (XamlRoot is not { } root) return;
            bool Owns() => IsLoaded && Visibility == Visibility.Visible && ReferenceEquals(XamlRoot, root)
                && check.IsLoaded && ReferenceEquals(check.XamlRoot, root) && OwnsComposerVisit(owner, visit);
            await session.CheckDisplayedStoryNarrationAsync(owner, revision, marker, receipt, Owns);
        };
        if (StoryNarrationWav.SupportsValidationSample(receipt))
        {
            var sample = BuildActionButton("", T("Save speech validation sample", "Salva campione vocale di collaudo"));
            AutomationProperties.SetAutomationId(sample, "StoryNarrationSaveSpeechValidationSample");
            sample.Click += async (_, _) =>
                await SaveStorySpeechSampleAsync(sample, owner, marker, receipt, visit, revision);
            row.Children.Add(sample);
        }
        return row;
    }

    private async Task SaveStorySpeechSampleAsync(Button trigger, Conversation owner, ChatMessage marker,
        StoryNarrationReceipt receipt, ComposerAttachmentVisit? visit, long revision)
    {
        if (XamlRoot is not { } root || !trigger.IsEnabled) return;
        var session = ChatSession.Current;
        var gaming = GamingManager.Current;
        using var lifetime = new CancellationTokenSource();
        if (ChatCharacterReferencePolicy.CaptureDisplayedNarrationVerification(owner, marker, receipt) is not { } selection)
        {
            ShowStaleNarration();
            return;
        }
        bool Current() => !lifetime.IsCancellationRequested && !gaming.IsActive && IsLoaded
            && Visibility == Visibility.Visible && ReferenceEquals(XamlRoot, root) && trigger.IsLoaded
            && ReferenceEquals(trigger.XamlRoot, root) && session.ConversationRevision == revision
            && OwnsComposerVisit(owner, visit) && ChatCharacterReferencePolicy.MatchesNarrationVerification(owner, selection);
        if (!Current()) return;

        int last = StoryNarrationWav.LastValidationSampleStart(receipt);
        if (last < 0) return;
        var start = new TextBox { Header = T($"Start in milliseconds (0–{last})", $"Inizio in millisecondi (0–{last})"), Text = "0", MaxLength = 5 };
        AutomationProperties.SetAutomationId(start, "StoryNarrationSpeechSampleStart");
        var prompt = new ContentDialog
        {
            XamlRoot = root,
            Title = T("Save a one-second speech validation sample", "Salva un campione vocale di collaudo di un secondo"),
            Content = new StackPanel { Spacing = 8, Children = { start, new TextBlock
            {
                TextWrapping = TextWrapping.Wrap,
                Text = T("Choose a local folder that does not sync. PaRuX saves a separate WAV without changing the scene, starting a model, or uploading the sample.",
                    "Scegli una cartella locale non sincronizzata. PaRuX salva un WAV separato senza cambiare la scena, avviare un modello o caricare il campione.")
            } } },
            PrimaryButtonText = T("Choose local folder", "Scegli cartella locale"),
            CloseButtonText = T("Cancel", "Annulla"), DefaultButton = ContentDialogButton.Close
        };
        int offset = 0;
        bool ReadOffset() => int.TryParse(start.Text, System.Globalization.NumberStyles.None,
            System.Globalization.CultureInfo.InvariantCulture, out offset) && offset >= 0 && offset <= last;
        start.TextChanged += (_, _) => prompt.IsPrimaryButtonEnabled = Current() && ReadOffset();
        int? confirmed = null;
        prompt.PrimaryButtonClick += (_, args) =>
        {
            if (!Current() || !ReadOffset()) { args.Cancel = true; return; }
            confirmed = offset;
        };
        void Retire()
        {
            lifetime.Cancel();
            void Hide() { try { prompt.Hide(); } catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException) { } }
            if (DispatcherQueue.HasThreadAccess) Hide(); else DispatcherQueue.TryEnqueue(Hide);
        }
        void OnUnload(object sender, RoutedEventArgs args) => Retire();
        void OnGaming(object? sender, EventArgs args) { if (gaming.IsActive) Retire(); }
        trigger.IsEnabled = false;
        session.ConversationChanged += Retire;
        gaming.StateChanged += OnGaming;
        Unloaded += OnUnload;
        trigger.Unloaded += OnUnload;
        long? visibility = null;
        try
        {
            visibility = RegisterPropertyChangedCallback(VisibilityProperty, (_, _) => { if (Visibility != Visibility.Visible) Retire(); });
            if (!Current() || await prompt.ShowAsync() != ContentDialogResult.Primary
                || !Current() || confirmed is not int startMs) return;
            var picker = new FolderPicker { SuggestedStartLocation = PickerLocationId.DocumentsLibrary };
            picker.FileTypeFilter.Add("*");
            WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(App.MainWin));
            StorageFolder? folder = await picker.PickSingleFolderAsync();
            if (folder is null || !Current()) return;
            var audio = await session.ReadStorySpeechValidationSampleAsync(owner, selection, startMs, Current, lifetime.Token);
            if (!Current()) return;
            string name = await StoryNarrationWav.SaveValidationSampleCopyAsync(folder.Path, audio, Current, lifetime.Token);
            if (Current())
                ShowTransientStatus(T($"Saved {name} in the selected folder. No model was started.",
                    $"Salvato {name} nella cartella selezionata. Nessun modello è stato avviato."));
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException
            or ArgumentException or NotSupportedException or InvalidOperationException
            or System.Security.SecurityException or System.Runtime.InteropServices.COMException)
        {
            if (Current()) ShowTransientStatus(T("The local WAV sample could not be saved.",
                "Non è stato possibile salvare il campione WAV locale."));
        }
        finally
        {
            if (visibility is long callback) UnregisterPropertyChangedCallback(VisibilityProperty, callback);
            trigger.Unloaded -= OnUnload;
            Unloaded -= OnUnload;
            gaming.StateChanged -= OnGaming;
            session.ConversationChanged -= Retire;
            if (trigger.IsLoaded) trigger.IsEnabled = true;
        }
    }

    private async Task ToggleStoryNarrationAsync(Button button, Conversation owner, ChatMessage marker)
    {
        if (XamlRoot is not { } root || !OwnsStoryNarrationPlaybackView(button, root)) return;
        if (ReferenceEquals(_readAloudButton, button)) { StopReadAloud(); return; }
        if (GamingManager.Current.IsActive)
        {
            ShowTransientStatus(T("Local narration preview is paused during Gaming Mode.", "L’ascolto della narrazione è in pausa durante Gaming."));
            return;
        }

        var attempt = new ChatReadAloudAttempt(owner, marker);
        if (!attempt.Matches(ChatSession.Current.Conversation)) { attempt.Dispose(); return; }
        if (ChatCharacterReferencePolicy.TargetForNarrationMessage(owner, marker) is null)
        {
            attempt.Dispose();
            ShowStaleNarration();
            return;
        }
        StopReadAloud();
        Volatile.Write(ref _readAloudAttempt, attempt);
        _readAloudButton = button;
        _activeNarrationPlayback = marker;
        SetStoryNarrationButtonState(button, active: true);
        bool Owns() => OwnsStoryNarrationPlaybackView(button, root) && OwnsReadAloud(attempt, root);
        bool ExactScene() => Owns() && ChatCharacterReferencePolicy.TargetForNarrationMessage(owner, marker) is not null;

        try
        {
            if (!ExactScene())
            {
                if (Owns()) ShowStaleNarration();
                StopReadAloudIf(attempt);
                return;
            }
            var outcome = await attempt.RunWaveAsync(ExactScene,
                ct => ChatSession.Current.ReadStoryNarrationAsync(marker, ct),
                (wave, ct) => _wavPlayer.PlayVerifiedAsync(wave, ct, ReadAloudCompletionFor(attempt),
                    failedForAttempt: ChatReadAloudCompletion.ForAttempt(attempt,
                        () => Volatile.Read(ref _readAloudAttempt), work => _dispatcher.TryEnqueue(() => work()), () =>
                        {
                            if (ExactScene())
                                ShowTransientStatus(T("The local narration was verified, but could not be played.",
                                    "La narrazione locale è stata verificata, ma non è stato possibile riprodurla."));
                            StopReadAloudIf(attempt);
                        })));
            if (outcome == ChatReadAloudOutcome.PlaybackStarted) return;
            if (Owns() && outcome == ChatReadAloudOutcome.NoWave) ShowStaleNarration();
            StopReadAloudIf(attempt);
        }
        catch (OperationCanceledException) { StopReadAloudIf(attempt); }
        catch (Exception)
        {
            if (Owns())
                ShowTransientStatus(T("Could not verify or play this local WAV.", "Non è stato possibile verificare o riprodurre questo WAV locale."));
            StopReadAloudIf(attempt);
        }

        void ShowStaleNarration() => ShowTransientStatus(T(
            "This narration is no longer linked to the active scene revision in this chat.",
            "Questa narrazione non è più associata alla revisione corrente della scena in questa chat."));
    }

    private bool OwnsStoryNarrationPlaybackView(Button button, XamlRoot root) =>
        IsLoaded && Visibility == Visibility.Visible && ReferenceEquals(XamlRoot, root)
        && button.IsLoaded && ReferenceEquals(button.XamlRoot, root);

    private void StopHiddenStoryNarration()
    {
        // This page is cached: collapsing it does not raise Unloaded.
        // Stop synchronously so even a fast hide/show cannot revive the old read.
        if (_activeNarrationPlayback is not null) StopReadAloud();
    }

    private static void SetStoryNarrationButtonState(Button button, bool active)
    {
        SetReadAloudButtonState(button, active);
        string label = active ? T("Stop narration", "Interrompi la narrazione") : T("Play local narration", "Ascolta la narrazione locale");
        ToolTipService.SetToolTip(button, label);
        AutomationProperties.SetName(button, label);
    }

    private void StopStaleStoryNarration()
    {
        if (_activeNarrationPlayback is { } marker
            && ChatCharacterReferencePolicy.TargetForNarrationMessage(ChatSession.Current.Conversation, marker) == null)
            StopReadAloud();
    }
}
