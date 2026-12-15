using System;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using PaRuX.Contracts;

namespace PaRuX.Services;

public sealed partial class ChatSession
{
    private async Task DiscussTextStoryboardSceneAsync(TextStoryboardDiscussionContext.Request request, bool incompatible)
    {
        var owner = Conversation;
        long visit = ConversationRevision;
        var gaming = GamingManager.Current;
        var profile = SettingsStore.Current.Data.ObserveDefaultProfile();
        bool OwnsVisit() => ReferenceEquals(owner, Conversation) && ConversationRevision == visit
            && !owner.IsIncognito && !_characterIntake && _comicDiscussion is null && !gaming.IsActive;
        // Private mode does not obtain even the saved-board or Core identity.
        if (owner.IsIncognito) return;
        if (incompatible || !request.IsValid || !OwnsVisit() || !profile.PermitsStandardComicText
            || ModelRoutingClient.Current.HasForcedNextChatRoute)
        {
            RecordStoryNotice(T("Discuss an exact saved text storyboard scene in Standard, without attachments, skills or a queued one-time model.",
                "Discuti una scena testuale salvata in Standard, senza allegati, skill o un modello in coda per il prossimo invio."),
                error: true, persist: false);
            return;
        }

        HistoryStore.NamedStoryboardCheckpoint? checkpoint;
        TextStoryboardDiscussionContext? scene;
        lock (_persistGate)
        {
            if (!OwnsVisit() || IsBusy) return;
            checkpoint = HistoryStore.CaptureNamedStoryboardCheckpoint(owner.Id, readOnly: true);
            scene = checkpoint is not null && HistoryStore.MatchesNamedStoryboardEditableHistory(owner, checkpoint)
                ? TextStoryboardDiscussionContext.Prepare(owner, checkpoint.Conversation, request, visit, ConversationRevision, incompatible)
                : null;
        }
        if (!OwnsVisit()) return;
        if (scene is null || checkpoint is null)
        {
            RecordStoryNotice(T("The exact saved text storyboard scene could not be verified. Nothing was sent.",
                "Non è stato possibile verificare la scena testuale salvata. Non è stato inviato nulla."), error: true, persist: false);
            return;
        }
        var core = PaRuXServerController.TryReadReviewedCoreIdentity();
        if (core is null)
        {
            RecordStoryNotice(T("Start PaRuX Core and run a reviewed local Standard model first. Nothing was sent.",
                "Avvia PaRuX Core e un modello Standard locale verificato. Non è stato inviato nulla."), error: true, persist: false);
            return;
        }
        var context = scene;
        var expected = checkpoint;
        using var work = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        _cts = work;
        IsBusy = true;
        Status = T("Discussing the saved scene locally…", "Discussione della scena salvata in locale…");
        void Retire() { try { work.Cancel(); } catch (ObjectDisposedException) { } }
        void RetireForGaming(object? _, EventArgs args) { if (gaming.IsActive) Retire(); }
        ConversationChanged += Retire;
        gaming.StateChanged += RetireForGaming;
        bool Current() => OwnsVisit() && ReferenceEquals(_cts, work) && !work.IsCancellationRequested
            && ReferenceEquals(profile, SettingsStore.Current.Data.ObserveDefaultProfile())
            && !ModelRoutingClient.Current.HasForcedNextChatRoute
            && PaRuXServerController.TryReadReviewedCoreIdentity() == core;
        bool SameSavedScene()
        {
            if (!Current() || !context.Matches(owner)
                || HistoryStore.CaptureNamedStoryboardCheckpoint(owner.Id, readOnly: true) is not { } durable) return false;
            return durable.Identity == expected.Identity && context.Matches(durable.Conversation)
                && HistoryStore.MatchesNamedStoryboardEditableHistory(owner, durable) && Current();
        }
        try
        {
            RaiseState();
            lock (_persistGate) { if (!SameSavedScene()) return; }
            var identity = new StoryboardDiscussionIdentity(context.ConversationId, context.ScopeId, context.ActivationId,
                context.BoardRevision, context.Ordinal, context.SceneId, context.SceneRevision);
            var input = new StoryboardDiscussionRequest(Guid.NewGuid().ToString("N"), identity,
                context.Title, context.Still, context.Motion, context.Question);
            var reply = await TextStoryboardDiscussionClient.AskAsync(core, input, work.Token);
            lock (_persistGate)
            {
                if (!SameSavedScene()) return;
                if (reply is null)
                {
                    RecordStoryNotice(T("Discussion is unavailable on this Core or for the current model. Keep an already running, reviewed local Standard model. No fallback was used.",
                        "La discussione non è disponibile su questo Core o per il modello corrente. Usa un modello Standard locale già avviato e verificato. Non è stata usata alcuna alternativa."),
                        error: true, persist: false);
                    return;
                }
                RecordStoryNotice(T($"Scene {context.Ordinal} discussion · {reply.ModelFile}", $"Discussione scena {context.Ordinal} · {reply.ModelFile}")
                    + "\n\n" + reply.Reply, persist: false);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is IOException or HttpRequestException or JsonException or InvalidOperationException)
        {
            lock (_persistGate)
                if (SameSavedScene())
                    RecordStoryNotice(T("The local scene discussion did not complete. No fallback was used.",
                        "La discussione locale della scena non è stata completata. Non è stata usata alcuna alternativa."),
                        error: true, persist: false);
        }
        finally
        {
            ConversationChanged -= Retire;
            gaming.StateChanged -= RetireForGaming;
            if (ReferenceEquals(_cts, work))
            {
                _cts = null;
                IsBusy = false;
                Status = null;
                RaiseState();
            }
        }
    }
}
