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

    internal bool CanReviewStoryNarrationPicker => !IsBusy && !_characterIntake && !GamingManager.Current.IsActive;

    internal ChatCharacterReferencePolicy.NarrationPickerSelection? ChooseStoryNarrationPickerSelection(int number) =>
        CanReviewStoryNarrationPicker ? ChatCharacterReferencePolicy.CaptureNarrationPickerSelection(Conversation, number) : null;

    // Only the native file chooser calls this. The composer supplies a scene number, never a path.
    internal Task AttachStoryNarrationFromPickerAsync(Conversation owner,
        ChatCharacterReferencePolicy.NarrationPickerSelection selection, string selectedFilePath,
        long revision, Func<bool> ownsView, CancellationToken pickerToken)
    {
        bool OwnsIntake() => ownsView() && ConversationRevision == revision
            && ReferenceEquals(owner, Conversation) && !GamingManager.Current.IsActive
            && ChatCharacterReferencePolicy.MatchesNarrationPickerSelection(owner, selection);
        return SaveStoryNarrationAsync(owner, selection.Target, generated: false, token =>
            StoryNarrationWav.ReadPickedAsync(selectedFilePath,
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), token),
            ownsIntake: OwnsIntake, pickerToken: pickerToken);
    }

    internal async Task<bool> CommitReviewedChatWavNarrationAsync(Conversation owner,
        HistoryStore.NamedStoryboardCheckpoint checkpoint, ChatWavNarrationHandoff.Source source, ChatWavNarrationHandoff.Target target,
        ChatWavNarrationHandoff.Wave proof, FileStream heldSource, long visit, Func<bool> ownsView, CancellationToken ct)
    {
        bool Owns() => !ct.IsCancellationRequested && ownsView() && ConversationRevision == visit
            && ReferenceEquals(owner, Conversation) && CanReviewStoryNarrationPicker
            && ChatWavNarrationHandoff.MatchesSource(owner, source)
            && ChatWavNarrationHandoff.CaptureTarget(owner, target.Number) == target
            && HistoryStore.MatchesNamedStoryboardEditableHistory(owner, checkpoint);
        if (!Owns()) return false;
        DocumentFileIntake.VerifyWindowsHandle(heldSource.SafeFileHandle, source.Path);
        heldSource.Position = 0;
        var current = await ChatWavNarrationHandoff.VerifyAsync(source, heldSource, Owns, ct);
        if (current is not { } verified || verified.Review != proof || !Owns()) return false;
        StorageQuotaService.EnsureCapacity(proof.Size);
        var directory = StoryNarrationWav.ScopedDirectory(StoryNarrationRoot, target.Scene);
        ChatMessage? published = null;
        bool saved = await StoryNarrationWav.CommitReviewedWaveCopyAsync(directory, verified.Audio, proof, Owns, receipt =>
        {
            lock (_persistGate)
            {
                if (!Owns()) return false;
                DocumentFileIntake.VerifyWindowsHandle(heldSource.SafeFileHandle, source.Path);
                var marker = new ChatMessage
                {
                    Role = "assistant", MessageId = Guid.NewGuid().ToString("N"),
                    Content = T($"An exact local copy of the saved WAV is now narration for storyboard scene {target.Number}. The original is unchanged.",
                        $"Una copia locale esatta del WAV salvato fa ora da narrazione alla scena {target.Number} dello storyboard. L’originale non cambia."),
                    CharacterReferenceAction = ChatCharacterReferencePolicy.StoryNarration,
                    CharacterReferenceOwnerId = owner.Id, CharacterStoryScopeId = target.Scene.ScopeId,
                    CharacterStorySceneId = target.Scene.RevisionId, CharacterStoryNarration = receipt
                };
                if (HistoryStore.SaveReviewedChatWavNarration(owner, checkpoint, source, target, proof, marker, Owns) is not { } committed)
                    return false;
                owner.Messages.Add(marker);
                owner.UpdatedUtc = committed.UpdatedUtc;
                owner.Branches = committed.Branches;
                published = marker;
                return true;
            }
        }, ct);
        if (saved && published is not null)
        {
            try { MessageAdded?.Invoke(published); ConversationPersisted?.Invoke(); }
            catch (Exception) { } // An unrelated listener cannot undo the linked copy.
        }
        return saved;
    }

    private async Task GenerateStoryNarrationAsync(int scene, string text, string? voice, bool replace)
    {
        long visit = ConversationRevision;
        Conversation owner = Conversation;
        if (ChooseStoryNarrationPickerSelection(scene) is not { } selection
            || ChatCharacterReferencePolicy.HasActiveStoryJobs(owner))
        {
            RecordStoryNotice(T("Choose an existing scene in this saved storyboard, outside Gaming Mode and after other scene work stops.",
                "Scegli una scena esistente nello storyboard salvato, fuori dalla modalità Gaming e dopo la fine degli altri lavori sulle scene."), error: true, persist: false);
            return;
        }
        var target = selection.Target;
        bool OwnsGeneration() => ChatCharacterReferencePolicy.OwnsGeneratedNarrationVisit(
            owner, visit, Conversation, ConversationRevision, selection);
        if (!OwnsGeneration()) return;
        var prior = ChatCharacterReferencePolicy.CaptureNarrationReplacement(owner, target);
        if (!replace && prior != null)
        {
            RecordStoryNotice(T("This scene already has narration. Use Replace narration for storyboard scene N: <text> to keep the current track until a new one is saved.",
                "Questa scena ha già una narrazione. Usa Sostituisci la narrazione della scena N dello storyboard: <testo> per conservare la traccia corrente fino al salvataggio della nuova."), error: true, persist: false);
            return;
        }
        if (replace && prior == null)
        {
            RecordStoryNotice(T("There is no current narration to replace. Use Narrate storyboard scene N: <text> to create one.",
                "Non c’è una narrazione da sostituire. Usa Narra la scena N dello storyboard: <testo> per crearne una."), error: true, persist: false);
            return;
        }
        if (!ChatCharacterReferencePolicy.MayWriteGeneratedNarration(owner, target, GamingManager.Current.IsActive, prior))
        {
            RecordStoryNotice(T("The current narration state could not be verified. No new track was generated.",
                "Non è stato possibile verificare lo stato della narrazione corrente. Nessuna nuova traccia è stata generata."), error: true, persist: false);
            return;
        }
        var checkpoint = HistoryStore.CaptureNamedStoryboardCheckpoint(owner.Id, readOnly: true);
        if (checkpoint is null || !OwnsGeneration()
            || !HistoryStore.MatchesNamedStoryboardEditableHistory(owner, checkpoint))
        {
            if (OwnsGeneration())
                RecordStoryNotice(T("The saved storyboard changed. No new track was generated.",
                    "Lo storyboard salvato è cambiato. Non è stata generata una nuova traccia."), error: true, persist: false);
            return;
        }
        await SaveStoryNarrationAsync(owner, target, generated: true, async token =>
        {
            byte[] wave = await SpeechClient.Current.SynthesizeBytesAsync(text, voice, token);
            token.ThrowIfCancellationRequested();
            return StoryNarrationWav.Parse(wave);
        }, voice, prior, ownsIntake: OwnsGeneration, generatedCheckpoint: checkpoint);
    }

    internal Task CheckDisplayedStoryNarrationAsync(Conversation owner, long visit, ChatMessage marker,
        StoryNarrationReceipt receipt, Func<bool> ownsView)
    {
        if (!ReferenceEquals(owner, Conversation) || visit != ConversationRevision || !ownsView()
            || !CanReviewStoryNarrationPicker
            || ChatCharacterReferencePolicy.CaptureDisplayedNarrationVerification(owner, marker, receipt) is not { } exact)
            return Task.CompletedTask;
        return CheckStoryNarrationAsync(exact.Number, exact, ownsView);
    }

    private async Task CheckStoryNarrationAsync(int scene,
        ChatCharacterReferencePolicy.NarrationPickerSelection? exact = null, Func<bool>? ownsView = null)
    {
        Conversation owner = Conversation;
        long visit = ConversationRevision;
        var gaming = GamingManager.Current;
        if (owner.IsIncognito || IsBusy || _characterIntake || ownsView?.Invoke() == false) return;
        var selection = exact ?? ChatCharacterReferencePolicy.CaptureNarrationVerification(owner, scene);
        if (gaming.IsActive || selection?.Receipt is not { } receipt
            || !ChatCharacterReferencePolicy.MatchesNarrationVerification(owner, selection))
        {
            RecordStoryNotice(T("Choose a current scene with saved narration, outside Gaming Mode. No audio was opened.",
                "Scegli una scena corrente con una narrazione salvata, fuori dalla modalità Gaming. Nessun audio è stato aperto."),
                error: true, persist: false);
            return;
        }

        using var cts = new CancellationTokenSource();
        _cts = cts;
        IsBusy = true;
        Status = T("Verifying the saved narration locally…", "Verifica locale della narrazione salvata…");
        bool OwnsCheck() => ReferenceEquals(owner, Conversation) && ConversationRevision == visit && !owner.IsIncognito
            && ReferenceEquals(_cts, cts) && !cts.IsCancellationRequested && !gaming.IsActive
            && ownsView?.Invoke() != false
            && ChatCharacterReferencePolicy.MatchesNarrationVerification(owner, selection);
        void Retire()
        {
            try { cts.Cancel(); }
            catch (ObjectDisposedException) { }
            catch (AggregateException) { }
        }
        void RetireForGaming(object? sender, EventArgs e) { if (gaming.IsActive) Retire(); }
        ConversationChanged += Retire;
        gaming.StateChanged += RetireForGaming;

        try
        {
            RaiseState();
            if (!OwnsCheck()) return;
            string folder = StoryNarrationWav.ScopedDirectory(StoryNarrationRoot, selection.Target);
            byte[] verified = await StoryNarrationWav.ReadVerifiedAsync(folder, receipt, cts.Token);
            if (!OwnsCheck()) return;
            var signal = await Task.Run(() => StoryNarrationWav.InspectSignal(verified, cts.Token), cts.Token);
            if (!OwnsCheck()) return;
            var culture = System.Globalization.CultureInfo.CurrentCulture;
            string seconds = ((double)receipt.Frames / receipt.SampleRate).ToString("0.00", culture);
            string level = signal.PeakDbfs is double dbfs
                ? dbfs.ToString("0.0", culture) + " dBFS"
                : T("digital silence", "silenzio digitale");
            string extrema = signal.FullScaleSampleCount.ToString("N0", culture);
            string SecondsAt(int frames) => signal.Seconds(frames).ToString("0.######", culture);
            string timing = signal.NonZeroSpan is { } bounds
                && signal.LeadingZeroFrames is int leading && signal.TrailingZeroFrames is int trailing
                ? T($"Non-zero PCM spans {SecondsAt(bounds.FirstFrame)}–{SecondsAt(bounds.EndFrameExclusive)} s (end exclusive). Exact zero frames before and after the span: {leading:N0} ({SecondsAt(leading)} s) and {trailing:N0} ({SecondsAt(trailing)} s).",
                    $"I campioni PCM non nulli sono tra {SecondsAt(bounds.FirstFrame)} e {SecondsAt(bounds.EndFrameExclusive)} s (fine esclusa). Fotogrammi audio esattamente nulli prima e dopo l’intervallo: {leading:N0} ({SecondsAt(leading)} s) e {trailing:N0} ({SecondsAt(trailing)} s).")
                : T("Every PCM frame is digitally zero; there is no non-zero span.",
                    "Tutti i fotogrammi audio PCM sono digitalmente nulli: non c’è un intervallo non nullo.");
            RecordStoryNotice(T($"Scene {scene}: the saved WAV matches its SHA-256 and PCM format ({seconds} s). Sample peak: {level}; full-scale samples: {extrema}. {timing} No audible silence, loudness, clipping or fit to video was evaluated.",
                $"Scena {scene}: il WAV salvato corrisponde allo SHA-256 e al formato PCM ({seconds} s). Picco dei campioni: {level}; campioni a fondo scala: {extrema}. {timing} Non sono stati valutati silenzio percepito, loudness, clipping o corrispondenza col video."),
                persist: false);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException or NotSupportedException
            or UnauthorizedAccessException or System.Security.SecurityException or FormatException)
        {
            if (OwnsCheck())
                RecordStoryNotice(T("The saved narration is missing, unreadable or does not match its recorded WAV. Nothing was changed.",
                    "La narrazione salvata manca, non è leggibile o non corrisponde al WAV registrato. Non è stato modificato nulla."),
                    error: true, persist: false);
        }
        finally
        {
            ConversationChanged -= Retire;
            gaming.StateChanged -= RetireForGaming;
            if (ReferenceEquals(_cts, cts))
            {
                _cts = null;
                IsBusy = false;
                Status = string.Empty;
                RaiseState();
            }
        }
    }

    private async Task CopyStoryNarrationAsync(int from, int to)
    {
        Conversation owner = Conversation;
        if (IsBusy || _characterIntake) return;
        var copy = ChatCharacterReferencePolicy.CaptureNarrationCopy(owner, from, to);
        if (copy is null || GamingManager.Current.IsActive)
        {
            RecordStoryNotice(T("Choose a scene with verified narration and a different scene without narration in this saved storyboard, outside Gaming Mode.",
                "Scegli una scena con narrazione verificata e un’altra senza narrazione nello storyboard salvato, fuori dalla modalità Gaming."), error: true);
            return;
        }
        await SaveStoryNarrationAsync(owner, copy.Destination, generated: false, token =>
            StoryNarrationWav.ReadVerifiedCopyAsync(StoryNarrationRoot, owner, copy, token), copy: copy);
    }

    private async Task TrimStoryNarrationAsync(int scene, int milliseconds, int? startMilliseconds, bool silence = false)
    {
        Conversation owner = Conversation;
        if (ChooseStoryNarrationTarget(scene) is not { } target || GamingManager.Current.IsActive
            || ChatCharacterReferencePolicy.HasActiveStoryJobs(owner)
            || ChatCharacterReferencePolicy.CaptureNarrationReplacement(owner, target) is not { } prior)
        {
            RecordStoryNotice(T("Choose a saved scene with current local narration, outside Gaming Mode and after other scene work stops.",
                "Scegli una scena salvata con narrazione locale, fuori dalla modalità Gaming e dopo la fine degli altri lavori sulle scene."), error: true, persist: false);
            return;
        }
        await SaveStoryNarrationAsync(owner, target, generated: false, token =>
            StoryNarrationWav.ReadVerifiedTrimAsync(StoryNarrationRoot, owner, target, prior, milliseconds, token, startMilliseconds, silence),
            replacement: prior, trim: !silence, silence: silence);
    }

    private async Task ReduceStoryNarrationAsync(int scene, int percent)
    {
        Conversation owner = Conversation;
        if (IsBusy || _characterIntake) return;
        if (GamingManager.Current.IsActive || ChatCharacterReferencePolicy.CaptureNarrationGain(owner, scene, percent) is not { } gain)
        {
            RecordStoryNotice(T("Choose a saved scene with current local narration, outside Gaming Mode and after other scene work stops.",
                "Scegli una scena salvata con narrazione locale, fuori dalla modalità Gaming e dopo la fine degli altri lavori sulle scene."), error: true, persist: false);
            return;
        }
        await SaveStoryNarrationAsync(owner, gain.Target, generated: false, token =>
            StoryNarrationWav.ReadVerifiedGainAsync(StoryNarrationRoot, owner, gain, token),
            replacement: gain.Replacement, gain: gain);
    }

    private async Task DelayStoryNarrationAsync(int scene, int milliseconds)
    {
        Conversation owner = Conversation;
        if (IsBusy || _characterIntake) return;
        if (GamingManager.Current.IsActive || ChatCharacterReferencePolicy.CaptureNarrationDelay(owner, scene, milliseconds) is not { } delay)
        {
            RecordStoryNotice(T("Choose a saved scene with current local narration, outside Gaming Mode and after other scene work stops.",
                "Scegli una scena salvata con narrazione locale, fuori dalla modalità Gaming e dopo la fine degli altri lavori sulle scene."), error: true, persist: false);
            return;
        }
        long visit = ConversationRevision;
        bool OwnsDelay() => visit == ConversationRevision && ReferenceEquals(owner, Conversation)
            && ChatCharacterReferencePolicy.MatchesNarrationDelay(owner, delay, GamingManager.Current.IsActive);
        await SaveStoryNarrationAsync(owner, delay.Target, generated: false, token =>
            StoryNarrationWav.ReadVerifiedDelayAsync(StoryNarrationRoot, owner, delay, token),
            replacement: delay.Replacement, ownsIntake: OwnsDelay, delayMilliseconds: milliseconds);
    }

    private async Task SaveStoryNarrationAsync(Conversation owner,
        ChatCharacterReferencePolicy.NarrationTarget target, bool generated,
        Func<CancellationToken, Task<StoryNarrationWav.Audio>> intake, string? voice = null,
        ChatCharacterReferencePolicy.NarrationReplacement? replacement = null, ChatCharacterReferencePolicy.NarrationCopy? copy = null,
        bool trim = false, bool silence = false, ChatCharacterReferencePolicy.NarrationGain? gain = null,
        Func<bool>? ownsIntake = null, CancellationToken pickerToken = default, int? delayMilliseconds = null,
        HistoryStore.NamedStoryboardCheckpoint? generatedCheckpoint = null)
    {
        if (generated && (generatedCheckpoint is null || ownsIntake is null)) return;
        var gaming = GamingManager.Current;
        bool rangeEdit = trim || silence || delayMilliseconds.HasValue;
        if (rangeEdit && replacement is null) return;
        bool editExistingPcm = rangeEdit || gain is not null;
        bool fenceReplacement = generated || editExistingPcm;
        bool watchGaming = fenceReplacement || copy is not null;
        bool watchConversation = generated || editExistingPcm || copy is not null;
        long visit = ConversationRevision;
        bool StillOwnsIntake() => ownsIntake is null || (!pickerToken.IsCancellationRequested && ownsIntake());
        bool CanReport() => ReferenceEquals(owner, Conversation) && StillOwnsIntake()
            && (copy is null && !editExistingPcm || visit == ConversationRevision);
        bool StillOwnsScene() => ReferenceEquals(owner, Conversation) && StillOwnsIntake()
            && ChatCharacterReferencePolicy.MatchesNarrationTarget(owner, target)
            && (copy is null || (copy.Destination == target && visit == ConversationRevision && !gaming.IsActive
                && ChatCharacterReferencePolicy.MatchesNarrationCopy(owner, copy)))
            && (gain is null || (gain.Target == target && ChatCharacterReferencePolicy.MatchesNarrationGain(owner, gain, gaming.IsActive)))
            && (!fenceReplacement || ChatCharacterReferencePolicy.MayWriteGeneratedNarration(owner, target, gaming.IsActive, replacement));
        if (IsBusy || _characterIntake || !StillOwnsScene()) return;
        ChatCharacterReferencePolicy.NarrationEditIdentity? pcmEdit = null;
        HistoryStore.NamedStoryboardCheckpoint? pcmCheckpoint = null;
        if (editExistingPcm)
        {
            pcmEdit = ChatCharacterReferencePolicy.CaptureNarrationEditIdentity(owner, target);
            if (pcmEdit is null || replacement is null || pcmEdit.Receipt != replacement.Receipt
                || HistoryStore.CaptureNamedStoryboardCheckpoint(owner.Id, readOnly: true) is not { } exactSaved
                || !HistoryStore.MatchesNamedStoryboardEditableHistory(owner, exactSaved)
                || ChatCharacterReferencePolicy.CaptureNarrationEditIdentity(exactSaved.Conversation, target) != pcmEdit
                || !StillOwnsScene())
            {
                if (CanReport()) RecordStoryNotice(T("The current saved narration could not be confirmed. No edit was saved.",
                    "Non è stato possibile confermare la narrazione salvata. Nessuna modifica è stata salvata."),
                    error: true, persist: false);
                return;
            }
            pcmCheckpoint = exactSaved;
        }
        using var cts = ownsIntake is null ? new CancellationTokenSource() : CancellationTokenSource.CreateLinkedTokenSource(pickerToken);
        _cts = cts;
        IsBusy = true;
        Status = generated ? T("Generating narration with the offline voice…", "Generazione della narrazione con la voce offline…")
            : T("Checking narration WAV locally…", "Verifica locale del WAV di narrazione…");
        string? pendingPath = null;
        void StopForGaming(object? sender, EventArgs e)
        {
            if (gaming.IsActive) cts.Cancel();
        }
        void StopForRetiredEdit()
        {
            try { cts.Cancel(); }
            catch (ObjectDisposedException) { }
            catch (AggregateException) { } // A retired owner must not block other chat-change handlers.
        }
        if (watchGaming) gaming.StateChanged += StopForGaming;
        if (watchConversation) ConversationChanged += StopForRetiredEdit;
        try
        {
            RaiseState();
            if (!ReferenceEquals(_cts, cts) || !StillOwnsScene()) return;
            var audio = await intake(cts.Token);
            cts.Token.ThrowIfCancellationRequested();
            if (!ReferenceEquals(_cts, cts) || !StillOwnsScene()) return;
            StorageQuotaService.EnsureCapacity(audio.Bytes.LongLength);
            if (editExistingPcm || ownsIntake is not null)
            {
                cts.Token.ThrowIfCancellationRequested();
                if (!ReferenceEquals(_cts, cts) || !StillOwnsScene()) return;
            }
            string directory = StoryNarrationWav.ScopedDirectory(StoryNarrationRoot, target);
            string duration = audio.DurationSeconds.ToString("0.00", System.Globalization.CultureInfo.CurrentUICulture);
            string notice = gain is not null
                ? T($"Narration reduced to {gain.Percent}% of its previous level. Duration remains {duration} s. The previous WAV and scene clip are unchanged.",
                    $"Narrazione ridotta al {gain.Percent}% del livello precedente. La durata resta {duration} s. Il WAV precedente e la clip non cambiano.")
                : delayMilliseconds is { } offset
                ? T($"Narration delayed by {offset} ms ({duration} s total). The original WAV and scene clip are unchanged. The new duration must fit the scene for export.",
                    $"Narrazione ritardata di {offset} ms ({duration} s totali). Il WAV originale e la clip non cambiano. Per l’esportazione la nuova durata deve rientrare nella scena.")
                : silence
                ? T($"Narration interval silenced. Duration remains {duration} s. The previous WAV and scene clip are unchanged.",
                    $"Intervallo di narrazione silenziato. La durata resta {duration} s. Il WAV precedente e la clip non cambiano.")
                : trim
                ? T($"Narration trimmed to {duration} s. The previous WAV and the scene clip are unchanged.",
                    $"Narrazione tagliata a {duration} s. Il WAV precedente e la clip della scena non cambiano.")
                : copy is not null
                ? T($"Narration copied to this scene ({duration} s). The original narration is unchanged.",
                    $"Narrazione copiata in questa scena ({duration} s). La narrazione originale non è cambiata.")
                : replacement is not null
                ? T($"Offline narration replaced ({duration} s). The previous WAV was not changed.",
                    $"Narrazione offline sostituita ({duration} s). Il WAV precedente non è stato modificato.")
                : generated
                ? T($"Offline narration generated ({duration} s). Play it here or say Export the storyboard with narration.",
                    $"Narrazione generata offline ({duration} s). Ascoltala qui o scrivi Esporta lo storyboard con narrazione.")
                : T($"Local narration attached ({duration} s). Play it here or use /character story assemble-narrated to include it in the export.",
                    $"Narrazione locale associata ({duration} s). Puoi ascoltarla qui o includerla nel filmato con /character story assemble-narrated.");
            if (voice != null) notice += T($" Voice preset: {voice}.", $" Preset voce: {voice}.");
            if (editExistingPcm)
            {
                if (pcmEdit is not { } edit || pcmCheckpoint is not { } checkpoint) return;
                if (!await CommitExactStoryboardPcmEditAsync(owner, visit, edit, checkpoint, directory, audio, notice,
                        () => ReferenceEquals(_cts, cts) && !cts.IsCancellationRequested && StillOwnsScene(), cts.Token)
                    && CanReport())
                    RecordStoryNotice(T("The narration edit was not saved. The original WAV was left unchanged.",
                        "La modifica non è stata salvata. Il WAV originale non è stato modificato."), error: true, persist: false);
                return;
            }
            var saved = await StoryNarrationWav.SaveAsync(directory, audio, cts.Token);
            pendingPath = saved.FullPath;
            if (replacement is not null || copy is not null)
                await StoryNarrationWav.ReadVerifiedAsync(directory, saved.Receipt, cts.Token);
            if (copy is not null)
            {
                if (!ReferenceEquals(_cts, cts) || !StillOwnsScene()) return;
                await StoryNarrationWav.VerifyCopySourceAsync(StoryNarrationRoot, owner, copy, cts.Token);
            }
            cts.Token.ThrowIfCancellationRequested();
            if (!ReferenceEquals(_cts, cts) || !StillOwnsScene()) return;
            if (!PersistStoryNarrationMarker(owner, target, saved.Receipt, notice, fenceReplacement, replacement, cts, copy, gain: gain,
                ownsIntake: generated || copy is not null ? StillOwnsScene : ownsIntake is null ? null : StillOwnsIntake,
                generatedCheckpoint: generatedCheckpoint))
            {
                if (CanReport())
                    RecordStoryNotice(T("The narration could not be linked to this scene. The new copy was not kept.",
                        "Non è stato possibile associare la narrazione a questa scena. La nuova copia non è stata conservata."), error: true,
                        persist: !generated && !editExistingPcm);
                return;
            }
            pendingPath = null;
        }
        catch (OperationCanceledException)
        {
            if (CanReport())
                RecordStoryNotice(copy is not null ? T("Narration copy stopped.", "Copia della narrazione interrotta.")
                    : gain is not null ? T("Narration volume change stopped.", "Modifica del volume della narrazione interrotta.")
                    : delayMilliseconds.HasValue ? T("Narration delay stopped.", "Ritardo della narrazione interrotto.")
                    : silence ? T("Narration silencing stopped.", "Silenziamento della narrazione interrotto.")
                    : trim ? T("Narration trim stopped.", "Taglio della narrazione interrotto.") : generated
                    ? T("Narration generation stopped.", "Generazione della narrazione interrotta.")
                    : T("Narration attachment stopped.", "Associazione della narrazione interrotta."), persist: !generated && !editExistingPcm);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException or NotSupportedException
            or UnauthorizedAccessException or System.Security.SecurityException or LocalAiException
            or FormatException or System.Net.Http.HttpRequestException
            || (gain is not null && ex is InvalidOperationException))
        {
            if (CanReport())
                RecordStoryNotice(gain is not null
                    ? T("Choose an unchanged, non-silent verified WAV. The previous narration was kept.",
                        "Scegli un WAV verificato, invariato e non silenzioso. La narrazione precedente è stata conservata.")
                    : delayMilliseconds.HasValue
                    ? T("The narration could not be delayed. Choose an unchanged verified WAV and a total duration of at most 20 seconds.",
                        "Non è stato possibile ritardare la narrazione. Scegli un WAV verificato e invariato e una durata totale di massimo 20 secondi.")
                    : silence
                    ? T("Choose a non-silent interval within the unchanged verified narration. The current track was kept.",
                        "Scegli un intervallo non già silenzioso nella narrazione verificata e invariata. La traccia corrente è stata conservata.")
                    : trim
                    ? T("Choose a strictly shorter duration and an unchanged verified narration. The current track was kept.",
                        "Scegli una durata più breve e una narrazione verificata invariata. La traccia corrente è stata conservata.")
                    : copy is not null
                    ? T("The narration could not be copied. Choose an unchanged verified source and an empty destination.",
                        "Non è stato possibile copiare la narrazione. Scegli una sorgente verificata e invariata e una destinazione vuota.")
                    : generated
                    ? T("Could not produce a local narration of at most 20 seconds. Check the offline voice is installed, or try a shorter line.",
                        "Non è stato possibile generare una narrazione locale di massimo 20 secondi. Verifica che la voce offline sia installata o prova un testo più breve.")
                    : T("Choose a local WAV in your profile: 16-bit PCM, 1 or 2 channels, 16/24/44.1/48 kHz, at most 20 seconds.",
                        "Scegli un WAV locale nel tuo profilo: PCM a 16 bit, 1 o 2 canali, 16/24/44,1/48 kHz, al massimo 20 secondi."), error: true, persist: !generated && !editExistingPcm);
        }
        finally
        {
            if (watchConversation) ConversationChanged -= StopForRetiredEdit;
            if (watchGaming) gaming.StateChanged -= StopForGaming;
            if (pendingPath != null) { try { File.Delete(pendingPath); } catch { } }
            if (ReferenceEquals(_cts, cts))
            {
                _cts = null;
                IsBusy = false;
                Status = null;
                RaiseState();
            }
        }
    }

    private async Task<bool> CommitExactStoryboardPcmEditAsync(Conversation owner, long visit,
        ChatCharacterReferencePolicy.NarrationEditIdentity edit, HistoryStore.NamedStoryboardCheckpoint checkpoint,
        string directory, StoryNarrationWav.Audio audio, string notice, Func<bool> ownsEdit, CancellationToken ct)
    {
        bool Owns() => !ct.IsCancellationRequested && ownsEdit() && ConversationRevision == visit
            && ReferenceEquals(owner, Conversation) && !GamingManager.Current.IsActive
            && ChatCharacterReferencePolicy.CaptureNarrationEditIdentity(owner, edit.Target) == edit;
        if (!Owns()) return false;
        using var prior = await StoryNarrationWav.HoldVerifiedEditSourceAsync(directory, edit.Receipt, ct);
        if (!Owns()) return false;
        var proof = new ChatWavNarrationHandoff.Wave(
            Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(audio.Bytes)), audio.Bytes.Length,
            audio.Frames, audio.Rate, audio.Channels);
        ChatMessage? published = null;
        var deferSync = new HistoryStore.DeferredConversationSync();
        bool saved = await StoryNarrationWav.CommitReviewedWaveCopyAsync(directory, audio, proof, Owns, receipt =>
        {
            lock (_persistGate)
            {
                if (!Owns()) return false;
                StoryNarrationWav.VerifyHeldEditSource(directory, edit.Receipt, prior);
                var marker = new ChatMessage
                {
                    Role = "assistant", MessageId = Guid.NewGuid().ToString("N"), Content = notice,
                    CharacterReferenceAction = ChatCharacterReferencePolicy.StoryNarration,
                    CharacterReferenceOwnerId = owner.Id, CharacterStoryScopeId = edit.Target.ScopeId,
                    CharacterStorySceneId = edit.Target.RevisionId, CharacterStoryNarration = receipt
                };
                if (HistoryStore.SaveExactStoryboardPcmEdit(owner, checkpoint, edit, proof, marker, Owns, deferSync) is not { } committed)
                    return false;
                owner.Messages.Add(marker);
                owner.UpdatedUtc = committed.UpdatedUtc;
                owner.Branches = committed.Branches;
                published = marker;
                return true;
            }
        }, ct);
        if (saved && published is not null)
        {
            // The exact history is already committed and the WAV's writing handle is closed.
            // Keep the existing ordinary opt-in sync, never sending a replaced snapshot.
            try
            {
                if (deferSync.Saved is { } snapshot)
                {
                    bool MaySync() => ReferenceEquals(owner, Conversation) && ConversationRevision == visit
                        && !owner.IsIncognito && !GamingManager.Current.IsActive
                        && HistoryStore.MatchesDeferredStoryboardExport(snapshot);
                    if (MaySync()) _ = ConversationSyncClient.Current.PushAsync(snapshot, MaySync);
                }
            }
            catch (Exception) { } // Paired transport is best effort, not part of local success.
            try { MessageAdded?.Invoke(published); ConversationPersisted?.Invoke(); }
            catch (Exception) { } // An unrelated listener cannot undo the linked copy.
        }
        return saved;
    }

    internal Task<StoryNarrationWav.Audio> ReadStorySpeechValidationSampleAsync(Conversation owner,
        ChatCharacterReferencePolicy.NarrationPickerSelection selection, int startMilliseconds,
        Func<bool> ownsView, CancellationToken ct) =>
        StoryNarrationWav.ReadValidationSampleAsync(StoryNarrationRoot, owner, selection, startMilliseconds,
            () => ReferenceEquals(owner, Conversation) && !GamingManager.Current.IsActive && ownsView(), ct);

    internal Task<byte[]> ReadStoryNarrationRangeAsync(Conversation owner,
        ChatCharacterReferencePolicy.NarrationPickerSelection selection, StoryNarrationWav.PreviewRange range,
        Func<bool> ownsView, CancellationToken ct) =>
        StoryNarrationWav.ReadPreviewRangeAsync(StoryNarrationRoot, owner, selection, range,
            () => ReferenceEquals(owner, Conversation) && !owner.IsIncognito && !GamingManager.Current.IsActive && ownsView(), ct);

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
        StoryClipCheckRequest selection, IReadOnlyList<ChatCharacterReferencePolicy.NarrationExportEntry> frozen,
        CancellationToken ct, ChatCharacterReferencePolicy.NarrationTarget? omitted = null,
        ChatCharacterReferencePolicy.StorySceneRange? exportRange = null,
        ChatCharacterReferencePolicy.StorySceneOrder? exportOrder = null, Action? checkOrderedSelection = null)
    {
        if (owner.IsIncognito || !ReferenceEquals(owner, Conversation) || frozen.Count != selection.Clips.Count
            || (exportRange.HasValue && omitted is not null)
            || (exportOrder is not null && (exportRange is not null || omitted is not null || checkOrderedSelection is null)))
            throw new StoryMediaException("invalid_story_narration");
        var parts = new List<StoryNarrationClipInput>();
        long total = 0;
        int omissions = 0;
        for (int i = 0; i < selection.Clips.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            if (GamingManager.Current.IsActive) throw new StoryMediaException("gaming_active");
            var entry = frozen[i];
            var target = entry.Target;
            if (target.ScopeId != selection.ScopeId || target.RevisionId != selection.Clips[i].RevisionId)
                throw new StoryMediaException("invalid_story_narration");
            if (target == omitted) omissions++;
            if (ChatCharacterReferencePolicy.NarrationForExport(entry, omitted) is not { } receipt) continue;
            if (entry.Marker is not { } marker || !ReferenceEquals(receipt, marker.CharacterStoryNarration)
                || receipt.SizeBytes > StoryNarratedExportRequest.MaximumNarrationBytes - total)
                throw new StoryMediaException("invalid_story_narration");
            try
            {
                checkOrderedSelection?.Invoke();
                byte[]? bytes = await ReadStoryNarrationAsync(marker, ct);
                checkOrderedSelection?.Invoke();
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
        if (omissions != (omitted is null ? 0 : 1)
            || parts.Count == 0 || !ReferenceEquals(owner, Conversation) || board == null || board.ScopeId != selection.ScopeId)
            throw new StoryMediaException("invalid_story_narration");
        bool matchesOrder = exportOrder is null
            ? ChatCharacterReferencePolicy.MatchesNarratedClipOrder(board, selection.Clips.Select(clip => clip.RevisionId), exportRange)
            : ChatCharacterReferencePolicy.MatchesNarratedClipOrder(board, selection.Clips.Select(clip => clip.RevisionId), null, exportOrder);
        if (!matchesOrder) throw new StoryMediaException("invalid_story_narration");
        return new(selection, parts);
    }

    private async Task RestoreStoryNarrationAsync(int number, bool replacing)
    {
        Conversation owner = Conversation;
        if (IsBusy || _characterIntake || GamingManager.Current.IsActive) return;
        long visit = ConversationRevision;
        var restore = ChatCharacterReferencePolicy.CaptureNarrationRestore(owner, number, replacing);
        if (restore is null)
        {
            RecordStoryNotice(replacing
                ? T("No earlier narration can replace the current track in this scene.",
                    "Nessuna narrazione precedente può sostituire la traccia corrente di questa scena.")
                : T("This current scene has no detached narration that can be restored.",
                    "Questa scena corrente non ha una narrazione scollegata che possa essere ripristinata."), error: true);
            return;
        }

        using var cts = new CancellationTokenSource();
        bool IsCurrentRestore() => ReferenceEquals(owner, Conversation) && ConversationRevision == visit
            && ReferenceEquals(_cts, cts);
        bool OwnsRestore() => IsCurrentRestore() && !cts.IsCancellationRequested && !GamingManager.Current.IsActive;
        _cts = cts;
        IsBusy = true;
        Status = T("Verifying the previous narration…", "Verifica della narrazione precedente…");
        try
        {
            RaiseState();
            if (!OwnsRestore()) return;
            await StoryNarrationWav.VerifyRestoreAsync(StoryNarrationRoot, owner, restore, cts.Token);
            cts.Token.ThrowIfCancellationRequested();
            if (!OwnsRestore()) return;
            if (!PersistStoryNarrationMarker(owner, restore.Target, restore.Receipt,
                    T("The previous narration was restored to this scene. The WAV was not changed.",
                        "La narrazione precedente è stata ripristinata in questa scena. Il WAV non è stato modificato."),
                    writeOperation: cts, restore: restore, ownsIntake: OwnsRestore) && OwnsRestore())
                RecordStoryNotice(T("The narration could not be restored. Nothing was changed.",
                    "Non è stato possibile ripristinare la narrazione. Non è stato modificato nulla."), error: true);
        }
        catch (OperationCanceledException)
        {
            if (IsCurrentRestore())
                RecordStoryNotice(T("Narration restore stopped. Nothing was changed.",
                    "Ripristino della narrazione interrotto. Non è stato modificato nulla."));
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException
            or ArgumentException or NotSupportedException or System.Security.SecurityException)
        {
            if (IsCurrentRestore())
                RecordStoryNotice(T("The previous WAV or its scene could not be verified. No narration was restored.",
                    "Non è stato possibile verificare il WAV precedente o la scena. Nessuna narrazione è stata ripristinata."), error: true);
        }
        finally
        {
            if (ReferenceEquals(_cts, cts))
            {
                _cts = null;
                IsBusy = false;
                Status = null;
                RaiseState();
            }
        }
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
        StoryNarrationReceipt? receipt, string text, bool fenceReplacement = false,
        ChatCharacterReferencePolicy.NarrationReplacement? replacement = null, CancellationTokenSource? writeOperation = null,
        ChatCharacterReferencePolicy.NarrationCopy? copy = null, ChatCharacterReferencePolicy.NarrationRestore? restore = null,
        ChatCharacterReferencePolicy.NarrationGain? gain = null, Func<bool>? ownsIntake = null,
        HistoryStore.NamedStoryboardCheckpoint? generatedCheckpoint = null)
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
            if (writeOperation is not null && (!ReferenceEquals(_cts, writeOperation) || writeOperation.IsCancellationRequested)
                || (ownsIntake is not null && !ownsIntake())
                || !ReferenceEquals(owner, Conversation) || !ChatCharacterReferencePolicy.MatchesNarrationTarget(owner, target)
                || (copy is not null && (copy.Destination != target || !ChatCharacterReferencePolicy.MatchesNarrationCopy(owner, copy)))
                || (gain is not null && (gain.Target != target || !ChatCharacterReferencePolicy.MatchesNarrationGain(owner, gain, GamingManager.Current.IsActive)))
                || (restore is not null && (restore.Target != target || !ReferenceEquals(restore.Receipt, receipt)
                    || !ChatCharacterReferencePolicy.MatchesNarrationRestore(owner, restore)))
                || (fenceReplacement && !ChatCharacterReferencePolicy.MayWriteGeneratedNarration(owner, target, GamingManager.Current.IsActive, replacement)))
                return false;
            if (generatedCheckpoint is not null)
            {
                bool OwnsWrite() => writeOperation is not null && ReferenceEquals(_cts, writeOperation)
                    && !writeOperation.IsCancellationRequested && ownsIntake?.Invoke() == true;
                var committed = HistoryStore.SaveGeneratedStoryboardNarration(owner, generatedCheckpoint,
                    target, marker, OwnsWrite);
                if (committed is null) return false;
                owner.Messages.Add(marker);
                owner.UpdatedUtc = committed.UpdatedUtc;
                owner.Branches = committed.Branches;
            }
            else
            {
                owner.Messages.Add(marker);
                bool saved = false;
                try { saved = HistoryStore.Save(owner); }
                finally
                {
                    if (!saved) owner.Messages.Remove(marker);
                }
                if (!saved) return false;
            }
        }
        // The linked WAV has been committed; an unrelated UI listener failure cannot undo the local receipt.
        try { MessageAdded?.Invoke(marker); ConversationPersisted?.Invoke(); }
        catch (Exception) { }
        return true;
    }
}
