using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using PaRuX.Contracts;
using PaRuX.Services;

namespace PaRuX.Views
{
    /// <summary>
    /// Neutral model browsing, with optional task-specific candidates and hardware-fit estimates.
    /// </summary>
    public sealed partial class OnboardingView
    {
        private FirstModelAdvice? _modelAdvice;
        private AiStorageBudgetStatus? _modelBudget;
        private FirstModelRecommendationPresenter.ReviewedSelection? _explicitlySelectedFirstModel;
        private FirstModelRecommendationPresenter.DisplayedHandoff? _displayedFirstModelHandoff;
        private int _firstModelAdviceEpoch;
        private bool _localChatAssignmentOpen;
        private CancellationTokenSource? _firstModelDiscoveryCts;

        /// <summary>Raised when the user picks a model here, carrying the Hugging Face repo id so
        /// the shell can open Model Hub already searching for it.</summary>
        public event Action<string>? FindModelRequested;

        /// <summary>Quantization hint for a candidate explicitly selected by the user.</summary>
        public string? SuggestedQuantHintForHandoff { get; private set; }

        private async Task RefreshFirstModelAdviceAsync()
        {
            if (FirstModelHardwareText == null) return;
            int epoch = ++_firstModelAdviceEpoch;

#if DEBUG
            string? storageFixture = Environment.GetEnvironmentVariable("PARUX_UI_TEST_FIRST_MODEL_STORAGE");
            if (storageFixture is "1" or "zero" or "selection")
            {
                const long gb = 1024L * 1024 * 1024;
                DateTime fixtureObservation = DateTime.UtcNow;
                var model = new RecommendedModel
                {
                    Id = "storage-fixture",
                    Title = "Storage fixture model",
                    HuggingFaceRepoId = "fixture/general",
                    ApproxParams = "7B",
                    QuantHint = "Q4_K_M",
                    EstimatedSizeBytes = 5 * gb,
                    SourceKind = "discovered", RequiredBackend = "text", PublicUngatedVerified = true,
                    ProviderObservedUtc = fixtureObservation, ProviderRevision = new string('a', 40),
                    ProviderFiles = [new() { Path = "fixture-Q4_K_M.gguf", SizeBytes = 5 * gb, Sha256 = new string('b', 64) }],
                    CapabilityIds = new List<string> { ModelCapabilityIds.GeneralChat }
                };
                RecommendedModel codingModel = new()
                {
                    Id = "coding-fixture",
                    Title = "Coding fixture model",
                    Category = "Coding",
                    HuggingFaceRepoId = "fixture/coding",
                    ApproxParams = "14B",
                    QuantHint = "Q4_K_M",
                    EstimatedSizeBytes = 7 * gb,
                    CapabilityIds = new List<string> { ModelCapabilityIds.GeneralChat, ModelCapabilityIds.Coding }
                };
                RecommendedModel uncensoredModel = new()
                {
                    Id = "uncensored-fixture",
                    Title = "Uncensored fixture model",
                    Category = "General chat, uncensored",
                    HuggingFaceRepoId = "fixture/uncensored",
                    ApproxParams = "14B",
                    QuantHint = "Q4_K_M",
                    EstimatedSizeBytes = 7 * gb,
                    CapabilityIds = new List<string> { ModelCapabilityIds.GeneralChat },
                    ContentProfileId = ModelContentProfileIds.Uncensored
                };
                var generalCandidate = new FirstModelCandidate
                {
                    Model = model,
                    Suitability = "FitsOnGpu",
                    Reason = "UI test hardware fit only.",
                    Rank = 3, LicenseStatus = "permissive"
                };
                var codingCandidate = new FirstModelCandidate
                {
                    Model = codingModel,
                    Suitability = "FitsOnGpu",
                    Reason = "UI test candidate; coding quality is unmeasured.",
                    Rank = 2
                };
                var uncensoredCandidate = new FirstModelCandidate
                {
                    Model = uncensoredModel,
                    Suitability = "FitsOnGpu",
                    Reason = "UI test explicit content preference only.",
                    Rank = 1
                };
                FirstModelCandidate? largerGeneralCandidate = null;
                if (storageFixture == "selection")
                {
                    largerGeneralCandidate = new FirstModelCandidate
                    {
                        Model = new RecommendedModel
                        {
                            Id = "larger-general-fixture",
                            Title = "Larger general-chat fixture",
                            ApproxParams = "14B",
                            QuantHint = "Q4_K_M",
                            EstimatedSizeBytes = 7 * gb,
                            CapabilityIds = new List<string> { ModelCapabilityIds.GeneralChat }
                        },
                        Suitability = "FitsOnGpu",
                        Reason = "UI test larger general-chat candidate; task quality is unmeasured.",
                        Rank = 4
                    };
                }
                var candidates = new List<FirstModelCandidate> { generalCandidate, codingCandidate, uncensoredCandidate };
                if (largerGeneralCandidate != null) candidates.Add(largerGeneralCandidate);
                _modelAdvice = new FirstModelAdvice
                {
                    HardwareSummary = "UI test hardware fixture",
                    Headline = "UI test general-chat starter candidate",
                    RecommendedId = model.Id,
                    CatalogFreshness = "live", DiscoveryLastSuccessUtc = fixtureObservation,
                    Candidates = candidates,
                    CapabilityGroups = CreateFirstModelCapabilityFixture(generalCandidate, codingCandidate,
                        uncensoredCandidate, largerGeneralCandidate)
                };
                _modelBudget = new AiStorageBudgetStatus
                {
                    UsedBytes = 577 * gb,
                    LimitBytes = 700 * gb,
                    QuotaHeadroomBytes = storageFixture == "zero" ? 0 : 123 * gb,
                    DestinationFreeBytes = storageFixture switch
                    {
                        "zero" => 0,
                        "selection" => 6 * gb,
                        _ => 456 * gb
                    }
                };
                ApplyFirstModelAdvice(_modelAdvice);
                ApplyFirstModelStorage(_modelBudget);
                return;
            }
#endif

            ResetFirstModelAdvicePresentation();
            FirstModelHardwareText.Text = T("Checking this PC’s hardware…", "Verifica dell’hardware di questo PC…");

            try
            {
                FirstModelAdvice advice = await ModelDownloadClient.Current.GetAdviceForThisPcAsync(CancellationToken.None);
                if (epoch != _firstModelAdviceEpoch) return;
                _modelAdvice = advice;
                // The recommendation is independently useful. Do not make it wait for a second
                // Core request which can be slow while walking managed storage directories.
                ApplyFirstModelAdvice(advice);
            }
            catch (Exception ex)
            {
                if (epoch != _firstModelAdviceEpoch) return;
                Log.Write("RefreshFirstModelAdviceAsync failed: " + ex.Message);
                ResetFirstModelAdvicePresentation();
                FirstModelHardwareText.Text =
                    T("PaRuX couldn't read this machine's hardware, so it can't suggest a model yet. ", "PaRuX non è riuscito a leggere l'hardware di questa macchina, quindi per ora non può suggerire un modello. ")
                    + T("You can still choose one in Model Hub.", "Puoi comunque sceglierne uno nel Model Hub.");
            }

            try
            {
                AiStorageBudgetStatus budget = await ModelDownloadClient.Current.GetBudgetAsync(CancellationToken.None);
                if (epoch != _firstModelAdviceEpoch) return;
                _modelBudget = budget;
            }
            catch (Exception ex)
            {
                if (epoch != _firstModelAdviceEpoch) return;
                Log.Write("RefreshFirstModelStorageAsync failed: " + ex.Message);
            }

            ApplyFirstModelStorage(_modelBudget);
        }

        private void ResetFirstModelAdvicePresentation()
        {
            _modelAdvice = null;
            _displayedFirstModelHandoff = new(null, null, CorporateMode.IsActive, DateTime.UtcNow);
            _modelBudget = null;
            FirstModelHeadlineText.Visibility = Visibility.Collapsed;
            FirstModelDetailText.Visibility = Visibility.Collapsed;
            FirstModelDiscoveryText.Visibility = Visibility.Collapsed;
            FirstModelDiscoveryButton.Visibility = Visibility.Collapsed;
            if (FirstModelStatusText != null) FirstModelStatusText.Visibility = Visibility.Collapsed;
            if (FirstModelInstallButton != null)
                FirstModelInstallButton.Content = T("Browse models in Model Hub", "Sfoglia i modelli nel Model Hub");
            ShowFirstModelActions(installable: true);
            ApplyFirstModelStorage(null);
        }

        /// <summary>Uses the Core's authoritative bundled-model decision carried in the advice;
        /// no advice or no confirmation means "not included".</summary>
        internal static bool HasBundledStandardPortableStarter(FirstModelAdvice? advice) =>
            FirstModelRecommendationPresenter.HasPortableStarter(advice, CorporateMode.IsActive);

        private void ApplyFirstModelAdvice(FirstModelAdvice advice)
        {
            FirstModelHardwareText.Text = advice.HardwareSummary;
            bool showDiscovery = !CorporateMode.IsActive && !HasBundledStandardPortableStarter(advice);
            FirstModelDiscoveryText.Visibility = showDiscovery ? Visibility.Visible : Visibility.Collapsed;
            FirstModelDiscoveryButton.Visibility = showDiscovery && !advice.OfflineMode ? Visibility.Visible : Visibility.Collapsed;
            FirstModelDiscoveryButton.IsEnabled = _firstModelDiscoveryCts == null;
            if (showDiscovery)
                FirstModelDiscoveryText.Text = DiscoverySummary(advice);
            if (HasBundledStandardPortableStarter(advice))
            {
                var portableHandoff = new FirstModelRecommendationPresenter.DisplayedHandoff(
                    advice, null, CorporateMode.IsActive, DateTime.UtcNow);
                _displayedFirstModelHandoff = portableHandoff;
                bool reviewRuntime = portableHandoff.Action == FirstModelRecommendationPresenter.FirstModelHandoff.PortableRuntimeComponents;
                // The pinned GGUF and exact portable CPU executable are separate observations.
                // Neither proves that the current text runtime or this model can answer.
                FirstModelHeadlineText.Text =
                    T("A local starter model is included. No model download is needed.", "È incluso un modello di partenza locale. Non serve scaricare un modello.");
                FirstModelHeadlineText.Visibility = Visibility.Visible;
                FirstModelDetailText.Text = reviewRuntime
                    ? T("The bundled CPU engine could not be confirmed. Review runtime components before verifying local Chat.",
                        "Non è stato possibile confermare il motore CPU incluso. Controlla i componenti del runtime prima di verificare la Chat locale.")
                    : T("The bundled CPU executable is present. Use Verify local Chat to confirm that the engine answers.",
                        "L’eseguibile CPU incluso è presente. Usa Verifica la Chat locale per confermare che il motore risponda.");
                FirstModelDetailText.Visibility = Visibility.Visible;
                if (FirstModelInstallButton != null && reviewRuntime)
                    FirstModelInstallButton.Content = T("Review runtime components", "Controlla i componenti del runtime");
                ShowFirstModelActions(installable: reviewRuntime);
                ApplyFirstModelStorage(_modelBudget);
                return;
            }

            // Keep a still-listed manual choice. An automatic starter always comes from
            // this advice snapshot; if no model qualifies, leave the choice empty.
            var (selected, isExplicit) = FirstModelRecommendationPresenter.ResolveReviewedSelection(advice, _explicitlySelectedFirstModel);
            if (!isExplicit) _explicitlySelectedFirstModel = null;
            bool selectedIsRecommended = selected != null && !isExplicit;
            var handoff = new FirstModelRecommendationPresenter.DisplayedHandoff(advice, selected, CorporateMode.IsActive, DateTime.UtcNow);
            _displayedFirstModelHandoff = handoff;
            bool localPicker = handoff.Action == FirstModelRecommendationPresenter.FirstModelHandoff.LocalPicker;
            FirstModelHeadlineText.Text = selected == null
                ? localPicker
                    ? T("Browse models stored on this PC.", "Sfoglia i modelli presenti su questo PC.")
                    : T("Choose a compatible chat model in Model Hub.", "Scegli un modello di chat compatibile nel Model Hub.")
                : advice.OfflineMode && !selected.IsInstalled
                ? T("Saved catalogue option (not installed): ", "Opzione del catalogo salvato (non installata): ") + selected.Model.Title
                : selectedIsRecommended
                ? FirstModelRecommendationPresenter.Headline(selected, advice, UiText.IsItalian)
                : T("Selected model: ", "Modello selezionato: ") + selected.Model.Title + ". "
                  + (selected.IsInstalled ? FirstModelRecommendationPresenter.Reason(selected, advice, UiText.IsItalian) : selected.Reason)
                  + T(" This is a fit estimate, not a task-quality winner; coding, vision, image and video tasks may use different models.", " È una stima di compatibilità, non il vincitore per qualità; programmazione, visione, immagini e video possono usare modelli diversi.");
            FirstModelHeadlineText.Visibility = Visibility.Visible;

            if (selected != null)
            {
                FirstModelDetailText.Text = string.Join("  ·  ", new[]
                {
                    selected.Model.ApproxParams + T(" parameters", " parametri"),
                    selected.Model.QuantHint,
                    selected.IsInstalled ? string.Empty : T("About ", "Circa ") + Gigabytes(selected.Model.EstimatedSizeBytes) + T(" download; the selected file may differ", " di download; il file selezionato può differire"),
                    ModelDiscoverPolicy.ConfidenceLabel(selected.EstimateConfidence, UiText.IsItalian),
                    selected.HasComparableBenchmark && selected.MeasuredTokensPerSecond is double tps
                        ? $"{tps:0.1} tok/s " + T("measured", "misurati")
                        : T("No comparable speed verified", "Nessuna velocità comparabile verificata")
                }.Where(part => !string.IsNullOrWhiteSpace(part)));
                if (selected.IsInstalled)
                    FirstModelDetailText.Text += "\n" + FirstModelRecommendationPresenter.InstalledChatGuidance(UiText.IsItalian);
                else if (!advice.OfflineMode && handoff.Action == FirstModelRecommendationPresenter.FirstModelHandoff.Browse)
                    FirstModelDetailText.Text += "\n" + T("Setup cannot confirm this file as a current fit with a permissive licence. Open Model Hub to browse without a preselected file.",
                        "La configurazione non può confermare che questo file sia adatto e abbia una licenza permissiva. Apri il Centro modelli senza un file preselezionato.");
                FirstModelDetailText.Visibility = Visibility.Visible;
                if (FirstModelInstallButton != null)
                    FirstModelInstallButton.Content = localPicker
                        ? T("Choose a local Chat model", "Scegli un modello locale per Chat")
                        : handoff.Action == FirstModelRecommendationPresenter.FirstModelHandoff.ReviewedCatalogueFile
                            ? selectedIsRecommended
                                ? T("Review the recommended model in Model Hub", "Esamina il modello consigliato nel Model Hub")
                                : T("Open selected model in Model Hub", "Apri il modello selezionato nel Model Hub")
                            : T("Browse models in Model Hub", "Sfoglia i modelli nel Model Hub");
            }
            else
            {
                string? explanation = FirstModelRecommendationPresenter.NoRecommendationReason(advice, UiText.IsItalian);
                FirstModelDetailText.Text = explanation ?? string.Empty;
                FirstModelDetailText.Visibility = explanation is null ? Visibility.Collapsed : Visibility.Visible;
                if (FirstModelInstallButton != null)
                    FirstModelInstallButton.Content = localPicker
                        ? T("Choose a local Chat model", "Scegli un modello locale per Chat")
                        : T("Browse models in Model Hub", "Sfoglia i modelli nel Model Hub");
            }

            ShowFirstModelActions(installable: true);
            ApplyFirstModelStorage(_modelBudget);
            RenderBundledOverview(BundledRuntimeOverviewPresenter.BuildOverview(_lastComponents, _modelAdvice));
        }

        private void ApplyFirstModelStorage(AiStorageBudgetStatus? budget)
        {
            if (FirstModelStorageText == null) return;
            FirstModelCandidate? selected =
                FirstModelRecommendationPresenter.ResolveReviewedSelection(_modelAdvice, _explicitlySelectedFirstModel).Candidate;
            if (selected?.IsInstalled == true && !HasBundledStandardPortableStarter(_modelAdvice))
            {
                FirstModelStorageText.Visibility = Visibility.Collapsed;
                return;
            }
            FirstModelStorageText.Visibility = Visibility.Visible;
            if (budget == null)
            {
                FirstModelStorageText.Text =
                    T("PaRuX quota headroom and model-destination free space are unavailable. ", "Margine di quota di PaRuX e spazio libero nella destinazione dei modelli non disponibili. ")
                    + T("No storage is reserved by this estimate.", "Questa stima non riserva spazio di archiviazione.");
                return;
            }

            string quota = budget.QuotaHeadroomBytes is long headroom
                ? T("PaRuX AI quota headroom: ", "Margine di quota IA di PaRuX: ") + StorageGigabytes(headroom) + T(" of ", " su ") + StorageGigabytes(budget.LimitBytes)
                + T(" (shared across managed AI storage).", " (condiviso da tutto lo spazio IA gestito).")
                : T("PaRuX AI quota headroom: unavailable.", "Margine di quota IA di PaRuX: non disponibile.");
            string destination = budget.DestinationFreeBytes is long freeBytes
                ? T("Free space on the model destination volume: ", "Spazio libero sul disco dei modelli: ") + StorageGigabytes(freeBytes) + "."
                : T("Free space on the model destination volume: unavailable.", "Spazio libero sul disco dei modelli: non disponibile.");
            FirstModelStorageText.Text = quota + "\n" + destination
                + T("\nThese are current snapshots, not reservations; the exact model file may differ from the estimate.", "\nSono istantanee attuali, non prenotazioni; il file esatto del modello può differire dalla stima.");

            if (selected != null && budget.DestinationFreeBytes is long available
                && selected.Model.EstimatedSizeBytes > 0 && available < selected.Model.EstimatedSizeBytes)
            {
                FirstModelStorageText.Text += T(" Available volume space is below the approximate selected download size.", " Lo spazio libero sul disco è inferiore alla dimensione approssimativa del download scelto.");
            }
        }

        private void ShowFirstModelActions(bool installable)
        {
            if (FirstModelActions != null) FirstModelActions.Visibility = Visibility.Visible;
            if (FirstModelInstallButton != null)
                FirstModelInstallButton.Visibility = installable ? Visibility.Visible : Visibility.Collapsed;
            if (FirstModelOtherButton != null)
                FirstModelOtherButton.Visibility = _modelAdvice == null ? Visibility.Collapsed : Visibility.Visible;
        }

        private async Task ShowLocalChatAssignmentAsync()
        {
            if (_localChatAssignmentOpen || !IsLoaded || XamlRoot is not { } root || _modelAdvice is not { } advice) return;
            int epoch = _firstModelAdviceEpoch;
            bool corporate = CorporateMode.IsActive;
            bool offlineBrowse = advice.OfflineMode && !corporate;

            bool OwnsPicker() => IsLoaded && _modelDownloadViewLoaded && ReferenceEquals(XamlRoot, root)
                && epoch == _firstModelAdviceEpoch && ReferenceEquals(_modelAdvice, advice)
                && CorporateMode.IsActive == corporate
                && FirstModelRecommendationPresenter.UseLocalChatPicker(advice,
                    FirstModelRecommendationPresenter.ResolveReviewedSelection(advice, _explicitlySelectedFirstModel).Candidate, corporate);

            void Report(string english, string italian)
            {
                if (!OwnsPicker() || FirstModelStatusText is null) return;
                FirstModelStatusText.Text = T(english, italian);
                FirstModelStatusText.Visibility = Visibility.Visible;
            }

            if (!OwnsPicker()) return;
            _localChatAssignmentOpen = true;
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                List<ManagedModelInfo> inventory;
                if (offlineBrowse)
                {
                    // Do not open a provider or start/reconnect Core to browse offline.
                    if (PaRuXServerController.TryReadReviewedCoreIdentity() is not { } peer)
                    {
                        Report("Local models are unavailable because Core is not running or cannot be confirmed. Check Runtime Manager and try again.",
                            "I modelli locali non sono disponibili perché Core non è in esecuzione o non può essere confermato. Controlla il Gestore runtime e riprova.");
                        return;
                    }
                    inventory = await ModelDownloadClient.Current.ReadReviewedManagedModelsAsync(peer, timeout.Token);
                    if (!OwnsPicker()) return;
                    if (PaRuXServerController.TryReadReviewedCoreIdentity() != peer)
                    {
                        Report("The local inventory changed while opening the picker. Try again.",
                            "L’inventario locale è cambiato durante l’apertura. Riprova.");
                        return;
                    }
                }
                else
                    inventory = await ModelDownloadClient.Current.ListManagedModelsAsync(timeout.Token);

                if (!OwnsPicker()) return;
                var dialog = new ContentDialog
                {
                    Title = T("Choose a local Chat model", "Scegli un modello locale per Chat"),
                    Content = new ScrollViewer
                    {
                        MaxHeight = 360,
                        VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                        Content = RoleProfilePanel.CreateChatAssignmentPicker(inventory)
                    },
                    CloseButtonText = T("Done", "Fine"),
                    XamlRoot = root
                };
                AutomationProperties.SetAutomationId(dialog, "Setup_LocalChatAssignment_Dialog");
                await dialog.ShowAsync();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Report("Could not open the local model picker.", "Impossibile aprire la scelta del modello locale.");
            }
            finally { _localChatAssignmentOpen = false; }
        }

        private static string DiscoverySummary(FirstModelAdvice advice)
        {
            DateTime utcNow = DateTime.UtcNow;
            return advice.OfflineMode
                ? T("Offline. ", "Offline. ") + FirstModelRecommendationPresenter.OfflineDiscoveryDate(advice, UiText.IsItalian, utcNow)
                : FirstModelRecommendationPresenter.SavedDiscoveryDate(advice, UiText.IsItalian, utcNow)
                    ?? T("No verified discovery date. Refresh to check public model metadata; it does not download weights.",
                        "Nessuna data verificata per la ricerca. Aggiorna per consultare i metadati pubblici senza scaricare i pesi.");
        }

        private async void FirstModelDiscovery_Click(object sender, RoutedEventArgs e)
        {
            if (_modelAdvice?.OfflineMode != false || _firstModelDiscoveryCts != null
                || CorporateMode.IsActive || HasBundledStandardPortableStarter(_modelAdvice)) return;
            using var cts = new CancellationTokenSource();
            _firstModelDiscoveryCts = cts;
            FirstModelDiscoveryButton.IsEnabled = false;
            FirstModelDiscoveryText.Text = T("Checking public model metadata…", "Verifica dei metadati pubblici dei modelli…");
            string? outcome = null;
            try
            {
                ModelDiscoveryRefreshResult result = await ModelDownloadClient.Current.RefreshDiscoveryAsync(cts.Token);
                outcome = result.Outcome switch
                {
                    "refreshed" when result.IncompleteRepositoryCohorts is { Count: > 0 }
                        || result.ReasonCode is "catalogue_feeds_unavailable" or
                            "catalogue_capacity_limited" or "catalogue_feeds_and_capacity_limited" or "catalogue_repository_checks_incomplete"
                        => T("Only part of public discovery was refreshed. ", "La ricerca pubblica è stata aggiornata solo in parte. "),
                    "refreshed" => null,
                    "cooldown" => T("Checked recently; no new request was made. ", "Già verificato di recente; nessuna nuova richiesta. "),
                    "offline" or "cancelled_internet_off"
                        => T("No new online metadata confirmed. ", "Nessun nuovo metadato online confermato. "),
                    "skipped" when result.ReasonCode == "gaming_active"
                        => T("Discovery paused during Gaming. ", "Ricerca sospesa durante il Gaming. "),
                    "failed" when result.ErrorCode == "observation_clock_unconfirmed"
                        => T("Check time not confirmed; check this PC’s clock. ", "Orario della verifica non confermato: controlla l’orologio del PC. "),
                    _ => T("Discovery did not complete. ", "Ricerca non completata. ")
                };
                if (!cts.IsCancellationRequested)
                    await RefreshFirstModelAdviceAsync();
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
            catch (Exception ex)
            {
                Log.Write("First model public discovery failed: " + ex.GetType().Name);
                outcome = T("Could not refresh model discovery. ", "Impossibile aggiornare la ricerca modelli. ");
            }
            finally
            {
                _firstModelDiscoveryCts = null;
                if (_modelDownloadViewLoaded && !cts.IsCancellationRequested)
                {
                    FirstModelDiscoveryButton.IsEnabled = _modelAdvice?.OfflineMode == false;
                    if (outcome != null && _modelAdvice is { } advice)
                        FirstModelDiscoveryText.Text = outcome + DiscoverySummary(advice);
                }
            }
        }

        private async void FirstModelInstall_Click(object sender, RoutedEventArgs e)
        {
            if (!IsLoaded || !_modelDownloadViewLoaded || XamlRoot is null) return;
            FirstModelCandidate? best =
                FirstModelRecommendationPresenter.ResolveReviewedSelection(_modelAdvice, _explicitlySelectedFirstModel).Candidate;
            if (_displayedFirstModelHandoff is not { } shown
                || !shown.Matches(_modelAdvice, best, CorporateMode.IsActive, DateTime.UtcNow))
            {
                SuggestedQuantHintForHandoff = null;
                if (_modelAdvice is { } current) ApplyFirstModelAdvice(current);
                if (FirstModelStatusText != null)
                {
                    FirstModelStatusText.Text = T("The displayed choice changed or expired. Review the current options before continuing.",
                        "La scelta mostrata è cambiata o scaduta. Rivedi le opzioni attuali prima di continuare.");
                    FirstModelStatusText.Visibility = Visibility.Visible;
                }
                return;
            }
            if (shown.Action == FirstModelRecommendationPresenter.FirstModelHandoff.PortableRuntimeComponents)
            {
                SuggestedQuantHintForHandoff = null;
                if (RuntimeComponentsRefreshButton is { IsLoaded: true, IsEnabled: true } components
                    && ReferenceEquals(components.XamlRoot, XamlRoot))
                {
                    components.StartBringIntoView();
                    components.Focus(FocusState.Programmatic);
                }
                return;
            }

            if (shown.Action == FirstModelRecommendationPresenter.FirstModelHandoff.PortableVerifyOnly)
                return;

            if (shown.Action == FirstModelRecommendationPresenter.FirstModelHandoff.LocalPicker)
            {
                // An offline hint never identifies a file to assign or a provider to open.
                SuggestedQuantHintForHandoff = null;
                await ShowLocalChatAssignmentAsync();
                return;
            }

            if (shown.Action != FirstModelRecommendationPresenter.FirstModelHandoff.ReviewedCatalogueFile || best is null)
            {
                SuggestedQuantHintForHandoff = null;
                FindModelRequested?.Invoke(string.Empty);
                return;
            }

            string repoId = best.Model.HuggingFaceRepoId;
            if (!_stateMachine.TryHandoffToModelHub(repoId))
            {
                if (FirstModelStatusText != null)
                {
                    FirstModelStatusText.Text =
                        T("This model does not have a Model Hub repository yet. Choose another model to continue.", "Questo modello non ha ancora un repository nel Model Hub. Scegli un altro modello per continuare.");
                    FirstModelStatusText.Visibility = Visibility.Visible;
                }

                return;
            }

            // Handing off to Model Hub rather than downloading from here on purpose: the repository
            // publishes several quantisations at different sizes, and picking one silently is
            // exactly the decision a first-time user should get to see being made.
            if (FirstModelStatusText != null)
            {
                FirstModelStatusText.Text =
                    T("Opening Model Hub with ", "Apertura del Model Hub con ") + repoId + T(" searched. ", " cercato. ")
                    + T("Pick the file matching \"", "Scegli il file corrispondente a \"") + best.Model.QuantHint + T("\" and choose Download. Return to Setup when ready.", "\" e premi Scarica. Torna alla configurazione quando sei pronto.");
                FirstModelStatusText.Visibility = Visibility.Visible;
            }
            SuggestedQuantHintForHandoff = best.Model.ChosenQuant ?? best.Model.QuantHint;
            FindModelRequested?.Invoke(repoId);
        }

        /// <summary>
        /// Candidate shortlists by task, with uncensored content preference kept separate. The fit
        /// calculation is not evidence that one model is better at a task than another.
        /// </summary>
        private async void FirstModelOther_Click(object sender, RoutedEventArgs e)
        {
            if (_modelAdvice is not { } advice || !IsLoaded || XamlRoot is not { } adviceRoot) return;
            int adviceEpoch = _firstModelAdviceEpoch;
            bool retired = false;

            var body = new StackPanel { Spacing = 14 };
            body.Children.Add(new TextBlock
            {
                Text = T("These are task-specific candidates, not validated winners. For text models, memory fit is estimated; task quality and local speed need matching measurements. Uncensored is a separate content preference, not an automatic mode.", "Sono candidati specifici per attività, non vincitori convalidati. Per i modelli di testo la compatibilità di memoria è stimata; qualità e velocità locale richiedono misurazioni corrispondenti. Senza censura è una preferenza di contenuto separata, non una modalità automatica."),
                TextWrapping = TextWrapping.Wrap,
                Style = (Style)Application.Current.Resources["PaRuXCaptionTextStyle"]
            });

            var dialog = new ContentDialog
            {
                XamlRoot = adviceRoot,
                Title = T("Model candidates by task", "Modelli candidati per attività"),
                CloseButtonText = T("Close", "Chiudi")
            };
            dialog.Closing += (_, e) => { if (!e.Cancel) retired = true; };

            foreach (FirstModelCapabilityGroup group in advice.CapabilityGroups)
            {
                var section = new StackPanel { Spacing = 5 };
                section.Children.Add(new TextBlock
                {
                    Text = group.Title,
                    TextWrapping = TextWrapping.Wrap,
                    Style = (Style)Application.Current.Resources["PaRuXBodyStrongTextStyle"]
                });
                section.Children.Add(new TextBlock
                {
                    Text = group.EvidenceNote,
                    TextWrapping = TextWrapping.Wrap,
                    Style = (Style)Application.Current.Resources["PaRuXCaptionTextStyle"]
                });

                if (group.Alternatives.Count > 0)
                {
                    string altSummary = string.Join("  |  ", group.Alternatives.Select(a =>
                    {
                        string tierLabel = a.Tier switch
                        {
                            "installed" => T("Installed", "Installato"),
                            "fast" => T("Fast", "Veloce"),
                            "balanced" => T("Balanced", "Bilanciato"),
                            "quality" => T("Quality", "Qualità"),
                            _ => a.Tier
                        };
                        return tierLabel + ": " + a.Title + " · " + ModelDiscoverPolicy.ConfidenceLabel(a.EstimateConfidence, UiText.IsItalian);
                    }));
                    section.Children.Add(new TextBlock
                    {
                        Text = T("Alternatives: ", "Alternative: ") + altSummary,
                        TextWrapping = TextWrapping.Wrap,
                        Style = (Style)Application.Current.Resources["PaRuXSubtleCaptionStyle"]
                    });
                }

                foreach (FirstModelCandidate candidate in group.TextCandidates)
                {
                    bool IsReadOnlyVisionCandidate() => group.CapabilityId == ModelCapabilityIds.Vision
                        && candidate.Model is { RequiredBackend: null or "text", HasObservedRecordedProjectorPair: false };
                    bool canSelect = (candidate.Suitability is "FitsOnGpu" or "SplitWithRam" or "CpuOnly")
                        && (group.CapabilityId != ModelCapabilityIds.Vision
                            || candidate.Model.RequiredBackend is not (null or "text") || candidate.Rank > 0);
                    bool isStandardGeneralChat = group.CapabilityId == ModelCapabilityIds.GeneralChat
                        && group.ContentProfileId == ModelContentProfileIds.Standard;
                    string routeRole = group.ContentProfileId == ModelContentProfileIds.Uncensored
                        ? "uncensored"
                        : group.CapabilityId switch
                        {
                            ModelCapabilityIds.Reasoning => "reasoning",
                            ModelCapabilityIds.Coding => "coding",
                            ModelCapabilityIds.Vision => "vision",
                            _ => "standard"
                        };
                    var entry = new StackPanel { Spacing = 3, Margin = new Thickness(8, 2, 0, 7) };
                    bool readOnlyVision = IsReadOnlyVisionCandidate();
                    entry.Children.Add(new TextBlock
                    {
                        Text = candidate.Model.Title + "  ·  " + (readOnlyVision
                            ? T("Text fit only; projector not verified", "Stima solo per il testo; proiettore non verificato")
                            : DescribeSuitability(candidate.Suitability)),
                        TextWrapping = TextWrapping.Wrap,
                        Style = (Style)Application.Current.Resources["PaRuXBodyStrongTextStyle"]
                    });
                    entry.Children.Add(new TextBlock
                    {
                        Text = candidate.Reason,
                        TextWrapping = TextWrapping.Wrap,
                        Style = (Style)Application.Current.Resources["PaRuXCaptionTextStyle"]
                    });
                    entry.Children.Add(new TextBlock
                    {
                        Text = candidate.Model.Category + "  ·  " + candidate.Model.HuggingFaceRepoId
                              + "  ·  " + ModelDiscoverPolicy.ConfidenceLabel(candidate.EstimateConfidence, UiText.IsItalian)
                              + (string.IsNullOrWhiteSpace(candidate.BackendMessage) ? string.Empty : "  ·  " + candidate.BackendMessage),
                        TextWrapping = TextWrapping.Wrap,
                        Style = (Style)Application.Current.Resources["PaRuXSubtleCaptionStyle"]
                    });

                    if (readOnlyVision)
                    {
                        section.Children.Add(entry);
                        continue;
                    }

                    var choose = new Button
                    {
                        Content = !canSelect
                            ? T("Not a fit for this PC", "Non adatto a questo PC")
                            : isStandardGeneralChat
                                ? T("Select for general chat", "Seleziona per la chat generale")
                                : T("Find ", "Trova il candidato ") + routeRole + T(" candidate in Model Hub", " nel Model Hub"),
                        IsEnabled = canSelect && (isStandardGeneralChat
                            || !string.IsNullOrWhiteSpace(candidate.Model.HuggingFaceRepoId)),
                        HorizontalAlignment = HorizontalAlignment.Left,
                        Margin = new Thickness(0, 3, 0, 0)
                    };
                    AutomationProperties.SetAutomationId(choose,
                        (isStandardGeneralChat ? "FirstModelUseCandidateButton_" : "FirstModelFindCandidateButton_")
                        + candidate.Model.Id);
                    choose.Click += (_, _) =>
                    {
                        // This callback can arrive from a replaced advice panel,
                        // even when a new candidate reuses the same model ID.
                        if (IsReadOnlyVisionCandidate() || retired || !IsLoaded || !ReferenceEquals(XamlRoot, adviceRoot)
                            || adviceEpoch != _firstModelAdviceEpoch || !ReferenceEquals(_modelAdvice, advice))
                            return;
                        retired = true;
                        if (!isStandardGeneralChat)
                        {
                            if (FirstModelStatusText != null)
                            {
                                FirstModelStatusText.Text = T("Opening Model Hub to inspect ", "Apertura del Model Hub per ispezionare ") + candidate.Model.Title + ". "
                                    + T("This does not download the model or change the general-chat starter. ", "Questo non scarica il modello né cambia il modello di partenza per la chat generale. ")
                                    + T("After choosing a file, add it to the ", "Dopo aver scelto un file, aggiungilo al ruolo ") + routeRole
                                    + T(" role in Model Intelligence & Routing if you want to use it there.", " in Intelligenza dei modelli e instradamento se vuoi usarlo lì.");
                                FirstModelStatusText.Visibility = Visibility.Visible;
                            }
                            SuggestedQuantHintForHandoff = candidate.Model.QuantHint;
                            FindModelRequested?.Invoke(candidate.Model.HuggingFaceRepoId);
                            dialog.Hide();
                            return;
                        }

                        var reviewed = new FirstModelRecommendationPresenter.ReviewedSelection(candidate);
                        if (FirstModelRecommendationPresenter.ResolveReviewedSelection(advice, reviewed).IsExplicit)
                        {
                            _explicitlySelectedFirstModel = reviewed;
                            ApplyFirstModelAdvice(advice);
                        }
                        dialog.Hide();
                    };
                    entry.Children.Add(choose);
                    section.Children.Add(entry);
                }

                foreach (RecommendedCheckpoint checkpoint in group.MediaCandidates)
                {
                    section.Children.Add(new TextBlock
                    {
                        Text = checkpoint.Title + "  ·  " + checkpoint.FileName + "  ·  " + group.EvidenceState,
                        TextWrapping = TextWrapping.Wrap,
                        Style = (Style)Application.Current.Resources["PaRuXBodyStrongTextStyle"]
                    });
                    section.Children.Add(new TextBlock
                    {
                        Text = checkpoint.Description,
                        TextWrapping = TextWrapping.Wrap,
                        Style = (Style)Application.Current.Resources["PaRuXCaptionTextStyle"]
                    });
                }

                if (group.TextCandidates.Count == 0 && group.MediaCandidates.Count == 0)
                    section.Children.Add(new TextBlock
                    {
                        Text = T("No candidate is listed; PaRuX will not substitute a general-chat model for this task.", "Nessun candidato elencato; PaRuX non sostituirà un modello di chat generale a questa attività."),
                        TextWrapping = TextWrapping.Wrap,
                        Style = (Style)Application.Current.Resources["PaRuXSubtleCaptionStyle"]
                    });

                body.Children.Add(section);
            }

            dialog.Content = new ScrollViewer { Content = body, MaxHeight = 520 };
            try { await dialog.ShowAsync(); }
            finally { retired = true; }
        }

        private static List<FirstModelCapabilityGroup> CreateFirstModelCapabilityFixture(
            FirstModelCandidate generalCandidate, FirstModelCandidate codingCandidate,
            FirstModelCandidate uncensoredCandidate, FirstModelCandidate? largerGeneralCandidate = null)
        {
            var groups = new List<FirstModelCapabilityGroup>
            {
                new()
                {
                    CapabilityId = ModelCapabilityIds.GeneralChat,
                    Title = T("General chat", "Chat generale"),
                    ContentProfileId = ModelContentProfileIds.Standard,
                    EvidenceState = ModelAdviceEvidenceStates.Provisional,
                    EvidenceNote = "UI test: task quality and speed have not been measured.",
                    TextCandidates = new List<FirstModelCandidate> { generalCandidate }
                },
                new()
                {
                    CapabilityId = ModelCapabilityIds.Coding,
                    Title = T("Coding", "Programmazione"),
                    ContentProfileId = ModelContentProfileIds.Standard,
                    EvidenceState = ModelAdviceEvidenceStates.Provisional,
                    EvidenceNote = "UI test: coding quality has not been measured.",
                    TextCandidates = new List<FirstModelCandidate> { codingCandidate }
                },
                new()
                {
                    CapabilityId = ModelCapabilityIds.GeneralChat,
                    Title = T("General chat — uncensored preference", "Chat generale — preferenza senza censura"),
                    ContentProfileId = ModelContentProfileIds.Uncensored,
                    EvidenceState = ModelAdviceEvidenceStates.Provisional,
                    EvidenceNote = "Explicit preference only; never selected implicitly.",
                    TextCandidates = new List<FirstModelCandidate> { uncensoredCandidate }
                },
                new()
                {
                    CapabilityId = ModelCapabilityIds.ImageGenerate,
                    Title = T("Image generation", "Generazione di immagini"),
                    EvidenceState = ModelAdviceEvidenceStates.Provisional,
                    EvidenceNote = "Image quality and generation time are unmeasured.",
                    MediaCandidates = new List<RecommendedCheckpoint>
                    {
                        new() { Id = "image-fixture", Type = "image", Title = "Image fixture checkpoint", FileName = "image-fixture.safetensors" }
                    }
                },
                new()
                {
                    CapabilityId = ModelCapabilityIds.ImageEdit,
                    Title = T("Image editing", "Modifica di immagini"),
                    EvidenceState = ModelAdviceEvidenceStates.Provisional,
                    EvidenceNote = "Edit fidelity and generation time are unmeasured.",
                    MediaCandidates = new List<RecommendedCheckpoint>
                    {
                        new() { Id = "edit-fixture", Type = "edit", Title = "Edit fixture checkpoint", FileName = "edit-fixture.safetensors" }
                    }
                },
                new()
                {
                    CapabilityId = ModelCapabilityIds.VideoGenerate,
                    Title = T("Video generation", "Generazione di video"),
                    EvidenceState = ModelAdviceEvidenceStates.Provisional,
                    EvidenceNote = "No validated video candidate is available."
                }
            };
            if (largerGeneralCandidate != null)
                groups.First(group => group.CapabilityId == ModelCapabilityIds.GeneralChat
                    && group.ContentProfileId == ModelContentProfileIds.Standard)
                    .TextCandidates.Add(largerGeneralCandidate);
            return groups;
        }

        private static string DescribeSuitability(string suitability) => suitability switch
        {
            "FitsOnGpu" => "fits on your GPU",
            "SplitWithRam" => "partly in system RAM, slower",
            "CpuOnly" => "runs on the processor, much slower",
            "TooLarge" => "too large for this PC",
            _ => "fit unknown"
        };

        private static string Gigabytes(long bytes) =>
            bytes <= 0
                ? T("unknown size", "dimensione sconosciuta")
                : (bytes / 1024d / 1024d / 1024d).ToString("0.#",
                    System.Globalization.CultureInfo.InvariantCulture) + " GB";

        private static string StorageGigabytes(long bytes) =>
            (Math.Max(0, bytes) / 1024d / 1024d / 1024d).ToString("0.#",
                System.Globalization.CultureInfo.InvariantCulture) + " GB";
    }
}
