using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using PaRuX.Contracts;

namespace PaRuX.Services;

internal static class GoalResearchSavedCollectionPresenter
{
    internal readonly record struct Lines(string Heading, string? SavedTime);

    private enum RunObservation { Unknown, Active, Parked, ParkedWhilePaused, StopPending, Ended }

    internal static bool MatchesAvailableRevision(string revision, GoalResearchScheduleOverview? observed) =>
        !string.IsNullOrEmpty(revision) && observed is { StateUnavailable: false, Approval: { } approval }
        && string.Equals(approval.Revision, revision, StringComparison.Ordinal);

    internal static bool MatchesReviewedApproval(GoalResearchScopeApproval reviewed, GoalResearchScheduleOverview? observed) =>
        observed is { Approval: { Scope: { ApprovedHosts: { } returnedHosts } current } approval }
        && MatchesAvailableRevision(reviewed.Revision, observed)
        && reviewed.Scope is { ApprovedHosts: { } hosts } scope
        && approval.IntervalMinutes == reviewed.IntervalMinutes && approval.ApprovedUtc == reviewed.ApprovedUtc
        && current.SearchPhrase == scope.SearchPhrase && current.MaxPages == scope.MaxPages
        && returnedHosts.SequenceEqual(hosts, StringComparer.Ordinal);

    internal const int MaximumWatchReads = 5;
    internal static readonly TimeSpan WatchCadence = TimeSpan.FromSeconds(3);
    internal static readonly TimeSpan WatchBudget = TimeSpan.FromSeconds(20);

    // Every read is the caller's existing owner-bound capability for exactly this
    // approval. Never adopt another run or poll indefinitely after a lost read.
    internal static async Task ReadExactRunStatusAsync(GoalResearchScopeApproval reviewed, Guid runId, bool follow,
        Func<CancellationToken, Task<GoalResearchScheduleDetails?>> read,
        Func<GoalResearchScheduleDetails?, bool> publish,
        Func<bool> ownsReview, Func<CancellationToken, Task> wait, CancellationToken ct)
    {
        if (runId == Guid.Empty) return;
        int maximum = follow ? MaximumWatchReads : 1;
        try
        {
            for (int i = 0; i < maximum; i++)
            {
                if (ct.IsCancellationRequested || !ownsReview()) return;
                var observed = await read(ct);
                if (ct.IsCancellationRequested || !ownsReview()) return;
                if (!MatchesReviewedApproval(reviewed, observed?.Overview)) observed = null;
                if (!publish(observed) || i + 1 == maximum || ct.IsCancellationRequested || !ownsReview()) return;
                if (ObserveRun(reviewed.Revision, runId, observed?.Overview)
                    is not (RunObservation.Active or RunObservation.Parked or RunObservation.ParkedWhilePaused or RunObservation.StopPending))
                    return;
                await wait(ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    /// <summary>One UI-thread-owned status read. Retiring a read is synchronous;
    /// its cancellation notifications belong to the old task, not the Stop button.</summary>
    internal sealed class RunReviewReadLane
    {
        private Lease? _active;
        private bool _stopAdmitted;

        internal sealed class Lease(RunReviewReadLane owner, bool follow, CancellationToken lifetime, TimeSpan budget) : IAsyncDisposable
        {
            private readonly CancellationTokenSource _source = Create(lifetime, budget);
            private Task? _cancellation;
            internal bool Follow { get; } = follow;
            internal CancellationToken Token => _source.Token;
            internal bool IsCurrent => ReferenceEquals(owner._active, this);

            private static CancellationTokenSource Create(CancellationToken lifetime, TimeSpan budget)
            {
                var source = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
                source.CancelAfter(budget);
                return source;
            }

            internal void Cancel() => _cancellation = _source.CancelAsync();

            public async ValueTask DisposeAsync()
            {
                if (IsCurrent) owner._active = null;
                try { if (_cancellation is { } cancellation) await cancellation; }
                catch (AggregateException) { /* A retired read can no longer publish. */ }
                finally { _source.Dispose(); }
            }
        }

        internal Lease? Begin(bool follow, CancellationToken lifetime, TimeSpan budget) =>
            _active is null && !lifetime.IsCancellationRequested ? _active = new(this, follow, lifetime, budget) : null;

        internal bool CancelWatch() => _active is { Follow: true } && Retire();

        internal bool TryAdmitStop(bool currentPeer, bool alreadyAttempted, string revision, Guid runId,
            GoalResearchScheduleOverview? lastAttested, bool ended)
        {
            if (_stopAdmitted || !currentPeer || alreadyAttempted || !MayRequestStop(revision, runId, lastAttested, ended))
                return false;
            _stopAdmitted = true;
            Retire();
            return true;
        }

        private bool Retire()
        {
            if (_active is not { } read) return false;
            _active = null;
            read.Cancel();
            return true;
        }
    }

    private static RunObservation ObserveRun(string revision, Guid runId, GoalResearchScheduleOverview? observed)
    {
        if (runId == Guid.Empty || observed is null || !MatchesAvailableRevision(revision, observed))
            return RunObservation.Unknown;
        if (observed.Running && observed.ActiveRunId == runId && observed.LastSettledRunId != runId)
            return observed.StopRequested ? RunObservation.StopPending
                : !observed.WaitingToResume ? RunObservation.Active
                : observed.Enabled ? RunObservation.Parked : RunObservation.ParkedWhilePaused;
        return !observed.Running && !observed.WaitingToResume && !observed.StopRequested
            && observed.ActiveRunId is null && observed.LastSettledRunId == runId
            ? RunObservation.Ended : RunObservation.Unknown;
    }

    // Stop is durable for one exact claim. An incoherent or older later read
    // must not let the same dialog offer a second Stop or forget the observation.
    internal static bool RetainStopEvidence(bool previouslyObservedOrAttempted, string revision, Guid runId,
        GoalResearchScheduleOverview? observed) =>
        previouslyObservedOrAttempted || ObserveRun(revision, runId, observed) == RunObservation.StopPending;

    internal static bool RetainEndedEvidence(bool previouslyEnded, string revision, Guid runId,
        GoalResearchScheduleOverview? observed) =>
        previouslyEnded || ObserveRun(revision, runId, observed) == RunObservation.Ended;

    internal static bool MayRequestStop(string revision, Guid runId, GoalResearchScheduleOverview? observed,
        bool previouslyEnded = false) =>
        !previouslyEnded && ObserveRun(revision, runId, observed) is
            RunObservation.Active or RunObservation.Parked or RunObservation.ParkedWhilePaused;

    internal static string PresentParkedSchedule(GoalResearchScheduleOverview overview, bool italian)
    {
        string Text(string en, string it) => italian ? it : en;
        return ObserveRun(overview.Approval?.Revision ?? string.Empty, overview.ActiveRunId ?? Guid.Empty, overview) switch
        {
            RunObservation.Parked => Text("Waiting for the PC to resume", "In attesa che il PC possa riprendere"),
            RunObservation.ParkedWhilePaused => Text("Schedule paused; enable it before this run can resume",
                "Pianificazione in pausa; riattivala perché questa esecuzione possa riprendere"),
            RunObservation.StopPending => Text("Stop requested", "Arresto richiesto"),
            _ => Text("Run status unavailable", "Stato dell’esecuzione non disponibile")
        };
    }

    internal static string PresentStopObservation(string revision, Guid runId, GoalResearchScheduleOverview? observed, bool italian) =>
        PresentRunObservation(revision, runId, observed, italian, afterStop: true);

    internal static string PresentRunObservation(string revision, Guid runId, GoalResearchScheduleOverview? observed,
        bool italian, bool afterStop = false, bool exactResultShown = false, bool previouslyEnded = false)
    {
        string Text(string en, string it) => italian ? it : en;
        var state = ObserveRun(revision, runId, observed);
        // Preserve only the last verified terminal state, not the result or a claim that Stop caused it.
        if (previouslyEnded && state != RunObservation.Ended)
            return Text("This run was previously confirmed to have ended. The latest status could not be confirmed.",
                "Era già stato confermato che questa esecuzione era terminata. Non è stato possibile confermare lo stato più recente.");
        string label = state switch
        {
            RunObservation.StopPending => Text("Stop is pending for this run.", "Lo stop di questa esecuzione è in attesa."),
            RunObservation.Parked => afterStop
                ? Text("This run is waiting to resume; Stop is not confirmed.", "Questa esecuzione è in attesa di riprendere; stop non confermato.")
                : Text("This run is waiting to resume.", "Questa esecuzione è in attesa di riprendere."),
            RunObservation.ParkedWhilePaused => afterStop
                ? Text("This run is waiting while the schedule is paused. Stop is not confirmed.",
                    "Questa esecuzione è in attesa perché la pianificazione è in pausa. Stop non confermato.")
                : Text("This run is waiting while the schedule is paused. Enable the schedule before it can resume.",
                    "Questa esecuzione è in attesa perché la pianificazione è in pausa. Riattiva la pianificazione perché possa riprendere."),
            RunObservation.Active => afterStop
                ? Text("This run is still active; Stop is not confirmed.", "Questa esecuzione è ancora attiva; stop non confermato.")
                : Text("This run is active.", "Questa esecuzione è attiva."),
            RunObservation.Ended => afterStop
                ? Text("This run has ended. The recorded state does not establish that Stop caused it.",
                    "Questa esecuzione è terminata. Lo stato registrato non dimostra che lo stop ne sia stato la causa.")
                : exactResultShown
                    ? Text("This run has ended. Its recorded outcome is shown below.",
                        "Questa esecuzione è terminata. L’esito registrato è riportato sotto.")
                    : Text("This run has ended. Reopen this schedule to see its recorded result.",
                        "Questa esecuzione è terminata. Riapri la pianificazione per vedere l’esito registrato."),
            _ => Text("The outcome of this exact run could not be confirmed.",
                "Non è stato possibile confermare l’esito di questa esecuzione.")
        };
        if (afterStop || state is not (RunObservation.Active or RunObservation.Parked or RunObservation.ParkedWhilePaused)) return label;
        string? checkpoint = observed?.LastCompletedCheckpoint switch
        {
            GoalResearchCheckpointNames.SourcesSaved => Text("Sources saved for this run.", "Fonti salvate per questa esecuzione."),
            GoalResearchCheckpointNames.EvidenceSelected => Text("Evidence selected and saved.", "Evidenze selezionate e salvate."),
            GoalResearchCheckpointNames.TextDraftSaved when observed.LocalDraft => Text(
                "Draft text saved for this run; the result is not yet available.",
                "Testo della bozza salvato per questa esecuzione; il risultato non è ancora disponibile."),
            GoalResearchCheckpointNames.PrintableDraftSaved => Text("Design text saved; printable files not yet available.",
                "Testo del progetto salvato; file stampabili non ancora disponibili."),
            _ => null
        };
        return checkpoint is null ? label : label + " " + checkpoint;
    }

    internal readonly record struct ExactRunResult(string Summary, GoalResearchSavedCollection? Collection = null,
        GoalResearchSavedDraft? Draft = null, bool Historical = false);

    internal static bool HasReviewableSavedSources(GoalResearchSavedCollection collection, GoalResearchScope scope,
        bool allowEmpty = false) =>
        collection.RunId != Guid.Empty && scope.MaxPages is >= 1 and <= 6
        && collection.Result?.Pages is { Count: <= 6 } pages && (allowEmpty || pages.Count > 0)
        && pages.Count <= scope.MaxPages && pages.All(page => page is not null
            && IsExactApprovedSourceAddress(page.Url, scope.ApprovedHosts));

    internal static GoalResearchSavedDraft? ReviewSavedDraft(GoalResearchSavedDraft? draft,
        GoalResearchSavedCollection collection, GoalResearchScope scope)
    {
        if (draft is null || draft.RunId != collection.RunId || !HasReviewableSavedSources(collection, scope, allowEmpty: true))
            return null;
        if (draft.Outcome is "no_evidence" or "model_unavailable" or "rejected") return draft;
        if (draft.Outcome != "ready" || draft.Evidence is not { Count: > 0 and <= 12 } evidence
            || draft.Ideas is not { Count: > 0 and <= 10 } ideas
            || evidence.Any(citation => ReadCitedSource(collection, citation) is null)
            || ideas.Any(idea => idea?.EvidenceIds is not { Count: > 0 and <= 4 } ids
                || ids.Any(id => id < 1 || id > evidence.Count) || ids.Distinct().Count() != ids.Count))
            return null;
        return draft;
    }

    internal readonly record struct SettledOpening(Guid RunId, ExactRunResult Result);

    // Reopen only the terminal receipt in the already-loaded owner details.
    // The collection can outlive a later run and is never the run identifier.
    internal static SettledOpening? PresentSettledOpening(GoalResearchScopeApproval reviewed,
        GoalResearchScheduleDetails? observed, bool italian)
    {
        if (observed?.Overview is not { Running: false, WaitingToResume: false, StopRequested: false,
                ActiveRunId: null, LastSettledRunId: { } settled, LastOutcome: "interrupted" or "failed" or "collected" or "draft_ready" }
            || settled == Guid.Empty || !MatchesReviewedApproval(reviewed, observed.Overview))
            return null;
        return PresentExactRunResult(reviewed, settled, observed, italian) is { Historical: false } result
            ? new SettledOpening(settled, result) : null;
    }

    internal static ExactRunResult? PresentExactRunResult(GoalResearchScopeApproval reviewed, Guid runId,
        GoalResearchScheduleDetails? observed, bool italian)
    {
        string Text(string en, string it) => italian ? it : en;
        if (observed?.Overview is not { } overview || !MatchesReviewedApproval(reviewed, overview)
            || runId == Guid.Empty) return null;
        GoalResearchScope scope = reviewed.Scope;

        // A new claim clears LastSettledRun and LastOutcome but keeps the
        // previous saved collection. That durable receipt names only the
        // watched run; the newer claim's checkpoints and Stop are unrelated.
        if (overview is { Running: true, ActiveRunId: { } active, LastSettledRunId: null, LastOutcome: null }
            && active != Guid.Empty && active != runId && observed.LastCollection is { } saved
            && saved.RunId == runId && HasReviewableSavedSources(saved, scope))
        {
            var historicalDraft = overview.LocalDraft
                && ReviewSavedDraft(observed.OwnerDraft?.LastDraft, saved, scope) is { Outcome: "ready" } previousDraft
                    ? previousDraft : null;
            return new(Text(
                "Saved evidence from the exact earlier run. A different run is now current; this review does not follow it or establish what caused the earlier run to end.",
                "Evidenze salvate di quella specifica esecuzione precedente. Un’altra esecuzione è ora quella corrente: questa revisione non la segue né stabilisce perché la precedente sia terminata."),
                saved, historicalDraft, Historical: true);
        }
        if (ObserveRun(reviewed.Revision, runId, overview) != RunObservation.Ended) return null;

        switch (overview.LastOutcome)
        {
            case "interrupted":
                return new(Text("Recorded result: this run was interrupted. No completed output is shown.",
                    "Esito registrato: l’esecuzione è stata interrotta. Nessun risultato completo viene mostrato."));
            case "failed":
                // Core records a failed draft with its exact collection, even when no page qualified.
                // Keep the reason, not the failed draft; never borrow sources from another run.
                if (overview.LocalDraft && observed.LastCollection is { } failedCollection
                    && failedCollection.RunId == runId && HasReviewableSavedSources(failedCollection, scope, allowEmpty: true)
                    && observed.OwnerDraft?.LastDraft is { Evidence: null, Ideas: null } failedDraft
                    && failedDraft.RunId == runId)
                {
                    string? failure = failedDraft.Outcome switch
                    {
                        "no_evidence" => Text("Recorded result: not enough eligible saved evidence for a draft. This does not show that no relevant sources exist.",
                            "Esito registrato: non ci sono abbastanza evidenze salvate idonee per una bozza. Questo non dimostra che non esistano fonti pertinenti."),
                        "model_unavailable" => Text("Recorded result: the local model did not return usable output for a draft.",
                            "Esito registrato: il modello locale non ha restituito un risultato utilizzabile per la bozza."),
                        "rejected" => Text("Recorded result: the draft was rejected because the model output did not match the evidence format.",
                            "Esito registrato: la bozza è stata scartata perché la risposta del modello non rispettava il formato delle evidenze."),
                        _ => null
                    };
                    if (failure is not null)
                        return new(failure, failedCollection.Result.Pages.Count > 0 ? failedCollection : null);
                }
                return new(Text("Recorded result: this run did not produce a usable result.",
                    "Esito registrato: l’esecuzione non ha prodotto un risultato utilizzabile."));
            case "collected":
            case "draft_ready":
                if (observed.LastCollection is not { } collection || collection.RunId != runId
                    || !HasReviewableSavedSources(collection, scope))
                    return new(Text("This run ended, but its exact saved sources could not be confirmed.",
                        "L’esecuzione è terminata, ma non è stato possibile confermare le sue fonti salvate."));
                if (overview.LastOutcome == "collected")
                    return new(Text("Recorded result: saved sources from this exact run.",
                        "Esito registrato: fonti salvate di questa esecuzione."), collection);

                if (overview.LocalDraft && ReviewSavedDraft(observed.OwnerDraft?.LastDraft, collection, scope) is { Outcome: "ready" } draft)
                    return new(Text("Recorded result: saved sources and a local draft from this exact run.",
                        "Esito registrato: fonti salvate e bozza locale di questa esecuzione."), collection, draft);
                return new(Text("Saved sources are available for this run; its local draft could not be confirmed.",
                    "Le fonti di questa esecuzione sono disponibili; non è stato possibile confermare la sua bozza locale."), collection);
            default:
                return new(Text("This run ended, but no exact saved result could be confirmed.",
                    "L’esecuzione è terminata, ma non è stato possibile confermare un risultato salvato."));
        }
    }

    private static GoalResearchPage? ReadCitedSource(GoalResearchSavedCollection collection,
        GoalResearchDraftQuoteView? citation) =>
        citation is { Quote: { Length: >= 20 and <= 240 } quote }
        && !string.IsNullOrWhiteSpace(quote) && collection.Result?.Pages is { Count: > 0 and <= 6 } pages
        && citation.SourceIndex >= 1 && citation.SourceIndex <= pages.Count
        && pages[citation.SourceIndex - 1] is { Excerpt: { Length: > 0 and <= 2500 } excerpt } source
        && excerpt.Contains(quote, StringComparison.Ordinal) ? source : null;

    internal static string PresentSavedCitation(GoalResearchSavedDraft draft, GoalResearchSavedCollection collection,
        int evidenceId, IReadOnlyList<string>? approvedHosts, bool italian)
    {
        string Text(string en, string it) => italian ? it : en;
        string unmatched = Text("Saved citation could not be matched to this run’s source excerpt.",
            "Impossibile collegare la citazione salvata all’estratto di questa esecuzione.");
        if (draft.Outcome != "ready" || draft.RunId == Guid.Empty || draft.RunId != collection.RunId
            || draft.Evidence is not { Count: > 0 and <= 12 } evidence
            || evidenceId < 1 || evidenceId > evidence.Count || evidence[evidenceId - 1] is not { } citation
            || ReadCitedSource(collection, citation) is not { } source)
            return unmatched;

        string? declared = SavedCitationPublication(source);
        string published = declared is null
            ? Text("Publisher-declared publication date unavailable or ambiguous.",
                "Data di pubblicazione dichiarata dalla fonte non disponibile o ambigua.")
            : Text("Publisher-declared publication (unverified): ", "Pubblicazione dichiarata dalla fonte (non verificata): ")
                + declared;
        string retrieved = source.RetrievedUtc == default
            ? Text("Retrieval time unavailable.", "Data di consultazione non disponibile.")
            : Text("Retrieved (not the publication date): ", "Consultata (non è la data di pubblicazione): ")
                + source.RetrievedUtc.ToUniversalTime().ToString("yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture);
        return Text("Source ", "Fonte ") + citation.SourceIndex + ": " + citation.Quote + "\n" + published + "\n" + retrieved
            + "\n" + PresentSavedSourceAddress(source.Url, approvedHosts, italian);
    }

    // An address is selectable evidence, not a link or a new approval to contact that host.
    internal static string PresentSavedSourceAddress(string? rawUrl, IReadOnlyList<string>? approvedHosts, bool italian) =>
        IsExactApprovedSourceAddress(rawUrl, approvedHosts)
            ? (italian ? "Indirizzo della fonte salvato: " : "Saved source address: ") + rawUrl
            : (italian ? "Indirizzo HTTPS salvato non confermato." : "Saved HTTPS address could not be confirmed.");

    private static bool IsExactApprovedSourceAddress(string? rawUrl, IReadOnlyList<string>? approvedHosts)
    {
        if (rawUrl is not { Length: > 0 and <= 2048 } || approvedHosts is not { Count: > 0 and <= 3 } ||
            rawUrl.Any(c => c is < '!' or > '~' || c is '\\' or '#')
            || !rawUrl.StartsWith("https://", StringComparison.Ordinal)
            || !Uri.TryCreate(rawUrl, UriKind.Absolute, out Uri? uri) || !uri.IsDefaultPort
            || uri.HostNameType != UriHostNameType.Dns || uri.UserInfo.Length != 0
            || !string.Equals(uri.AbsoluteUri, rawUrl, StringComparison.Ordinal))
            return false;

        string host = uri.IdnHost;
        int endOfAuthority = rawUrl.IndexOf('/', "https://".Length);
        // Canonical default-port HTTPS has only the exact host in its authority.
        if (endOfAuthority < 0 || !rawUrl.AsSpan("https://".Length, endOfAuthority - "https://".Length)
                .SequenceEqual(host.AsSpan()) || !IsApprovedHost(host)
            || approvedHosts.Count(value => string.Equals(value, host, StringComparison.Ordinal)) != 1)
            return false;

        return true;
    }

    private static bool IsApprovedHost(string host)
    {
        if (host.Length > 253 || host == "home.arpa" || host.EndsWith(".home.arpa", StringComparison.Ordinal)) return false;
        string[] labels = host.Split('.');
        return labels.Length >= 2 && labels[^1] is not ("localhost" or "local" or "internal")
            && labels[^1].All(char.IsAsciiLetter)
            && labels.All(label => label.Length is >= 1 and <= 63 && label[0] != '-' && label[^1] != '-'
                && label.All(c => char.IsAsciiLetterOrDigit(c) || c == '-'));
    }

    private static string? SavedCitationPublication(GoalResearchPage source)
    {
        if (source.RetrievedUtc == default || source.DeclaredPublication is not { } publication) return null;
        if (publication.Precision == "date" && DateOnly.TryParseExact(publication.Value, "yyyy-MM-dd",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)
            && day.Year >= 1900 && day <= DateOnly.FromDateTime(source.RetrievedUtc.UtcDateTime))
            return day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        if (publication.Precision == "instant" && DateTime.TryParseExact(publication.Value, "O",
                CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var stamp)
            && stamp.Kind == DateTimeKind.Utc && stamp.Year >= 1900 && stamp <= source.RetrievedUtc.UtcDateTime)
            return stamp.ToString("yyyy-MM-dd HH:mm:ss.fffffff 'UTC'", CultureInfo.InvariantCulture);
        return null;
    }

    internal readonly record struct PhoneGrantLines(string Pairing, string DraftPreference);

    internal static PhoneGrantLines PresentPhoneGrant(GoalResearchPhoneGrant grant, RemoteAccessStatus remote, bool italian)
    {
        string Text(string en, string it) => italian ? it : en;
        if (grant.DeviceId is not { Length: > 0 } id)
            return new(Text("No phone grant is saved.", "Nessun accesso dal telefono salvato."),
                Text("No draft sharing is configured.", "Nessuna condivisione delle bozze configurata."));

        PairedDeviceInfo? matching = null;
        bool ambiguous = false;
        foreach (var device in remote.Devices ?? [])
        {
            if (device is null || !string.Equals(device.Id, id, StringComparison.Ordinal)) continue;
            if (matching is not null) { ambiguous = true; break; }
            matching = device;
        }
        string pairing = ambiguous ? Text("Saved phone grant: matching pairing is ambiguous.",
                "Accesso dal telefono salvato: l’associazione corrispondente è ambigua.")
            : matching is null ? Text("Saved phone grant: matching pairing not found.",
                "Accesso dal telefono salvato: associazione corrispondente non trovata.")
            : matching.Expired ? Text("Saved phone grant: matching pairing has expired.",
                "Accesso dal telefono salvato: l’associazione corrispondente è scaduta.")
            : Text("Saved phone grant: matching pairing is listed and not expired.",
                "Accesso dal telefono salvato: l’associazione corrispondente è presente e non è scaduta.");
        if (!ambiguous && matching is { Expired: false } && SafePhoneName(matching.Name))
            pairing += Text(" Recorded name: ", " Nome registrato: ") + matching.Name;
        return new(pairing, grant.SharesDraft
            ? Text("Saved preference: include generated drafts if this grant is usable.",
                "Preferenza salvata: includi le bozze generate se l’accesso è utilizzabile.")
            : Text("Saved preference: do not include generated drafts.",
                "Preferenza salvata: non includere le bozze generate."));
    }

    private static bool SafePhoneName(string? name)
    {
        if (name is not { Length: > 0 and <= 80 } || name != name.Trim()) return false;
        foreach (char character in name)
            if (character is '/' or '\\' or ':' || char.IsControl(character)
                || char.GetUnicodeCategory(character) is UnicodeCategory.Format or UnicodeCategory.LineSeparator
                    or UnicodeCategory.ParagraphSeparator) return false;
        return true;
    }

    internal enum DraftStage { Extraction, Synthesis, Design }

    internal static string PresentDraftRoute(DraftStage stage, string? modelName, GoalResearchStageRouteView? route,
        bool usedStandardFallback, bool italian)
    {
        string Text(string en, string it) => italian ? it : en;
        if (!IsSafeDraftModelName(modelName))
            return Text("Saved model not verified.", "Modello salvato non verificato.");
        string noRoute = Text(" · local routing details not verified", " · instradamento locale non verificato");
        if (route is null)
            return modelName + (usedStandardFallback
                ? Text(" · saved Standard fallback", " · ripiego Standard salvato")
                : string.Empty) + noRoute;
        string? backend = ValidDraftBackend(stage, route, usedStandardFallback);
        if (backend is null)
            return modelName + noRoute;

        string summary = modelName + " · " + ExpectedDraftRole(stage) + " → " + route.ResolvedRole + " · "
            + Text("local runtime ", "runtime locale ") + backend;
        if (usedStandardFallback) summary += Text(" · Standard fallback", " · ripiego Standard");

        if (TryReadLaunchFingerprint(route) is { } scope)
        {
            summary += Text(" · launch ID prefix ", " · prefisso ID di avvio ") + scope[..12];
            if (TryReadModelSha(route) is { } sha)
                summary += Text(" · model SHA-256 prefix at launch ", " · prefisso SHA-256 del modello all’avvio ") + sha[..12];
        }
        return summary;
    }

    // Compare the full recorded model-file digests, not labels, digest prefixes
    // or launch-configuration IDs. A match does not attest runtime weight use.
    internal static string PresentExtractionAndDraftModelFileRelation(GoalResearchSavedDraft draft, bool italian)
    {
        string Text(string en, string it) => italian ? it : en;
        if (draft.Outcome != "ready" || draft.RunId == Guid.Empty
            || !CanCompare(DraftStage.Extraction, draft.ExtractionModel, draft.ExtractionRoute, draft.ExtractionUsedFallback)
            || !CanCompare(DraftStage.Synthesis, draft.SynthesisModel, draft.SynthesisRoute, draft.SynthesisUsedFallback))
            return Text("Extraction and draft: recorded model-file identities cannot be compared.",
                "Estrazione e bozza: non è possibile confrontare le identità registrate dei file modello.");

        bool sameDigest = string.Equals(TryReadModelSha(draft.ExtractionRoute), TryReadModelSha(draft.SynthesisRoute),
            StringComparison.Ordinal);
        return sameDigest
            ? Text("Extraction and draft recorded matching model-file SHA-256 values at launch. This does not verify runtime use.",
                "Estrazione e bozza riportano lo stesso SHA-256 del file modello all’avvio. Questo non verifica l’uso nel runtime.")
            : Text("Extraction and draft recorded different model-file SHA-256 values at launch. This does not verify runtime use.",
                "Estrazione e bozza riportano SHA-256 diversi per i file modello all’avvio. Questo non verifica l’uso nel runtime.");

        static bool CanCompare(DraftStage stage, string? modelName, GoalResearchStageRouteView? route, bool fallback) =>
            IsSafeDraftModelName(modelName) && route is not null && ValidDraftBackend(stage, route, fallback) is not null
            && TryReadLaunchFingerprint(route) is not null && TryReadModelSha(route) is not null;
    }

    private static bool IsSafeDraftModelName(string? modelName)
    {
        if (modelName is not { Length: >= 6 and <= 255 } || modelName != modelName.Trim()
            || !modelName.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase))
            return false;
        ReadOnlySpan<char> remaining = modelName;
        while (!remaining.IsEmpty)
        {
            // A replacement rune would present a different saved identity.
            // Admit real supplementary characters, but never convert malformed UTF-16.
            if (Rune.DecodeFromUtf16(remaining, out Rune character, out int width) != System.Buffers.OperationStatus.Done
                || character.Value is '/' or '\\' or ':' || Rune.IsControl(character)
                || Rune.GetUnicodeCategory(character) is UnicodeCategory.Format or UnicodeCategory.LineSeparator
                    or UnicodeCategory.ParagraphSeparator)
                return false;
            remaining = remaining[width..];
        }

        return true;
    }

    private static string ExpectedDraftRole(DraftStage stage) => stage switch
    {
        DraftStage.Extraction => "standard",
        DraftStage.Synthesis => "reasoning",
        DraftStage.Design => "coding",
        _ => throw new ArgumentOutOfRangeException(nameof(stage))
    };

    private static string? ValidDraftBackend(DraftStage stage, GoalResearchStageRouteView route, bool usedStandardFallback) =>
        route.RequestedRole == ExpectedDraftRole(stage) && route.ResolvedRole is ("standard" or "reasoning" or "coding" or "fast")
            && (!usedStandardFallback || route.ResolvedRole == "standard")
                ? route.RuntimeBackend switch { "text-cuda" => "CUDA", "text-vulkan" => "Vulkan", _ => null } : null;

    private static string? TryReadLaunchFingerprint(GoalResearchStageRouteView? route)
    {
        const string prefix = "ld1-sha256:";
        return route?.LaunchConfigurationFingerprint is { Length: 75 } scope
            && scope.StartsWith(prefix, StringComparison.Ordinal) && IsLowerHex(scope.AsSpan(prefix.Length))
                ? scope[prefix.Length..] : null;
    }

    private static string? TryReadModelSha(GoalResearchStageRouteView? route) =>
        route?.VerifiedAtLaunchModelSha256 is { Length: 64 } sha && IsLowerHex(sha.AsSpan()) ? sha : null;

    private static bool IsLowerHex(ReadOnlySpan<char> value)
    {
        foreach (char digit in value)
            if (digit is not (>= '0' and <= '9') and not (>= 'a' and <= 'f')) return false;
        return true;
    }

    internal static Lines? Present(GoalResearchScheduleDetails details, bool italian, CultureInfo? format = null)
    {
        if (details.LastCollection is not { } saved) return null;

        Guid? latest = details.Overview.LastSettledRunId;
        bool differsFromActive = details.Overview is { Running: true, ActiveRunId: { } active } &&
            active != Guid.Empty && saved.RunId != Guid.Empty && active != saved.RunId;
        string heading = differsFromActive
            ? (italian ? "Fonti conservate da un’esecuzione precedente." : "Sources retained from a previous run.")
            : latest is not { } exact || exact == Guid.Empty || saved.RunId == Guid.Empty
            ? (italian ? "Origine della raccolta di fonti salvata non verificata." : "Saved source collection origin unverified.")
            : exact == saved.RunId
                ? (italian ? "Fonti salvate dall’ultima esecuzione conclusa." : "Saved sources from the latest settled run.")
                : (italian ? "Fonti conservate da un’esecuzione precedente." : "Sources retained from a previous run.");

        string? time = saved.SavedUtc == default ? null
            : (italian ? "Raccolta salvata il: " : "Collection saved: ")
                + saved.SavedUtc.ToLocalTime().ToString("g", format ?? CultureInfo.CurrentCulture);
        return new(heading, time);
    }
}
