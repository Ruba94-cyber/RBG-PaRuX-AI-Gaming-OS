using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using PaRuX.Contracts;
using PaRuX.Models;
using PaRuX.Server;

namespace PaRuX.Services;

public sealed partial class ChatSession
{
    private async Task RunComicStoryAsync(ComicStoryCommand command, bool incompatibleInput, ComicDiscussionMode? discussionMode = null)
    {
        if (command.EditsPanels)
        {
            ApplyLiteralComicPanelEdit(command, incompatibleInput, discussionMode);
            return;
        }
        Conversation owner = Conversation;
        if (owner.IsIncognito || !command.Valid || incompatibleInput)
        {
            RecordStoryNotice(T("In a saved chat, ask for a comic about a subject with 1–12 panels. Do not attach files to this draft request.",
                "In una chat salvata, chiedi una storia su un tema con 1–12 immagini a fumetto. Non allegare file alla richiesta di bozza."), error: true);
            return;
        }
        if (GamingManager.Current.IsActive || IsBusy || _characterIntake) return;

        var pin = ChatCharacterReferencePolicy.CurrentComicPin(owner);
        var (pinnedImage, digest) = ChatCharacterReferencePolicy.ChooseEditSource(owner, null, CharacterImageLimit);
        if (pin is not null && (pinnedImage is null || !LocalStoryboardRenderArchive.IsCanonicalId(pinnedImage.Id)
            || !ChatCharacterReferencePolicy.IsDigest(digest)))
        {
            RecordStoryNotice(T("The current reference could not be confirmed. Re-pin it before drafting.",
                "Impossibile confermare il riferimento corrente. Fissalo di nuovo prima di creare la bozza."), error: true);
            return;
        }
        string? pinId = pinnedImage?.Id;
        bool revisesText = command.RevisesText;
        bool usesDraft = command.Discuss || revisesText;
        var previous = usesDraft ? LatestComicDraft(owner) : null;
        ComicStoryDraft? draft = previous?.ComicStory;
        if (usesDraft && (draft is null || !draft.IsValid(draft.Panels?.Length ?? 0)
            || previous!.CharacterStoryLifecycleParentId != pinId || previous.CharacterReferenceDigest != digest))
        {
            RecordStoryNotice(T("Draft a comic story for the current chat reference first.",
                "Crea prima una bozza del fumetto con il riferimento corrente della chat."), error: true);
            return;
        }

        string? parentId = previous?.MessageId;
        if (revisesText && !LocalStoryboardRenderArchive.IsCanonicalId(parentId))
        {
            RecordStoryNotice(T("The exact draft could not be confirmed. Nothing was changed.",
                "Impossibile confermare la bozza esatta. Nessuna modifica effettuata."), error: true);
            return;
        }
        if (command.ReviseEnding && draft?.HasEditableEnding != true)
        {
            RecordStoryNotice(T("This draft has no distinct final sentence to replace. The story and panels were kept.",
                "La bozza non ha una frase finale distinta da sostituire. Storia e vignette sono rimaste invariate."), error: true);
            return;
        }

        using var work = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        _cts = work;
        IsBusy = true;
        Status = command.ReviseNarrative ? T("Rewriting the story text locally…", "Rielaborazione locale del racconto…")
            : command.ReviseEnding ? T("Rewriting the final sentence locally…", "Riscrittura locale della frase finale…")
            : command.Discuss ? T("Discussing the comic locally…", "Discussione del fumetto in locale…")
            : T("Drafting ordered comic panels locally…", "Creazione locale delle vignette in ordine…");
        var gaming = GamingManager.Current;
        EventHandler gamingChanged = (_, _) =>
        {
            if (gaming.IsActive)
                try { work.Cancel(); } catch (ObjectDisposedException) { }
        };
        gaming.StateChanged += gamingChanged;
        int count = owner.Messages.Count;
        RaiseState();
        bool ScopeCurrent()
        {
            if (!ReferenceEquals(owner, Conversation) || owner.IsIncognito || owner.Messages.Count != count
                || gaming.IsActive || !ReferenceEquals(pin, ChatCharacterReferencePolicy.CurrentComicPin(owner)))
                return false;

            // A same-length history replacement can introduce a different current draft
            // without removing the old one. Recheck the selected reference, not its snapshot.
            var (currentImage, currentDigest) = ChatCharacterReferencePolicy.ChooseEditSource(owner, null, CharacterImageLimit);
            return currentImage?.Id == pinId && currentImage?.LocalPath == pinnedImage?.LocalPath
                && currentImage?.SizeBytes == pinnedImage?.SizeBytes && currentImage?.MediaType == pinnedImage?.MediaType
                && currentDigest == digest && (!usesDraft || (previous is not null && previous.MessageId == parentId
                    && ReferenceEquals(previous, LatestComicDraft(owner)) && ReferenceEquals(draft, previous.ComicStory)
                    && previous.CharacterStoryLifecycleParentId == pinId && previous.CharacterReferenceDigest == digest));
        }
        bool MayPublish() => ScopeCurrent() && ReferenceEquals(_cts, work) && !work.IsCancellationRequested
            && (discussionMode is null || MatchesComicDiscussion(discussionMode));
        try
        {
            if (!MayPublish()) return;
            var request = new ComicStoryRequest(Guid.NewGuid().ToString("N"), command.Text,
                draft?.Panels?.Length ?? command.Count, draft, command.ReviseEnding, command.Discuss ? discussionMode?.Recent() : null, command.ReviseNarrative);
            ComicStoryResponse? result = await RequestComicStoryAsync(request, work.Token);
            if (!MayPublish()) return;
            if (result is null)
            {
                RecordStoryNotice(T("The exact draft was not returned by the managed local text model. Nothing was changed.",
                    "Il modello di testo locale gestito non ha restituito la bozza richiesta. Nessuna modifica effettuata."), error: true);
                return;
            }
            ComicStoryDraft? updated = command.ReviseNarrative ? draft!.RewriteNarrative(result.Reply)
                : command.ReviseEnding ? draft!.RewriteEnding(result.Reply) : result.Draft;
            if (revisesText && updated is null) return;
            string? narrativeNotice = command.ReviseNarrative
                ? T("Only the story text was rewritten. The previous draft, captions, image descriptions and existing images were kept. They may no longer fit the revised story.",
                    "È stato rielaborato solo il racconto. La bozza precedente, le didascalie, le descrizioni e le immagini esistenti restano invariate e potrebbero non corrispondere più alla storia.")
                : null;
            string? observedModel = ComicStoryResponse.IsDisplayModelFile(result.ModelFile) ? result.ModelFile : null;
            var answer = new ChatMessage
            {
                Role = "assistant",
                ModelId = observedModel,
                Locality = observedModel is null ? null : "local",
                Content = updated is { } newDraft ? FormatComicDraft(newDraft, command.ReviseEnding, textOnlyNotice: narrativeNotice) : result.Reply!,
                MessageId = Guid.NewGuid().ToString("N"),
                CharacterReferenceAction = command.Discuss ? ChatCharacterReferencePolicy.StoryComicDiscussion
                    : ChatCharacterReferencePolicy.StoryComicDraft,
                CharacterReferenceOwnerId = owner.Id,
                CharacterStoryLifecycleParentId = pinId,
                CharacterReferenceDigest = digest,
                CharacterStoryPromptEditId = revisesText ? parentId : null,
                ComicStory = updated
            };
            var user = new ChatMessage
            {
                Role = "user", Content = command.ReviseNarrative ? T("Rewrite the comic story text: ", "Rielabora il racconto del fumetto: ") + command.Text
                    : command.ReviseEnding ? T("Rewrite the comic ending: ", "Riscrivi il finale del fumetto: ") + command.Text
                    : command.Discuss ? T("Discuss the comic story: ", "Parliamo del fumetto: ") + command.Text
                    : T($"Create a comic story about {command.Text} with {command.Count} panels.",
                        $"Crea una storia su {command.Text} con {command.Count} immagini a fumetto."),
                MessageId = Guid.NewGuid().ToString("N"),
                CharacterReferenceAction = ChatCharacterReferencePolicy.StoryComicDiscussion,
                CharacterReferenceOwnerId = owner.Id
            };
            lock (_persistGate)
            {
                if (!MayPublish()) return;
                owner.Messages.Add(user);
                owner.Messages.Add(answer);
                bool saved = false;
                try { saved = HistoryStore.Save(owner, localCheckpoint: true); }
                finally
                {
                    if (!saved)
                    {
                        owner.Messages.Remove(answer);
                        owner.Messages.Remove(user);
                    }
                }
                if (!saved) return;
                if (revisesText && discussionMode is not null && ReferenceEquals(_comicDiscussion, discussionMode))
                    _comicDiscussion = discussionMode.RebindAfterSavedRevision(owner, answer, pin, pinId, digest);
            }
            if (command.Discuss && discussionMode is not null && result.Reply is { } reply)
                discussionMode.Remember(command.Text, reply);
            try
            {
                MessageAdded?.Invoke(user);
                if (ReferenceEquals(owner, Conversation)) MessageAdded?.Invoke(answer);
            }
            catch (Exception) { }
        }
        catch (OperationCanceledException) { }
        catch (ComicAutomaticRoutingUnavailableException)
        {
            if (MayPublish())
                RecordStoryNotice(T("Comic text currently needs the Standard lane and an available Automatic Chat profile. No alternative lane or model was substituted.",
                    "Per il testo del fumetto al momento servono la corsia Standard e un profilo Automatico di Chat disponibile. Non è stata usata un’altra corsia o un altro modello in sostituzione."), error: true);
        }
        catch (Exception error) when (error is IOException or HttpRequestException or JsonException or InvalidOperationException)
        {
            if (MayPublish())
                RecordStoryNotice(T("The managed local comic draft could not be completed. Nothing was changed.",
                    "Impossibile completare la bozza con il modello locale gestito. Nessuna modifica effettuata."), error: true);
        }
        finally
        {
            gaming.StateChanged -= gamingChanged;
            if (ReferenceEquals(_cts, work))
            {
                _cts = null;
                IsBusy = false;
                Status = null;
                RaiseState();
            }
        }
    }

    private static string FormatComicDraft(ComicStoryDraft draft, bool revised = false, string? textOnlyNotice = null)
    {
        var text = new StringBuilder().AppendLine(draft.Title).AppendLine()
            .AppendLine(draft.Narrative).AppendLine()
            .AppendLine(T("Visual continuity: ", "Continuità visiva: ") + draft.Continuity);
        foreach (var panel in draft.Panels)
            text.AppendLine().AppendLine($"{panel.Number}. {panel.Caption}")
                .AppendLine(T("Image description: ", "Descrizione immagine: ") + panel.ImagePrompt);
        if (textOnlyNotice is not null)
            text.AppendLine().AppendLine(textOnlyNotice);
        else if (revised)
            text.AppendLine().AppendLine(T("Only the final sentence changed. The previous draft, captions, image descriptions and any existing images were kept.",
                "È cambiata solo la frase finale. La bozza precedente, le didascalie, le descrizioni e le eventuali immagini restano invariate."));
        else
            text.AppendLine().AppendLine(T("Text draft only. No images were generated.", "Solo bozza testuale. Non sono state generate immagini."));
        return text.Append(T("Say “Discuss the comic story” to start a local discussion, “Rewrite the comic ending:” to replace the final sentence, “Rewrite the comic story text:” to rewrite the prose, or “Change comic panel 2 caption:” to edit one caption.",
            "Scrivi «Parliamo del fumetto» per discutere in locale, «Riscrivi il finale del fumetto:» per cambiare l’ultima frase, «Rielabora il racconto del fumetto:» per riscrivere il racconto o «Cambia la didascalia della vignetta 2:» per modificare una didascalia.")).ToString();
    }

    private sealed class ComicAutomaticRoutingUnavailableException : InvalidOperationException { }

    private static async Task<ComicStoryResponse?> RequestComicStoryAsync(ComicStoryRequest input, CancellationToken ct)
    {
        var core = PaRuXServerController.TryReadReviewedCoreIdentity();
        if (core is null) return null;
        var peer = new ExpectedPeerIdentity(core.ProcessId, core.ProcessStartUtcTicks, core.ImagePath);
        using var http = new HttpClient(AttestedLoopbackHttp.CreateHandler(
            endpoint => endpoint.Port == core.Endpoint.Port && PaRuXServerController.TryReadReviewedCoreIdentity() == core
                ? new[] { peer } : Array.Empty<ExpectedPeerIdentity>(),
            allowUnattestedWhenPlatformUnsupported: false))
        { Timeout = Timeout.InfiniteTimeSpan, MaxResponseContentBufferSize = ComicStoryDraft.MaximumJsonBytes };
        using var request = new HttpRequestMessage(HttpMethod.Post,
            new Uri(core.Endpoint, "/api/v1/media/comic-story/draft")) { Content = JsonContent.Create(input) };
        request.Headers.Add("X-PaRuX-Token", core.OwnerToken);
        using var response = await http.SendAsync(request, ct);
        if (PaRuXServerController.TryReadReviewedCoreIdentity() != core) return null;
        if (response.StatusCode == System.Net.HttpStatusCode.PreconditionFailed) throw new ComicAutomaticRoutingUnavailableException();
        if (!response.IsSuccessStatusCode) return null;
        var exact = await response.Content.ReadFromJsonAsync<ComicStoryResponse>(
            new JsonSerializerOptions(JsonSerializerDefaults.Web) { AllowDuplicateProperties = false }, ct);
        if (exact?.RequestId != input.RequestId || PaRuXServerController.TryReadReviewedCoreIdentity() != core) return null;
        if (exact.EndingRevision != input.ReviseEnding || exact.NarrativeRevision != input.ReviseNarrative) return null;
        if (input.ReviseNarrative)
            return exact.Draft is null && input.DiscussDraft?.RewriteNarrative(exact.Reply) is not null ? exact : null;
        if (input.ReviseEnding)
            return exact.Draft is null && input.DiscussDraft?.RewriteEnding(exact.Reply) is not null ? exact : null;
        return input.DiscussDraft is null
            ? exact.Reply is null && exact.Draft?.IsValid(input.PanelCount) == true ? exact : null
            : exact.Draft is null && ComicStoryDraft.ValidLine(exact.Reply, 1600) ? exact : null;
    }
}
