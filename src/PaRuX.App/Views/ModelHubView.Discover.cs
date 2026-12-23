using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using PaRuX.Contracts;
using PaRuX.Intelligence;
using PaRuX.Models;
using PaRuX.Services;
using Windows.Foundation;

namespace PaRuX.Views
{
    /// <summary>
    /// The Model Hub "Discover" tab: a curated, searchable catalogue grouped by task, with a fit badge computed from the real
    /// detected hardware, a speed-evidence note, a "Recommended for your PC" pick, and the download state of
    /// every card (progress, pause/resume, cancel, plain-language failure and its fix). It reuses the Hub's existing
    /// consent-gated, licence-reviewed, hash-verified download path; it adds no second way to download. Model Hub still owns models.
    /// All ranking, grouping, fit, disk and wording decisions live in <see cref="ModelDiscoverPolicy"/>.
    /// </summary>
    public sealed partial class ModelHubView
    {
        private bool _discoverUseInFlight;
        private (List<ManagedModelInfo> Models, WorkflowQueueIdentity Peer)? _discoverReviewedInventory;
        private readonly Dictionary<DiscoverEntry, WorkflowQueueIdentity> _discoverReviewedPeers =
            new(ReferenceEqualityComparer.Instance);
        private static bool IsSplitDiscoverFile(DiscoverEntry entry) => entry.LocalFile is { } file
            && GgufFileNaming.TryParseSplitPart(file.FileName, out _);

        private readonly StackPanel _discoverBody = new StackPanel { Spacing = 14 };
        private readonly TextBlock _discoverHardware = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 12, Opacity = 0.78 };
        private readonly TextBlock _discoverOnlineNote = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 12, Opacity = 0.85 };
        private readonly TextBlock _discoverStatus = new TextBlock { TextWrapping = TextWrapping.Wrap };
        private readonly StackPanel _discoverHero = new StackPanel { Spacing = 8 };
        private readonly StackPanel _discoverTiers = new StackPanel { Spacing = 8 };
        private readonly StackPanel _discoverFilters = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        private readonly StackPanel _discoverGroups = new StackPanel { Spacing = 16 };
        private readonly TextBox _discoverSearch = new TextBox { MinHeight = 44, HorizontalAlignment = HorizontalAlignment.Stretch };
        private readonly Button _discoverSearchButton = new Button { MinHeight = 44, MinWidth = 80 };
        private readonly Dictionary<string, DiscoverCardView> _discoverCards = new Dictionary<string, DiscoverCardView>(StringComparer.Ordinal);
        private FirstModelAdvice? _firstAdvice;
        private List<RecommendedCheckpoint> _discoverMediaOffers = new List<RecommendedCheckpoint>();
        private readonly DiscoverOnlineSearchSelection<ModelSearchResult> _discoverOnline = new();
        private readonly ModelHubSearchRequest _discoverOnlineRequest = new();
        private object _discoverOnlineVisit = new();
        private object _discoverInternetCheck = new();
        private List<DiscoverEntry> _discoverEntries = new List<DiscoverEntry>();
        private int _discoverHeroRevision;
        private readonly Dictionary<string, RecommendedModel> _discoverTextSource = new Dictionary<string, RecommendedModel>(StringComparer.Ordinal);
        private readonly Dictionary<string, RecommendedCheckpoint> _discoverMediaSource = new Dictionary<string, RecommendedCheckpoint>(StringComparer.Ordinal);
        private DiscoverTask? _discoverFilter;
        private readonly DiscoveredBrowseReveal<DiscoverTask> _discoverReveal = new();
        private bool _discoverInternetOn;
        private bool _discoverInternetKnown;
        private bool _discoverInternetReadFailed;
        private DispatcherTimer? _discoverPoll;
        private bool _discoverPollBusy;
        private bool _discoverSearching;
        private PreparedEvidenceReadLifetime? _discoverSpeedRead;
        private DiscoverCardView? _discoverSpeedReadCard;
        private string? _discoverSpeedReadCandidateKey;

        private sealed class DiscoverCardView
        {
            public Border Root = null!;
            public TextBlock Title = null!, Facts = null!, Description = null!, Fit = null!, Speed = null!, State = null!, Fix = null!, PrimaryLabel = null!;
            public ProgressBar Bar = null!;
            public Button Primary = null!, Cancel = null!, CheckSpeed = null!;
            public DiscoverSpeedTarget? SpeedTarget;
            public string? SpeedStatus;
            public DiscoverSpeedDisplayScope? SpeedDisplayScope;
            public string AutomationFacts = string.Empty;
            public bool DedicatedFitRetired;
            public DiscoverDedicatedFitLifetime? DedicatedFitLifetime;
            public long DedicatedFitPresentedAt;
            public DiscoverEntry Entry = null!;
            public ModelDiscoverPolicy.CardAction Action;
            public ModelDownloadStatus? Job;
        }

        private UIElement BuildDiscoverPanel()
        {
            bool it = StartItalian;
            var panel = new StackPanel { Spacing = 14 };
            AutomationProperties.SetAutomationId(panel, "ModelHub_Discover_Panel");

            var heading = new TextBlock
            {
                Text = T("Discover models", "Scopri i modelli"),
                FontSize = 22, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
            };
            AutomationProperties.SetHeadingLevel(heading, AutomationHeadingLevel.Level2);
            panel.Children.Add(heading);
            panel.Children.Add(new TextBlock
            {
                Text = T("Pick a task and see estimated fit for this PC's graphics card and memory. Where available, you can verify a saved speed measurement for an installed file. Nothing downloads without your OK.",
                    "Scegli un compito e guarda la compatibilità stimata con la scheda grafica e la memoria di questo PC. Se disponibile, puoi verificare una misura di velocità salvata per un file installato. Nulla viene scaricato senza il tuo OK."),
                TextWrapping = TextWrapping.Wrap, Opacity = 0.82
            });
            AutomationProperties.SetAutomationId(_discoverHardware, "ModelHub_Discover_Hardware");
            panel.Children.Add(_discoverHardware);

            AutomationProperties.SetAutomationId(_discoverHero, "ModelHub_Discover_Recommended");
            panel.Children.Add(_discoverHero);

            AutomationProperties.SetAutomationId(_discoverTiers, "ModelHub_Discover_Tiers");
            panel.Children.Add(_discoverTiers);

            _discoverSearch.PlaceholderText = it ? "Cerca un modello, un marchio o un compito" : "Search a model, a brand or a task";
            AutomationProperties.SetAutomationId(_discoverSearch, "ModelHub_Discover_Search");
            AutomationProperties.SetName(_discoverSearch, T("Search models", "Cerca modelli"));
            _discoverSearch.TextChanged += (_, _) =>
            {
                _measuredDiscoverSearchRevision++;
                RetireDiscoverOnlineSearch();
                RenderDiscover(retainVisibleSpeed: true);
            };
            _discoverSearch.KeyDown += OnDiscoverSearchKeyDown;
            string searchOnline = T("Search online", "Cerca online");
            _discoverSearchButton.Content = WrappedCardActionLabel(searchOnline);
            AutomationProperties.SetName(_discoverSearchButton, searchOnline);
            AutomationProperties.SetAutomationId(_discoverSearchButton, "ModelHub_Discover_Search_Button");
            _discoverSearchButton.Click += async (_, _) => await DiscoverSearchOnlineAsync();
            // The query must remain typeable even when a scaled action would
            // fill the entire old Auto column. Keep the two original controls.
            panel.Children.Add(new DiscoverCardPanel(_discoverSearch, _discoverSearchButton));
            AutomationProperties.SetAutomationId(_discoverOnlineNote, "ModelHub_Discover_Online_Note");
            panel.Children.Add(_discoverOnlineNote);

            var filterScroll = new ScrollViewer
            {
                HorizontalScrollMode = ScrollMode.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                VerticalScrollMode = ScrollMode.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Content = _discoverFilters
            };
            AutomationProperties.SetAutomationId(_discoverFilters, "ModelHub_Discover_Filters");
            panel.Children.Add(filterScroll);

            if (!CorporateMode.IsActive || CorporateMode.ModelDownloadsAllowed)
            {
                var downloads = new Button { Content = T("Manage downloads", "Gestisci download"), MinHeight = 36 };
                AutomationProperties.SetAutomationId(downloads, "ModelHub_Discover_OpenDownloads");
                downloads.Click += (_, _) =>
                {
                    if (!CorporateMode.IsActive || CorporateMode.ModelDownloadsAllowed)
                        ShowHubTab(ModelHubTab.Downloads);
                };
                panel.Children.Add(downloads);
            }

            AutomationProperties.SetAutomationId(_discoverStatus, "ModelHub_Discover_Status");
            panel.Children.Add(_discoverStatus);
            AutomationProperties.SetAutomationId(_discoverGroups, "ModelHub_Discover_Groups");
            panel.Children.Add(_discoverGroups);
            Unloaded += (_, _) => _discoverPoll?.Stop();
            RenderDiscover();
            return panel;
        }

        /// <summary>Selects the Discover tab (used by the Chat model picker).</summary>
        internal void ShowDiscoverTab() => ShowHubTab(ModelHubTab.Discover);

        // ---- Data -> entries -------------------------------------------------------------------------------------------

        private DiscoverFit DiscoverFitFor(long sizeBytes)
        {
            if (sizeBytes <= 0 || _hardware == null) return DiscoverFit.Unknown;
            try { return ModelDiscoverPolicy.FitFromEstimate(ModelHardwareFitEstimator.Estimate(sizeBytes, _hardware)); }
            catch { return DiscoverFit.Unknown; }
        }

        private List<DiscoverEntry> BuildDiscoverEntries()
        {
            var entries = new List<DiscoverEntry>();
            _discoverReviewedPeers.Clear();
            _discoverTextSource.Clear();
            _discoverMediaSource.Clear();

            IEnumerable<RecommendedModel> textCatalog = _firstAdvice?.Candidates.Count > 0
                ? _firstAdvice.Candidates.Select(c => c.Model)
                : _startRecommended;
            var adviceById = _firstAdvice?.Candidates
                .GroupBy(c => c.Model.Id, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal)
                ?? new Dictionary<string, FirstModelCandidate>(StringComparer.Ordinal);

            DateTime fitObservedNow = DateTime.UtcNow;
            bool selectedVulkanCapacityUnconfirmed =
                ResourceHardwareSnapshotMapper.HasConflictingSelectedWindowsVulkanCapacity(_hardware);
            foreach (RecommendedModel model in textCatalog)
            {
                if (string.IsNullOrWhiteSpace(model.HuggingFaceRepoId) && model.SourceKind != "installed") continue;
                adviceById.TryGetValue(model.Id, out FirstModelCandidate? advised);
                DiscoverTask task = ModelDiscoverPolicy.Classify(model.Category, model.CapabilityIds, model.ContentProfileId);
                bool capacityUnconfirmed = selectedVulkanCapacityUnconfirmed && ModelDiscoverPolicy.UsesOrdinaryTextFit(task);
                DiscoverFit fit = capacityUnconfirmed ? DiscoverFit.Unknown : DiscoverFitFor(model.EstimatedSizeBytes);
                DiscoverLocalFile? installed = ModelDiscoverPolicy.BindInstalledFile(model, _managedModels);
                if (model.SourceKind == "installed" && installed is null) continue;
                // Legacy model history is path-based and does not prove that the current bytes or
                // runtime configuration match the measurement. Leave speed unverified in Discover.
                string id = model.SourceKind == "installed" ? model.Id : "rec:" + model.Id;
                _discoverTextSource[id] = model;
                var discoverEntry = new DiscoverEntry(
                    id, model.Title, ModelCatalogText.Description(model.Id, model.Description, StartItalian), model.HuggingFaceRepoId, task,
                    model.SourceKind is "curated" or "installed",
                    model.EstimatedSizeBytes, model.QuantHint, model.ApproxParams, model.RecommendedContextLength,
                    fit, null, false, installed != null,
                    model.SourceKind == "discovered",
                    advised?.EstimateConfidence ?? "medium",
                    advised?.EstimateBasis ?? "catalog-estimate",
                    advised?.LicenseStatus ?? (string.IsNullOrWhiteSpace(model.DeclaredLicense) ? "undeclared" : "review_required"),
                    advised?.DeclaredLicense ?? model.DeclaredLicense,
                    advised?.BackendAvailability ?? "ready",
                    advised?.BackendMessage,
                    model.HasVisionProjector,
                    installed is not null && advised?.IsCurrentlyAssigned == true,
                    model.SourceKind, installed)
                {
                    SelectedVulkanCapacityUnconfirmed = capacityUnconfirmed,
                    ObservedDedicatedFit = ModelDiscoverPolicy.ObserveDedicatedTextFit(model.EstimatedSizeBytes, _hardware, fitObservedNow)
                };
                entries.Add(discoverEntry);
                if (installed is not null && _discoverReviewedInventory is { } reviewed
                    && ReferenceEquals(reviewed.Models, _managedModels))
                    _discoverReviewedPeers.Add(discoverEntry, reviewed.Peer);
            }

            foreach (RecommendedCheckpoint checkpoint in _discoverMediaOffers)
            {
                DiscoverTask task = ModelDiscoverPolicy.Classify(null, new[] { checkpoint.CapabilityId }, null);
                if (task is not (DiscoverTask.Image or DiscoverTask.Video)) task = checkpoint.Type == "video" ? DiscoverTask.Video : DiscoverTask.Image;
                string id = "media:" + checkpoint.Id;
                _discoverMediaSource[id] = checkpoint;
                bool storeBlocksMedia = StoreEditionPolicy.IsActive
                    && (_firstAdvice?.CapabilityGroups
                        .FirstOrDefault(g => g.CapabilityId == checkpoint.CapabilityId)?
                        .Alternatives.Any(a => !a.IsAvailableInCurrentEdition) ?? false);
                entries.Add(new DiscoverEntry(
                    id, checkpoint.Title, checkpoint.Description, checkpoint.HuggingFaceRepoId, task, true,
                    checkpoint.EstimatedSizeBytes, string.Empty, string.Empty, 0, DiscoverFitFor(checkpoint.EstimatedSizeBytes),
                    null, false, false, false,
                    checkpoint.EstimatedSizeBytes > 0 ? "medium" : "low",
                    "catalog-estimate", "review_required", null,
                    storeBlocksMedia ? "store_requires_locate" : "ready",
                    storeBlocksMedia ? T("Microsoft Store edition: locate ComfyUI in Settings first.", "Edizione Microsoft Store: individua prima ComfyUI nelle Impostazioni.") : null));
            }

            if (_firstAdvice != null)
            {
                foreach (FirstModelCapabilityGroup group in _firstAdvice.CapabilityGroups)
                {
                    if (group.CapabilityId is ModelCapabilityIds.AudioMusic or ModelCapabilityIds.AudioSpeak or ModelCapabilityIds.AudioTranscribe)
                    {
                        foreach (FirstModelTierAlternative alt in group.Alternatives)
                        {
                            string audioId = "audio:" + group.CapabilityId + ":" + alt.CandidateId;
                            if (entries.Any(e => e.Id == audioId)) continue;
                            bool fixedSpeechRoute = ModelDiscoverPolicy.IsFixedSpeechRoute(audioId);
                            bool builtinReady = !fixedSpeechRoute && alt.IsInstalled && alt.IsAvailableInCurrentEdition;
                            long size = group.MediaCandidates.FirstOrDefault(c => c.Id == alt.CandidateId)?.EstimatedSizeBytes ?? 0;
                            entries.Add(new DiscoverEntry(
                                audioId, alt.Title, ModelCatalogText.Description(alt.CandidateId, alt.Reason, StartItalian), string.Empty, DiscoverTask.Audio, true,
                                size, string.Empty, string.Empty, 0,
                                fixedSpeechRoute ? DiscoverFit.Unknown
                                    : alt.Tradeoff.Contains("Too large", StringComparison.OrdinalIgnoreCase) ? DiscoverFit.TooBig : DiscoverFit.RunsFast,
                                null, false, builtinReady, false,
                                alt.EstimateConfidence, "catalog-estimate", "open", null,
                                alt.IsAvailableInCurrentEdition ? "ready" : "store_requires_locate",
                                alt.IsAvailableInCurrentEdition ? null : T("Microsoft Store edition: configure external audio runtime in Settings first.", "Edizione Microsoft Store: configura prima il runtime audio esterno nelle Impostazioni.")));
                        }
                    }
                    else if (group.CapabilityId == ModelCapabilityIds.DocumentsRag)
                    {
                        foreach (FirstModelTierAlternative alt in group.Alternatives.Where(a => a.CandidateId.StartsWith("builtin:", StringComparison.OrdinalIgnoreCase)))
                        {
                            string embId = "builtin:" + alt.CandidateId;
                            if (entries.Any(e => e.Id == embId)) continue;
                            long size = group.TextCandidates.FirstOrDefault(c => c.Model.Id == alt.CandidateId)?.Model.EstimatedSizeBytes ?? 0;
                            entries.Add(new DiscoverEntry(
                                embId, alt.Title, ModelCatalogText.Description(alt.CandidateId, alt.Reason, StartItalian), string.Empty, DiscoverTask.Embeddings, true,
                                size, string.Empty, string.Empty, 0, DiscoverFit.RunsFast,
                                null, false, true, false,
                                alt.EstimateConfidence, "catalog-estimate", "open", null, "ready", null));
                        }
                    }
                }

            }

            foreach (ModelSearchResult result in _discoverInternetOn && OwnsDiscoverOnlineView()
                ? _discoverOnline.VisibleResults(_discoverSearch.Text ?? string.Empty) : Array.Empty<ModelSearchResult>())
            {
                if (string.IsNullOrWhiteSpace(result.RepoId)) continue;
                DiscoverTask searchTask = ModelDiscoverPolicy.Classify(result.Category, null, null);
                bool capacityUnconfirmed = selectedVulkanCapacityUnconfirmed && ModelDiscoverPolicy.UsesOrdinaryTextFit(searchTask);
                (ModelQuantChoice? choice, DiscoverFit fit) = ModelDiscoverPolicy.ChooseSearchFootprint(
                    result.QuantChoices, size => capacityUnconfirmed ? DiscoverFit.Unknown : DiscoverFitFor(size));
                long size = choice?.SizeBytes ?? 0;
                string repoName = result.RepoId.Split('/').Last();
                string description = (string.IsNullOrWhiteSpace(result.Author) ? string.Empty : result.Author + " · ")
                    + result.Downloads.ToString("N0", System.Globalization.CultureInfo.CurrentCulture) + T(" downloads", " download");
                string id = "hf:" + result.RepoId;
                _discoverTextSource[id] = new RecommendedModel
                {
                    Id = id, Title = repoName, HuggingFaceRepoId = result.RepoId, QuantHint = choice?.Quantization ?? "Q4_K_M",
                    Category = result.Category
                };
                entries.Add(new DiscoverEntry(id, repoName, description, result.RepoId,
                    searchTask, false, size, choice?.Quantization ?? string.Empty,
                    string.Empty, 0, fit, null, false, false, true,
                    size > 0 ? "medium" : "low", size > 0 ? "catalog-estimate" : "unknown",
                    "undeclared", null, "ready", null, false, false, "discovered")
                { SelectedVulkanCapacityUnconfirmed = capacityUnconfirmed });
            }
            return entries;
        }

        private static async Task<FirstModelAdvice?> TryGetFirstModelAdviceAsync(CancellationToken ct)
        {
            if (string.Equals(Environment.GetEnvironmentVariable("PARUX_UI_TESTS"), "1", StringComparison.Ordinal)
                && string.Equals(Environment.GetEnvironmentVariable("PARUX_UI_TEST_ISOLATED"), "1", StringComparison.Ordinal)
                && string.Equals(Environment.GetEnvironmentVariable("PARUX_UI_TEST_AUDIO_MODEL_HUB"), "1", StringComparison.Ordinal))
                return AudioModelHubFixture();
            try { return await ModelDownloadClient.Current.GetAdviceForThisPcAsync(ct); }
            catch (Exception ex) when (ex is not OperationCanceledException) { return null; }
        }

        private static FirstModelAdvice AudioModelHubFixture() => new FirstModelAdvice
        {
            HardwareSummary = "UI fixture hardware",
            CatalogFreshness = "curated_only",
            CapabilityGroups = new List<FirstModelCapabilityGroup>
            {
                AudioGroup(ModelCapabilityIds.AudioMusic, "Music", "engine:ace-step-1.5-turbo", "ACE-Step 1.5 Turbo (Music Generation)"),
                AudioGroup(ModelCapabilityIds.AudioSpeak, "Text to speech", "engine:kokoro-tts", "Kokoro-82M (Text-to-Speech)"),
                AudioGroup(ModelCapabilityIds.AudioTranscribe, "Speech to text", "engine:parakeet-stt", "Parakeet TDT 0.6B v3 (Speech-to-Text)")
            }
        };

        private static FirstModelCapabilityGroup AudioGroup(string capability, string title, string candidateId, string candidateTitle) => new()
        {
            CapabilityId = capability,
            Title = title,
            EvidenceState = ModelAdviceEvidenceStates.Provisional,
            EvidenceNote = "UI-only audio navigation fixture.",
            Alternatives = new List<FirstModelTierAlternative>
            {
                new() { Tier = "installed", CandidateId = candidateId, Title = candidateTitle, Reason = "UI-only fixture", Tradeoff = "UI-only fixture", EstimateConfidence = "high", IsInstalled = true, IsAvailableInCurrentEdition = true }
            }
        };

        // ---- Rendering --------------------------------------------------------------------------------------------------

        private void RenderDiscover(DiscoverTask? restoreRevealFocus = null, bool preferMore = true,
            bool retainVisibleSpeed = false)
        {
            Dictionary<string, (DiscoverSpeedDisplayScope Scope, string Status)>? previousSpeed = null;
            WorkflowQueueIdentity? observedCore = null;
            if (retainVisibleSpeed && OwnsDiscoverOnlineView() && !_refreshBusy && !GamingManager.Current.IsActive)
            {
                // Only completed evidence on cards still present before and after
                // local re-layout. Do not retain pending requests or hidden cards.
                previousSpeed = _discoverCards.Values.Where(card =>
                        card.Root.IsLoaded && card.SpeedDisplayScope is not null && card.SpeedStatus is not null)
                    .ToDictionary(card => card.Entry.Id, card => (card.SpeedDisplayScope!, card.SpeedStatus!),
                        StringComparer.Ordinal);
                if (previousSpeed.Count > 0)
                    observedCore = PaRuXServerController.TryReadReviewedCoreIdentity();
            }
            InvalidateDiscoverSpeed();
            bool it = StartItalian;
            _discoverHardware.Text = _hardwareSummary.Text;
            _discoverEntries = BuildDiscoverEntries();
            IReadOnlyList<DiscoverEntry> shown = ModelDiscoverPolicy.Search(_discoverEntries, _discoverSearch.Text);
            IReadOnlyList<DiscoverGroup> allGroups = ModelDiscoverPolicy.Group(shown);
            object render = _discoverReveal.Begin(_discoverSearch.Text);
            object visit = _discoverOnlineVisit;

            RenderDiscoverOnlineNote();
            RenderDiscoverHero();
            RenderDiscoverFilters(allGroups);
            RenderDiscoverTiers();

            _discoverGroups.Children.Clear();
            _discoverCards.Clear();
            IEnumerable<DiscoverGroup> groups = allGroups.Where(g => _discoverFilter is null || g.Task == _discoverFilter);
            if (allGroups.Count == 0)
            {
                _discoverStatus.Text = _startRecommended.Count == 0 && _discoverEntries.Count == 0
                    ? T("The catalogue is still loading. If this stays empty, open Chat models and tap Refresh.",
                        "Il catalogo si sta caricando. Se resta vuoto, apri Modelli di chat e tocca Aggiorna.")
                    : T("No model matches. Try another word or choose All.", "Nessun modello corrisponde. Prova un'altra parola oppure scegli Tutti.");
                return;
            }
            _discoverStatus.Text = string.Empty;
            Button? restoreFocus = null;
            foreach (DiscoverGroup group in groups)
            {
                var section = new StackPanel { Spacing = 8 };
                var title = new TextBlock
                {
                    Text = ModelDiscoverPolicy.TaskTitle(group.Task, it),
                    FontSize = 16, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
                };
                AutomationProperties.SetHeadingLevel(title, AutomationHeadingLevel.Level3);
                section.Children.Add(title);
                string hint = ModelDiscoverPolicy.TaskHint(group.Task, it);
                if (hint.Length > 0)
                    section.Children.Add(new TextBlock { Text = hint, TextWrapping = TextWrapping.Wrap, FontSize = 12, Opacity = 0.8 });
                DiscoveredWindowResult<DiscoverEntry> window = _discoverReveal.Window(group.Task, group.Entries,
                    entry => entry.Installed || (DiscoverMediaTransfer(entry)?.Job is { } transfer
                        && (ModelDownloadStatusPolicy.IsActive(transfer.Status) || transfer.Status == "paused")));
                foreach (DiscoverEntry entry in window.Visible)
                {
                    DiscoverCardView card = BuildDiscoverCard(entry);
                    if (previousSpeed?.TryGetValue(entry.Id, out var saved) == true
                        && saved.Scope.TryRetain(card.SpeedTarget, ReviewedDiscoverInventoryPeer(entry), observedCore))
                    {
                        card.SpeedDisplayScope = saved.Scope;
                        card.SpeedStatus = saved.Status;
                        UpdateDiscoverSpeed(card);
                    }
                    _discoverCards[entry.Id] = card;
                    section.Children.Add(card.Root);
                }
                if (window.CanShowMore || window.CanShowFewer)
                {
                    var reveal = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
                    Button? more = window.CanShowMore ? AddRevealButton(more: true) : null;
                    Button? fewer = window.CanShowFewer ? AddRevealButton(more: false) : null;
                    section.Children.Add(reveal);
                    if (restoreRevealFocus == group.Task)
                        restoreFocus = preferMore ? more ?? fewer : fewer ?? more;

                    Button AddRevealButton(bool more)
                    {
                        string label = more
                            ? T($"Show {window.NextRevealCount} more", $"Mostra altri {window.NextRevealCount}")
                            : T("Show fewer", "Mostra meno");
                        var button = new Button { Content = label, MinHeight = 44 };
                        AutomationProperties.SetAutomationId(button,
                            (more ? "ModelHub_Discover_ShowMore_" : "ModelHub_Discover_ShowFewer_") + group.Task);
                        AutomationProperties.SetName(button, label + " · " + ModelDiscoverPolicy.TaskTitle(group.Task, it));
                        button.Click += (_, _) =>
                        {
                            if (!OwnsDiscoverOnlineView() || !ReferenceEquals(visit, _discoverOnlineVisit)
                                || !_discoverReveal.TryChange(render, group.Task, window, more)) return;
                            bool keepFocus = XamlRoot is { } root
                                && ReferenceEquals(FocusManager.GetFocusedElement(root), button);
                            RenderDiscover(keepFocus ? group.Task : null, preferMore: more, retainVisibleSpeed: true);
                        };
                        reveal.Children.Add(button);
                        return button;
                    }
                }
                _discoverGroups.Children.Add(section);
            }
            if (restoreFocus is not null && _discoverReveal.IsCurrent(render) && OwnsDiscoverOnlineView())
                restoreFocus.Focus(FocusState.Programmatic);
        }

        private void RenderDiscoverOnlineNote()
        {
            if (!_discoverInternetKnown)
            {
                _discoverOnlineNote.Text = _discoverInternetReadFailed
                    ? T("The Internet switch could not be verified. Installed models and the saved catalogue remain available.",
                        "Non è stato possibile verificare l’interruttore Internet. I modelli installati e il catalogo salvato restano disponibili.")
                    : T("Checking the Internet switch…", "Controllo l’interruttore Internet…");
                _discoverSearchButton.IsEnabled = false;
            }
            else if (_discoverInternetOn)
            {
                _discoverOnlineNote.Text = T("Type a name and press Search online to look through Hugging Face. Results there are not reviewed by PaRuX.",
                    "Scrivi un nome e premi Cerca online per cercare su Hugging Face. I risultati lì non sono controllati da PaRuX.");
                _discoverSearchButton.IsEnabled = !_discoverSearching && !(CorporateMode.IsActive && !CorporateMode.ModelDownloadsAllowed);
            }
            else
            {
                _discoverOnlineNote.Text = T("Online search is unavailable. You can browse installed models and saved catalogue entries. Check the Internet switch in Settings to search Hugging Face.",
                    "La ricerca online non è disponibile. Puoi consultare i modelli installati e il catalogo salvato. Controlla l'interruttore Internet nelle Impostazioni per cercare su Hugging Face.");
                _discoverSearchButton.IsEnabled = false;
            }
        }

        private DiscoverEntry? DiscoverHeroPick() =>
            ModelDiscoverPolicy.RecommendForThisPc(_firstAdvice, _discoverEntries,
                _discoveryOnlinePolicyAllowed == true && _discoverInternetKnown && _discoverInternetOn,
                DateTime.UtcNow, _storageBudget);

        private void RenderDiscoverHero()
        {
            int heroRevision = ++_discoverHeroRevision;
            int refreshGeneration = _refreshGeneration;
            _discoverHero.Children.Clear();
            DiscoverEntry? pick = DiscoverHeroPick();
            if (pick is null || pick.Installed)
            {
                string message = pick is not null
                    ? T("Already installed: ", "Già installato: ") + pick.Title
                    : T("No current chat recommendation. You can compare models below.",
                        "Nessun consiglio aggiornato per la chat. Puoi confrontare i modelli qui sotto.");
                DateTime utcNow = DateTime.UtcNow;
                string? discovery = _firstAdvice is { OfflineMode: true } offlineAdvice
                    ? T("Offline. ", "Offline. ") + FirstModelRecommendationPresenter.OfflineDiscoveryDate(offlineAdvice, StartItalian, utcNow)
                    : pick is null ? FirstModelRecommendationPresenter.SavedDiscoveryDate(_firstAdvice, StartItalian, utcNow) : null;
                if (discovery is not null) message += " " + discovery;
                _discoverHero.Children.Add(new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap });
                return;
            }
            var heading = new TextBlock
            {
                Text = T("Recommended for your PC", "Consigliato per il tuo PC"),
                FontSize = 14, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
            };
            AutomationProperties.SetHeadingLevel(heading, AutomationHeadingLevel.Level3);
            var line = new TextBlock
            {
                Text = pick.Title + " · " + ModelDiscoverPolicy.Facts(pick, StartItalian) + " · "
                    + T("Hardware-fit estimate", "Stima di compatibilità con l’hardware"),
                TextWrapping = TextWrapping.Wrap
            };
            var go = new Button { Content = T("Review download", "Controlla il download"), MinHeight = 44, HorizontalAlignment = HorizontalAlignment.Left };
            AutomationProperties.SetAutomationId(go, "ModelHub_Discover_Recommended_Download");
            AutomationProperties.SetName(go, T("Review download for ", "Controlla il download di ") + pick.Title);
            bool OwnsReview() => IsLoaded && Visibility == Visibility.Visible && _activeTab == ModelHubTab.Discover
                && !_refreshBusy && heroRevision == _discoverHeroRevision && refreshGeneration == _refreshGeneration;
            go.Click += async (_, _) =>
            {
                if (!go.IsEnabled || !OwnsReview()) return;
                if (!ReferenceEquals(pick, DiscoverHeroPick()))
                {
                    RenderDiscoverHero();
                    return;
                }
                go.IsEnabled = false;
                try
                {
                    bool? confirmedOn;
                    try
                    {
                        // This admission read is local and never starts a stopped Core.
                        InternetStatus status = await InternetClient.Current.GetStatusIfRunningAsync(CancellationToken.None);
                        confirmedOn = status.Enabled;
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        confirmedOn = null;
                    }
                    if (!OwnsReview()) return;

                    SetDiscoverInternetObservation(confirmedOn);
                    RenderDiscoverOnlineNote();
                    if (confirmedOn != true || !ReferenceEquals(pick, DiscoverHeroPick()))
                    {
                        RenderDiscoverHero();
                        return;
                    }

                    await DiscoverDownloadAsync(pick, go);
                }
                catch (OperationCanceledException) { }
                finally
                {
                    if (heroRevision == _discoverHeroRevision) go.IsEnabled = true;
                }
            };
            _discoverHero.Children.Add(new Border
            {
                Padding = new Thickness(16), CornerRadius = new CornerRadius(10), BorderThickness = new Thickness(1),
                BorderBrush = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["AccentFillColorDefaultBrush"],
                Child = new StackPanel { Spacing = 8, Children = { heading, line, go } }
            });
        }

        private void RenderDiscoverTiers()
        {
            _discoverTiers.Children.Clear();
            DiscoverTask activeTask = _discoverFilter ?? DiscoverTask.Chat;
            IReadOnlyList<DiscoverTierPick> tiers = ModelDiscoverPolicy.RecommendTiers(_discoverEntries, activeTask, StartItalian);
            if (tiers.Count == 0) return;

            var header = new TextBlock
            {
                Text = T("Browse suggestions for ", "Proposte da esplorare per ") + ModelDiscoverPolicy.TaskTitle(activeTask, StartItalian),
                FontSize = 13, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
            };
            _discoverTiers.Children.Add(header);

            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            foreach (DiscoverTierPick pick in tiers)
            {
                string tierTitle = pick.Tier switch
                {
                    "installed" => T("Installed", "Installato"),
                    "fast" => T("Footprint option", "Opzione per dimensione"),
                    "balanced" => T("Compare", "Da confrontare"),
                    "quality" => T("Another size option", "Alternativa per dimensione"),
                    _ => pick.Tier
                };
                MediaDiscoverTransfer.Observation? media = DiscoverMediaTransfer(pick.Entry);
                ModelDownloadStatus? job = media?.Job;
                DiscoverDiskCheck disk = ModelDiscoverPolicy.CheckDisk(pick.Entry.SizeBytes, job?.BytesDownloaded ?? 0,
                    _storageBudget?.DestinationFreeBytes, _storageBudget?.QuotaHeadroomBytes);
                ModelDiscoverPolicy.CardState state = (media is null ? null : MediaDiscoverTransfer.Describe(media, StartItalian))
                    ?? ModelDiscoverPolicy.DescribeCard(pick.Entry, job, _discoverInternetOn, disk, StartItalian);

                var btn = new Button { MinHeight = 32 };
                AutomationProperties.SetAutomationId(btn, "ModelHub_Discover_Tier_" + pick.Tier);
                switch (state.Primary)
                {
                    case ModelDiscoverPolicy.CardAction.ConfigureSpeech:
                        btn.Content = ModelDiscoverPolicy.SpeechSettingsActionLabel(pick.Entry, StartItalian);
                        btn.IsEnabled = true;
                        btn.Click += (_, _) => OpenAudioDestination(pick.Entry);
                        break;
                    case ModelDiscoverPolicy.CardAction.Use:
                        btn.Content = ModelDiscoverPolicy.SpecialistProfile(pick.Entry.Task) is not null
                            ? WrappedCardActionLabel(DiscoverUseLabel(pick.Entry, compact: true))
                            : DiscoverUseLabel(pick.Entry, compact: true);
                        btn.IsEnabled = ModelDiscoverPolicy.SpecialistProfile(pick.Entry.Task) is null
                            || CanRevealDiscoverTaskProfile(pick.Entry);
                        btn.Click += async (_, _) => await DiscoverUseAsync(pick.Entry, btn,
                            () => _discoverTiers.Children.OfType<ScrollViewer>().Any(view => ReferenceEquals(view.Content, row)));
                        break;
                    case ModelDiscoverPolicy.CardAction.Download:
                        btn.Content = T("Review & download", "Verifica e scarica");
                        btn.IsEnabled = true;
                        btn.Click += async (_, _) => await DiscoverDownloadAsync(pick.Entry, btn);
                        break;
                    case ModelDiscoverPolicy.CardAction.GoOnline:
                        btn.Content = T("Open settings", "Apri impostazioni");
                        btn.IsEnabled = true;
                        btn.Click += (_, _) => App.MainWin?.ShowSettings();
                        break;
                    default:
                        btn.Content = state.Headline;
                        btn.IsEnabled = false;
                        break;
                }

                var stack = new StackPanel
                {
                    Spacing = 4,
                    Children =
                    {
                        new TextBlock { Text = tierTitle + " · " + pick.Entry.Title, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap },
                        new TextBlock { Text = pick.Reason, FontSize = 11, TextWrapping = TextWrapping.Wrap, Opacity = 0.85 },
                        new TextBlock { Text = pick.Tradeoff + " · " + ModelDiscoverPolicy.ConfidenceLabel(pick.Confidence, StartItalian), FontSize = 11, TextWrapping = TextWrapping.Wrap, Opacity = 0.72 },
                        new TextBlock { Text = ModelDiscoverPolicy.TierReadinessNote(pick.Entry, StartItalian), FontSize = 11, TextWrapping = TextWrapping.Wrap, Opacity = 0.78 },
                        btn
                    }
                };
                if ((media is not null || state.Primary == ModelDiscoverPolicy.CardAction.None)
                    && !string.IsNullOrWhiteSpace(state.Fix))
                    stack.Children.Add(new TextBlock { Text = state.Fix, FontSize = 11, TextWrapping = TextWrapping.Wrap, Opacity = 0.78 });

                var card = new Border
                {
                    Width = 240,
                    Padding = new Thickness(10),
                    CornerRadius = new CornerRadius(8),
                    BorderThickness = new Thickness(1),
                    BorderBrush = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["CardStrokeColorDefaultBrush"],
                    Child = stack
                };
                row.Children.Add(card);
            }
            _discoverTiers.Children.Add(new ScrollViewer
            {
                HorizontalScrollMode = ScrollMode.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                VerticalScrollMode = ScrollMode.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Content = row
            });
        }

        private void RenderDiscoverFilters(IReadOnlyList<DiscoverGroup> available)
        {
            if (_discoverFilter is DiscoverTask current && available.All(g => g.Task != current)) _discoverFilter = null;
            var filters = new List<(DiscoverTask? Task, string Label, string Id)>(available.Count + 1)
            {
                (null, T("All", "Tutti"), "ModelHub_Discover_Filter_All")
            };
            foreach (DiscoverGroup group in available)
                filters.Add((group.Task, ModelDiscoverPolicy.TaskTitle(group.Task, StartItalian),
                    ModelDiscoverPolicy.TaskAutomationId(group.Task)));

            // Changing the selected task rebuilds the results, not the filter strip.
            // Keep the focused control and the horizontal scroll position in compact layouts.
            if (_discoverFilters.Children.Count == filters.Count
                && filters.Select((filter, index) => _discoverFilters.Children[index] is ToggleButton button
                    && AutomationProperties.GetAutomationId(button) == filter.Id).All(matches => matches))
            {
                for (int index = 0; index < filters.Count; index++)
                    UpdateFilterButton((ToggleButton)_discoverFilters.Children[index], filters[index].Task, filters[index].Label);
                return;
            }

            _discoverFilters.Children.Clear();
            foreach (var (task, label, id) in filters)
            {
                var button = new ToggleButton { MinHeight = 36 };
                AutomationProperties.SetAutomationId(button, id);
                UpdateFilterButton(button, task, label);
                button.Click += (_, _) =>
                {
                    if (!OwnsDiscoverOnlineView() || !_discoverFilters.Children.Contains(button)) return;
                    if (_discoverFilter == task)
                    {
                        // This is a mutually exclusive filter, not an on/off switch.
                        button.IsChecked = true;
                        return;
                    }
                    _discoverFilter = task;
                    RenderDiscover(retainVisibleSpeed: true);
                };
                _discoverFilters.Children.Add(button);
            }

            void UpdateFilterButton(ToggleButton button, DiscoverTask? task, string label)
            {
                button.Content = label;
                AutomationProperties.SetName(button, T("Show ", "Mostra ") + label);
                button.IsChecked = _discoverFilter == task;
            }
        }

        private DiscoverCardView BuildDiscoverCard(DiscoverEntry entry)
        {
            var v = new DiscoverCardView { Entry = entry };
            v.Title = new TextBlock { FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap };
            v.Facts = new TextBlock { FontSize = 12, Opacity = 0.85, TextWrapping = TextWrapping.Wrap };
            v.Description = new TextBlock { FontSize = 12, Opacity = 0.75, TextWrapping = TextWrapping.Wrap, MaxLines = 2 };
            v.Fit = new TextBlock { FontSize = 12, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap };
            v.Speed = new TextBlock { FontSize = 12, Opacity = 0.85, TextWrapping = TextWrapping.Wrap };
            v.State = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap };
            v.Fix = new TextBlock { FontSize = 12, Opacity = 0.9, TextWrapping = TextWrapping.Wrap };
            v.Bar = new ProgressBar { Minimum = 0, Maximum = 1, Visibility = Visibility.Collapsed };
            v.PrimaryLabel = WrappedCardActionLabel(string.Empty);
            v.Primary = new Button { MinHeight = 44, Content = v.PrimaryLabel, HorizontalAlignment = HorizontalAlignment.Right };
            v.Cancel = new Button
            {
                MinHeight = 36, Content = WrappedCardActionLabel(T("Cancel", "Annulla")),
                HorizontalAlignment = HorizontalAlignment.Right, Visibility = Visibility.Collapsed
            };
            string speedLabel = T("Check measured speed", "Verifica velocità misurata");
            v.CheckSpeed = new Button { MinHeight = 36, Content = WrappedCardActionLabel(speedLabel), Visibility = Visibility.Collapsed };
            AutomationProperties.SetName(v.CheckSpeed, speedLabel);
            v.SpeedTarget = CurrentDiscoverSpeedTarget(entry);
            AutomationProperties.SetAutomationId(v.CheckSpeed, "ModelHub_Discover_CheckSpeed_" + entry.Id);
            AutomationProperties.SetAutomationId(v.Speed, "ModelHub_Discover_Speed_" + entry.Id);
            v.CheckSpeed.Click += async (_, _) => await CheckDiscoverSpeedAsync(v);
            AutomationProperties.SetAutomationId(v.Primary, "ModelHub_Discover_Action_" + entry.Id);
            AutomationProperties.SetAutomationId(v.Cancel, "ModelHub_Discover_Cancel_" + entry.Id);
            AutomationProperties.SetAutomationId(v.Bar, "ModelHub_Discover_Progress_" + entry.Id);
            v.Primary.Click += async (_, _) => await DiscoverPrimaryAsync(v);
            v.Cancel.Click += async (_, _) => await DiscoverCancelAsync(v);

            var text = new StackPanel { Spacing = 3 };
            foreach (UIElement e in new UIElement[] { v.Title, v.Facts, v.Description, v.Fit, v.Speed, v.CheckSpeed, v.State, v.Fix, v.Bar }) text.Children.Add(e);
            AttachDiscoverInstalledFileCheck(text, v);
            var actions = new StackPanel { Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
            actions.Children.Add(v.Primary);
            actions.Children.Add(v.Cancel);
            if (CurrentSpecialistChatChoice(entry, recheckPeer: false))
            {
                var chat = new Button
                {
                    MinHeight = 36,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    Content = WrappedCardActionLabel(IsSplitDiscoverFile(entry)
                        ? T("Open Chat models separately", "Apri separatamente Modelli di chat")
                        : T("Use for General Chat instead…", "Usa invece per la Chat generale…"))
                };
                AutomationProperties.SetAutomationId(chat, "ModelHub_Discover_ExplicitChat_" + entry.Id);
                chat.Click += async (_, _) => await DiscoverUseAsync(entry, chat, () =>
                    _discoverCards.TryGetValue(entry.Id, out DiscoverCardView? visible) && ReferenceEquals(visible, v)
                    && v.Action == ModelDiscoverPolicy.CardAction.Use && CurrentSpecialistChatChoice(entry), explicitChat: true);
                actions.Children.Add(chat);
            }
            v.Root = new Border
            {
                Padding = new Thickness(14), CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1),
                Child = new DiscoverCardPanel(text, actions),
                BorderBrush = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["CardStrokeColorDefaultBrush"]
            };
            AutomationProperties.SetAutomationId(v.Root, "ModelHub_Discover_Card_" + entry.Id);
            UpdateDiscoverCard(v);
            return v;
        }

        private static TextBlock WrappedCardActionLabel(string text) => new()
        {
            Text = text, TextWrapping = TextWrapping.Wrap
        };

        // Measure the localized controls and rearrange only the two existing children.
        // Transfer authority, tab order and focused elements survive width changes.
        private sealed class DiscoverCardPanel : Panel
        {
            private readonly UIElement _details;
            private readonly UIElement _actions;
            private double? _inlineWidth;

            internal DiscoverCardPanel(UIElement details, UIElement actions)
            {
                _details = details;
                _actions = actions;
                Children.Add(details);
                Children.Add(actions);
            }

            protected override Size MeasureOverride(Size availableSize)
            {
                _actions.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                _inlineWidth = DiscoverCardLayout.InlineActionsWidth(availableSize.Width, _actions.DesiredSize.Width);
                if (_inlineWidth is double actionWidth)
                {
                    _details.Measure(new Size(availableSize.Width - actionWidth - DiscoverCardLayout.Spacing,
                        double.PositiveInfinity));
                    return new Size(availableSize.Width, Math.Max(_details.DesiredSize.Height, _actions.DesiredSize.Height));
                }
                _details.Measure(new Size(availableSize.Width, double.PositiveInfinity));
                _actions.Measure(new Size(availableSize.Width, double.PositiveInfinity));
                return new Size(Math.Max(_details.DesiredSize.Width, _actions.DesiredSize.Width),
                    _details.DesiredSize.Height + DiscoverCardLayout.Spacing + _actions.DesiredSize.Height);
            }

            protected override Size ArrangeOverride(Size finalSize)
            {
                if (_inlineWidth is double actionWidth)
                {
                    double detailsWidth = Math.Max(0, finalSize.Width - actionWidth - DiscoverCardLayout.Spacing);
                    _details.Arrange(new Rect(0, 0, detailsWidth, finalSize.Height));
                    _actions.Arrange(new Rect(detailsWidth + DiscoverCardLayout.Spacing, 0, actionWidth, finalSize.Height));
                }
                else
                {
                    _details.Arrange(new Rect(0, 0, finalSize.Width, _details.DesiredSize.Height));
                    _actions.Arrange(new Rect(0, _details.DesiredSize.Height + DiscoverCardLayout.Spacing,
                        finalSize.Width, _actions.DesiredSize.Height));
                }
                return finalSize;
            }
        }

        /// <summary>Refreshes one card in place. Focus moves only if that exact card is about to lose its focused action.</summary>
        private void UpdateDiscoverCard(DiscoverCardView v)
        {
            bool it = StartItalian;
            DiscoverEntry e = v.Entry;
            MediaDiscoverTransfer.Observation? media = DiscoverMediaTransfer(e);
            // Text recommendations have no exact reviewed transfer handle. Only
            // Downloads can control their jobs; a similar filename is not authority.
            ModelDownloadStatus? job = media?.Job;
            long done = job?.BytesDownloaded ?? 0;
            DiscoverDiskCheck disk = ModelDiscoverPolicy.CheckDisk(e.SizeBytes, done,
                _storageBudget?.DestinationFreeBytes, _storageBudget?.QuotaHeadroomBytes);
            ModelDiscoverPolicy.CardState state = (media is null ? null : MediaDiscoverTransfer.Describe(media, it))
                ?? ModelDiscoverPolicy.DescribeCard(e, job, _discoverInternetOn, disk, it);

            v.Job = job;
            v.Action = state.Primary;
            v.Title.Text = e.Title + (e.Curated ? string.Empty : T("  (from Hugging Face)", "  (da Hugging Face)"));
            string facts = ModelDiscoverPolicy.Facts(e, it);
            if (e.LocalFile is { } local) facts += " · " + local.FileName;
            string extraFacts = ModelDiscoverPolicy.ConfidenceLabel(e.EstimateConfidence, it)
                + " · " + ModelDiscoverPolicy.LicenseBadge(e.LicenseStatus, e.DeclaredLicense, it)
                + (e.HasVisionProjector ? T(" · Projector listed", " · Proiettore elencato") : string.Empty);
            v.Facts.Text = string.IsNullOrEmpty(facts) ? extraFacts : facts + " · " + extraFacts;
            v.Facts.Visibility = Visibility.Visible;
            v.Description.Text = e.Description;
            v.Description.Visibility = string.IsNullOrWhiteSpace(e.Description) ? Visibility.Collapsed : Visibility.Visible;
            UpdateDiscoverSpeed(v);
            v.State.Text = state.Headline;
            v.AutomationFacts = facts;
            UpdateDiscoverFit(v, DateTime.UtcNow);
            v.Fix.Text = state.Fix;
            v.Fix.Visibility = state.Fix.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            v.Bar.Visibility = state.Progress.HasValue && state.Primary is ModelDiscoverPolicy.CardAction.Pause or ModelDiscoverPolicy.CardAction.Resume
                ? Visibility.Visible : Visibility.Collapsed;
            if (state.Progress.HasValue) v.Bar.Value = state.Progress.Value;

            (string label, bool enabled) = state.Primary switch
            {
                ModelDiscoverPolicy.CardAction.Download => (T("Download", "Scarica") + (e.SizeBytes > 0 ? " (" + ModelDiscoverPolicy.FormatSize(e.SizeBytes) + ")" : string.Empty), true),
                ModelDiscoverPolicy.CardAction.Resume => (T("Resume", "Riprendi"), true),
                ModelDiscoverPolicy.CardAction.Pause => (T("Pause", "Pausa"), true),
                ModelDiscoverPolicy.CardAction.Use => (DiscoverUseLabel(e, compact: false),
                    ModelDiscoverPolicy.SpecialistProfile(e.Task) is null || CanRevealDiscoverTaskProfile(e)),
                ModelDiscoverPolicy.CardAction.GoOnline => (T("Open settings", "Apri impostazioni"), true),
                ModelDiscoverPolicy.CardAction.ConfigureSpeech => (ModelDiscoverPolicy.SpeechSettingsActionLabel(e, it), true),
                _ => (state.IsProblem ? T("Unavailable", "Non disponibile") : T("Not available", "Non disponibile"), false)
            };
            if (ModelDiscoverPolicy.IsDiscoveredVisionTextOnly(e) && state.Primary == ModelDiscoverPolicy.CardAction.Download)
                label = T("Review text weight download", "Verifica il download dei pesi di testo");
            else if (e.Task == DiscoverTask.Uncensored && state.Primary == ModelDiscoverPolicy.CardAction.Download)
                label = T("Download (unfiltered)", "Scarica (senza filtri)") + (e.SizeBytes > 0 ? " · " + ModelDiscoverPolicy.FormatSize(e.SizeBytes) : string.Empty);
            v.PrimaryLabel.Text = label;
            AutomationProperties.SetName(v.Primary, label + " " + e.Title);
            bool canCancel = job != null && (ModelDownloadStatusPolicy.IsActive(job.Status) || job.Status == "paused");
            PreserveDiscoverTransferFocus(v, primaryAvailable: enabled, cancelAvailable: canCancel);
            v.Primary.IsEnabled = enabled;
            v.Cancel.Visibility = canCancel ? Visibility.Visible : Visibility.Collapsed;
            AutomationProperties.SetName(v.Cancel, T("Cancel the download of ", "Annulla il download di ") + e.Title);
        }

        private void PreserveDiscoverTransferFocus(DiscoverCardView card, bool primaryAvailable, bool cancelAvailable,
            bool preferSearch = false)
        {
            if (primaryAvailable && cancelAvailable || !OwnsDiscoverOnlineView()
                || XamlRoot is not { } root || !card.Root.IsLoaded || !ReferenceEquals(card.Root.XamlRoot, root)
                || !_discoverCards.TryGetValue(card.Entry.Id, out DiscoverCardView? visible) || !ReferenceEquals(visible, card))
                return;

            bool CanFocus(Control control) => control.IsLoaded && control.IsEnabled
                && control.Visibility == Visibility.Visible && ReferenceEquals(control.XamlRoot, root);

            object? focused = FocusManager.GetFocusedElement(root);
            bool retiringCancel = !cancelAvailable && ReferenceEquals(focused, card.Cancel) && CanFocus(card.Cancel);
            if (!retiringCancel && (primaryAvailable || !ReferenceEquals(focused, card.Primary) || !CanFocus(card.Primary)))
                return;

            // During an in-place update the primary action can remain on the
            // same card. Explicit transfers can refresh the entire result set:
            // use the retained search and never select a destructive action.
            if (retiringCancel && !preferSearch && primaryAvailable && CanFocus(card.Primary)
                && card.Primary.Focus(FocusState.Programmatic))
                return;
            if (ReferenceEquals(FocusManager.GetFocusedElement(root), focused) && CanFocus(_discoverSearch))
                _discoverSearch.Focus(FocusState.Programmatic);
        }

        private void UpdateDiscoverFit(DiscoverCardView card, DateTime nowUtc)
        {
            DiscoverEntry entry = card.Entry;
            DiscoverObservedDedicatedFit? measured = ModelDiscoverPolicy.CurrentObservedDedicatedFit(entry, nowUtc);
            if (entry.ObservedDedicatedFit is { } owned && !card.DedicatedFitRetired)
            {
                if (card.DedicatedFitLifetime is null)
                {
                    card.DedicatedFitLifetime = new(owned.StatusCheckedUtc, nowUtc);
                    card.DedicatedFitPresentedAt = Stopwatch.GetTimestamp();
                }
                card.DedicatedFitRetired = !card.DedicatedFitLifetime.IsCurrent(nowUtc,
                    Stopwatch.GetElapsedTime(card.DedicatedFitPresentedAt));
            }
            string label = card.DedicatedFitRetired ? ModelDiscoverPolicy.ExpiredDedicatedFitLabel(StartItalian)
                : ModelDiscoverPolicy.BrowseFitLabel(entry, StartItalian, nowUtc);
            if (entry.Task == DiscoverTask.Vision || entry.HasVisionProjector)
                label = T("Text only: ", "Solo testo: ") + label + " · "
                    + T("Vision fit not verified here.", "Compatibilità Vision non verificata qui.");
            DiscoverFit fit = card.DedicatedFitRetired ? DiscoverFit.Unknown : measured?.Fit ?? entry.Fit;
            string line = ModelDiscoverPolicy.FitGlyph(fit) + " " + label;
            if (card.Fit.Text != line) card.Fit.Text = line;
            string name = entry.Title + ". " + card.AutomationFacts + ". " + label + ". " + card.State.Text;
            if (AutomationProperties.GetName(card.Root) != name) AutomationProperties.SetName(card.Root, name);
        }

        // A speed result belongs only to a currently rendered card and is not an input to automatic
        // routing, activation, recommendation ranking, or any persistent model preference.
        private DiscoverSpeedTarget? CurrentDiscoverSpeedTarget(DiscoverEntry entry)
        {
            if (_catalogStale || CorporateMode.IsActive || _discoveryCatalog is not { } catalog) return null;
            DiscoverSpeedTarget? target = ModelDiscoverPolicy.BindVerifiedSpeed(entry, _managedModels, catalog.Candidates);
            return target is not null && catalog.Candidates.Any(candidate => candidate.Key == target.CandidateKey
                && IsCandidatePinnedSourceValid(candidate, target.LocalFile.FileName)) ? target : null;
        }

        private GeneralChatCandidateReview? CurrentDiscoverInstalledFileCheck(DiscoverEntry entry)
        {
            if (_catalogStale || CorporateMode.IsActive || _discoveryCatalog is not { } catalog
                || ModelDiscoverPolicy.BindDiscoverInstalledFileCheck(entry, _managedModels, catalog.Candidates,
                    DateTime.UtcNow) is not { } review
                || !catalog.Candidates.Any(candidate => candidate.Key == review.File.CandidateKey
                    && IsCandidatePinnedSourceValid(candidate, review.File.LocalFile.FileName)))
                return null;
            return review;
        }

        private void AttachDiscoverInstalledFileCheck(StackPanel details, DiscoverCardView card)
        {
            DiscoverEntry entry = card.Entry;
            if (CurrentDiscoverInstalledFileCheck(entry) is not { } review
                || ReviewedDiscoverInventoryPeer(entry) is not { } peer) return;
            int generation = _refreshGeneration;
            object visit = _discoverOnlineVisit;
            AddInstalledCandidateFileCheck(details, review, peer, "ModelHub_Discover_CheckInstalledFile_",
                () => _activeTab == ModelHubTab.Discover && ReferenceEquals(visit, _discoverOnlineVisit)
                    && _discoverCards.TryGetValue(entry.Id, out DiscoverCardView? active)
                    && ReferenceEquals(active, card),
                () => !_refreshBusy && _refreshGeneration == generation
                    && ReviewedDiscoverInventoryPeer(entry) == peer && CurrentDiscoverInstalledFileCheck(entry) == review,
                () => _discoverSpeedRead is not null);
        }

        private WorkflowQueueIdentity? ReviewedDiscoverInventoryPeer(DiscoverEntry entry) =>
            _discoverReviewedPeers.TryGetValue(entry, out WorkflowQueueIdentity? reviewedPeer)
                && TryGetShortlistInventoryPeer() == reviewedPeer ? reviewedPeer : null;

        private string DiscoverSpeedCoreChanged() => T(
            "Refresh Model Hub to verify this file on the current Core.",
            "Aggiorna il Centro modelli per verificare questo file con il Core attuale.");

        private string NoVerifiedDiscoverSpeed() => ModelDiscoverPolicy.SpeedText(null, false, StartItalian);

        private bool OwnsDiscoverSpeedRead(DiscoverCardView card) => ReferenceEquals(_discoverSpeedReadCard, card)
            && !_refreshBusy && IsLoaded && Visibility == Visibility.Visible && _activeTab == ModelHubTab.Discover
            && _discoverCards.TryGetValue(card.Entry.Id, out DiscoverCardView? current)
            && ReferenceEquals(current, card);

        private void UpdateDiscoverSpeed(DiscoverCardView card)
        {
            bool canCancel = OwnsDiscoverSpeedRead(card) && _discoverSpeedRead is { Token.IsCancellationRequested: false };
            string label = canCancel ? T("Cancel speed check", "Annulla verifica velocità")
                : T("Check measured speed", "Verifica velocità misurata");
            card.CheckSpeed.Content = WrappedCardActionLabel(label);
            AutomationProperties.SetName(card.CheckSpeed, label);
            card.CheckSpeed.Visibility = card.SpeedTarget is null ? Visibility.Collapsed : Visibility.Visible;
            card.CheckSpeed.IsEnabled = card.SpeedTarget is not null && (canCancel || _discoverSpeedRead is null && !_refreshBusy);
            card.Speed.Text = card.SpeedStatus ?? NoVerifiedDiscoverSpeed();
        }

        private void InvalidateDiscoverSpeed(string? candidateKey = null)
        {
            if (candidateKey is null || _discoverSpeedReadCandidateKey == candidateKey)
                _discoverSpeedRead?.Retire();
            foreach (DiscoverCardView card in _discoverCards.Values)
            {
                if (candidateKey is not null && card.SpeedTarget?.CandidateKey != candidateKey) continue;
                card.SpeedStatus = null;
                card.SpeedDisplayScope = null;
                UpdateDiscoverSpeed(card);
            }
        }

        private void RetireChangedDiscoverSpeedDisplays()
        {
            DiscoverCardView[] displayed = _discoverCards.Values.Where(card =>
                card.Root.IsLoaded && card.SpeedDisplayScope is not null).ToArray();
            if (displayed.Length == 0) return;
            // One passive process observation for the whole visible poll. No
            // restart, download service, benchmark or evidence request here.
            WorkflowQueueIdentity? current = PaRuXServerController.TryReadReviewedCoreIdentity();
            foreach (DiscoverCardView card in displayed)
            {
                if (card.SpeedDisplayScope is not { } scope || scope.TryRetain(CurrentDiscoverSpeedTarget(card.Entry),
                        ReviewedDiscoverInventoryPeer(card.Entry), current)) continue;
                card.SpeedDisplayScope = null;
                card.SpeedStatus = current != scope.Peer || ReviewedDiscoverInventoryPeer(card.Entry) != scope.Peer
                    ? DiscoverSpeedCoreChanged() : NoVerifiedDiscoverSpeed();
                UpdateDiscoverSpeed(card);
            }
        }

        private async Task CheckDiscoverSpeedAsync(DiscoverCardView card)
        {
            if (_discoverSpeedRead is { } pending)
            {
                if (pending.TryStopFromOwner(OwnsDiscoverSpeedRead(card)))
                {
                    card.SpeedStatus = T("Cancelling the speed check…", "Annullamento della verifica della velocità…");
                    UpdateDiscoverSpeed(card);
                }
                return;
            }

            if (_refreshBusy || card.SpeedTarget is not { } target
                || !IsLoaded || Visibility != Visibility.Visible || _activeTab != ModelHubTab.Discover
                || !_discoverCards.TryGetValue(card.Entry.Id, out DiscoverCardView? active)
                || !ReferenceEquals(active, card))
                return;
            if (_candidateLocalFileCheckInFlight)
            {
                card.SpeedDisplayScope = null;
                card.SpeedStatus = T("A local evidence check is already running. Try again when it finishes.",
                    "È già in corso una verifica locale. Riprova quando è terminata.");
                UpdateDiscoverSpeed(card);
                return;
            }
            card.SpeedDisplayScope = null;
            if (CurrentDiscoverSpeedTarget(card.Entry) != target)
            {
                card.SpeedTarget = null;
                card.SpeedStatus = T("Model or catalog changed. Refresh before checking speed.",
                    "Il modello o il catalogo è cambiato. Aggiorna prima di verificare la velocità.");
                UpdateDiscoverSpeed(card);
                return;
            }

            if (ReviewedDiscoverInventoryPeer(card.Entry) is not { } reviewedCore)
            {
                card.SpeedStatus = DiscoverSpeedCoreChanged();
                UpdateDiscoverSpeed(card);
                return;
            }

            using var request = new PreparedEvidenceReadLifetime(CancellationToken.None, TimeSpan.FromSeconds(35));
            _discoverSpeedRead = request;
            _discoverSpeedReadCard = card;
            _discoverSpeedReadCandidateKey = target.CandidateKey;
            int generation = _refreshGeneration;
            card.SpeedStatus = T("Checking existing evidence… No benchmark will start.",
                "Controllo le misure esistenti… Non verrà avviato un benchmark.");
            foreach (DiscoverCardView visible in _discoverCards.Values) UpdateDiscoverSpeed(visible);

            bool OwnsCard() => generation == _refreshGeneration && OwnsDiscoverSpeedRead(card)
                && ReferenceEquals(_discoverSpeedRead, request) && CurrentDiscoverSpeedTarget(card.Entry) == target;
            bool MayPublish() => !request.Token.IsCancellationRequested && OwnsCard();
            bool ReviewedCoreChanged() => ReviewedDiscoverInventoryPeer(card.Entry) != reviewedCore
                || PaRuXServerController.TryReadReviewedCoreIdentity() != reviewedCore;

            try
            {
                // Core and Desktop are on the same host. A saved measurement may be old;
                // its verification must have happened during this exact read.
                DateTime requestedUtc = DateTime.UtcNow;
                DiscoverSpeedRead response = await ModelDownloadClient.Current.ReadVerifiedCandidateSpeedAsync(
                    target, reviewedCore, request.Token);
                if (!MayPublish()) return;
                DateTime receivedUtc = DateTime.UtcNow;
                if (response.Status == "review_core_changed" || ReviewedCoreChanged())
                    card.SpeedStatus = DiscoverSpeedCoreChanged();
                else if (ModelDiscoverPolicy.IsVerifiedSpeedFor(target, response, requestedUtc, receivedUtc))
                {
                    DiscoverSpeedObservation observation = response.Observation!;
                    card.SpeedDisplayScope = new(target, reviewedCore);
                    string speed = ModelDiscoverPolicy.SpeedText(observation.DecodeTokensPerSecond, true, StartItalian);
                    card.SpeedStatus = speed + " · " + ModelDiscoverPolicy.SpeedEvidenceDatesText(
                        observation.RecordedUtc, observation.VerifiedUtc!.Value, StartItalian);
                }
                else if (ModelDiscoverPolicy.IsCensoredSpeedFor(target, response, requestedUtc, receivedUtc))
                {
                    card.SpeedDisplayScope = new(target, reviewedCore);
                    card.SpeedStatus = T("The latest matching fixed chat test reached the answer limit. No comparable speed is shown.",
                        "L’ultimo test chat fisso corrispondente ha raggiunto il limite della risposta. Nessuna velocità comparabile disponibile.")
                        + " · " + ModelDiscoverPolicy.SpeedEvidenceDatesText(response.Observation!.RecordedUtc,
                            response.Observation.VerifiedUtc!.Value, StartItalian);
                }
                else
                {
                    card.SpeedStatus = response.Status switch
                    {
                        "gaming" => T("Speed check unavailable during Gaming Mode. Try again when done.",
                            "Verifica non disponibile in modalità Gaming. Riprova dopo il gioco."),
                        "busy" => T("Another speed check is busy. Try again shortly.",
                            "Un'altra verifica è in corso. Riprova tra poco."),
                        _ => NoVerifiedDiscoverSpeed()
                    };
                }
            }
            catch (OperationCanceledException) when (request.Token.IsCancellationRequested) { }
            catch (Exception)
            {
                if (MayPublish())
                    card.SpeedStatus = ReviewedCoreChanged() ? DiscoverSpeedCoreChanged()
                        : T("Could not verify speed. Try again.", "Velocità non verificata. Riprova.");
            }
            finally
            {
                if (!OwnsCard() || request.Token.IsCancellationRequested) card.SpeedDisplayScope = null;
                if (!OwnsCard()) card.SpeedStatus = null;
                else if (request.OwnerStopRequested)
                    card.SpeedStatus = T("Speed check cancelled.", "Verifica della velocità annullata.");
                else if (request.Token.IsCancellationRequested) card.SpeedStatus = null;
                _discoverSpeedRead = null;
                _discoverSpeedReadCard = null;
                _discoverSpeedReadCandidateKey = null;
                foreach (DiscoverCardView visible in _discoverCards.Values) UpdateDiscoverSpeed(visible);
            }
        }

        // ---- Actions ---------------------------------------------------------------------------------------------------

        private MediaDiscoverTransfer.Observation? DiscoverMediaTransfer(DiscoverEntry entry) =>
            _discoverMediaSource.TryGetValue(entry.Id, out RecommendedCheckpoint? offer)
                ? MediaDiscoverTransfer.Observe(offer, _downloadJobs) : null;

        private bool OwnsDiscoverTransfer(DiscoverCardView card) =>
            IsLoaded && Visibility == Visibility.Visible && _activeTab == ModelHubTab.Discover && !_refreshBusy
                && _discoverCards.TryGetValue(card.Entry.Id, out DiscoverCardView? current) && ReferenceEquals(current, card)
                && DiscoverMediaTransfer(card.Entry)?.Authorizes(card.Job) == true;

        private async Task DiscoverPrimaryAsync(DiscoverCardView v)
        {
            try
            {
                switch (v.Action)
                {
                    case ModelDiscoverPolicy.CardAction.Download:
                        await DiscoverDownloadAsync(v.Entry, v.Primary);
                        break;
                    case ModelDiscoverPolicy.CardAction.Pause when v.Job != null && OwnsDiscoverTransfer(v):
                        await ModelDownloadClient.Current.PauseDownloadAsync(v.Job.Id, CancellationToken.None);
                        _discoverStatus.Text = T("Paused. The part already downloaded is kept.", "In pausa. La parte già scaricata è conservata.");
                        await RefreshAllAsync();
                        break;
                    case ModelDiscoverPolicy.CardAction.Resume when v.Job != null && OwnsDiscoverTransfer(v):
                    {
                        DiscoverDiskCheck disk = ModelDiscoverPolicy.CheckDisk(v.Entry.SizeBytes > 0 ? v.Entry.SizeBytes : v.Job.TotalBytes,
                            v.Job.BytesDownloaded, _storageBudget?.DestinationFreeBytes, _storageBudget?.QuotaHeadroomBytes);
                        if (!disk.CanStart) { _discoverStatus.Text = ModelDiscoverPolicy.DiskText(disk, StartItalian); break; }
                        PreserveDiscoverTransferFocus(v, primaryAvailable: false, cancelAvailable: true);
                        v.Primary.IsEnabled = false;
                        await ModelDownloadClient.Current.StartDownloadAsync(
                            new ModelDownloadRequest { ResumeFromDownloadId = v.Job.Id }, CancellationToken.None);
                        _discoverStatus.Text = T("Resuming from where it stopped.", "Riprendo da dove si era fermato.");
                        await RefreshAllAsync();
                        break;
                    }
                    case ModelDiscoverPolicy.CardAction.ConfigureSpeech:
                        OpenAudioDestination(v.Entry);
                        break;
                    case ModelDiscoverPolicy.CardAction.Use:
                        await DiscoverUseAsync(v.Entry, v.Primary, () =>
                            _discoverCards.TryGetValue(v.Entry.Id, out DiscoverCardView? visible) && ReferenceEquals(visible, v));
                        break;
                    case ModelDiscoverPolicy.CardAction.GoOnline:
                        App.MainWin?.ShowSettings();
                        break;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _discoverStatus.Text = T("That did not work: ", "Non è riuscito: ") + CustomCheckpointPresenter.ExtractServerError(ex.Message)
                    + " " + T("Check the Downloads tab for details, then try again.", "Controlla la scheda Download per i dettagli, poi riprova.");
                v.Primary.IsEnabled = true;
            }
        }

        private async Task DiscoverCancelAsync(DiscoverCardView v)
        {
            if (v.Job == null || !OwnsDiscoverTransfer(v)) return;
            try
            {
                PreserveDiscoverTransferFocus(v, primaryAvailable: true, cancelAvailable: false, preferSearch: true);
                v.Cancel.IsEnabled = false;
                await ModelDownloadClient.Current.CancelDownloadAsync(v.Job.Id, CancellationToken.None);
                _discoverStatus.Text = T("Cancelled. You can resume it later from where it stopped.", "Annullato. Puoi riprenderlo più tardi da dove si è fermato.");
                await RefreshAllAsync();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _discoverStatus.Text = T("Could not cancel: ", "Impossibile annullare: ") + ex.Message;
            }
            finally { v.Cancel.IsEnabled = true; }
        }

        /// <summary>One click starts the Hub's own flow: it resolves the quantisation that suits this PC, shows the licence and the
        /// complete plan once for confirmation (never skipped), checks the disk and then downloads with SHA-256 verification.</summary>
        private async Task DiscoverDownloadAsync(DiscoverEntry entry, Button trigger)
        {
            Func<bool>? stillOwnsSource = null;
            if (entry.Online && entry.Id.StartsWith("hf:", StringComparison.Ordinal))
            {
                if (_discoverOnline.Current is not { } lease
                    || !_discoverEntries.Any(visible => ReferenceEquals(visible, entry))) return;
                stillOwnsSource = () => OwnsDiscoverOnlineView() && _discoverInternetOn
                    && _discoverOnline.Owns(lease, _discoverSearch.Text ?? string.Empty);
                if (!stillOwnsSource()) return;
            }

            DiscoverDiskCheck disk = ModelDiscoverPolicy.CheckDisk(entry.SizeBytes, 0,
                _storageBudget?.DestinationFreeBytes, _storageBudget?.QuotaHeadroomBytes);
            if (!disk.CanStart)
            {
                _discoverStatus.Text = ModelDiscoverPolicy.DiskText(disk, StartItalian);
                return;
            }
            if (disk.Verdict == DiskVerdict.Tight) _discoverStatus.Text = ModelDiscoverPolicy.DiskText(disk, StartItalian);
            trigger.IsEnabled = false;
            try
            {
                if (entry.Task == DiscoverTask.Audio)
                {
                    OpenAudioDestination(entry);
                    return;
                }
                if (_discoverMediaSource.TryGetValue(entry.Id, out RecommendedCheckpoint? checkpoint))
                    await DownloadMediaCheckpointAsync(checkpoint, trigger);
                else if (_discoverTextSource.TryGetValue(entry.Id, out RecommendedModel? model))
                    await ChooseRecommendedFileAsync(model, stillOwnsSource);
                await RefreshAllAsync();
            }
            finally { trigger.IsEnabled = true; }
        }

        private string DiscoverUseLabel(DiscoverEntry entry, bool compact) =>
            ModelDiscoverPolicy.SpecialistProfile(entry.Task) is { } profile
                ? T("Open task profile: ", "Apri profilo d’uso: ") + RoleProfilePolicy.Title(profile, StartItalian)
                : entry.Task is DiscoverTask.Image or DiscoverTask.Video
                    ? T("Open in Image & video", "Apri in Immagini e video")
                    : IsSplitDiscoverFile(entry) ? T("Open Chat models", "Apri Modelli di chat")
                    : compact ? T("Use", "Usa") : T("Use in Chat", "Usa in Chat");

        private (RecommendedModel Source, IReadOnlyList<ManagedModelInfo> Models, WorkflowQueueIdentity Peer)?
            CurrentDiscoverSpecialistInventory(DiscoverEntry entry, bool recheckPeer)
        {
            if (CorporateMode.IsActive || !_discoverReviewedPeers.TryGetValue(entry, out var peer)
                || _discoverReviewedInventory is not { } inventory || inventory.Peer != peer
                || !ReferenceEquals(inventory.Models, _managedModels)
                || (recheckPeer && PaRuXServerController.TryReadReviewedCoreIdentity() != peer)
                || !_discoverTextSource.TryGetValue(entry.Id, out var source)) return null;
            return (source, inventory.Models, peer);
        }

        private (DiscoverTaskProfileTarget Target, WorkflowQueueIdentity Peer)? CurrentDiscoverTaskProfile(DiscoverEntry entry,
            bool recheckPeer = true) =>
            CurrentDiscoverSpecialistInventory(entry, recheckPeer) is { } scope
            && ModelDiscoverPolicy.BindTaskProfile(entry, scope.Source, scope.Models) is { } target
                ? (target, scope.Peer) : null;

        private bool CanRevealDiscoverTaskProfile(DiscoverEntry entry) =>
            CurrentDiscoverTaskProfile(entry, recheckPeer: false) is { } scope && _roleProfilePanel is { } profiles
            && profiles.IsLoaded && ReferenceEquals(profiles.XamlRoot, XamlRoot)
            && profiles.CanRevealTaskProfile(scope.Target, scope.Peer, recheckPeer: false);

        private bool CurrentSpecialistChatChoice(DiscoverEntry entry, bool recheckPeer = true) =>
            CurrentDiscoverSpecialistInventory(entry, recheckPeer) is { } scope
            && ModelDiscoverPolicy.CanChooseSpecialistInChat(entry, scope.Source, scope.Models);

        private void RevealDiscoverTaskProfile(DiscoverEntry entry, Button source, Func<bool> current)
        {
            if (!current() || !source.IsLoaded || !source.IsEnabled || XamlRoot is not { } root || !ReferenceEquals(source.XamlRoot, root)
                || CurrentDiscoverTaskProfile(entry) is not { } scope
                || _roleProfilePanel is not { } profiles || !ReferenceEquals(profiles.XamlRoot, root)
                || !profiles.CanRevealTaskProfile(scope.Target, scope.Peer)) return;
            SelectMountedTaskProfiles();
            if (_activeTab == ModelHubTab.Start && ReferenceEquals(_roleProfilePanel, profiles)
                && ReferenceEquals(profiles.XamlRoot, root) && ReferenceEquals(XamlRoot, root)
                && CurrentDiscoverTaskProfile(entry) is { } established && established.Peer == scope.Peer
                && established.Target.Profile == scope.Target.Profile
                && ModelDiscoverPolicy.MatchesTaskProfileInventory(scope.Target, _managedModels))
                _ = profiles.RevealTaskProfile(scope.Target, scope.Peer);
        }

        private async Task DiscoverUseAsync(DiscoverEntry entry, Button trigger, Func<bool> ownsControl, bool explicitChat = false)
        {
            int generation = _refreshGeneration;
            bool IsCurrent() => IsLoaded && Visibility == Visibility.Visible && _activeTab == ModelHubTab.Discover
                && generation == _refreshGeneration && !_refreshBusy && ownsControl()
                && _discoverEntries.Any(visible => ReferenceEquals(visible, entry));
            if (_discoverUseInFlight || !IsCurrent()) return;
            if (ModelDiscoverPolicy.SpecialistProfile(entry.Task) is not null)
            {
                if (!explicitChat) { RevealDiscoverTaskProfile(entry, trigger, IsCurrent); return; }
                if (!CurrentSpecialistChatChoice(entry)) return;
            }
            if (entry.Task is DiscoverTask.Image or DiscoverTask.Video)
            {
                ShowHubTab(ModelHubTab.Media);
                return;
            }
            if (entry.Task == DiscoverTask.Audio)
            {
                OpenAudioDestination(entry);
                return;
            }
            if (entry.Task == DiscoverTask.Embeddings)
            {
                _discoverStatus.Text = T("Embedding models are used automatically for document search. Nothing to switch here.",
                    "I modelli di embedding vengono usati in automatico per la ricerca nei documenti. Qui non c'è nulla da cambiare.");
                return;
            }
            // Discover has no per-shard timestamps. Hand off this set to the
            // existing manual Chat picker rather than claiming exact review.
            if (IsSplitDiscoverFile(entry))
            {
                ShowHubTab(ModelHubTab.Text);
                _status.Text = T("Choose the split model from the installed Chat models.",
                    "Scegli il modello in più file dall’elenco dei modelli di chat installati.");
                return;
            }

            if (entry.LocalFile is not { } reviewed
                || ModelDiscoverPolicy.ResolveBoundInstalledFile(reviewed, _managedModels) is not { } file)
            {
                _discoverStatus.Text = T("This file is no longer available. Refresh Model Hub and review it again.",
                    "Il file non è più disponibile. Aggiorna Model Hub e controllalo di nuovo.");
                return;
            }

            if (!_discoverReviewedPeers.TryGetValue(entry, out WorkflowQueueIdentity? reviewedPeer)
                || _discoverReviewedInventory is not { } currentInventory
                || !ReferenceEquals(currentInventory.Models, _managedModels) || currentInventory.Peer != reviewedPeer)
            {
                _discoverStatus.Text = T("Refresh Model Hub to review this file on the current Core.",
                    "Aggiorna Model Hub per verificare questo file con il Core attuale.");
                return;
            }

            XamlRoot? dialogRoot = XamlRoot;
            string? capturedSelection = SettingsStore.Current.Data.ChatModelSelection;
            bool OwnsDialog() => dialogRoot is not null && IsCurrent() && trigger.IsLoaded
                && ReferenceEquals(XamlRoot, dialogRoot) && ReferenceEquals(trigger.XamlRoot, dialogRoot);
            bool OwnsReview() => OwnsDialog()
                && capturedSelection == SettingsStore.Current.Data.ChatModelSelection
                && PaRuXServerController.TryReadReviewedCoreIdentity() == reviewedPeer
                && _discoverReviewedPeers.TryGetValue(entry, out var currentPeer) && currentPeer == reviewedPeer
                && _discoverReviewedInventory is { } inventory && inventory == currentInventory
                && ReferenceEquals(inventory.Models, _managedModels)
                && ModelDiscoverPolicy.ResolveBoundInstalledFile(reviewed, _managedModels) is { } currentFile
                && ReferenceEquals(currentFile, file);

            void ReportRetired()
            {
                if (OwnsDialog())
                    _discoverStatus.Text = T("The file or Chat selection changed. Review it again before using it.",
                        "Il file o la selezione della Chat è cambiato. Controllalo di nuovo prima di usarlo.");
            }

            void ReportUnconfirmed()
            {
                if (OwnsDialog())
                    _discoverStatus.Text = T("The selection was not confirmed. Check the current model in Chat before trying again.",
                        "La selezione non è stata confermata. Controlla il modello attuale in Chat prima di riprovare.");
            }

            if (!OwnsReview()) { ReportRetired(); return; }
            _discoverUseInFlight = true;
            trigger.IsEnabled = false;
            using var lifetime = new CancellationTokenSource();
            RoutedEventHandler cancel = (_, _) => lifetime.Cancel();
            trigger.Unloaded += cancel;
            bool intentCaptured = false;
            bool dispatched = false;
            try
            {
                var client = ModelRoutingClient.Current;
                string intent = await client.ReadReviewedSelectionIntentAsync(reviewedPeer, lifetime.Token);
                intentCaptured = true;
                if (!OwnsReview() || lifetime.IsCancellationRequested) { ReportRetired(); return; }

                var confirm = new ContentDialog
                {
                    Title = T("Use this installed model manually in Chat?", "Usare questo modello installato manualmente in Chat?"),
                    XamlRoot = dialogRoot,
                    PrimaryButtonText = T("Use in Chat", "Usa in Chat"),
                    CloseButtonText = T("Cancel", "Annulla"),
                    DefaultButton = ContentDialogButton.Close,
                    Content = new TextBlock
                    {
                        Text = file.FileName + "\n\n" + T(
                            "This saves a manual Chat choice. It does not start the model, verify its bytes, or change Auto recommendations.",
                            "Salva una scelta manuale per la Chat. Non avvia il modello, non ne verifica i byte e non cambia i consigli automatici."),
                        TextWrapping = TextWrapping.Wrap
                    }
                };
                AutomationProperties.SetAutomationId(confirm, "ModelHub_DiscoverReviewedUseDialog");
                if (await confirm.ShowAsync() != ContentDialogResult.Primary) return;
                if (!OwnsReview() || lifetime.IsCancellationRequested) { ReportRetired(); return; }

                dispatched = true;
                ChatRoutingPreferenceDto result = await client.UseReviewedLocalModelWithIntentAsync(
                    reviewed, reviewedPeer, intent, lifetime.Token);
                if (!OwnsReview() || lifetime.IsCancellationRequested
                    || result.Mode != RouteMode.Manual || result.ManualModelFileName != file.FileName
                    || result.Selector != "parux-manual:" + file.FileName)
                {
                    ReportUnconfirmed();
                    return;
                }
                SettingsStore.Current.Data.ChatModelSelection = result.Selector;
                SettingsStore.Current.Data.ChatModelRecents = ChatModelPickerPolicy.RecordRecent(
                    SettingsStore.Current.Data.ChatModelRecents, file.FileName);
                SettingsStore.Current.Save();
                App.MainWin?.ShowChat();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                if (dispatched) ReportUnconfirmed();
                else if (OwnsReview() && !intentCaptured && !lifetime.IsCancellationRequested)
                    _discoverStatus.Text = T(
                        "Could not verify the current Chat selection. Update Core if needed, or re-save the current choice in Chat and review again.",
                        "Impossibile verificare la selezione della Chat. Aggiorna Core se necessario, oppure salva di nuovo la scelta attuale nella Chat e ripeti la verifica.");
                else ReportRetired();
            }
            finally
            {
                trigger.Unloaded -= cancel;
                _discoverUseInFlight = false;
                if (OwnsDialog()) trigger.IsEnabled = true;
            }
        }

        private static string AudioCapabilityOf(DiscoverEntry entry)
        {
            const string prefix = "audio:";
            if (!entry.Id.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return string.Empty;
            int separator = entry.Id.IndexOf(':', prefix.Length);
            return separator > prefix.Length ? entry.Id[prefix.Length..separator] : string.Empty;
        }

        private void OpenAudioDestination(DiscoverEntry entry)
        {
            var speechRoute = ModelDiscoverPolicy.SpeechRouteFor(entry);
            if (speechRoute != ModelDiscoverPolicy.SpeechDestination.None)
            {
                App.MainWin?.ShowSpeechAudioSettings(speechRoute);
                return;
            }

            string capability = AudioCapabilityOf(entry);
            if (capability == ModelCapabilityIds.AudioMusic)
            {
                App.MainWin?.ShowMusicCreate();
                return;
            }

            if (capability is ModelCapabilityIds.AudioSpeak or ModelCapabilityIds.AudioTranscribe)
            {
                App.MainWin?.ShowSpeechAudioSettings();
                return;
            }

            _discoverStatus.Text = T("Audio models are configured in Settings > Speech & Audio or Create > Music.",
                "I modelli audio si configurano in Impostazioni > Voce e audio oppure Crea > Musica.");
        }

        private bool OwnsDiscoverOnlineView() => IsLoaded && Visibility == Visibility.Visible
            && _activeTab == ModelHubTab.Discover && !CorporateMode.IsActive;

        private void RetireDiscoverOnlineSearch(bool endVisit = false)
        {
            _discoverOnline.Retire();
            _discoverOnlineRequest.Invalidate();
            _discoverSearching = false;
            if (endVisit) _discoverOnlineVisit = new object();
        }

        private async void OnDiscoverSearchKeyDown(object sender, KeyRoutedEventArgs e)
        {
            if (e.Handled || e.Key != Windows.System.VirtualKey.Enter || e.KeyStatus.WasKeyDown
                || !OwnsDiscoverOnlineView() || XamlRoot is not { } root
                || !ReferenceEquals(sender, _discoverSearch) || !_discoverSearch.IsLoaded || !_discoverSearch.IsEnabled
                || !ReferenceEquals(_discoverSearch.XamlRoot, root) || !ReferenceEquals(FocusManager.GetFocusedElement(root), _discoverSearch)
                || !_discoverSearchButton.IsLoaded || !_discoverSearchButton.IsEnabled
                || !ReferenceEquals(_discoverSearchButton.XamlRoot, root)
                || !_discoverInternetKnown || !_discoverInternetOn || _discoverSearching
                || string.IsNullOrWhiteSpace(_discoverSearch.Text)) return;

            static bool Down(Windows.System.VirtualKey key) =>
                (Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(key)
                    & Windows.UI.Core.CoreVirtualKeyStates.Down) != 0;
            if (Down(Windows.System.VirtualKey.Control) || Down(Windows.System.VirtualKey.Shift)
                || Down(Windows.System.VirtualKey.Menu) || Down(Windows.System.VirtualKey.LeftWindows)
                || Down(Windows.System.VirtualKey.RightWindows)) return;

            e.Handled = true;
            await DiscoverSearchOnlineAsync();
        }

        private async Task DiscoverSearchOnlineAsync()
        {
            string query = (_discoverSearch.Text ?? string.Empty).Trim();
            if (_discoverSearching || query.Length == 0 || !OwnsDiscoverOnlineView()) return;

            object visit = _discoverOnlineVisit;
            _discoverInternetCheck = new object(); // a late entry status check cannot retire this query
            var lease = _discoverOnline.Begin(query);
            bool OwnsQuery() => OwnsDiscoverOnlineView() && ReferenceEquals(visit, _discoverOnlineVisit)
                && _discoverOnline.Owns(lease, _discoverSearch.Text ?? string.Empty);

            _discoverSearching = true;
            RenderDiscover();
            _discoverStatus.Text = T("Searching Hugging Face…", "Cerco su Hugging Face…");
            string? feedback = null;
            await _discoverOnlineRequest.RunAsync(
                async ct =>
                {
                    bool? internetOn = await ReadDiscoverInternetAsync(ct);
                    ct.ThrowIfCancellationRequested();
                    if (internetOn != true || !OwnsQuery()) return (internetOn, Results: (List<ModelSearchResult>?)null);
                    return (internetOn, Results: await ModelDownloadClient.Current.SearchAsync(lease.Query, 24, ct));
                },
                result =>
                {
                    SetDiscoverInternetObservation(result.internetOn);
                    if (result.Results is not { } models)
                    {
                        feedback = result.internetOn == false
                            ? T("Search not sent: the Internet switch is off.", "Ricerca non inviata: l’interruttore Internet è disattivato.")
                            : T("Search not sent: the Internet switch could not be verified.", "Ricerca non inviata: non è stato possibile verificare l’interruttore Internet.");
                        return;
                    }
                    if (!_discoverOnline.Publish(lease, _discoverSearch.Text ?? string.Empty, models)) return;
                    if (models.Count == 0)
                        feedback = T("Nothing found online for that. Try fewer or different words.", "Nessun risultato online. Prova con meno parole o parole diverse.");
                },
                _ => feedback = T("The online search did not work. Check your connection. The curated list still works offline.",
                    "La ricerca online non ha funzionato. Controlla la connessione. L'elenco selezionato funziona comunque offline."),
                () =>
                {
                    _discoverSearching = false;
                    RenderDiscover();
                    if (feedback is not null) _discoverStatus.Text = feedback;
                },
                OwnsQuery);
        }

        private void SetDiscoverInternetObservation(bool? enabled)
        {
            _discoverInternetKnown = enabled.HasValue;
            _discoverInternetOn = enabled == true;
            _discoverInternetReadFailed = !enabled.HasValue;
        }

        private static async Task<bool?> ReadDiscoverInternetAsync(CancellationToken ct)
        {
            try { return (await InternetClient.Current.GetStatusAsync(ct)).Enabled; }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch { return null; }
        }

        // ---- Live progress -----------------------------------------------------------------------------------------------

        private async Task RefreshDiscoverInternetForVisitAsync(object visit)
        {
            object check = _discoverInternetCheck = new object();
            bool? online = await ReadDiscoverInternetAsync(CancellationToken.None);
            if (!OwnsDiscoverOnlineView() || !ReferenceEquals(visit, _discoverOnlineVisit)
                || !ReferenceEquals(check, _discoverInternetCheck) || _discoverSearching) return;
            SetDiscoverInternetObservation(online);
            if (online != true) RetireDiscoverOnlineSearch();
            RenderDiscover();
        }

        private void StartDiscoverPolling()
        {
            _ = RefreshDiscoverInternetForVisitAsync(_discoverOnlineVisit);
            if (_discoverPoll == null)
            {
                _discoverPoll = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
                _discoverPoll.Tick += async (_, _) => await PollDiscoverAsync();
            }
            _discoverPoll.Start();
        }

        private async Task PollDiscoverAsync()
        {
            object visit = _discoverOnlineVisit;
            bool OwnsPoll() => IsLoaded && Visibility == Visibility.Visible
                && _activeTab == ModelHubTab.Discover && ReferenceEquals(visit, _discoverOnlineVisit);
            if (!OwnsPoll()) return;
            // Do not wait for a download service reply (or alter controls/card order).
            DateTime nowUtc = DateTime.UtcNow;
            foreach (DiscoverCardView card in _discoverCards.Values)
                if (card.Root.IsLoaded && card.Entry.ObservedDedicatedFit is not null && !card.DedicatedFitRetired)
                    UpdateDiscoverFit(card, nowUtc);
            RetireChangedDiscoverSpeedDisplays();
            if (_discoverPollBusy) return;
            _discoverPollBusy = true;
            try
            {
                bool wasBusy = _downloadJobs.Any(j => ModelDownloadStatusPolicy.IsActive(j.Status));
                List<ModelDownloadStatus> jobs = await ModelDownloadClient.Current.ListDownloadsAsync(CancellationToken.None);
                if (!OwnsPoll()) return;
                bool nowBusy = jobs.Any(j => ModelDownloadStatusPolicy.IsActive(j.Status));
                _downloadJobs = jobs;
                foreach (DiscoverCardView card in _discoverCards.Values) UpdateDiscoverCard(card);
                // A transfer that just ended changes what is installed: reload the catalogue once.
                if (wasBusy && !nowBusy) await RefreshAllAsync();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                if (OwnsPoll())
                    _discoverStatus.Text = T("Lost contact with the download service. It will retry on its own.",
                        "Contatto perso con il servizio di download. Riproverà da solo.");
                Log.Write("Discover poll failed: " + ex.Message);
            }
            finally { _discoverPollBusy = false; }
        }
    }
}
