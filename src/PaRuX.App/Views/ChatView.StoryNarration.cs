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
    private ChatCharacterReferencePolicy.NarrationPickerSelection? _activeNarrationRange;
    private sealed record StoryNarrationCard(Button Button, ChatReadAloudAttempt Attempt, RoutedEventHandler Unloaded);
    private StoryNarrationCard? _activeStoryNarrationCard;
    private long _readAloudReviewGeneration;
    private bool _narrationRangeReviewOpen;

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
        var range = BuildActionButton("", T("Preview narration range", "Ascolta un intervallo della narrazione"));
        AutomationProperties.SetAutomationId(range, "StoryNarrationRangePreview");
        range.Click += async (_, _) => await PreviewStoryNarrationRangeAsync(range, owner, marker, receipt, visit, revision);
        row.Children.Add(range);
        if (owner.ParentConversationId is null && owner.ParentMessageId is null
            && ChatCharacterReferencePolicy.CaptureDisplayedNarrationVerification(owner, marker, receipt) is not null)
        {
            var copy = BuildActionButton("", T("Save full narration WAV copy", "Salva una copia WAV della narrazione completa"));
            AutomationProperties.SetAutomationId(copy, "StoryNarrationSaveFullCopy");
            copy.Click += async (_, _) => await SaveFullStoryNarrationAsync(copy, owner, marker, receipt, visit, revision);
            row.Children.Add(copy);
        }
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

    private async Task PreviewStoryNarrationRangeAsync(Button trigger, Conversation owner, ChatMessage marker,
        StoryNarrationReceipt receipt, ComposerAttachmentVisit? origin, long revision)
    {
        if (ReferenceEquals(_readAloudButton, trigger)) { StopReadAloud(); return; }
        if (_narrationRangeReviewOpen || XamlRoot is not { } root) return;
        var session = ChatSession.Current;
        long generation = _readAloudReviewGeneration;
        using var visit = CaptureVideoReviewVisit(owner);
        if (visit is null || !visit.IsCurrent || session.ConversationRevision != revision
            || !OwnsStoryNarrationPlaybackView(trigger, root) || !OwnsComposerVisit(owner, origin)
            || ChatCharacterReferencePolicy.CaptureDisplayedNarrationVerification(owner, marker, receipt) is not { } exact)
            return;
        if (_readAloudAttempt is not null)
        {
            ShowTransientStatus(T("Stop the current audio before previewing this range.",
                "Interrompi l’audio corrente prima di ascoltare questo intervallo."));
            return;
        }
        using var lifetime = new CancellationTokenSource();
        bool Current() => visit.IsCurrent && !lifetime.IsCancellationRequested && _readAloudAttempt is null
            && generation == _readAloudReviewGeneration && session.ConversationRevision == revision
            && OwnsStoryNarrationPlaybackView(trigger, root) && OwnsComposerVisit(owner, origin)
            && ChatCharacterReferencePolicy.MatchesNarrationVerification(owner, exact);
        if (!Current()) return;

        int last = (int)((long)receipt.Frames * 1000 / receipt.SampleRate);
        var start = new TextBox { Header = T("Start (ms)", "Inizio (ms)"), Text = "0", MaxLength = 5 };
        var end = new TextBox { Header = T($"End (ms, max {last})", $"Fine (ms, max {last})"),
            Text = Math.Min(1000, last).ToString(System.Globalization.CultureInfo.InvariantCulture), MaxLength = 5 };
        AutomationProperties.SetAutomationId(start, "StoryNarrationRangeStart");
        AutomationProperties.SetAutomationId(end, "StoryNarrationRangeEnd");
        var prompt = new ContentDialog
        {
            XamlRoot = root, Title = T("Preview narration range", "Ascolta un intervallo della narrazione"),
            Content = new StackPanel { Spacing = 8, Children = { start, end, new TextBlock
            {
                TextWrapping = TextWrapping.Wrap,
                Text = T("Only the selected interval of this saved WAV will play. The narration is not changed.",
                    "Viene riprodotto solo l’intervallo selezionato di questo WAV salvato. La narrazione non cambia.")
            } } },
            PrimaryButtonText = T("Play range", "Riproduci intervallo"),
            CloseButtonText = T("Cancel", "Annulla"), DefaultButton = ContentDialogButton.Close
        };
        bool ReadRange(out StoryNarrationWav.PreviewRange range) =>
            StoryNarrationWav.PreviewRange.TryParse(start.Text, end.Text, receipt, out range);
        void UpdateBounds() => prompt.IsPrimaryButtonEnabled = Current() && ReadRange(out _);
        start.TextChanged += (_, _) => UpdateBounds();
        end.TextChanged += (_, _) => UpdateBounds();
        StoryNarrationWav.PreviewRange? confirmed = null;
        prompt.PrimaryButtonClick += (_, args) =>
        {
            if (!Current() || !ReadRange(out var range)) { args.Cancel = true; return; }
            confirmed = range;
        };
        visit.ReleaseOnRetire(() =>
        {
            try { lifetime.Cancel(); }
            catch (Exception ex) when (ex is ObjectDisposedException or AggregateException) { }
            void Hide() { try { prompt.Hide(); } catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException) { } }
            if (DispatcherQueue.HasThreadAccess) Hide(); else DispatcherQueue.TryEnqueue(Hide);
        });
        void OriginUnloaded(object sender, RoutedEventArgs args) => visit.Retire();
        void StoryChanged(ChatMessage change)
        {
            if (change.CharacterReferenceAction is null && !ReferenceEquals(change, marker)) return;
            void Check() { if (!Current()) visit.Retire(); }
            if (DispatcherQueue.HasThreadAccess) Check(); else DispatcherQueue.TryEnqueue(Check);
        }
        _narrationRangeReviewOpen = true;
        trigger.Unloaded += OriginUnloaded;
        session.MessageAdded += StoryChanged;
        session.MessageUpdated += StoryChanged;
        try
        {
            UpdateBounds();
            if (!Current() || await prompt.ShowAsync() != ContentDialogResult.Primary
                || !Current() || confirmed is not { } selected) return;
            byte[] wave = await session.ReadStoryNarrationRangeAsync(owner, exact, selected, Current, lifetime.Token);
            if (!Current()) return;
            await ToggleStoryNarrationAsync(trigger, owner, marker, exact, wave);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException
            or InvalidOperationException or System.Security.SecurityException or System.Runtime.InteropServices.COMException)
        {
            if (Current()) ShowTransientStatus(T("The selected narration range could not be verified.",
                "Non è stato possibile verificare l’intervallo di narrazione selezionato."));
        }
        finally
        {
            session.MessageUpdated -= StoryChanged;
            session.MessageAdded -= StoryChanged;
            trigger.Unloaded -= OriginUnloaded;
            _narrationRangeReviewOpen = false;
        }
    }

    private async Task ToggleStoryNarrationAsync(Button button, Conversation owner, ChatMessage marker,
        ChatCharacterReferencePolicy.NarrationPickerSelection? rangeSelection = null, byte[]? rangeWave = null)
    {
        if (XamlRoot is not { } root || !OwnsStoryNarrationPlaybackView(button, root)) return;
        if (ReferenceEquals(_readAloudButton, button)) { StopReadAloud(); return; }
        if (GamingManager.Current.IsActive)
        {
            ShowTransientStatus(T("Local narration preview is paused during Gaming Mode.", "L’ascolto della narrazione è in pausa durante Gaming."));
            return;
        }

        if (rangeSelection is not null && (_readAloudAttempt is not null || rangeWave is not { Length: > 0 }
            || !ChatCharacterReferencePolicy.MatchesNarrationVerification(owner, rangeSelection))) return;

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
        _activeNarrationRange = rangeSelection;
        WatchStoryNarrationCard(button, attempt);
        SetStoryNarrationButtonState(button, active: true, range: rangeSelection is not null);
        bool Owns() => OwnsStoryNarrationPlaybackView(button, root) && OwnsReadAloud(attempt, root);
        bool ExactScene() => Owns() && ChatCharacterReferencePolicy.TargetForNarrationMessage(owner, marker) is not null
            && (rangeSelection is null || ChatCharacterReferencePolicy.MatchesNarrationVerification(owner, rangeSelection));

        try
        {
            if (!ExactScene())
            {
                if (Owns()) ShowStaleNarration();
                StopReadAloudIf(attempt);
                return;
            }
            var outcome = await attempt.RunWaveAsync(ExactScene,
                ct => rangeSelection is null ? ChatSession.Current.ReadStoryNarrationAsync(marker, ct)
                    : Task.FromResult<byte[]?>(rangeWave),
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
    }

    private void ShowStaleNarration() => ShowTransientStatus(T(
        "This narration is no longer linked to the active scene revision in this chat.",
        "Questa narrazione non è più associata alla revisione corrente della scena in questa chat."));

    private void WatchStoryNarrationCard(Button button, ChatReadAloudAttempt attempt)
    {
        void Detached(object sender, RoutedEventArgs args)
        {
            if (ReferenceEquals(sender, button) && ReferenceEquals(_readAloudButton, button))
                StopReadAloudIf(attempt);
        }

        _activeStoryNarrationCard = new(button, attempt, Detached);
        button.Unloaded += Detached;
    }

    private void StopStoryNarrationBeforeMessageVisualReset()
    {
        // Both rebuild paths discard the Stop control without necessarily
        // retiring the saved conversation or its scene. Stop this card's
        // exact attempt before clearing the visual tree, not on a later
        // native Unloaded notification.
        if (_activeStoryNarrationCard is { } card && ReferenceEquals(_readAloudButton, card.Button))
            StopReadAloudIf(card.Attempt);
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

    private static void SetStoryNarrationButtonState(Button button, bool active, bool range = false)
    {
        SetReadAloudButtonState(button, active);
        string label = active ? T("Stop narration", "Interrompi la narrazione") : range
            ? T("Preview narration range", "Ascolta un intervallo della narrazione")
            : T("Play local narration", "Ascolta la narrazione locale");
        ToolTipService.SetToolTip(button, label);
        AutomationProperties.SetName(button, label);
    }

    private void StopStaleStoryNarration()
    {
        if (_activeNarrationPlayback is { } marker
            && (ChatCharacterReferencePolicy.TargetForNarrationMessage(ChatSession.Current.Conversation, marker) == null
                || (_activeNarrationRange is { } exact
                    && !ChatCharacterReferencePolicy.MatchesNarrationVerification(ChatSession.Current.Conversation, exact))))
            StopReadAloud();
    }
}
