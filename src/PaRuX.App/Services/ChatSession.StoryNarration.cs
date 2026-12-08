using System;
using System.IO;
using System.Collections.Generic;
using System.Linq;
using PaRuX.Contracts;
using System.Threading;
using System.Threading.Tasks;
using PaRuX.Models;

namespace PaRuX.Services;

public sealed partial class ChatSession
{
    private static string StoryNarrationRoot => Path.Combine(AppPaths.AttachmentsDir, "story-narration");

    internal ChatCharacterReferencePolicy.NarrationTarget? ChooseStoryNarrationTarget(int number)
    {
        if (IsBusy || _characterIntake) return null;
        return ChatCharacterReferencePolicy.MakeNarrationTarget(Conversation, number);
    }

    // Only the native file chooser calls this. The composer supplies a scene number, never a path.
    internal async Task AttachStoryNarrationFromPickerAsync(Conversation owner,
        ChatCharacterReferencePolicy.NarrationTarget target, string selectedFilePath)
    {
        if (!ReferenceEquals(owner, Conversation) || IsBusy || _characterIntake
            || !ChatCharacterReferencePolicy.MatchesNarrationTarget(owner, target)) return;
        using var cts = new CancellationTokenSource();
        _cts = cts;
        IsBusy = true;
        Status = T("Checking narration WAV locally…", "Verifica locale del WAV di narrazione…");
        RaiseState();
        string? pendingPath = null;
        try
        {
            var audio = await StoryNarrationWav.ReadPickedAsync(selectedFilePath,
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), cts.Token);
            if (!ReferenceEquals(owner, Conversation) || !ChatCharacterReferencePolicy.MatchesNarrationTarget(owner, target)) return;
            StorageQuotaService.EnsureCapacity(audio.Bytes.LongLength);
            string directory = StoryNarrationWav.ScopedDirectory(StoryNarrationRoot, target);
            var saved = await StoryNarrationWav.SaveAsync(directory, audio, cts.Token);
            pendingPath = saved.FullPath;
            cts.Token.ThrowIfCancellationRequested();
            if (!ReferenceEquals(owner, Conversation) || !ChatCharacterReferencePolicy.MatchesNarrationTarget(owner, target)) return;
            string duration = audio.DurationSeconds.ToString("0.00", System.Globalization.CultureInfo.CurrentUICulture);
            if (!PersistStoryNarrationMarker(owner, target, saved.Receipt,
                T($"Local narration attached ({duration} s). Play it here or use /character story assemble-narrated to include it in the export.",
                    $"Narrazione locale associata ({duration} s). Puoi ascoltarla qui o includerla nel filmato con /character story assemble-narrated.")))
            {
                RecordStoryNotice(T("The narration could not be linked to this scene. The new copy was not kept.",
                    "Non è stato possibile associare la narrazione a questa scena. La nuova copia non è stata conservata."), error: true);
                return;
            }
            pendingPath = null;
        }
        catch (OperationCanceledException)
        {
            if (ReferenceEquals(owner, Conversation))
                RecordStoryNotice(T("Narration attachment stopped.", "Associazione della narrazione interrotta."));
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException or NotSupportedException
            or UnauthorizedAccessException or System.Security.SecurityException)
        {
            if (ReferenceEquals(owner, Conversation))
                RecordStoryNotice(T("Choose a local WAV in your profile: 16-bit PCM, 1 or 2 channels, 16/24/44.1/48 kHz, at most 20 seconds.",
                    "Scegli un WAV locale nel tuo profilo: PCM a 16 bit, 1 o 2 canali, 16/24/44,1/48 kHz, al massimo 20 secondi."), error: true);
        }
        finally
        {
            if (pendingPath != null) { try { File.Delete(pendingPath); } catch { } }
            if (ReferenceEquals(_cts, cts)) _cts = null;
            IsBusy = false;
            Status = null;
            RaiseState();
        }
    }

    internal async Task<byte[]?> ReadStoryNarrationAsync(ChatMessage marker, CancellationToken ct)
    {
        Conversation owner = Conversation;
        if (GamingManager.Current.IsActive || ChatCharacterReferencePolicy.TargetForNarrationMessage(owner, marker) is not { } target
            || marker.CharacterStoryNarration is not { } expected) return null;
        string directory = StoryNarrationWav.ScopedDirectory(StoryNarrationRoot, target);
        byte[] bytes = await StoryNarrationWav.ReadVerifiedAsync(directory, expected, ct);
        return !GamingManager.Current.IsActive && ReferenceEquals(owner, Conversation)
            && ReferenceEquals(expected, marker.CharacterStoryNarration)
            && ChatCharacterReferencePolicy.TargetForNarrationMessage(owner, marker) != null ? bytes : null;
    }

    private async Task<StoryNarratedExportRequest> ReadNarratedStoryExportAsync(Conversation owner,
        StoryClipCheckRequest selection, CancellationToken ct)
    {
        if (owner.IsIncognito || !ReferenceEquals(owner, Conversation))
            throw new StoryMediaException("invalid_story_narration");
        var parts = new List<StoryNarrationClipInput>();
        long total = 0;
        for (int i = 0; i < selection.Clips.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            if (GamingManager.Current.IsActive) throw new StoryMediaException("gaming_active");
            var target = ChatCharacterReferencePolicy.MakeNarrationTarget(owner, i + 1);
            if (target == null || target.ScopeId != selection.ScopeId || target.RevisionId != selection.Clips[i].RevisionId)
                throw new StoryMediaException("invalid_story_narration");
            if (ChatCharacterReferencePolicy.ActiveNarration(owner, target) is not { } marker) continue;
            if (marker.CharacterStoryNarration is not { SizeBytes: > 0 } receipt
                || receipt.SizeBytes > StoryNarratedExportRequest.MaximumNarrationBytes - total)
                throw new StoryMediaException("invalid_story_narration");
            try
            {
                byte[]? bytes = await ReadStoryNarrationAsync(marker, ct);
                if (bytes == null || bytes.LongLength != receipt.SizeBytes) throw new StoryMediaException("invalid_story_narration");
                total += bytes.Length;
                parts.Add(new(target.RevisionId, receipt.Sha256, bytes));
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                throw new StoryMediaException("invalid_story_narration");
            }
        }
        var board = ChatCharacterReferencePolicy.ReadStoryboard(owner);
        if (parts.Count == 0 || !ReferenceEquals(owner, Conversation) || board == null || board.ScopeId != selection.ScopeId
            || !board.Scenes.Select(scene => scene.RevisionId).SequenceEqual(selection.Clips.Select(clip => clip.RevisionId)))
            throw new StoryMediaException("invalid_story_narration");
        return new(selection, parts);
    }

    private void ClearStoryNarration(int number)
    {
        Conversation owner = Conversation;
        var target = ChatCharacterReferencePolicy.MakeNarrationTarget(owner, number);
        if (target == null || ChatCharacterReferencePolicy.ActiveNarration(owner, target) == null)
        {
            RecordStoryNotice(T("No narration is attached to that current scene.", "Nessuna narrazione è associata alla scena corrente."), error: true);
            return;
        }
        if (!PersistStoryNarrationMarker(owner, target, null,
            T("Narration detached from this scene. The original WAV was not changed.",
                "Narrazione scollegata dalla scena. Il WAV originale non è stato modificato.")))
            RecordStoryNotice(T("The narration could not be detached.", "Non è stato possibile scollegare la narrazione."), error: true);
    }

    private bool PersistStoryNarrationMarker(Conversation owner, ChatCharacterReferencePolicy.NarrationTarget target,
        StoryNarrationReceipt? receipt, string text)
    {
        var marker = new ChatMessage
        {
            Role = "assistant",
            Content = text,
            CharacterReferenceAction = receipt == null ? ChatCharacterReferencePolicy.StoryNarrationClear : ChatCharacterReferencePolicy.StoryNarration,
            CharacterReferenceOwnerId = owner.Id,
            CharacterStorySceneId = target.RevisionId,
            CharacterStoryScopeId = target.ScopeId,
            CharacterStoryNarration = receipt
        };
        lock (_persistGate)
        {
            if (!ReferenceEquals(owner, Conversation) || !ChatCharacterReferencePolicy.MatchesNarrationTarget(owner, target)) return false;
            owner.Messages.Add(marker);
            bool saved = false;
            try { saved = HistoryStore.Save(owner); }
            finally
            {
                if (!saved) owner.Messages.Remove(marker);
            }
            if (!saved) return false;
        }
        // The linked WAV has been committed; an unrelated UI listener failure cannot undo the local receipt.
        try { MessageAdded?.Invoke(marker); ConversationPersisted?.Invoke(); }
        catch (Exception) { }
        return true;
    }
}
