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
        if (command.SplitPanel is { } split)
        {
            TryCommitExactComicPanelSplit(target: null, split, incompatibleInput, discussionMode);
            return;
        }
        if (command.RestorePreviousDraft)
        {
            RestorePreviousComicDraftFromChat(incompatibleInput, discussionMode);
            return;
        }
        if (command.RenameTitle)
        {
            ApplyLiteralComicPanelEdit(command, incompatibleInput, discussionMode);
            return;
        }
        if (command.EditContinuity)
        {
            ApplyLiteralComicPanelEdit(command, incompatibleInput, discussionMode);
            return;
        }
        if (command.ReplaceNarrative || command.ReplaceEnding)
        {
            ApplyLiteralComicPanelEdit(command, incompatibleInput, discussionMode);
            return;
        }
        if (command.EditsPanels)
        {
            ApplyLiteralComicPanelEdit(command, incompatibleInput, discussionMode);
            return;
        }
        var panelRevision = command.PanelRevision;
        int? discussionPanel = command.DiscussPanel;
        Conversation owner = Conversation;
        if (owner.IsIncognito || !command.Valid || incompatibleInput)
        {
            RecordStoryNotice(discussionPanel is not null
                ? T("In a saved chat, specify one numbered comic panel and a question. Do not attach files.",
                    "In una chat salvata, indica una vignetta numerata e una domanda. Non allegare file.")
                : panelRevision is not null
                ? T("In a saved chat, specify one numbered comic panel, its caption or image description, and what to change. Do not attach files.",
                    "In una chat salvata, indica una vignetta numerata, la didascalia o descrizione da rielaborare e cosa cambiare. Non allegare file.")
                : T("In a saved chat, ask for a comic about a subject with 1–12 panels. Do not attach files to this draft request.",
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
        if ((revisesText || discussionPanel is not null) && !LocalStoryboardRenderArchive.IsCanonicalId(parentId))
        {
            RecordStoryNotice(T("The exact draft could not be confirmed. Nothing was changed.",
                "Impossibile confermare la bozza esatta. Nessuna modifica effettuata."), error: true);
            return;
        }
        if ((panelRevision is not null && !panelRevision.IsValidFor(draft))
            || (discussionPanel is int panelNumber && (draft is null || panelNumber < 1 || panelNumber > draft.Panels.Length)))
        {
            RecordStoryNotice(T("The selected panel is not in this comic draft. Nothing was changed.",
                "La vignetta indicata non è nella bozza del fumetto. Nessuna modifica effettuata."), error: true);
            return;
        }

        if (command.ReviseEnding && draft?.HasEditableEnding != true)
        {
            RecordStoryNotice(T("This draft has no distinct final sentence to replace. The story and panels were kept.",
                "La bozza non ha una frase finale distinta da sostituire. Storia e vignette sono rimaste invariate."), error: true);
            return;
        }

        var textProfile = SettingsStore.Current.Data.ObserveDefaultProfile();
        if (!textProfile.PermitsStandardComicText)
        {
            RecordStoryNotice(textProfile.Value == "UNCENSORED"
                ? T("Your Chat preference is Uncensored. Comic text does not yet support that selection and will not use Standard instead. You can still edit an existing draft by typing exact text.",
                    "La tua preferenza di Chat è Senza censura. Il testo del fumetto non supporta ancora questa scelta e non userà la corsia Standard al suo posto. Puoi comunque modificare una bozza inserendo il testo esatto.")
                : T("PaRuX could not verify your Chat text profile. Select a supported Chat profile before retrying. No draft was changed.",
                    "PaRuX non ha potuto verificare il tuo profilo di testo. Seleziona un profilo Chat supportato e riprova. Nessuna bozza è stata modificata."), error: true);
            return;
        }
        bool TextProfileCurrent() => ReferenceEquals(textProfile, SettingsStore.Current.Data.ObserveDefaultProfile());

        ComicStoryDraft? requestDraft = ComicStoryChat.CaptureRequestDraft(draft);
        using var work = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        _cts = work;
        IsBusy = true;
        Status = panelRevision is not null ? T("Rewriting the selected panel text locally…", "Riscrittura locale del testo della vignetta…")
            : command.ReviseNarrative ? T("Rewriting the story text locally…", "Rielaborazione locale del racconto…")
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
                && currentDigest == digest && (ComicStoryChat.MatchesRequestDraft(draft, requestDraft))
                && (!usesDraft || (previous is not null && previous.MessageId == parentId
                    && ReferenceEquals(previous, LatestComicDraft(owner)) && ReferenceEquals(draft, previous.ComicStory)
                    && previous.CharacterStoryLifecycleParentId == pinId && previous.CharacterReferenceDigest == digest));
        }
        bool MayPublish() => ScopeCurrent() && ReferenceEquals(_cts, work) && !work.IsCancellationRequested
            && (discussionMode is null || MatchesComicDiscussion(discussionMode));
        try
        {
            if (!MayPublish()) return;
            ComicStoryDiscussionTurn[]? recent = command.Discuss && discussionMode is not null
                ? discussionPanel is int number ? discussionMode.RecentForPanel(number) : discussionMode.Recent()
                : null;
            var request = new ComicStoryRequest(Guid.NewGuid().ToString("N"), command.Text,
                requestDraft?.Panels.Length ?? command.Count, requestDraft, command.ReviseEnding, recent,
                command.ReviseNarrative, panelRevision, discussionPanel);
            // A one-shot ordinary text selection is not permission to substitute a
            // comic route. Keep the selection queued and never send this request.
            if (ModelRoutingClient.Current.HasForcedNextChatRoute)
            {
                RecordStoryNotice(T("A specific model is queued for your next ordinary text message. Comic requests cannot use that one-shot selection. The selection is still queued; exit comic discussion if active, then send an attachment-free message in a new chat if this one has earlier attachments.",
                    "Per il prossimo messaggio di testo normale è in coda un modello specifico. Le richieste sul fumetto non possono usare quella selezione singola. Il modello resta in coda: esci dalla discussione del fumetto se attiva, poi invia un messaggio senza allegati in una nuova chat se questa contiene allegati precedenti."), error: true);
                return;
            }
            if (!TextProfileCurrent()) return;
            ComicStoryResponse? result = await RequestComicStoryAsync(request, work.Token);
            if (!MayPublish()) return;
            if (!TextProfileCurrent())
            {
                RecordStoryNotice(DescribeComicRoutingRefusal(ComicRoutingRefusal.RoutingChanged), error: true);
                return;
            }
            if (result is null)
            {
                RecordStoryNotice(T("The exact draft was not returned by the managed local text model. Nothing was changed.",
                    "Il modello di testo locale gestito non ha restituito la bozza richiesta. Nessuna modifica effettuata."), error: true);
                return;
            }
            ComicStoryDraft? updated = panelRevision is not null ? result.ApplyExactPanelRevision(request)
                : command.ReviseNarrative ? draft!.RewriteNarrative(result.Reply)
                : command.ReviseEnding ? draft!.RewriteEnding(result.Reply) : result.Draft;
            if (revisesText && updated is null) return;
            string? narrativeNotice = panelRevision is not null
                ? T("Only the selected panel text changed. The previous draft and images were kept. The image may no longer fit the revised text.",
                    "È cambiato solo il testo selezionato della vignetta. La bozza precedente e le immagini restano invariate. L’immagine potrebbe non corrispondere più al testo.")
                : command.ReviseNarrative
                ? T("Only the story text was rewritten. The previous draft, captions, image descriptions and existing images were kept. They may no longer fit the revised story.",
                    "È stato rielaborato solo il racconto. La bozza precedente, le didascalie, le descrizioni e le immagini esistenti restano invariate e potrebbero non corrispondere più alla storia.")
                : null;
            string? observedModel = ComicStoryResponse.IsDisplayModelFile(result.ModelFile) ? result.ModelFile : null;
            var answer = new ChatMessage
            {
                Role = "assistant",
                ModelId = observedModel,
                ComicTextRuntimeBackend = ComicStoryResponse.VerifiedDisplayBackend(observedModel, result.RuntimeBackend),
                ComicTextSelection = ComicStoryResponse.VerifiedDisplaySelection(observedModel, result.RuntimeBackend,
                    result.TextSelection, result.TextRoleReceipt),
                ComicTextRoles = result.TextRoleReceipt?.RequestedRole == (request.DiscussPanel is not null
                    || request.PanelRevision?.Field == ComicPanelField.Caption ? "standard" : "reasoning")
                    ? ComicStoryResponse.VerifiedDisplayRoles(observedModel, result.RuntimeBackend, result.TextRoleReceipt, result.TextSelection)
                    : null,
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
                Role = "user", Content = panelRevision is not null
                    ? (panelRevision.Field == ComicPanelField.Caption
                        ? T($"Rewrite comic panel {panelRevision.Number} caption: ", $"Riscrivi la didascalia della vignetta {panelRevision.Number}: ")
                        : T($"Rewrite comic panel {panelRevision.Number} image description: ", $"Riscrivi la descrizione della vignetta {panelRevision.Number}: ")) + command.Text
                    : command.ReviseNarrative ? T("Rewrite the comic story text: ", "Rielabora il racconto del fumetto: ") + command.Text
                    : command.ReviseEnding ? T("Rewrite the comic ending: ", "Riscrivi il finale del fumetto: ") + command.Text
                    : discussionPanel is int discussed
                        ? T($"Discuss comic panel {discussed}: ", $"Parliamo della vignetta {discussed}: ") + command.Text
                    : command.Discuss ? T("Discuss the comic story: ", "Parliamo del fumetto: ") + command.Text
                    : T($"Create a comic story about {command.Text} with {command.Count} panels.",
                        $"Crea una storia su {command.Text} con {command.Count} immagini a fumetto."),
                MessageId = Guid.NewGuid().ToString("N"),
                CharacterReferenceAction = ChatCharacterReferencePolicy.StoryComicDiscussion,
                CharacterReferenceOwnerId = owner.Id
            };
            lock (_persistGate)
            {
                if (!MayPublish() || !TextProfileCurrent()) return;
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
            if (command.Discuss && discussionMode is not null && result.Reply is { } reply
                && MatchesComicDiscussion(discussionMode))
                discussionMode.Remember(command.Text, reply, discussionPanel);
            try
            {
                MessageAdded?.Invoke(user);
                if (ReferenceEquals(owner, Conversation)) MessageAdded?.Invoke(answer);
            }
            catch (Exception) { }
        }
        catch (OperationCanceledException) { }
        catch (ComicAutomaticRoutingUnavailableException refusal)
        {
            if (MayPublish())
                RecordStoryNotice(DescribeComicRoutingRefusal(TextProfileCurrent() ? refusal.Reason
                    : ComicRoutingRefusal.RoutingChanged), error: true);
        }
        catch (Exception error) when (error is IOException or HttpRequestException or JsonException or InvalidOperationException)
        {
            if (MayPublish())
                RecordStoryNotice(TextProfileCurrent()
                    ? T("The managed local comic draft could not be completed. Nothing was changed.",
                        "Impossibile completare la bozza con il modello locale gestito. Nessuna modifica effettuata.")
                    : DescribeComicRoutingRefusal(ComicRoutingRefusal.RoutingChanged), error: true);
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
        return text.Append(T("Say “Discuss the comic story” to start a local discussion, “Rewrite the comic ending:” to replace the final sentence, “Rewrite the comic story text:” to rewrite the prose, “Discuss comic panel 2:” to ask about one panel, “Rewrite comic panel 2 caption:” to rewrite a caption, or “Change comic panel 2 caption:” to type its exact text. “Rename the comic:” changes only the title; “Restore the previous comic draft” restores text only. “Change comic continuity:” updates the shared story notes. Use “Insert a comic panel after 2: caption | image description” to insert one text panel.",
            "Scrivi «Parliamo del fumetto» per discutere in locale, «Riscrivi il finale del fumetto:» per cambiare l’ultima frase, «Rielabora il racconto del fumetto:» per riscrivere il racconto, «Parliamo della vignetta 2:» per fare una domanda, «Riscrivi la didascalia della vignetta 2:» per rielaborare una didascalia o «Cambia la didascalia della vignetta 2:» per inserirne il testo esatto. «Rinomina il fumetto:» cambia solo il titolo; «Ripristina la bozza precedente del fumetto» ripristina solo il testo. «Cambia la continuità del fumetto:» aggiorna le note condivise. Usa «Inserisci una vignetta del fumetto dopo la vignetta 2: didascalia | descrizione» per inserire una vignetta testuale.")).AppendLine().Append(T(
            "Say “Review comic draft routing” to inspect the saved text model evidence without starting a render.",
            "Scrivi «Mostra il percorso del modello del fumetto» per vedere le evidenze del modello di testo salvate senza avviare una generazione.")).ToString();
    }

    private static string DescribeComicRoutingRefusal(string? reason) => reason switch
    {
        ComicRoutingRefusal.AlternateLane => T(
            "Comic text generation is not available in the active alternate lane. No model or lane was changed. You can still edit captions and image descriptions in an existing draft.",
            "La generazione del testo del fumetto non è disponibile nella corsia alternativa attiva. Né il modello né la corsia sono cambiati. Puoi comunque modificare didascalie e descrizioni delle immagini in una bozza esistente."),
        ComicRoutingRefusal.LaneUnavailable => T(
            "PaRuX could not verify the active text lane. Check the local text settings before retrying. No draft was changed.",
            "PaRuX non ha potuto verificare la corsia di testo attiva. Controlla le impostazioni del testo locale prima di riprovare. Nessuna bozza è stata modificata."),
        ComicRoutingRefusal.ManualSelection => T(
            "Comic text needs a current reviewed model to use a locked selection in the Standard lane. Select the model with Model Hub’s “Use in Chat” or use Automatic. Your existing selection was kept.",
            "Il testo del fumetto può usare un modello bloccato nella corsia Standard solo se la scelta è ancora verificabile. Seleziona il modello con «Usa in Chat» nel Centro modelli oppure usa la modalità automatica. La tua selezione è rimasta invariata."),
        ComicRoutingRefusal.ReviewedCaptionUnavailable => T(
            "The selected model could not serve this caption through the managed local runtime. Use that exact model in ordinary Chat first, or type the caption text directly. No other model was tried.",
            "Il modello selezionato non ha potuto riscrivere la didascalia tramite il runtime locale gestito. Usa prima quello stesso modello nella chat normale oppure inserisci direttamente il testo. Nessun altro modello è stato provato."),
        ComicRoutingRefusal.ReviewedDescriptionUnavailable => T(
            "The selected model could not rewrite this image description through the managed local runtime. Use that exact model in ordinary Chat first, or type the description directly. No other model was tried and the image was not changed.",
            "Il modello selezionato non ha potuto riscrivere questa descrizione visiva tramite il runtime locale gestito. Usa prima quello stesso modello nella chat normale oppure inserisci direttamente la descrizione. Nessun altro modello è stato provato e l’immagine non è stata modificata."),
        ComicRoutingRefusal.ReviewedPanelDiscussionUnavailable => T(
            "The selected model could not discuss this panel through the managed local runtime. Use that exact model in ordinary Chat first, then retry. No other model was tried and the draft was not changed.",
            "Il modello selezionato non ha potuto discutere questa vignetta tramite il runtime locale gestito. Usa prima quello stesso modello nella chat normale, poi riprova. Nessun altro modello è stato provato e la bozza non è stata modificata."),
        ComicRoutingRefusal.ReviewedStoryDiscussionUnavailable => T(
            "The selected model could not discuss this story through the managed local runtime. Use that exact model in ordinary Chat first, then retry. No other model was tried and the draft was not changed.",
            "Il modello selezionato non ha potuto discutere questa storia tramite il runtime locale gestito. Usa prima quello stesso modello nella chat normale, poi riprova. Nessun altro modello è stato provato e la bozza non è stata modificata."),
        ComicRoutingRefusal.ReviewedDraftUnavailable => T(
            "The selected model could not draft this comic through the managed local runtime. Use that exact model in ordinary Chat first, then retry. No other model was tried and nothing was saved.",
            "Il modello selezionato non ha potuto creare la bozza tramite il runtime locale gestito. Usa prima quello stesso modello nella chat normale, poi riprova. Nessun altro modello è stato provato e non è stato salvato nulla."),
        ComicRoutingRefusal.ReviewedEndingUnavailable => T(
            "The selected model could not revise the ending through the managed local runtime. Use that exact model in ordinary Chat first, then retry. No other model was tried and the ending was not changed.",
            "Il modello selezionato non ha potuto riscrivere il finale tramite il runtime locale gestito. Usa prima quello stesso modello nella chat normale, poi riprova. Nessun altro modello è stato provato e il finale non è stato modificato."),
        ComicRoutingRefusal.ReviewedNarrativeUnavailable => T(
            "The selected model could not rewrite the story text through the managed local runtime. Use that exact model in ordinary Chat first, then retry. No other model was tried and the story was not changed.",
            "Il modello selezionato non ha potuto riscrivere il racconto tramite il runtime locale gestito. Usa prima quello stesso modello nella chat normale, poi riprova. Nessun altro modello è stato provato e il racconto non è stato modificato."),
        ComicRoutingRefusal.ProfileUnavailable => T(
            "PaRuX could not verify the Automatic Chat profile. Check your Chat model selection before retrying. No draft was changed.",
            "PaRuX non ha potuto verificare il profilo automatico di Chat. Controlla la selezione del modello di Chat prima di riprovare. Nessuna bozza è stata modificata."),
        ComicRoutingRefusal.OperationNotFresh => T(
            "PaRuX did not start a duplicate comic operation or is at its local request limit. Wait for the current work to settle, then send a new request if needed.",
            "PaRuX non ha avviato un'operazione duplicata oppure ha raggiunto il limite locale di richieste. Attendi che il lavoro in corso termini, poi invia una nuova richiesta se serve."),
        ComicRoutingRefusal.RoutingChanged => T(
            "The original Chat model settings could no longer be verified. The result was discarded without changing the draft. Retry when your selection is ready.",
            "Non è più stato possibile verificare le impostazioni del modello di Chat originali. Il risultato è stato scartato senza modificare la bozza. Riprova quando hai terminato la selezione."),
        _ => T("Comic text currently needs the Standard lane and an available Automatic Chat profile. No draft was changed.",
            "Per il testo del fumetto al momento servono la corsia Standard e un profilo automatico di Chat disponibile. Nessuna bozza è stata modificata.")
    };

    private sealed class ComicAutomaticRoutingUnavailableException(string? reason) : InvalidOperationException
    {
        public string? Reason { get; } = reason;
    }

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
        if (response.StatusCode == System.Net.HttpStatusCode.PreconditionFailed)
        {
            // Older Core builds send a bodyless 412. A malformed or unrelated body must
            // not become a specific diagnosis for this reviewed request.
            string? reason = null;
            if (response.Content.Headers.ContentType?.MediaType == "application/json")
            {
                try
                {
                    var refusal = await response.Content.ReadFromJsonAsync<ComicRoutingRefusal>(
                        new JsonSerializerOptions(JsonSerializerDefaults.Web)
                        {
                            AllowDuplicateProperties = false,
                            UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow,
                            MaxDepth = 2
                        }, ct);
                    reason = refusal?.GetExactReason(input.RequestId);
                }
                catch (JsonException) { }
            }
            if (PaRuXServerController.TryReadReviewedCoreIdentity() != core) return null;
            throw new ComicAutomaticRoutingUnavailableException(reason);
        }
        if (!response.IsSuccessStatusCode) return null;
        var exact = await response.Content.ReadFromJsonAsync<ComicStoryResponse>(
            new JsonSerializerOptions(JsonSerializerDefaults.Web) { AllowDuplicateProperties = false }, ct);
        if (exact?.RequestId != input.RequestId || PaRuXServerController.TryReadReviewedCoreIdentity() != core) return null;
        if (exact.EndingRevision != input.ReviseEnding || exact.NarrativeRevision != input.ReviseNarrative
            || exact.PanelRevision != input.PanelRevision || exact.DiscussPanel != input.DiscussPanel) return null;
        if (input.PanelRevision is not null)
            return exact.ApplyExactPanelRevision(input) is not null ? exact : null;
        if (input.ReviseNarrative)
            return exact.Draft is null && input.DiscussDraft?.RewriteNarrative(exact.Reply) is not null ? exact : null;
        if (input.ReviseEnding)
            return exact.Draft is null && input.DiscussDraft?.RewriteEnding(exact.Reply) is not null ? exact : null;
        return input.DiscussDraft is null
            ? exact.Reply is null && exact.Draft?.IsValid(input.PanelCount) == true ? exact : null
            : exact.Draft is null && ComicStoryDraft.ValidLine(exact.Reply, 1600) ? exact : null;
    }
}
