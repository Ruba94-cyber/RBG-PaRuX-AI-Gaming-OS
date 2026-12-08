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
        Conversation owner = ChatSession.Current.Conversation;
        var target = ChatSession.Current.ChooseStoryNarrationTarget(command.Number);
        if (target == null)
        {
            ShowTransientStatus(T("Choose an existing scene in the current saved storyboard. Incognito does not store narration.",
                "Scegli una scena esistente nello storyboard corrente. La modalità in incognito non conserva la narrazione."));
            return true;
        }
        ChatDraftCoordinator.Current.ClearDraft(owner.Id);
        InputBox.Text = string.Empty;
        SetRoutePreview(null);
        _ = PickStoryNarrationWavAsync(owner, target);
        return true;
    }

    private async Task PickStoryNarrationWavAsync(Conversation owner, ChatCharacterReferencePolicy.NarrationTarget target)
    {
        try
        {
            var picker = new FileOpenPicker
            {
                SuggestedStartLocation = PickerLocationId.DocumentsLibrary,
                ViewMode = PickerViewMode.List
            };
            picker.FileTypeFilter.Add(".wav");
            WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(App.MainWin));
            StorageFile? file = await picker.PickSingleFileAsync();
            if (file != null && ReferenceEquals(owner, ChatSession.Current.Conversation))
                await ChatSession.Current.AttachStoryNarrationFromPickerAsync(owner, target, file.Path);
        }
        catch (Exception)
        {
            ShowTransientStatus(T("Couldn't open the local WAV picker.", "Impossibile aprire il selettore dei WAV locali."));
        }
    }

    private FrameworkElement BuildStoryNarrationActions(ChatMessage marker)
    {
        Button play = BuildActionButton("", T("Play local narration", "Ascolta la narrazione locale"));
        AutomationProperties.SetAutomationId(play, "StoryNarrationPreview");
        play.Click += async (s, e) => await ToggleStoryNarrationAsync(play, marker);
        return play;
    }

    private async Task ToggleStoryNarrationAsync(Button button, ChatMessage marker)
    {
        if (ReferenceEquals(_readAloudButton, button)) { StopReadAloud(); return; }
        StopReadAloud();
        if (GamingManager.Current.IsActive)
        {
            ShowTransientStatus(T("Local narration preview is paused during Gaming Mode.", "L’ascolto della narrazione è in pausa durante Gaming."));
            return;
        }

        using var cts = new CancellationTokenSource();
        _readAloudCts = cts;
        _readAloudButton = button;
        _activeNarrationPlayback = marker;
        SetStoryNarrationButtonState(button, active: true);
        if (!_readAloudWired)
        {
            _readAloudWired = true;
            _wavPlayer.Ended += () => _dispatcher.TryEnqueue(StopReadAloud);
        }

        try
        {
            byte[]? exact = await ChatSession.Current.ReadStoryNarrationAsync(marker, cts.Token);
            if (exact == null)
            {
                ShowTransientStatus(T("This narration is no longer linked to the active scene revision in this chat.",
                    "Questa narrazione non è più associata alla revisione corrente della scena in questa chat."));
                StopReadAloudIf(cts);
                return;
            }
            await _wavPlayer.PlayVerifiedAsync(exact, cts.Token);
        }
        catch (OperationCanceledException) { StopReadAloudIf(cts); }
        catch (Exception)
        {
            ShowTransientStatus(T("Could not verify or play this local WAV.", "Non è stato possibile verificare o riprodurre questo WAV locale."));
            StopReadAloudIf(cts);
        }
        // After initialization Stop controls the in-memory player directly; the CTS was only needed for intake.
        if (ReferenceEquals(_readAloudCts, cts)) _readAloudCts = null;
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
