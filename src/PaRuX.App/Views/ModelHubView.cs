using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using PaRuX.Contracts;
using PaRuX.Services;

namespace PaRuX.Views
{
    /// <summary>
    /// First-class local-model workspace. Text GGUF variants and compatible Image/Video/Edit
    /// checkpoints are presented in one place even though the backing runtimes differ. PaRuX
    /// never auto-downloads or auto-activates a model: transfers and runtime assignment remain
    /// separate explicit user actions.
    /// </summary>
    public sealed partial class ModelHubView : UserControl
    {
        private readonly TextBox _search = new TextBox { PlaceholderText = StartItalian ? "Cerca modelli GGUF su Hugging Face" : "Search Hugging Face GGUF models" };
        private readonly ComboBox _category = new ComboBox { MinWidth = 150 };
        private readonly TextBlock _status = new TextBlock { TextWrapping = TextWrapping.Wrap };
        private readonly TextBlock _candidateUtilityStatus = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 12 };
        private readonly Button _candidateUtilityConfigureButton = new Button
        { Content = StartItalian ? "Imposta criteri di confronto" : "Set comparison criteria", IsEnabled = false };
        private readonly Button _candidateUtilityResetButton = new Button
        { Content = StartItalian ? "Reimposta criteri" : "Reset criteria", IsEnabled = false, Visibility = Visibility.Collapsed };
        private readonly TextBlock _hardwareSummary = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 12, Opacity = 0.75 };
        private readonly Button _hardwareDetailsButton = new Button { Content = StartItalian ? "Dettagli hardware" : "Hardware details", IsEnabled = false };
        private string _hardwareDetailText = string.Empty;
        private readonly TextBlock _discoveryRefreshStatus = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 12, Opacity = 0.75 };
        private string? _discoveryRefreshPausedReason;
        // Presentation only: older recommendation hints cannot authorize a scheduled check.
        private bool? _discoveryOnlinePolicyAllowed;
        private readonly ProgressBar _busy = new ProgressBar { IsIndeterminate = true, Visibility = Visibility.Collapsed };
        private readonly Border _activityBar = new Border
        {
            Padding = new Thickness(16, 10, 16, 10),
            BorderThickness = new Thickness(0, 0, 0, 1),
            Visibility = Visibility.Collapsed
        };
        private readonly Border _capabilityAcquireCard = new Border
        {
            Visibility = Visibility.Collapsed,
            Padding = new Thickness(16),
            CornerRadius = new CornerRadius(10),
            BorderThickness = new Thickness(1)
        };
        private readonly TextBlock _capabilityAcquireTitle = new TextBlock
        {
            FontSize = 15,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
        };
        private readonly TextBlock _capabilityAcquireReason = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Opacity = 0.85
        };
        private readonly TextBlock _capabilityAcquireSize = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12,
            Opacity = 0.75
        };
        private readonly Button _capabilityAcquireDownloadButton = new Button
        {
            Content = CapabilityAcquisitionPresenter.DownloadButtonLabel,
            TabIndex = CapabilityAcquisitionPresenter.DownloadTabIndex,
            IsTabStop = true
        };
        private readonly Button _capabilityAcquireLaterButton = new Button
        {
            Content = CapabilityAcquisitionPresenter.LaterButtonLabel,
            TabIndex = CapabilityAcquisitionPresenter.LaterTabIndex,
            IsTabStop = true
        };
        private CapabilityAcquisitionProposal? _currentCapabilityAcquisitionProposal;
        private readonly StackPanel _recommended = new StackPanel { Spacing = 10 };
        private readonly StackPanel _results = new StackPanel { Spacing = 10 };
        private readonly StackPanel _media = new StackPanel { Spacing = 12 };
        private readonly StackPanel _downloads = new StackPanel { Spacing = 8 };
        private readonly StackPanel _installed = new StackPanel { Spacing = 8 };
        private readonly StackPanel _candidates = new StackPanel { Spacing = 10 };
        private readonly ModelCandidatePaging _candidatePaging = new();
        private string[] _candidatePageKeys = Array.Empty<string>();
        private string[] _candidateMatchingKeys = Array.Empty<string>();
        private readonly List<(StackPanel Row, Button Previous, Button Next, TextBlock Range)> _candidatePagers = new();
        private StackPanel? _body;
        private StackPanel? _candidateActions;
        private StackPanel? _candidateFilterRow;
        private StackPanel? _candidateUtilityActions;
        private Border? _candidatesSection;
        private readonly StackPanel _suggestions = new StackPanel { Spacing = 10 };
        private Border? _suggestionsSection;
        private SuggestionFeedStatusDto? _maintenanceStatus;
        private bool _maintenanceUnavailable;
        private readonly HashSet<string> _suggestionDeferredKeys = new HashSet<string>(StringComparer.Ordinal);
        private readonly HashSet<string> _suggestionHiddenKeys = new HashSet<string>(StringComparer.Ordinal);
        private readonly HashSet<string> _suggestionBusyKeys = new HashSet<string>(StringComparer.Ordinal);
        private ModelCohortFilter _cohortFilter = ModelCohortFilter.All;
        private StackPanel? _cohortFilterRow;
        private Border? _recommendedSection;
        private TextBlock? _recommendedTitle;
        private Border? _searchSection;
        private Border? _mediaSection;
        private Border? _downloadsSection;
        private Border? _installedSection;
        private readonly List<UIElement> _debugFixtures = new List<UIElement>();
        private bool _isAdvancedMode;
        private readonly TextBox _candidateFilter = new TextBox
        { PlaceholderText = StartItalian ? "Filtra per repository e file GGUF" : "Filter by repository and GGUF file", MaxLength = 256, MinWidth = 300 };
        private readonly TextBlock _candidateFilterCount = new TextBlock
        { VerticalAlignment = VerticalAlignment.Center, Opacity = 0.75 };
        private readonly TextBlock _explicitDiscoveryStatus = new TextBlock
        { TextWrapping = TextWrapping.Wrap, Opacity = 0.8 };
        private readonly Button _explicitDiscoveryButton = new Button { Content = StartItalian ? "Controlla repository specifici" : "Check specific repositories" };
        private readonly List<ModelSearchResult> _lastSearch = new List<ModelSearchResult>();
        private readonly Dictionary<string, string> _candidateJobIds = new Dictionary<string, string>(StringComparer.Ordinal);
        private readonly Dictionary<string, CandidateEvaluationJobStatus> _candidateJobStatuses = new Dictionary<string, CandidateEvaluationJobStatus>(StringComparer.Ordinal);
        private readonly HashSet<string> _candidateStatusRefreshFailures = new HashSet<string>(StringComparer.Ordinal);
        private readonly HashSet<string> _candidateCancelInFlight = new HashSet<string>(StringComparer.Ordinal);
        private readonly HashSet<string> _candidateDownloadInFlight = new HashSet<string>(StringComparer.Ordinal);
        private readonly HashSet<string> _candidateDownloadUnknown = new HashSet<string>(StringComparer.Ordinal);
        private readonly HashSet<string> _candidateIgnoreInFlight = new HashSet<string>(StringComparer.Ordinal);
        private readonly Dictionary<string, string> _candidateIgnoreResultMessages = new Dictionary<string, string>(StringComparer.Ordinal);
        private readonly HashSet<string> _candidateNoticeDecisionInFlight = new HashSet<string>(StringComparer.Ordinal);
        private readonly Dictionary<string, string> _candidateNoticeResultMessages = new Dictionary<string, string>(StringComparer.Ordinal);
        private const int CandidateNoticePageSize = 10;
        private int _candidateNoticeVisibleCount = CandidateNoticePageSize;
#if DEBUG
        private readonly HashSet<string> _candidateIgnoreFixtureIgnored = new HashSet<string>(StringComparer.Ordinal);
#endif
        private readonly Dictionary<string, long> _candidateUtilityCompareInFlight = new Dictionary<string, long>(StringComparer.Ordinal);
        private readonly Dictionary<string, CandidateUtilityPairReview> _candidateUtilityPairTargets = new(StringComparer.Ordinal);
        private readonly Dictionary<string, AdvancedReviewedPairPromotion> _advancedPairPromotions = new(StringComparer.Ordinal);
        private readonly CandidateMeasuredShortlistVisit _measuredShortlistVisit = new();
        private readonly Dictionary<string, string> _candidateMeasuredShortlistMessages = new(StringComparer.Ordinal);
        private readonly Dictionary<string, (DiscoverMeasuredShortlistScope Scope, WorkflowQueueIdentity Peer, string? Leader,
            DateTimeOffset? VerifiedUtc)> _candidateMeasuredShortlistScopes = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string> _candidateUtilityResultMessages = new Dictionary<string, string>(StringComparer.Ordinal);
        private bool _candidateJobHistoryRefreshFailed;
        private readonly ModelHubRefreshRequest _refreshRequest = new();
        // Candidate interactions keep their existing view-generation cancellation scope.
        // Refresh providers use a separate lease so candidate-scope changes cannot dispose that token.
        private CancellationTokenSource? _refreshCts;
        private int _refreshGeneration;
        private bool _refreshBusy;
        private CancellationTokenSource? _explicitDiscoveryCts;
        private long _explicitDiscoveryOperationId;
        private bool _explicitDiscoveryDialogOpen;
        private bool _catalogStale;
        private bool _refreshAfterCandidateIgnore;
        private readonly ModelHubSearchRequest _searchRequest = new();
        private long _searchDraftRevision;
        private string? _firstModelHandoffRepoId;
        private string? _firstModelHandoffQuantHint;
        private RuntimeManagerHardwareStatus? _hardware;
        private AiStorageBudgetStatus? _storageBudget;
        private ModelDiscoveryCatalog? _discoveryCatalog;
        private CandidateUtilityPolicyStatus? _candidateUtilityPolicy;
        // Scoped recommendation (Chat / Standard / Balanced). Promote is offered only for a candidate whose latest
        // comparison met the configured margin while Core reports nothing blocks a change; Roll back only on the
        // current winner's card when Core reports a previous winner. Both always ask for confirmation.
        private CandidateRecommendationStatusResponse? _recommendationStatus;
        private string? _recommendationWithdrawalMessage;
        private string? _recommendationRollbackMessage;
        private readonly HashSet<string> _candidatePromotable = new HashSet<string>(StringComparer.Ordinal);
        private bool _recommendationTransitionInFlight;
        private bool _candidateUtilityPolicyUnavailable = true;
        private bool _candidateUtilityPolicyMutationInFlight;
        private long _candidateUtilityStateVersion;
        private long _candidateUtilityRequestId;
        private List<ManagedModelInfo> _managedModels = new List<ManagedModelInfo>();
        private List<ModelDownloadStatus> _downloadJobs = new List<ModelDownloadStatus>();
        private bool _candidateEvaluationStartInFlight;
#if DEBUG
        private bool _candidateStagingFixtureTransferAccepted;
#endif

        /// <summary>Drives the download queue while a transfer is running. Model Hub only refreshed
        /// when it was opened or when Refresh was pressed, so a multi-gigabyte download sat at
        /// whatever figures happened to be on screen when it started - indistinguishable, to the
        /// person waiting, from a download that had silently failed.</summary>
        private DispatcherTimer? _downloadPoll;
        private bool _pollInFlight;
        private DispatcherTimer? _candidateEvaluationPoll;
        private bool _candidateEvaluationPollInFlight;

        public ModelHubView()
        {
            AutomationProperties.SetAutomationId(_hardwareSummary, "ModelHub_HardwareSummary_Text");
            foreach (string value in new[] { "All categories", "general", "coding", "reasoning", "vision", "embedding", "reranker", "audio", "uncensored-roleplay", "abliterated" })
                _category.Items.Add(new ComboBoxItem { Content = ModelCategoryFilter.DisplayName(value, StartItalian), Tag = value });
            _category.SelectedIndex = 0;
            _category.SelectionChanged += (_, _) => RenderSearch(FilterSearch());
            _candidateFilter.TextChanged += (_, _) => { InvalidateCandidateUtilityComparisons(); RenderCandidates(); };

            _isAdvancedMode = !CorporateMode.IsActive && SettingsStore.Current.Data.StudioModeEnabled;
            Content = BuildUi();
            ApplyInterfaceMode(_isAdvancedMode);
            Loaded += async (_, _) =>
            {
                // OnShown already starts the first fetch. Do not issue the same
                // 15-request refresh twice on initial navigation.
                // The page is now created when the owner first opens it, so Loaded fires AFTER OnShown/OnShownSearching has already
                // started (or deliberately skipped) the first fetch. A second refresh here overwrote the status and search the
                // caller had just set (real-app FlaUI: the specialist-search handoff lost its status text).
                if (Visibility == Visibility.Visible && !_refreshBusy && !_startHubLoaded && !_shownByCaller)
                    await RefreshAllAsync();
            };
#if DEBUG
            Loaded += (_, _) =>
            {
                if (string.Equals(Environment.GetEnvironmentVariable("PARUX_UI_TEST_CAPABILITY_ACQUISITION"), "1", StringComparison.Ordinal))
                {
                    SetCapabilityAcquisitionProposal(new CapabilityAcquisitionProposal
                    {
                        Outcome = CapabilityAcquisitionOutcome.ProposeWithConsent,
                        Capability = "image editing",
                        ModelName = "instruct-pix2pix-gguf",
                        RepoId = "timbrooks/instruct-pix2pix",
                        FileName = "instruct-pix2pix.gguf",
                        DownloadSizeBytes = 1536L * 1024L * 1024L,
                        StorageImpactBytes = 2048L * 1024L * 1024L,
                        LicenceDecisionNeeded = false
                    });
                }
            };
#endif
            // A real unload ends everything, including a user-started repository check.
            Unloaded += (_, _) => OnHidden(keepExplicitDiscovery: false);
        }

        /// <summary>Visibility.Collapsed does not reliably raise Unloaded in every
        /// WinUI tree. Explicitly stop background polling as soon as the user leaves
        /// the Model Hub, especially on a battery-powered Corporate laptop.</summary>
        /// <param name="keepExplicitDiscovery">Navigating away only stops background refreshes and polls. A repository check the
        /// user explicitly started is one bounded request: it keeps running and reports its outcome when the user comes back,
        /// exactly as it did before navigation began to stop background work.</param>
        public void OnHidden(bool keepExplicitDiscovery = true)
        {
            RetireColdDiagnosticView();
            RetireSimpleTrendingReview();
            RetireDiscoverOnlineSearch(endVisit: true);
            RetireCorporateImportReview();
            InvalidatePendingMediaSearch();
            InvalidateLegacyCheckpointCopy();
            InvalidatePendingRefresh(keepExplicitDiscovery);
            _downloadPoll?.Stop();
            _candidateEvaluationPoll?.Stop();
            _startPoll?.Stop();
            StopEnginePolling();
        }

        private bool _shownByCaller;

        public async void OnShown()
        {
            _shownByCaller = true;
            StartEnginePolling();
            _firstModelHandoffRepoId = null;
            _firstModelHandoffQuantHint = null;
            await RefreshAllAsync();
        }

        /// <summary>First-run recovery for Corporate: land on the local import card,
        /// not a previous search or the separately authorized download tab.</summary>
        internal void OnShownCorporateLocalModels()
        {
            InvalidatePendingSearch();
            ShowHubTab(ModelHubTab.Start);
            OnShown();
        }

        /// <summary>Opens the neutral first-run browse route without retaining an earlier search.</summary>
        public async void OnShownBrowsingChatModels()
        {
            _firstModelHandoffRepoId = null;
            _firstModelHandoffQuantHint = null;
            ShowHubTab(ModelHubTab.Text);
            InvalidatePendingSearch();
            _search.Text = string.Empty;
            _lastSearch.Clear();
            RenderSearch(Array.Empty<ModelSearchResult>());
            await RefreshAllAsync();
        }

        /// <summary>
        /// Opens Model Hub already searching for a specific repository. First-run recommends one
        /// model by name; landing the user on an empty search box after they pressed a button that
        /// said "get this model" would put them back where they started.
        /// </summary>
        public async void OnShownSearching(string repoId, string? quantizationHint = null)
        {
            if (string.IsNullOrWhiteSpace(repoId)) return;
            _shownByCaller = true;
            // The results of a specific search live on "Chat models"; landing on the Start board would hide them.
            ShowHubTab(ModelHubTab.Text);

#if DEBUG
            if (string.Equals(Environment.GetEnvironmentVariable("PARUX_UI_TESTS"), "1", StringComparison.Ordinal)
                && repoId.StartsWith("fixture/", StringComparison.Ordinal))
            {
                InvalidatePendingRefresh();
                _search.Text = repoId;
                _status.Text = "UI fixture: specialist search received; no network or download was started.";
                return;
            }
#endif

            long searchDraftRevision = _searchDraftRevision;
            string searchDraft = _search.Text;
            Task refreshTask = RefreshAllAsync();
            int generation = _refreshGeneration;
            await refreshTask;
            // A delayed guided search cannot replace a search draft edited during refresh.
            if (generation != _refreshGeneration || searchDraftRevision != _searchDraftRevision
                || !string.Equals(searchDraft, _search.Text, StringComparison.Ordinal)) return;
            _firstModelHandoffRepoId = repoId.Trim();
            _firstModelHandoffQuantHint = quantizationHint?.Trim();
            _search.Text = repoId;
            await SearchAsync(generation);
        }

        private UIElement BuildUi()
        {
            var root = new Grid();
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

            ThemeUi.Paint(_activityBar, Border.BackgroundProperty, "PaRuXSurfaceSubtleBrush");
            ThemeUi.Paint(_activityBar, Border.BorderBrushProperty, "PaRuXStrokeBrush");

            _status.RegisterPropertyChangedCallback(TextBlock.TextProperty, (_, _) => UpdateActivityBarVisibility());
            _status.RegisterPropertyChangedCallback(UIElement.VisibilityProperty, (_, _) => UpdateActivityBarVisibility());

            var barInner = new StackPanel { Spacing = 6, MaxWidth = 1180, HorizontalAlignment = HorizontalAlignment.Stretch };
            barInner.Children.Add(_busy);
            var barStatusRow = new Grid { ColumnSpacing = 12 };
            barStatusRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            _status.VerticalAlignment = VerticalAlignment.Center;
            barStatusRow.Children.Add(_status);
            barInner.Children.Add(barStatusRow);
            _activityBar.Child = barInner;
            Grid.SetRow(_activityBar, 0);
            root.Children.Add(_activityBar);

            var scroll = new ScrollViewer
            {
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
            };
            // The page is three tab panels under one header: Text models (everything that was here before), Media, Downloads.
            // "body" stays the Text panel so the existing section ordering code keeps working unchanged.
            var outer = new StackPanel
            {
                Spacing = 18,
                Margin = new Thickness(24),
                MaxWidth = 1180,
                HorizontalAlignment = HorizontalAlignment.Stretch
            };
            var body = new StackPanel { Spacing = 18 };
            scroll.Content = outer;
            Grid.SetRow(scroll, 1);
            root.Children.Add(scroll);

            outer.Children.Add(new TextBlock
            {
                Text = CorporateMode.IsActive
                    ? (StartItalian ? "Modelli Chat" : "Chat models") : "Model Hub",
                FontSize = 28, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
            });
            outer.Children.Add(new TextBlock
            {
                Text = CorporateMode.IsActive
                    ? (StartItalian
                        ? "Scegli i modelli GGUF locali per la Chat. Il motore CPU è già incluso."
                        : "Choose local GGUF models for Chat. The CPU engine is already included.")
                    : (StartItalian
                        ? "Tutto ciò che PaRuX può fare sul tuo PC, cosa serve e dove trovare i modelli."
                        : "Everything PaRuX can do on your PC, what it needs, and where to get models."),
                TextWrapping = TextWrapping.Wrap,
                Opacity = 0.78
            });

            // Non-modal "Tuning for your PC" status: the running job, or the latest result for a few minutes (text and media).
            if (!CorporateMode.IsActive)
                outer.Children.Add(new ModelTuningStatusControl(ModelTuningStatusControl.Mode.Hub));

            // Keep search readable on 13-inch screens, at 150/200% scaling and with the sidebar
            // open: a full-width input followed by a compact actions row, never four cramped columns.
            var searchRow = new StackPanel { Spacing = 8 };
            _search.PlaceholderText = StartItalian
                ? "Cerca un modello GGUF o inserisci utente/repository"
                : "Search GGUF models or enter owner/repository";
            _search.MinHeight = 44;
            _search.HorizontalAlignment = HorizontalAlignment.Stretch;
            _search.IsEnabled = !CorporateMode.IsActive || CorporateMode.ModelDownloadsAllowed;
            AutomationProperties.SetAutomationId(_search, "ModelHub_Search_TextBox");
            _search.TextChanged += (_, _) => _searchDraftRevision++;
            searchRow.Children.Add(_search);

            var searchActions = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 8,
                HorizontalAlignment = HorizontalAlignment.Stretch
            };
            // A compact NavigationView can still leave <400 DIP of content space.
            // In that case the actions stack instead of clipping the Search/Refresh buttons.
            searchRow.SizeChanged += (_, args) =>
            {
                bool compact = args.NewSize.Width < 410;
                searchActions.Orientation = compact ? Orientation.Vertical : Orientation.Horizontal;
            };
            _category.MinWidth = 132;
            _category.MaxWidth = 200;
            _category.MinHeight = 44;
            _category.HorizontalAlignment = HorizontalAlignment.Stretch;
            AutomationProperties.SetAutomationId(_category, "ModelHub_Category_ComboBox");
            AutomationProperties.SetName(_category, StartItalian ? "Categoria modello" : "Model category");
            searchActions.Children.Add(_category);
            var searchButton = new Button
            {
                Content = StartItalian ? "Cerca" : "Search", MinHeight = 44, MinWidth = 80,
                IsEnabled = !CorporateMode.IsActive || CorporateMode.ModelDownloadsAllowed
            };
            AutomationProperties.SetAutomationId(searchButton, "ModelHub_Search_Button");
            searchButton.Click += async (_, _) => await SearchAsync();
            _search.KeyDown += async (sender, e) => await HandleTextSearchKeyDownAsync(sender, e, searchButton);
            searchActions.Children.Add(searchButton);
            var refreshButton = new Button { Content = StartItalian ? "Aggiorna" : "Refresh", MinHeight = 44, MinWidth = 80 };
            AutomationProperties.SetAutomationId(refreshButton, "ModelHub_Refresh_Button");
            refreshButton.Click += async (_, _) =>
            {
                // Only a user-driven reload supersedes the explicit check; automatic refreshes do not.
                InvalidateExplicitDiscovery();
                await RefreshAllAsync();
            };
            searchActions.Children.Add(refreshButton);
            searchRow.Children.Add(searchActions);
            body.Children.Add(searchRow);
            if (CorporateMode.IsActive && !CorporateMode.ModelDownloadsAllowed)
                body.Children.Add(new TextBlock
                {
                    Text = StartItalian
                        ? "Ricerca online disattivata. Puoi importare un file GGUF dalla scheda Inizia, senza Internet e senza reinstallare il runtime."
                        : "Online search is off. Import a local GGUF from the Start tab without Internet or reinstalling the runtime.",
                    TextWrapping = TextWrapping.Wrap, Opacity = 0.85
                });
            AutomationProperties.SetAutomationId(_discoveryRefreshStatus,
                "ModelHub_DiscoveryRefresh_Status_Text");
            body.Children.Add(_discoveryRefreshStatus);
            AutomationProperties.SetAutomationId(_status, "ModelHub_Status_Text");
            body.Children.Add(_hardwareSummary);
            AutomationProperties.SetAutomationId(_hardwareDetailsButton, "ModelHub_HardwareDetails_Button");
            _hardwareDetailsButton.HorizontalAlignment = HorizontalAlignment.Left;
            string hardwareDetailsHelp = T(
                "Show the hardware PaRuX detected and how it estimates whether a model fits.",
                "Mostra l'hardware rilevato da PaRuX e come viene stimata la compatibilità dei modelli.");
            ToolTipService.SetToolTip(_hardwareDetailsButton, hardwareDetailsHelp);
            AutomationProperties.SetHelpText(_hardwareDetailsButton, hardwareDetailsHelp);
            _hardwareDetailsButton.Click += async (_, _) => await ShowModelDetailsAsync(StartItalian ? "Dettagli idoneità hardware" : "Hardware fit details",
                new (string Label, string? Value)[] { (StartItalian ? "Hardware rilevato e regole di idoneità" : "Detected hardware and fit rules", _hardwareDetailText) });
            body.Children.Add(_hardwareDetailsButton);

            _suggestionsSection = Section(StartItalian ? "SUGGERITI PER QUESTO PC · CANDIDATI, NON CONVALIDATI" : "SUGGESTED FOR THIS PC · CANDIDATES, NOT VALIDATED", _suggestions);
            AutomationProperties.SetAutomationId(_suggestionsSection, ModelSuggestionPresenter.SectionAutomationId);
            body.Children.Add(_suggestionsSection);
            RenderSuggestions();

            var cohortRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            cohortRow.Children.Add(new TextBlock
            {
                Text = StartItalian ? "Feed di rilevamento:" : "Discovery feed:",
                VerticalAlignment = VerticalAlignment.Center,
                Opacity = 0.75
            });
            foreach (ModelCohortFilter option in Enum.GetValues<ModelCohortFilter>())
            {
                var chip = new ToggleButton
                {
                    Content = ModelCohortFilterPresenter.Label(option, StartItalian),
                    IsChecked = option == _cohortFilter,
                    Tag = option
                };
                AutomationProperties.SetAutomationId(chip, ModelCohortFilterPresenter.AutomationId(option));
                chip.Click += (_, _) =>
                {
                    _cohortFilter = option;
                    InvalidateCandidateUtilityComparisons();
                    foreach (UIElement child in cohortRow.Children)
                        if (child is ToggleButton toggle && toggle.Tag is ModelCohortFilter tagged)
                            toggle.IsChecked = tagged == _cohortFilter;
                    RenderCandidates();
                };
                cohortRow.Children.Add(chip);
            }
            _cohortFilterRow = cohortRow;
            body.Children.Add(cohortRow);

            var candidateActions = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 8
            };
            var refreshCandidates = new Button { Content = StartItalian ? "Aggiorna candidati" : "Refresh candidates" };
            AutomationProperties.SetAutomationId(refreshCandidates, "ModelHub_CandidateRefreshButton");
            refreshCandidates.Click += async (_, _) => await RefreshCandidateCatalogAsync();
            candidateActions.Children.Add(refreshCandidates);
            AutomationProperties.SetAutomationId(_explicitDiscoveryButton,
                "ModelHub_CandidateExplicitRefresh_Button");
            _explicitDiscoveryButton.Click += async (_, _) => await CheckSpecificRepositoriesAsync();
            candidateActions.Children.Add(_explicitDiscoveryButton);
            candidateActions.Children.Add(new TextBlock
            {
                Text = StartItalian ? "I metadati dell'autore non sono verificati. La valutazione non installa, raccomanda, promuove né modifica il routing." : "Publisher metadata is unverified. Evaluation does not install, recommend, promote, or change routing.",
                TextWrapping = TextWrapping.Wrap,
                VerticalAlignment = VerticalAlignment.Center,
                Opacity = 0.75
            });
            _candidateActions = candidateActions;
            body.Children.Add(candidateActions);
            AutomationProperties.SetAutomationId(_explicitDiscoveryStatus,
                "ModelHub_CandidateExplicitRefresh_Status_Text");
            body.Children.Add(_explicitDiscoveryStatus);
            var candidateFilterRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            AutomationProperties.SetAutomationId(_candidateFilter, "ModelHub_CandidateFilter_TextBox");
            candidateFilterRow.Children.Add(_candidateFilter);
            var clearCandidateFilter = new Button { Content = StartItalian ? "Cancella filtro" : "Clear filter" };
            AutomationProperties.SetAutomationId(clearCandidateFilter, "ModelHub_CandidateFilter_Clear_Button");
            clearCandidateFilter.Click += (_, _) => _candidateFilter.Text = string.Empty;
            candidateFilterRow.Children.Add(clearCandidateFilter);
            AutomationProperties.SetAutomationId(_candidateFilterCount, "ModelHub_CandidateFilter_Count_Text");
            candidateFilterRow.Children.Add(_candidateFilterCount);
            _candidateFilterRow = candidateFilterRow;
            body.Children.Add(candidateFilterRow);
            var candidateUtilityActions = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 8
            };
            AutomationProperties.SetAutomationId(_candidateUtilityConfigureButton,
                "ModelHub_CandidateUtilityConfigure_Button");
            _candidateUtilityConfigureButton.Click += async (_, _) =>
                await ConfigureCandidateUtilityPolicyAsync();
            candidateUtilityActions.Children.Add(_candidateUtilityConfigureButton);
            AutomationProperties.SetAutomationId(_candidateUtilityResetButton,
                "ModelHub_CandidateUtilityReset_Button");
            _candidateUtilityResetButton.Click += async (_, _) =>
                await ResetCandidateUtilityPolicyAsync();
            candidateUtilityActions.Children.Add(_candidateUtilityResetButton);
            _candidateUtilityActions = candidateUtilityActions;
            body.Children.Add(candidateUtilityActions);
            AutomationProperties.SetAutomationId(_candidateUtilityStatus, "ModelHub_CandidateUtilityPolicyStatus_Text");
            body.Children.Add(_candidateUtilityStatus);
            var candidateContent = new StackPanel { Spacing = 10 };
            candidateContent.Children.Add(CreateCandidatePager("Top"));
            candidateContent.Children.Add(_candidates);
            candidateContent.Children.Add(CreateCandidatePager("Bottom"));
            _candidatesSection = Section(StartItalian ? "CANDIDATI RILEVATI · NON RACCOMANDAZIONI" : "DISCOVERED CANDIDATES · NOT RECOMMENDATIONS", candidateContent);
            body.Children.Add(_candidatesSection);

#if DEBUG
            if (string.Equals(Environment.GetEnvironmentVariable("PARUX_UI_TESTS"), "1", StringComparison.Ordinal))
            {
                var consentFixture = new Button { Content = "UI test: model licence review" };
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(consentFixture, "ModelHub_TestLicenseConsent_Button");
                consentFixture.Click += async (_, _) =>
                {
                    string? dataRoot = Environment.GetEnvironmentVariable("PARUX_DATA_ROOT");
                    if (string.IsNullOrWhiteSpace(dataRoot)) return;
                    string callbackMarker = System.IO.Path.Combine(dataRoot, "model-license-download-callback.txt");
                    if (System.IO.File.Exists(callbackMarker)) System.IO.File.Delete(callbackMarker);
                    string revision = new string('d', 40);
                    bool started = await ModelLicenseConsentPrompt.ConfirmAndStartAtRevisionAsync(
                        XamlRoot,
                        "parux-ui-test/license-review-fixture",
                        "fixture-model.gguf",
                        ModelLicenseConsentPolicy.Evaluate("custom", metadataRetrieved: true),
                        revision,
                        startDownload: (selectedRevision, licenseEvidence) =>
                        {
                            var request = new ModelDownloadRequest
                            {
                                RepoId = "parux-ui-test/license-review-fixture",
                                FileName = "fixture-model.gguf",
                                DownloadUrl = "https://huggingface.co/parux-ui-test/license-review-fixture/resolve/main/fixture-model.gguf",
                                LicenseEvidence = licenseEvidence
                            };
                            ModelDownloadClient.PinRequestToRevision(request, selectedRevision);
                            System.IO.File.WriteAllText(callbackMarker,
                                "download callback reached\n" + request.Revision + "\n" + request.DownloadUrl
                                + "\n" + request.LicenseEvidence?.MetadataStatus
                                + "\n" + request.LicenseEvidence?.PublisherDeclaredLicense
                                + "\n" + request.LicenseEvidence?.MetadataObservedUtc?.Kind
                                + "\n" + request.LicenseEvidence?.ReviewRequired
                                + "\n" + request.LicenseEvidence?.ReviewAcknowledged
                                + "\n" + request.LicenseEvidence?.ReviewAcknowledgedUtc?.Kind);
                            return Task.CompletedTask;
                        });
                    _status.Text = started ? "Test download callback reached." : "Test download was cancelled.";
                };
                AddDebugFixture(body, consentFixture);

                var missingRevisionFixture = new Button { Content = "UI test: missing model revision guard" };
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(
                    missingRevisionFixture, "ModelHub_TestMissingRevision_Button");
                missingRevisionFixture.Click += async (_, _) =>
                {
                    string? dataRoot = Environment.GetEnvironmentVariable("PARUX_DATA_ROOT");
                    if (string.IsNullOrWhiteSpace(dataRoot)) return;
                    string callbackMarker = System.IO.Path.Combine(dataRoot, "model-license-download-callback.txt");
                    if (System.IO.File.Exists(callbackMarker)) System.IO.File.Delete(callbackMarker);
                    await ModelLicenseConsentPrompt.ConfirmAndStartAtRevisionAsync(
                        XamlRoot,
                        "parux-ui-test/license-review-fixture",
                        "fixture-model.gguf",
                        ModelLicenseConsentPolicy.Evaluate("custom", metadataRetrieved: true),
                        revision: null,
                        startDownload: (_, _) =>
                        {
                            System.IO.File.WriteAllText(callbackMarker, "unexpected download callback");
                            return Task.CompletedTask;
                        });
                };
                AddDebugFixture(body, missingRevisionFixture);

                var allowListFixture = new Button { Content = "UI test: allow-listed model evidence" };
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(
                    allowListFixture, "ModelHub_TestAllowListedLicenseEvidence_Button");
                allowListFixture.Click += async (_, _) =>
                {
                    string? dataRoot = Environment.GetEnvironmentVariable("PARUX_DATA_ROOT");
                    if (string.IsNullOrWhiteSpace(dataRoot)) return;
                    string callbackMarker = System.IO.Path.Combine(dataRoot, "model-license-download-callback.txt");
                    if (System.IO.File.Exists(callbackMarker)) System.IO.File.Delete(callbackMarker);
                    await ModelLicenseConsentPrompt.ConfirmAndStartAtRevisionAsync(
                        XamlRoot,
                        "parux-ui-test/license-review-fixture",
                        "fixture-model.gguf",
                        ModelLicenseConsentPolicy.Evaluate("MIT", metadataRetrieved: true),
                        new string('e', 40),
                        startDownload: (_, evidence) =>
                        {
                            System.IO.File.WriteAllText(callbackMarker,
                                evidence.MetadataStatus + "\n" + evidence.PublisherDeclaredLicense + "\n"
                                + evidence.ReviewRequired + "\n" + evidence.ReviewAcknowledged);
                            return Task.CompletedTask;
                        });
                    _status.Text = "Test download callback reached.";
                };
                AddDebugFixture(body, allowListFixture);

                if (string.Equals(Environment.GetEnvironmentVariable("PARUX_UI_TEST_CANDIDATE_EVALUATION"), "1", StringComparison.Ordinal))
                {
                    var sharedMemoryHardwareFixture = new Button { Content = "UI test: shared-memory GPU profile" };
                    AutomationProperties.SetAutomationId(sharedMemoryHardwareFixture, "ModelHub_TestSharedMemoryHardwareFixture_Button");
                    sharedMemoryHardwareFixture.Click += (_, _) => SimulateSharedMemoryHardwareFixture();
                    AddDebugFixture(body, sharedMemoryHardwareFixture);

                    var ineligibleGpuHardwareFixture = new Button { Content = "UI test: detected GPU without text backend" };
                    AutomationProperties.SetAutomationId(ineligibleGpuHardwareFixture, "ModelHub_TestIneligibleGpuHardwareFixture_Button");
                    ineligibleGpuHardwareFixture.Click += (_, _) => SimulateIneligibleGpuHardwareFixture();
                    AddDebugFixture(body, ineligibleGpuHardwareFixture);

                    var candidateEvaluationFixture = new Button { Content = "UI test: Candidate evaluation flow" };
                    AutomationProperties.SetAutomationId(candidateEvaluationFixture, "ModelHub_TestCandidateEvaluationFixture_Button");
                    candidateEvaluationFixture.Click += async (_, _) => await LoadCandidateEvaluationUiFixtureAsync();
                    AddDebugFixture(body, candidateEvaluationFixture);

                    var candidateNoticeOverflowFixture = new Button { Content = "UI test: Candidate notice overflow" };
                    AutomationProperties.SetAutomationId(candidateNoticeOverflowFixture, "ModelHub_TestCandidateNoticeOverflowFixture_Button");
                    candidateNoticeOverflowFixture.Click += (_, _) => LoadCandidateNoticeOverflowUiFixture();
                    AddDebugFixture(body, candidateNoticeOverflowFixture);

                    var candidateUtilityPolicyFixture = new Button { Content = "UI test: explicit Candidate policy readiness" };
                    AutomationProperties.SetAutomationId(candidateUtilityPolicyFixture, "ModelHub_TestCandidateUtilityPolicyReady_Button");
                    candidateUtilityPolicyFixture.Click += (_, _) => SimulateCandidateUtilityPolicyReadyFixture();
                    AddDebugFixture(body, candidateUtilityPolicyFixture);

                    if (string.Equals(Environment.GetEnvironmentVariable("PARUX_UI_TEST_CANDIDATE_UTILITY_POLICY"), "1", StringComparison.Ordinal))
                    {
                        var candidateUtilityConfigureFixture = new Button { Content = "UI test: open criteria editor with synthetic scope" };
                        AutomationProperties.SetAutomationId(candidateUtilityConfigureFixture,
                            "ModelHub_TestCandidateUtilityConfigureFixture_Button");
                        candidateUtilityConfigureFixture.Click += async (_, _) =>
                            await ConfigureCandidateUtilityPolicyAsync(useTestContextFixture: true);
                        AddDebugFixture(body, candidateUtilityConfigureFixture);
                    }

                    var candidateUtilityInFlightFixture = new Button { Content = "UI test: Candidate comparison in progress" };
                    AutomationProperties.SetAutomationId(candidateUtilityInFlightFixture, "ModelHub_TestCandidateUtilityInFlight_Button");
                    candidateUtilityInFlightFixture.Click += (_, _) => SimulateCandidateUtilityComparisonInFlightFixture();
                    AddDebugFixture(body, candidateUtilityInFlightFixture);

                    var candidateFitUnknownStorageFixture = new Button { Content = "UI test: unknown Candidate quota snapshot" };
                    AutomationProperties.SetAutomationId(candidateFitUnknownStorageFixture, "ModelHub_TestCandidateFitUnknownStorageFixture_Button");
                    candidateFitUnknownStorageFixture.Click += (_, _) => SimulateCandidateFitUnknownStorageFixture();
                    AddDebugFixture(body, candidateFitUnknownStorageFixture);

                    var candidateFitUnknownSizeFixture = new Button { Content = "UI test: unknown Candidate file size" };
                    AutomationProperties.SetAutomationId(candidateFitUnknownSizeFixture, "ModelHub_TestCandidateFitUnknownSizeFixture_Button");
                    candidateFitUnknownSizeFixture.Click += (_, _) => SimulateCandidateFitUnknownSizeFixture();
                    AddDebugFixture(body, candidateFitUnknownSizeFixture);

                    var candidateFitEligibleHistoryFixture = new Button { Content = "UI test: historical Candidate eligibility" };
                    AutomationProperties.SetAutomationId(candidateFitEligibleHistoryFixture, "ModelHub_TestCandidateFitEligibleHistoryFixture_Button");
                    candidateFitEligibleHistoryFixture.Click += (_, _) => SimulateCandidateFitEligibleHistoryFixture();
                    AddDebugFixture(body, candidateFitEligibleHistoryFixture);

                    var recommendationPromotableFixture = new Button { Content = "UI test: promotable recommendation" };
                    AutomationProperties.SetAutomationId(recommendationPromotableFixture, "ModelHub_TestRecommendationPromotableFixture_Button");
                    recommendationPromotableFixture.Click += (_, _) => SimulateRecommendationFixture(canPromote: true, canRollback: false);
                    AddDebugFixture(body, recommendationPromotableFixture);

                    var recommendationRollbackFixture = new Button { Content = "UI test: rollback available" };
                    AutomationProperties.SetAutomationId(recommendationRollbackFixture, "ModelHub_TestRecommendationRollbackFixture_Button");
                    recommendationRollbackFixture.Click += (_, _) => SimulateRecommendationFixture(canPromote: false, canRollback: true);
                    AddDebugFixture(body, recommendationRollbackFixture);

                    var recommendationBlockedFixture = new Button { Content = "UI test: recommendation blocked by a pin" };
                    AutomationProperties.SetAutomationId(recommendationBlockedFixture, "ModelHub_TestRecommendationBlockedFixture_Button");
                    recommendationBlockedFixture.Click += (_, _) => SimulateRecommendationFixture(canPromote: false, canRollback: false);
                    AddDebugFixture(body, recommendationBlockedFixture);

                    var candidateFitAllowlistedLicenseFixture = new Button { Content = "UI test: allow-listed Candidate licence" };
                    AutomationProperties.SetAutomationId(candidateFitAllowlistedLicenseFixture, "ModelHub_TestCandidateFitAllowlistedLicenseFixture_Button");
                    candidateFitAllowlistedLicenseFixture.Click += (_, _) => SimulateCandidateFitAllowlistedLicenseFixture();
                    AddDebugFixture(body, candidateFitAllowlistedLicenseFixture);

                    var staleStatusFixture = new Button { Content = "UI test: stale Candidate status response" };
                    AutomationProperties.SetAutomationId(staleStatusFixture, "ModelHub_TestCandidateStaleStatusFixture_Button");
                    staleStatusFixture.Click += async (_, _) => await SimulateStaleCandidateStatusFixtureAsync();
                    AddDebugFixture(body, staleStatusFixture);

                    var uncertainCandidateEvaluationFixture = new Button { Content = "UI test: uncertain Candidate evaluation start" };
                    AutomationProperties.SetAutomationId(uncertainCandidateEvaluationFixture, "ModelHub_TestCandidateUncertainEvaluationFixture_Button");
                    uncertainCandidateEvaluationFixture.Click += (_, _) => SimulateUncertainCandidateEvaluationStartFixture('a');
                    AddDebugFixture(body, uncertainCandidateEvaluationFixture);

                    var interruptedCandidateEvaluationFixture = new Button { Content = "UI test: recovered interrupted Candidate evaluation" };
                    AutomationProperties.SetAutomationId(interruptedCandidateEvaluationFixture, "ModelHub_TestCandidateInterruptedFixture_Button");
                    interruptedCandidateEvaluationFixture.Click += (_, _) => SimulateInterruptedCandidateEvaluationFixture();
                    AddDebugFixture(body, interruptedCandidateEvaluationFixture);

                    var candidateHistoryReconciliationFixture = new Button { Content = "UI test: reconcile uncertain Candidate start from history" };
                    AutomationProperties.SetAutomationId(candidateHistoryReconciliationFixture, "ModelHub_TestCandidateHistoryReconciliationFixture_Button");
                    candidateHistoryReconciliationFixture.Click += (_, _) => SimulateCandidateHistoryReconciliationFixture();
                    AddDebugFixture(body, candidateHistoryReconciliationFixture);
                }

                if (string.Equals(Environment.GetEnvironmentVariable("PARUX_UI_TEST_CANDIDATE_STAGING"), "1", StringComparison.Ordinal))
                {
                    var candidateStagingFixture = new Button { Content = "UI test: stage Candidate with consent" };
                    AutomationProperties.SetAutomationId(candidateStagingFixture, "ModelHub_TestCandidateStagingFixture_Button");
                    candidateStagingFixture.Click += (_, _) => LoadCandidateStagingUiFixture();
                    AddDebugFixture(body, candidateStagingFixture);

                    var tamperedCandidateFixture = new Button { Content = "UI test: tampered Candidate source" };
                    AutomationProperties.SetAutomationId(tamperedCandidateFixture, "ModelHub_TestCandidateTamperedSourceFixture_Button");
                    tamperedCandidateFixture.Click += (_, _) => LoadCandidateStagingUiFixture(tamperPinnedUrl: true);
                    AddDebugFixture(body, tamperedCandidateFixture);

                    var uncertainUnmanagedCandidateFixture = new Button { Content = "UI test: uncertain evaluation without managed file" };
                    AutomationProperties.SetAutomationId(uncertainUnmanagedCandidateFixture, "ModelHub_TestUnmanagedCandidateUncertainEvaluationFixture_Button");
                    uncertainUnmanagedCandidateFixture.Click += (_, _) => SimulateUncertainCandidateEvaluationStartFixture('d');
                    AddDebugFixture(body, uncertainUnmanagedCandidateFixture);

                }
            }
#endif

            // On-demand capability acquisition card (BIC-16, Simple mode)
            AutomationProperties.SetAutomationId(_capabilityAcquireCard, "ModelHub_CapabilityAcquire_Card");
            AutomationProperties.SetName(_capabilityAcquireCard, T("Capability Acquisition", "Acquisizione di capacità"));

            AutomationProperties.SetAutomationId(_capabilityAcquireDownloadButton, "ModelHub_CapabilityAcquire_Download_Button");
            AutomationProperties.SetName(_capabilityAcquireDownloadButton, CapabilityAcquisitionPresenter.DownloadButtonLabel);

            AutomationProperties.SetAutomationId(_capabilityAcquireLaterButton, "ModelHub_CapabilityAcquire_Later_Button");
            AutomationProperties.SetName(_capabilityAcquireLaterButton, CapabilityAcquisitionPresenter.LaterButtonLabel);

            var capabilityCardContent = new StackPanel { Spacing = 8 };
            capabilityCardContent.Children.Add(_capabilityAcquireTitle);
            capabilityCardContent.Children.Add(_capabilityAcquireReason);
            capabilityCardContent.Children.Add(_capabilityAcquireSize);

            var capabilityButtonRow = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 8
            };
            capabilityButtonRow.Children.Add(_capabilityAcquireDownloadButton);
            capabilityButtonRow.Children.Add(_capabilityAcquireLaterButton);
            capabilityCardContent.Children.Add(capabilityButtonRow);

            _capabilityAcquireCard.Child = capabilityCardContent;

            _capabilityAcquireDownloadButton.Click += async (_, _) => await OnCapabilityAcquireDownloadClickedAsync();
            _capabilityAcquireLaterButton.Click += (_, _) => DismissCapabilityAcquireCard();

            // Keyboard: Escape closes card without action
            _capabilityAcquireCard.KeyDown += (_, e) =>
            {
                if (e.Key == Windows.System.VirtualKey.Escape)
                {
                    e.Handled = true;
                    DismissCapabilityAcquireCard();
                }
            };
            _capabilityAcquireDownloadButton.KeyDown += (_, e) =>
            {
                if (e.Key == Windows.System.VirtualKey.Escape)
                {
                    e.Handled = true;
                    DismissCapabilityAcquireCard();
                }
            };
            _capabilityAcquireLaterButton.KeyDown += (_, e) =>
            {
                if (e.Key == Windows.System.VirtualKey.Escape)
                {
                    e.Handled = true;
                    DismissCapabilityAcquireCard();
                }
            };

#if DEBUG
            if (string.Equals(Environment.GetEnvironmentVariable("PARUX_UI_TESTS"), "1", StringComparison.Ordinal))
            {
                var capabilityAcquireFixture = new Button { Content = "UI test: capability acquisition proposal" };
                AutomationProperties.SetAutomationId(capabilityAcquireFixture, "ModelHub_TestCapabilityAcquireFixture_Button");
                capabilityAcquireFixture.Click += (_, _) =>
                {
                    SetCapabilityAcquisitionProposal(new CapabilityAcquisitionProposal
                    {
                        Outcome = CapabilityAcquisitionOutcome.ProposeWithConsent,
                        Capability = "image editing",
                        ModelName = "instruct-pix2pix-gguf",
                        RepoId = "timbrooks/instruct-pix2pix",
                        FileName = "instruct-pix2pix.gguf",
                        DownloadSizeBytes = 1536L * 1024L * 1024L,
                        StorageImpactBytes = 2048L * 1024L * 1024L,
                        LicenceDecisionNeeded = false
                    });
                };
                body.Children.Add(capabilityAcquireFixture);
            }
#endif

            body.Children.Add(_capabilityAcquireCard);
            // Kept so ApplyInterfaceMode can retitle and reorder them for Simple vs Advanced.
            _body = body;
            _recommendedSection = Section(StartItalian ? "MODELLI DI TESTO CONSIGLIATI" : "RECOMMENDED TEXT MODELS", _recommended);
            _recommendedTitle = (TextBlock)((StackPanel)_recommendedSection.Child).Children[0];
            _searchSection = Section(StartItalian ? "CERCA / CONFRONTA GGUF" : "SEARCH / COMPARE GGUF", _results);
            _mediaSection = Section(StartItalian ? "MODELLI MULTIMEDIALI · IMMAGINI / VIDEO / MODIFICA" : "MEDIA MODELS · IMAGE / VIDEO / EDIT", _media);
            _downloadsSection = Section(StartItalian ? "CODA DI DOWNLOAD" : "DOWNLOAD QUEUE", _downloads);
            _installedSection = Section(StartItalian ? "LIBRERIA MODELLI DI TESTO INSTALLATI" : "INSTALLED TEXT MODEL LIBRARY", _installed);
            body.Children.Add(_recommendedSection);
            body.Children.Add(_searchSection);
            body.Children.Add(_installedSection);
            BuildHubTabs(outer, body);
            UpdateActivityBarVisibility();
            return root;
        }

        private static Border Section(string title, Panel content)
        {
            var panel = new StackPanel { Spacing = 10 };
            panel.Children.Add(new TextBlock { Text = title, FontSize = 12, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Opacity = 0.72 });
            panel.Children.Add(content);
            return new Border { Padding = new Thickness(16), CornerRadius = new CornerRadius(10), BorderThickness = new Thickness(1), Child = panel };
        }

        public void ApplyInterfaceMode(bool advanced)
        {
            // The Corporate package has only local text GGUFs. A previously saved
            // Advanced preference must never resurrect candidate/media tools here.
            if (CorporateMode.IsActive) advanced = false;
            if (advanced != _isAdvancedMode)
            {
                RetireColdDiagnosticView();
                RetirePreparedEvidenceView();
                _measuredShortlistVisit.Retire();
                RetireSimpleTrendingReview();
            }
            if (_simpleTrendingPanel is not null)
                _simpleTrendingPanel.Visibility = advanced ? Visibility.Collapsed : Visibility.Visible;
            bool becameAdvanced = advanced && !_isAdvancedMode;
            _isAdvancedMode = advanced;
            RenderSuggestions();
            if (_recommended != null && _lastRecommendedModels.Count > 0) RenderRecommended(_lastRecommendedModels);
            if (_recommendedTitle != null)
            {
                _recommendedTitle.Text = ModelHubSimpleModePresenter.GetRecommendedSectionTitle(advanced, StartItalian);
            }

            Visibility advancedVisibility = advanced ? Visibility.Visible : Visibility.Collapsed;
            if (_candidateActions != null) _candidateActions.Visibility = advancedVisibility;
            if (_cohortFilterRow != null) _cohortFilterRow.Visibility = advancedVisibility;
            _explicitDiscoveryStatus.Visibility = advancedVisibility;
            if (_candidateFilterRow != null) _candidateFilterRow.Visibility = advancedVisibility;
            if (_candidateUtilityActions != null) _candidateUtilityActions.Visibility = advancedVisibility;
            _candidateUtilityStatus.Visibility = advancedVisibility;
            if (_candidatesSection != null) _candidatesSection.Visibility = advancedVisibility;

            ReorderSections(advanced);
            // The simple home defers heavy candidate/evaluation queries. Fetch them only
            // when the user actually opens the Advanced surface.
            if (becameAdvanced && IsLoaded && Visibility == Visibility.Visible)
                _ = RefreshAllAsync();
        }

        private void ReorderSections(bool advanced)
        {
            if (_body == null || _recommendedSection == null || _candidatesSection == null
                || _searchSection == null || _mediaSection == null || _downloadsSection == null
                || _installedSection == null || _candidateActions == null || _candidateFilterRow == null
                || _candidateUtilityActions == null)
            {
                return;
            }

            var elementsToMove = new List<UIElement>
            {
                _candidateActions,
                _explicitDiscoveryStatus,
                _candidateFilterRow,
                _candidateUtilityActions,
                _candidateUtilityStatus,
                _candidatesSection
            };
            if (_suggestionsSection != null) elementsToMove.Add(_suggestionsSection);
            if (_cohortFilterRow != null) elementsToMove.Add(_cohortFilterRow);
            elementsToMove.AddRange(_debugFixtures);
            elementsToMove.Add(_recommendedSection);
            elementsToMove.Add(_searchSection);
            elementsToMove.Add(_installedSection);

            foreach (var elem in elementsToMove)
            {
                _body.Children.Remove(elem);
            }

            if (_suggestionsSection != null) _body.Children.Add(_suggestionsSection);
            if (advanced)
            {
                if (_cohortFilterRow != null) _body.Children.Add(_cohortFilterRow);
                _body.Children.Add(_candidateActions);
                _body.Children.Add(_explicitDiscoveryStatus);
                _body.Children.Add(_candidateFilterRow);
                _body.Children.Add(_candidateUtilityActions);
                _body.Children.Add(_candidateUtilityStatus);
                _body.Children.Add(_candidatesSection);
                foreach (var debugFixture in _debugFixtures)
                {
                    _body.Children.Add(debugFixture);
                }
                _body.Children.Add(_recommendedSection);
                _body.Children.Add(_installedSection);
                _body.Children.Add(_searchSection);
            }
            else
            {
                _body.Children.Add(_recommendedSection);
                _body.Children.Add(_installedSection);
                _body.Children.Add(_searchSection);
                if (_cohortFilterRow != null) _body.Children.Add(_cohortFilterRow);
                _body.Children.Add(_candidateActions);
                _body.Children.Add(_explicitDiscoveryStatus);
                _body.Children.Add(_candidateFilterRow);
                _body.Children.Add(_candidateUtilityActions);
                _body.Children.Add(_candidateUtilityStatus);
                _body.Children.Add(_candidatesSection);
                foreach (var debugFixture in _debugFixtures)
                {
                    _body.Children.Add(debugFixture);
                }
            }
        }

        private void AddDebugFixture(Panel body, UIElement fixture)
        {
            _debugFixtures.Add(fixture);
            body.Children.Add(fixture);
        }

        private async Task RefreshAllAsync()
        {
            if (_candidateIgnoreInFlight.Count > 0)
            {
                _refreshAfterCandidateIgnore = true;
                return;
            }

            int generation = ++_refreshGeneration;
            RetireStartRecommendationRefresh();
            RetireSimpleTrendingReview();
            InvalidateLegacyCheckpointCopy();
            await using var request = _refreshRequest.Begin();
            _discoveryOnlinePolicyAllowed = null;
            bool refreshPublished = false;
            InvalidatePendingSearch();
            _refreshBusy = true;
            InvalidateDiscoverSpeed();
            InvalidateCandidateUtilityComparisons();
            _candidateUtilityPolicyUnavailable = true;
            RenderCandidates();
            RenderCandidateUtilityPolicyStatus();
            _refreshCts?.Cancel();
            _refreshCts?.Dispose();
            _refreshCts = new CancellationTokenSource();
            SetBusy(true, StartItalian ? "Aggiornamento di Model Hub…" : "Refreshing Model Hub…");
            try
            {
                Task<FirstModelAdvice?> adviceTask = CorporateMode.IsActive
                    ? Task.FromResult<FirstModelAdvice?>(null)
                    : request.Start(TryGetFirstModelAdviceAsync);
                Task<List<ModelDownloadStatus>> downloadsTask = request.Start(ct => ModelDownloadClient.Current.ListModelHubDownloadsAsync(ct));
                Task<(List<ManagedModelInfo> Models, WorkflowQueueIdentity? Peer)> installedTask =
                    request.Start(ct => ModelRoutingClient.Current.ReadManagedInventoryForReviewAsync(ct));
                // Corporate Lite has no media engines: don't fetch/check them merely
                // because the user opened the AI model library.
                Task<List<MediaCheckpointStatus>> mediaTask = CorporateMode.IsActive
                    ? Task.FromResult(new List<MediaCheckpointStatus>())
                    : request.Start(ct => ModelDownloadClient.Current.ListMediaCheckpointsAsync(ct));
                Task<List<RecommendedCheckpoint>> mediaRecommendedTask = CorporateMode.IsActive
                    ? Task.FromResult(new List<RecommendedCheckpoint>())
                    : request.Start(ct => ModelDownloadClient.Current.GetRecommendedMediaCheckpointsAsync(ct));
                Task<MediaCatalogueResponse?> mediaCatalogueTask = CorporateMode.IsActive
                    ? Task.FromResult<MediaCatalogueResponse?>(null)
                    : request.Start(TryGetMediaCatalogueAsync);
                Task<RuntimeManagerHardwareStatus?> hardwareTask = CorporateMode.IsActive
                    ? Task.FromResult<RuntimeManagerHardwareStatus?>(null)
                    : request.Start(TryGetHardwareAsync);
                Task<AiStorageBudgetStatus?> storageBudgetTask = request.Start(TryGetStorageBudgetAsync);
                Task<ModelDiscoveryCatalog?> discoveryTask = CorporateMode.IsActive
                    ? Task.FromResult<ModelDiscoveryCatalog?>(null)
                    : request.Start(TryGetDiscoveryCatalogAsync);
                Task<List<CandidateEvaluationJobStatus>?> candidateJobHistoryTask = _isAdvancedMode
                    ? request.Start(TryGetCandidateJobHistoryAsync)
                    : Task.FromResult<List<CandidateEvaluationJobStatus>?>(null);
                Task<CandidateUtilityPolicyStatus?> candidateUtilityPolicyTask = _isAdvancedMode
                    ? request.Start(TryGetCandidateUtilityPolicyAsync)
                    : Task.FromResult<CandidateUtilityPolicyStatus?>(null);
                Task<CandidateRecommendationStatusResponse?> recommendationStatusTask = _isAdvancedMode
                    ? request.Start(TryGetRecommendationStatusAsync)
                    : Task.FromResult<CandidateRecommendationStatusResponse?>(null);
                Task<List<ManagedModelInfo>?> incompleteSetsTask = CorporateMode.IsActive
                    ? Task.FromResult<List<ManagedModelInfo>?>(null)
                    : request.Start(TryGetIncompleteSplitSetsAsync);
                Task<SuggestionFeedStatusDto?> maintenanceTask = CorporateMode.IsActive
                    ? Task.FromResult<SuggestionFeedStatusDto?>(null)
                    : request.Start(TryGetMaintenanceStatusAsync);
                await Task.WhenAll(maintenanceTask, adviceTask, downloadsTask, installedTask, mediaTask, mediaRecommendedTask, mediaCatalogueTask,
                    hardwareTask, storageBudgetTask, discoveryTask, candidateJobHistoryTask, candidateUtilityPolicyTask,
                    recommendationStatusTask, incompleteSetsTask);
                // A client can complete after cancellation (or ignore its token entirely). Only
                // the most recent refresh may publish state into the view.
                if (!request.IsCurrent || generation != _refreshGeneration) return;

                if (candidateJobHistoryTask.Result is { } candidateJobHistory)
                {
                    ReconcileCandidateJobHistory(candidateJobHistory);
                    _candidateJobHistoryRefreshFailed = false;
                }
                else _candidateJobHistoryRefreshFailed = _isAdvancedMode;

                _hardware = hardwareTask.Result;
                _storageBudget = storageBudgetTask.Result;
                // A failed optional catalog fetch must not erase cards already inspected locally, but
                // the view must say that those cards are earlier data rather than a fresh catalog.
                if (discoveryTask.Result is { } refreshedCatalog)
                {
                    _discoveryCatalog = refreshedCatalog;
                    _catalogStale = false;
                }
                else if (_discoveryCatalog != null) _catalogStale = true;
                _candidateUtilityPolicy = candidateUtilityPolicyTask.Result;
                _candidateUtilityPolicyUnavailable = candidateUtilityPolicyTask.Result == null;
                _recommendationStatus = recommendationStatusTask.Result; // null = unknown: no promote/rollback is offered
                _candidatePromotable.Clear();
                _candidateUtilityResultMessages.Clear();
                ClearMeasuredShortlistDisplays();
                _candidateUtilityPairTargets.Clear();
                _advancedPairPromotions.Clear();
                var reviewedInventory = installedTask.Result;
                _managedModels = reviewedInventory.Models;
                _discoverReviewedInventory = reviewedInventory.Peer is { } peer ? (_managedModels, peer) : null;
                _downloadJobs = downloadsTask.Result;
                _candidateDownloadUnknown.Clear();
                RenderHardwareSummary();
                _maintenanceStatus = maintenanceTask.Result;
                _maintenanceUnavailable = maintenanceTask.Result == null;
                RenderSuggestions();
                _firstAdvice = adviceTask.Result;
                _discoveryOnlinePolicyAllowed = _firstAdvice is { } advice ? !advice.OfflineMode : null;
                _startRecommended = FirstModelRecommendationPresenter.PickDiscoveryHints(_firstAdvice)
                    .Select(candidate => candidate.Model).ToArray();
                RenderRecommended(_startRecommended);
                _startMediaStatuses = mediaTask.Result;
                _discoverMediaOffers = mediaRecommendedTask.Result;
                // All may keep previously displayed data, but the input-specific guide requires
                // a positively observed current catalogue from this exact successful view refresh.
                _mediaStartImageGuideCatalogue = mediaCatalogueTask.Result;
                _mediaCatalogue = mediaCatalogueTask.Result ?? _mediaCatalogue;
                _startHubLoaded = true;
                RenderDownloads(downloadsTask.Result);
                RenderInstalled(_managedModels);
                if (!CorporateMode.IsActive) RenderDiscover();
                RenderIncompleteSplitSets(incompleteSetsTask.Result);
                RenderCandidates();
                RenderCandidateUtilityPolicyStatus();
                RenderMedia(mediaTask.Result, mediaRecommendedTask.Result, downloadsTask.Result);
                RenderHuggingFaceRows(downloadsTask.Result);
                RenderDiscoveryRefreshStatus();
                _status.Text = _managedModels.Count + T(" PaRuX-managed GGUF model(s) (models you linked from elsewhere are listed in Settings > Models) · ", " modelli GGUF gestiti da PaRuX (i modelli collegati da altrove sono elencati in Impostazioni > Modelli) · ")
                    + mediaTask.Result.Count + T(" media role(s) · ", " ruoli multimediali · ") + downloadsTask.Result.Count + T(" download job(s) · ", " job di download · ")
                    + (_discoveryCatalog?.Candidates.Count ?? 0) + T(" discovered Candidate(s).", " candidati scoperti.");
                if (_catalogStale) _status.Text += " · " + StaleCatalogMessage;
                ShowActiveTransfer(downloadsTask.Result);
                if (_candidateJobHistoryRefreshFailed && !downloadsTask.Result.Any(IsActive))
                    _status.Text += StartItalian
                        ? " · Cronologia di valutazione dei candidati non disponibile; lo stato locale è stato mantenuto."
                        : " · Candidate evaluation history unavailable; local state was preserved.";
                UpdateDownloadPolling(downloadsTask.Result);
                UpdateCandidateEvaluationPolling();
                _ = RefreshStartAsync();
                refreshPublished = true;
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                if (request.IsCurrent && generation == _refreshGeneration)
                    _status.Text = (StartItalian ? "Aggiornamento di Model Hub non riuscito: " : "Model Hub refresh failed: ") + ex.Message;
            }
            finally
            {
                if (request.IsCurrent && generation == _refreshGeneration)
                {
                    if (!refreshPublished)
                    {
                        _discoveryOnlinePolicyAllowed = null;
                        RenderDiscoveryRefreshStatus();
                    }
                    _refreshBusy = false;
                    SetBusy(false, _status.Text);
                }
            }
        }

        private void InvalidatePendingRefresh(bool keepExplicitDiscovery = false)
        {
            ++_refreshGeneration;
            _discoveryOnlinePolicyAllowed = null;
            RenderDiscoveryRefreshStatus();
            InvalidateCandidateUtilityComparisons();
            InvalidateDiscoverSpeed();
            _refreshRequest.Invalidate();
            if (!keepExplicitDiscovery) InvalidateExplicitDiscovery();
            _refreshCts?.Cancel();
            InvalidatePendingSearch();
            _refreshBusy = false;
            SetBusy(false, _status.Text);
        }

        private void InvalidateExplicitDiscovery()
        {
            ++_explicitDiscoveryOperationId;
            // The running operation owns (and disposes) its source; this field is only a cancel
            // handle, so clear it here to avoid cancelling an already-disposed source later.
            CancellationTokenSource? running = _explicitDiscoveryCts;
            _explicitDiscoveryCts = null;
            if (running != null)
            {
                running.Cancel();
                _explicitDiscoveryStatus.Text = StartItalian
                    ? "Il controllo del repository specifico è stato interrotto prima di mostrare il risultato. "
                      + "Le schede esistenti rimangono; nessuna azione è stata eseguita sui modelli."
                    : "Specific repository check was interrupted before its outcome was shown. "
                      + "Existing cards remain; no model action was taken.";
            }
            _explicitDiscoveryButton.IsEnabled = true;
        }

        private void InvalidatePendingSearch() => _searchRequest.Invalidate();

        private static bool IsActive(ModelDownloadStatus job) => ModelDownloadStatusPolicy.IsActive(job.Status);

        /// <summary>Puts the running transfer in the one line that is always on screen. The queue
        /// itself sits further down the page, which is no help to somebody who has just pressed
        /// Download and is looking for any sign that something is happening.</summary>
        private void ShowActiveTransfer(IReadOnlyList<ModelDownloadStatus> jobs)
        {
            ModelDownloadStatus? active = jobs.FirstOrDefault(IsActive);
            if (active == null) return;

            if (active.VerificationOnly)
            {
                _status.Text = active.FileName + " · " + ModelDownloadPresentationPolicy.DescribeStatus(active);
                return;
            }

            string detail = active.TotalBytes > 0
                ? FormatBytes(active.BytesDownloaded) + " / " + FormatBytes(active.TotalBytes)
                  + " (" + (active.BytesDownloaded * 100 / active.TotalBytes) + "%)"
                : FormatBytes(active.BytesDownloaded) + (StartItalian ? " finora" : " so far");

            string state = active.Status switch
            {
                "queued" => StartItalian ? "In coda: " : "Queued: ",
                "retrying" => StartItalian ? "Nuovo tentativo " : "Retrying ",
                _ => StartItalian ? "Download in corso: " : "Downloading "
            };
            _status.Text = state
                + active.FileName + " · " + detail
                + (jobs.Count(IsActive) > 1 ? " · " + (jobs.Count(IsActive) - 1) + (StartItalian ? " altri attivi" : " more active") : string.Empty);
            string transferDetails = ModelDownloadPresentationPolicy.FormatDetails(active);
            if (transferDetails.Length > 0) _status.Text += " · " + transferDetails;
        }

        private void UpdateDownloadPolling(IReadOnlyList<ModelDownloadStatus> jobs)
        {
            if (Visibility != Visibility.Visible)
            {
                _downloadPoll?.Stop();
                return;
            }
            if (!jobs.Any(IsActive))
            {
                _downloadPoll?.Stop();
                return;
            }

            EnsureDownloadPolling();
        }

        private void EnsureDownloadPolling()
        {
            if (_downloadPoll == null)
            {
                _downloadPoll = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
                _downloadPoll.Tick += async (_, _) => await PollDownloadsAsync();
            }
            if (!_downloadPoll.IsEnabled) _downloadPoll.Start();
        }

        /// <summary>Queue-only refresh: no busy indicator and no hardware/search round trips, so a
        /// transfer can be watched without the whole workspace flickering every two seconds.</summary>
        private async Task PollDownloadsAsync()
        {
            if (Visibility != Visibility.Visible)
            {
                _downloadPoll?.Stop();
                return;
            }
            if (_pollInFlight) return;
            _pollInFlight = true;
            try
            {
                List<ModelDownloadStatus> jobs =
                    await ModelDownloadClient.Current.ListModelHubDownloadsAsync(CancellationToken.None);
                _downloadJobs = jobs;
                RenderDownloads(jobs);
                ShowActiveTransfer(jobs);

                if (!jobs.Any(IsActive))
                {
                    // Finished, paused or failed: one full refresh so the installed-model list and
                    // the counters reflect the file that just landed.
                    _downloadPoll?.Stop();
                    await RefreshAllAsync();
                }
            }
            catch (Exception ex)
            {
                // A single failed poll is not worth tearing the timer down; the next tick retries.
                Log.Write("Model Hub download poll failed: " + ex.Message);
            }
            finally { _pollInFlight = false; }
        }

        private static async Task<RuntimeManagerHardwareStatus?> TryGetHardwareAsync(CancellationToken ct)
        {
            try { return await RuntimeManagerClient.Current.GetStatusAsync(ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { throw; }
            catch { return null; }
        }

        private static async Task<AiStorageBudgetStatus?> TryGetStorageBudgetAsync(CancellationToken ct)
        {
            try { return await ModelDownloadClient.Current.GetBudgetAsync(ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { throw; }
            catch { return null; }
        }

        private static async Task<ModelDiscoveryCatalog?> TryGetDiscoveryCatalogAsync(CancellationToken ct)
        {
            try { return await ModelDownloadClient.Current.GetDiscoveryCatalogAsync(ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { throw; }
            catch { return null; }
        }

        private static async Task<List<CandidateEvaluationJobStatus>?> TryGetCandidateJobHistoryAsync(CancellationToken ct)
        {
            try { return await ModelDownloadClient.Current.ListCandidateEvaluationJobsAsync(ct).ConfigureAwait(false); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch { return null; }
        }

        private static async Task<CandidateRecommendationStatusResponse?> TryGetRecommendationStatusAsync(CancellationToken ct)
        {
            try { return await ModelDownloadClient.Current.GetCandidateRecommendationStatusAsync(ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { throw; }
            catch (Exception) { return null; }
        }

        private static async Task<CandidateUtilityPolicyStatus?> TryGetCandidateUtilityPolicyAsync(CancellationToken ct)
        {
            try { return await ModelDownloadClient.Current.GetCandidateUtilityPolicyAsync(ct).ConfigureAwait(false); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch { return null; }
        }

        private void RenderCandidateUtilityPolicyStatus()
        {
            bool canMutatePolicy = !_candidateUtilityPolicyUnavailable
                && !_candidateUtilityPolicyMutationInFlight
                && _candidateUtilityCompareInFlight.Count == 0;
            _candidateUtilityConfigureButton.IsEnabled = canMutatePolicy;
            _candidateUtilityResetButton.Visibility = _candidateUtilityPolicy?.Configured == true
                || _candidateUtilityPolicyUnavailable
                ? Visibility.Visible : Visibility.Collapsed;
            _candidateUtilityResetButton.IsEnabled = !_candidateUtilityPolicyMutationInFlight
                && _candidateUtilityCompareInFlight.Count == 0;

            if (_candidateUtilityPolicyUnavailable)
            {
                _candidateUtilityStatus.Text = StartItalian
                    ? "Disponibilità dei criteri di confronto candidati non disponibile. Il confronto rimane disabilitato fino a quando Core non conferma lo stato dei criteri espliciti."
                    : "Candidate comparison policy readiness is unavailable. Comparison stays disabled until Core confirms the explicit policy state.";
                return;
            }

            if (_candidateUtilityPolicy is { Readiness: "RetiredEvidence" })
            {
                _candidateUtilityStatus.Text = StartItalian
                    ? "I criteri salvati usano una verifica di qualità precedente. Riconfigura i criteri e ripeti la valutazione prima di confrontare i modelli. Lo storico resta disponibile."
                    : "The saved policy uses an older quality check. Configure the policy again and rerun evaluation before comparing models. History remains available.";
                return;
            }

            if (_candidateUtilityPolicy is not { Configured: true, Readiness: "WellFormed", Policy: not null } status)
            {
                string? reason = _candidateUtilityPolicy?.ReasonCode;
                _candidateUtilityStatus.Text = string.IsNullOrWhiteSpace(reason) || reason == "not_configured"
                    ? (StartItalian
                        ? "Criteri di confronto candidati: non configurati. Nessuna soglia impostata; confronti e raccomandazioni non sono disponibili."
                        : "Candidate comparison policy: not configured. No thresholds are assumed; comparisons and recommendations are unavailable.")
                    : (StartItalian
                        ? "I criteri di confronto candidati non sono pronti (" + LimitDisplay(reason, 60)
                            + "). Il confronto rimane disabilitato; nessuna soglia impostata."
                        : "Candidate comparison policy is not ready (" + LimitDisplay(reason, 60)
                            + "). Comparison stays disabled; no thresholds are assumed.");
                return;
            }

            _candidateUtilityStatus.Text = StartItalian
                ? "Criteri espliciti di utilità dei candidati caricati per "
                  + LimitDisplay(status.Policy.Capability, 80)
                  + ". Il confronto richiede soglie minime separate di qualità/affidabilità e margini di latenza TTFT e risposta finale; ogni risultato richiede revisione umana e non costituisce una raccomandazione o affermazione di eccellenza assoluta."
                : "Explicit Candidate utility policy loaded for "
                  + LimitDisplay(status.Policy.Capability, 80)
                  + ". Comparison requires separate quality/reliability floors plus TTFT and final-response latency margins; any result requires human review and is not a recommendation or best-in-class claim.";
        }

        private async Task ConfigureCandidateUtilityPolicyAsync(bool useTestContextFixture = false)
        {
            bool testFixtureAllowed = false;
#if DEBUG
            testFixtureAllowed = useTestContextFixture
                && string.Equals(Environment.GetEnvironmentVariable("PARUX_UI_TEST_CANDIDATE_UTILITY_POLICY"), "1", StringComparison.Ordinal);
#endif
            if ((_candidateUtilityPolicyUnavailable && !testFixtureAllowed) || _candidateUtilityPolicyMutationInFlight
                || _candidateUtilityCompareInFlight.Count > 0)
                return;

            InvalidatePendingRefresh();
            _candidateUtilityPolicyMutationInFlight = true;
            RenderCandidates();
            RenderCandidateUtilityPolicyStatus();
            try
            {
                string? qualityProfileId = testFixtureAllowed
                    ? CandidateEvaluationScope.ChatInstructionFollowingQualityProfileId
                    : await ChooseCandidateQualityProfileAsync(forPolicyConfiguration: true);
                if (qualityProfileId is null) return;

                CandidateUtilityPolicyCalibrationContext context;
#if DEBUG
                context = testFixtureAllowed
                    ? CreateCandidateUtilityCalibrationContextFixture()
                    : await ModelDownloadClient.Current.GetCandidateUtilityPolicyContextAsync(CancellationToken.None, qualityProfileId);
#else
                context = await ModelDownloadClient.Current.GetCandidateUtilityPolicyContextAsync(CancellationToken.None, qualityProfileId);
#endif
                CandidateUtilityPolicyDefinition? existingPolicy = _candidateUtilityPolicy?.Policy;
                bool sameScope = existingPolicy != null && PolicyMatchesContext(existingPolicy, context);
                var content = new StackPanel { Spacing = 10 };
                bool generalChatScope = context.QualityProfileId == CandidateEvaluationScope.GeneralChatQualityProfileId;
                content.Children.Add(new TextBlock
                {
                    Text = (StartItalian
                        ? "Questi sono criteri di confronto espliciti, non soglie consigliate. Nessun valore è precompilato per i nuovi criteri. L'ambito di evidenza selezionato è "
                        : "These are explicit comparison criteria, not recommended thresholds. No values are filled in for a new policy. The selected evidence scope is ")
                        + context.Capability + " (" + context.QualityProfileId + " v"
                        + context.QualityProfileVersion.ToString(CultureInfo.InvariantCulture) + "). "
                        + (generalChatScope
                            ? (StartItalian
                                ? "Misura solo compiti limitati di chat generale standard × bilanciata; non stabilisce qualità di programmazione, altre modalità o eccellenza assoluta. I criteri devono mantenere almeno il 90% di qualità, il 95% di affidabilità su nuovo processo e 5 esecuzioni distinte."
                                : "It measures bounded standard × balanced general-chat tasks only; it does not establish coding, other modality or best-in-class quality. The policy must retain at least 90% quality, 95% fresh-process reliability and 5 distinct runs.")
                            : (StartItalian
                                ? "È il profilo di smoke test rapido fisso solo per evidenza di confronto; non stabilisce qualità di chat generale, programmazione, ragionamento o eccellenza assoluta."
                                : "It is the fixed quick-check smoke profile for comparison evidence only; it does not establish general-chat, coding, reasoning or best-in-class quality.")),
                    TextWrapping = TextWrapping.Wrap
                });
                if (existingPolicy != null && !sameScope)
                {
                    content.Children.Add(new TextBlock
                    {
                        Text = StartItalian
                            ? "I criteri salvati appartengono a un diverso ambito di macchina/runtime/build/configurazione. Non verranno trasferiti; inserisci nuovamente tutti i valori per questo ambito."
                            : "The saved criteria belong to a different machine/runtime/build/configuration scope. They will not be carried over; enter all values again for this scope.",
                        TextWrapping = TextWrapping.Wrap,
                        FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
                    });
                }
                else if (sameScope)
                {
                    content.Children.Add(new TextBlock
                    {
                        Text = StartItalian
                            ? "Visualizzazione dei valori salvati in precedenza per questo esatto ambito. Il salvataggio sostituisce tali criteri espliciti."
                            : "Showing the previously saved values for this exact scope. Saving replaces that explicit policy.",
                        TextWrapping = TextWrapping.Wrap,
                        Opacity = 0.8
                    });
                }

                string fingerprintText = (StartItalian ? "Ambito esatto gestito da Core (sola lettura)\n" : "Exact Core-owned scope (read-only)\n")
                    + "Hardware: " + context.QualityEnvironment.HardwareFingerprint + "\n"
                    + "Runtime: " + context.QualityEnvironment.RuntimeFingerprint + "\n"
                    + (StartItalian ? "File binario runtime: " : "Runtime binary: ") + context.QualityEnvironment.BinaryFingerprint + "\n"
                    + (StartItalian ? "Configurazione di valutazione: " : "Evaluation configuration: ") + context.QualityEnvironment.ConfigurationFingerprint + "\n"
                    + (StartItalian ? "Impronta contesto: " : "Context fingerprint: ") + context.ContextFingerprint;
                content.Children.Add(new TextBlock { Text = fingerprintText, TextWrapping = TextWrapping.Wrap, FontSize = 12 });

                var passRate = AddPolicyCriteriaField(content,
                    StartItalian ? "Tasso minimo di superamento qualità attività (%)" : "Minimum task-quality pass rate (%)",
                    "ModelHub_CandidateUtilityQualityFloor_TextBox", sameScope ? FormatBasisPoints(existingPolicy!.MinimumQualityPassRateBasisPoints) : null);
                var reliability = AddPolicyCriteriaField(content,
                    StartItalian ? "Affidabilità minima su nuovo processo (%)" : "Minimum fresh-process reliability (%)",
                    "ModelHub_CandidateUtilityReliabilityFloor_TextBox", sameScope ? FormatBasisPoints(existingPolicy!.MinimumQualityReliabilityBasisPoints) : null);
                var runCount = AddPolicyCriteriaField(content,
                    (StartItalian ? "Esecuzioni distinte minime di qualità (2–" : "Minimum distinct quality runs (2–") + context.MaximumQualityRunCount.ToString(CultureInfo.InvariantCulture) + ")",
                    "ModelHub_CandidateUtilityMinimumRuns_TextBox",
                    sameScope ? existingPolicy!.MinimumQualityRunCount?.ToString(CultureInfo.InvariantCulture) : null);
                var ttftMargin = AddPolicyCriteriaField(content,
                    StartItalian ? "Miglioramento minimo TTFT rispetto al modello attivo (%) · inferiore è migliore" : "Minimum TTFT improvement over active model (%) · lower is better",
                    "ModelHub_CandidateUtilityTtftMargin_TextBox",
                    sameScope ? FormatBasisPoints(existingPolicy!.MinimumTimeToFirstTokenMarginBasisPoints) : null);
                var completionMargin = AddPolicyCriteriaField(content,
                    StartItalian ? "Miglioramento minimo latenza risposta finale (%) · inferiore è migliore" : "Minimum final-response latency improvement (%) · lower is better",
                    "ModelHub_CandidateUtilityCompletionMargin_TextBox",
                    sameScope ? FormatBasisPoints(existingPolicy!.MinimumCompletionLatencyMarginBasisPoints) : null);
                var error = new TextBlock { TextWrapping = TextWrapping.Wrap, Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.IndianRed) };
                AutomationProperties.SetAutomationId(error, "ModelHub_CandidateUtilityConfigureError_Text");
                content.Children.Add(error);

                var scroll = new ScrollViewer
                {
                    Content = content,
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                    MaxHeight = 560
                };
                var dialog = new ContentDialog
                {
                    Title = StartItalian ? "Imposta criteri espliciti di confronto candidati" : "Set explicit Candidate comparison criteria",
                    Content = scroll,
                    PrimaryButtonText = StartItalian ? "Salva criteri" : "Save criteria",
                    CloseButtonText = StartItalian ? "Annulla" : "Cancel",
                    DefaultButton = ContentDialogButton.Primary,
                    XamlRoot = XamlRoot,
                    MaxWidth = 900
                };
                dialog.Resources["ContentDialogMaxWidth"] = 900d;
                AutomationProperties.SetAutomationId(dialog, "ModelHub_CandidateUtilityConfigure_Dialog");
                dialog.PrimaryButtonClick += async (_, args) =>
                {
                    args.Cancel = true;
                    ContentDialogButtonClickDeferral deferral = args.GetDeferral();
                    try
                    {
                        if (!TryParsePercentBasisPoints(passRate.Text, 10000, out int passRateBasisPoints)
                            || !TryParsePercentBasisPoints(reliability.Text, 10000, out int reliabilityBasisPoints)
                            || !int.TryParse(runCount.Text, NumberStyles.None, CultureInfo.InvariantCulture, out int minimumRuns)
                            || minimumRuns < 2 || minimumRuns > context.MaximumQualityRunCount
                            || (generalChatScope && (passRateBasisPoints < 9000 || reliabilityBasisPoints < 9500 || minimumRuns < 5))
                            || !TryParsePercentBasisPoints(ttftMargin.Text,
                                Math.Min(context.MaximumMarginBasisPoints, 10000), out int ttftBasisPoints)
                            || !TryParsePercentBasisPoints(completionMargin.Text,
                                Math.Min(context.MaximumMarginBasisPoints, 10000), out int completionBasisPoints))
                        {
                            error.Text = generalChatScope
                                ? (StartItalian
                                    ? "Inserisci tutti i valori richiesti. I criteri per la chat generale non possono essere inferiori al 90,00% di qualità attività, al 95,00% di affidabilità su nuovo processo o a 5 esecuzioni distinte; anche le altre percentuali e il numero di esecuzioni devono rientrare negli intervalli indicati."
                                    : "Enter every required value. General chat criteria cannot be lower than 90.00% task quality, 95.00% fresh-process reliability or 5 distinct runs; other percentages and run count must also be within the displayed ranges.")
                                : (StartItalian
                                    ? "Inserisci tutti i valori richiesti. Le percentuali devono essere comprese tra 0,01 e 100,00 con al massimo due decimali; il numero di esecuzioni deve rientrare nell'intervallo visualizzato."
                                    : "Enter every required value. Percentages must be between 0.01 and 100.00 with at most two decimals; run count must be within the displayed range.");
                            return;
                        }

                        var request = new CandidateUtilityPolicyConfigurationRequest(
                            context.ContextFingerprint,
                            passRateBasisPoints,
                            reliabilityBasisPoints,
                            minimumRuns,
                            ttftBasisPoints,
                            completionBasisPoints,
                            context.QualityProfileId);
                        CandidateUtilityPolicyStatus saved = await ModelDownloadClient.Current
                            .ConfigureCandidateUtilityPolicyAsync(request, CancellationToken.None);
                        if (!saved.Configured || saved.Readiness != "WellFormed" || saved.Policy == null)
                        {
                            error.Text = StartItalian
                                ? "Core non ha confermato criteri completi. Nessun esito positivo presunto."
                                : "Core did not confirm a complete policy. No success was assumed.";
                            return;
                        }

                        _candidateUtilityPolicy = saved;
                        _candidateUtilityPolicyUnavailable = false;
                        _candidateUtilityResultMessages.Clear();
                        ClearMeasuredShortlistDisplays();
                        _candidateUtilityPairTargets.Clear();
                        _advancedPairPromotions.Clear();
                        _candidateUtilityStateVersion++;
                        RenderCandidateUtilityPolicyStatus();
                        RenderCandidates();
                        _status.Text = StartItalian
                            ? "Criteri espliciti di confronto candidati salvati per l'ambito hardware/runtime visualizzato. Nessun modello promosso e l'instradamento non è cambiato."
                            : "Explicit Candidate comparison criteria saved for the displayed hardware/runtime scope. No model was promoted and routing did not change.";
                        dialog.Hide();
                    }
                    catch (Exception ex)
                    {
                        error.Text = (StartItalian ? "I criteri non sono stati salvati: " : "Criteria were not saved: ") + LimitDisplay(ex.Message, 220)
                            + (StartItalian ? ". Aggiorna il Model Hub e riprova se il contesto hardware/runtime è cambiato." : ". Refresh the Model Hub and retry if the hardware/runtime context changed.");
                    }
                    finally { deferral.Complete(); }
                };
                await dialog.ShowAsync();
            }
            catch (Exception ex)
            {
                _status.Text = (StartItalian ? "Criteri di confronto non disponibili: " : "Comparison criteria are unavailable: ") + LimitDisplay(ex.Message, 180)
                    + (StartItalian ? ". Nessun criterio o stato del modello modificato." : ". No policy or model state was changed.");
            }
            finally
            {
                _candidateUtilityPolicyMutationInFlight = false;
                RenderCandidates();
                RenderCandidateUtilityPolicyStatus();
            }
        }

        private async Task ResetCandidateUtilityPolicyAsync()
        {
            if (_candidateUtilityPolicyMutationInFlight
                || _candidateUtilityCompareInFlight.Count > 0
                || (!_candidateUtilityPolicyUnavailable && _candidateUtilityPolicy?.Configured != true))
                return;

            var confirm = new ContentDialog
            {
                Title = StartItalian ? "Reimpostare i criteri di confronto candidati?" : "Reset Candidate comparison criteria?",
                Content = StartItalian
                    ? "Questo rimuove i criteri di confronto salvati localmente. Non elimina modelli o evidenze e non crea soglie sostitutive."
                    : "This removes the locally saved comparison policy. It does not delete models or evidence, and it does not create replacement thresholds.",
                PrimaryButtonText = StartItalian ? "Reimposta criteri" : "Reset criteria",
                CloseButtonText = StartItalian ? "Mantieni criteri" : "Keep criteria",
                DefaultButton = ContentDialogButton.Close,
                XamlRoot = XamlRoot
            };
            if (await confirm.ShowAsync() != ContentDialogResult.Primary) return;

            InvalidatePendingRefresh();
            _candidateUtilityPolicyMutationInFlight = true;
            RenderCandidates();
            RenderCandidateUtilityPolicyStatus();
            try
            {
                CandidateUtilityPolicyStatus reset = await ModelDownloadClient.Current
                    .ResetCandidateUtilityPolicyAsync(CancellationToken.None);
                if (reset.Configured || reset.Readiness != "NotConfigured" || reset.Policy != null)
                    throw new InvalidDataException("Core did not confirm that the comparison policy was removed.");
                _candidateUtilityPolicy = reset;
                _candidateUtilityPolicyUnavailable = false;
                _candidateUtilityResultMessages.Clear();
                ClearMeasuredShortlistDisplays();
                _candidateUtilityPairTargets.Clear();
                _advancedPairPromotions.Clear();
                _candidateUtilityStateVersion++;
                _status.Text = StartItalian
                    ? "Criteri di confronto candidati reimpostati. Nessuna soglia ripristinata o dedotta; nessun modello o instradamento modificato."
                    : "Candidate comparison criteria reset. No thresholds were restored or inferred; no model or routing changed.";
            }
            catch (Exception ex)
            {
                _status.Text = (StartItalian ? "I criteri di confronto non sono stati reimpostati: " : "Comparison criteria were not reset: ") + LimitDisplay(ex.Message, 180)
                    + (StartItalian ? ". Lo stato visualizzato precedente è stato mantenuto." : ". The previous displayed state is retained.");
            }
            finally
            {
                _candidateUtilityPolicyMutationInFlight = false;
                RenderCandidates();
                RenderCandidateUtilityPolicyStatus();
            }
        }

        private static TextBox AddPolicyCriteriaField(Panel content, string label, string automationId,
            string? currentValue)
        {
            var field = new TextBox
            {
                Header = label,
                PlaceholderText = StartItalian ? "Obbligatorio" : "Required",
                Text = currentValue ?? string.Empty,
                Width = 360
            };
            AutomationProperties.SetAutomationId(field, automationId);
            content.Children.Add(field);
            return field;
        }

        private static string? FormatBasisPoints(int? basisPoints) => basisPoints is int value
            ? (value / 100m).ToString("0.##", CultureInfo.InvariantCulture) : null;

        private static bool TryParsePercentBasisPoints(string? text, int maximumBasisPoints, out int basisPoints)
        {
            basisPoints = 0;
            if (!decimal.TryParse(text, NumberStyles.AllowDecimalPoint, CultureInfo.CurrentCulture, out decimal percent)
                || percent < 0.01m || percent > maximumBasisPoints / 100m)
                return false;
            decimal scaled = percent * 100m;
            if (decimal.Truncate(scaled) != scaled) return false;
            basisPoints = decimal.ToInt32(scaled);
            return basisPoints is >= 1;
        }

        private static bool PolicyMatchesContext(CandidateUtilityPolicyDefinition policy,
            CandidateUtilityPolicyCalibrationContext context) =>
            policy.SchemaVersion == CandidateUtilityPolicyDefinition.CurrentSchemaVersion
            && policy.Capability == context.Capability
            && policy.QualitySuiteId == context.QualitySuiteId
            && policy.QualitySuiteVersion == context.QualitySuiteVersion
            && policy.QualityEvidenceProfileId == context.QualityProfileId
            && policy.QualityEvidenceProfileVersion == context.QualityProfileVersion
            && policy.QualityEvidenceProfileSha256 == context.QualityProfileSha256
            && policy.PerformanceWorkloadId == context.PerformanceWorkloadId
            && policy.PerformanceWorkloadVersion == context.PerformanceWorkloadVersion
            && policy.HardwareFingerprint == context.QualityEnvironment.HardwareFingerprint
            && policy.RuntimeFingerprint == context.QualityEnvironment.RuntimeFingerprint
            && policy.BinaryFingerprint == context.QualityEnvironment.BinaryFingerprint
            && policy.ConfigurationFingerprint == context.QualityEnvironment.ConfigurationFingerprint;

        private void InvalidateCandidateUtilityComparisons()
        {
            RetirePreparedEvidenceView();
            _candidateUtilityStateVersion++;
            _candidateUtilityResultMessages.Clear();
            ClearMeasuredShortlistDisplays();
            _candidateUtilityPairTargets.Clear();
            _advancedPairPromotions.Clear();
            _candidatePromotable.Clear();
        }

        private async Task CheckSpecificRepositoriesAsync()
        {
            if (!_explicitDiscoveryButton.IsEnabled || _explicitDiscoveryDialogOpen || !IsLoaded) return;
            var input = new TextBox
            {
                AcceptsReturn = true, TextWrapping = TextWrapping.Wrap,
                PlaceholderText = StartItalian ? "proprietario/repository (uno per riga, al massimo due)" : "owner/repository (one per line, at most two)",
                MaxLength = 400, MinWidth = 420, Height = 100
            };
            AutomationProperties.SetAutomationId(input, "ModelHub_CandidateExplicitRepos_TextBox");
            var error = new TextBlock { TextWrapping = TextWrapping.Wrap };
            AutomationProperties.SetAutomationId(error, "ModelHub_CandidateExplicitRefresh_Error_Text");
            var content = new StackPanel { Spacing = 10 };
            content.Children.Add(new TextBlock
            {
                Text = StartItalian
                    ? "Il controllo dei metadati del repository pubblico contatta Hugging Face. I dati dell'autore non sono verificati. "
                        + "Questa operazione non scarica un modello né avvia una valutazione."
                    : "Checking public repository metadata contacts Hugging Face. Publisher data is unverified. "
                        + "This does not download a model or start an evaluation.",
                TextWrapping = TextWrapping.Wrap
            });
            content.Children.Add(input);
            content.Children.Add(error);
            var dialog = new ContentDialog
            {
                Title = StartItalian ? "Controlla repository specifici" : "Check specific repositories",
                Content = content,
                PrimaryButtonText = StartItalian ? "Controlla metadati pubblici" : "Check public metadata",
                CloseButtonText = StartItalian ? "Annulla" : "Cancel",
                DefaultButton = ContentDialogButton.Close,
                XamlRoot = XamlRoot
            };
            AutomationProperties.SetAutomationId(dialog, "ModelHub_CandidateExplicitRefresh_Dialog");
            string[]? repositoryIds = null;
            dialog.PrimaryButtonClick += (_, args) =>
            {
                if (!TryParseExplicitRepositoryIds(input.Text, out string[] parsed))
                {
                    error.Text = StartItalian
                        ? "Inserisci uno o due ID proprietario/repository distinti, uno per riga. "
                            + "Non inserire un URL, una revisione, un file, una query o un token."
                        : "Enter one or two distinct owner/repository IDs, one per line. "
                            + "Do not enter a URL, revision, file, query, or token.";
                    args.Cancel = true;
                    return;
                }
                repositoryIds = parsed;
            };
            ContentDialogResult dialogResult;
            _explicitDiscoveryDialogOpen = true;
            try { dialogResult = await dialog.ShowAsync(); }
            catch (Exception)
            {
                // WinUI allows one open ContentDialog per XamlRoot; another dialog wins and no request is sent.
                _explicitDiscoveryStatus.Text = StartItalian
                    ? "Impossibile aprire il controllo del repository perché è attiva un'altra finestra di dialogo. "
                        + "Nessuna richiesta inviata."
                    : "The repository check could not open because another dialog is active. "
                        + "No request was sent.";
                return;
            }
            finally { _explicitDiscoveryDialogOpen = false; }
            if (dialogResult != ContentDialogResult.Primary || repositoryIds == null || !IsLoaded
                || !_explicitDiscoveryButton.IsEnabled)
                return;

            long operationId = ++_explicitDiscoveryOperationId;
            using var cts = new CancellationTokenSource();
            _explicitDiscoveryCts = cts;
            _explicitDiscoveryButton.IsEnabled = false;
            _explicitDiscoveryStatus.Text = (StartItalian ? "Controllo dei metadati pubblici per " : "Checking public metadata for ")
                + repositoryIds.Length
                + (StartItalian ? " ID repository…" : " repository ID(s)…");
            try
            {
                var request = new ModelDiscoveryExplicitRefreshRequest
                { RepositoryIds = repositoryIds.ToList() };
                ModelDiscoveryRefreshResult result = await ModelDownloadClient.Current
                    .RefreshExplicitDiscoveryAsync(request, cts.Token);
                // Automatic refreshes may run concurrently; only a user reload, unload or a newer
                // explicit check invalidates this operation.
                if (operationId != _explicitDiscoveryOperationId || cts.IsCancellationRequested) return;
                if (result.Outcome == "refreshed")
                {
                    ModelDiscoveryCatalog? priorCatalog = _discoveryCatalog;
                    int refreshGeneration = _refreshGeneration;
                    await RefreshAllAsync();
                    if (operationId != _explicitDiscoveryOperationId || cts.IsCancellationRequested) return;
                    if (_refreshGeneration == refreshGeneration)
                        // RefreshAllAsync defers while a Candidate ignore is pending; it reloads afterwards.
                        _explicitDiscoveryStatus.Text = StartItalian
                            ? "Metadati pubblici controllati. Il catalogo verrà ricaricato al termine della "
                                + "modifica del candidato in sospeso. Nessun download o valutazione avviati."
                            : "Public metadata checked. The catalog will reload after the "
                                + "pending Candidate change finishes. No download or evaluation started.";
                    else if (_refreshGeneration != refreshGeneration + 1)
                        _explicitDiscoveryStatus.Text = _catalogStale
                            ? (StartItalian
                                ? "Metadati pubblici controllati, ma un aggiornamento più recente non ha potuto ricaricare il catalogo. "
                                    + "Le schede precedenti rimangono. Nessun download o valutazione avviati."
                                : "Public metadata checked, but a newer refresh could not reload the catalog. "
                                    + "Earlier cards remain. No download or evaluation started.")
                            : (StartItalian
                                ? "Metadati pubblici controllati. Un aggiornamento più recente del Model Hub sta "
                                    + "mostrando il catalogo più aggiornato. Nessun download o valutazione avviati."
                                : "Public metadata checked. A newer Model Hub refresh is "
                                    + "showing the latest catalog. No download or evaluation started.");
                    else _explicitDiscoveryStatus.Text = _catalogStale || ReferenceEquals(priorCatalog, _discoveryCatalog)
                        ? (StartItalian
                            ? "I metadati pubblici sono stati controllati, ma non è stato possibile ricaricare il catalogo. Le schede precedenti rimangono."
                            : "Public metadata was checked, but the catalog could not be reloaded. Earlier cards remain.")
                        : (StartItalian
                            ? "Metadati pubblici controllati. Il catalogo mostra ora " + result.CandidateCount
                                + " record di candidati non verificati. Nessun download o valutazione avviati."
                            : "Public metadata checked. The catalog now shows " + result.CandidateCount
                                + " unverified Candidate record(s). No download or evaluation started.");
                }
                else if (result.Outcome is "offline" or "cancelled_internet_off")
                    _explicitDiscoveryStatus.Text = DiscoveryOfflineMessage;
                else if (result.Outcome == "refused" && result.ReasonCode == "gaming_active")
                    _explicitDiscoveryStatus.Text = StartItalian
                        ? "Controllo in pausa durante il gioco. Le schede esistenti rimangono."
                        : "Discovery paused during Gaming. Existing cards remain.";
                else if (result.Outcome == "cooldown")
                    _explicitDiscoveryStatus.Text = StartItalian
                        ? "I metadati dei candidati sono stati controllati di recente. "
                            + "Nessuna nuova richiesta effettuata; le schede esistenti rimangono."
                        : "Candidate metadata was checked recently. "
                            + "No new request was made; existing cards remain.";
                else if (result.ErrorCode == "observation_clock_unconfirmed")
                    _explicitDiscoveryStatus.Text = DiscoveryClockUnconfirmedMessage;
                else
                    _explicitDiscoveryStatus.Text = (StartItalian ? "Controllo metadati repository non riuscito (" : "Repository metadata check failed (")
                        + LimitDisplay(result.ErrorCode, 40) + (StartItalian ? "). Le schede esistenti rimangono." : "). Existing cards remain.");
            }
            catch (OperationCanceledException) { }
            catch (Exception)
            {
                if (operationId == _explicitDiscoveryOperationId)
                    _explicitDiscoveryStatus.Text = StartItalian
                        ? "Impossibile confermare il controllo dei metadati del repository. "
                            + "Le schede esistenti rimangono; nessuna azione è stata eseguita sui modelli."
                        : "Repository metadata check could not be confirmed. "
                            + "Existing cards remain; no model action was taken.";
            }
            finally
            {
                if (ReferenceEquals(_explicitDiscoveryCts, cts)) _explicitDiscoveryCts = null;
                if (operationId == _explicitDiscoveryOperationId) _explicitDiscoveryButton.IsEnabled = true;
            }
        }

        private static bool TryParseExplicitRepositoryIds(string text, out string[] ids)
        {
            ids = Array.Empty<string>();
            if (text.Length > 400) return false;
            string[] lines = text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(line => line.Trim()).ToArray();
            // Hugging Face repository IDs resolve case-insensitively, so case variants are duplicates.
            if (lines.Length is < 1 or > 2 || lines.Distinct(StringComparer.OrdinalIgnoreCase).Count() != lines.Length)
                return false;
            foreach (string line in lines)
            {
                if (line.Length > 193) return false;
                string[] parts = line.Split('/');
                if (parts.Length != 2 || parts.Any(part => part.Length is < 1 or > 96
                    || !char.IsAsciiLetterOrDigit(part[0]) || !char.IsAsciiLetterOrDigit(part[^1])
                    || part.Contains("..", StringComparison.Ordinal)
                    || part.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_' or '.'))))
                    return false;
            }
            ids = lines;
            return true;
        }

        private static string DiscoveryOfflineMessage => StartItalian
            ? "La ricerca non è stata aggiornata perché l'accesso a Internet era disattivato."
            : "Discovery was not refreshed because Internet access was disabled.";

        private static string StaleCatalogMessage => StartItalian
            ? "Impossibile aggiornare il catalogo dei candidati; visualizzazione dei dati precedenti."
            : "Candidate catalog could not be refreshed; showing earlier data.";

        private string DiscoveryClockUnconfirmedMessage => StartItalian
            ? "Impossibile confermare l'orario del controllo. Il catalogo precedente rimane disponibile; verifica l'orologio del PC e riprova."
            : "The check time could not be confirmed. The previous catalog is unchanged; check the PC clock and try again.";

        private string PartialDiscoveryRefreshMessage(ModelDiscoveryRefreshResult result)
        {
            var unavailable = result.UnavailableCohorts ?? [];
            var names = new List<string>(4);
            if (unavailable.Contains("popular", StringComparer.Ordinal)) names.Add(StartItalian ? "popolari" : "Popular");
            if (unavailable.Contains("new", StringComparer.Ordinal)) names.Add(StartItalian ? "nuovi" : "New");
            if (unavailable.Contains("recently_updated", StringComparer.Ordinal)) names.Add(StartItalian ? "aggiornati di recente" : "Recently updated");
            if (unavailable.Contains("trending", StringComparer.Ordinal)) names.Add(StartItalian ? "di tendenza" : "Trending");
            string missing = names.Count > 0 ? " (" + string.Join(", ", names) + ")" : "";
            bool missingFeeds = names.Count > 0 || result.ReasonCode is "catalogue_feeds_unavailable" or "catalogue_feeds_and_capacity_limited";
            string message = missingFeeds
                ? (StartItalian ? "Catalogo aggiornato in parte: alcune fonti non erano disponibili" : "Catalog partially refreshed: some feeds were unavailable")
                    + missing + "."
                : (StartItalian ? "Catalogo aggiornato in parte." : "Catalog partially refreshed.");
            if (DiscoveryRefreshStatusPresenter.DescribeIncompleteRepositoryChecks(result.IncompleteRepositoryCohorts, StartItalian) is { } incomplete)
                message += " " + incomplete;
            if (result.ReasonCode is "catalogue_feeds_and_capacity_limited" or "catalogue_capacity_limited")
                message += StartItalian ? " Alcuni repository sono esclusi anche per il limite del catalogo."
                    : " Some repositories also did not fit the catalog limit.";
            return message;
        }

        private async Task RefreshCandidateCatalogAsync()
        {
            InvalidateExplicitDiscovery();
            InvalidateCandidateUtilityComparisons();
            SetBusy(true, StartItalian ? "Aggiornamento dei metadati pubblici dei modelli…" : "Refreshing public model metadata…");
            RenderCandidates();
            string outcomeMessage;
            try
            {
                ModelDiscoveryRefreshResult result =
                    await ModelDownloadClient.Current.RefreshDiscoveryAsync(CancellationToken.None);
                if (string.Equals(result.Outcome, "gaming_active", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(result.ErrorCode, "gaming_active", StringComparison.OrdinalIgnoreCase)
                    || (result.Outcome == "skipped" && result.ReasonCode == "gaming_active"))
                {
                    _discoveryRefreshPausedReason = DiscoveryRefreshStatusPresenter.DefaultPausedReason;
                }
                else if (result.Outcome == "refreshed")
                {
                    _discoveryRefreshPausedReason = null;
                }
                outcomeMessage = result.Outcome switch
                {
                    "refreshed" when result.IncompleteRepositoryCohorts is { Count: > 0 }
                        || result.ReasonCode is "catalogue_feeds_unavailable" or "catalogue_feeds_and_capacity_limited" or "catalogue_repository_checks_incomplete"
                        => PartialDiscoveryRefreshMessage(result),
                    "refreshed" when result.ReasonCode == "catalogue_capacity_limited" => StartItalian
                        ? "Catalogo aggiornato in parte: il limite del catalogo esclude alcuni repository."
                        : "Catalog partially refreshed: some repositories did not fit the catalog limit.",
                    "refreshed" => StartItalian
                        ? "Catalogo dei candidati aggiornato · " + result.CandidateCount + " record di metadati."
                        : "Candidate catalog refreshed · " + result.CandidateCount + " metadata record(s).",
                    "cooldown" => StartItalian
                        ? "Il catalogo dei candidati è stato controllato di recente; nessuna nuova richiesta effettuata."
                        : "Candidate catalog was checked recently; no new request was made.",
                    "offline" or "cancelled_internet_off" => DiscoveryOfflineMessage,
                    "skipped" when result.ReasonCode == "gaming_active" => StartItalian
                        ? "Ricerca sospesa durante il Gaming; nessuna nuova richiesta."
                        : "Discovery paused during Gaming; no new request was made.",
                    "failed" when result.ErrorCode == "observation_clock_unconfirmed" => DiscoveryClockUnconfirmedMessage,
                    "failed" => (StartItalian ? "Aggiornamento dei metadati dei candidati non riuscito (" : "Candidate metadata refresh failed (")
                        + LimitDisplay(result.ErrorCode, 40)
                        + (StartItalian ? "). I dati del catalogo esistente rimangono disponibili; nessuna azione eseguita sui modelli." : "). Existing catalog data remains available; no model action was taken."),
                    _ => (StartItalian ? "L'aggiornamento dei candidati ha restituito un risultato non riconosciuto: " : "Candidate refresh returned an unrecognized outcome: ")
                        + LimitDisplay(result.Outcome, 40)
                };
            }
            catch (Exception)
            {
                outcomeMessage = StartItalian
                    ? "Impossibile confermare l'aggiornamento dei metadati dei candidati. I dati del catalogo esistente, se presenti, non sono stati sostituiti da questa visualizzazione."
                    : "Candidate metadata refresh could not be confirmed. Existing catalog data, if any, was not replaced by this view.";
            }
            finally { SetBusy(false, string.Empty); }

            await RefreshAllAsync();
            _status.Text = outcomeMessage + (_catalogStale ? " " + StaleCatalogMessage : string.Empty);
        }

        private void RenderDiscoveryRefreshStatus()
        {
            string? pausedReason = _discoveryRefreshPausedReason;
            if (string.IsNullOrWhiteSpace(pausedReason) && _hardware?.GamingActive == true)
            {
                pausedReason = DiscoveryRefreshStatusPresenter.DefaultPausedReason;
            }

            DateTime observedUtc = DateTime.UtcNow;
            DiscoveryRefreshStatusPresentation presentation = DiscoveryRefreshStatusPresenter.PresentWithOnlinePolicy(
                _discoveryCatalog,
                onlinePolicyAllowed: _discoveryOnlinePolicyAllowed,
                pausedReason: pausedReason,
                refreshUnconfirmed: _catalogStale,
                clock: () => observedUtc);

            string? trending = DiscoveryRefreshStatusPresenter.HistoricalTrendingLine(_discoveryCatalog,
                canRefresh: _discoveryOnlinePolicyAllowed == true && string.IsNullOrWhiteSpace(pausedReason),
                italian: StartItalian, nowUtc: observedUtc);
            _discoveryRefreshStatus.Text = trending is null ? presentation.StatusText : presentation.StatusText + "\n" + trending;
            if (!string.IsNullOrEmpty(presentation.TooltipText))
                ToolTipService.SetToolTip(_discoveryRefreshStatus, presentation.TooltipText);
            else
                ToolTipService.SetToolTip(_discoveryRefreshStatus, null);
        }

        private static async Task<SuggestionFeedStatusDto?> TryGetMaintenanceStatusAsync(CancellationToken ct)
        {
            try { return await SuggestionFeedClient.Current.GetStatusAsync(ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                Log.Write("Maintenance suggestions unavailable: " + ex.Message);
                return null;
            }
        }

        private void RenderSuggestions()
        {
            _suggestions.Children.Clear();
            string lane = ModelSuggestionLanePresenter.ResolveLane(SettingsStore.Current.Data.ModelHubSuggestionLane, null);
            ModelSuggestionLaneView section = ModelSuggestionLanePresenter.Present(
                _maintenanceUnavailable ? null : _maintenanceStatus ?? new SuggestionFeedStatusDto(),
                _suggestionDeferredKeys, _suggestionHiddenKeys, lane, _isAdvancedMode, DateTime.UtcNow, StartItalian);
            _suggestions.Children.Add(new TextBlock { Text = section.Disclaimer, TextWrapping = TextWrapping.Wrap, FontSize = 12, Opacity = 0.78 });
            var hardware = new TextBlock { Text = section.HardwareText, TextWrapping = TextWrapping.Wrap, FontSize = 12, Opacity = 0.72 };
            AutomationProperties.SetAutomationId(hardware, ModelSuggestionPresenter.HardwareAutomationId);
            _suggestions.Children.Add(hardware);
            _suggestions.Children.Add(new TextBlock { Text = section.FreshnessText, TextWrapping = TextWrapping.Wrap, FontSize = 12, Opacity = section.IsStale ? 1.0 : 0.72 });
            var laneTabs = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            foreach (string laneId in new[] { ModelSuggestionLanePresenter.Standard, ModelSuggestionLanePresenter.Uncensored })
            {
                int count = laneId == ModelSuggestionLanePresenter.Uncensored ? section.UncensoredCount : section.StandardCount;
                var tab = new ToggleButton
                {
                    Content = ModelSuggestionLanePresenter.LaneLabel(laneId, StartItalian) + " (" + count.ToString(CultureInfo.InvariantCulture) + ")",
                    IsChecked = laneId == section.SelectedLane
                };
                AutomationProperties.SetAutomationId(tab, ModelSuggestionLanePresenter.LaneAutomationId(laneId));
                string target = laneId;
                tab.Click += (_, _) =>
                {
                    SettingsStore.Current.Data.ModelHubSuggestionLane = target;
                    SettingsStore.Current.Save();
                    RenderSuggestions();
                };
                laneTabs.Children.Add(tab);
            }
            _suggestions.Children.Add(laneTabs);
            _suggestions.Children.Add(new TextBlock { Text = section.LaneNote, TextWrapping = TextWrapping.Wrap, FontSize = 12, Opacity = 0.85 });
            if (section.EmptyText != null)
            {
                var empty = new TextBlock { Text = section.EmptyText, TextWrapping = TextWrapping.Wrap };
                AutomationProperties.SetAutomationId(empty, ModelSuggestionPresenter.EmptyAutomationId);
                _suggestions.Children.Add(empty);
                return;
            }
            bool anyBusy = _suggestionBusyKeys.Count > 0;
            foreach (ModelSuggestionGroup group in section.Groups)
            {
                var groupTitle = new TextBlock { Text = group.Title + (group.HiddenCount > 0 ? T(" (top ", " (primi ") + group.Cards.Count.ToString(CultureInfo.InvariantCulture) + T("; more in Advanced)", "; altri in Avanzate)") : ""), FontWeight = Microsoft.UI.Text.FontWeights.SemiBold };
                AutomationProperties.SetAutomationId(groupTitle, ModelSuggestionLanePresenter.GroupAutomationId(section.SelectedLane, group.CapabilityGroup));
                _suggestions.Children.Add(groupTitle);
            foreach (ModelSuggestionCard cardModel in group.Cards)
            {
                var card = new StackPanel { Spacing = 5 };
                var title = new TextBlock { Text = cardModel.Title, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap };
                AutomationProperties.SetAutomationId(title, ModelSuggestionPresenter.CardAutomationId(cardModel.Key, "Title"));
                card.Children.Add(title);
                var chips = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
                chips.Children.Add(new TextBlock { Text = cardModel.FitText, FontSize = 12, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
                foreach (string chip in cardModel.CohortChips)
                    chips.Children.Add(new TextBlock { Text = "[" + chip + "]", FontSize = 12, Opacity = 0.85 });
                card.Children.Add(chips);
                card.Children.Add(new TextBlock
                {
                    Text = cardModel.CapabilityText + " · " + cardModel.SizeText + (StartItalian ? " · dati dell'autore non verificati" : " · publisher data unverified"),
                    TextWrapping = TextWrapping.Wrap, FontSize = 12, Opacity = 0.78
                });
                card.Children.Add(new TextBlock
                {
                    Text = ModelHubRowPresentation.CompactDescription(cardModel.ReasonText),
                    TextWrapping = TextWrapping.Wrap, MaxLines = 2, Opacity = 0.84
                });
                if (cardModel.RuntimeNoticeText != null)
                {
                    var notice = new TextBlock { Text = cardModel.RuntimeNoticeText, TextWrapping = TextWrapping.Wrap };
                    AutomationProperties.SetAutomationId(notice, ModelSuggestionPresenter.CardAutomationId(cardModel.Key, "RuntimeNotice"));
                    card.Children.Add(notice);
                }
                var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
                var details = new Button { Content = StartItalian ? "Dettagli" : "Details", IsEnabled = !anyBusy };
                AutomationProperties.SetAutomationId(details,
                    ModelSuggestionPresenter.CardAutomationId(cardModel.Key, "Details"));
                details.Click += async (_, _) => await ShowModelDetailsAsync(cardModel.Title,
                    new (string Label, string? Value)[]
                    {
                        (StartItalian ? "Stato" : "Status", StartItalian ? "Candidato non verificato; non è una raccomandazione valutata" : "Unverified Candidate; not an evaluated recommendation"),
                        (StartItalian ? "Motivo" : "Reason", cardModel.ReasonText),
                        (StartItalian ? "Stima hardware" : "Hardware estimate", cardModel.FitText),
                        (StartItalian ? "Funzionalità" : "Capability", cardModel.CapabilityText),
                        (StartItalian ? "Stima download" : "Download estimate", cardModel.SizeText),
                        (StartItalian ? "Licenza" : "Licence", cardModel.LicenceText),
                        (StartItalian ? "Coorte di scoperta" : "Discovery cohort", string.Join(", ", cardModel.CohortChips)),
                        (StartItalian ? "Evidenza" : "Evidence", cardModel.LaneEvidenceText),
                        (StartItalian ? "Provenienza" : "Provenance", cardModel.ProvenanceText),
                        (StartItalian ? "Requisito di runtime" : "Runtime requirement", cardModel.RuntimeNoticeText),
                        ("Repository", cardModel.Repo)
                    });
                actions.Children.Add(details);
                if (cardModel.CanReviewAndDownload)
                {
                    var review = new Button { Content = StartItalian ? "Esamina e scarica" : "Review & download", IsEnabled = !anyBusy };
                    AutomationProperties.SetAutomationId(review, ModelSuggestionPresenter.CardAutomationId(cardModel.Key, "Review"));
                    review.Click += async (_, _) => await ReviewSuggestionAsync(cardModel, review);
                    actions.Children.Add(review);
                }
                if (cardModel.CanDefer)
                {
                    var later = new Button { Content = StartItalian ? "Non ora" : "Not now", IsEnabled = !anyBusy };
                    AutomationProperties.SetAutomationId(later, ModelSuggestionPresenter.CardAutomationId(cardModel.Key, "NotNow"));
                    ToolTipService.SetToolTip(later, StartItalian ? "Nasconde questo suggerimento fino al riavvio di PaRuX. Nessuna modifica applicata." : "Hides this suggestion until PaRuX restarts. Nothing is changed.");
                    later.Click += (_, _) => { _suggestionDeferredKeys.Add(cardModel.Key); RenderSuggestions(); };
                    actions.Children.Add(later);
                }
                if (cardModel.CanIgnore)
                {
                    var ignore = new Button { Content = StartItalian ? "Ignora" : "Ignore", IsEnabled = !anyBusy };
                    AutomationProperties.SetAutomationId(ignore, ModelSuggestionPresenter.CardAutomationId(cardModel.Key, "Ignore"));
                    ToolTipService.SetToolTip(ignore, StartItalian ? "Nasconde definitivamente questa esatta revisione del candidato. I file esistenti non vengono eliminati." : "Permanently hides this exact Candidate revision. Existing files are not deleted.");
                    ignore.Click += async (_, _) => await IgnoreSuggestionAsync(cardModel.Key);
                    actions.Children.Add(ignore);
                }
                card.Children.Add(actions);
                _suggestions.Children.Add(new Border
                {
                    Padding = new Thickness(12), CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1), Child = card
                });
            }
            }
        }

        /// <summary>The fit estimate describes one exact file, not a new search for a variant.</summary>
        private async Task ReviewSuggestionAsync(ModelSuggestionCard card, Button source)
        {
            if (card.ExactFile is not { } exact || XamlRoot is not { } root
                || _maintenanceStatus is not { } report || _suggestionBusyKeys.Count != 0) return;
            if (TryGetShortlistInventoryPeer() is not { } peer)
            {
                _status.Text = T("Refresh Model Hub with the same local Core running before reviewing this suggestion.",
                    "Aggiorna il Centro modelli con lo stesso Core locale in esecuzione prima di verificare il suggerimento.");
                return;
            }
            int generation = _refreshGeneration;
            ModelDiscoveryCandidate? Bind() => exact.Bind(card, _discoveryCatalog, DateTime.UtcNow) is { } candidate
                && CandidateManagedFileName(candidate) is { } file && IsCandidatePinnedSourceValid(candidate, file)
                ? candidate : null;
            bool Owns() => IsLoaded && Visibility == Visibility.Visible && !CorporateMode.IsActive
                && _activeTab == ModelHubTab.Text && source.IsLoaded && ReferenceEquals(root, source.XamlRoot)
                && ReferenceEquals(root, XamlRoot) && generation == _refreshGeneration
                && ReferenceEquals(report, _maintenanceStatus);
            bool Current() => Owns() && !_catalogStale && !_maintenanceUnavailable && !_refreshBusy && !GamingManager.Current.IsActive
                && TryGetShortlistInventoryPeer() == peer && PaRuXServerController.TryReadReviewedCoreIdentity() == peer;
            void Refuse() => _status.Text = T("The exact suggested file is no longer available for review. Refresh Model Hub; no download was started.",
                "Il file esatto suggerito non è più disponibile per la verifica. Aggiorna il Centro modelli; nessun download avviato.");

            if (!Current() || Bind() is not { } selected || _candidateDownloadUnknown.Contains(card.Key))
            {
                if (Owns()) Refuse();
                return;
            }
            if (!_suggestionBusyKeys.Add(card.Key)) return;
            try
            {
                var dialog = new ContentDialog
                {
                    XamlRoot = root,
                    Title = T("Review exact suggested file", "Verifica il file esatto suggerito"),
                    Content = new TextBlock
                    {
                        Text = card.Repo + "\n" + exact.RepoFilePath + "\n"
                            + T("Publisher revision: ", "Revisione del publisher: ") + exact.Revision + "\n"
                            + T("Expected bytes: ", "Byte attesi: ") + exact.Pin.SizeBytes.ToString(CultureInfo.InvariantCulture)
                            + "\nSHA-256: " + exact.Pin.Sha256 + "\n" + card.LicenceText + "\n"
                            + T("This is an estimate, not a measured result. Only this file will be requested.",
                                "È una stima, non una misurazione. Verrà richiesto solo questo file."),
                        TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true
                    },
                    PrimaryButtonText = T("Download this file", "Scarica questo file"),
                    CloseButtonText = T("Cancel", "Annulla"), DefaultButton = ContentDialogButton.Close
                };
                if (await dialog.ShowAsync() != ContentDialogResult.Primary || !Owns()) return;
                bool ExactSelectionCurrent() => Current() && ReferenceEquals(selected, Bind())
                    && !_candidateDownloadUnknown.Contains(card.Key);
                if (!ExactSelectionCurrent()) { Refuse(); return; }
                await DownloadCandidateAsync(selected, (exact, peer, ExactSelectionCurrent));
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException)
            {
                if (Owns()) Refuse();
            }
            finally
            {
                _suggestionBusyKeys.Remove(card.Key);
                if (Owns()) RenderSuggestions();
            }
        }

        private async Task IgnoreSuggestionAsync(string key)
        {
            if (!_suggestionBusyKeys.Add(key)) return;
            try
            {
                await IgnoreCandidateAsync(key);
                bool stillActive = _discoveryCatalog?.Candidates.Any(candidate =>
                    candidate.Key == key && candidate.Lifecycle == "Candidate" && candidate.Disposition == "active") != false;
                if (!stillActive) _suggestionHiddenKeys.Add(key);
                else _status.Text = StartItalian
                    ? "La decisione di ignorare non è stata confermata; il suggerimento rimane visibile. Aggiorna i candidati e riprova."
                    : "The ignore decision was not confirmed; the suggestion stays visible. Refresh candidates and retry.";
            }
            finally
            {
                _suggestionBusyKeys.Remove(key);
                RenderSuggestions();
            }
        }

        private StackPanel CreateCandidatePager(string placement)
        {
            var row = new StackPanel { Spacing = 4, Visibility = Visibility.Collapsed };
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            var previous = new Button { Content = StartItalian ? "Pagina precedente" : "Previous page" };
            var next = new Button { Content = StartItalian ? "Pagina successiva" : "Next page" };
            var range = new TextBlock { TextWrapping = TextWrapping.Wrap, Opacity = 0.75 };
            AutomationProperties.SetAutomationId(previous, "ModelHub_CandidatePage_" + placement + "_Previous");
            AutomationProperties.SetAutomationId(next, "ModelHub_CandidatePage_" + placement + "_Next");
            AutomationProperties.SetAutomationId(range, "ModelHub_CandidatePage_" + placement + "_Range");
            if (placement == "Top") AutomationProperties.SetLiveSetting(range, AutomationLiveSetting.Polite);
            previous.Click += (_, _) => MoveCandidatePage(-1);
            next.Click += (_, _) => MoveCandidatePage(1);
            buttons.Children.Add(previous);
            buttons.Children.Add(next);
            row.Children.Add(range);
            row.Children.Add(buttons);
            _candidatePagers.Add((row, previous, next, range));
            return row;
        }

        private void MoveCandidatePage(int direction)
        {
            _candidatePaging.Move(direction);
            InvalidateCandidateUtilityComparisons();
            RenderCandidates();
            var pager = _candidatePagers[0];
            pager.Row.StartBringIntoView();
            Button forward = direction > 0 ? pager.Next : pager.Previous;
            Button other = direction > 0 ? pager.Previous : pager.Next;
            (forward.IsEnabled ? forward : other).Focus(FocusState.Programmatic);
        }

        private void TrackCandidatePageScope(string[] visibleKeys, string[] matchingKeys)
        {
            // A refresh can also replace or clamp the visible page without a button click.
            if (!_candidatePageKeys.SequenceEqual(visibleKeys, StringComparer.Ordinal)
                || !_candidateMatchingKeys.SequenceEqual(matchingKeys, StringComparer.Ordinal))
                InvalidateCandidateUtilityComparisons();
            _candidatePageKeys = visibleKeys;
            _candidateMatchingKeys = matchingKeys;
        }

        private void RenderCandidatePagers(ModelCandidatePaging.Page? page)
        {
            foreach (var (row, previous, next, range) in _candidatePagers)
            {
                bool pageable = page is { MatchingCount: > ModelCandidatePaging.PageSize };
                row.Visibility = pageable ? Visibility.Visible : Visibility.Collapsed;
                previous.IsEnabled = page?.CanGoBack == true;
                next.IsEnabled = page?.CanGoNext == true;
                range.Text = page == null ? string.Empty : StartItalian
                    ? $"Candidati {page.First}–{page.Last} di {page.MatchingCount}"
                    : $"Candidates {page.First}–{page.Last} of {page.MatchingCount}";
            }
        }

        private void RenderCandidates()
        {
            RetireColdDiagnosticView();
            _preparedEvidenceCardsEpoch++;
            RetirePreparedEvidenceView();
            RenderDiscoveryRefreshStatus();
            _candidates.Children.Clear();
            // The recommendation is independent of whether the current candidate is in the
            // discovery feed, the selected filter, or the visible results page.
            if (RecommendationWithdrawalReview.Capture(_recommendationStatus) is { } withdrawalReview)
            {
                var withdraw = new Button
                {
                    Content = StartItalian ? "Smetti di usare la raccomandazione…" : "Stop using the recommendation…",
                    IsEnabled = !_recommendationTransitionInFlight
                };
                AutomationProperties.SetAutomationId(withdraw, "ModelHub_CandidateRecommendationWithdraw_Button");
                withdraw.Click += async (_, _) => await WithdrawRecommendationAsync(withdrawalReview);
                _candidates.Children.Add(withdraw);
            }
            else if (_recommendationStatus?.WithdrawBlockCode is { } block)
                _candidates.Children.Add(new TextBlock { Text = DescribeWithdrawalBlock(block), TextWrapping = TextWrapping.Wrap });

            if (_recommendationWithdrawalMessage is { } withdrawalMessage)
            {
                var notice = new TextBlock { Text = withdrawalMessage, TextWrapping = TextWrapping.Wrap };
                AutomationProperties.SetLiveSetting(notice, AutomationLiveSetting.Polite);
                _candidates.Children.Add(notice);
            }

            if (RecommendationRollbackReview.Capture(_recommendationStatus) is { } rollbackReview)
            {
                var rollback = new Button
                {
                    Content = StartItalian ? "Torna alla raccomandazione precedente…" : "Go back to the previous recommendation…",
                    IsEnabled = !_recommendationTransitionInFlight && _candidateUtilityCompareInFlight.Count == 0
                };
                AutomationProperties.SetAutomationId(rollback, "ModelHub_CandidateRollback_" + rollbackReview.ActiveCandidateKey);
                rollback.Click += async (_, _) => await RollbackRecommendationAsync(rollbackReview);
                _candidates.Children.Add(rollback);
            }

            if (_recommendationRollbackMessage is { } rollbackMessage)
            {
                var notice = new TextBlock { Text = rollbackMessage, TextWrapping = TextWrapping.Wrap };
                AutomationProperties.SetLiveSetting(notice, AutomationLiveSetting.Polite);
                _candidates.Children.Add(notice);
            }

            if (_discoveryCatalog == null)
            {
                RenderCandidatePagers(null);
                TrackCandidatePageScope(Array.Empty<string>(), Array.Empty<string>());
                _candidateFilterCount.Text = StartItalian ? "Catalogo non disponibile" : "Catalog unavailable";
                _candidates.Children.Add(new TextBlock
                {
                    Text = StartItalian
                        ? "Il catalogo dei candidati non è disponibile. Usa Aggiorna candidati per riprovare; nessuna azione eseguita sui modelli."
                        : "Candidate catalog is unavailable. Use Refresh candidates to retry; no model action was taken.",
                    TextWrapping = TextWrapping.Wrap
                });
                return;
            }

            AddPreparedEvidencePairReview();
            string filter = _candidateFilter.Text.Trim();
            ModelCandidatePaging.Page page = _candidatePaging.Build(_discoveryCatalog.Candidates, filter, _cohortFilter,
                _catalogStale ? null : _discoveryCatalog, DateTime.UtcNow);
            ModelDiscoveryCandidate[] allActiveCandidates = page.AllActive;
            ModelDiscoveryCandidate[] activeCandidates = page.Items;
            string[] visibleCandidateKeys = activeCandidates.Select(item => item.Key).ToArray();
            string[] matchingCandidateKeys = page.Matching.Select(item => item.Key).ToArray();
            TrackCandidatePageScope(visibleCandidateKeys, matchingCandidateKeys);
            RenderCandidatePagers(page);
            RenderPendingCandidateNotices(allActiveCandidates);
            _candidateFilterCount.Text = (_catalogStale ? StaleCatalogMessage + " " : string.Empty)
                + (StartItalian
                    ? "Visualizzazione di " + activeCandidates.Length + " su " + page.MatchingCount + " candidati corrispondenti (" + allActiveCandidates.Length + " attivi in totale)."
                    : "Showing " + activeCandidates.Length + " of " + page.MatchingCount + " matching Candidates (" + allActiveCandidates.Length + " active total).");
            IReadOnlyList<ModelCandidatePaging.HistoricalObservation> history = !_catalogStale && !CorporateMode.IsActive
                ? ModelCandidatePaging.ReadHistorical(_discoveryCatalog, filter, _cohortFilter, DateTime.UtcNow)
                : Array.Empty<ModelCandidatePaging.HistoricalObservation>();
            if (history.Count > 0)
            {
                var savedHistory = new StackPanel { Spacing = 4 };
                savedHistory.Children.Add(new TextBlock
                {
                    Text = T("Earlier observations from unavailable feeds (read-only, up to 12)",
                        "Osservazioni precedenti da feed non disponibili (sola lettura, fino a 12)"),
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap
                });
                foreach (ModelCandidatePaging.HistoricalObservation observation in history)
                    savedHistory.Children.Add(new TextBlock
                    {
                        Text = LimitDisplay(observation.Repository, 180) + " · " + LimitDisplay(observation.FilePath, 220)
                            + " · " + T("Revision ", "Revisione ") + LimitDisplay(observation.Revision, 64)
                            + " · " + T("Previously observed ", "Osservato in precedenza il ")
                            + observation.ObservedUtc.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) + " UTC"
                            + " · " + ModelCohortFilterPresenter.CohortLine(observation.Cohorts, StartItalian),
                        TextWrapping = TextWrapping.Wrap
                    });
                AutomationProperties.SetAutomationId(savedHistory, "ModelHub_UnavailableCohortHistory_ReadOnly");
                _candidates.Children.Add(savedHistory);
            }
            if (activeCandidates.Length == 0)
            {
                _candidates.Children.Add(new TextBlock
                {
                    Text = history.Count > 0
                        ? T("No current Candidates match this filter.", "Nessun candidato attuale corrisponde a questo filtro.")
                        : filter.Length == 0 && _cohortFilter != ModelCohortFilter.All && allActiveCandidates.Length > 0
                        ? (StartItalian
                            ? "Nessun candidato locale è stato elencato dal feed di scoperta " + ModelCohortFilterPresenter.Label(_cohortFilter, true) + ". Scegli Tutti per vedere il catalogo."
                            : "No local Candidates were listed by the " + ModelCohortFilterPresenter.Label(_cohortFilter) + " discovery feed. Choose All to see the catalog.")
                        : filter.Length == 0
                        ? (StartItalian
                            ? "Nessun candidato attivo nel catalogo locale. Aggiorna candidati invia una richiesta esplicita di metadati pubblici."
                            : "No active Candidates in the local catalog. Refresh candidates makes an explicit public metadata request.")
                        : (StartItalian
                            ? "Nessun candidato locale corrisponde a questo filtro. Cancella il filtro per vedere il catalogo."
                            : "No local Candidates match this filter. Clear the filter to see the catalog."),
                    TextWrapping = TextWrapping.Wrap
                });
                return;
            }

            bool anotherJobActive = _candidateJobStatuses.Any(pair =>
                IsCandidateJobActive(pair.Value) && !IsCandidateEvaluationFixtureKey(pair.Key));
            bool anyCandidateIgnoreInFlight = _candidateIgnoreInFlight.Count > 0;
            foreach (ModelDiscoveryCandidate candidate in activeCandidates)
            {
                string? managedFileName = CandidateManagedFileName(candidate);
                bool safeKey = IsSafeCandidateKey(candidate.Key);
                bool textGguf = managedFileName?.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase) == true;
                ManagedModelInfo? managedMatch = textGguf
                    ? FindMatchingManagedCandidate(candidate, managedFileName!)
                    : null;
                bool pinnedSourceValid = textGguf && IsCandidatePinnedSourceValid(candidate, managedFileName!);
                bool hasTransferPin = candidate.DeclaredSha256 is { } observedSha && candidate.DeclaredSizeBytes is long observedSize
                    && CandidateUtilityReviewedPublisherPin.IsCanonical(observedSha, observedSize);
                DateTime? publisherObservedUtc =
                    ModelDiscoveryObservation.CandidateMetadataUtc(_discoveryCatalog, candidate, DateTime.UtcNow);
                bool metadataTimeValid = publisherObservedUtc.HasValue;
                bool candidateDownloadActive = textGguf && _downloadJobs.Any(job => IsActive(job)
                    && string.Equals(job.FileName, managedFileName, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(job.Revision, candidate.Revision, StringComparison.OrdinalIgnoreCase));
                bool candidateDownloadCompleted = textGguf && _downloadJobs.Any(job => job.Status == "completed"
                    && string.Equals(job.FileName, managedFileName, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(job.Revision, candidate.Revision, StringComparison.OrdinalIgnoreCase));
                bool candidateDownloadStarting = _candidateDownloadInFlight.Contains(candidate.Key);
                bool candidateIgnoreInFlight = _candidateIgnoreInFlight.Contains(candidate.Key);
                bool candidateUtilityComparisonInFlight = _candidateUtilityCompareInFlight.ContainsKey(candidate.Key);
                bool anyCandidateUtilityComparisonInFlight = _candidateUtilityCompareInFlight.Count > 0;
                _candidateJobStatuses.TryGetValue(candidate.Key, out CandidateEvaluationJobStatus? jobStatus);
                bool candidateEvaluationActive = jobStatus != null && IsCandidateJobActive(jobStatus);
                bool candidateEvaluationUncertain = jobStatus != null
                    && !_candidateJobIds.ContainsKey(candidate.Key)
                    && jobStatus.ErrorCode is "start_unconfirmed" or "invalid_job_identity";

                var card = new StackPanel { Spacing = 6 };
                card.Children.Add(new TextBlock
                {
                    Text = LimitDisplay(candidate.RepoId, 180) + " · " + LimitDisplay(candidate.RepoFilePath, 220),
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                    TextWrapping = TextWrapping.Wrap
                });
                var declaredMetadata = new List<string>
                {
                    StartItalian ? "Metadati dell'autore non verificati" : "Unverified publisher metadata",
                    (StartItalian ? "revisione " : "revision ") + LimitDisplay(candidate.Revision, 64)
                };
                if (publisherObservedUtc is DateTime observedAt)
                    declaredMetadata.Add((StartItalian ? "osservato il " : "observed ") + observedAt.ToLocalTime().ToString("g"));
                if (!string.IsNullOrWhiteSpace(candidate.DeclaredPipelineTag))
                    declaredMetadata.Add("pipeline " + LimitDisplay(candidate.DeclaredPipelineTag, 60));
                if (candidate.DeclaredSizeBytes is > 0)
                    declaredMetadata.Add((StartItalian ? "dimensione dichiarata " : "declared size ") + candidate.DeclaredSizeBytes.Value.ToString("N0", System.Globalization.CultureInfo.InvariantCulture) + (StartItalian ? " byte" : " bytes"));
                if (!string.IsNullOrWhiteSpace(candidate.DeclaredSha256))
                {
                    string declaredHash = LimitDisplay(candidate.DeclaredSha256, 12);
                    declaredMetadata.Add((StartItalian ? "SHA-256 dichiarato dall'autore " : "publisher SHA-256 claim ") + declaredHash + (StartItalian ? "… (non verificato)" : "… (not verified)"));
                }
                string[] declaredTags = (candidate.DeclaredTags ?? new List<string>())
                    .Where(tag => !string.IsNullOrWhiteSpace(tag))
                    .Take(4)
                    .Select(tag => LimitDisplay(tag, 40))
                    .ToArray();
                if (declaredTags.Length > 0) declaredMetadata.Add("tags " + string.Join(", ", declaredTags));
                card.Children.Add(new TextBlock
                {
                    Text = string.Join(" · ", declaredMetadata),
                    TextWrapping = TextWrapping.Wrap,
                    FontSize = 12,
                    Opacity = 0.72
                });
                var cohortText = new TextBlock
                {
                    Text = ModelCohortFilterPresenter.CohortLine(candidate.DiscoveryCohorts, StartItalian)
                        + (StartItalian ? " (solo provenienza di scoperta, non un segnale di qualità)." : " (discovery provenance only, not a quality signal)."),
                    TextWrapping = TextWrapping.Wrap,
                    FontSize = 12,
                    Opacity = 0.72
                };
                if (safeKey)
                    AutomationProperties.SetAutomationId(cohortText, "ModelHub_CandidateCohorts_" + candidate.Key);
                card.Children.Add(cohortText);
                card.Children.Add(new TextBlock
                {
                    Text = (StartItalian ? "Candidato · i metadati dell'autore non sono verificati; questo non è un modello convalidato o una raccomandazione." : "Candidate · publisher metadata is unverified; this is not a validated model or recommendation.")
                        + (string.IsNullOrWhiteSpace(candidate.DeclaredLicense)
                            ? (StartItalian ? " Licenza non dichiarata." : " Licence not declared.")
                            : (StartItalian ? " Licenza dichiarata dall'autore: " : " Publisher-declared licence: ") + LimitDisplay(candidate.DeclaredLicense, 80) + "."),
                    TextWrapping = TextWrapping.Wrap,
                    Opacity = 0.78
                });

                var provisionalFit = new TextBlock
                {
                    Text = FormatCandidateProvisionalFit(candidate, jobStatus),
                    TextWrapping = TextWrapping.Wrap
                };
                if (safeKey)
                    AutomationProperties.SetAutomationId(provisionalFit, "ModelHub_CandidateProvisionalFit_" + candidate.Key);
                card.Children.Add(provisionalFit);

                string readiness = managedMatch != null
                    ? candidateDownloadActive || candidateDownloadStarting
                        ? (StartItalian ? "Trasferimento o verifica byte del candidato bloccato in corso. La valutazione è in pausa fino al termine." : "A pinned Candidate transfer or byte verification is in progress. Evaluation is paused until it finishes.")
                        : candidateEvaluationUncertain
                            ? (StartItalian ? "Core non ha confermato l'avvio della valutazione del candidato; un processo potrebbe essere ancora attivo. Il ripristino del file è bloccato fino alla conferma di una successiva richiesta di valutazione." : "Core did not confirm whether Candidate evaluation started; a job may still be active. File repair is blocked until a later evaluation request is confirmed.")
                        : (StartItalian ? "Un file gestito da PaRuX ha repository, revisione e provenienza del file corrispondenti. Core ricontrolla i byte correnti prima della valutazione; usa Verifica / ripara file bloccato se il controllo non riesce." : "A PaRuX-managed file has matching repository, revision and file provenance. Core rechecks current bytes before evaluation; use Verify / repair pinned file if that check fails.")
                    : textGguf
                        ? !pinnedSourceValid
                            ? (StartItalian ? "Impossibile confermare l'identità dell'origine bloccata del candidato. Aggiorna i metadati; nessun download o valutazione disponibile." : "The Candidate's pinned source identity could not be confirmed. Refresh metadata; no download or evaluation is available.")
                            : !metadataTimeValid
                                ? (StartItalian ? "Aggiorna i metadati del candidato prima del download in modo da poter registrare l'esatta osservazione della licenza." : "Refresh Candidate metadata before downloading so the exact licence observation can be recorded.")
                                : candidateDownloadActive
                                    ? (StartItalian ? "Un download PaRuX per questo file e revisione è già attivo. La valutazione diventa disponibile dopo la verifica dell'esatta provenienza." : "A PaRuX download for this file and revision is already active. Evaluation becomes available after exact provenance is verified.")
                                    : candidateDownloadCompleted
                                        ? (StartItalian ? "Un trasferimento precedente segnala il completamento, ma la provenienza di questo candidato non è attualmente verificata. Il download bloccato può essere ritentato; Core lo riutilizzerà solo se i byte esatti corrispondono ancora." : "A prior transfer reports completion, but this file's Candidate provenance is not currently verified. The pinned download can be retried; Core will reuse it only if its exact bytes still match.")
                                    : (StartItalian ? "Nessun file gestito corrisponde ancora a questa esatta revisione. Il download è un'azione separata ed esplicita e utilizzerà il file bloccato più l'attuale decisione di licenza. La valutazione rimane disabilitata fino a quando la provenienza e i byte non corrispondono." : "No managed file matches this exact revision yet. Downloading is a separate, explicit action and will use the pinned file plus the current licence decision. Evaluation stays disabled until provenance and bytes match.")
                        : (StartItalian ? "Questo flusso di lavoro di valutazione supporta attualmente solo file GGUF di testo." : "This evaluation workflow currently supports text GGUF files only.");
                card.Children.Add(new TextBlock { Text = readiness, TextWrapping = TextWrapping.Wrap, FontSize = 12 });

                var jobText = new TextBlock
                {
                    Text = FormatCandidateJobStatus(jobStatus),
                    TextWrapping = TextWrapping.Wrap
                };
                if (safeKey)
                    AutomationProperties.SetAutomationId(jobText, "ModelHub_CandidateStatus_" + candidate.Key);
                card.Children.Add(jobText);

                if (managedMatch != null && safeKey)
                {
                    var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
                    if (candidateDownloadActive || candidateDownloadStarting
                        || _candidateDownloadUnknown.Contains(candidate.Key))
                    {
                        var verifying = new Button
                        {
                            Content = _candidateDownloadUnknown.Contains(candidate.Key) ? (StartItalian ? "Stato download non disponibile" : "Download status unavailable")
                                : candidateDownloadStarting ? (StartItalian ? "Avvio verifica file bloccato…" : "Starting pinned verification…") : (StartItalian ? "Trasferimento file bloccato in corso…" : "Pinned transfer in progress…"),
                            IsEnabled = false
                        };
                        actions.Children.Add(verifying);
                    }
                    else if (candidateEvaluationActive && _candidateJobIds.ContainsKey(candidate.Key))
                    {
                        bool cancelling = _candidateCancelInFlight.Contains(candidate.Key)
                            || NormalizeCandidateJobValue(jobStatus!.Status) == "cancelling";
                        var cancel = new Button
                        {
                            Content = cancelling ? (StartItalian ? "Annullamento in corso…" : "Cancelling…") : (StartItalian ? "Annulla valutazione" : "Cancel evaluation"),
                            IsEnabled = !cancelling
                        };
                        AutomationProperties.SetAutomationId(cancel, "ModelHub_CandidateCancel_" + candidate.Key);
                        cancel.Click += async (_, _) => await CancelCandidateEvaluationAsync(candidate.Key);
                        actions.Children.Add(cancel);
                    }
                    else if (candidateEvaluationActive)
                    {
                        actions.Children.Add(new Button
                        {
                            Content = StartItalian ? "Stato valutazione non disponibile" : "Evaluation status unavailable",
                            IsEnabled = false
                        });
                    }
                    else
                    {
                        bool startUnconfirmed = string.Equals(
                            jobStatus?.ErrorCode, "invalid_job_identity", StringComparison.Ordinal);
                        bool requestUnconfirmed = string.Equals(
                            jobStatus?.ErrorCode, "start_unconfirmed", StringComparison.Ordinal);
                        var start = new Button
                        {
                            Content = startUnconfirmed ? (StartItalian ? "Stato avvio non disponibile" : "Start status unavailable")
                                : requestUnconfirmed ? (StartItalian ? "Riprova richiesta di valutazione" : "Retry evaluation request")
                                : jobStatus == null ? (StartItalian ? "Valuta localmente" : "Evaluate locally") : (StartItalian ? "Valuta di nuovo" : "Evaluate again"),
                            IsEnabled = !startUnconfirmed && !anotherJobActive && !_candidateEvaluationStartInFlight
                                && !anyCandidateUtilityComparisonInFlight && !anyCandidateIgnoreInFlight
                        };
                        AutomationProperties.SetAutomationId(start, "ModelHub_CandidateEvaluate_" + candidate.Key);
                        start.Click += async (_, _) => await StartCandidateEvaluationAsync(candidate, managedMatch.FileName);
                        actions.Children.Add(start);
                    }
                    if (hasTransferPin && !candidateDownloadActive && !candidateDownloadStarting
                        && !_candidateDownloadUnknown.Contains(candidate.Key) && !candidateEvaluationActive
                        && !candidateEvaluationUncertain && !anotherJobActive
                        && !ColdDiagnosticBlocksFileMutation(candidate.Key)
                        && !_candidateEvaluationStartInFlight && !anyCandidateUtilityComparisonInFlight
                        && !anyCandidateIgnoreInFlight)
                    {
                        var verify = new Button { Content = StartItalian ? "Verifica / ripara file bloccato" : "Verify / repair pinned file" };
                        AutomationProperties.SetAutomationId(verify, "ModelHub_CandidateDownload_" + candidate.Key);
                        verify.Click += async (_, _) => await DownloadCandidateAsync(candidate, cardSource: verify);
                        actions.Children.Add(verify);
                    }

                    bool completedEligibleEvaluation = jobStatus != null
                        && NormalizeCandidateJobValue(jobStatus.Status) == "completed"
                        && jobStatus.Eligibility == "EligibleForFurtherReview"
                        && string.Equals(jobStatus.CandidateKey, candidate.Key, StringComparison.Ordinal);
                    bool utilityPolicyReady = _candidateUtilityPolicy is
                        { Configured: true, Readiness: "WellFormed", Policy: not null };
                    CandidateUtilityPairReview? displayedPairReview = CaptureUtilityPairReview(candidate.Key);
                    DiscoverSpeedTarget? reviewedPairTarget = displayedPairReview?.Target;
                    var compare = new Button
                    {
                        Content = candidateUtilityComparisonInFlight
                            ? (StartItalian ? "Confronto evidenza salvata in corso…" : "Comparing stored evidence…")
                            : (StartItalian ? "Confronta con modello attivo" : "Compare with active model"),
                        IsEnabled = utilityPolicyReady && completedEligibleEvaluation
                            && !candidateEvaluationActive && !candidateEvaluationUncertain
                            && !candidateDownloadActive && !candidateDownloadStarting
                            && !_candidateDownloadUnknown.Contains(candidate.Key)
                            && !_candidateDownloadInFlight.Contains(candidate.Key)
                            && !_candidateEvaluationStartInFlight && !anyCandidateUtilityComparisonInFlight
                            && !_candidateUtilityPolicyUnavailable && !_candidateUtilityPolicyMutationInFlight
                            && !anyCandidateIgnoreInFlight
                    };
                    if (displayedPairReview is null)
                    {
                        compare.IsEnabled = false;
                        ToolTipService.SetToolTip(compare, StartItalian
                            ? "Il confronto richiede un file verificato, l’inventario di Core e una valutazione completata identificabile. Aggiorna il Centro modelli."
                            : "Comparison requires a verified file, the Core inventory, and an identifiable completed evaluation. Refresh Model Hub.");
                    }
                    AutomationProperties.SetAutomationId(compare, "ModelHub_CandidateCompare_" + candidate.Key);
                    long comparisonScope = _candidateUtilityStateVersion;
                    compare.Click += async (_, _) =>
                    {
                        if (comparisonScope == _candidateUtilityStateVersion && displayedPairReview is not null)
                            await CompareCandidateUtilityAsync(candidate.Key, pairReview: displayedPairReview);
                    };
                    actions.Children.Add(compare);
                    var shortlist = new Button
                    {
                        Content = StartItalian ? "Esamina velocità misurate…" : "Review measured speeds…",
                        IsEnabled = TryGetShortlistInventoryPeer() is not null
                            && GetPinnedShortlistChallenger(candidate.Key) is not null
                            && !candidateEvaluationActive && !candidateEvaluationUncertain && !anotherJobActive
                            && !anyCandidateUtilityComparisonInFlight
                    };
                    AutomationProperties.SetAutomationId(shortlist, "ModelHub_CandidateMeasuredShortlist_" + candidate.Key);
                    AutomationProperties.SetHelpText(shortlist, TryGetShortlistInventoryPeer() is null
                        ? (StartItalian ? "Aggiorna il Centro modelli per verificare l’inventario dal Core in esecuzione."
                            : "Refresh Model Hub to verify inventory from the running Core.")
                        : (StartItalian ? "Cerca anche nelle altre pagine del filtro e della coorte correnti."
                            : "Also looks across other pages of the current filter and cohort."));
                    bool trendingShortlist = _cohortFilter == ModelCohortFilter.Trending;
                    shortlist.Click += async (_, _) =>
                    {
                        if (comparisonScope == _candidateUtilityStateVersion)
                            await CompareCandidateUtilityAsync(candidate.Key, matchingCandidateKeys, trendingShortlist);
                    };
                    actions.Children.Add(shortlist);
                    bool fixturePromotion = false;
#if DEBUG
                    fixturePromotion = _debugPromotionStatus is not null && ReferenceEquals(_recommendationStatus, _debugPromotionStatus)
                        && candidate.Key == new string('a', 64);
#endif
                    if ((fixturePromotion || (CanReviewAdvancedPromotion(candidate.Key)
                        && _candidatePromotable.Contains(candidate.Key) && reviewedPairTarget is not null
                        && _candidateUtilityPairTargets.TryGetValue(candidate.Key, out var comparedTarget)
                        && CaptureUtilityPairReview(candidate.Key, requireNewReviewAdmission: false) == comparedTarget
                        && comparedTarget.Target == reviewedPairTarget && TryGetShortlistInventoryPeer() == comparedTarget.Peer
                        && _advancedPairPromotions.TryGetValue(candidate.Key, out var proofReview)
                        && proofReview.CreateRequest(comparedTarget, _recommendationStatus, DateTimeOffset.UtcNow) is not null))
                        && CandidateManagedFileName(candidate) is { } promoteFile)
                    {
                        var promote = new Button
                        {
                            Content = StartItalian ? "Rendi consigliato per la Chat…" : "Make recommended for Chat…",
                            IsEnabled = !_recommendationTransitionInFlight && !anyCandidateUtilityComparisonInFlight
                        };
                        AutomationProperties.SetAutomationId(promote, "ModelHub_CandidatePromote_" + candidate.Key);
                        promote.Click += async (_, _) =>
                        {
                            if (comparisonScope != _candidateUtilityStateVersion) return;
#if DEBUG
                            if (fixturePromotion)
                            {
                                // FlaUI can rehearse the consent dialog, but this fixture path
                                // cannot build or send any proof-bound or legacy mutation.
                                if (_debugPromotionStatus is not null && ReferenceEquals(_recommendationStatus, _debugPromotionStatus)
                                    && !_recommendationTransitionInFlight)
                                    _ = await ConfirmRecommendationTransitionAsync(BuildAdvancedPromotionConfirmation(null));
                                return;
                            }
#endif
                            await PromoteCandidateAsync(candidate.Key, promoteFile);
                        };
                        actions.Children.Add(promote);
                    }
                    card.Children.Add(actions);
                    if (GetPinnedShortlistChallenger(candidate.Key) is { } discoverTarget
                        && TryGetShortlistInventoryPeer() is { } discoverPeer)
                        card.Children.Add(BuildMeasuredFileDiscoverHandoff(discoverTarget, discoverPeer));
                    string? measuredLeaderKey = null;
                    if (IsUtilityComparisonDisplayCurrent(candidate.Key)
                        && _candidateMeasuredShortlistScopes.TryGetValue(candidate.Key, out var measured)
                        && measured.Scope.SelectManualReview(measured.Leader, measured.VerifiedUtc, DateTimeOffset.UtcNow,
                            ReadMeasuredShortlistReceipt) is { } measuredReview
                        && GetCandidateManualChatReview(measuredReview.File.CandidateKey) == measuredReview)
                    {
                        measuredLeaderKey = measuredReview.File.CandidateKey;
                        var reviewLeader = new Button
                        {
                            Content = StartItalian ? "Esamina il modello più veloce per la Chat…" : "Review fastest measured model for Chat…",
                            MinHeight = 40, HorizontalAlignment = HorizontalAlignment.Left,
                            IsEnabled = !_discoverUseInFlight && !anyCandidateUtilityComparisonInFlight
                        };
                        AutomationProperties.SetAutomationId(reviewLeader, "ModelHub_CandidateReviewMeasuredLeader_" + candidate.Key);
                        AutomationProperties.SetHelpText(reviewLeader, measuredReview.File.LocalFile.FileName);
                        bool OwnsComparison() => IsUtilityComparisonDisplayCurrent(candidate.Key)
                            && _candidateMeasuredShortlistScopes.TryGetValue(candidate.Key, out var current)
                            && current == measured
                            && current.Scope.MatchesCurrent(ReadMeasuredShortlistReceipt);
                        reviewLeader.Click += async (_, _) =>
                        {
                            if (comparisonScope != _candidateUtilityStateVersion || !reviewLeader.IsLoaded) return;
                            if (!OwnsComparison()
                                || !DiscoverMeasuredShortlistScope.IsManualReviewFresh(measured.VerifiedUtc, DateTimeOffset.UtcNow))
                            {
                                _status.Text = MeasuredManualReviewUnavailable();
                                return;
                            }
                            await UseCandidateInChatAsync(measuredReview, measured.Peer, reviewLeader, OwnsComparison, measured.VerifiedUtc);
                        };
                        card.Children.Add(reviewLeader);
                    }
                    if (candidate.Key != measuredLeaderKey && TryGetShortlistInventoryPeer() is { } adoptionPeer
                        && GetCandidateManualChatReview(candidate.Key) is { } adoptionReview)
                    {
                        var adopt = new Button
                        {
                            Content = StartItalian ? "Esamina uso manuale in Chat…" : "Review manual use in Chat…",
                            MinHeight = 40, HorizontalAlignment = HorizontalAlignment.Left,
                            IsEnabled = !_discoverUseInFlight && !anyCandidateUtilityComparisonInFlight
                        };
                        AutomationProperties.SetAutomationId(adopt, "ModelHub_CandidateUseExactInChat_" + candidate.Key);
                        adopt.Click += async (_, _) =>
                        {
                            if (comparisonScope == _candidateUtilityStateVersion && adopt.IsLoaded)
                                await UseCandidateInChatAsync(adoptionReview, adoptionPeer, adopt);
                        };
                        card.Children.Add(adopt);
                    }
                    if (TryGetShortlistInventoryPeer() is { } checkPeer
                        && GetCandidateManualChatReview(candidate.Key) is { } fileReview)
                        AddReviewedCandidateFileCheck(card, fileReview, checkPeer);
                    AddPreparedEvidenceReview(card, candidate.Key);
                    AddColdCandidateDiagnostic(card, candidate.Key, managedMatch.FileName);
                }

                else if (textGguf && safeKey)
                {
                    bool canDownload = pinnedSourceValid && hasTransferPin && metadataTimeValid && !candidateDownloadActive
                        && !_candidateDownloadUnknown.Contains(candidate.Key)
                        && !candidateEvaluationActive && !candidateEvaluationUncertain
                        && !_candidateEvaluationStartInFlight && !anyCandidateIgnoreInFlight;
                    bool starting = candidateDownloadStarting;
                    var download = new Button
                    {
                        Content = starting ? (StartItalian ? "Preparazione download…" : "Preparing download…")
                            : _candidateDownloadUnknown.Contains(candidate.Key) ? (StartItalian ? "Stato download non disponibile" : "Download status unavailable")
                            : candidateDownloadCompleted ? (StartItalian ? "Riprova download file bloccato" : "Retry pinned download")
                            : (StartItalian ? "Scarica candidato bloccato" : "Download pinned Candidate"),
                        IsEnabled = canDownload && !starting
                    };
                    AutomationProperties.SetAutomationId(download, "ModelHub_CandidateDownload_" + candidate.Key);
                    download.Click += async (_, _) => await DownloadCandidateAsync(candidate, cardSource: download);
                    var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
                    actions.Children.Add(download);
                    card.Children.Add(actions);
                }

                if (safeKey)
                {
                    var ignore = new Button
                    {
                        Content = candidateIgnoreInFlight ? (StartItalian ? "Esclusione candidato…" : "Ignoring Candidate…") : (StartItalian ? "Ignora candidato" : "Ignore Candidate"),
                        IsEnabled = !candidateIgnoreInFlight && !_candidateIgnoreInFlight.Any()
                            && !candidateDownloadActive && !candidateDownloadStarting
                            && !_candidateDownloadUnknown.Contains(candidate.Key)
                            && !candidateEvaluationActive && !candidateEvaluationUncertain
                            && !_candidateEvaluationStartInFlight && !candidateUtilityComparisonInFlight
                    };
                    AutomationProperties.SetAutomationId(ignore, "ModelHub_CandidateIgnore_" + candidate.Key);
                    ToolTipService.SetToolTip(ignore,
                        StartItalian
                            ? "Nasconde questo candidato dall'elenco attivo. Non elimina i file del modello o le evidenze di valutazione."
                            : "Hide this Candidate from the active list. This does not delete a model file or evaluation evidence.");
                    ignore.Click += async (_, _) => await IgnoreCandidateAsync(candidate.Key);
                    var lifecycleActions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
                    lifecycleActions.Children.Add(ignore);
                    card.Children.Add(lifecycleActions);
                }

                if (ReadCurrentUtilityComparisonMessage(candidate.Key) is { } comparisonMessage)
                {
                    var comparisonText = new TextBlock { Text = comparisonMessage, TextWrapping = TextWrapping.Wrap, FontSize = 12 };
                    AutomationProperties.SetAutomationId(comparisonText, "ModelHub_CandidateUtilityResult_" + candidate.Key);
                    card.Children.Add(comparisonText);
                }
                if (_candidateIgnoreResultMessages.TryGetValue(candidate.Key, out string? ignoreMessage))
                {
                    var ignoreText = new TextBlock { Text = ignoreMessage, TextWrapping = TextWrapping.Wrap, FontSize = 12 };
                    AutomationProperties.SetAutomationId(ignoreText, "ModelHub_CandidateIgnoreResult_" + candidate.Key);
                    card.Children.Add(ignoreText);
                }
                _candidates.Children.Add(new Border
                {
                    Padding = new Thickness(12),
                    CornerRadius = new CornerRadius(8),
                    BorderThickness = new Thickness(1),
                    Child = card
                });
            }
        }

        private void RenderPendingCandidateNotices(ModelDiscoveryCandidate[] activeCandidates)
        {
            DateTime nowUtc = DateTime.UtcNow;
            ModelDiscoveryCandidate[] allPendingNotices = activeCandidates
                .Where(candidate => IsCandidateNoticePending(candidate, nowUtc))
                .OrderByDescending(candidate => candidate.FirstSeenUtc)
                .ThenBy(candidate => candidate.Key, StringComparer.Ordinal)
                .ToArray();
            if (allPendingNotices.Length == 0)
            {
                _candidateNoticeVisibleCount = CandidateNoticePageSize;
                return;
            }
            ModelDiscoveryCandidate[] notices = allPendingNotices.Take(_candidateNoticeVisibleCount).ToArray();

            var group = new StackPanel { Spacing = 10 };
            var heading = new TextBlock
            {
                Text = allPendingNotices.Length == 1
                    ? (StartItalian ? "È stato trovato un nuovo candidato modello" : "A new model candidate was found")
                    : (StartItalian
                        ? (allPendingNotices.Length + " nuovi candidati modello trovati · visualizzati " + notices.Length)
                        : (allPendingNotices.Length + " new model candidates were found · showing " + notices.Length)),
                FontSize = 15,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
            };
            AutomationProperties.SetAutomationId(heading, "ModelHub_CandidateNoticeGroup");
            group.Children.Add(heading);
            group.Children.Add(new TextBlock
            {
                Text = StartItalian
                    ? "Questi sono elenchi dell'autore non verificati, non raccomandazioni. PaRuX non eseguirà il download, la valutazione o il cambio di instradamento a meno che non si scelga un'azione. Gli avvisi sono raggruppati qui; esamina ogni esatta revisione sotto."
                    : "These are unverified publisher listings, not recommendations. PaRuX will not download, evaluate, or change routing unless you choose an action. The notice is grouped here; review each exact revision below.",
                TextWrapping = TextWrapping.Wrap,
                Opacity = 0.8
            });

            bool anotherJobActive = _candidateJobStatuses.Any(pair =>
                IsCandidateJobActive(pair.Value) && !IsCandidateEvaluationFixtureKey(pair.Key));
            foreach (ModelDiscoveryCandidate candidate in notices)
            {
                bool safeKey = IsSafeCandidateKey(candidate.Key);
                string? managedFileName = CandidateManagedFileName(candidate);
                ManagedModelInfo? managedMatch = managedFileName?.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase) == true
                    ? FindMatchingManagedCandidate(candidate, managedFileName)
                    : null;
                bool decisionInFlight = _candidateNoticeDecisionInFlight.Contains(candidate.Key);
                var card = new StackPanel { Spacing = 6 };
                var identity = new TextBlock
                {
                    Text = LimitDisplay(candidate.RepoId, 160) + " · " + LimitDisplay(candidate.RepoFilePath, 200)
                        + (StartItalian ? " · revisione " : " · revision ") + LimitDisplay(candidate.Revision, 48),
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                    TextWrapping = TextWrapping.Wrap
                };
                if (safeKey) AutomationProperties.SetAutomationId(identity, "ModelHub_CandidateNotice_" + candidate.Key);
                card.Children.Add(identity);

                string potential = string.IsNullOrWhiteSpace(candidate.DeclaredPipelineTag)
                    ? (StartItalian ? "L'autore non ha dichiarato un tipo di attività." : "Publisher has not declared a task type.")
                    : (StartItalian ? "Tipo di attività dichiarato dall'autore: " : "Publisher-declared task type: ") + LimitDisplay(candidate.DeclaredPipelineTag, 60) + (StartItalian ? " (non verificato)." : " (unverified).");
                string size = candidate.DeclaredSizeBytes is > 0
                    ? (StartItalian ? " Dimensione download dichiarata dall'autore: " : " Publisher-declared download size: ") + candidate.DeclaredSizeBytes.Value.ToString("N0", CultureInfo.InvariantCulture) + (StartItalian ? " byte." : " bytes.")
                    : (StartItalian ? " Dimensione download non dichiarata." : " Download size is not declared.");
                string license = string.IsNullOrWhiteSpace(candidate.DeclaredLicense)
                    ? (StartItalian ? " La licenza non è dichiarata; qualsiasi download richiede comunque la revisione separata della licenza." : " Licence is not declared; any download still requires the separate licence review.")
                    : (StartItalian ? " Licenza dichiarata dall'autore: " : " Publisher-declared licence: ") + LimitDisplay(candidate.DeclaredLicense, 80)
                        + (StartItalian ? "; verificala prima di qualsiasi download separato." : "; verify it before any separate download.");
                card.Children.Add(new TextBlock
                {
                    Text = potential + size + license,
                    TextWrapping = TextWrapping.Wrap,
                    FontSize = 12,
                    Opacity = 0.78
                });
                if (managedMatch == null)
                {
                    var readiness = new TextBlock
                    {
                        Text = StartItalian
                            ? "Questa esatta revisione non è ancora installata e verificata. Se scegli di procedere, usa l'azione separata di download del file bloccato sotto; la revisione della licenza rimane obbligatoria. Questo avviso non avvierà un trasferimento."
                            : "This exact revision is not installed and verified yet. If you choose to proceed, use the separate pinned-download action below; its licence review remains required. This notice will not start a transfer.",
                        TextWrapping = TextWrapping.Wrap,
                        FontSize = 12
                    };
                    if (safeKey) AutomationProperties.SetAutomationId(readiness, "ModelHub_CandidateNoticeReadiness_" + candidate.Key);
                    card.Children.Add(readiness);
                }

                var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
                if (safeKey)
                {
                    var evaluate = new Button
                    {
                        Content = decisionInFlight ? (StartItalian ? "Aggiornamento avviso…" : "Updating notice…") : (StartItalian ? "Valuta ora" : "Evaluate now"),
                        IsEnabled = !decisionInFlight && !_candidateEvaluationStartInFlight
                            && !anotherJobActive && managedMatch != null
                    };
                    AutomationProperties.SetAutomationId(evaluate, "ModelHub_CandidateNoticeEvaluate_" + candidate.Key);
                    ToolTipService.SetToolTip(evaluate, managedMatch == null
                        ? (StartItalian ? "Questa esatta revisione non è installata. Usa prima l'azione di download del file bloccato e la revisione della licenza; questo pulsante non esegue mai il download." : "This exact revision is not installed. Use the separate pinned-download action and licence review first; this button never downloads it.")
                        : (StartItalian ? "Esegui la valutazione locale esplicita per questa revisione gestita già verificata." : "Run the explicit local evaluation for this already verified managed revision."));
                    evaluate.Click += async (_, _) => await EvaluateCandidateFromNoticeAsync(candidate.Key);
                    actions.Children.Add(evaluate);

                    var later = new Button
                    {
                        Content = decisionInFlight ? (StartItalian ? "Aggiornamento avviso…" : "Updating notice…") : (StartItalian ? "Più tardi" : "Later"),
                        IsEnabled = !decisionInFlight && _candidateIgnoreInFlight.Count == 0
                    };
                    AutomationProperties.SetAutomationId(later, "ModelHub_CandidateNoticeLater_" + candidate.Key);
                    later.Click += async (_, _) => await DeferCandidateNoticeAsync(candidate.Key);
                    actions.Children.Add(later);

                    var ignore = new Button
                    {
                        Content = _candidateIgnoreInFlight.Contains(candidate.Key) ? (StartItalian ? "Esclusione in corso…" : "Ignoring…") : (StartItalian ? "Ignora questo modello" : "Ignore this model"),
                        IsEnabled = !decisionInFlight && _candidateIgnoreInFlight.Count == 0
                    };
                    AutomationProperties.SetAutomationId(ignore, "ModelHub_CandidateNoticeIgnore_" + candidate.Key);
                    ignore.Click += async (_, _) => await IgnoreCandidateAsync(candidate.Key);
                    actions.Children.Add(ignore);
                }
                card.Children.Add(actions);

                if (_candidateNoticeResultMessages.TryGetValue(candidate.Key, out string? resultMessage))
                {
                    var result = new TextBlock { Text = resultMessage, TextWrapping = TextWrapping.Wrap, FontSize = 12 };
                    if (safeKey) AutomationProperties.SetAutomationId(result, "ModelHub_CandidateNoticeResult_" + candidate.Key);
                    card.Children.Add(result);
                }
                group.Children.Add(new Border
                {
                    Padding = new Thickness(10), CornerRadius = new CornerRadius(6),
                    BorderThickness = new Thickness(1), Child = card
                });
            }

            if (allPendingNotices.Length > notices.Length)
            {
                int remaining = allPendingNotices.Length - notices.Length;
                var more = new Button
                {
                    Content = StartItalian
                        ? "Mostra altri avvisi (" + remaining.ToString(CultureInfo.InvariantCulture) + " rimanenti)"
                        : "Show more notices (" + remaining.ToString(CultureInfo.InvariantCulture) + " remaining)",
                    IsEnabled = _candidateNoticeVisibleCount < 1000
                };
                AutomationProperties.SetAutomationId(more, "ModelHub_CandidateNoticeShowMore_Button");
                more.Click += (_, _) =>
                {
                    _candidateNoticeVisibleCount = Math.Min(1000, _candidateNoticeVisibleCount + CandidateNoticePageSize);
                    RenderCandidates();
                };
                group.Children.Add(more);
            }
            _candidates.Children.Add(new Border
            {
                Padding = new Thickness(12), CornerRadius = new CornerRadius(8),
                BorderThickness = new Thickness(1), Child = group
            });
        }

        private static bool IsCandidateNoticePending(ModelDiscoveryCandidate candidate, DateTime nowUtc) =>
            candidate.NoticePending
            || candidate.NoticeDeferredUntilUtc is { } deferredUntilUtc && deferredUntilUtc <= nowUtc;

        private async Task EvaluateCandidateFromNoticeAsync(string candidateKey)
        {
            if (!IsSafeCandidateKey(candidateKey)) return;
            ModelDiscoveryCandidate? candidate = _discoveryCatalog?.Candidates.FirstOrDefault(item =>
                item.Key == candidateKey && item.Lifecycle == "Candidate" && item.Disposition == "active"
                && IsCandidateNoticePending(item, DateTime.UtcNow));
            if (candidate is null) return;
            string? managedFileName = CandidateManagedFileName(candidate);
            ManagedModelInfo? managedMatch = managedFileName?.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase) == true
                ? FindMatchingManagedCandidate(candidate, managedFileName)
                : null;
            if (managedMatch is null)
            {
                _status.Text = StartItalian
                    ? "Questa esatta revisione non è installata e verificata. Scaricala solo tramite le azioni separate di download del file bloccato e revisione della licenza sotto; nessun download o valutazione avviati."
                    : "This exact revision is not installed and verified. Download it only through the separate pinned-download and licence-review actions below; no download or evaluation was started.";
                return;
            }
            await StartCandidateEvaluationAsync(candidate, managedMatch.FileName, acknowledgeNoticeOnStart: true);
        }

        private Task DeferCandidateNoticeAsync(string candidateKey) =>
            PersistCandidateNoticeDecisionAsync(candidateKey, defer: true);

        private Task AcknowledgeCandidateNoticeAsync(string candidateKey) =>
            PersistCandidateNoticeDecisionAsync(candidateKey, defer: false);

        private async Task PersistCandidateNoticeDecisionAsync(string candidateKey, bool defer)
        {
            if (!IsSafeCandidateKey(candidateKey) || !_candidateNoticeDecisionInFlight.Add(candidateKey)) return;
            ModelDiscoveryCandidate? currentCandidate = _discoveryCatalog?.Candidates.FirstOrDefault(candidate =>
                candidate.Key == candidateKey && candidate.Lifecycle == "Candidate" && candidate.Disposition == "active");
            if (currentCandidate is null || !IsCandidateNoticePending(currentCandidate, DateTime.UtcNow))
            {
                _candidateNoticeDecisionInFlight.Remove(candidateKey);
                return;
            }

            _candidateNoticeResultMessages.Remove(candidateKey);
            RenderCandidates();
            bool simulatedFixtureDecision = false;
            try
            {
                ModelDiscoveryCatalog authoritativeCatalog;
#if DEBUG
                if (IsCandidateEvaluationFixtureKey(candidateKey))
                {
                    simulatedFixtureDecision = true;
                    currentCandidate.NoticePending = false;
                    currentCandidate.NoticeDeferredUntilUtc = defer
                        ? DateTime.UtcNow + TimeSpan.FromHours(24)
                        : null;
                    authoritativeCatalog = _discoveryCatalog!;
                }
                else
#endif
                {
                    if (defer)
                        await ModelDownloadClient.Current.DeferCandidateNoticeAsync(candidateKey, CancellationToken.None);
                    else
                        await ModelDownloadClient.Current.MarkCandidateNoticeHandledAsync(candidateKey, CancellationToken.None);
                    authoritativeCatalog = await ModelDownloadClient.Current.GetDiscoveryCatalogAsync(CancellationToken.None);
                }

                ModelDiscoveryCandidate? confirmed = authoritativeCatalog.Candidates.FirstOrDefault(candidate =>
                    candidate.Key == candidateKey && candidate.Lifecycle == "Candidate" && candidate.Disposition == "active");
                bool confirmedDecision = confirmed != null && !confirmed.NoticePending
                    && (defer
                        ? confirmed.NoticeDeferredUntilUtc is { } deferredUntilUtc && deferredUntilUtc > DateTime.UtcNow
                        : confirmed.NoticeDeferredUntilUtc is null);
                if (confirmedDecision)
                {
                    _discoveryCatalog = authoritativeCatalog;
                    _candidateNoticeResultMessages.Remove(candidateKey);
                    _status.Text = simulatedFixtureDecision
                        ? defer
                            ? "UI fixture: the exact-revision notice was deferred for 24 hours; no download or evaluation was started."
                            : "UI fixture: the simulated evaluation was acknowledged; no model was run and no routing change was made."
                        : defer
                            ? (StartItalian
                                ? "Questa esatta revisione verrà mostrata nuovamente tra 24 ore. Una revisione più recente può essere presentata prima. Nessun download o valutazione avviati."
                                : "This exact revision will be shown again in 24 hours. A newer revision can be surfaced sooner. No download or evaluation was started.")
                            : (StartItalian
                                ? "L'avviso è stato rimosso dopo l'accettazione della valutazione. Nessuna raccomandazione, promozione o cambio di instradamento effettuato."
                                : "The notice was cleared after evaluation was accepted. No recommendation, promotion, or routing change was made.");
                }
                else
                {
                    _candidateNoticeResultMessages[candidateKey] = StartItalian
                        ? "PaRuX Core non ha confermato questa decisione sull'avviso. Il candidato rimane visibile e ritentabile."
                        : "PaRuX Core did not confirm this notice decision. The Candidate remains visible and retryable.";
                    _status.Text = StartItalian
                        ? "La decisione sull'avviso del candidato non è stata confermata; rimane disponibile per un nuovo tentativo."
                        : "The Candidate notice decision was not confirmed; it remains available for retry.";
                }
            }
            catch (Exception)
            {
                _candidateNoticeResultMessages[candidateKey] = StartItalian
                    ? "Impossibile confermare la decisione sull'avviso. Il candidato rimane visibile; riprovare è sicuro."
                    : "Notice decision could not be confirmed. The Candidate remains visible; retry is safe.";
                _status.Text = StartItalian
                    ? "PaRuX Core non ha confermato la decisione sull'avviso del candidato. Nessun elemento scaricato."
                    : "PaRuX Core did not confirm the Candidate notice decision. Nothing was downloaded.";
            }
            finally
            {
                _candidateNoticeDecisionInFlight.Remove(candidateKey);
                RenderCandidates();
            }
        }

        private DiscoverSpeedTarget? GetShortlistChallenger(string candidateKey, bool requireNewReviewAdmission = true)
        {
            if (_catalogStale || _candidateUtilityPolicyUnavailable
                || (requireNewReviewAdmission && (_recommendationTransitionInFlight || _candidateUtilityPolicyMutationInFlight
                    || _candidateEvaluationStartInFlight || _candidateIgnoreInFlight.Count > 0))
                || _candidateUtilityPolicy is not { Configured: true, Readiness: "WellFormed", Policy: not null }
                || _candidateDownloadUnknown.Contains(candidateKey) || _candidateDownloadInFlight.Contains(candidateKey)
                || !_candidateJobStatuses.TryGetValue(candidateKey, out var job)
                || job.CandidateKey != candidateKey || NormalizeCandidateJobValue(job.Status) != "completed"
                || job.Eligibility != "EligibleForFurtherReview"
                || job.ErrorCode is "start_unconfirmed" or "invalid_job_identity")
                return null;
            return BindShortlistFile(candidateKey, needsCurrentPublisherObservation: false);
        }

        private WorkflowQueueIdentity? TryGetShortlistInventoryPeer() =>
            _discoverReviewedInventory is { } reviewed && ReferenceEquals(reviewed.Models, _managedModels)
                ? reviewed.Peer : null;

        // This is read admission only; it does not treat an evaluation job, fit
        // estimate or a previous view as a current comparison or promotion proof.
        private DiscoverSpeedTarget? GetPinnedShortlistChallenger(string candidateKey)
        {
            if (_catalogStale || CorporateMode.IsActive || _recommendationTransitionInFlight
                || _candidateUtilityPolicyMutationInFlight || _candidateEvaluationStartInFlight
                || _candidateIgnoreInFlight.Count > 0 || _candidateDownloadUnknown.Contains(candidateKey)
                || _candidateDownloadInFlight.Contains(candidateKey)
                || (_candidateJobStatuses.TryGetValue(candidateKey, out var currentJob)
                    && (currentJob.CandidateKey != candidateKey
                        || NormalizeCandidateJobValue(currentJob.Status) is "queued" or "running" or "cancelling"
                        || currentJob.ErrorCode is "start_unconfirmed" or "invalid_job_identity")))
                return null;
            return BindShortlistFile(candidateKey, needsCurrentPublisherObservation: true);
        }

        private DiscoverSpeedTarget? BindShortlistFile(string candidateKey, bool needsCurrentPublisherObservation)
        {
            ModelDiscoveryCandidate[] matches = _discoveryCatalog?.Candidates
                .Where(item => item.Key == candidateKey).Take(2).ToArray() ?? Array.Empty<ModelDiscoveryCandidate>();
            if (matches.Length != 1 || CandidateManagedFileName(matches[0]) is not { } managedFileName
                || !IsCandidatePinnedSourceValid(matches[0], managedFileName)
                || (needsCurrentPublisherObservation
                    && ModelDiscoveryObservation.CandidateMetadataUtc(_discoveryCatalog, matches[0], DateTime.UtcNow) is null)
                || _downloadJobs.Any(download => IsActive(download)
                    && string.Equals(download.FileName, managedFileName, StringComparison.OrdinalIgnoreCase)))
                return null;
            return ModelDiscoverPolicy.BindShortlistChallenger(matches[0], managedFileName, _managedModels);
        }

        private GeneralChatCandidateReview? GetCandidateManualChatReview(string key)
        {
            if (GetPinnedShortlistChallenger(key) is not { } exact || _discoveryCatalog is not { } catalog
                || ModelDiscoverPolicy.BindGeneralChatReview(key, exact.LocalFile.FileName,
                    catalog.Candidates, _managedModels) is not { } stored || stored.File != exact)
                return null;
            ModelDiscoveryCandidate? candidate = catalog.Candidates.SingleOrDefault(item => item.Key == key);
            return candidate is null ? null : CandidateManualChatReview.Eligible(candidate, stored, DateTime.UtcNow);
        }

        private string MeasuredManualReviewUnavailable() =>
            T("The measured comparison expired or changed. Reopen it before choosing its result. You can still review the file manually.",
                "Il confronto misurato è scaduto o è cambiato. Riaprilo prima di sceglierne il risultato. Puoi comunque esaminare il file manualmente.");

        private async Task UseCandidateInChatAsync(GeneralChatCandidateReview reviewed, WorkflowQueueIdentity peer, Button trigger,
            Func<bool>? ownsMeasuredComparison = null, DateTimeOffset? measuredVerifiedUtc = null)
        {
            long scope = _candidateUtilityStateVersion;
            object visit = _measuredShortlistVisit.Capture();
            string? selection = SettingsStore.Current.Data.ChatModelSelection;
            string key = reviewed.File.CandidateKey;
            XamlRoot? dialogRoot = XamlRoot;
            bool OwnsVisit() => dialogRoot is not null && ReferenceEquals(XamlRoot, dialogRoot)
                && IsLoaded && Visibility == Visibility.Visible && _isAdvancedMode
                && _measuredShortlistVisit.Owns(visit, _activeTab == ModelHubTab.Text);
            bool IsCurrent() => OwnsVisit() && trigger.IsLoaded && ReferenceEquals(trigger.XamlRoot, dialogRoot)
                && scope == _candidateUtilityStateVersion
                && _candidateUtilityCompareInFlight.Count == 0
                && selection == SettingsStore.Current.Data.ChatModelSelection
                && TryGetShortlistInventoryPeer() == peer && PaRuXServerController.TryReadReviewedCoreIdentity() == peer
                && GetCandidateManualChatReview(key) == reviewed
                && (ownsMeasuredComparison?.Invoke() ?? true);
            bool CanUseReviewedComparison() => ownsMeasuredComparison is null
                || DiscoverMeasuredShortlistScope.IsManualReviewFresh(measuredVerifiedUtc, DateTimeOffset.UtcNow);

            void Report(bool uncertain)
            {
                if (!OwnsVisit()) return;
                _status.Text = uncertain
                    ? T("Could not confirm the Chat selection. Check Chat before trying again.",
                        "Impossibile confermare la selezione. Controlla la Chat prima di riprovare.")
                    : ownsMeasuredComparison is not null ? MeasuredManualReviewUnavailable()
                    : T("The exact candidate or current Core changed. Review the file again in Model Hub.",
                        "Il candidato esatto o il Core attuale è cambiato. Esamina di nuovo il file nel Centro modelli.");
            }

            if (_discoverUseInFlight || !IsCurrent()) return;
            if (!CanUseReviewedComparison()) { Report(uncertain: false); return; }
            _discoverUseInFlight = true;
            trigger.IsEnabled = false;
            using var lifetime = new CancellationTokenSource();
            RoutedEventHandler cancel = (_, _) => lifetime.Cancel();
            trigger.Unloaded += cancel;
            bool capturedIntent = false;
            bool dispatched = false;
            string? displayedChecksum = CandidateManualChatReview.RecordedPublisherChecksum(reviewed, reviewed);
            try
            {
                string intent = await ModelRoutingClient.Current.ReadReviewedSelectionIntentAsync(peer, lifetime.Token);
                capturedIntent = true;
                if (!IsCurrent() || !CanUseReviewedComparison()) { Report(uncertain: false); return; }
                var confirm = new ContentDialog
                {
                    Title = T("Use this exact file manually in Chat?", "Usare questo file esatto manualmente in Chat?"),
                    XamlRoot = dialogRoot,
                    PrimaryButtonText = T("Use this file in Chat", "Usa questo file in Chat"),
                    SecondaryButtonText = displayedChecksum is null ? string.Empty
                        : T("Copy publisher SHA-256", "Copia SHA-256 del publisher"),
                    CloseButtonText = T("Cancel", "Annulla"),
                    DefaultButton = ContentDialogButton.Close,
                    Content = new TextBlock
                    {
                        Text = reviewed.File.LocalFile.FileName + "\n" + reviewed.File.RepoId
                            + "\n" + T("Revision: ", "Revisione: ") + reviewed.File.Revision
                            + "\n" + T("Publisher-declared licence: ", "Licenza dichiarata dall'autore: ") + reviewed.DeclaredLicense
                            + (displayedChecksum is null ? string.Empty
                                : "\n" + T("Recorded publisher SHA-256 (not a new file check): ", "SHA-256 del publisher registrato (non è una nuova verifica del file): ")
                                    + displayedChecksum)
                            + (ownsMeasuredComparison is null ? string.Empty
                                : "\n" + T("Fastest eligible model in the reviewed comparison. This does not predict speed on later Chat requests.",
                                    "Modello idoneo più veloce nel confronto esaminato. Questo non predice la velocità delle prossime richieste in Chat."))
                            + "\n\n" + T("This saves a manual Chat choice. It does not run a model now, verify quality, or change any recommendation. You can return to Auto from Chat.",
                                "Questa operazione salva una scelta manuale per la Chat. Non avvia il modello, non ne verifica la qualità e non cambia raccomandazioni. Puoi tornare ad Auto dalla Chat."),
                        TextWrapping = TextWrapping.Wrap
                    }
                };
                ContentDialogResult decision = await confirm.ShowAsync();
                if (decision == ContentDialogResult.Secondary)
                {
                    if (displayedChecksum is null || !IsCurrent()
                        || CandidateManualChatReview.RecordedPublisherChecksum(reviewed, GetCandidateManualChatReview(key)) != displayedChecksum)
                    {
                        Report(uncertain: false);
                        return;
                    }

                    _status.Text = TryCopyCandidatePublisherChecksum(displayedChecksum)
                        ? T("Publisher SHA-256 copied. Chat selection was not changed.",
                            "SHA-256 del publisher copiato. La selezione della Chat non è cambiata.")
                        : T("Could not copy the publisher SHA-256. Chat selection was not changed.",
                            "Impossibile copiare lo SHA-256 del publisher. La selezione della Chat non è cambiata.");
                    return;
                }
                if (decision != ContentDialogResult.Primary) return;
                // Freshness gates dispatch. A valid in-flight choice is not
                // reclassified as expired just because its receipt arrives later.
                if (!IsCurrent() || !CanUseReviewedComparison()) { Report(uncertain: false); return; }

                dispatched = true;
                ChatRoutingPreferenceDto result = await ModelRoutingClient.Current.UseReviewedLocalModelWithIntentAsync(
                    reviewed.File.LocalFile, peer, intent, lifetime.Token);
                if (!IsCurrent() || !CandidateManualChatReview.Confirms(reviewed, result))
                {
                    Report(uncertain: true);
                    return;
                }

                SettingsStore.Current.Data.ChatModelSelection = result.Selector;
                SettingsStore.Current.Data.ChatModelRecents = ChatModelPickerPolicy.RecordRecent(
                    SettingsStore.Current.Data.ChatModelRecents, reviewed.File.LocalFile.FileName);
                SettingsStore.Current.Save();
                App.MainWin?.ShowChat();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                if (!capturedIntent && IsCurrent())
                    _status.Text = T("Could not verify the current Chat selection. Update Core if needed, or re-save the current choice in Chat and review again.",
                        "Impossibile verificare la selezione della Chat. Aggiorna Core se necessario, oppure salva di nuovo la scelta attuale nella Chat e ripeti la verifica.");
                else Report(uncertain: dispatched);
            }
            finally
            {
                trigger.Unloaded -= cancel;
                _discoverUseInFlight = false;
                if (trigger.IsLoaded && OwnsVisit()) trigger.IsEnabled = true;
            }
        }

        private static bool TryCopyCandidatePublisherChecksum(string checksum)
        {
            try
            {
                var data = new Windows.ApplicationModel.DataTransfer.DataPackage();
                data.SetText(checksum);
                return Windows.ApplicationModel.DataTransfer.Clipboard.SetContentWithOptions(data,
                    new Windows.ApplicationModel.DataTransfer.ClipboardContentOptions
                    { IsAllowedInHistory = false, IsRoamable = false });
            }
            catch (Exception ex) when (ex is not OutOfMemoryException) { return false; }
        }

        private async Task<DiscoverSpeedTarget[]?> ChooseShortlistAsync(string candidateKey,
            IReadOnlyList<string> matchingKeys, Func<bool> isCurrent)
        {
            if (!isCurrent() || GetPinnedShortlistChallenger(candidateKey) is not { } first) return null;
            var options = new ComboBox
            {
                Header = StartItalian ? "Secondo candidato (facoltativo)" : "Second challenger (optional)",
                HorizontalAlignment = HorizontalAlignment.Stretch
            };
            AutomationProperties.SetAutomationId(options, "ModelHub_MeasuredShortlist_Second");
            DiscoverSpeedTarget[] otherChoices = DiscoverMeasuredShortlistScope.AdditionalChoices(first,
                matchingKeys, key => GetPinnedShortlistChallenger(key));
            var secondFilter = new TextBox
            {
                Header = StartItalian ? "Filtra per repository, file, revisione completa o SHA-256" : "Filter by repository, file, full revision or SHA-256",
                MaxLength = DiscoverMeasuredShortlistScope.ChoiceFilterLimit,
                Visibility = otherChoices.Length > 0 ? Visibility.Visible : Visibility.Collapsed
            };
            AutomationProperties.SetAutomationId(secondFilter, "ModelHub_MeasuredShortlist_SecondFilter");
            var choiceStatus = new TextBlock { TextWrapping = TextWrapping.Wrap };
            AutomationProperties.SetLiveSetting(choiceStatus, AutomationLiveSetting.Polite);
            var firstDetails = new TextBlock
            {
                Text = (StartItalian ? "Primo candidato" : "First challenger") + "\n"
                    + DiscoverMeasuredShortlistScope.DescribeSelectedFile(first, StartItalian),
                TextWrapping = TextWrapping.Wrap
            };
            AutomationProperties.SetAutomationId(firstDetails, "ModelHub_MeasuredShortlist_FirstPin");
            var secondDetails = new TextBlock { TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
            AutomationProperties.SetAutomationId(secondDetails, "ModelHub_MeasuredShortlist_SecondPin");
            AutomationProperties.SetLiveSetting(secondDetails, AutomationLiveSetting.Polite);
            void ShowSecondDetails()
            {
                secondDetails.Text = options.SelectedItem is ComboBoxItem { Tag: DiscoverSpeedTarget second }
                    ? DiscoverMeasuredShortlistScope.DescribeSelectedFile(second, StartItalian) : string.Empty;
                secondDetails.Visibility = secondDetails.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            }

            var noSecond = new ComboBoxItem { Content = StartItalian ? "Nessuno" : "None" };
            bool choiceInvalidated = false;
            bool updatingChoices = false;
            ContentDialog? dialog = null;
            void RenderOptions()
            {
                var (matches, hasMore) = DiscoverMeasuredShortlistScope.FilterChoices(otherChoices, secondFilter.Text);
                choiceInvalidated |= options.SelectedItem is ComboBoxItem { Tag: DiscoverSpeedTarget };
                updatingChoices = true;
                options.Items.Clear();
                options.Items.Add(noSecond);
                foreach (var other in matches)
                    options.Items.Add(new ComboBoxItem
                    {
                        Content = LimitDisplay(other.RepoId + " · " + other.LocalFile.FileName, 165), Tag = other
                    });
                // Editing the filter retires the old second selection; never submit an invisible one.
                options.SelectedItem = choiceInvalidated ? null : noSecond;
                ShowSecondDetails();
                options.IsEnabled = matches.Length > 0 || choiceInvalidated;
                updatingChoices = false;
                if (dialog is not null)
                    dialog.IsPrimaryButtonEnabled = options.SelectedItem is not null;
                choiceStatus.Text = matches.Length == 0
                    ? (StartItalian ? "Nessun secondo candidato corrispondente." : "No matching second challenger.")
                    : hasMore
                        ? (StartItalian ? "Mostrate le prime 50 opzioni. Restringi il filtro qui sopra."
                            : "Showing the first 50 choices. Narrow the filter above.")
                        : string.Empty;
            }
            secondFilter.TextChanged += (_, _) => RenderOptions();
            RenderOptions();
            dialog = new ContentDialog
            {
                Title = StartItalian ? "Esamina fino a due candidati installati" : "Review up to two installed challengers",
                XamlRoot = XamlRoot,
                PrimaryButtonText = StartItalian ? "Confronta le misure salvate" : "Compare stored measurements",
                CloseButtonText = StartItalian ? "Annulla" : "Cancel",
                DefaultButton = ContentDialogButton.Close,
                Content = new ScrollViewer
                {
                    MaxHeight = 450, HorizontalScrollMode = ScrollMode.Disabled,
                    HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                    Content = new StackPanel
                    {
                        Spacing = 10,
                        Children =
                        {
                            firstDetails,
                            new TextBlock
                            {
                                Text = StartItalian
                                    ? "Puoi scegliere il secondo candidato anche da un’altra pagina del filtro e della coorte correnti. Core confronta i modelli solo quando c’è un riferimento verificato. Altrimenti indica che il confronto non ha un vincitore. Non avvia test, non cambia modello e non effettua promozioni."
                                    : "The second challenger may come from another page of the current filter and cohort. Core compares only against a verified active reference. Otherwise it reports no comparison winner. This does not start benchmarks, switch models or promote anything.",
                                TextWrapping = TextWrapping.Wrap
                            },
                            secondFilter, options, choiceStatus, secondDetails
                        }
                    }
                }
            };
            options.SelectionChanged += (_, _) =>
            {
                if (updatingChoices) return;
                if (options.SelectedItem is not null) choiceInvalidated = false;
                ShowSecondDetails();
                dialog.IsPrimaryButtonEnabled = options.SelectedItem is not null;
            };
            AutomationProperties.SetAutomationId(dialog, "ModelHub_MeasuredShortlist_Dialog");
            if (await dialog.ShowAsync() != ContentDialogResult.Primary || !isCurrent()) return null;

            return options.SelectedItem switch
            {
                ComboBoxItem { Tag: DiscoverSpeedTarget second } => new[] { first, second },
                ComboBoxItem item when ReferenceEquals(item, noSecond) => new[] { first },
                _ => null
            };
        }

        private DiscoverMeasuredReviewReceipt? ReadMeasuredShortlistReceipt(string candidateKey)
        {
            if (GetPinnedShortlistChallenger(candidateKey) is not { } target || _discoveryCatalog is not { } catalog
                || ModelDiscoverPolicy.BindGeneralChatReview(candidateKey, target.LocalFile.FileName,
                    catalog.Candidates, _managedModels) is not { } reviewed || reviewed.File != target)
                return null;
            _candidateJobStatuses.TryGetValue(candidateKey, out CandidateEvaluationJobStatus? job);
            return new(target, job?.JobId, job?.CompletedUtc)
            {
                EvaluationStatus = job?.Status,
                PinnedObservation = reviewed
            };
        }

        private void ClearMeasuredShortlistDisplays()
        {
            _candidateMeasuredShortlistScopes.Clear();
            _candidateMeasuredShortlistMessages.Clear();
        }

        private string? ReadCurrentUtilityComparisonMessage(string candidateKey)
        {
            if (!IsUtilityComparisonDisplayCurrent(candidateKey)) return null;
            return _candidateMeasuredShortlistMessages.TryGetValue(candidateKey, out string? shortlist)
                ? shortlist
                : _candidateUtilityResultMessages.GetValueOrDefault(candidateKey);
        }

        private bool IsUtilityComparisonDisplayCurrent(string candidateKey)
        {
            if (_candidateMeasuredShortlistScopes.TryGetValue(candidateKey, out var shortlist))
            {
                if (TryGetShortlistInventoryPeer() == shortlist.Peer
                    && shortlist.Scope.MatchesCurrent(ReadMeasuredShortlistReceipt)) return true;
                // Do not let a stale review reappear if the old target later comes back.
                _candidateMeasuredShortlistScopes.Remove(candidateKey);
                _candidateMeasuredShortlistMessages.Remove(candidateKey);
                return false;
            }

            if (!_candidateUtilityPairTargets.TryGetValue(candidateKey, out var recorded)) return true;
            if (CaptureUtilityPairReview(candidateKey, requireNewReviewAdmission: false) == recorded) return true;
            _candidateUtilityPairTargets.Remove(candidateKey);
            _advancedPairPromotions.Remove(candidateKey);
            _candidateUtilityResultMessages.Remove(candidateKey);
            _candidatePromotable.Remove(candidateKey);
            return false;
        }

        private CandidateUtilityPairReview? CaptureUtilityPairReview(string candidateKey, bool requireNewReviewAdmission = true) =>
            GetShortlistChallenger(candidateKey, requireNewReviewAdmission) is { } target
                && TryGetShortlistInventoryPeer() is { } peer
                && _candidateJobStatuses.TryGetValue(candidateKey, out CandidateEvaluationJobStatus? job)
                ? CandidateUtilityPairReview.Capture(target, peer, job) : null;

        private bool OwnsReviewedPairPeer(WorkflowQueueIdentity peer) => TryGetShortlistInventoryPeer() == peer
            && PaRuXServerController.TryReadReviewedCoreIdentity() == peer;

        private async Task CompareCandidateUtilityAsync(string candidateKey, IReadOnlyList<string>? shortlistMatchingKeys = null,
            bool trendingShortlist = false, CandidateUtilityPairReview? pairReview = null)
        {
            DiscoverSpeedTarget? reviewedPairTarget = pairReview?.Target;
            if (!IsLoaded || Visibility != Visibility.Visible || _candidateUtilityCompareInFlight.Count > 0 || _candidateUtilityPolicyMutationInFlight
                || (shortlistMatchingKeys is null
                    ? _candidateUtilityPolicyUnavailable || pairReview is null
                        || CaptureUtilityPairReview(candidateKey) != pairReview
                    : _activeTab != ModelHubTab.Text || GetPinnedShortlistChallenger(candidateKey) is null)) return;
            WorkflowQueueIdentity? pairPeer = shortlistMatchingKeys is null ? TryGetShortlistInventoryPeer() : null;
            if (shortlistMatchingKeys is null && (pairPeer is null || pairReview?.Peer != pairPeer
                || !OwnsReviewedPairPeer(pairPeer))) return;
            object reviewVisit = _measuredShortlistVisit.Capture();
            object? shortlistVisit = shortlistMatchingKeys is not null ? reviewVisit : null;
            long requestId = ++_candidateUtilityRequestId;
            long stateVersion = _candidateUtilityStateVersion;
            CancellationToken originalScope = _refreshCts?.Token ?? CancellationToken.None;
            _candidateUtilityCompareInFlight[candidateKey] = requestId;
            bool IsCurrentComparison() => IsLoaded && Visibility == Visibility.Visible && !originalScope.IsCancellationRequested &&
                stateVersion == _candidateUtilityStateVersion &&
                _candidateUtilityCompareInFlight.TryGetValue(candidateKey, out long activeRequest) &&
                activeRequest == requestId &&
                _measuredShortlistVisit.Owns(reviewVisit, _activeTab == ModelHubTab.Text) &&
                (pairReview is null || (OwnsReviewedPairPeer(pairReview.Peer)
                    && CaptureUtilityPairReview(candidateKey) == pairReview));
            _candidateUtilityResultMessages.Remove(candidateKey);
            _candidateMeasuredShortlistMessages.Remove(candidateKey);
            _candidateMeasuredShortlistScopes.Remove(candidateKey);
            _candidateUtilityPairTargets.Remove(candidateKey);
            _advancedPairPromotions.Remove(candidateKey);
            if (pairReview is not null)
                _candidateUtilityPairTargets[candidateKey] = pairReview;
            _candidatePromotable.Remove(candidateKey);
            RenderCandidates();
            RenderCandidateUtilityPolicyStatus();
            try
            {
                if (shortlistMatchingKeys is not null)
                {
                    if (GetPinnedShortlistChallenger(candidateKey) is not { } reviewedFirst) return;
                    bool OwnsReviewCard() => IsCurrentComparison()
                        && GetPinnedShortlistChallenger(candidateKey) == reviewedFirst;
                    void ShowCoreRefreshNeeded()
                    {
                        if (OwnsReviewCard())
                            _candidateMeasuredShortlistMessages[candidateKey] = StartItalian
                                ? "Aggiorna il Centro modelli prima di riaprire il confronto. Non è stato accettato alcun risultato."
                                : "Refresh Model Hub before reopening the comparison. No result was accepted.";
                    }
                    if (TryGetShortlistInventoryPeer() is not { } reviewedCore)
                    {
                        ShowCoreRefreshNeeded();
                        return;
                    }

                    bool peerRetired = false;
                    bool InventoryMatches()
                    {
                        if (TryGetShortlistInventoryPeer() == reviewedCore) return !peerRetired;
                        peerRetired = true;
                        return false;
                    }
                    bool PeerMatchesAfterRead() => InventoryMatches()
                        && PaRuXServerController.TryReadReviewedCoreIdentity() == reviewedCore;
                    bool ReviewIsCurrent() => OwnsReviewCard() && InventoryMatches();
                    try
                    {
                        DiscoverSpeedTarget[]? chosen = await ChooseShortlistAsync(candidateKey, shortlistMatchingKeys, ReviewIsCurrent);
                        if (!OwnsReviewCard()) return;
                        if (!InventoryMatches())
                        {
                            ShowCoreRefreshNeeded();
                            return;
                        }
                        if (chosen is null) return; // Normal picker cancellation.
                        DiscoverMeasuredShortlistScope? scope =
                            DiscoverMeasuredShortlistScope.Capture(chosen, ReadMeasuredShortlistReceipt, allowWithoutJob: true);
                        bool SelectionIsCurrent() => ReviewIsCurrent()
                            && scope?.MatchesCurrent(ReadMeasuredShortlistReceipt) == true;
                        void ShowSelectionChanged() =>
                            _candidateMeasuredShortlistMessages[candidateKey] = StartItalian
                                ? "La selezione è cambiata. Riapri il confronto."
                                : "The selection changed. Open the comparison again.";
                        if (!SelectionIsCurrent())
                        {
                            if (OwnsReviewCard())
                            {
                                if (!InventoryMatches()) ShowCoreRefreshNeeded();
                                else ShowSelectionChanged();
                            }
                            return;
                        }

                        var requests = chosen.Select(item => new CandidateUtilityComparisonRequest(
                            item.CandidateKey, item.LocalFile.FileName)
                        {
                            ReviewedPublisherSha256 = item.Sha256,
                            ReviewedPublisherSizeBytes = item.LocalFile.SizeBytes
                        }).ToArray();
                        CandidateMeasuredShortlistRead? review = await CandidateUtilityReadFence.ReadAsync(
                            ct => ModelDownloadClient.Current.ReadMeasuredShortlistAsync(requests, reviewedCore, ct, trendingShortlist),
                            originalScope, SelectionIsCurrent);
                        if (!OwnsReviewCard()) return;
                        if (!PeerMatchesAfterRead() || review?.ReasonCode == "comparison_core_changed")
                        {
                            ShowCoreRefreshNeeded();
                            return;
                        }
                        if (!(scope is not null && SelectionIsCurrent()))
                        {
                            ShowSelectionChanged();
                            return;
                        }
                        if (review is not null)
                        {
                            _candidateMeasuredShortlistMessages[candidateKey] =
                                ModelDiscoverPolicy.MeasuredShortlistText(review, requests, DateTimeOffset.UtcNow, StartItalian,
                                    out string? admittedLeader);
                            _candidateMeasuredShortlistScopes[candidateKey] =
                                (scope, reviewedCore, admittedLeader, admittedLeader is null ? null : review.VerifiedUtc);
                        }
                    }
                    catch (Exception)
                    {
                        if (!OwnsReviewCard()) return;
                        if (!PeerMatchesAfterRead()) ShowCoreRefreshNeeded();
                        else
                            _candidateMeasuredShortlistMessages[candidateKey] = StartItalian
                                ? "Confronto non disponibile: la verifica non è disponibile. Nessun modello promosso e l'instradamento non è cambiato."
                                : "Comparison unavailable: verification is unavailable. No model was promoted and routing did not change.";
                    }
                    return;
                }

                ModelDiscoveryCandidate? candidate = _discoveryCatalog?.Candidates.FirstOrDefault(item =>
                    string.Equals(item.Key, candidateKey, StringComparison.Ordinal)
                    && item.Lifecycle == "Candidate" && item.Disposition == "active");
                string? managedFileName = candidate == null ? null : CandidateManagedFileName(candidate);
                ManagedModelInfo? managedMatch = candidate == null || managedFileName == null
                    ? null : FindMatchingManagedCandidate(candidate, managedFileName);
                bool eligible = _candidateJobStatuses.TryGetValue(candidateKey, out CandidateEvaluationJobStatus? job)
                    && NormalizeCandidateJobValue(job.Status) == "completed"
                    && job.Eligibility == "EligibleForFurtherReview"
                    && string.Equals(job.CandidateKey, candidateKey, StringComparison.Ordinal);
                if (candidate == null || managedMatch == null || !eligible
                    || _candidateDownloadUnknown.Contains(candidateKey)
                    || _candidateDownloadInFlight.Contains(candidateKey)
                    || _candidateEvaluationStartInFlight
                    || _candidateUtilityPolicy is not { Configured: true, Readiness: "WellFormed", Policy: not null })
                {
                    if (IsCurrentComparison())
                        _candidateUtilityResultMessages[candidateKey] = StartItalian
                            ? "Confronto non disponibile: la provenienza gestita corrente, l'evidenza di valutazione idonea o la disponibilità dei criteri espliciti non hanno potuto essere confermate. Nessuna azione sui modelli."
                            : "Comparison unavailable: current managed provenance, eligible evaluation evidence or explicit policy readiness could not be confirmed. No model action occurred.";
                    return;
                }

                string? reviewedCapability = _candidateUtilityPolicy.Policy.Capability;
                var request = new CandidateUtilityComparisonRequest(candidateKey, reviewedPairTarget!.LocalFile.FileName)
                {
                    ReviewedPublisherSha256 = reviewedPairTarget.Sha256,
                    ReviewedPublisherSizeBytes = reviewedPairTarget.LocalFile.SizeBytes,
                    IncludeRecommendationProofWitness = reviewedCapability == CandidateEvaluationScope.GeneralChatCapability
                };
                CandidateUtilityComparisonResponse? response = await CandidateUtilityReadFence.ReadAsync(
                    ct => ModelDownloadClient.Current.CompareCandidateUtilityAsync(request, pairPeer!, ct),
                    originalScope, IsCurrentComparison);
                if (response == null || !IsCurrentComparison()) return;
                if (!response.RequiresHumanReview || response.IsRecommendation || response.PromotionPerformed
                    || response.RoutingChanged)
                    throw new InvalidDataException("Core returned an invalid Candidate comparison authority contract.");

                bool exactReply = response.ReviewedPublisherPin is not null
                    && response.ReviewedPublisherPin == CandidateUtilityReviewedPublisherPin.FromRequest(request);
                bool noWinner = string.Equals(response.Disposition, "NoWinner", StringComparison.Ordinal);
                if (!exactReply && (!noWinner || response.DecodeSpeed is not null))
                {
                    _candidateUtilityResultMessages[candidateKey] = StartItalian
                        ? "Nessun vincitore: Core non ha confermato il file esaminato. Nessuna velocità disponibile."
                        : "No comparison winner: Core did not confirm the reviewed file. No speed is available.";
                    return;
                }
                bool marginMet = ModelDiscoverPolicy.IsPositivePairEvidence(response, request, reviewedCapability);
                if (!noWinner && !marginMet)
                {
                    _candidateUtilityResultMessages[candidateKey] = StartItalian
                        ? "Confronto non disponibile: Core non ha confermato i criteri esaminati. Nessuna azione sui modelli."
                        : "Comparison unavailable: Core did not confirm the reviewed policy result. No model action occurred.";
                    return;
                }
                DateTimeOffset checkedUtc = DateTimeOffset.UtcNow;
                string? latencyExplanation = exactReply && noWinner
                    ? ModelDiscoverPolicy.VerifiedPairLatencyExplanation(response.ReasonCode, response.DecodeSpeed, checkedUtc, StartItalian)
                    : null;
                string? evidenceRecovery = exactReply && noWinner && response.DecodeSpeed is null
                    ? ModelDiscoverPolicy.ComparisonEvidenceRecoveryText(response.ReasonCode, response.EvidenceRecovery,
                        reviewedPairTarget?.LocalFile.FileName, StartItalian)
                    : null;
                string result = marginMet
                    ? (StartItalian
                        ? "Margine di evidenza configurato raggiunto per " + LimitDisplay(response.Capability, 80) + "; richiede revisione umana. Questa non è una raccomandazione."
                        : "Configured evidence margin met for " + LimitDisplay(response.Capability, 80) + "; requires human review. This is not a recommendation.")
                    : (StartItalian
                        ? "Nessun vincitore del confronto (" + LimitDisplay(response.ReasonCode, 80) + "). Questa non è una raccomandazione."
                        : "No comparison winner (" + LimitDisplay(response.ReasonCode, 80) + "). This is not a recommendation.")
                        + (evidenceRecovery is not null ? " " + evidenceRecovery
                            : latencyExplanation is not null ? " " + latencyExplanation :
                            CandidateReasonText.Explain(response.ReasonCode) is { Length: > 0 } why && why != response.ReasonCode.Replace('_', ' ')
                            ? " " + LimitDisplay(why, 400) : string.Empty);
                if (response.ManualPinReason is { Length: > 0 } pinReason)
                    result += " " + LimitDisplay(CandidateReasonText.Explain(pinReason), 400);
                if (exactReply && ModelDiscoverPolicy.VerifiedPairSpeedText(response.DecodeSpeed, checkedUtc, StartItalian)
                    is { } speedComparison)
                    result += " " + speedComparison;
                if (IsCurrentComparison())
                    _candidateUtilityResultMessages[candidateKey] = result + (StartItalian ? " Nessun modello promosso e l'instradamento non è cambiato." : " No model was promoted and routing did not change.");
                if (marginMet)
                {
                    try
                    {
                        CandidateRecommendationStatusResponse? recommendation = await CandidateUtilityReadFence.ReadAsync(
                            ct => ModelDownloadClient.Current.ReadSimpleManualAdoptionStatusAsync(pairPeer!, ct),
                            originalScope, IsCurrentComparison);
                        if (recommendation == null || !IsCurrentComparison()) return;
                        _recommendationStatus = recommendation;
                        string? protocol = response.RecommendationProofWitness is null ? null
                            : await CandidateUtilityReadFence.ReadAsync(
                                ct => ModelDownloadClient.Current.ReadReviewedProofPromotionCapabilityAsync(pairPeer!, ct),
                                originalScope, IsCurrentComparison);
                        if (!IsCurrentComparison()) return;
                        var prepared = CanReviewAdvancedPromotion(candidateKey)
                            ? AdvancedReviewedPairPromotion.Capture(pairReview!, request, response,
                                recommendation, protocol, DateTimeOffset.UtcNow)
                            : null;
                        if (prepared is not null)
                        {
                            _advancedPairPromotions[candidateKey] = prepared;
                            _candidatePromotable.Add(candidateKey);
                        }
                        else if (request.IncludeRecommendationProofWitness && recommendation.CanPromote)
                        {
                            _candidateUtilityResultMessages[candidateKey] += StartItalian
                                ? " Per adottare il modello serve un confronto misurato e verificato di entrambi i modelli su questo Core."
                                : " Adoption requires a verified measured comparison of both models on this Core.";
                        }
                    }
                    catch (Exception)
                    {
                        if (IsCurrentComparison()) _recommendationStatus = null;
                    }
                }
            }
            catch (Exception ex)
            {
                if (IsCurrentComparison())
                {
                    var messages = shortlistVisit is null ? _candidateUtilityResultMessages : _candidateMeasuredShortlistMessages;
                    messages[candidateKey] = (StartItalian ? "Confronto non disponibile: " : "Comparison unavailable: ")
                        + (shortlistMatchingKeys is not null ? (StartItalian ? "la verifica non è disponibile" : "verification is unavailable") : LimitDisplay(ex.Message, 120)) + (StartItalian ? ". Nessun modello promosso e l'instradamento non è cambiato." : ". No model was promoted and routing did not change.");
                }
            }
            finally
            {
                if (_candidateUtilityCompareInFlight.TryGetValue(candidateKey, out long currentRequestId)
                    && currentRequestId == requestId)
                    _candidateUtilityCompareInFlight.Remove(candidateKey);
                if (shortlistVisit is null || _measuredShortlistVisit.Owns(shortlistVisit, _activeTab == ModelHubTab.Text))
                {
                    RenderCandidates();
                    RenderCandidateUtilityPolicyStatus();
                }
            }
        }

#if DEBUG
        private CandidateRecommendationStatusResponse? _debugRollbackStatus;
        private CandidateRecommendationStatusResponse? _debugPromotionStatus;

        private void SimulateRecommendationFixture(bool canPromote, bool canRollback)
        {
            string key = new string('a', 64);
            _recommendationStatus = new CandidateRecommendationStatusResponse(2, canRollback ? "Active" : "None",
                canRollback ? key : null, canRollback ? "fixture.gguf" : null, null, null, canRollback, false,
                canPromote || canRollback ? null : "manual_pin_scoped",
                canPromote || canRollback ? null : CandidateReasonText.Explain("manual_pin_scoped"),
                false, canPromote, canRollback);
            if (canRollback)
                _recommendationStatus = _recommendationStatus with
                {
                    PreviousTarget = new(new string('b', 64), "previous-fixture.gguf", new string('c', 40),
                        new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc), new(new string('d', 64), 1024))
                };
            _debugRollbackStatus = canRollback ? _recommendationStatus : null;
            _debugPromotionStatus = canPromote ? _recommendationStatus : null;
            _candidatePromotable.Clear();
            _advancedPairPromotions.Clear();
            if (canPromote || !canRollback) _candidatePromotable.Add(key);
            RenderCandidates();
        }
#endif

        /// <summary>Marks a transition busy for the whole dialog so a second click cannot open a second ContentDialog;
        /// cleared afterwards (the transition itself sets it again while it runs).</summary>
        private async Task<bool> ConfirmRecommendationTransitionAsync(ContentDialog confirm)
        {
            _recommendationTransitionInFlight = true;
            try { return await confirm.ShowAsync() == ContentDialogResult.Primary; }
            finally { _recommendationTransitionInFlight = false; }
        }

        private bool CanReviewAdvancedPromotion(string candidateKey) => !_refreshBusy && !_catalogStale
            && _busy.Visibility != Visibility.Visible && !_candidateJobHistoryRefreshFailed && !_candidateStatusRefreshFailures.Contains(candidateKey);

        private ContentDialog BuildAdvancedPromotionConfirmation(AdvancedReviewedPairPromotion? displayed) =>
            new ContentDialog
            {
                Title = StartItalian ? "Rendere questo il modello consigliato per la Chat?" : "Make this the recommended model for Chat?",
                Content = (StartItalian
                    ? "La modalità automatica (Bilanciata, Standard) preferirà questo modello. Il modello attualmente in esecuzione viene sostituito ed è possibile tornare a quello precedente. Le tue scelte personali dei modelli non vengono mai modificate e nulla viene promosso a meno che tutti i controlli continuino a riuscire."
                    : "Automatic mode (Balanced, Standard) will prefer this model. The model running now is replaced, and you can go back"
                             + " to the previous one. Your own model choices are never changed, and nothing is promoted unless every check still passes.")
                    + (displayed is null ? string.Empty
                        : "\n\n" + (StartItalian ? "Modello di riferimento verificato: " : "Verified reference model: ")
                            + displayed.Witness.ReferenceManagedFileName + ". "
                            + ModelDiscoverPolicy.VerifiedPairSpeedText(displayed.Speed, DateTimeOffset.UtcNow, StartItalian)),
                PrimaryButtonText = StartItalian ? "Rendi consigliato" : "Make recommended",
                CloseButtonText = StartItalian ? "Non ora" : "Not now",
                DefaultButton = ContentDialogButton.Close,
                XamlRoot = XamlRoot
            };

        private async Task PromoteCandidateAsync(string candidateKey, string managedFileName)
        {
            if (!IsLoaded || Visibility != Visibility.Visible || !_isAdvancedMode || _activeTab != ModelHubTab.Text
                || !CanReviewAdvancedPromotion(candidateKey) || _candidateUtilityCompareInFlight.Count > 0
                || _recommendationTransitionInFlight || _recommendationStatus is not { CanPromote: true } status
                || !_candidatePromotable.Contains(candidateKey)
                || !_candidateUtilityPairTargets.TryGetValue(candidateKey, out var reviewed)
                || reviewed.Target.LocalFile.FileName != managedFileName || CaptureUtilityPairReview(candidateKey) != reviewed
                || !OwnsReviewedPairPeer(reviewed.Peer)
                || !_advancedPairPromotions.TryGetValue(candidateKey, out var displayed)
                || displayed.CreateRequest(reviewed, status, DateTimeOffset.UtcNow) is null) return;
            long comparisonScope = _candidateUtilityStateVersion;
            object reviewVisit = _measuredShortlistVisit.Capture();
            var confirm = BuildAdvancedPromotionConfirmation(displayed);
            if (!await ConfirmRecommendationTransitionAsync(confirm)
                || !IsLoaded || Visibility != Visibility.Visible || !_isAdvancedMode
                || !_measuredShortlistVisit.Owns(reviewVisit, _activeTab == ModelHubTab.Text)
                || !CanReviewAdvancedPromotion(candidateKey) || _candidateUtilityCompareInFlight.Count > 0
                || comparisonScope != _candidateUtilityStateVersion || !_candidatePromotable.Contains(candidateKey)
                || !_candidateUtilityPairTargets.TryGetValue(candidateKey, out var current)
                || current != reviewed || CaptureUtilityPairReview(candidateKey) != reviewed
                || _recommendationStatus != status || !OwnsReviewedPairPeer(reviewed.Peer)
                || !_advancedPairPromotions.TryGetValue(candidateKey, out var currentProof)
                || !ReferenceEquals(currentProof, displayed)) return;
            DateTimeOffset dispatchAt = DateTimeOffset.UtcNow;
            if (displayed.CreateRequest(current, status, dispatchAt) is not { } exact)
            {
                _advancedPairPromotions.Remove(candidateKey);
                _candidatePromotable.Remove(candidateKey);
                _candidateUtilityResultMessages[candidateKey] = StartItalian
                    ? "Confronto scaduto. Ripeti il confronto prima di adottare il modello."
                    : "Comparison expired. Compare again before adopting the model.";
                RenderCandidates();
                return;
            }
            var expectedStored = new ReviewedProofStoredObservationRequest(exact.ExpectedGeneration, exact.CandidateKey,
                exact.ManagedFileName, exact.Challenger, exact.Comparison, dispatchAt);
            await RunRecommendationTransitionAsync(candidateKey, status.Generation,
                () => ModelDownloadClient.Current.PromoteReviewedProofAsync(exact, reviewed.Peer, CancellationToken.None),
                reviewedCore: reviewed.Peer, advancedExpectedProof: expectedStored);
        }

        private async Task RollbackRecommendationAsync(RecommendationRollbackReview reviewed)
        {
            if (!IsLoaded || Visibility != Visibility.Visible || !_isAdvancedMode || _activeTab != ModelHubTab.Text
                || _recommendationTransitionInFlight || _candidateUtilityCompareInFlight.Count > 0
                || RecommendationRollbackReview.Capture(_recommendationStatus) != reviewed) return;
#if DEBUG
            if (ReferenceEquals(_recommendationStatus, _debugRollbackStatus))
            {
                // Native UI fixture only: show the existing dialog without
                // ever allowing it to attest or dispatch a real rollback.
                await ConfirmRecommendationTransitionAsync(BuildRollbackConfirmation(reviewed));
                return;
            }
#endif
            long scope = _candidateUtilityStateVersion;
            object reviewVisit = _measuredShortlistVisit.Capture();
            bool IsCurrentReview() => IsLoaded && Visibility == Visibility.Visible && _isAdvancedMode
                && _measuredShortlistVisit.Owns(reviewVisit, _activeTab == ModelHubTab.Text)
                && _candidateUtilityCompareInFlight.Count == 0 && scope == _candidateUtilityStateVersion
                && RecommendationRollbackReview.Capture(_recommendationStatus) == reviewed;

            void ShowReviewUnavailable()
            {
                if (!IsCurrentReview()) return;
                _recommendationRollbackMessage = StartItalian
                    ? "Il Core o la raccomandazione precedente non sono stati confermati. Aggiorna Model Hub e riprova."
                    : "The Core or previous recommendation could not be confirmed. Refresh Model Hub and try again.";
                RenderCandidates();
            }

            // The general status can render a button, but only an attested
            // read of its exact target can show a dialog for this local Core.
            if (PaRuXServerController.TryReadReviewedCoreIdentity() is not { } reviewedCore)
            {
                ShowReviewUnavailable();
                return;
            }
            CandidateRecommendationStatusResponse attested;
            bool confirmed;
            _recommendationTransitionInFlight = true;
            try
            {
                attested = await ModelDownloadClient.Current.ReadReviewedCandidateRecommendationStatusAsync(
                    reviewedCore, CancellationToken.None);
                confirmed = reviewed.MatchesAttestedStatus(attested, reviewedCore,
                    PaRuXServerController.TryReadReviewedCoreIdentity());
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            { confirmed = false; }
            finally { _recommendationTransitionInFlight = false; }

            if (!IsCurrentReview()) return;
            if (!confirmed)
            {
                ShowReviewUnavailable();
                return;
            }

            ContentDialog confirm = BuildRollbackConfirmation(reviewed);
            if (!await ConfirmRecommendationTransitionAsync(confirm)) return;
            if (!IsCurrentReview()) return;
            if (PaRuXServerController.TryReadReviewedCoreIdentity() != reviewedCore)
            {
                ShowReviewUnavailable();
                return;
            }
            _recommendationRollbackMessage = null;
            await RunRecommendationTransitionAsync(reviewed.ActiveCandidateKey, reviewed.Generation,
                () => ModelDownloadClient.Current.RollbackCandidateRecommendationAsync(
                    RollbackCandidateRecommendationRequest.ForReviewedPrevious(reviewed.Generation, reviewed.Previous),
                    reviewedCore, CancellationToken.None), showRollbackResult: true, reviewedCore: reviewedCore);
        }

        private ContentDialog BuildRollbackConfirmation(RecommendationRollbackReview reviewed)
        {
            string description = reviewed.Describe(StartItalian);
            return new ContentDialog
            {
                Title = StartItalian ? "Tornare alla raccomandazione precedente?" : "Go back to the previous recommendation?",
                Content = new TextBlock
                {
                    Text = description + "\n\n" + (StartItalian
                        ? "Core ricontrolla i file e le impostazioni prima di caricare il modello. Le tue scelte personali non cambiano."
                        : "Core checks the files and settings again before loading the model. Your own model choices are not changed."),
                    TextWrapping = TextWrapping.Wrap
                },
                PrimaryButtonText = StartItalian ? "Torna indietro" : "Go back",
                CloseButtonText = StartItalian ? "Mantieni corrente" : "Keep current",
                DefaultButton = ContentDialogButton.Close,
                XamlRoot = XamlRoot
            };
        }

        private string DescribeWithdrawalBlock(string reason) => (StartItalian, reason) switch
        {
            (true, "withdraw_auto_enabled") => "Per rimuovere la raccomandazione, disattiva prima la promozione automatica nelle impostazioni di Model Hub.",
            (true, "withdraw_policy_unavailable") => "Impossibile verificare l’impostazione di promozione automatica. Controllala nelle impostazioni di Model Hub e riprova.",
            (true, "stale_generation") => "La raccomandazione è cambiata. Aggiorna e riprova.",
            (true, "no_current_recommendation") => "Non c’è una raccomandazione attiva da rimuovere.",
            (true, "transition_in_progress") => "È in corso un’altra modifica della raccomandazione. Attendi e riprova.",
            (true, "consent_required") => "Conferma la rimozione prima di proseguire.",
            (true, "store_unreadable") => "Impossibile leggere o aggiornare la raccomandazione salvata.",
            _ => CandidateReasonText.Explain(reason)
        };

        private async Task WithdrawRecommendationAsync(RecommendationWithdrawalReview reviewed)
        {
            long scope = _candidateUtilityStateVersion;
            object visit = _measuredShortlistVisit.Capture();
            bool IsCurrentReview() => IsLoaded && Visibility == Visibility.Visible && _isAdvancedMode
                && _measuredShortlistVisit.Owns(visit, _activeTab == ModelHubTab.Text)
                && _candidateUtilityCompareInFlight.Count == 0 && scope == _candidateUtilityStateVersion
                && RecommendationWithdrawalReview.Capture(_recommendationStatus) == reviewed;

            if (_recommendationTransitionInFlight || !IsCurrentReview()) return;
            void ShowUnavailable()
            {
                if (!IsCurrentReview()) return;
                _recommendationWithdrawalMessage = StartItalian
                    ? "Il Core o la raccomandazione attiva non sono stati confermati. Aggiorna Model Hub e riprova."
                    : "The Core or active recommendation could not be confirmed. Refresh Model Hub and try again.";
                RenderCandidates();
            }

            if (PaRuXServerController.TryReadReviewedCoreIdentity() is not { } reviewedCore)
            {
                ShowUnavailable();
                return;
            }
            bool confirmed;
            _recommendationTransitionInFlight = true;
            try
            {
                CandidateRecommendationStatusResponse attested =
                    await ModelDownloadClient.Current.ReadReviewedCandidateRecommendationStatusAsync(reviewedCore, CancellationToken.None);
                confirmed = reviewed.MatchesAttestedStatus(attested, reviewedCore, PaRuXServerController.TryReadReviewedCoreIdentity());
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            { confirmed = false; }
            finally { _recommendationTransitionInFlight = false; }

            if (!IsCurrentReview()) return;
            if (!confirmed)
            {
                ShowUnavailable();
                return;
            }
            var confirm = new ContentDialog
            {
                Title = StartItalian ? "Smettere di usare la raccomandazione?" : "Stop using the recommendation?",
                Content = new TextBlock
                {
                    Text = reviewed.ManagedFileName + "\n" + (StartItalian ? "Revisione: " : "Revision: ")
                        + reviewed.Revision + "\n\n" + (reviewed.Historical
                        ? (StartItalian ? "Questa raccomandazione storica è già esclusa dalla selezione. La rimozione non ferma il modello in esecuzione."
                            : "This historical recommendation is already excluded from routing. Removing it does not stop the running model.")
                        : StartItalian
                        ? "Le prossime chat Standard / Bilanciato in modalità automatica torneranno alla selezione ordinaria. Il modello in esecuzione non viene fermato e le tue scelte non cambiano. L’opzione per tornare alla raccomandazione precedente non ripristinerà questa scelta."
                        : "Future Standard / Balanced chats in Automatic mode return to ordinary model selection. This will not stop the running model or change your choices. This recommendation will no longer be available through rollback."),
                    TextWrapping = TextWrapping.Wrap
                },
                PrimaryButtonText = StartItalian ? "Rimuovi raccomandazione" : "Remove recommendation",
                CloseButtonText = StartItalian ? "Mantieni" : "Keep recommendation",
                DefaultButton = ContentDialogButton.Close,
                XamlRoot = XamlRoot
            };
            if (!await ConfirmRecommendationTransitionAsync(confirm) || !IsCurrentReview()) return;
            if (PaRuXServerController.TryReadReviewedCoreIdentity() != reviewedCore)
            {
                ShowUnavailable();
                return;
            }
            _recommendationWithdrawalMessage = null;
            await RunRecommendationTransitionAsync(null, reviewed.Generation,
                () => ModelDownloadClient.Current.WithdrawCandidateRecommendationAsync(
                    new WithdrawCandidateRecommendationRequest(reviewed.Generation, true), reviewedCore, CancellationToken.None),
                reviewedCore: reviewedCore, withdrawalVisitCurrent: () => _measuredShortlistVisit.Owns(visit, _activeTab == ModelHubTab.Text));
        }

        private async Task RunRecommendationTransitionAsync(string? candidateKey, long reviewedGeneration,
            Func<Task<CandidateRecommendationTransitionResponse>> send, bool showRollbackResult = false,
            WorkflowQueueIdentity? reviewedCore = null, Func<bool>? withdrawalVisitCurrent = null,
            ReviewedProofStoredObservationRequest? advancedExpectedProof = null)
        {
            object reviewVisit = _measuredShortlistVisit.Capture();
            bool OwnsAdvancedReview() => advancedExpectedProof is null || IsLoaded && Visibility == Visibility.Visible
                && _isAdvancedMode && _measuredShortlistVisit.Owns(reviewVisit, _activeTab == ModelHubTab.Text)
                && reviewedCore is not null && OwnsReviewedPairPeer(reviewedCore);
            _recommendationTransitionInFlight = true;
            RenderCandidates();
            long view = _candidateUtilityStateVersion;
            try
            {
                CandidateRecommendationTransitionResponse? receipt = null;
                try { receipt = await send(); }
                catch (Exception) { /* A missing reply does not say whether the transition committed. */ }

                CandidateRecommendationStatusResponse? observed = null;
                if (IsLoaded && view == _candidateUtilityStateVersion && withdrawalVisitCurrent?.Invoke() != false)
                {
                    try
                    {
                        if (reviewedCore is null) observed = await ModelDownloadClient.Current.ReadRunningCandidateRecommendationStatusAsync();
                        else if (advancedExpectedProof is not null) observed = await ModelDownloadClient.Current
                            .ReadSimpleManualAdoptionStatusAsync(reviewedCore, CancellationToken.None);
                        else observed = await ModelDownloadClient.Current.ReadReviewedCandidateRecommendationStatusAsync(reviewedCore, CancellationToken.None);
                    }
                    catch (Exception) { /* Passive status may also be unavailable. */ }
                }

                if (!IsLoaded || view != _candidateUtilityStateVersion || withdrawalVisitCurrent?.Invoke() == false) return;
                bool ReviewCoreStillOwned() => reviewedCore is null || (showRollbackResult || candidateKey is null
                    ? PaRuXServerController.TryReadReviewedCoreIdentity() == reviewedCore
                    : OwnsReviewedPairPeer(reviewedCore));
                if (reviewedCore is not null && !ReviewCoreStillOwned())
                {
                    // An old peer may have accepted the request. Do not retry
                    // or use any old receipt to report current recommendation.
                    receipt = null;
                    observed = null;
                }
                if (!OwnsAdvancedReview()) return;
                if (advancedExpectedProof is { } expected && receipt?.Outcome == "Committed")
                {
                    bool exactStored = false;
                    try
                    {
                        if (observed is { State: "Active" } && observed.Generation == receipt.Generation
                            && observed.ActiveCandidateKey == expected.CandidateKey
                            && observed.ActiveManagedFileName == expected.ManagedFileName
                            && observed.ActiveRevision == expected.Challenger.Revision
                            && observed.ExactReadbackProtocol == CandidateRecommendationStatusResponse.ExactReadbackProtocolV1
                            && observed.ActivePublisherPin == new CandidateUtilityReviewedPublisherPin(
                                expected.Challenger.Sha256, expected.Challenger.SizeBytes)
                            && expected.IsFreshAt(DateTimeOffset.UtcNow))
                            exactStored = await ModelDownloadClient.Current.ReadPreviouslyConfirmedStoredRecommendationAsync(
                                reviewedCore!, expected, CancellationToken.None);
                    }
                    catch (Exception) { }
                    if (!IsLoaded || view != _candidateUtilityStateVersion || !OwnsAdvancedReview()) return;
                    if (!exactStored || !expected.IsFreshAt(DateTimeOffset.UtcNow)) receipt = null;
                }
                _recommendationStatus = observed;
                bool withdrawal = candidateKey is null;
                bool expiredProof = advancedExpectedProof is not null
                    && receipt is { Outcome: "Refused", RuntimeRestored: null,
                        ReasonCode: "promotion_reviewed_proof_changed" or "promotion_reviewed_proof_unavailable" }
                    && receipt.Generation == reviewedGeneration;
                string message = expiredProof
                    ? StartItalian
                        ? "Core non ha confermato il confronto esaminato. Ripeti il confronto; non è stato adottato alcun modello."
                        : "Core could not confirm the reviewed comparison. Compare again; no model was adopted."
                    : RecommendationTransitionNotice.Build(receipt, observed, reviewedGeneration,
                        withdrawal, StartItalian, DescribeWithdrawalBlock);
                if (candidateKey is null) _recommendationWithdrawalMessage = message;
                else if (showRollbackResult) _recommendationRollbackMessage = message;
                else
                {
                    _candidateUtilityPairTargets.Remove(candidateKey);
                    _advancedPairPromotions.Remove(candidateKey);
                    _candidateMeasuredShortlistScopes.Remove(candidateKey);
                    _candidateMeasuredShortlistMessages.Remove(candidateKey);
                    _candidateUtilityResultMessages[candidateKey] = message;
                }
                _candidatePromotable.Clear();
                _advancedPairPromotions.Clear();
            }
            finally
            {
                _recommendationTransitionInFlight = false;
                if (IsLoaded) RenderCandidates();
            }
        }

        private async Task IgnoreCandidateAsync(string candidateKey)
        {
            if (!IsSafeCandidateKey(candidateKey) || _candidateIgnoreInFlight.Count > 0
                || _candidateNoticeDecisionInFlight.Contains(candidateKey)
                || _discoveryCatalog?.Candidates.Any(candidate => candidate.Key == candidateKey
                    && candidate.Lifecycle == "Candidate" && candidate.Disposition == "active") != true)
                return;

            InvalidatePendingRefresh();
            _refreshCts?.Dispose();
            var requestCts = new CancellationTokenSource();
            _refreshCts = requestCts;
            CancellationToken ct = requestCts.Token;
            int generation = _refreshGeneration;
            _candidateIgnoreInFlight.Add(candidateKey);
            _candidateIgnoreResultMessages.Remove(candidateKey);
            _candidateIgnoreResultMessages[candidateKey] = StartItalian
                ? "Invio della decisione esplicita di esclusione a PaRuX Core…"
                : "Sending the explicit ignore decision to PaRuX Core…";
            string? completionStatus = null;
            RenderCandidates();

            try
            {
                ModelDiscoveryCatalog authoritativeCatalog;
#if DEBUG
                if (IsCandidateIgnoreFixtureKey(candidateKey))
                {
                    if (string.Equals(Environment.GetEnvironmentVariable("PARUX_UI_TEST_CANDIDATE_IGNORE_FAILURE"), "1", StringComparison.Ordinal))
                        throw new InvalidOperationException("Synthetic Candidate ignore failure.");

                    if (string.Equals(Environment.GetEnvironmentVariable("PARUX_UI_TEST_CANDIDATE_IGNORE_UNCONFIRMED"), "1", StringComparison.Ordinal))
                    {
                        authoritativeCatalog = new ModelDiscoveryCatalog
                        {
                            SchemaVersion = _discoveryCatalog!.SchemaVersion
                        };
                    }
                    else
                    {
                        ModelDiscoveryCandidate fixture = _discoveryCatalog!.Candidates.Single(candidate => candidate.Key == candidateKey);
                        fixture.Disposition = "ignored";
                        fixture.IgnoredUtc = DateTime.UtcNow;
                        fixture.NoticePending = false;
                        fixture.NoticeDeferredUntilUtc = null;
                        _candidateIgnoreFixtureIgnored.Add(candidateKey);
                        authoritativeCatalog = _discoveryCatalog;
                    }
                }
                else
#endif
                {
                    await ModelDownloadClient.Current.IgnoreCandidateAsync(candidateKey, ct);
                    authoritativeCatalog = await ModelDownloadClient.Current.GetDiscoveryCatalogAsync(ct);
                }

                if (generation != _refreshGeneration || ct.IsCancellationRequested) return;
                bool confirmedIgnored = authoritativeCatalog.Candidates.Any(candidate =>
                    candidate.Key == candidateKey && candidate.Lifecycle == "Candidate" && candidate.Disposition == "ignored");
                if (confirmedIgnored)
                {
                    _discoveryCatalog = authoritativeCatalog;
                    _candidateIgnoreResultMessages.Remove(candidateKey);
                    completionStatus = StartItalian
                        ? "Candidato ignorato e nascosto dall'elenco attivo. I file del modello e le evidenze di valutazione esistenti non sono stati eliminati."
                        : "Candidate ignored and hidden from the active list. Existing model files and evaluation evidence were not deleted.";
                    _status.Text = completionStatus;
                }
                else
                {
                    _candidateIgnoreResultMessages[candidateKey] = StartItalian
                        ? "PaRuX Core non ha confermato la disposizione ignorata. Questo candidato rimane visibile; riprovare è sicuro."
                        : "PaRuX Core did not confirm the ignored disposition. This Candidate remains visible; retry is safe.";
                    _status.Text = StartItalian
                        ? "L'esclusione del candidato non è stata confermata; il candidato attivo rimane disponibile."
                        : "Candidate ignore was not confirmed; the active Candidate remains available.";
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            catch (Exception ex)
            {
                if (generation == _refreshGeneration)
                {
                    _candidateIgnoreResultMessages[candidateKey] = (StartItalian ? "Esclusione non riuscita: " : "Ignore failed: ") + LimitDisplay(ex.Message, 120)
                        + (StartItalian ? ". Il candidato rimane visibile; riprovare questa azione idempotente è sicuro." : ". The Candidate remains visible; retrying this idempotent action is safe.");
                    _status.Text = StartItalian
                        ? "Esclusione del candidato non riuscita. Il candidato rimane disponibile; nessun file o evidenza è stata eliminata."
                        : "Candidate ignore failed. The Candidate remains available; no file or evidence was deleted.";
                }
            }
            finally
            {
                _candidateIgnoreInFlight.Remove(candidateKey);
                if (ReferenceEquals(_refreshCts, requestCts))
                {
                    requestCts.Dispose();
                    _refreshCts = null;
                }
                RenderCandidates();
                if (_refreshAfterCandidateIgnore)
                {
                    _refreshAfterCandidateIgnore = false;
                    Task refreshTask = RefreshAllAsync();
                    int refreshGeneration = _refreshGeneration;
                    await refreshTask;
                    if (completionStatus != null && refreshGeneration == _refreshGeneration)
                        _status.Text = completionStatus;
                }
            }
        }

#if DEBUG
        private static CandidateUtilityPolicyCalibrationContext CreateCandidateUtilityCalibrationContextFixture()
        {
            CandidateEvaluationEnvironment quality = new()
            {
                HardwareFingerprint = "sha256:ui-test-hardware",
                RuntimeFingerprint = "ui-test-runtime:build-1",
                BinaryFingerprint = "sha256:" + new string('a', 64),
                ConfigurationFingerprint = "sha256:" + new string('b', 64),
                WorkloadFingerprint = "ui-test-quality-workload"
            };
            CandidateEvaluationEnvironment performance = new()
            {
                HardwareFingerprint = quality.HardwareFingerprint,
                RuntimeFingerprint = quality.RuntimeFingerprint,
                BinaryFingerprint = quality.BinaryFingerprint,
                ConfigurationFingerprint = quality.ConfigurationFingerprint,
                WorkloadFingerprint = "ui-test-performance-workload"
            };
            return new CandidateUtilityPolicyCalibrationContext(
                "ui-test-context-fingerprint",
                Capability: "chat.instruction_following.smoke",
                QualitySuiteId: "ui-test-suite",
                QualitySuiteVersion: 1,
                QualityProfileId: "ui-test-profile",
                QualityProfileVersion: 1,
                QualityProfileSha256: new string('c', 64),
                PerformanceWorkloadId: "ui-test-performance-workload",
                PerformanceWorkloadVersion: 1,
                PerformanceWorkloadSha256: new string('d', 64),
                QualityEnvironment: quality,
                PerformanceEnvironment: performance,
                MaximumQualityRunCount: 127,
                MaximumMarginBasisPoints: 10000);
        }

        private void SimulateCandidateUtilityPolicyReadyFixture()
        {
            // Synthetic, in-memory UI state only. It is never saved or used as calibration evidence.
            _candidateUtilityPolicy = new CandidateUtilityPolicyStatus(
                Configured: true,
                Readiness: "WellFormed",
                ReasonCode: "ui_test_fixture",
                Policy: new CandidateUtilityPolicyDefinition
                {
                    SchemaVersion = CandidateUtilityPolicyDefinition.CurrentSchemaVersion,
                    PolicyId = "ui-test-only",
                    Capability = CandidateEvaluationScope.ChatInstructionFollowingCapability,
                    QualitySuiteId = CandidateEvaluationScope.ChatInstructionFollowingSuiteId,
                    QualitySuiteVersion = CandidateEvaluationScope.ChatInstructionFollowingSuiteVersion,
                    QualityEvidenceProfileId = "ui-test-only-profile",
                    QualityEvidenceProfileVersion = 1,
                    QualityEvidenceProfileSha256 = new string('a', 64),
                    PerformanceWorkloadId = CandidateEvaluationScope.ChatInstructionFollowingPerformanceWorkloadId,
                    PerformanceWorkloadVersion = CandidateEvaluationScope.ChatInstructionFollowingPerformanceWorkloadVersion,
                    HardwareFingerprint = new string('b', 64),
                    RuntimeFingerprint = new string('c', 64),
                    BinaryFingerprint = new string('d', 64),
                    ConfigurationFingerprint = new string('e', 64),
                    MinimumQualityPassRateBasisPoints = 10000,
                    MinimumQualityReliabilityBasisPoints = 10000,
                    QualityReliabilityEstimatorId = CandidateQualityReliabilityEstimator.FreshProcessSuitePassRateV1,
                    MinimumQualityRunCount = 5,
                    PerformanceMetricId = CandidatePerformanceMetric.DecodeTokensPerSecondId,
                    PerformanceMetricUnit = CandidatePerformanceMetric.TokensPerSecondUnit,
                    HigherPerformanceMetricIsBetter = true,
                    MinimumUtilityMarginBasisPoints = 100
                });
            _candidateUtilityPolicyUnavailable = false;
            RenderCandidateUtilityPolicyStatus();
            RenderCandidates();
            _status.Text = "UI fixture only: explicit policy readiness is synthetic; no comparison or model action occurred.";
        }

        private void SimulateCandidateUtilityComparisonInFlightFixture()
        {
            string candidateKey = new string('a', 64);
            _candidateUtilityCompareInFlight[candidateKey] = ++_candidateUtilityRequestId;
            RenderCandidates();
            _status.Text = "UI fixture only: Candidate evidence comparison is marked in progress; no Core request or model action occurred.";
        }
#endif

        private ManagedModelInfo? FindMatchingManagedCandidate(ModelDiscoveryCandidate candidate, string managedFileName)
        {
            return _managedModels.FirstOrDefault(model =>
            {
                ModelDownloadProvenance? provenance = model.Provenance;
                return provenance != null
                    && string.Equals(model.FileName, managedFileName, StringComparison.Ordinal)
                    && model.SizeBytes > 0
                    && provenance.SizeBytes == model.SizeBytes
                    && string.Equals(candidate.RepoId, provenance.RepoId, StringComparison.Ordinal)
                    && string.Equals(candidate.Revision, provenance.Revision, StringComparison.Ordinal)
                    && string.Equals(candidate.RepoFilePath, provenance.RepoFilePath, StringComparison.Ordinal)
                    && string.Equals(candidate.PinnedUrl, provenance.PinnedSourceUrl, StringComparison.Ordinal)
                    && IsSha256(provenance.ComputedSha256);
            });
        }

        private static string? CandidateManagedFileName(ModelDiscoveryCandidate candidate)
        {
            string path = candidate.RepoFilePath;
            if (string.IsNullOrWhiteSpace(path) || path.Contains('\\') || path.StartsWith('/') || path.EndsWith('/'))
                return null;
            string[] segments = path.Split('/');
            if (segments.Any(segment => string.IsNullOrWhiteSpace(segment) || segment is "." or ".."))
                return null;
            string fileName = segments[^1];
            return fileName.IndexOfAny(System.IO.Path.GetInvalidFileNameChars()) < 0 ? fileName : null;
        }

        private static bool IsCandidatePinnedSourceValid(ModelDiscoveryCandidate candidate, string managedFileName)
        {
            if (candidate.Provider != "huggingface" || candidate.ProviderAdapterVersion != 1
                || candidate.Lifecycle != "Candidate" || candidate.Disposition != "active"
                || candidate.IntegrityStatus != "unverified" || !IsSafeCandidateKey(candidate.Key)
                || ModelRevisionIdentity.Normalize(candidate.Revision) is not { } revision
                || !string.Equals(revision, candidate.Revision, StringComparison.Ordinal)
                || !ModelHubSplitSetPresentation.IsSafePublisherRepoId(candidate.RepoId)
                || !ModelHubSplitSetPresentation.IsSafePublisherRepoFilePath(candidate.RepoFilePath)
                || !string.Equals(Path.GetFileName(candidate.RepoFilePath), managedFileName, StringComparison.Ordinal)
                || !candidate.RepoFilePath.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase))
                return false;

            string escapedPath = string.Join('/', candidate.RepoFilePath.Split('/').Select(Uri.EscapeDataString));
            string expectedUrl = "https://huggingface.co/" + candidate.RepoId + "/resolve/"
                + revision + "/" + escapedPath;
            return string.Equals(candidate.PinnedUrl, expectedUrl, StringComparison.Ordinal);
        }

        private static bool IsSafeCandidateKey(string key) => key.Length == 64
            && key.All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f');

        private static bool IsSha256(string? value) => value is { Length: 64 }
            && value.All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f' or >= 'A' and <= 'F');

        private static string LimitDisplay(string? value, int maximumLength)
        {
            if (string.IsNullOrWhiteSpace(value)) return "unknown";
            string normalized = value.Trim();
            return normalized.Length <= maximumLength ? normalized : normalized[..maximumLength] + "…";
        }

        private async Task DownloadCandidateAsync(ModelDiscoveryCandidate selectedCandidate,
            (ModelSuggestionFile File, WorkflowQueueIdentity Peer, Func<bool> Current)? suggestion = null,
            Button? cardSource = null)
        {
            if ((suggestion is null && cardSource is null) || (suggestion is { } suggested && !suggested.Current())
                || XamlRoot is not { } root) return;
            if (_candidateUtilityCompareInFlight.Count > 0 || IsCandidateEvaluationFileMutationBlocked(selectedCandidate.Key))
            {
                _status.Text = T("Candidate file changes are blocked while a comparison or evaluation may be active.",
                    "Le modifiche ai file dei candidati sono bloccate mentre un confronto o una valutazione può essere in corso.");
                return;
            }

            var peer = suggestion?.Peer ?? TryGetShortlistInventoryPeer();
            bool fixture = false;
#if DEBUG
            fixture = IsCandidateStagingFixtureKey(selectedCandidate.Key);
            _candidateStagingFixtureTransferAccepted = false;
#endif
            int generation = _refreshGeneration;
            long cardEpoch = _preparedEvidenceCardsEpoch;
            object visit = _measuredShortlistVisit.Capture();
            bool Owns() => IsLoaded && Visibility == Visibility.Visible && _isAdvancedMode && !CorporateMode.IsActive
                && _measuredShortlistVisit.Owns(visit, _activeTab == ModelHubTab.Text)
                && ReferenceEquals(root, XamlRoot) && _refreshGeneration == generation
                && (cardSource is null || (cardEpoch == _preparedEvidenceCardsEpoch && cardSource.IsLoaded
                    && ReferenceEquals(root, cardSource.XamlRoot)));
            bool OwnsCore() => fixture || (peer is not null && TryGetShortlistInventoryPeer() == peer
                && PaRuXServerController.TryReadReviewedCoreIdentity() == peer);

            ReviewedCandidateCardTransfer? Capture() =>
                CandidateManagedFileName(selectedCandidate) is { } name && IsCandidatePinnedSourceValid(selectedCandidate, name)
                    ? ReviewedCandidateCardTransfer.Capture(_discoveryCatalog, selectedCandidate, name, DateTime.UtcNow) : null;

            string notStarted = T("The exact file or reviewed Core is no longer available. Refresh Model Hub; no download was started.",
                "Il file esatto o il Core esaminato non è più disponibile. Aggiorna il Centro modelli; nessun download avviato.");
            string unconfirmed = T("Core did not confirm the exact download. Check Downloads or refresh Model Hub before retrying.",
                "Core non ha confermato il download esatto. Controlla Download o aggiorna il Centro modelli prima di riprovare.");
            if (!Owns() || !OwnsCore() || _catalogStale || _refreshBusy
                || Capture() is not { } frozen || (suggestion is { } exact && frozen.File != exact.File)
                || _candidateDownloadUnknown.Contains(frozen.Key))
            {
                if (Owns()) _status.Text = notStarted;
                return;
            }
            if (!_candidateDownloadInFlight.Add(frozen.Key)) return;

            InvalidateCandidateUtilityComparisons();
            if (cardSource is not null) cardSource.IsEnabled = false;
            else RenderCandidates(); // The suggestion lives in its separate surface.
            long scope = _candidateUtilityStateVersion;
            bool Current() => Owns() && OwnsCore() && !_catalogStale && !_refreshBusy && !GamingManager.Current.IsActive
                && scope == _candidateUtilityStateVersion && _candidateUtilityCompareInFlight.Count == 0
                && (suggestion is not { } source || source.Current())
                && !IsCandidateEvaluationFileMutationBlocked(frozen.Key) && !_candidateDownloadUnknown.Contains(frozen.Key)
                && !_downloadJobs.Any(job => IsActive(job) && string.Equals(job.FileName, frozen.ManagedFileName,
                    StringComparison.OrdinalIgnoreCase)) && Capture() == frozen;

            bool dispatched = false, declinedBeforeSend = false;
            ModelDownloadStatus? receipt = null;
            void Unconfirmed()
            {
                if (dispatched) _candidateDownloadUnknown.Add(frozen.Key);
                if (Owns()) _status.Text = dispatched ? unconfirmed : notStarted;
            }

            try
            {
                if (!Current()) { Unconfirmed(); return; }
                ModelLicenseConsentPolicy.Decision license = ModelLicenseConsentPolicy.Evaluate(frozen.File.PublisherLicense,
                    metadataRetrieved: true, metadataObservedUtc: frozen.File.ObservedUtc);
                bool confirmed = await ModelLicenseConsentPrompt.ConfirmAndStartAtRevisionAsync(
                    root, frozen.RepoId, frozen.ManagedFileName, license, frozen.File.Revision,
                    async (revision, evidence) =>
                    {
                        if (revision != frozen.File.Revision || !Current()) { declinedBeforeSend = true; return; }
#if DEBUG
                        if (fixture)
                        {
                            StageCandidateFixtureInMemory(selectedCandidate, frozen.ManagedFileName, evidence);
                            _candidateStagingFixtureTransferAccepted = true;
                            return;
                        }
#endif
                        _status.Text = T("Starting reviewed Candidate download…", "Avvio del download del candidato esaminato…");
                        UpdateActivityBarVisibility();
                        if (!Current()) { declinedBeforeSend = true; return; }
                        dispatched = true;
                        receipt = await ModelDownloadClient.Current.StartReviewedCandidateDownloadAsync(
                            frozen.Key, evidence, frozen.File.Pin, peer!, CancellationToken.None);
                    }, exactPublisher: cardSource is not null ? frozen.File.Pin : null);

                if (declinedBeforeSend || !Current()) { Unconfirmed(); return; }
                if (!confirmed)
                {
                    _status.Text = T("Candidate download cancelled. No transfer was started.",
                        "Download del candidato annullato. Nessun trasferimento avviato.");
                    return;
                }
#if DEBUG
                if (_candidateStagingFixtureTransferAccepted)
                {
                    _status.Text = "UI fixture staged a synthetic managed Candidate after consent. No network transfer or model execution occurred.";
                    return;
                }
#endif
                if (frozen.ReadReceipt(receipt) is not { } state)
                { Unconfirmed(); return; }

                _downloadJobs = _downloadJobs.Where(job => job.Id != receipt!.Id).Append(receipt!).ToList();
                RenderDownloads(_downloadJobs);
                UpdateDownloadPolling(_downloadJobs);
                _status.Text = state switch
                {
                    "completed" => T("The exact candidate file is already complete and verified.", "Il file esatto è già completo e verificato."),
                    "failed" or "cancelled" => T("The exact download did not start or did not complete. See Downloads.", "Il download esatto non è partito o non è terminato. Controlla Download."),
                    _ => T("Core confirmed this exact transfer. See Downloads for its current status.", "Core ha confermato questo trasferimento esatto. Controlla Download per lo stato.")
                };
            }
            catch (Exception) { Unconfirmed(); }
            finally
            {
                _candidateDownloadInFlight.Remove(frozen.Key);
                if (Owns()) RenderCandidates();
            }
        }

        private GeneralChatCandidateReview? CurrentGeneralChatCandidateReview(string candidateKey, string managedFileName)
        {
            if (_catalogStale || _discoveryCatalog is null
                || _candidateDownloadInFlight.Contains(candidateKey) || _candidateDownloadUnknown.Contains(candidateKey)
                || _downloadJobs.Any(job => IsActive(job)
                    && string.Equals(job.FileName, managedFileName, StringComparison.OrdinalIgnoreCase)))
                return null;

            return ModelDiscoverPolicy.BindGeneralChatReview(candidateKey, managedFileName,
                _discoveryCatalog.Candidates, _managedModels);
        }

        private async Task StartCandidateEvaluationAsync(
            ModelDiscoveryCandidate candidate, string managedFileName, bool acknowledgeNoticeOnStart = false)
        {
            if (_candidateUtilityCompareInFlight.Count > 0) return;
            if (_candidateEvaluationStartInFlight) return;
            if (_candidateDownloadInFlight.Contains(candidate.Key) || _candidateDownloadUnknown.Contains(candidate.Key)
                || _downloadJobs.Any(job => IsActive(job)
                    && string.Equals(job.FileName, managedFileName, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(job.Revision, candidate.Revision, StringComparison.OrdinalIgnoreCase)))
            {
                _status.Text = StartItalian
                    ? "La valutazione del candidato è bloccata durante il trasferimento o la riconciliazione del file bloccato."
                    : "Candidate evaluation is blocked while its pinned file is being transferred or reconciled.";
                RenderCandidates();
                return;
            }
            if (_candidateJobStatuses.Any(pair => IsCandidateJobActive(pair.Value)
                && !IsCandidateEvaluationFixtureKey(pair.Key)))
            {
                _status.Text = StartItalian
                    ? "Un'altra valutazione locale del candidato è già in esecuzione. Attendi che finisca prima di avviarne un'altra."
                    : "Another local Candidate evaluation is already running. Wait for it to finish before starting another.";
                return;
            }

            bool rejectCandidateEvaluationForLicenseEvidence = false;
#if DEBUG
            bool candidateEvaluationFixture = IsCandidateEvaluationFixtureKey(candidate.Key);
            rejectCandidateEvaluationForLicenseEvidence = candidateEvaluationFixture
                && string.Equals(
                    Environment.GetEnvironmentVariable("PARUX_UI_TEST_CANDIDATE_LICENSE_REJECTION"),
                    "metadata_changed", StringComparison.Ordinal);
            if (candidateEvaluationFixture && !rejectCandidateEvaluationForLicenseEvidence)
            {
                InvalidateCandidateUtilityComparisons();
                _candidateJobIds[candidate.Key] = "ui-test-candidate-job";
                _candidateJobStatuses[candidate.Key] = new CandidateEvaluationJobStatus
                {
                    JobId = "ui-test-candidate-job", CandidateKey = candidate.Key,
                    Status = "Running", Phase = "Quality"
                };
                _status.Text = "UI fixture: simulated evaluation started; no model was run.";
                if (acknowledgeNoticeOnStart)
                    await AcknowledgeCandidateNoticeAsync(candidate.Key);
                RenderCandidates();
                return;
            }
#endif

            long reviewScope = _candidateUtilityStateVersion;
            XamlRoot? reviewRoot = XamlRoot;
            GeneralChatCandidateReview? reviewed = CurrentGeneralChatCandidateReview(candidate.Key, managedFileName);
            string? qualityProfileId = rejectCandidateEvaluationForLicenseEvidence
                ? CandidateEvaluationScope.ChatInstructionFollowingQualityProfileId
                : await ChooseCandidateQualityProfileAsync(forPolicyConfiguration: false, reviewed: reviewed);
            if (qualityProfileId is null) return;

            if (qualityProfileId == CandidateEvaluationScope.GeneralChatQualityProfileId
                && (!IsLoaded || Visibility != Visibility.Visible || reviewRoot is null || !ReferenceEquals(XamlRoot, reviewRoot)
                    || reviewScope != _candidateUtilityStateVersion || _candidateEvaluationStartInFlight
                    || _candidateUtilityCompareInFlight.Count > 0 || _candidateIgnoreInFlight.Count > 0
                    || _candidateJobStatuses.Any(pair => IsCandidateJobActive(pair.Value)
                        && !IsCandidateEvaluationFixtureKey(pair.Key))
                    || (acknowledgeNoticeOnStart && _discoveryCatalog?.Candidates.Any(item =>
                        item.Key == candidate.Key && IsCandidateNoticePending(item, DateTime.UtcNow)) != true)
                    || !GeneralChatCandidateReview.Matches(reviewed, CurrentGeneralChatCandidateReview(candidate.Key, managedFileName))))
            {
                _status.Text = StartItalian
                    ? "Il file o il contesto della valutazione è cambiato. Riapri la verifica della chat generale. Nessuna valutazione avviata."
                    : "The file or evaluation context changed. Reopen General Chat review. No evaluation was started.";
                return;
            }

            InvalidateCandidateUtilityComparisons();
            _candidateEvaluationStartInFlight = true;
            DateTime attemptStartedUtc = DateTime.UtcNow;
            RenderCandidates();
            SetBusy(true, StartItalian ? "Avvio della valutazione locale del candidato…" : "Starting local Candidate evaluation…");
            try
            {
#if DEBUG
                if (rejectCandidateEvaluationForLicenseEvidence)
                    // Exercise the production UI rejection handler without starting Core or a model.
                    throw new CandidateEvaluationStartRejectedException("candidate_license_metadata_changed");
#endif
                CandidateEvaluationJobAccepted accepted =
                    await ModelDownloadClient.Current.StartCandidateEvaluationJobAsync(
                        candidate.Key, managedFileName, CancellationToken.None, qualityProfileId,
                        qualityProfileId == CandidateEvaluationScope.GeneralChatQualityProfileId && reviewed is not null
                            ? new CandidateEvaluationReviewedPublisherPin(reviewed.File.Revision, reviewed.File.Sha256,
                                reviewed.File.LocalFile.SizeBytes)
                            : null);
                if (!Guid.TryParseExact(accepted.JobId, "N", out _))
                {
                    _candidateJobIds.Remove(candidate.Key);
                    _candidateJobStatuses[candidate.Key] = new CandidateEvaluationJobStatus
                    {
                        CandidateKey = candidate.Key, Status = "unknown", Phase = "invalid_job_identity",
                        StartedUtc = attemptStartedUtc,
                        ErrorCode = "invalid_job_identity"
                    };
                    _status.Text = StartItalian
                        ? "La risposta di Core non contiene un'identità di processo utilizzabile. Controllo della cronologia conservata prima di consentire un nuovo tentativo manuale."
                        : "Core response did not contain a usable job identity. Checking retained history before allowing a manual retry.";
                    bool foundJob = await TryReconcileCandidateJobHistoryForStartAsync(candidate.Key);
                    if (foundJob)
                        _status.Text = StartItalian
                            ? "Core ha restituito un'identità di processo inutilizzabile, ma è stato trovato un processo recente corrispondente che verrà monitorato senza riprovare."
                            : "Core returned an unusable job identity, but a matching recent job was found and will be tracked without retrying.";
                    else
                        _status.Text = StartItalian
                            ? "La risposta di Core non contiene un'identità di processo utilizzabile; nessun processo recente corrispondente confermato. Lo stato rimane incerto; nessun nuovo tentativo automatico."
                            : "Core response did not contain a usable job identity; no matching recent job could be confirmed. Status remains uncertain; no automatic retry occurred.";
                    return;
                }
                _candidateJobIds[candidate.Key] = accepted.JobId;
                _candidateJobStatuses.Remove(candidate.Key);
                _candidateStatusRefreshFailures.Remove(candidate.Key);
                ApplyCandidateJobStatus(candidate.Key, new CandidateEvaluationJobStatus
                {
                    JobId = accepted.JobId, CandidateKey = candidate.Key,
                    Status = "Running", Phase = "Quality", StartedUtc = attemptStartedUtc
                });
                _status.Text = StartItalian
                    ? "Valutazione locale del candidato avviata. Non installa, consiglia, promuove o modifica l'instradamento."
                    : "Local Candidate evaluation started. It does not install, recommend, promote, or change routing.";
                if (acknowledgeNoticeOnStart)
                    await AcknowledgeCandidateNoticeAsync(candidate.Key);
                try { await RefreshCandidateEvaluationStatusAsync(candidate.Key, accepted.JobId); }
                catch (Exception)
                {
                    _candidateStatusRefreshFailures.Add(candidate.Key);
                    _status.Text = StartItalian
                        ? "Core ha accettato la valutazione, ma il suo stato attuale non ha potuto essere verificato. Viene mostrato l'ultimo stato noto e potrebbe essere obsoleto."
                        : "Core accepted the evaluation, but its current status could not be checked. The last known state is shown and may be stale.";
                }
            }
            catch (CandidateEvaluationStartRejectedException exception)
            {
                _candidateJobIds.Remove(candidate.Key);
                _candidateJobStatuses[candidate.Key] = new CandidateEvaluationJobStatus
                {
                    CandidateKey = candidate.Key, Status = "Unavailable", Phase = "preflight",
                    StartedUtc = attemptStartedUtc, CompletedUtc = DateTime.UtcNow,
                    ErrorCode = exception.ErrorCode
                };
                _status.Text = CandidateEvaluationStartRejectionMessage(exception.ErrorCode);
            }
            catch (Exception)
            {
                _candidateJobIds.Remove(candidate.Key);
                _candidateJobStatuses[candidate.Key] = new CandidateEvaluationJobStatus
                {
                    CandidateKey = candidate.Key, Status = "unknown", Phase = "start_unconfirmed",
                    StartedUtc = attemptStartedUtc,
                    ErrorCode = "start_unconfirmed"
                };
                _status.Text = StartItalian
                    ? "Core non ha confermato se la valutazione è stata avviata. Controllo della cronologia dei processi conservata prima di consentire un nuovo tentativo manuale."
                    : "Core did not confirm whether evaluation started. Checking retained job history before allowing a manual retry.";
                bool foundJob = await TryReconcileCandidateJobHistoryForStartAsync(candidate.Key);
                if (foundJob)
                    _status.Text = StartItalian
                        ? "La risposta di avvio è stata interrotta, ma è stato trovato un processo di valutazione recente corrispondente che verrà monitorato senza riprovare."
                        : "The start response was interrupted, but a matching recent evaluation job was found and will be tracked without retrying.";
                else
                    _status.Text = StartItalian
                        ? "Core non ha confermato se la valutazione è stata avviata. Nessun processo recente corrispondente confermato; lo stato rimane sconosciuto e nessun nuovo tentativo automatico."
                        : "Core did not confirm whether evaluation started. No matching recent job could be confirmed; status remains unknown and no automatic retry occurred.";
            }
            finally
            {
                _candidateEvaluationStartInFlight = false;
                RenderCandidates();
                SetBusy(false, _status.Text);
                UpdateCandidateEvaluationPolling();
            }
        }

        private async Task<string?> ChooseCandidateQualityProfileAsync(bool forPolicyConfiguration,
            GeneralChatCandidateReview? reviewed = null)
        {
            var content = new StackPanel { Spacing = 10 };
            content.Children.Add(new TextBlock
            {
                Text = forPolicyConfiguration
                    ? (StartItalian
                        ? "Scegli quale ambito di evidenza utilizzare per i criteri di confronto espliciti. I controlli rapidi sono solo per il confronto. La chat generale è limitata ad attività di testo standard × bilanciate e non stabilisce qualità di programmazione, altre modalità o eccellenza assoluta."
                        : "Choose which evidence scope to use for explicit comparison criteria. Quick checks are comparison-only. General chat is bounded to standard × balanced text tasks and does not establish coding, other modality or best-in-class quality.")
                    : (StartItalian
                        ? "Scegli l'ambito di valutazione da eseguire su questo modello locale. Un'esecuzione di qualificazione per la chat generale verifica 30 attività di testo standard × bilanciate riservate e avvia il runtime locale una volta. La promozione richiede almeno 5 esecuzioni distinte su nuovo processo; queste devono essere avviate singolarmente. Questo non stabilisce qualità di programmazione, altre modalità o eccellenza assoluta."
                        : "Choose the evaluation scope to run on this local model. A general-chat qualification run checks 30 held-out standard × balanced text tasks and starts the local runtime once. Promotion requires at least 5 separate fresh-process runs; those must be started individually. This does not establish coding, other modality or best-in-class quality."),
                TextWrapping = TextWrapping.Wrap
            });
            if (forPolicyConfiguration)
            {
                content.Children.Add(new TextBlock
                {
                    Text = StartItalian
                        ? "I criteri per la chat generale richiedono almeno il 90% di qualità attività, il 95% di affidabilità su nuovo processo e 5 esecuzioni distinte. Questa schermata configura solo i criteri; non avvia un modello."
                        : "General-chat criteria require at least 90% task quality, 95% fresh-process reliability and 5 distinct runs. This screen only configures criteria; it does not start a model.",
                    TextWrapping = TextWrapping.Wrap
                });
            }
            else
            {
                content.Children.Add(new TextBlock
                {
                    Text = reviewed is null
                        ? (StartItalian
                            ? "Per la chat generale serve un singolo file locale con dimensione e SHA-256 del publisher corrispondenti. Aggiorna il catalogo locale o verifica il file."
                            : "General Chat requires one local file matching its recorded publisher size and SHA-256. Refresh the local catalogue or verify the file.")
                        : (StartItalian ? "File verificato registrato: " : "Recorded verified file: ")
                            + reviewed.File.LocalFile.FileName + " · " + FormatObservedBytes(reviewed.File.LocalFile.SizeBytes)
                            + "\n" + (StartItalian ? "Revisione: " : "Revision: ") + reviewed.File.Revision
                            + "\nSHA-256: " + reviewed.File.Sha256,
                    IsTextSelectionEnabled = reviewed is not null,
                    TextWrapping = TextWrapping.Wrap
                });
            }
            var dialog = new ContentDialog
            {
                Title = forPolicyConfiguration
                    ? (StartItalian ? "Scegli l'ambito di evidenza del candidato" : "Choose Candidate evidence scope")
                    : (StartItalian ? "Scegli l'ambito di valutazione del candidato" : "Choose Candidate evaluation scope"),
                Content = content,
                PrimaryButtonText = StartItalian ? "Qualificazione chat generale (30 casi)" : "General chat qualification (30 cases)",
                IsPrimaryButtonEnabled = forPolicyConfiguration || reviewed is not null,
                SecondaryButtonText = StartItalian ? "Controlli rapidi (smoke test di 4 casi)" : "Quick checks (4-case smoke)",
                CloseButtonText = StartItalian ? "Annulla" : "Cancel",
                DefaultButton = ContentDialogButton.Close,
                XamlRoot = XamlRoot,
                MaxWidth = 640
            };
            AutomationProperties.SetAutomationId(dialog,
                forPolicyConfiguration ? "ModelHub_CandidateUtilityScope_Dialog" : "ModelHub_CandidateEvaluationScope_Dialog");
            string? diagnosticProfile = null;
            if (!forPolicyConfiguration)
            {
                AddDiagnostic(StartItalian ? "Diagnostica ragionamento (8 casi)" : "Reasoning diagnostic (8 cases)",
                    "ModelHub_CandidateEvaluationScope_ReasoningDiagnostic", CandidateEvaluationScope.ReasoningDiagnosticProfileId);
                AddDiagnostic(StartItalian ? "Diagnostica coding (8 casi)" : "Coding diagnostic (8 cases)",
                    "ModelHub_CandidateEvaluationScope_CodingDiagnostic", CandidateEvaluationScope.CodingDiagnosticProfileId);
                AddDiagnostic(StartItalian ? "Diagnostica scelta strumenti (4 casi)" : "Tool selection diagnostic (4 cases)",
                    "ModelHub_CandidateEvaluationScope_ToolUseDiagnostic", CandidateEvaluationScope.ToolUseDiagnosticProfileId);
                content.Children.Add(new TextBlock
                {
                    Text = StartItalian
                        ? "Le diagnostiche controllano la qualità delle risposte. Non eseguono il codice prodotto, non misurano la velocità e non promuovono il modello."
                        : "Diagnostics check answer quality. They do not execute produced code, measure speed or promote the model.",
                    TextWrapping = TextWrapping.Wrap
                });
            }
            ContentDialogResult result = await dialog.ShowAsync();
            if (diagnosticProfile is not null) return diagnosticProfile;

            void AddDiagnostic(string label, string automationId, string profileId)
            {
                var button = new Button { Content = label };
                AutomationProperties.SetAutomationId(button, automationId);
                button.Click += (_, _) => { diagnosticProfile = profileId; dialog.Hide(); };
                content.Children.Add(button);
            }

            return result switch
            {
                ContentDialogResult.Primary => CandidateEvaluationScope.GeneralChatQualityProfileId,
                ContentDialogResult.Secondary => CandidateEvaluationScope.ChatInstructionFollowingQualityProfileId,
                _ => null
            };
        }

        private static string CandidateEvaluationStartRejectionMessage(string errorCode) => errorCode switch
        {
            "candidate_evaluation_on_battery" => StartItalian
                ? "La valutazione non è partita: il PC è a batteria. Collega l'alimentazione e riprova."
                : "Evaluation did not start: the PC is on battery. Connect external power and try again.",
            "candidate_evaluation_power_unknown" => StartItalian
                ? "La valutazione non è partita: Core non può verificare l'alimentazione esterna."
                : "Evaluation did not start: Core could not confirm external power.",
            "candidate_license_evidence_missing" => StartItalian
                ? "Valutazione bloccata: questa revisione installata non ha evidenza di revisione della licenza salvata. Nessuna valutazione avviata e il file installato è rimasto invariato. Usa il flusso esplicito di revisione dei termini del candidato prima di riprovare."
                : "Evaluation blocked: this installed revision has no saved licence-review evidence. No evaluation started and the installed file was left unchanged. Use the explicit Candidate terms-review flow before retrying.",
            "candidate_license_metadata_changed" => StartItalian
                ? "Valutazione bloccata: la licenza dichiarata dall'autore non corrisponde più all'evidenza salvata per questa revisione. Nessuna valutazione avviata e il file installato è rimasto invariato. Aggiorna la scoperta ed esamina i termini correnti della scheda del modello bloccato prima di riprovare."
                : "Evaluation blocked: the publisher's declared licence no longer matches the saved evidence for this revision. No evaluation started and the installed file was left unchanged. Refresh discovery and review the current pinned model-card terms before retrying.",
            "candidate_license_review_required" => StartItalian
                ? "Valutazione bloccata: la revisione richiesta non è registrata per questa esatta revisione. Nessuna valutazione avviata e il file installato è rimasto invariato. Esamina i termini della scheda del modello bloccato e confermali tramite il flusso esplicito del candidato."
                : "Evaluation blocked: the required review is not recorded for this exact revision. No evaluation started and the installed file was left unchanged. Review its pinned model-card terms and confirm them through the explicit Candidate flow.",
            GeneralChatPublisherPipeline.EvaluationRefusal => StartItalian
                ? "Nessuna valutazione avviata: la funzione dichiarata dal publisher per questo modello non è compatibile con la Chat generale."
                : "No evaluation started: the publisher's declared task for this model is not compatible with General Chat.",
            "candidate_evaluation_reviewed_pin_changed" => StartItalian
                ? "Valutazione bloccata: il file verificato da Core non corrisponde alla revisione o ai byte esaminati. Riapri la verifica della chat generale."
                : "Evaluation blocked: the file verified by Core does not match the reviewed revision or bytes. Reopen General Chat review.",
            "candidate_provenance_unavailable" => StartItalian
                ? "Valutazione bloccata: Core non ha potuto confermare l'origine esatta e i byte locali dopo il riavvio. Nessuna valutazione avviata e il file installato è rimasto invariato."
                : "Evaluation blocked: Core could not confirm the exact source and local bytes after restart. No evaluation started and the installed file was left unchanged.",
            "evaluation_history_unavailable" => StartItalian
                ? "Nessuna valutazione avviata: la cronologia delle valutazioni non è disponibile."
                : "No evaluation started: evaluation history is unavailable.",
            "server_stopping" => StartItalian
                ? "Nessuna valutazione avviata: Core si sta arrestando."
                : "No evaluation started: Core is stopping.",
            _ => StartItalian
                ? "La valutazione è stata rifiutata prima dell'avvio. Nessuna azione sui modelli; aggiorna il Model Hub e riprova se opportuno."
                : "Evaluation was rejected before it started. No model action occurred; refresh Model Hub and retry if appropriate."
        };

        private bool IsCandidateEvaluationFileMutationBlocked(string candidateKey)
        {
            if (ColdDiagnosticBlocksFileMutation(candidateKey) || _candidateEvaluationStartInFlight) return true;
            if (!_candidateJobStatuses.TryGetValue(candidateKey, out CandidateEvaluationJobStatus? status)) return false;
            return IsCandidateJobActive(status)
                || (!_candidateJobIds.ContainsKey(candidateKey)
                    && status.ErrorCode is "start_unconfirmed" or "invalid_job_identity");
        }

        private async Task CancelCandidateEvaluationAsync(string candidateKey)
        {
            if (!_candidateJobIds.TryGetValue(candidateKey, out string? jobId)) return;
            if (!_candidateJobStatuses.TryGetValue(candidateKey, out CandidateEvaluationJobStatus? currentStatus)
                || !IsCandidateJobActive(currentStatus)
                || !_candidateCancelInFlight.Add(candidateKey)) return;
#if DEBUG
            if (IsCandidateEvaluationFixtureKey(candidateKey))
            {
                currentStatus.Status = "Cancelled";
                currentStatus.Phase = "Done";
                currentStatus.CompletedUtc = DateTime.UtcNow;
                _candidateCancelInFlight.Remove(candidateKey);
                _status.Text = "UI fixture: simulated evaluation cancelled; no model was run.";
                RenderCandidates();
                return;
            }
#endif
            string previousStatus = currentStatus.Status;
            string previousPhase = currentStatus.Phase;
            currentStatus.Status = "Cancelling";
            currentStatus.Phase = "Cancelling";
            RenderCandidates();
            SetBusy(true, StartItalian ? "Annullamento della valutazione locale del candidato…" : "Cancelling local Candidate evaluation…");
            try
            {
                CandidateEvaluationJobStatus? status =
                    await ModelDownloadClient.Current.CancelCandidateEvaluationJobAsync(jobId, CancellationToken.None);
                if (!IsCurrentCandidateJobRequest(candidateKey, jobId)) return;
                if (status == null)
                    await RefreshCandidateEvaluationStatusAsync(candidateKey, jobId);
                else
                    ApplyCandidateJobStatus(candidateKey, status);

                string confirmedState = _candidateJobStatuses.TryGetValue(candidateKey, out CandidateEvaluationJobStatus? latest)
                    ? NormalizeCandidateJobValue(latest.Status) : "unavailable";
                _status.Text = confirmedState switch
                {
                    "cancelled" => StartItalian ? "Valutazione del candidato annullata." : "Candidate evaluation cancelled.",
                    "cancelling" or "running" or "queued" => StartItalian
                        ? "Annullamento richiesto. Core sta interrompendo la valutazione attiva in sicurezza."
                        : "Cancellation requested. Core is stopping the active evaluation safely.",
                    "completed" => StartItalian
                        ? "Core ha completato la valutazione prima che l'annullamento avesse effetto; vengono mostrati i risultati finali."
                        : "Core completed the evaluation before cancellation took effect; final results are shown.",
                    "failed" => StartItalian
                        ? "Core segnala che la valutazione era già fallita; viene mostrato il risultato sanitizzato."
                        : "Core reports the evaluation had already failed; its sanitized result is shown.",
                    "unavailable" => StartItalian
                        ? "Core non ha più questo riepilogo del processo; il registro in memoria potrebbe essersi riavviato o essere scaduto."
                        : "Core no longer has this job summary; the in-memory registry may have restarted or expired.",
                    _ => StartItalian
                        ? "Core ha restituito uno stato non riconosciuto. Lo stato visualizzato è autorevole per questa risposta."
                        : "Core returned an unrecognized state. The displayed status is authoritative for this response."
                };
            }
            catch (Exception)
            {
                if (_candidateJobStatuses.TryGetValue(candidateKey, out CandidateEvaluationJobStatus? latest)
                    && NormalizeCandidateJobValue(latest.Status) == "cancelling")
                {
                    latest.Status = previousStatus;
                    latest.Phase = previousPhase;
                }
                _candidateStatusRefreshFailures.Add(candidateKey);
                _status.Text = StartItalian
                    ? "Impossibile confermare l'annullamento. Viene mostrato l'ultimo stato noto e potrebbe essere obsoleto."
                    : "Cancellation could not be confirmed. The last known state is shown and may be stale.";
            }
            finally
            {
                _candidateCancelInFlight.Remove(candidateKey);
                RenderCandidates();
                SetBusy(false, _status.Text);
                UpdateCandidateEvaluationPolling();
            }
        }

        private void UpdateCandidateEvaluationPolling()
        {
            bool hasActiveJob = _candidateJobStatuses.Any(pair =>
                IsCandidateJobActive(pair.Value) && !IsCandidateEvaluationFixtureKey(pair.Key));
            if (!hasActiveJob || Visibility != Visibility.Visible)
            {
                _candidateEvaluationPoll?.Stop();
                return;
            }

            if (_candidateEvaluationPoll == null)
            {
                _candidateEvaluationPoll = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
                _candidateEvaluationPoll.Tick += async (_, _) => await PollCandidateEvaluationAsync();
            }
            if (!_candidateEvaluationPoll.IsEnabled) _candidateEvaluationPoll.Start();
        }

        private async Task PollCandidateEvaluationAsync()
        {
            if (_candidateEvaluationPollInFlight || Visibility != Visibility.Visible) return;
            KeyValuePair<string, CandidateEvaluationJobStatus> active = _candidateJobStatuses.FirstOrDefault(pair =>
                IsCandidateJobActive(pair.Value) && !IsCandidateEvaluationFixtureKey(pair.Key)
                && _candidateJobIds.ContainsKey(pair.Key));
            if (string.IsNullOrEmpty(active.Key))
            {
                _candidateEvaluationPoll?.Stop();
                return;
            }

            _candidateEvaluationPollInFlight = true;
            string polledJobId = _candidateJobIds[active.Key];
            try
            {
                await RefreshCandidateEvaluationStatusAsync(active.Key, polledJobId);
                RenderCandidates();
                if (_candidateJobStatuses.TryGetValue(active.Key, out CandidateEvaluationJobStatus? status)
                    && NormalizeCandidateJobValue(status.Status) == "unavailable"
                    && status.ErrorCode == "job_status_not_found")
                    _status.Text = StartItalian
                        ? "Core non dispone più di questo riepilogo del processo. Il registro dei processi in memoria potrebbe essere stato riavviato o essere scaduto; nessuna raccomandazione o modifica di instradamento apportata."
                        : "Core no longer has this job summary. The in-memory job registry may have restarted or expired; no recommendation or routing change was made.";
            }
            catch (Exception)
            {
                if (MarkCandidateStatusRefreshFailed(active.Key, polledJobId))
                {
                    RenderCandidates();
                    _status.Text = StartItalian
                        ? "Impossibile aggiornare lo stato della valutazione. Viene mostrato l'ultimo stato noto e potrebbe essere obsoleto."
                        : "Evaluation status could not be refreshed. The last known state is shown and may be stale.";
                }
            }
            finally
            {
                _candidateEvaluationPollInFlight = false;
                UpdateCandidateEvaluationPolling();
            }
        }

        private async Task RefreshCandidateEvaluationStatusAsync(string candidateKey, string? expectedJobId = null)
        {
            if (!_candidateJobIds.TryGetValue(candidateKey, out string? jobId)) return;
            if (expectedJobId != null && !string.Equals(jobId, expectedJobId, StringComparison.Ordinal)) return;
            CandidateEvaluationJobStatus? status =
                await ModelDownloadClient.Current.GetCandidateEvaluationJobAsync(jobId, CancellationToken.None);
            if (!IsCurrentCandidateJobRequest(candidateKey, jobId)) return;
            if (status != null)
            {
                ApplyCandidateJobStatus(candidateKey, status);
                return;
            }

            MarkCandidateJobUnavailable(candidateKey, jobId);
        }

        private bool IsCurrentCandidateJobRequest(string candidateKey, string expectedJobId) =>
            _candidateJobIds.TryGetValue(candidateKey, out string? currentJobId)
            && string.Equals(currentJobId, expectedJobId, StringComparison.Ordinal);

        private bool MarkCandidateStatusRefreshFailed(string candidateKey, string expectedJobId)
        {
            if (!IsCurrentCandidateJobRequest(candidateKey, expectedJobId)) return false;
            _candidateStatusRefreshFailures.Add(candidateKey);
            return true;
        }

        private bool MarkCandidateJobUnavailable(string candidateKey, string expectedJobId)
        {
            if (!IsCurrentCandidateJobRequest(candidateKey, expectedJobId)) return false;
            _candidateJobIds.Remove(candidateKey);
            _candidateStatusRefreshFailures.Remove(candidateKey);
            ApplyCandidateJobStatus(candidateKey, new CandidateEvaluationJobStatus
            {
                JobId = expectedJobId, CandidateKey = candidateKey,
                Status = "unavailable", Phase = "status_lost", ErrorCode = "job_status_not_found",
                CompletedUtc = DateTime.UtcNow
            });
            return true;
        }

        private void ApplyCandidateJobStatus(string candidateKey, CandidateEvaluationJobStatus incoming)
        {
            if (!string.Equals(incoming.CandidateKey, candidateKey, StringComparison.Ordinal))
                throw new InvalidDataException("Core returned a status for a different Candidate.");
            if (_candidateJobIds.TryGetValue(candidateKey, out string? expectedJobId)
                && !string.Equals(incoming.JobId, expectedJobId, StringComparison.Ordinal))
                throw new InvalidDataException("Core returned a different Candidate evaluation job.");

            if (_candidateJobStatuses.TryGetValue(candidateKey, out CandidateEvaluationJobStatus? current)
                && !CanReplaceCandidateJobStatus(current, incoming)) return;
            _candidateJobStatuses[candidateKey] = incoming;
            _candidateStatusRefreshFailures.Remove(candidateKey);
            if (ModelDiscoverPolicy.InvalidatesVerifiedSpeedHint(candidateKey, incoming))
                InvalidateDiscoverSpeed(candidateKey);
        }

        private static bool CanReplaceCandidateJobStatus(
            CandidateEvaluationJobStatus current, CandidateEvaluationJobStatus incoming)
        {
            string currentState = NormalizeCandidateJobValue(current.Status);
            string incomingState = NormalizeCandidateJobValue(incoming.Status);
            int currentRank = CandidateJobStateRank(currentState);
            int incomingRank = CandidateJobStateRank(incomingState);
            if (currentRank >= 4)
                return currentState == "unavailable"
                    && incomingState is "completed" or "cancelled" or "failed" or "interrupted";
            return incomingRank >= currentRank;
        }

        private static int CandidateJobStateRank(string state) => state switch
        {
            "queued" => 1,
            "running" => 2,
            "cancelling" => 3,
            "completed" or "cancelled" or "failed" or "unavailable" or "interrupted" => 4,
            _ => 0
        };

        private static string NormalizeCandidateJobValue(string? value) => value?.Trim().ToLowerInvariant() ?? string.Empty;

        private static bool IsCandidateJobActive(CandidateEvaluationJobStatus status) =>
            NormalizeCandidateJobValue(status.Status) is "queued" or "running" or "cancelling";

        private void ReconcileCandidateJobHistory(IEnumerable<CandidateEvaluationJobStatus> history)
        {
            foreach (IGrouping<string, CandidateEvaluationJobStatus> group in history
                .Where(status => IsSafeCandidateKey(status.CandidateKey)
                    && Guid.TryParseExact(status.JobId, "N", out Guid id) && id != Guid.Empty
                    && status.JobId == id.ToString("N")
                    && status.StartedUtc.Kind == DateTimeKind.Utc)
                .GroupBy(status => status.CandidateKey, StringComparer.Ordinal))
            {
                var newest = group.OrderByDescending(status => status.StartedUtc).Take(2).ToArray();
                // Start time is the ordering witness, not the list order or JobId.
                // Keep the existing observation if the latest row is ambiguous.
                if (newest.Length == 2 && newest[0].StartedUtc == newest[1].StartedUtc) continue;
                CandidateEvaluationJobStatus incoming = newest[0];
                bool replaceExisting = true;
                if (_candidateJobStatuses.TryGetValue(group.Key, out CandidateEvaluationJobStatus? current))
                {
                    bool sameJob = string.Equals(current.JobId, incoming.JobId, StringComparison.Ordinal);
                    bool uncertainStartMatch = (current.ErrorCode is "start_unconfirmed" or "invalid_job_identity")
                        && incoming.StartedUtc >= current.StartedUtc;
                    if (!sameJob && !uncertainStartMatch && incoming.StartedUtc <= current.StartedUtc)
                        replaceExisting = false;
                    if (replaceExisting && !sameJob) _candidateJobStatuses.Remove(group.Key);
                }
                if (!replaceExisting) continue;
                _candidateJobIds[group.Key] = incoming.JobId;
                ApplyCandidateJobStatus(group.Key, incoming);
            }
        }

        private async Task<bool> TryReconcileCandidateJobHistoryForStartAsync(string candidateKey)
        {
            try
            {
                List<CandidateEvaluationJobStatus> history =
                    await ModelDownloadClient.Current.ListCandidateEvaluationJobsAsync(CancellationToken.None);
                ReconcileCandidateJobHistory(history);
                _candidateJobHistoryRefreshFailed = false;
                return _candidateJobIds.ContainsKey(candidateKey);
            }
            catch
            {
                _candidateJobHistoryRefreshFailed = true;
                return false;
            }
        }

        private string FormatCandidateJobStatus(CandidateEvaluationJobStatus? status)
        {
            if (status == null) return StartItalian ? "Valutazione: non eseguita in questa sessione dell'app." : "Evaluation: not run in this app session.";
            string state = NormalizeCandidateJobValue(status.Status);
            string phase = NormalizeCandidateJobValue(status.Phase);
            if (state == "unknown" && status.ErrorCode == "invalid_job_identity")
                return StartItalian
                    ? "Core non ha fornito un'identità di processo utilizzabile; l'avvio della valutazione non può essere monitorato in sicurezza."
                    : "Core did not provide a usable job identity; evaluation start cannot be tracked safely.";
            if (state == "unknown" && status.ErrorCode == "start_unconfirmed")
                return StartItalian
                    ? "Core non ha confermato se la valutazione è stata avviata; un processo potrebbe essere attivo. I tentativi successivi restano protetti dalla regola di un processo alla volta di Core."
                    : "Core did not confirm whether evaluation started; a job may be active. Retrying remains protected by Core's one-job-at-a-time rule.";
            string result = state switch
            {
                "queued" => StartItalian ? "Valutazione in coda" : "Evaluation queued",
                "running" => StartItalian ? "Valutazione in corso" : "Evaluation running",
                "cancelling" => StartItalian ? "Annullamento richiesto; Core sta interrompendo la valutazione" : "Cancellation requested; Core is stopping the evaluation",
                "completed" => StartItalian ? "Valutazione completata" : "Evaluation completed",
                "cancelled" => StartItalian ? "Valutazione annullata" : "Evaluation cancelled",
                "failed" => StartItalian ? "Valutazione non riuscita" : "Evaluation failed",
                "interrupted" => StartItalian ? "Valutazione interrotta dal riavvio di Core; il risultato è sconosciuto e l'esecuzione non è stata ripresa" : "Evaluation interrupted by Core restart; the outcome is unknown and the run was not resumed",
                "unavailable" => status.ErrorCode == "job_status_not_found"
                    ? (StartItalian ? "Stato della valutazione non disponibile dopo il riavvio o la scadenza di Core" : "Evaluation status unavailable after Core restart or expiry")
                    : (StartItalian ? "Valutazione non disponibile in questo runtime o configurazione" : "Evaluation unavailable on this runtime or configuration"),
                _ => StartItalian ? "Lo stato della valutazione è sconosciuto" : "Evaluation status is unknown"
            };
            if (state == "cancelled")
                result += status.ErrorCode switch
                {
                    "candidate_evaluation_on_battery" => StartItalian
                        ? " · il PC è passato a batteria. Collega l'alimentazione prima di riprovare."
                        : " · the PC switched to battery. Connect external power before retrying.",
                    "candidate_evaluation_power_unknown" => StartItalian
                        ? " · non è più possibile verificare l'alimentazione esterna."
                        : " · external power could no longer be confirmed.",
                    _ => string.Empty
                };
            if (state == "interrupted") result += (StartItalian ? " · ultima fase registrata: " : " · last recorded phase: ") + phase;
            if (state == "running")
                result += phase switch
                {
                    "quality" => StartItalian ? " · verifica della qualità dell'attività" : " · checking task quality",
                    "performance" => StartItalian ? " · misurazione delle prestazioni locali" : " · measuring local performance",
                    "eligibility" => StartItalian ? " · verifica dell'idoneità dell'evidenza" : " · checking evidence eligibility",
                    _ => string.Empty
                };
            if (status.QualityPassCount.HasValue && status.QualityExpectedCount.HasValue)
                result += (StartItalian ? " · controlli di qualità " : " · quality checks ") + status.QualityPassCount.Value + "/" + status.QualityExpectedCount.Value;
            result += CandidateEvaluationStatusText.FormatMetrics(status);
            result += CandidateEvaluationStatusText.FormatLaunch(status, StartItalian);
            result += CandidateEvaluationStatusText.FormatFailedChecks(status);
            if (status.Eligibility == "EligibleForFurtherReview")
                result += StartItalian ? " · idoneo solo per ulteriore revisione, non è una raccomandazione" : " · eligible for further review only, not a recommendation";
            if (state == "failed" && !string.IsNullOrWhiteSpace(status.ErrorCode))
                result += (StartItalian ? " · codice errore " : " · error code ") + LimitDisplay(status.ErrorCode, 40);
            if (_candidateStatusRefreshFailures.Contains(status.CandidateKey))
                result += StartItalian ? " · ultimo controllo di stato non riuscito; questo stato potrebbe essere obsoleto" : " · last status check failed; this state may be stale";
            return result + CandidateEvaluationStatusText.FormatTrace(status, StartItalian);
        }

        private string FormatCandidateProvisionalFit(ModelDiscoveryCandidate candidate, CandidateEvaluationJobStatus? jobStatus)
        {
            var explanation = new List<string>
            {
                StartItalian ? "Idoneità provvisoria · motivo di questo candidato · non è una raccomandazione." : "Provisional fit · why this Candidate · not a recommendation."
            };

            long? declaredSize = candidate.DeclaredSizeBytes is > 0 ? candidate.DeclaredSizeBytes : null;
            explanation.Add(declaredSize.HasValue
                ? (StartItalian ? "Dimensione file dichiarata dall'autore: " : "Publisher-declared file size: ") + FormatObservedBytes(declaredSize)
                    + (StartItalian ? " (solo stima; Core controlla la dimensione effettiva del trasferimento prima del download)." : " (estimate only; Core checks authoritative transfer size before download).")
                : (StartItalian ? "Dimensione file dichiarata dall'autore: sconosciuta; nessuna stima basata sulla dimensione disponibile." : "Publisher-declared file size: unknown; no size-based estimate is available."));

            long? quotaHeadroom = _storageBudget?.QuotaHeadroomBytes;
            long? destinationFree = _storageBudget?.DestinationFreeBytes;
            explanation.Add((StartItalian ? "Istantanea archiviazione (non riservata): margine quota AI condivisa PaRuX: " : "Storage snapshot (not reserved): PaRuX shared AI-quota headroom: ")
                + FormatObservedBytes(quotaHeadroom) + (StartItalian ? "; spazio libero sul volume di destinazione del modello gestito: " : "; managed-model destination-volume free space: ")
                + FormatObservedBytes(destinationFree) + (StartItalian ? ". Queste osservazioni potrebbero cambiare prima del trasferimento." : ". These observations may change before a transfer."));
            explanation.Add(CompareDeclaredSizeWithResource(StartItalian ? "Stima quota" : "Quota estimate", declaredSize, quotaHeadroom));
            explanation.Add(CompareDeclaredSizeWithResource(StartItalian ? "Stima spazio di destinazione" : "Destination-space estimate", declaredSize, destinationFree));

            DateTime? metadataObservedUtc =
                ModelDiscoveryObservation.CandidateMetadataUtc(_discoveryCatalog, candidate, DateTime.UtcNow);
            ModelLicenseConsentPolicy.Decision license = ModelLicenseConsentPolicy.Evaluate(
                candidate.DeclaredLicense, metadataRetrieved: metadataObservedUtc.HasValue, metadataObservedUtc);
            string licenseState = !license.MetadataRetrieved
                ? (StartItalian ? "metadati licenza dell'autore non disponibili; revisione dei termini richiesta prima del download" : "publisher licence metadata unavailable; terms review is required before download")
                : license.RequiresReview
                    ? (StartItalian ? "la licenza dichiarata dall'autore richiede una revisione secondo la politica conservativa di PaRuX prima del download" : "publisher-declared licence requires review under PaRuX's conservative policy before download")
                    : (StartItalian ? "nessuna revisione aggiuntiva dei termini richiesta secondo la lista consentita conservativa di PaRuX" : "no additional terms review is required under PaRuX's conservative allow-list");
            if (!string.IsNullOrWhiteSpace(candidate.DeclaredLicense))
                licenseState += (StartItalian ? " (ID dichiarato dall'autore: " : " (publisher-declared ID: ") + LimitDisplay(candidate.DeclaredLicense, 80) + ")";
            explanation.Add((StartItalian ? "Controllo licenza: " : "License gate: ") + licenseState
                + (StartItalian ? "; i metadati non sono verificati in modo indipendente e questa non è una valutazione legale." : "; metadata is not independently verified and this is not a legal assessment."));

            explanation.Add((StartItalian ? "Idoneità hardware/runtime: " : "Hardware/runtime fit: ") + ModelHubRowPresentation.HardwareFit(
                ModelFitVerdict.Unknown,
                StartItalian ? "non valutato per questo esatto candidato; la GPU/VRAM rilevata da sola non garantisce compatibilità o prestazioni." : "not evaluated for this exact Candidate; detected GPU/VRAM alone does not establish compatibility or performance."));
            explanation.Add(FormatCandidateEvidenceScope(jobStatus));
            if (_candidateUtilityPolicyUnavailable)
            {
                explanation.Add(StartItalian
                    ? "Criteri di utilità: disponibilità non disponibile; nessuna affermazione di qualità o affidabilità su capacità/profilo, e nessuna raccomandazione disponibile."
                    : "Utility policy: readiness is unavailable; no capability/profile quality or reliability claim is made, and no recommendation is available.");
            }
            else if (_candidateUtilityPolicy is { Configured: true, Readiness: "WellFormed", Policy: not null } policyStatus)
            {
                explanation.Add((StartItalian ? "Criteri di utilità: criteri espliciti configurati per " : "Utility policy: an explicit policy is configured for ") + LimitDisplay(policyStatus.Policy.Capability, 80)
                    + (StartItalian ? "; un confronto manuale può solo indicare se il margine è raggiunto, richiede revisione umana e non è una raccomandazione." : "; a manual comparison can only report whether its margin is met, requires human review, and is not a recommendation."));
            }
            else
            {
                explanation.Add(StartItalian
                    ? "Criteri di utilità: nessuna soglia di qualità e affidabilità di capacità/profilo o regola di margine configurata; l'idoneità dell'evidenza da sola non può classificare o consigliare un candidato."
                    : "Utility policy: no capability/profile quality and reliability floors or comparable incumbent-margin rule are configured; evidence eligibility alone cannot rank or recommend a Candidate.");
            }
            if (jobStatus != null && IsCandidateJobActive(jobStatus))
            {
                explanation.Add(StartItalian
                    ? "Evidenza attività: valutazione in corso; nessun risultato di qualità/prestazioni completato è ancora idoneo per la revisione."
                    : "Task evidence: evaluation is in progress; no completed quality/performance result is eligible for review yet.");
            }
            else if (jobStatus != null
                && NormalizeCandidateJobValue(jobStatus.Status) == "completed"
                && jobStatus.Eligibility == "EligibleForFurtherReview")
            {
                explanation.Add(StartItalian
                    ? "Evidenza attività: l'ultima valutazione conservata ha segnalato idoneità per ulteriore revisione al momento dell'esecuzione; questa spiegazione non riconvalida i byte attuali o il runtime e non è una raccomandazione."
                    : "Task evidence: the last retained evaluation reported eligibility for further review at run time; this explanation does not revalidate current bytes or runtime, and is not a recommendation.");
            }
            else if (jobStatus == null)
            {
                explanation.Add(StartItalian
                    ? "Evidenza attività: nessun risultato di valutazione conservato mostrato in questa visualizzazione; potrebbero esistere altre evidenze persistenti, e nessuna conclusione attuale su qualità/prestazioni viene espressa."
                    : "Task evidence: no retained evaluation result is shown in this view; other persisted evidence may exist, and no current quality/performance conclusion is made.");
            }
            else
            {
                explanation.Add(StartItalian
                    ? "Evidenza attività: il riepilogo del processo più recente conservato mostrato qui non stabilisce idoneità per ulteriore revisione; potrebbero esistere evidenze precedenti o persistite separatamente, e nessuna conclusione attuale su qualità/prestazioni viene espressa."
                    : "Task evidence: the latest retained job summary shown here does not establish eligibility for further review; earlier or separately persisted evidence may exist, and no current quality/performance conclusion is made.");
            }

            return string.Join(" ", explanation);
        }

        private static string FormatCandidateEvidenceScope(CandidateEvaluationJobStatus? status)
        {
            if (status == null)
            {
                return StartItalian
                    ? "Ambito dell'evidenza: nessun risultato di valutazione conservato mostrato. I controlli rapidi coprono "
                        + CandidateEvaluationScope.ChatInstructionFollowingCapability
                        + "; un profilo di qualificazione distinto per General chat copre le attività di testo standard × bilanciate. Né un profilo disponibile né questa idoneità provvisoria costituiscono una raccomandazione o garantiscono qualità in coding, uso di strumenti o RAG."
                    : "Evidence scope: no retained evaluation result is shown. Quick checks cover "
                        + CandidateEvaluationScope.ChatInstructionFollowingCapability
                        + "; a separate General chat qualification profile covers standard × balanced text tasks. Neither an available profile nor this provisional fit establishes a recommendation, coding, tool-use or RAG quality.";
            }

            if (CandidateEvaluationStatusText.IsSpecialistDiagnostic(status)
                && status.Capability == CandidateEvaluationScope.ToolUseDiagnosticCapability)
                return StartItalian
                    ? "Ambito dell'evidenza: 4 prove sulla scelta di uno strumento simulato. Non eseguono strumenti, non misurano velocità e non promuovono il modello."
                    : "Evidence scope: 4 checks on choosing a simulated tool. They do not execute tools, measure speed or promote the model.";

            if (CandidateEvaluationStatusText.IsSpecialistDiagnostic(status))
                return status.Capability == CandidateEvaluationScope.CodingDiagnosticCapability
                    ? (StartItalian
                        ? "Ambito dell'evidenza: 8 prove di lettura e revisione del codice. Non eseguono il codice e non dimostrano velocità o idoneità alla promozione."
                        : "Evidence scope: 8 code-reading and review checks. They do not execute code or establish speed or promotion eligibility.")
                    : (StartItalian
                        ? "Ambito dell'evidenza: 8 prove mirate di ragionamento. Non dimostrano velocità, qualità generale o idoneità alla promozione."
                        : "Evidence scope: 8 targeted reasoning checks. They do not establish speed, general quality or promotion eligibility.");

            bool generalChatScope = status.Capability == CandidateEvaluationScope.GeneralChatCapability
                && status.QualitySuiteId == CandidateEvaluationScope.GeneralChatSuiteId
                && status.QualitySuiteVersion == CandidateEvaluationScope.GeneralChatSuiteVersion
                && status.QualityProfileId == CandidateEvaluationScope.GeneralChatQualityProfileId
                && status.QualityProfileVersion == CandidateEvaluationScope.GeneralChatQualityProfileVersion
                && status.PerformanceWorkloadId == CandidateEvaluationScope.ChatInstructionFollowingPerformanceWorkloadId
                && status.PerformanceWorkloadVersion == CandidateEvaluationScope.ChatInstructionFollowingPerformanceWorkloadVersion;
            if (generalChatScope)
            {
                return StartItalian
                    ? "Ambito dell'evidenza: " + status.Capability + " suite " + status.QualitySuiteVersion
                        + " solo per standard × bilanciato, oltre al carico di prestazioni separato "
                        + status.PerformanceWorkloadId + " v" + status.PerformanceWorkloadVersion
                        + "; una singola esecuzione non costituisce qualificazione o promozione. Coding, altre modalità e qualità di riferimento non sono verificate."
                    : "Evidence scope: " + status.Capability + " suite " + status.QualitySuiteVersion
                        + " for standard × balanced only, plus the separate performance workload "
                        + status.PerformanceWorkloadId + " v" + status.PerformanceWorkloadVersion
                        + "; a single run does not establish qualification or promotion. Coding, other modalities and best-in-class quality are unverified.";
            }

            bool knownScope = status.Capability == CandidateEvaluationScope.ChatInstructionFollowingCapability
                && status.QualitySuiteId == CandidateEvaluationScope.ChatInstructionFollowingSuiteId
                && status.QualitySuiteVersion == CandidateEvaluationScope.ChatInstructionFollowingSuiteVersion
                && status.PerformanceWorkloadId == CandidateEvaluationScope.ChatInstructionFollowingPerformanceWorkloadId
                && status.PerformanceWorkloadVersion == CandidateEvaluationScope.ChatInstructionFollowingPerformanceWorkloadVersion;
            if (knownScope)
            {
                return StartItalian
                    ? "Ambito dell'evidenza: " + status.Capability + " suite " + status.QualitySuiteVersion
                        + " oltre al carico di prestazioni " + status.PerformanceWorkloadId + " v" + status.PerformanceWorkloadVersion
                        + "; questo risultato ristretto non garantisce qualità per coding, ragionamento, uso di strumenti, RAG o profili specifici."
                    : "Evidence scope: " + status.Capability + " suite " + status.QualitySuiteVersion
                        + " plus performance workload " + status.PerformanceWorkloadId + " v" + status.PerformanceWorkloadVersion
                        + "; this narrow result does not establish coding, reasoning, tool-use, RAG or profile-specific quality.";
            }

            return StartItalian
                ? "Ambito dell'evidenza: questo job conservato non identifica una capacità, suite di qualità e carico di prestazioni riconosciuti; non dedurre risultati a livello di capacità o specifici del profilo."
                : "Evidence scope: this retained job does not identify a recognized capability, quality suite and performance workload; do not infer capability-wide or profile-specific results.";
        }

        private static string FormatObservedBytes(long? bytes) => bytes is >= 0
            ? bytes.Value.ToString("N0", System.Globalization.CultureInfo.InvariantCulture) + (StartItalian ? " byte" : " bytes")
            : (StartItalian ? "sconosciuto" : "unknown");

        private static string CompareDeclaredSizeWithResource(string label, long? declaredSize, long? availableBytes)
        {
            if (!declaredSize.HasValue)
                return label + (StartItalian ? ": sconosciuto poiché la dimensione file dichiarata dall'autore non è disponibile." : ": unknown because the publisher-declared file size is unavailable.");
            if (!availableBytes.HasValue || availableBytes.Value < 0)
                return label + (StartItalian ? ": sconosciuto poiché la misurazione di questa risorsa non è disponibile." : ": unknown because this resource measurement is unavailable.");

            string relation = declaredSize.Value <= availableBytes.Value
                ? (StartItalian ? "non supera" : "does not exceed")
                : (StartItalian ? "supera" : "exceeds");
            return label + (StartItalian
                ? ": la stima della dimensione dell'autore " + relation + " il valore della risorsa rilevato attualmente. Questa non è un'ammissione al trasferimento; Core ricontrolla la dimensione effettiva e il budget quando il download viene esplicitamente richiesto."
                : ": the publisher's size estimate " + relation + " the current observed resource value. This is not transfer admission; Core rechecks authoritative size and budget when download is explicitly requested.");
        }

        private static bool IsCandidateEvaluationFixtureKey(string candidateKey)
        {
#if DEBUG
            bool evaluationFixture = string.Equals(Environment.GetEnvironmentVariable("PARUX_UI_TEST_CANDIDATE_EVALUATION"), "1", StringComparison.Ordinal)
                && string.Equals(candidateKey, new string('a', 64), StringComparison.Ordinal);
            bool stagingFixture = IsCandidateStagingFixtureKey(candidateKey);
            return evaluationFixture || stagingFixture;
#else
            return false;
#endif
        }

        private static bool IsCandidateIgnoreFixtureKey(string candidateKey)
        {
#if DEBUG
            return string.Equals(Environment.GetEnvironmentVariable("PARUX_UI_TEST_CANDIDATE_IGNORE"), "1", StringComparison.Ordinal)
                && string.Equals(candidateKey, new string('a', 64), StringComparison.Ordinal);
#else
            return false;
#endif
        }

        private static bool IsCandidateStagingFixtureKey(string candidateKey)
        {
#if DEBUG
            return string.Equals(Environment.GetEnvironmentVariable("PARUX_UI_TEST_CANDIDATE_STAGING"), "1", StringComparison.Ordinal)
                && string.Equals(candidateKey, new string('d', 64), StringComparison.Ordinal);
#else
            return false;
#endif
        }

#if DEBUG
        private void SimulateSharedMemoryHardwareFixture()
        {
            InvalidatePendingRefresh();
            const long gib = 1024L * 1024 * 1024;
            // Synthetic in-memory display fixture only. It does not change host settings, start a
            // runtime, or make inference/calibration claims.
            _hardware = new RuntimeManagerHardwareStatus
            {
                RamTotalBytes = 32 * gib,
                GpuInventoryAvailable = true,
                GpuInventorySource = "ui-test-fixture",
                GpuAdapters =
                {
                    new GpuAdapterStatus
                    {
                        Index = 0,
                        Name = "AMD Radeon 780M Graphics",
                        VendorId = 0x1002,
                        DedicatedVideoMemoryBytes = 512L * 1024 * 1024,
                        SharedSystemMemoryBytes = 15 * gib
                    }
                },
                AcceleratorProfile = new RuntimeAcceleratorProfile
                {
                    GpuPresent = true,
                    AcceleratorEligible = true,
                    Backend = "text-vulkan",
                    Vendor = "amd",
                    AdapterName = "AMD Radeon 780M Graphics",
                    DedicatedVideoMemoryBytes = 0,
                    SharedSystemMemoryLimitBytes = 15 * gib,
                    SystemRamBytes = 32 * gib,
                    UsableSystemRamBytes = 24 * gib,
                    SharedMemoryPrimary = true,
                    InventorySource = "ui-test-fixture"
                }
            };
            RenderHardwareSummary();
            _status.Text = "UI fixture only: shared-memory GPU profile displayed; no runtime or model action occurred.";
        }

        private void SimulateIneligibleGpuHardwareFixture()
        {
            InvalidatePendingRefresh();
            const long gib = 1024L * 1024 * 1024;
            _hardware = new RuntimeManagerHardwareStatus
            {
                RamTotalBytes = 32 * gib,
                GpuInventoryAvailable = true,
                GpuInventorySource = "ui-test-fixture",
                GpuAdapters =
                {
                    new GpuAdapterStatus
                    {
                        Index = 0,
                        Name = "AMD discrete test adapter",
                        VendorId = 0x1002,
                        DedicatedVideoMemoryBytes = 8 * gib,
                        SharedSystemMemoryBytes = 16 * gib
                    }
                },
                AcceleratorProfile = new RuntimeAcceleratorProfile
                {
                    GpuPresent = true,
                    AcceleratorEligible = false,
                    Backend = "cpu",
                    Vendor = "amd",
                    AdapterName = "AMD discrete test adapter",
                    DedicatedVideoMemoryBytes = 8 * gib,
                    SharedSystemMemoryLimitBytes = 16 * gib,
                    SystemRamBytes = 32 * gib,
                    UsableSystemRamBytes = 24 * gib,
                    InventorySource = "ui-test-fixture"
                }
            };
            RenderHardwareSummary();
            _status.Text = "UI fixture only: physical GPU is visible, but current fit is CPU/RAM-only.";
        }

        private Task LoadCandidateEvaluationUiFixtureAsync()
        {
            InvalidatePendingRefresh();

            string key = new string('a', 64);
            string revision = new string('b', 40);
            string hash = new string('c', 64);
            string repoId = "parux-ui-test/candidate-evaluation-fixture";
            const string fileName = "fixture-model.gguf";
            DateTime fixtureObservedUtc = DateTime.UtcNow;
            string source = "https://huggingface.co/" + repoId + "/resolve/" + revision + "/" + fileName;
            bool fixtureIgnored = _candidateIgnoreFixtureIgnored.Contains(key);
            var candidate = new ModelDiscoveryCandidate
            {
                Key = key, RepoId = repoId, Revision = revision, RepoFilePath = fileName,
                PinnedUrl = source, DeclaredLicense = "custom-research-only", DeclaredSizeBytes = 1_234_567, DeclaredSha256 = new string('e', 64),
                Lifecycle = "Candidate",
                Disposition = fixtureIgnored ? "ignored" : "active",
                FirstSeenUtc = fixtureObservedUtc,
                LastSeenUtc = fixtureObservedUtc,
                IgnoredUtc = fixtureIgnored ? fixtureObservedUtc : null,
                NoticePending = !fixtureIgnored,
                IntegrityStatus = "unverified"
            };
            var provenance = new ModelDownloadProvenance
            {
                RepoId = repoId, Revision = revision, RepoFilePath = fileName,
                PinnedSourceUrl = source, ComputedSha256 = hash, ExpectedSha256 = hash,
                IntegrityStatus = "verified", SizeBytes = 1_234_567,
                CompletedUtc = DateTime.UtcNow
            };
            _discoveryCatalog = new ModelDiscoveryCatalog
            {
                Candidates = new List<ModelDiscoveryCandidate> { candidate },
                LastSuccessUtc = fixtureObservedUtc
            };
            _storageBudget = new AiStorageBudgetStatus
            {
                QuotaHeadroomBytes = 2_000_000,
                DestinationFreeBytes = 8_000_000
            };
            _managedModels = new List<ManagedModelInfo>
            {
                new ManagedModelInfo
                {
                    FileName = fileName, SizeBytes = provenance.SizeBytes,
                    RepoId = repoId, Provenance = provenance
                }
            };
            _candidateJobIds.Clear();
            _candidateJobStatuses.Clear();
            _candidateStatusRefreshFailures.Clear();
            _candidateUtilityPolicy = null;
            _candidateUtilityPolicyUnavailable = false;
            _candidateUtilityResultMessages.Clear();
            ClearMeasuredShortlistDisplays();
            _candidateUtilityPairTargets.Clear();
            _advancedPairPromotions.Clear();
            RenderCandidates();
            RenderCandidateUtilityPolicyStatus();
            _status.Text = fixtureIgnored
                ? "UI fixture reloaded with its persisted ignore disposition; no model action occurred."
                : "UI fixture ready. No model was downloaded or evaluated.";
            return Task.CompletedTask;
        }

        private void LoadCandidateNoticeOverflowUiFixture()
        {
            InvalidatePendingRefresh();
            DateTime now = DateTime.UtcNow;
            var candidates = new List<ModelDiscoveryCandidate>();
            for (int index = 0; index < 61; index++)
            {
                string key = index.ToString("x64", CultureInfo.InvariantCulture);
                string repoId = "parux-ui-test/notice-overflow-" + index.ToString("D3", CultureInfo.InvariantCulture);
                string revision = new string('a', 40);
                string path = "models/fixture-" + index.ToString("D3", CultureInfo.InvariantCulture) + ".gguf";
                candidates.Add(new ModelDiscoveryCandidate
                {
                    Key = key, RepoId = repoId, Revision = revision, RepoFilePath = path,
                    PinnedUrl = "https://huggingface.co/" + repoId + "/resolve/" + revision + "/" + path,
                    Lifecycle = "Candidate", Disposition = "active", IntegrityStatus = "unverified",
                    FirstSeenUtc = now, LastSeenUtc = now, NoticePending = true
                });
            }

            _discoveryCatalog = new ModelDiscoveryCatalog { LastSuccessUtc = now, Candidates = candidates };
            _managedModels.Clear();
            _downloadJobs.Clear();
            _candidateJobIds.Clear();
            _candidateJobStatuses.Clear();
            _candidateNoticeVisibleCount = CandidateNoticePageSize;
            RenderCandidates();
            _status.Text = "UI fixture only: 61 synthetic notices; no network request, download or model execution occurred.";
        }

        private void SimulateCandidateFitUnknownStorageFixture()
        {
            _storageBudget = new AiStorageBudgetStatus
            {
                QuotaHeadroomBytes = null,
                DestinationFreeBytes = 8_000_000
            };
            _status.Text = "UI fixture: quota headroom is unknown while destination free space is known. No model action occurred.";
            RenderCandidates();
        }

        private void SimulateCandidateFitUnknownSizeFixture()
        {
            ModelDiscoveryCandidate? candidate = _discoveryCatalog?.Candidates.FirstOrDefault(candidate =>
                string.Equals(candidate.Key, new string('a', 64), StringComparison.Ordinal));
            if (candidate != null) candidate.DeclaredSizeBytes = null;
            _status.Text = "UI fixture: Candidate file size is unknown. No model action occurred.";
            RenderCandidates();
        }

        private void SimulateCandidateFitEligibleHistoryFixture()
        {
            const string candidateKey = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
            DateTime finishedUtc = DateTime.UtcNow;
            const string jobId = "55555555555555555555555555555555";
            _candidateJobIds[candidateKey] = jobId;
            _candidateJobStatuses[candidateKey] = new CandidateEvaluationJobStatus
            {
                JobId = jobId,
                CandidateKey = candidateKey,
                Status = "Completed",
                Phase = "Done",
                Eligibility = "EligibleForFurtherReview",
                Capability = CandidateEvaluationScope.ChatInstructionFollowingCapability,
                QualitySuiteId = CandidateEvaluationScope.ChatInstructionFollowingSuiteId,
                QualitySuiteVersion = CandidateEvaluationScope.ChatInstructionFollowingSuiteVersion,
                PerformanceWorkloadId = CandidateEvaluationScope.ChatInstructionFollowingPerformanceWorkloadId,
                PerformanceWorkloadVersion = CandidateEvaluationScope.ChatInstructionFollowingPerformanceWorkloadVersion,
                StartedUtc = finishedUtc.AddMinutes(-2),
                CompletedUtc = finishedUtc
            };
            BindSyntheticReviewedInventory(candidateKey);
            _status.Text = "UI fixture: historical eligibility is shown only as the last recorded result; no model was run.";
            RenderCandidates();
        }

        // A comparison needs a verified file read from one identified Core (509958dae). The peer below is synthetic and can
        // never match a running Core, so the button can be shown enabled but no comparison can be sent.
        private void BindSyntheticReviewedInventory(string candidateKey)
        {
            ModelDiscoveryCandidate? candidate = _discoveryCatalog?.Candidates.FirstOrDefault(item => item.Key == candidateKey);
            if (candidate is null || _managedModels.FirstOrDefault() is not { Provenance: { } provenance } managed) return;
            candidate.DeclaredSha256 = provenance.ExpectedSha256;
            managed.FilePath = Path.Combine(Path.GetTempPath(), "parux-ui-test-not-a-file", managed.FileName);
            managed.LastWriteTimeUtc = DateTime.UtcNow;
            provenance.FileLastWriteUtc = managed.LastWriteTimeUtc;
            _discoverReviewedInventory = (_managedModels,
                new WorkflowQueueIdentity(new Uri("http://127.0.0.1:9/"), "ui-test-only", 0, 0, 0, string.Empty, string.Empty));
        }

        private void SimulateCandidateFitAllowlistedLicenseFixture()
        {
            ModelDiscoveryCandidate? candidate = _discoveryCatalog?.Candidates.FirstOrDefault(candidate =>
                string.Equals(candidate.Key, new string('a', 64), StringComparison.Ordinal));
            if (candidate != null) candidate.DeclaredLicense = "MIT";
            _status.Text = "UI fixture: allow-listed publisher-declared licence. No model action occurred.";
            RenderCandidates();
        }

        private Task SimulateStaleCandidateStatusFixtureAsync()
        {
            const string candidateKey = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
            string oldJobId = "11111111111111111111111111111111";
            string currentJobId = "22222222222222222222222222222222";
            _candidateJobIds[candidateKey] = oldJobId;
            _candidateJobIds[candidateKey] = currentJobId;
            _candidateJobStatuses[candidateKey] = new CandidateEvaluationJobStatus
            {
                JobId = currentJobId, CandidateKey = candidateKey, Status = "Running", Phase = "Quality"
            };
            bool staleResponseApplied = MarkCandidateJobUnavailable(candidateKey, oldJobId);
            bool staleFailureApplied = MarkCandidateStatusRefreshFailed(candidateKey, oldJobId);
            _status.Text = staleResponseApplied
                ? "UI fixture failure: an old 404 replaced the newer Candidate job."
                : staleFailureApplied
                    ? "UI fixture failure: an old polling error marked the newer Candidate job stale."
                    : "UI fixture: stale 404/error ignored; the newer job remains tracked. No model was run.";
            RenderCandidates();
            return Task.CompletedTask;
        }

        private void SimulateUncertainCandidateEvaluationStartFixture(char candidateKeySeed)
        {
            string candidateKey = new string(candidateKeySeed, 64);
            _candidateJobIds.Remove(candidateKey);
            _candidateJobStatuses[candidateKey] = new CandidateEvaluationJobStatus
            {
                CandidateKey = candidateKey, Status = "unknown", Phase = "start_unconfirmed",
                StartedUtc = DateTime.UtcNow,
                ErrorCode = "start_unconfirmed"
            };
            _status.Text = "UI fixture: evaluation start is unconfirmed; a job may still be active. No request or model execution occurred.";
            RenderCandidates();
        }

        private void SimulateInterruptedCandidateEvaluationFixture()
        {
            const string candidateKey = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
            string jobId = "33333333333333333333333333333333";
            DateTime completed = DateTime.UtcNow;
            _candidateJobIds[candidateKey] = jobId;
            _candidateJobStatuses[candidateKey] = new CandidateEvaluationJobStatus
            {
                JobId = jobId, CandidateKey = candidateKey, Status = "Interrupted", Phase = "Performance",
                StartedUtc = completed.AddMinutes(-2), CompletedUtc = completed,
                QualityStatus = "Completed", QualityPassCount = 4, QualityExpectedCount = 4,
                ErrorCode = "core_restart_interrupted"
            };
            _status.Text = "UI fixture: interrupted evaluation was not resumed; no model was run.";
            RenderCandidates();
        }

        private void SimulateCandidateHistoryReconciliationFixture()
        {
            const string candidateKey = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
            DateTime attemptStarted = DateTime.UtcNow.AddSeconds(-15);
            _candidateJobIds.Remove(candidateKey);
            _candidateJobStatuses[candidateKey] = new CandidateEvaluationJobStatus
            {
                CandidateKey = candidateKey, Status = "unknown", Phase = "start_unconfirmed",
                StartedUtc = attemptStarted, ErrorCode = "start_unconfirmed"
            };
            var durableHistory = new CandidateEvaluationJobStatus
            {
                JobId = "44444444444444444444444444444444", CandidateKey = candidateKey,
                Status = "Interrupted", Phase = "Quality", StartedUtc = attemptStarted.AddSeconds(1),
                CompletedUtc = DateTime.UtcNow, ErrorCode = "core_restart_interrupted"
            };
            ReconcileCandidateJobHistory(new[] { durableHistory });
            bool adoptedDurableJob = _candidateJobIds.TryGetValue(candidateKey, out string? jobId)
                && string.Equals(jobId, durableHistory.JobId, StringComparison.Ordinal);
            _status.Text = adoptedDurableJob
                ? "UI fixture: uncertain start reconciled with durable Core history; no model was run."
                : "UI fixture failure: durable Candidate history was not adopted.";
            RenderCandidates();
        }

        private void LoadCandidateStagingUiFixture(bool tamperPinnedUrl = false)
        {
            InvalidatePendingRefresh();
            string key = new string('d', 64);
            string revision = new string('d', 40);
            const string repoId = "parux-ui-test/candidate-staging-fixture";
            const string repoFilePath = "models/fixture-model.gguf";
            string pinnedUrl = "https://huggingface.co/" + repoId + "/resolve/" + revision
                + (tamperPinnedUrl ? "/other/fixture-model.gguf" : "/models/fixture-model.gguf");
            DateTime now = DateTime.UtcNow;
            var candidate = new ModelDiscoveryCandidate
            {
                Key = key, Provider = "huggingface", ProviderAdapterVersion = 1,
                RepoId = repoId, Revision = revision, RepoFilePath = repoFilePath, PinnedUrl = pinnedUrl,
                DeclaredLicense = "custom-research-only", DeclaredSizeBytes = 1_234_567, DeclaredSha256 = new string('e', 64),
                Lifecycle = "Candidate", Disposition = "active", IntegrityStatus = "unverified",
                FirstSeenUtc = now, LastSeenUtc = now, NoticePending = true
            };
            _discoveryCatalog = new ModelDiscoveryCatalog
            {
                LastSuccessUtc = now,
                Candidates = new List<ModelDiscoveryCandidate> { candidate }
            };
            _catalogStale = false;
            _managedModels.Clear();
            _downloadJobs.Clear();
            _candidateJobIds.Clear();
            _candidateJobStatuses.Clear();
            _candidateStatusRefreshFailures.Clear();
            _candidateDownloadInFlight.Clear();
            _candidateDownloadUnknown.Clear();
            RenderCandidates();
            _status.Text = "UI fixture ready. Candidate metadata is synthetic; no network request or model execution occurred.";
        }

        private void StageCandidateFixtureInMemory(
            ModelDiscoveryCandidate candidate, string managedFileName, ModelDownloadLicenseEvidence evidence)
        {
            if (!IsCandidateStagingFixtureKey(candidate.Key) || !evidence.ReviewRequired || !evidence.ReviewAcknowledged)
                throw new InvalidOperationException("The Candidate staging fixture requires explicit licence review.");

            long sizeBytes = candidate.DeclaredSizeBytes ?? throw new InvalidDataException("Fixture Candidate must declare a test size.");
            var provenance = new ModelDownloadProvenance
            {
                RepoId = candidate.RepoId,
                Revision = candidate.Revision,
                RepoFilePath = candidate.RepoFilePath,
                PinnedSourceUrl = candidate.PinnedUrl,
                LicenseMetadataStatus = evidence.MetadataStatus,
                PublisherDeclaredLicense = evidence.PublisherDeclaredLicense,
                MetadataObservedUtc = evidence.MetadataObservedUtc,
                ReviewRequired = evidence.ReviewRequired,
                ReviewAcknowledged = evidence.ReviewAcknowledged,
                ReviewAcknowledgedUtc = evidence.ReviewAcknowledgedUtc,
                ExpectedSha256 = candidate.DeclaredSha256,
                ComputedSha256 = new string('c', 64),
                IntegrityStatus = "unavailable",
                SizeBytes = sizeBytes,
                FileLastWriteUtc = DateTime.UtcNow,
                CompletedUtc = DateTime.UtcNow
            };
            _managedModels.Add(new ManagedModelInfo
            {
                FileName = managedFileName,
                SizeBytes = sizeBytes,
                RepoId = candidate.RepoId,
                Provenance = provenance
            });
        }
#endif

        private void RenderHardwareSummary()
        {
            if (_hardware == null)
            {
                _hardwareSummary.Text = T("Hardware fit unavailable. Estimates are not verified.", "Compatibilità hardware non disponibile. Le stime non sono verificate.");
                _hardwareDetailText = T(
                    "Hardware inventory is unavailable; PaRuX cannot confirm a VRAM fit.",
                    "I dati sull'hardware non sono disponibili: PaRuX non può confermare che la VRAM sia sufficiente.");
                _hardwareDetailsButton.IsEnabled = true;
                return;
            }

            List<GpuAdapterStatus> adapters = (_hardware.GpuAdapters ?? new List<GpuAdapterStatus>())
                .Where(adapter => !adapter.IsSoftware && adapter.DedicatedVideoMemoryBytes > 0)
                .OrderByDescending(adapter => adapter.DedicatedVideoMemoryBytes)
                .ToList();
            RuntimeAcceleratorProfile? accelerator = _hardware.AcceleratorProfile;
            string gpu = ResourceHardwareSnapshotMapper.HasConflictingSelectedWindowsVulkanCapacity(_hardware)
                ? ModelDiscoverPolicy.SelectedVulkanCapacityUnconfirmedLabel(StartItalian)
                : accelerator is { AcceleratorEligible: true, SharedMemoryPrimary: true }
                ? (accelerator.AdapterName ?? T("Integrated GPU", "GPU integrata")) + " · " + FormatBytes(accelerator.SharedSystemMemoryLimitBytes)
                    + T(" shared system-memory limit (", " di memoria di sistema condivisa al massimo (") + accelerator.Backend + T("; not extra VRAM)", "; non è VRAM aggiuntiva)")
                : accelerator is { AcceleratorEligible: true }
                    ? (accelerator.AdapterName ?? "GPU") + " · " + FormatBytes(accelerator.DedicatedVideoMemoryBytes)
                        + T(" dedicated (", " dedicati (") + accelerator.Backend + ")"
                    : accelerator is { GpuPresent: true, AcceleratorEligible: false }
                        ? (accelerator.AdapterName ?? T("Physical GPU", "GPU fisica")) + T(" detected, but no compatible installed PaRuX text backend is eligible; current model fit uses CPU/RAM only", " rilevata, ma nessun backend di testo PaRuX compatibile installato è idoneo; l'adattamento dei modelli usa solo CPU/RAM")
                        : adapters.Count == 0
                        ? (_hardware.GpuDetected ? "CUDA GPU · " + _hardware.VramTotalMib + " MiB" : T("no dedicated GPU capacity reported", "nessuna GPU dedicata rilevata"))
                        : string.Join(" · ", adapters.Select(adapter => adapter.Name + " " + FormatBytes(adapter.DedicatedVideoMemoryBytes)));
            string source = _hardware.GpuInventoryAvailable ? _hardware.GpuInventorySource
                : T("runtime fallback", "stima di ripiego dal runtime");
            string systemRam = FormatBytes(_hardware.RamTotalBytes);
            _hardwareDetailText = T(
                $"Hardware fit source: {source} · {gpu} · system RAM {systemRam}. Independent GPU VRAM pools are never summed as an automatic single-model fit.",
                $"Fonte della stima hardware: {source} · {gpu} · RAM di sistema {systemRam}. La VRAM di GPU distinte non viene sommata automaticamente per stimare se un singolo modello può essere caricato.");
            _hardwareSummary.Text = T("This PC: ", "Questo PC: ") + ModelHubRowPresentation.CompactDescription(gpu, 84)
                + T(" · RAM ", " · RAM ") + FormatBytes(_hardware.RamTotalBytes);
            _hardwareDetailsButton.IsEnabled = true;
        }

        private async Task HandleTextSearchKeyDownAsync(object sender, KeyRoutedEventArgs e, Button searchButton)
        {
            if (e.Handled || e.Key != Windows.System.VirtualKey.Enter || e.KeyStatus.WasKeyDown
                || !IsLoaded || Visibility != Visibility.Visible || _activeTab != ModelHubTab.Text
                || _refreshBusy || _candidateIgnoreInFlight.Count > 0 || XamlRoot is not { } root
                || !ReferenceEquals(sender, _search) || !_search.IsLoaded || !_search.IsEnabled
                || !ReferenceEquals(_search.XamlRoot, root) || !ReferenceEquals(FocusManager.GetFocusedElement(root), _search)
                || !searchButton.IsLoaded || !searchButton.IsEnabled || !ReferenceEquals(searchButton.XamlRoot, root)) return;

            static bool Down(Windows.System.VirtualKey key) =>
                (Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(key)
                    & Windows.UI.Core.CoreVirtualKeyStates.Down) != 0;
            if (Down(Windows.System.VirtualKey.Control) || Down(Windows.System.VirtualKey.Shift)
                || Down(Windows.System.VirtualKey.Menu) || Down(Windows.System.VirtualKey.LeftWindows)
                || Down(Windows.System.VirtualKey.RightWindows)) return;

            e.Handled = true;
            await SearchAsync();
        }

        private async Task SearchAsync(int? expectedRefreshGeneration = null)
        {
            if (expectedRefreshGeneration.HasValue && expectedRefreshGeneration.Value != _refreshGeneration) return;
            if (_candidateIgnoreInFlight.Count > 0) return;
            // A refresh owns the shared status/busy line. Let it finish before accepting a
            // manually-triggered search; OnShownSearching invokes us only after its refresh.
            if (_refreshBusy && !expectedRefreshGeneration.HasValue) return;

            string query = (_search.Text ?? string.Empty).Trim();
            // The first-run hint owns only its handed-off search, not a later manual query.
            if (!expectedRefreshGeneration.HasValue && _firstModelHandoffRepoId is not null)
            {
                _firstModelHandoffRepoId = null;
                _firstModelHandoffQuantHint = null;
                if (query.Length != 0) RenderSearch(FilterSearch());
            }
            if (query.Length == 0)
            {
                InvalidatePendingSearch();
                _lastSearch.Clear();
                RenderSearch(Array.Empty<ModelSearchResult>());
                if (!_refreshBusy) SetBusy(false, T("Enter a repository ID or search term to look for GGUF models.", "Inserisci un ID di repository o un termine di ricerca per cercare modelli GGUF."));
                return;
            }
            SetBusy(true, T("Searching Hugging Face…", "Ricerca su Hugging Face…"));
            await _searchRequest.RunAsync(
                ct => ModelDownloadClient.Current.SearchAsync(query, 30, ct),
                results =>
                {
                    _lastSearch.Clear();
                    _lastSearch.AddRange(results);
                    List<ModelSearchResult> filtered = FilterSearch();
                    RenderSearch(filtered);
                    _status.Text = results.Count == 0
                        ? T("No GGUF repositories matched.", "Nessun repository GGUF corrisponde.")
                        : filtered.Count + T(" shown of ", " mostrati su ") + results.Count + T(" repository result(s).", " risultati di repository.");
                },
                ex => _status.Text = UserFailureRecoveryMapper.Map(ex, T("Model search failed", "Ricerca dei modelli non riuscita")).FormatStatusLine(),
                () => SetBusy(false, _status.Text),
                () => !expectedRefreshGeneration.HasValue || expectedRefreshGeneration.Value == _refreshGeneration);
        }

        private List<ModelSearchResult> FilterSearch()
        {
            string selected = (_category.SelectedItem as ComboBoxItem)?.Tag as string ?? "All categories";
            IEnumerable<ModelSearchResult> query = _lastSearch;
            query = query.Where(r => ModelCategoryFilter.Matches(selected, r.Category));
            return query.OrderByDescending(r => r.Likes).ThenByDescending(r => r.Downloads).ToList();
        }

        private IReadOnlyList<RecommendedModel> _lastRecommendedModels = Array.Empty<RecommendedModel>();

        private UIElement BuildModelBadgeRow(IReadOnlyList<ModelBadge> badges)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            foreach (ModelBadge badge in badges)
            {
                var chip = new Border
                {
                    Padding = new Thickness(8, 2, 8, 3),
                    CornerRadius = new CornerRadius(10),
                    BorderThickness = new Thickness(1),
                    Opacity = badge.Tone == ModelBadgeTone.Neutral ? 0.85 : 1,
                    Child = new TextBlock
                    {
                        Text = badge.Text,
                        FontSize = 12,
                        FontWeight = badge.Tone == ModelBadgeTone.Caution
                            ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal
                    }
                };
                ToolTipService.SetToolTip(chip, badge.Explanation);
                AutomationProperties.SetName(chip, badge.Text + ". " + badge.Explanation);
                row.Children.Add(chip);
            }
            return row;
        }

        private void RenderRecommended(IReadOnlyList<RecommendedModel> models)
        {
            _lastRecommendedModels = models;
            _recommended.Children.Clear();
            DateTime utcNow = DateTime.UtcNow;
            string? discovery = _firstAdvice is { OfflineMode: true } offlineAdvice
                ? T("Offline. ", "Offline. ") + FirstModelRecommendationPresenter.OfflineDiscoveryDate(offlineAdvice, StartItalian, utcNow)
                : FirstModelRecommendationPresenter.SavedDiscoveryDate(_firstAdvice, StartItalian, utcNow);
            if (discovery is not null)
                _recommended.Children.Add(new TextBlock
                {
                    Text = discovery, TextWrapping = TextWrapping.Wrap, Opacity = 0.78
                });
            // Simple mode speaks in badges; the numbers (parameters, quantization) stay behind Advanced.
            var fitByModel = models
                .Select(m => (Model: m, Verdict: ModelHardwareFitEstimator.Estimate(m.EstimatedSizeBytes, _hardware).Verdict))
                .ToList();
            foreach (RecommendedModel model in models)
            {
                ModelHardwareFitEstimate fit = ModelHardwareFitEstimator.Estimate(model.EstimatedSizeBytes, _hardware);
                var card = new StackPanel { Spacing = 7 };
                card.Children.Add(new TextBlock
                {
                    Text = model.Title,
                    FontSize = 16,
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                    TextWrapping = TextWrapping.Wrap
                });
                if (_isAdvancedMode)
                {
                    card.Children.Add(new TextBlock
                    {
                        Text = ModelCatalogText.Category(model.Category, StartItalian) + " · " + ModelCatalogText.Quant(model.ApproxParams, StartItalian) + " · ~" + FormatBytes(model.EstimatedSizeBytes)
                            + " · " + ModelFitVerdictWords.Of(fit.Verdict, StartItalian),
                        FontSize = 12, Opacity = 0.8, TextWrapping = TextWrapping.Wrap
                    });
                }
                else
                {
                    card.Children.Add(new TextBlock
                    {
                        Text = ModelCatalogText.Category(model.Category, StartItalian) + T(" · download about ", " · download di circa ") + FormatBytes(model.EstimatedSizeBytes),
                        FontSize = 12, Opacity = 0.8, TextWrapping = TextWrapping.Wrap
                    });
                    IReadOnlyList<ModelBadge> badges = ModelBadgePresenter.For(model, fit.Verdict, fitByModel, StartItalian);
                    if (badges.Count > 0) card.Children.Add(BuildModelBadgeRow(badges));
                }
                card.Children.Add(new TextBlock
                {
                    Text = ModelHubRowPresentation.CompactDescription(ModelCatalogText.Description(model.Id, model.Description, StartItalian)),
                    TextWrapping = TextWrapping.Wrap, MaxLines = 2, Opacity = 0.78
                });
                var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
                var choose = new Button { Content = T("Review download", "Controlla il download"), IsEnabled = _firstAdvice?.OfflineMode == false };
                choose.Click += async (_, _) => await ChooseRecommendedFileAsync(model);
                actions.Children.Add(choose);
                var details = new Button { Content = T("Details", "Dettagli") };
                AutomationProperties.SetName(details, T("Details for ", "Dettagli di ") + model.Title);
                details.Click += async (_, _) => await ShowModelDetailsAsync(model.Title,
                    new (string Label, string? Value)[]
                    {
                        (T("Description", "Descrizione"), ModelCatalogText.Description(model.Id, model.Description, StartItalian)),
                        (T("Category", "Categoria"), ModelCatalogText.Category(model.Category, StartItalian)),
                        (T("Parameters", "Parametri"), _isAdvancedMode ? model.ApproxParams : null),
                        (T("Suggested quantization", "Quantizzazione suggerita"), _isAdvancedMode ? model.ChosenQuant ?? model.QuantHint : null),
                        (T("Publisher last updated", "Ultimo aggiornamento del publisher"), model.PublisherUpdatedUtc?.ToLocalTime().ToString("g")),
                        (T("Public downloads", "Download pubblici"), model.PublisherDownloads?.ToString("N0")),
                        (T("Source signal", "Segnale dalla fonte"), model.PublisherTrending
                            ? T("Hugging Face trending feed; not a speed or quality test", "Tendenze Hugging Face: non è una prova di velocità o qualità") : null),
                        (T("Estimated download size", "Dimensione stimata del download"), FormatBytes(model.EstimatedSizeBytes)),
                        (T("Hardware fit estimate", "Stima di compatibilità hardware"), ModelHubRowPresentation.HardwareFit(fit.Verdict, fit.Summary)),
                        ("Repository", model.HuggingFaceRepoId)
                    });
                actions.Children.Add(details);
                card.Children.Add(actions);
                _recommended.Children.Add(new Border
                {
                    Padding = new Thickness(12), CornerRadius = new CornerRadius(8),
                    BorderThickness = new Thickness(1), Child = card
                });
            }
            if (models.Count == 0)
                _recommended.Children.Add(new TextBlock { Text = T("No compatible discovery recommendations are available.", "Nessun consiglio compatibile dalla ricerca modelli.") });
        }

        private void RenderSearch(IReadOnlyList<ModelSearchResult> results)
        {
            _results.Children.Clear();
            foreach (ModelSearchResult repo in results)
            {
                IReadOnlyList<ModelHubSplitSetPresentation.QuantChoiceOption> choices =
                    ModelHubSplitSetPresentation.BuildQuantChoiceOptions(repo.QuantChoices);
                bool fromFirstModelSetup = string.Equals(
                    repo.RepoId, _firstModelHandoffRepoId, StringComparison.OrdinalIgnoreCase);
                // Preserve the explicit first-use handoff. Otherwise do not fall back to an
                // arbitrary "balanced" quantisation when Core cannot establish a safe fit:
                // the user can still review all variants manually.
                int preferred = fromFirstModelSetup
                    ? ModelHubSplitSetPresentation.PreferredBalancedQuantChoiceIndex(
                        choices, _firstModelHandoffQuantHint)
                    : -1;
                int? pinnedOptionIndex = !fromFirstModelSetup && _manuallyReviewedQuantByRepo.TryGetValue(repo.RepoId, out var manual)
                    ? manual.FindCurrentOption(repo, choices) ?? -1 : null;
                ModelHubQuantAdvice.Advice quantAdvice = ModelHubQuantAdvice.Build(
                    choices, _hardware, PaRuX.Intelligence.QuantTask.Technical,
                    System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "it",
                    pinnedOptionIndex: pinnedOptionIndex,
                    kind: ModelHubQuantAdvice.LooksLikeMixtureOfExperts(repo.RepoId)
                        ? PaRuX.Intelligence.QuantModelKind.MixtureOfExperts : PaRuX.Intelligence.QuantModelKind.Dense);
                if (!fromFirstModelSetup && quantAdvice.PreferredIndex is int advised
                    && advised >= 0 && advised < choices.Count && choices[advised].CanDownload)
                    preferred = advised;
                bool canReviewDefault = preferred >= 0 && preferred < choices.Count && choices[preferred].CanDownload;

                var card = new StackPanel { Spacing = 7 };
                card.Children.Add(new TextBlock
                {
                    Text = repo.RepoId, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                    TextWrapping = TextWrapping.Wrap, FontSize = 15
                });
                card.Children.Add(new TextBlock
                {
                    Text = repo.Category + " · " + choices.Count + T(" GGUF option(s)", " opzioni GGUF"),
                    FontSize = 12, Opacity = 0.78
                });
                if (!fromFirstModelSetup && !canReviewDefault && choices.Count > 0)
                {
                    // No auto-recommendation is better than implying an unsafe
                    // full-GPU fit on a low-memory or unsupported backend.
                    var why = new TextBlock
                    {
                        Text = quantAdvice.Text
                            + (System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "it"
                                ? " Apri le opzioni di quantizzazione per scegliere manualmente."
                                : " Open quantization options to choose a file manually."),
                        FontSize = 12, Opacity = 0.82, TextWrapping = TextWrapping.Wrap
                    };
                    AutomationProperties.SetAutomationId(why, "ModelHub_QuantAdvice_Text");
                    card.Children.Add(why);
                }
                if (fromFirstModelSetup && !canReviewDefault && choices.Count > 0
                    && !string.IsNullOrWhiteSpace(_firstModelHandoffQuantHint))
                {
                    card.Children.Add(new TextBlock
                    {
                        Text = T("The suggested quantization does not match exactly one complete set. Open quantization options to choose a file manually.",
                            "La quantizzazione suggerita non corrisponde a un unico set completo. Apri le opzioni di quantizzazione per scegliere un file manualmente."),
                        FontSize = 12, Opacity = 0.82, TextWrapping = TextWrapping.Wrap
                    });
                }
                if (canReviewDefault)
                {
                    ModelHubSplitSetPresentation.QuantChoiceOption suggested = choices[preferred];
                    card.Children.Add(new TextBlock
                    {
                        Text = (fromFirstModelSetup ? T("Setup choice: ", "Scelta di configurazione: ") : T("Default to review: ", "Predefinito da controllare: "))
                            + suggested.Choice.Quantization
                            + (suggested.Choice.SizeBytes > 0
                                ? " · ~" + FormatBytes(suggested.Choice.SizeBytes)
                                : T(" · size not published", " · dimensione non pubblicata")),
                        FontSize = 12, Opacity = 0.82, TextWrapping = TextWrapping.Wrap
                    });
                    if (!fromFirstModelSetup && preferred == quantAdvice.PreferredIndex)
                    {
                        var why = new TextBlock
                        {
                            Text = quantAdvice.Text, FontSize = 12, Opacity = 0.72, TextWrapping = TextWrapping.Wrap
                        };
                        AutomationProperties.SetAutomationId(why, "ModelHub_QuantAdvice_Text");
                        card.Children.Add(why);
                    }
                }
                var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
                var review = new Button
                {
                    Content = T("Review download", "Controlla il download"),
                    IsEnabled = canReviewDefault
                };
                review.Click += async (_, _) =>
                {
                    if (!canReviewDefault) return;
                    try { await ChooseQuantChoiceAsync(repo.RepoId, choices[preferred].Choice, selectedRepositoryRevision: repo.RepositoryRevision); }
                    catch (Exception ex) { _status.Text = T("Could not review this model: ", "Impossibile controllare questo modello: ") + ex.Message; }
                    finally { SetBusy(false, _status.Text); }
                };
                actions.Children.Add(review);
                var variants = new Button
                {
                    Content = T("Quantization options", "Opzioni di quantizzazione"),
                    IsEnabled = choices.Count > 0
                };
                AutomationProperties.SetName(variants, T("Quantization options for ", "Opzioni di quantizzazione per ") + repo.RepoId);
                variants.Click += async (_, _) => await ReviewSearchVariantsAsync(repo, choices, preferred);
                actions.Children.Add(variants);
                card.Children.Add(actions);
                if (choices.Count == 0)
                    card.Children.Add(new TextBlock
                    {
                        Text = T("No GGUF variants were found.", "Nessuna variante GGUF trovata."), FontSize = 12, Opacity = 0.78
                    });
                _results.Children.Add(new Border
                {
                    Padding = new Thickness(12), CornerRadius = new CornerRadius(8),
                    BorderThickness = new Thickness(1), Child = card
                });
            }
            if (results.Count == 0)
                _results.Children.Add(new TextBlock
                {
                    Text = _lastSearch.Count == 0
                        ? T("Search for a model to compare available GGUF options.", "Cerca un modello per confrontare le opzioni GGUF disponibili.")
                        : T("No model matches the selected category.", "Nessun modello corrisponde alla categoria selezionata.")
                });
        }

        private async Task ChooseQuantChoiceAsync(string repoId, ModelQuantChoice choice,
            RecommendedModel? reviewedRecommendation = null, Func<bool>? recommendationIsCurrent = null,
            string? selectedRepositoryRevision = null)
        {
            SetBusy(true, "Preparing " + choice.Quantization + "…");
            ModelRepoDetails? details = null;
            bool detailsRetrieved = false;
            ManualGgufDownloadReview? exact = null;
            WorkflowQueueIdentity? manualCore = null;
            XamlRoot? reviewRoot = XamlRoot;
            int reviewGeneration = _refreshGeneration;
            ModelDownloadPlan plan;
            if (reviewedRecommendation is null && !CorporateMode.IsActive)
            {
                choice = ModelHubSplitSetPresentation.CaptureManualChoice(choice);
                RequireVisibleManualReview();
                await PaRuXServerController.Current.EnsureRunningAsync(null, CancellationToken.None);
                manualCore = PaRuXServerController.TryReadReviewedCoreIdentity() ?? throw ManualReviewUnavailable();
                RequireVisibleManualReview();
                try { exact = await ModelDownloadClient.Current.ReviewManualGgufAsync(manualCore, repoId, choice, CancellationToken.None); }
                catch (Exception ex) when (ex is HttpRequestException or LocalAiException or OperationCanceledException or System.Text.Json.JsonException)
                { throw ManualReviewUnavailable(); }
                plan = exact.Plan ?? throw ManualReviewUnavailable();
            }
            else
            {
                if (reviewedRecommendation is not null)
                {
                    RequireVisibleManualReview();
                    manualCore = PaRuXServerController.TryReadReviewedCoreIdentity() ?? throw RecommendationNoLongerMatches();
                }
                if (reviewedRecommendation is not null)
                {
                    RequireVisibleManualReview();
                    plan = await ModelDownloadClient.Current.ReviewGuidedTextWeightsAsync(manualCore!, repoId, choice, CancellationToken.None);
                    RequireVisibleManualReview();
                    details = new ModelRepoDetails { RepoId = plan.RepoId, Revision = plan.Revision, License = plan.TextWeightsPublisherDeclaredLicense };
                    detailsRetrieved = true;
                }
                else
                {
                    try
                    {
                        details = await ModelDownloadClient.Current.GetDetailsAsync(repoId, CancellationToken.None);
                        detailsRetrieved = true;
                    }
                    catch (Exception ex)
                    {
                        Log.Write("Model license metadata lookup failed for " + repoId + ": " + ex.Message);
                    }
                    plan = await ModelDownloadClient.Current.GetDownloadPlanAsync(
                        repoId, string.IsNullOrWhiteSpace(choice.Quantization) ? null : choice.Quantization,
                        choice.SetName, choice.Directory, choice.PartCount, CancellationToken.None);
                }
            }
            if (!plan.Complete)
                throw new InvalidOperationException("The selected set is incomplete at the source and cannot be downloaded.");
            if (!ModelRevisionIdentity.IsValid(plan.Revision))
                throw new InvalidOperationException("The repository did not provide a pinned revision for this set.");
            if (ModelRevisionIdentity.IsValid(details?.Revision)
                && !string.Equals(ModelRevisionIdentity.Normalize(details!.Revision), plan.Revision, StringComparison.Ordinal))
                throw new InvalidOperationException("The repository changed while the download plan was being prepared. Refresh the search and try again.");

            List<RecommendedModelPublisherFile>? expectedPublisherFiles = exact is null ? ReadReviewedRecommendationPins()
                : ModelHubSplitSetPresentation.PinExactPlan(repoId, choice, exact, selectedRepositoryRevision)
                    ?? throw ManualReviewUnavailable();

            if (_hardware == null) _hardware = await TryGetHardwareAsync(CancellationToken.None);
            DateTime fitReviewedUtc = DateTime.UtcNow;
            ModelHubGgufFitPresentation.Review footprints = ModelHubGgufFitPresentation.Inspect(
                plan, expectedPublisherFiles, exact?.Plan.Revision ?? reviewedRecommendation?.ProviderRevision);
            ModelHardwareFitEstimate fit = ModelHardwareFitEstimator.Estimate(footprints.TextWeightBytes, _hardware);
            string? observedTextFit = ModelDiscoverPolicy.DownloadPlanDedicatedFitLabel(
                footprints.TextWeightBytes, _hardware, StartItalian, fitReviewedUtc);
            string visionFit = plan.TextWeightsOnly
                ? T("This review downloads only text weights. It will not download a Vision projector.",
                    "Questa verifica scarica solo i pesi testuali. Non scaricherà alcun proiettore visivo.")
                : ModelHubGgufFitPresentation.DescribeVision(footprints, _hardware, StartItalian, fitReviewedUtc);
            var planContent = new StackPanel { Spacing = 8 };
            planContent.Children.Add(new TextBlock
            {
                Text = plan.SetName + " · " + plan.Quantization + " · " + plan.PartCount
                    + (plan.PartCount == 1 ? T(" part", " parte") : T(" parts", " parti"))
                    + T(" · download storage: ", " · spazio per il download: ") + FormatBytes(plan.TotalBytes),
                TextWrapping = TextWrapping.Wrap,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
            });
            planContent.Children.Add(new TextBlock
            {
                Text = T("Text-only capacity estimate: ", "Stima della capacità per il solo testo: ")
                    + ModelFitVerdictWords.Of(fit.Verdict, StartItalian) + " · " + fit.Summary
                    + (footprints.TextWeightBytes > 0
                        ? " · " + footprints.TextWeightBytes.ToString("N0", CultureInfo.CurrentCulture)
                            + T(" weight bytes", " byte di pesi") : string.Empty),
                TextWrapping = TextWrapping.Wrap
            });
            if (observedTextFit is not null)
                planContent.Children.Add(new TextBlock { Text = observedTextFit, TextWrapping = TextWrapping.Wrap });
            var visionEstimate = new TextBlock { Text = visionFit, TextWrapping = TextWrapping.Wrap };
            AutomationProperties.SetAutomationId(visionEstimate, "ModelHub_GgufReviewVisionFit");
            planContent.Children.Add(visionEstimate);
            planContent.Children.Add(new TextBlock
            {
                Text = expectedPublisherFiles is null
                    ? string.Join("\n", plan.Parts.Select(part => part.FileName + " · " + FormatBytes(part.SizeBytes)))
                    : T("Publisher revision: ", "Revisione del publisher: ") + plan.Revision + "\n"
                        + string.Join("\n", expectedPublisherFiles.Select(part => part.Path + " · " + FormatBytes(part.SizeBytes)
                            + " · SHA-256 " + part.Sha256)),
                TextWrapping = TextWrapping.Wrap,
                FontSize = 12,
                Opacity = 0.78
            });
            if (plan.Projector != null)
                planContent.Children.Add(new TextBlock
                {
                    Text = T("Vision projector · ", "Proiettore visione · ") + plan.Projector.FileName + " · " + FormatBytes(plan.Projector.SizeBytes),
                    TextWrapping = TextWrapping.Wrap,
                    FontSize = 12
                });
            if (!plan.TextWeightsOnly && !string.IsNullOrWhiteSpace(plan.TextOnlyNote))
                planContent.Children.Add(new TextBlock { Text = plan.TextOnlyNote, TextWrapping = TextWrapping.Wrap });

            ModelLicenseConsentPolicy.Decision licenseDecision = exact is null
                ? ModelLicenseConsentPolicy.Evaluate(details?.License, detailsRetrieved)
                : ModelLicenseConsentPolicy.Evaluate(exact.PublisherDeclaredLicense, metadataRetrieved: true, exact.MetadataObservedUtc);
            if (exact is not null)
            {
                planContent.Children.Add(new TextBlock
                {
                    Text = exact.PublisherDeclaredLicense is { } licence
                        ? T("Publisher-declared licence: ", "Licenza dichiarata dal publisher: ") + licence
                        : T("The publisher did not declare a licence.", "Il publisher non ha dichiarato una licenza."),
                    TextWrapping = TextWrapping.Wrap
                });
                if (exact.PublisherLicenseName is { } licenceName)
                    planContent.Children.Add(new TextBlock { Text = licenceName, TextWrapping = TextWrapping.Wrap });
                if (exact.PublisherLicenseLink is { } licenceLink)
                    planContent.Children.Add(new TextBlock { Text = licenceLink, TextWrapping = TextWrapping.Wrap });
                planContent.Children.Add(new TextBlock
                {
                    Text = T("Review again if Internet access changes or this review expires.", "Se cambia l’accesso a Internet o la verifica scade, rivedi il piano."),
                    TextWrapping = TextWrapping.Wrap
                });
            }

            var planDialog = new ContentDialog
            {
                Title = T("Review GGUF download plan", "Controlla il piano di download GGUF"),
                Content = exact is null ? planContent : new ScrollViewer
                    { Content = planContent, MaxHeight = 400, VerticalScrollBarVisibility = ScrollBarVisibility.Auto },
                PrimaryButtonText = T("Continue", "Continua"),
                CloseButtonText = T("Cancel", "Annulla"),
                DefaultButton = ContentDialogButton.Primary,
                XamlRoot = XamlRoot
            };
            if (exact is not null) RequireVisibleManualReview();
            else _ = ReadReviewedRecommendationPins();
            if (await planDialog.ShowAsync() != ContentDialogResult.Primary)
            {
                SetBusy(false, "Download cancelled.");
                return;
            }

            if (exact is not null) RequireVisibleManualReview();
            else _ = ReadReviewedRecommendationPins();
            int jobsStarted = 0;
            bool queued = await ModelLicenseConsentPrompt.ConfirmAndStartAtRevisionAsync(
                XamlRoot,
                repoId,
                plan.Parts.OrderBy(part => part.Index).First().FileName,
                licenseDecision,
                plan.Revision,
                async (_, licenseEvidence) =>
                {
                    if (exact is not null) RequireVisibleManualReview();
                    else
                    {
                        List<RecommendedModelPublisherFile>? currentPins = ReadReviewedRecommendationPins();
                        if (expectedPublisherFiles != null && (currentPins is null || !currentPins
                            .Select(pin => (pin.Path, pin.SizeBytes, pin.Sha256))
                            .SequenceEqual(expectedPublisherFiles.Select(pin => (pin.Path, pin.SizeBytes, pin.Sha256)))))
                            throw RecommendationNoLongerMatches();
                    }
                    SetBusy(true, "Starting " + plan.SetName + "…");
                    var startRequest = new ModelDownloadPlanRequest
                    {
                        RepoId = repoId,
                        Quantization = choice.Quantization,
                        SetName = choice.SetName,
                        Directory = choice.Directory,
                        PartCount = choice.PartCount,
                        Revision = plan.Revision,
                        ExpectedPublisherFiles = expectedPublisherFiles,
                        ManualReviewId = exact?.ReviewId,
                        LicenseEvidence = licenseEvidence
                    };
                    if (reviewedRecommendation is not null)
                    {
                        try
                        {
                            RequireVisibleManualReview();
                            jobsStarted = (await ModelDownloadClient.Current.StartReviewedTextWeightsPlanAsync(
                                manualCore!, startRequest, CancellationToken.None)).Count;
                            RequireVisibleManualReview();
                        }
                        catch (GuidedTextWeightsQuotaRefusedException)
                        {
                            try { ReadReviewedRecommendationPins(); }
                            catch (InvalidOperationException) { throw UnconfirmedTextWeights(); }
                            throw new InvalidOperationException(T(GuidedTextWeightsQuotaRefusedException.English,
                                GuidedTextWeightsQuotaRefusedException.Italian));
                        }
                        catch (Exception ex) when (ex is HttpRequestException or LocalAiException or OperationCanceledException
                            or System.Text.Json.JsonException or InvalidOperationException or InvalidDataException)
                        {
                            throw UnconfirmedTextWeights();
                        }
                    }
                    else if (exact is null)
                        jobsStarted = (await ModelDownloadClient.Current.StartDownloadPlanAsync(startRequest, CancellationToken.None)).Count;
                    else
                    {
                        try
                        {
                            ManualGgufDownloadReceipt receipt = await ModelDownloadClient.Current.StartManualGgufAsync(
                                manualCore!, startRequest, CancellationToken.None);
                            RequireVisibleManualReview();
                            if (!ModelHubSplitSetPresentation.MatchesExactManualReceipt(
                                receipt, exact.ReviewId, plan.Revision!, expectedPublisherFiles!))
                                throw new InvalidOperationException();
                            jobsStarted = receipt.Jobs.Count;
                        }
                        catch (Exception ex) when (ex is HttpRequestException or LocalAiException or OperationCanceledException
                            or System.Text.Json.JsonException or InvalidOperationException)
                        {
                            throw new InvalidOperationException(T(
                                "The exact download result could not be confirmed. Check the existing downloads before reviewing again.",
                                "Impossibile confermare l’esito esatto. Controlla i download esistenti prima di rivedere il piano."));
                        }
                    }
                });
            if (!queued)
            {
                SetBusy(false, "Download cancelled.");
                return;
            }

            _status.Text = jobsStarted == 0
                ? T("The existing set was verified. No download was needed.", "Il set esistente è stato verificato. Nessun download necessario.")
                : exact is not null || reviewedRecommendation is not null
                    ? T("Core confirmed this download request. See Downloads for the current result.",
                        "Core ha confermato la richiesta. Controlla l’esito attuale nei Download.")
                    : T("Queued the missing files for ", "Messi in coda i file mancanti per ") + plan.SetName + ".";
            await RefreshAllAsync();

            void RequireVisibleManualReview()
            {
                if (!IsLoaded || Visibility != Visibility.Visible || reviewRoot is null || !ReferenceEquals(reviewRoot, XamlRoot)
                    || reviewGeneration != _refreshGeneration || GamingManager.Current.IsActive
                    || manualCore is not null && PaRuXServerController.TryReadReviewedCoreIdentity() != manualCore)
                    throw ManualReviewUnavailable();
            }

            InvalidOperationException UnconfirmedTextWeights() => new(T(
                "The text-weight request could not be confirmed. Check Downloads before trying again.",
                "La richiesta dei pesi testuali non è stata confermata. Controlla i download prima di riprovare."));

            InvalidOperationException ManualReviewUnavailable() => new(T(
                "Core could not prepare the exact review from public publisher metadata. Refresh and review again. No download was requested.",
                "Core non ha potuto preparare la verifica esatta dai metadati pubblici. Aggiorna e rivedi il piano. Nessun download è stato richiesto."));

            List<RecommendedModelPublisherFile>? ReadReviewedRecommendationPins()
            {
                if (reviewedRecommendation is null) return null;
                RequireVisibleManualReview();
                if (recommendationIsCurrent?.Invoke() != true
                    || ModelHubSplitSetPresentation.PinDiscoveryPlan(reviewedRecommendation, choice, plan, details)
                        is not { } pins)
                    throw RecommendationNoLongerMatches();
                return pins;
            }
        }

        private InvalidOperationException RecommendationNoLongerMatches() => new(T(
            "The recommended model or its publisher files could not be confirmed. Refresh recommendations and review again. No download was requested.",
            "Non è stato possibile confermare il modello consigliato o i file del publisher. Aggiorna i consigli e controlla di nuovo. Nessun download è stato richiesto."));

        private void RenderMedia(
            IReadOnlyList<MediaCheckpointStatus> current,
            IReadOnlyList<RecommendedCheckpoint> recommendations,
            IReadOnlyList<ModelDownloadStatus> downloads)
        {
            if (RenderMediaCatalogue(current)) return;
            _media.Children.Clear();
            _media.Children.Add(new TextBlock
            {
                Text = T("PaRuX only recommends checkpoint variants verified compatible with the workflow family already wired for that role. An arbitrary diffusion model is not presented as a safe drop-in replacement.", "PaRuX consiglia solo varianti di checkpoint verificate come compatibili con la famiglia di workflow già collegata a quel ruolo. Un modello di diffusione qualsiasi non è presentato come sostituto sicuro."),
                TextWrapping = TextWrapping.Wrap,
                FontSize = 12,
                Opacity = 0.72
            });

            foreach (MediaCheckpointStatus status in current.OrderBy(s => s.Type, StringComparer.OrdinalIgnoreCase))
            {
                string label = status.Type switch { "image" => "Image", "video" => "Video", "edit" => "Image Edit", _ => status.Type };
                _media.Children.Add(new TextBlock
                {
                    Text = label + T(" · active: ", " · attivo: ") + (string.IsNullOrWhiteSpace(status.CurrentFile) ? T("not configured", "non configurato") : status.CurrentFile)
                        + " · " + MediaSelectionPresenter.SummarySource(status),
                    TextWrapping = TextWrapping.Wrap,
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
                });
            }

            foreach (RecommendedCheckpoint checkpoint in recommendations)
            {
                bool active = current.Any(s => string.Equals(s.Type, checkpoint.Type, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(s.CurrentFile, checkpoint.FileName, StringComparison.OrdinalIgnoreCase));
                ModelDownloadStatus? latest = downloads
                    .Where(d => string.Equals(d.FileName, checkpoint.FileName, StringComparison.OrdinalIgnoreCase))
                    .OrderByDescending(d => d.CreatedUtc)
                    .FirstOrDefault();

                var card = new StackPanel { Spacing = 4, Margin = new Thickness(0, 8, 0, 0) };
                card.Children.Add(new TextBlock
                {
                    Text = checkpoint.Title + " · " + checkpoint.Type + " · ~" + FormatBytes(checkpoint.EstimatedSizeBytes),
                    TextWrapping = TextWrapping.Wrap,
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
                });
                card.Children.Add(new TextBlock { Text = checkpoint.Description, TextWrapping = TextWrapping.Wrap, Opacity = 0.76 });
                if (latest != null)
                    card.Children.Add(new TextBlock { Text = T("Latest transfer: ", "Ultimo trasferimento: ") + latest.Status + (latest.VerificationStatus == null ? string.Empty : " · SHA-256 " + latest.VerificationStatus), FontSize = 12, Opacity = 0.72 });

                var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
                var download = new Button { Content = T("1. Download checkpoint", "1. Scarica il checkpoint"), IsEnabled = !active };
                download.Click += async (_, _) => await DownloadMediaCheckpointAsync(checkpoint, download);
                buttons.Children.Add(download);

                var activate = new Button { Content = active ? T("Active", "Attivo") : T("2. Activate downloaded", "2. Attiva il file scaricato"), IsEnabled = !active };
                activate.Click += async (_, _) => await ActivateMediaCheckpointAsync(checkpoint);
                buttons.Children.Add(activate);
                card.Children.Add(buttons);
                _media.Children.Add(card);
            }

            if (recommendations.Count == 0)
                _media.Children.Add(new TextBlock { Text = T("No additional verified same-family media checkpoint is currently recommended. The active workflow defaults remain available above.", "Al momento non è consigliato alcun altro checkpoint multimediale verificato della stessa famiglia. I valori predefiniti del workflow attivo restano disponibili sopra.") });
            RenderLegacyCheckpointCopy();
            RenderInstalledLoras();
        }

        private async Task DownloadMediaCheckpointAsync(RecommendedCheckpoint checkpoint, Button trigger,
            Func<bool>? isSearchCurrent = null)
        {
            if (isSearchCurrent?.Invoke() == false) return;
            // CreateDownloadAsync on the server awaits a real HEAD request to Hugging Face (to
            // learn the SHA-256/size) before it returns - confirmed live, this alone can take
            // several seconds. Without disabling immediately, the button stayed clickable that
            // whole time with no visible change, and an impatient re-click queued a second,
            // fully duplicate download of the same file. Disable and show status synchronously,
            // before the await, not after it.
            trigger.IsEnabled = false;
            SetBusy(true, "Checking repository terms for " + checkpoint.FileName + "…");
            try
            {
                if (!ModelRevisionIdentity.IsValid(checkpoint.Revision)
                    || checkpoint.Sha256 is not { Length: 64 } digest || !digest.All(char.IsAsciiHexDigit))
                    throw new InvalidOperationException(T("Refresh the catalogue to get a model with a verified publisher checksum.",
                        "Aggiorna il catalogo per ottenere un modello con checksum del publisher verificato."));

                async Task StartPinnedDownload(string revision, ModelDownloadLicenseEvidence licenseEvidence)
                {
                    if (isSearchCurrent?.Invoke() == false)
                        throw new InvalidOperationException(T("This search listing is no longer current. Search again to review it.",
                            "Il risultato non è più attuale. Ripeti la ricerca per rivederlo."));
                    var download = new ModelDownloadRequest
                    {
                        RepoId = checkpoint.HuggingFaceRepoId,
                        Revision = revision,
                        FileName = checkpoint.FileName,
                        DownloadUrl = checkpoint.DownloadUrl,
                        SizeBytes = checkpoint.EstimatedSizeBytes,
                        ExpectedSha256 = digest,
                        MediaCheckpointType = checkpoint.Type,
                        LicenseEvidence = licenseEvidence
                    };
                    ModelDownloadClient.PinRequestToRevision(download, revision);
                    await ModelDownloadClient.Current.StartDownloadAsync(download, CancellationToken.None);
                }

                var decision = ModelLicenseConsentPolicy.EvaluateCatalogue(checkpoint.License);
                bool queued = await ModelLicenseConsentPrompt.ConfirmAndStartAtRevisionAsync(
                    XamlRoot, checkpoint.HuggingFaceRepoId, checkpoint.FileName,
                    decision, checkpoint.Revision, StartPinnedDownload);
                if (!queued)
                {
                    trigger.IsEnabled = true;
                    SetBusy(false, "Download cancelled.");
                    return;
                }
                _status.Text = T("Queued " + checkpoint.FileName + ". Wait for it to finish downloading (see Downloads below), then use step 2, Activate downloaded.", "In coda: " + checkpoint.FileName + ". Attendi la fine del download (vedi Download qui sotto), poi usa il passaggio 2, Attiva il file scaricato.");
                await RefreshAllAsync();
            }
            catch (Exception ex)
            {
                _status.Text = T("Media checkpoint download failed: ", "Download del checkpoint multimediale non riuscito: ") + ex.Message;
                trigger.IsEnabled = true;
                SetBusy(false, _status.Text);
            }
        }

        private async Task ActivateMediaCheckpointAsync(RecommendedCheckpoint checkpoint)
        {
            try
            {
                SetBusy(true, "Activating " + checkpoint.Title + "…");
                MediaCheckpointStatus status = await ModelDownloadClient.Current.ActivateMediaCheckpointAsync(checkpoint, CancellationToken.None);
                _status.Text = checkpoint.Title + T(" is now active for ", " è ora attivo per ") + status.Type + ".";
                await RefreshAllAsync();
            }
            catch (Exception ex)
            {
                _status.Text = T("Activation failed. Download the checkpoint completely first. ", "Attivazione non riuscita. Scarica prima completamente il checkpoint. ") + ex.Message;
                SetBusy(false, _status.Text);
            }
        }

        private async Task ChooseRecommendedFileAsync(RecommendedModel recommendation, Func<bool>? stillOwnsSource = null)
        {
            FirstModelAdvice? reviewedAdvice = _firstAdvice;
            int reviewedGeneration = _refreshGeneration;
            ModelHubTab reviewedTab = _activeTab;
            XamlRoot? reviewedRoot = XamlRoot;
            WorkflowQueueIdentity? reviewedCore = PaRuXServerController.TryReadReviewedCoreIdentity();
            var reviewedSet = ModelHubSplitSetPresentation.BindPinnedDiscoverySet(recommendation);
            bool RecommendationIsCurrent() => IsLoaded && Visibility == Visibility.Visible
                && stillOwnsSource?.Invoke() != false
                && reviewedRoot is not null && ReferenceEquals(XamlRoot, reviewedRoot)
                && reviewedCore is not null && PaRuXServerController.TryReadReviewedCoreIdentity() == reviewedCore
                && reviewedGeneration == _refreshGeneration && reviewedTab == _activeTab
                && ModelHubSplitSetPresentation.IsCurrentDiscoveryRecommendation(
                    reviewedAdvice, _firstAdvice, recommendation, DateTimeOffset.UtcNow)
                && reviewedSet?.Matches(recommendation) == true;
            SetBusy(true, T("Preparing the exact publisher plan for ", "Preparazione del piano esatto del publisher per ") + recommendation.Title + "…");
            try
            {
                if (reviewedSet is null || !RecommendationIsCurrent()) throw RecommendationNoLongerMatches();
                // Search results are not authoritative for an already reviewed immutable set.
                // The exact guided endpoint independently verifies the current listing and the
                // original licence, revision and complete pins must still match before consent.
                await ChooseQuantChoiceAsync(reviewedSet.RepoId, reviewedSet.Choice, recommendation, RecommendationIsCurrent);
            }
            catch (Exception ex) { _status.Text = T("Could not resolve recommendation: ", "Impossibile risolvere il consiglio: ") + ex.Message; }
            finally { SetBusy(false, _status.Text); }
        }

        private async Task ChooseFileAsync(string repoId, IReadOnlyList<ModelFileOption> files, string? quantHint)
        {
            List<ModelFileOption> choices = files
                .Where(f => !f.FileName.Contains("mmproj", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(f => FilePreference(f.FileName, quantHint))
                .ThenBy(f => f.SizeBytes)
                .ToList();
            if (choices.Count == 0) throw new InvalidOperationException("No base-model GGUF files are available in this repository.");

            if (_hardware == null) _hardware = await TryGetHardwareAsync(CancellationToken.None);

            ModelRepoDetails? details = null;
            bool detailsRetrieved = false;
            try
            {
                details = await ModelDownloadClient.Current.GetDetailsAsync(repoId, CancellationToken.None);
                detailsRetrieved = true;
            }
            catch (Exception ex) { Log.Write("Model license metadata lookup failed for " + repoId + ": " + ex.Message); }
            ModelLicenseConsentPolicy.Decision licenseDecision = ModelLicenseConsentPolicy.Evaluate(details?.License, detailsRetrieved);

            var detailByName = (details?.Files ?? new List<ModelFileDetails>())
                .ToDictionary(f => f.FileName, StringComparer.OrdinalIgnoreCase);

            var list = new ListView
            {
                SelectionMode = ListViewSelectionMode.Single,
                Width = 960,
                Height = 350,
                HorizontalContentAlignment = HorizontalAlignment.Stretch
            };
            foreach (ModelFileOption file in choices)
            {
                detailByName.TryGetValue(file.FileName, out ModelFileDetails? meta);
                string quant = ModelHubRowPresentation.Quantization(file.FileName, meta?.Quantization);
                // SearchAsync's Hugging Face endpoint never returns a sibling size (confirmed live:
                // the list/search API omits size/lfs entirely, even with full=true), so file.SizeBytes
                // is always 0 here. GetDetailsAsync's single-repo lookup (now requesting blobs=true)
                // does return real sizes - prefer that when it has one, falling back to the search
                // result only if the detail lookup failed or didn't cover this file.
                // Corrected in place (not just read into a local) so the request this dialog's
                // "Download selected" eventually sends - and the download job's TotalBytes, which
                // RenderDownloads uses to show transfer progress at all - carry the real size too,
                // not just this row's display.
                if (meta?.SizeBytes is > 0 && file.SizeBytes <= 0) file.SizeBytes = meta.SizeBytes.Value;
                ModelHardwareFitEstimate fit = ModelHardwareFitEstimator.Estimate(file.SizeBytes, _hardware);
                var listItem = new ListViewItem
                {
                    Tag = file,
                    Content = VariantRow(
                        file.FileName,
                        quant,
                        file.SizeBytes,
                        HardwareFitLabel(fit),
                        VariantGuidance(file.FileName, quant, quantHint))
                };
                list.Items.Add(listItem);
            }
            list.SelectedIndex = 0;

            var content = new StackPanel { Spacing = 8 };
            content.Children.Add(new TextBlock { Text = repoId, TextWrapping = TextWrapping.Wrap, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
            content.Children.Add(new TextBlock
            {
                Text = licenseDecision.MetadataStatus
                    + T(" · revision: ", " · revisione: ") + (details?.Revision ?? T("unknown", "sconosciuta"))
                    + (string.IsNullOrWhiteSpace(details?.PipelineTag) ? string.Empty : T(" · pipeline: ", " · pipeline: ") + details.PipelineTag),
                TextWrapping = TextWrapping.Wrap,
                FontSize = 12,
                Opacity = 0.82
            });
            Uri? modelCardUri = ModelLicenseConsentPolicy.GetModelCardUri(repoId, details?.Revision);
            if (modelCardUri != null)
            {
                content.Children.Add(new HyperlinkButton
                {
                    Content = T("Review model card and repository terms", "Controlla la scheda del modello e i termini del repository"),
                    NavigateUri = modelCardUri,
                    HorizontalAlignment = HorizontalAlignment.Left
                });
            }
            if (!string.IsNullOrWhiteSpace(quantHint))
                content.Children.Add(new TextBlock { Text = T("Curated recommendation: ", "Consiglio selezionato: ") + quantHint + T(". Variants are ordered with the closest match first.", ". Le varianti sono ordinate con la più adatta per prima."), TextWrapping = TextWrapping.Wrap, Opacity = 0.72 });
            content.Children.Add(VariantHeader());
            content.Children.Add(list);
            content.Children.Add(new TextBlock
            {
                Text = T("Hardware fit is a conservative pre-download capacity estimate: GGUF weight size + runtime/KV/buffer headroom against the largest physical GPU and reserved system RAM. It intentionally does not invent an exact gpu-layer count. If aggregate VRAM across multiple adapters would fit but no single adapter does, PaRuX reports an explicit multi-GPU split requirement instead of treating VRAM as one pool.", "La compatibilità hardware è una stima prudente della capacità prima del download: dimensione dei pesi GGUF + margine per runtime/KV/buffer rispetto alla GPU fisica più grande e alla RAM di sistema riservata. Non inventa di proposito un numero esatto di layer GPU. Se la VRAM aggregata di più schede basterebbe ma nessuna scheda da sola ce la fa, PaRuX segnala un requisito esplicito di suddivisione multi-GPU invece di trattare la VRAM come un unico pool."),
                TextWrapping = TextWrapping.Wrap,
                FontSize = 12,
                Opacity = 0.72
            });

            content.Children.Add(new TextBlock
            {
                Text = T("Real throughput/context limits still depend on model architecture, selected runtime/backend and benchmark evidence. The transfer may be several GB; PaRuX requires the publisher's SHA-256 and exact size before downloading.", "I limiti reali di velocità e contesto dipendono ancora dall'architettura del modello, dal runtime/backend scelto e dalle misurazioni. Il trasferimento può pesare diversi GB; PaRuX richiede lo SHA-256 e la dimensione esatta del publisher prima del download."),
                TextWrapping = TextWrapping.Wrap,
                FontSize = 12,
                Opacity = 0.72
            });

            var dialog = new ContentDialog
            {
                Title = T("Compare GGUF variants", "Confronta le varianti GGUF"),
                Content = content,
                PrimaryButtonText = licenseDecision.RequiresReview ? T("Review terms & download", "Controlla i termini e scarica") : T("Download selected", "Scarica la selezione"),
                CloseButtonText = T("Cancel", "Annulla"),
                DefaultButton = ContentDialogButton.Primary,
                XamlRoot = XamlRoot,
                MaxWidth = 1040
            };
            // ContentDialog's own themed template clamps its content to a default MaxWidth (~548
            // effective px) regardless of what width the content inside asks for - confirmed live
            // via UI Automation: the variant list's row Grid measured a genuine 996 PHYSICAL px
            // (matching that ~548 epx default at this machine's 200% scale), not the 900-1060 the
            // ListView itself requested. That left barely enough of the row's actual width for
            // FILE/QUANT/SIZE, and the HARDWARE FIT/GUIDANCE columns (2.6 and 1.8 of 9.7 stars)
            // collapsed to a genuinely zero-size layout rect despite holding correct text. The
            // dialog's own ContentDialogMaxWidth theme resource, not just its MaxWidth property,
            // has to be overridden - the default template binds to that resource ahead of the
            // instance property.
            dialog.Resources["ContentDialogMaxWidth"] = 1040d;
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
            if (list.SelectedItem is not ListViewItem item || item.Tag is not ModelFileOption selected) return;

            ModelDownloadStatus? verifiedJob = null;
            bool queued = await ModelLicenseConsentPrompt.ConfirmAndStartAtRevisionAsync(
                XamlRoot,
                repoId,
                selected.FileName,
                licenseDecision,
                details?.Revision,
                async (revision, licenseEvidence) =>
                {
                    // The chooser dialog is already gone, and CreateDownloadAsync may await a real
                    // HEAD request; show progress only after any required licence review is accepted.
                    SetBusy(true, "Starting " + selected.FileName + "…");
                    var download = new ModelDownloadRequest
                    {
                        RepoId = repoId,
                        FileName = selected.FileName,
                        DownloadUrl = selected.DownloadUrl,
                        SizeBytes = selected.SizeBytes,
                        LicenseEvidence = licenseEvidence
                    };
                    ModelDownloadClient.PinRequestToRevision(download, revision);
                    verifiedJob = await ModelDownloadClient.Current.StartOfficialGgufDownloadAsync(download, CancellationToken.None);
                });
            if (!queued)
            {
                SetBusy(false, "Download cancelled.");
                return;
            }
            _status.Text = verifiedJob?.Status switch
            {
                "completed" => T("The existing file was verified. No download was needed.",
                    "Il file esistente è stato verificato. Nessun download necessario."),
                "failed" => verifiedJob.Error ?? T("The file could not be downloaded.", "Impossibile scaricare il file."),
                _ => T("Queued ", "In coda: ") + selected.FileName + "."
            };
            await RefreshAllAsync();
        }

        private static Grid VariantHeader() => VariantRow("FILE", "QUANT", 0, "HARDWARE FIT", "GUIDANCE", true);

        private static Grid VariantRow(
            string fileName,
            string quant,
            long sizeBytes,
            string hardwareFit,
            string guidance,
            bool header = false)
        {
            // HorizontalAlignment must be explicit Stretch, not left at its Grid default: a
            // ListViewItem's Content is measured for its own desired size first, and a Grid with
            // only Star columns reports back a desired width using each column's own content need
            // (not a true proportional split) unless it is told to actually stretch and fill
            // whatever width the ListViewItem arranges it at. Confirmed live via UI Automation
            // without this: FILE/QUANT/SIZE (columns 0-2) measured at their content width and ate
            // nearly the whole ~996px row, leaving HARDWARE FIT and GUIDANCE (columns 3-4) a
            // genuinely zero-size layout rect despite holding perfectly correct text.
            var grid = new Grid { ColumnSpacing = 10, Padding = new Thickness(4), HorizontalAlignment = HorizontalAlignment.Stretch };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(3.3, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.0, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.0, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(2.6, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.8, GridUnitType.Star) });

            AddCell(grid, 0, fileName, header);
            AddCell(grid, 1, quant, header);
            AddCell(grid, 2, header ? "SIZE" : FormatBytes(sizeBytes), header);
            AddCell(grid, 3, hardwareFit, header);
            AddCell(grid, 4, guidance, header);
            return grid;
        }

        private static void AddCell(Grid grid, int column, string text, bool header)
        {
            // TextWrapping.Wrap here used to leave the last two columns (HARDWARE FIT, GUIDANCE)
            // invisible with a genuinely zero-size layout rect - confirmed live via UI Automation:
            // their TextBlocks held perfectly correct text ("Excellent full-GPU fit...",
            // "Recommended match") but Grid's star-sizing pass let the earlier Wrap-enabled columns
            // measure at their full unwrapped single-line width instead of respecting their star
            // share, so FILE/QUANT/SIZE alone consumed ~900 of the row's ~996px and starved the
            // remaining two columns to nothing. Single-line ellipsis truncation (with the full text
            // still available as a tooltip) sidesteps that Grid/Wrap interaction entirely instead of
            // trying to out-guess it.
            var block = new TextBlock
            {
                Text = text,
                TextWrapping = TextWrapping.NoWrap,
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxLines = 1,
                FontSize = header ? 11 : 12,
                FontWeight = header ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal,
                Opacity = header ? 0.7 : 1
            };
            if (!header) ToolTipService.SetToolTip(block, text);
            Grid.SetColumn(block, column);
            grid.Children.Add(block);
        }

        private static string HardwareFitLabel(ModelHardwareFitEstimate fit)
        {
            string fitLabel = ModelHubRowPresentation.HardwareFit(fit.Verdict, fit.Summary);
            if (fit.Tier == ModelHardwareFitTier.Unknown) return fitLabel;
            string adapter = string.IsNullOrWhiteSpace(fit.PreferredGpuName) ? string.Empty : " · " + fit.PreferredGpuName;
            string footprint = fit.EstimatedRuntimeBytes > 0 ? " · est. " + FormatBytes(fit.EstimatedRuntimeBytes) : string.Empty;
            string capacity = fit.ApproximateGpuCapacityPercent > 0 && fit.Tier is ModelHardwareFitTier.PartialOffload or ModelHardwareFitTier.MultiGpuSplitPossible
                ? " · ~" + fit.ApproximateGpuCapacityPercent + (fit.UsesSharedSystemMemory
                    ? "% shared-memory aperture capacity"
                    : "% single-GPU capacity")
                : string.Empty;
            return fitLabel + adapter + footprint + capacity;
        }

        private static string VariantGuidance(string name, string quant, string? hint)
        {
            if (FilePreference(name, hint) >= 80) return T("Recommended match", "Consigliato");
            string q = (quant ?? string.Empty).ToUpperInvariant();
            if (q.Contains("Q8") || q.Contains("Q6")) return T("Higher precision · larger", "Precisione più alta · più grande");
            if (q.Contains("Q5")) return T("Quality-biased balance", "Equilibrio orientato alla qualità");
            if (q.Contains("Q4") || q.Contains("IQ4")) return T("Balanced local default", "Scelta equilibrata per uso locale");
            if (q.Contains("Q3") || q.Contains("IQ3")) return T("Lower memory", "Meno memoria");
            if (q.Contains("Q2") || q.Contains("IQ2")) return T("Minimum memory · more loss", "Memoria minima · più perdita di qualità");
            if (q.Contains("F16") || q.Contains("BF16")) return T("Full precision · very large", "Precisione piena · molto grande");
            return T("Check model card / benchmark", "Controlla la scheda del modello / benchmark");
        }

        private void RenderDownloads(IReadOnlyList<ModelDownloadStatus> jobs, ModelDownloadStatus? reviewed = null)
        {
            _downloads.Children.Clear();
            foreach (ModelDownloadStatus job in MediaDiscoverTransfer.DownloadsForReview(jobs, reviewed))
            {
                var row = new Grid { ColumnSpacing = 8 };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                string progress = ModelDownloadPresentationPolicy.ShowTransferBytes(job) ? " · " + FormatBytes(job.BytesDownloaded) + " / " + FormatBytes(job.TotalBytes) : string.Empty;
                string state = ModelDownloadPresentationPolicy.DescribeStatus(job);
                var text = new StackPanel { Spacing = 2 };
                text.Children.Add(new TextBlock
                {
                    Text = job.FileName + " · " + state + progress
                        + (string.IsNullOrWhiteSpace(job.VerificationStatus)
                            || (job.VerificationOnly && job.Status != ModelDownloadStatus.VerifiedExisting)
                            ? string.Empty : T(" · SHA-256 ", " · SHA-256 ") + job.VerificationStatus),
                    TextWrapping = TextWrapping.Wrap
                });
                string details = ModelDownloadPresentationPolicy.FormatDetails(job);
                if (details.Length > 0)
                    text.Children.Add(new TextBlock { Text = details, TextWrapping = TextWrapping.Wrap, FontSize = 12, Opacity = 0.78 });
                Grid.SetColumn(text, 0); row.Children.Add(text);
                if (PaRuX.Services.ModelDownloadStatusPolicy.CanPause(job.Status))
                {
                    var pause = new Button { Content = T("Pause", "Pausa") };
                    AutomationProperties.SetAutomationId(pause,
                        ModelDownloadPresentationPolicy.GetActionAutomationId("ModelHub", job.Id, "Pause"));
                    pause.Click += async (_, _) =>
                    {
                        try
                        {
                            await ModelDownloadClient.Current.PauseDownloadAsync(job.Id, CancellationToken.None);
                            _status.Text = T("Paused " + job.FileName + "; downloaded bytes are kept for resume.", "In pausa: " + job.FileName + "; i byte scaricati sono conservati per la ripresa.");
                            await RefreshAllAsync();
                        }
                        catch (Exception ex) { _status.Text = T("Pause failed: ", "Pausa non riuscita: ") + ex.Message; }
                    };
                    Grid.SetColumn(pause, 1); row.Children.Add(pause);
                }
                else if (PaRuX.Services.ModelDownloadStatusPolicy.CanResume(job))
                {
                    if (job.VerificationOnly)
                        AddExactLandedVerificationButton(job, row);
                    else
                    {
                        var resume = new Button { Content = T("Resume", "Riprendi") };
                        AutomationProperties.SetAutomationId(resume,
                            ModelDownloadPresentationPolicy.GetActionAutomationId("ModelHub", job.Id, "Resume"));
                        resume.Click += async (_, _) =>
                        {
                            try
                            {
                                await ModelDownloadClient.Current.StartDownloadAsync(new ModelDownloadRequest { ResumeFromDownloadId = job.Id }, CancellationToken.None);
                                _status.Text = T("Re-queued " + job.FileName + " from its preserved partial download.", "Rimesso in coda: " + job.FileName + " dal download parziale conservato.");
                                await RefreshAllAsync();
                            }
                            catch (Exception ex) { _status.Text = T("Resume failed: ", "Ripresa non riuscita: ") + ex.Message; }
                        };
                        Grid.SetColumn(resume, 1); row.Children.Add(resume);
                    }

                    if (PaRuX.Services.ModelDownloadStatusPolicy.CanRemove(job.Status, job.Id))
                    {
                        // Confirm first: this deletes the .partial bytes for real, unlike Pause which keeps them.
                        var remove = new Button { Content = T("Remove", "Rimuovi") };
                        AutomationProperties.SetAutomationId(remove,
                            ModelDownloadPresentationPolicy.GetActionAutomationId("ModelHub", job.Id, "Remove"));
                        remove.Click += async (_, _) =>
                        {
                            var confirm = new ContentDialog
                            {
                                Title = T("Remove this download?", "Rimuovere questo download?"),
                                Content = job.FileName + T(" and its partially downloaded bytes will be deleted. This cannot be undone.", " e i suoi byte scaricati parzialmente verranno eliminati. L'operazione non può essere annullata."),
                                PrimaryButtonText = T("Remove", "Rimuovi"),
                                CloseButtonText = T("Cancel", "Annulla"),
                                DefaultButton = ContentDialogButton.Close,
                                XamlRoot = XamlRoot
                            };
                            if (await confirm.ShowAsync() != ContentDialogResult.Primary) return;
                            try
                            {
                                await ModelDownloadClient.Current.RemoveDownloadAsync(job.Id, CancellationToken.None);
                                _status.Text = T("Removed ", "Rimosso: ") + job.FileName + ".";
                                await RefreshAllAsync();
                            }
                            catch (Exception ex) { _status.Text = T("Remove failed: ", "Rimozione non riuscita: ") + ex.Message; }
                        };
                        Grid.SetColumn(remove, 2); row.Children.Add(remove);
                    }
                }
                _downloads.Children.Add(row);
            }
            if (jobs.Count == 0) _downloads.Children.Add(new TextBlock { Text = T("No downloads yet.", "Nessun download ancora.") });
        }

        /// <summary>The incomplete split sets in the managed library, or null when the library could not be asked.
        /// A null is shown as "could not be checked", never as "none".</summary>
        private static async Task<List<ManagedModelInfo>?> TryGetIncompleteSplitSetsAsync(CancellationToken ct)
        {
            try { return await ModelDownloadClient.Current.ListIncompleteSplitSetsAsync(ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception) { return null; }
        }

        /// <summary>Shows incomplete sets as actionable rows. Resume replans the exact recorded choice;
        /// Remove uses the server's whole-set deletion behavior.</summary>
        private void RenderIncompleteSplitSets(List<ManagedModelInfo>? incompleteSets)
        {
            if (incompleteSets == null)
            {
                _installed.Children.Add(new TextBlock
                {
                    Text = T("Incomplete split models could not be checked. Refresh to try again.", "Impossibile controllare i modelli suddivisi incompleti. Aggiorna per riprovare."),
                    FontSize = 12,
                    Opacity = 0.72,
                    TextWrapping = TextWrapping.Wrap
                });
                return;
            }
            foreach (ManagedModelInfo incomplete in incompleteSets)
            {
                ModelHubSplitSetPresentation.IncompleteSetRow? presentation =
                    ModelHubSplitSetPresentation.BuildIncompleteSetRow(incomplete);
                if (presentation == null) continue;

                var row = new StackPanel { Spacing = 5, Margin = new Thickness(0, 4, 0, 4) };
                row.Children.Add(new TextBlock
                {
                    Text = T("Incomplete split model · ", "Modello suddiviso incompleto · ") + presentation.Title,
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                    TextWrapping = TextWrapping.Wrap
                });
                row.Children.Add(new TextBlock { Text = presentation.Note, FontSize = 12, Opacity = 0.82, TextWrapping = TextWrapping.Wrap });
                var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
                if (presentation.CanResume)
                {
                    var resume = new Button { Content = T("Resume", "Riprendi") };
                    resume.Click += async (_, _) =>
                    {
                        resume.IsEnabled = false;
                        try
                        {
                            await ChooseQuantChoiceAsync(presentation.RepoId!, new ModelQuantChoice
                            {
                                Quantization = presentation.Quantization ?? string.Empty,
                                SetName = presentation.SetName,
                                Directory = presentation.Directory ?? string.Empty,
                                IsSplit = true,
                                PartCount = incomplete.SplitSet!.PartCount,
                                Complete = true,
                                FilePaths = incomplete.SplitSet.PartFileNames
                            });
                        }
                        catch (Exception ex) { _status.Text = T("Resume failed: ", "Ripresa non riuscita: ") + ex.Message; }
                        finally { resume.IsEnabled = true; SetBusy(false, _status.Text); }
                    };
                    actions.Children.Add(resume);
                }
                else
                {
                    actions.Children.Add(new TextBlock
                    {
                        Text = T("Resume requires a recorded repository and set identity.", "La ripresa richiede un repository e un'identità del set registrati."),
                        FontSize = 12,
                        Opacity = 0.72,
                        VerticalAlignment = VerticalAlignment.Center
                    });
                }

                var remove = new Button { Content = T("Remove set", "Rimuovi il set") };
                remove.Click += async (_, _) =>
                {
                    var confirm = new ContentDialog
                    {
                        Title = T("Remove incomplete split set?", "Rimuovere il set suddiviso incompleto?"),
                        Content = T("This removes every part already present for " + presentation.Title + " from the PaRuX Managed Model Library.", "Questo rimuove ogni parte già presente di " + presentation.Title + " dalla libreria modelli gestita da PaRuX."),
                        PrimaryButtonText = T("Remove set", "Rimuovi il set"),
                        CloseButtonText = T("Cancel", "Annulla"),
                        DefaultButton = ContentDialogButton.Close,
                        XamlRoot = XamlRoot
                    };
                    if (await confirm.ShowAsync() != ContentDialogResult.Primary) return;
                    remove.IsEnabled = false;
                    try
                    {
                        await ModelDownloadClient.Current.DeleteManagedModelAsync(presentation.RemoveFileName, CancellationToken.None);
                        _status.Text = T("Removed incomplete set ", "Rimosso il set incompleto ") + presentation.Title + ".";
                        await RefreshAllAsync();
                    }
                    catch (Exception ex) { _status.Text = T("Remove failed: ", "Rimozione non riuscita: ") + ex.Message; }
                    finally { remove.IsEnabled = true; }
                };
                actions.Children.Add(remove);
                row.Children.Add(actions);
                _installed.Children.Add(row);
            }
        }

        private void RenderInstalled(IReadOnlyList<ManagedModelInfo> models)
        {
            _installed.Children.Clear();
            foreach (ManagedModelInfo model in models.OrderBy(m => m.Alias ?? m.FileName, StringComparer.OrdinalIgnoreCase))
            {
                ModelHardwareFitEstimate fit = ModelHardwareFitEstimator.Estimate(model.SizeBytes, _hardware);
                string displayName = string.IsNullOrWhiteSpace(model.Alias) ? model.FileName : model.Alias;
                string? savedDecodeBadge = ModelHubRowPresentation.InstalledSavedDecodeBadge(model, StartItalian);
                var card = new StackPanel { Spacing = 7 };
                card.Children.Add(new TextBlock
                {
                    Text = displayName, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                    FontSize = 15, TextWrapping = TextWrapping.Wrap
                });
                card.Children.Add(new TextBlock
                {
                    Text = FormatBytes(model.SizeBytes) + " · " + ModelFitVerdictWords.Of(fit.Verdict, StartItalian)
                        + (savedDecodeBadge is { } history ? " · " + history : string.Empty),
                    FontSize = 12, Opacity = 0.8, TextWrapping = TextWrapping.Wrap
                });
                var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
                var detailButton = new Button { Content = T("Details", "Dettagli") };
                AutomationProperties.SetName(detailButton, T("Details for installed model ", "Dettagli del modello installato ") + model.FileName);
                detailButton.Click += async (_, _) =>
                {
                    if (!_managedModels.Any(row => ReferenceEquals(row, model))
                        || !_installed.Children.OfType<Border>().Any(border => ReferenceEquals(border.Child, card))) return;
                    var reviewedDecode = ModelHubRowPresentation.InstalledSavedDecode(model, DateTime.UtcNow, StartItalian);
                    Uri? modelCardUri = null;
                    if (Uri.TryCreate(model.Provenance?.ModelCardUrl, UriKind.Absolute, out Uri? parsed)
                        && string.Equals(parsed.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
                        && string.Equals(parsed.Host, "huggingface.co", StringComparison.OrdinalIgnoreCase))
                        modelCardUri = parsed;
                    await ShowModelDetailsAsync(displayName,
                        new (string Label, string? Value)[]
                        {
                            (T("File name", "Nome del file"), model.FileName),
                            (T("Quantization", "Quantizzazione"), model.Quantization),
                            (T("Size", "Dimensione"), FormatBytes(model.SizeBytes)),
                            (T("Hardware fit estimate", "Stima di compatibilità hardware"), ModelHubRowPresentation.HardwareFit(fit.Verdict, fit.Summary)),
                            (T("Saved decode speed", "Velocità di decodifica salvata"), reviewedDecode.Detail),
                            (T("Recorded test scope", "Ambito del test registrato"), reviewedDecode.Scope),
                            ("Repository", model.RepoId),
                            (T("Provenance and verification", "Provenienza e verifica"), FormatModelProvenance(model.Provenance))
                        }, modelCardUri);
                };
                actions.Children.Add(detailButton);
                if (model.SplitSet is null && model.SizeBytes > 0 && model.LastWriteTimeUtc.Kind == DateTimeKind.Utc
                    && _isAdvancedMode && TryGetShortlistInventoryPeer() is { } aliasPeer)
                {
                    var alias = new Button { Content = T("Edit display alias…", "Modifica alias…") };
                    AutomationProperties.SetName(alias, T("Edit display alias for ", "Modifica alias per ") + model.FileName);
                    AutomationProperties.SetAutomationId(alias, "ModelHub_Installed_EditDisplayAlias");
                    alias.Click += async (_, _) => await EditInstalledAliasAsync(model, card, aliasPeer, alias);
                    actions.Children.Add(alias);
                }
                var deleteButton = new Button { Content = T("Delete", "Elimina") };
                AutomationProperties.SetName(deleteButton, T("Delete model ", "Elimina il modello ") + model.FileName);
                string capturedFile = model.FileName;
                long capturedSize = model.SizeBytes;
                deleteButton.Click += async (_, _) =>
                {
                    deleteButton.IsEnabled = false;
                    (bool deleted, string message) = await ManagedModelDeleteFlow.RunAsync(XamlRoot, capturedFile, capturedSize);
                    _status.Text = message;
                    if (deleted) await RefreshAllAsync();
                    else deleteButton.IsEnabled = true;
                };
                actions.Children.Add(deleteButton);
                card.Children.Add(actions);
                _installed.Children.Add(new Border
                {
                    Padding = new Thickness(12), CornerRadius = new CornerRadius(8),
                    BorderThickness = new Thickness(1), Child = card
                });
            }
            if (models.Count == 0)
                _installed.Children.Add(new TextBlock { Text = T("No PaRuX-managed GGUF model is installed yet.", "Nessun modello GGUF gestito da PaRuX è ancora installato.") });
        }

        private bool _installedAliasReviewOpen;

        private async Task EditInstalledAliasAsync(ManagedModelInfo model, StackPanel card, WorkflowQueueIdentity peer, Button trigger)
        {
            long scope = _candidateUtilityStateVersion;
            object visit = _measuredShortlistVisit.Capture();
            string? oldAlias = model.Alias;
            var binding = new DiscoverLocalFile(model.FileName, model.FilePath, model.SizeBytes, model.LastWriteTimeUtc);
            bool OwnsVisit() => IsLoaded && Visibility == Visibility.Visible && _isAdvancedMode
                && _measuredShortlistVisit.Owns(visit, _activeTab == ModelHubTab.Text);
            bool IsCurrent() => OwnsVisit() && scope == _candidateUtilityStateVersion
                && trigger.IsLoaded && ReferenceEquals(trigger.XamlRoot, XamlRoot)
                && _installed.Children.OfType<Border>().Any(row => ReferenceEquals(row.Child, card))
                && TryGetShortlistInventoryPeer() == peer && PaRuXServerController.TryReadReviewedCoreIdentity() == peer
                && ReferenceEquals(ModelDiscoverPolicy.ResolveBoundInstalledFile(binding, _managedModels), model)
                && model.Alias == oldAlias;

            if (_installedAliasReviewOpen || !IsCurrent()) return;
            _installedAliasReviewOpen = true;
            trigger.IsEnabled = false;
            try
            {
                var input = new TextBox
                {
                    Header = T("New display alias (64 characters maximum)", "Nuovo alias da mostrare (massimo 64 caratteri)"),
                    Text = oldAlias ?? string.Empty
                };
                AutomationProperties.SetAutomationId(input, "ModelHub_Installed_DisplayAlias_TextBox");
                var validation = new TextBlock { TextWrapping = TextWrapping.Wrap };
                AutomationProperties.SetLiveSetting(validation, AutomationLiveSetting.Polite);
                var confirm = new ContentDialog
                {
                    Title = T("Edit display alias", "Modifica alias"),
                    XamlRoot = XamlRoot,
                    DefaultButton = ContentDialogButton.Close,
                    PrimaryButtonText = T("Save alias", "Salva alias"),
                    CloseButtonText = T("Cancel", "Annulla"),
                    Content = new StackPanel
                    {
                        Spacing = 8,
                        Children = {
                            new TextBlock { Text = binding.FileName, TextWrapping = TextWrapping.Wrap },
                            new TextBlock { Text = T(
                                "Leave blank to remove the alias. The model filename, settings and routing stay unchanged.",
                                "Lascia vuoto per rimuovere l'alias. Il nome del file, le impostazioni e l'instradamento non cambiano."),
                                TextWrapping = TextWrapping.Wrap },
                            input, validation
                        }
                    }
                };
                void Validate()
                {
                    bool valid = ManagedModelAliasText.TryNormalize(input.Text, out string? proposed);
                    confirm.IsPrimaryButtonEnabled = valid && proposed != oldAlias;
                    validation.Text = valid ? string.Empty : T(
                        "Enter a single-line alias of no more than 64 characters.",
                        "Inserisci un alias su una sola riga, al massimo 64 caratteri.");
                }
                input.TextChanged += (_, _) => Validate();
                Validate();
                ManagedModelAliasReview? accepted = null;
                confirm.PrimaryButtonClick += (_, args) =>
                {
                    if (!IsCurrent() || !ManagedModelAliasText.TryNormalize(input.Text, out string? proposed)
                        || proposed == oldAlias) { args.Cancel = true; return; }
                    accepted = new(binding.FileName, binding.SizeBytes, binding.LastWriteTimeUtc, oldAlias, proposed);
                };
                if (await confirm.ShowAsync() != ContentDialogResult.Primary || accepted is not { } review) return;
                if (!IsCurrent())
                {
                    if (OwnsVisit()) _status.Text = T("The installed model changed. Review it again.",
                        "Il modello installato è cambiato. Esaminalo di nuovo.");
                    return;
                }

                ManagedModelAliasReceipt receipt = await ModelDownloadClient.Current.SetReviewedAliasAsync(
                    review, peer, CancellationToken.None);
                if (!IsCurrent()) return;
                if (!ManagedModelAliasText.Confirms(review, receipt))
                    throw new InvalidDataException("Core did not confirm the reviewed alias.");
                model.Alias = receipt.Alias;
                RenderInstalled(_managedModels);
                _status.Text = receipt.Alias is null ? T("Display alias removed.", "Alias rimosso.")
                    : T("Display alias saved.", "Alias salvato.");
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                if (IsCurrent()) _status.Text = T("Could not confirm the alias. Refresh the model library before retrying.",
                    "Impossibile confermare l'alias. Aggiorna la libreria prima di riprovare.");
            }
            finally
            {
                _installedAliasReviewOpen = false;
                if (trigger.IsLoaded && OwnsVisit()) trigger.IsEnabled = true;
            }
        }

        private void SetBusy(bool value, string message)
        {
            _busy.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
            if (!string.IsNullOrWhiteSpace(message)) _status.Text = message;
            UpdateActivityBarVisibility();
        }

        private void UpdateActivityBarVisibility()
        {
            bool showStatus = _status.Visibility == Visibility.Visible && !string.IsNullOrWhiteSpace(_status.Text);
            _activityBar.Visibility = _busy.Visibility == Visibility.Visible || showStatus
                ? Visibility.Visible
                : Visibility.Collapsed;
        }

        private static int FilePreference(string name, string? hint)
        {
            int score = 0;
            if (!string.IsNullOrWhiteSpace(hint))
            {
                if (hint.Contains("IQ4_XS", StringComparison.OrdinalIgnoreCase) && name.Contains("IQ4_XS", StringComparison.OrdinalIgnoreCase)) score += 100;
                if (hint.Contains("Q4_K_M", StringComparison.OrdinalIgnoreCase) && name.Contains("Q4_K_M", StringComparison.OrdinalIgnoreCase)) score += 90;
                if (hint.Contains("Q8_0", StringComparison.OrdinalIgnoreCase) && name.Contains("Q8_0", StringComparison.OrdinalIgnoreCase)) score += 80;
                if (hint.Contains("Q4_0", StringComparison.OrdinalIgnoreCase) && name.Contains("Q4_0", StringComparison.OrdinalIgnoreCase)) score += 70;
            }
            if (name.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase)) score += 5;
            return score;
        }

        private static string FormatBytes(long value)
        {
            double bytes = Math.Max(0, value);
            string[] units = { "B", "KB", "MB", "GB", "TB" };
            int unit = 0;
            while (bytes >= 1024 && unit < units.Length - 1) { bytes /= 1024; unit++; }
            return bytes.ToString(unit == 0 ? "0" : "0.0") + " " + units[unit];
        }

        private static string FormatModelProvenance(ModelDownloadProvenance? provenance)
        {
            if (provenance == null)
                return "Provenance unknown — imported, installed before evidence tracking, or not recorded.";

            string identity = string.IsNullOrWhiteSpace(provenance.Revision)
                ? provenance.RepoId + " · revision unknown"
                : provenance.RepoId + " @ " + provenance.Revision[..Math.Min(8, provenance.Revision.Length)];
            string license = provenance.LicenseMetadataStatus switch
            {
                ModelLicenseMetadataStatus.Declared => "publisher declares " + provenance.PublisherDeclaredLicense + " (not independently verified)",
                ModelLicenseMetadataStatus.NotDeclared => "publisher licence not declared",
                ModelLicenseMetadataStatus.Unavailable => "publisher licence metadata unavailable at download time",
                _ => "licence metadata not recorded"
            };
            string review = provenance.ReviewRequired
                ? provenance.ReviewAcknowledged ? "review acknowledged for this download" : "review acknowledgement not recorded"
                : provenance.LicenseMetadataStatus == ModelLicenseMetadataStatus.NotProvided
                    ? "review state not recorded"
                    : "no extra review required";
            string integrity = provenance.IntegrityStatus == "verified"
                ? "provider SHA-256 matched at download time"
                : "no provider SHA-256 was available at download time";
            return "Download record (historical; current bytes are not cryptographically re-verified): "
                + identity + " · " + license + " · " + review + " · " + integrity;
        }

        public void SetCapabilityAcquisitionProposal(CapabilityAcquisitionProposal? proposal)
        {
            _currentCapabilityAcquisitionProposal = proposal;
            if (proposal == null || proposal.Outcome == CapabilityAcquisitionOutcome.DoNotOffer)
            {
                DismissCapabilityAcquireCard();
                return;
            }

            CapabilityAcquisitionPresentation presentation = CapabilityAcquisitionPresenter.Present(proposal);
            _capabilityAcquireTitle.Text = presentation.Title;
            AutomationProperties.SetName(_capabilityAcquireCard, presentation.Title);

            _capabilityAcquireReason.Text = presentation.Reason;
            _capabilityAcquireSize.Text = presentation.SizeText;

            _capabilityAcquireDownloadButton.Visibility = presentation.CanDownload ? Visibility.Visible : Visibility.Collapsed;
            _capabilityAcquireLaterButton.Visibility = Visibility.Visible;

            _capabilityAcquireCard.Visibility = Visibility.Visible;
            OverlayEscapeManager.Instance.Push(new OverlayDescriptor(
                "ModelHub_CapabilityAcquire_Card",
                OverlayKind.Dialog,
                isDismissibleOnEscape: true));
        }

        public void DismissCapabilityAcquireCard()
        {
            _capabilityAcquireCard.Visibility = Visibility.Collapsed;
            OverlayEscapeManager.Instance.Pop("ModelHub_CapabilityAcquire_Card");
        }

        private async Task OnCapabilityAcquireDownloadClickedAsync()
        {
            CapabilityAcquisitionProposal? proposal = _currentCapabilityAcquisitionProposal;
            if (proposal == null) return;

            if (string.IsNullOrWhiteSpace(proposal.RepoId) || string.IsNullOrWhiteSpace(proposal.FileName))
            {
                _status.Text = T("No download repository or file is specified for this capability.", "Per questa funzione non è indicato alcun repository o file da scaricare.");
                return;
            }

            _capabilityAcquireDownloadButton.IsEnabled = false;
            try
            {
                // Download runs only through the existing consent-before-start path; the card never starts a transfer on its own.
                bool queued = await ModelLicenseConsentPrompt.ConfirmAndStartRepositoryDownloadAsync(
                    XamlRoot,
                    proposal.RepoId,
                    proposal.FileName,
                    async (revision, licenseEvidence) =>
                    {
                        var download = new ModelDownloadRequest
                        {
                            RepoId = proposal.RepoId,
                            FileName = proposal.FileName,
                            DownloadUrl = !string.IsNullOrWhiteSpace(proposal.DownloadUrl)
                                ? proposal.DownloadUrl
                                : "https://huggingface.co/" + proposal.RepoId + "/resolve/" + revision + "/" + proposal.FileName,
                            SizeBytes = proposal.DownloadSizeBytes.GetValueOrDefault(),
                            LicenseEvidence = licenseEvidence
                        };
                        ModelDownloadClient.PinRequestToRevision(download, revision);
                        if (proposal.FileName.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase))
                            await ModelDownloadClient.Current.StartOfficialGgufDownloadAsync(download, CancellationToken.None);
                        else
                            await ModelDownloadClient.Current.StartDownloadAsync(download, CancellationToken.None);
                    });

                if (queued)
                {
                    DismissCapabilityAcquireCard();
                    _status.Text = T("Queued " + proposal.FileName + " for download after licence review.", "In coda per il download dopo la revisione della licenza: " + proposal.FileName + ".");
                    await RefreshAllAsync();
                }
            }
            catch (Exception ex)
            {
                _status.Text = T("Capability model download failed: ", "Download del modello della funzione non riuscito: ") + ex.Message;
            }
            finally
            {
                _capabilityAcquireDownloadButton.IsEnabled = true;
            }
        }
    }
}
