using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using PaRuX.Contracts;
using PaRuX.Services;
using Windows.Storage.Pickers;
using Windows.ApplicationModel.DataTransfer;

namespace PaRuX.Views
{
    /// <summary>
    /// Document search: the folders the person chose, their index state (progress, pause, cancel) and a search box that works
    /// with no language model loaded. Results carry page / sheet / slide citations and open the original file. Documents are
    /// only read. Reuses the existing RAG folder list; the index itself lives in the user's data root.
    /// </summary>
    public sealed class DocumentSearchView : UserControl
    {
        private static bool It => CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "it";
        private static string T(string en, string it) => It ? it : en;

        private readonly StackPanel _folders = new StackPanel { Spacing = 8 };
        private readonly TextBox _folderFilter = new TextBox
        {
            MinWidth = 0, MinHeight = 40, HorizontalAlignment = HorizontalAlignment.Stretch
        };
        private readonly TextBlock _folderPageText = new TextBlock
        {
            FontSize = 12, Opacity = 0.8, VerticalAlignment = VerticalAlignment.Center
        };
        private readonly Button _previousFolderPage = new Button { MinHeight = 40 };
        private readonly Button _nextFolderPage = new Button { MinHeight = 40 };
        private readonly DispatcherTimer _folderFilterDelay =
            new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(280) };
        private int _folderPageIndex;
        private int _folderPageCount;
        private (Button Button, XamlRoot Root, long Visit, string Filter, int RequestedPage)? _folderPagerFocus;
        private readonly TextBox _query = new TextBox { MinWidth = 0, MinHeight = 44, HorizontalAlignment = HorizontalAlignment.Stretch };
        private readonly ComboBox _mode = new ComboBox { MinWidth = 0, MinHeight = 44, HorizontalAlignment = HorizontalAlignment.Stretch };
        private readonly ComboBox _resultLimit = new() { MinWidth = 0, MinHeight = 40, HorizontalAlignment = HorizontalAlignment.Stretch };
        private readonly ComboBox _returnedResultOrder = new()
        {
            MinWidth = 0, MinHeight = 40, HorizontalAlignment = HorizontalAlignment.Stretch, Visibility = Visibility.Collapsed
        };
        private readonly DocumentSearchExcerptComparison _comparison = new();
        private readonly StackPanel _comparisonPanel = new() { Spacing = 8, Visibility = Visibility.Collapsed };
        private readonly Button _clearExcerptComparison = new();
        private readonly StackPanel _comparisonRows = new() { Spacing = 8 };
        private readonly TextBlock _comparisonStatus = new() { TextWrapping = TextWrapping.Wrap };
        private readonly StackPanel _results = new StackPanel { Spacing = 10 };
        private readonly TextBox _resultFilter = new()
        {
            MinWidth = 0, MinHeight = 40, MaxLength = DocumentSearchResultFilter.MaximumLength,
            HorizontalAlignment = HorizontalAlignment.Stretch, Visibility = Visibility.Collapsed
        };
        private readonly CheckBox _filterByExcerpt = new() { MinHeight = 40, Visibility = Visibility.Collapsed };
        private readonly CheckBox _matchAllExcerptTerms = new() { MinHeight = 40, Visibility = Visibility.Collapsed };
        private readonly Button _clearResultFilter = new() { MinHeight = 40, Visibility = Visibility.Collapsed };
        private readonly Button _clearDocumentGroup = new() { MinHeight = 40, Visibility = Visibility.Collapsed };
        private readonly CheckBox _hidePreviousVersions = new() { MinHeight = 40, Visibility = Visibility.Collapsed };
        private string? _selectedDocumentGroup;
        private readonly TextBlock _resultFilterStatus = new() { TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
        private readonly List<(string FileName, string Citation, DocumentSearchResultFilter.SearchableExcerpt Excerpt, Border Card, string? Group, Button? RestrictToGroup, bool Previous)> _resultRows = new();
        private sealed record ReturnedExcerptNavigation(string Group, bool Previous, StackPanel Panel, Button Back, Button Forward);
        private readonly Dictionary<Border, ReturnedExcerptNavigation> _returnedExcerptNavigation = new();
        private DocumentSearchOpenFeedback.ResultList? _displayedResults;
        private readonly TextBlock _status = new TextBlock { TextWrapping = TextWrapping.Wrap, Opacity = 0.8 };
        private readonly DispatcherTimer _poll = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        private List<RagSourceDto> _sources = new List<RagSourceDto>();
        private WorkflowQueueIdentity? _reviewedFolderCore;
        private readonly Dictionary<string, FolderRowUi> _rows = new Dictionary<string, FolderRowUi>();
        private readonly Dictionary<string, (DocumentSearchSourceIdentity Identity, KnowledgeSourceStatus Status)> _statusCache = new();
        private readonly List<DocumentSearchSourceIdentity> _rowOrder = new();
        private bool _refreshingFolders;
        private bool _folderRefreshRequestedByAction;
        private readonly TextBlock _searchScope = new() { TextWrapping = TextWrapping.Wrap, Opacity = 0.8 };
        private readonly Button _clearSearchScope = new() { MinHeight = 40, Visibility = Visibility.Collapsed };
        private DocumentSearchSourceIdentity? _selectedSearchSource;
        private CancellationTokenSource? _activeSearch;
        private readonly ContentControl _searchStop = new() { Visibility = Visibility.Collapsed };
        private readonly DocumentSearchOpenFeedback _openFeedback = new();
        private bool _hasSearchFeedback;
        private bool _shown;
        private long _folderVisit;
        private bool _fileImportPending;
        private readonly DocumentFileImportVisit _fileImportVisit = new();
        private readonly DocumentFolderIntakeVisit _folderIntakeVisit = new();
        private Action? _retireFolderRemoval;
        private Action? _recheckFolderRemoval;

        private sealed class FolderRowUi
        {
            public Border Container = null!;
            public TextBlock Status = null!;
            public TextBlock UpdateEvidence = null!;
            public TextBlock ControlStatus = null!;
            public TextBlock IssueReport = null!;
            public bool CanReviewIssues;
            public Button? ReviewIssues;
            public ProgressBar Progress = null!;
            public Panel Actions = null!;
            public Button Search = null!;
            public string ActionState = string.Empty;
            public Guid? ActionRevision;
            public ReviewedDocumentIndexProof? IndexReview;
            public WorkflowQueueIdentity? IndexReviewCore;
            public long ActionEpoch;
            public Guid? StopPendingRevision;
            public ReviewedDocumentIndexProof? RunControlReview;
            public object? RunControlPending;
            public (Guid Revision, long Deadline)? ResumePending;
        }

        public DocumentSearchView()
        {
            // Drag folders or files straight onto the page (like other document assistants). Transparent background so
            // empty areas are hit-testable drop targets too.
            Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Transparent);
            AllowDrop = true;
            DragOver += OnDocumentDragOver;
            Drop += OnDocumentDrop;

            var root = new StackPanel { Spacing = 16, Margin = new Thickness(24), MaxWidth = 1000,
                MinWidth = 0, HorizontalAlignment = HorizontalAlignment.Stretch };
            var title = new TextBlock { Text = T("Document search", "Ricerca documenti"), FontSize = 28, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold };
            AutomationProperties.SetHeadingLevel(title, AutomationHeadingLevel.Level1);
            root.Children.Add(title);
            var jumpToSearch = new Button { Content = T("Jump to document search", "Vai alla ricerca documenti"), MinHeight = 40 };
            AutomationProperties.SetAutomationId(jumpToSearch, "DocSearch_JumpToSearch_Button");
            jumpToSearch.Click += (_, _) => FocusDocumentControl(_query);
            root.Children.Add(jumpToSearch);
            root.Children.Add(new TextBlock
            {
                Text = T("Search the folders you choose. Everything stays on this PC; documents are only read, never changed. No AI model is needed to search.",
                    "Cerca nelle cartelle che scegli. Tutto resta su questo PC; i documenti vengono solo letti, mai modificati. Per cercare non serve nessun modello AI."),
                TextWrapping = TextWrapping.Wrap, Opacity = 0.82
            });

            var workbookPrivacy = new TextBlock
            {
                Text = T("Excel files added directly can include hidden worksheets in search. Choose a folder you’re authorized to index, and use a separate copy with any sensitive sheets and data removed.",
                    "La ricerca può includere i fogli nascosti dei file Excel aggiunti direttamente. Scegli una cartella che sei autorizzato a indicizzare e usa una copia separata da cui hai rimosso fogli e dati riservati."),
                TextWrapping = TextWrapping.Wrap, Opacity = 0.82
            };
            AutomationProperties.SetAutomationId(workbookPrivacy, "DocSearch_WorkbookPrivacy_Text");
            root.Children.Add(workbookPrivacy);
            root.Children.Add(GuidanceUi.Intro(WorkspaceGuideIds.Knowledge));
            root.Children.Add(GuidanceUi.TemplateRow("DocSearch_Template", WorkspaceTemplateCatalog.For(TemplateWorkspaces.Knowledge), t => { _query.Text = t.Prompt.Pick(); _query.Focus(FocusState.Programmatic); }));
            var foldersHeading = new TextBlock { Text = T("FOLDERS", "CARTELLE"), FontSize = 12,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Opacity = 0.72 };
            AutomationProperties.SetHeadingLevel(foldersHeading, AutomationHeadingLevel.Level2);
            root.Children.Add(foldersHeading);
            // 1,000 registered folders must not create 1,000 focusable
            // controls or fire a status HTTP call for each on every open.
            _folderFilter.PlaceholderText = T("Filter indexed folders by name or path", "Filtra le cartelle per nome o percorso");
            AutomationProperties.SetAutomationId(_folderFilter, "DocSearch_FolderFilter_TextBox");
            AutomationProperties.SetName(_folderFilter, T("Filter folders", "Filtra cartelle"));
            _folderFilter.TextChanged += (_, _) =>
            {
                _folderPagerFocus = null;
                _folderPageIndex = 0;
                _folderFilterDelay.Stop();
                if (_shown) _folderFilterDelay.Start();
            };
            root.Children.Add(_folderFilter);
            root.Children.Add(_folders);
            // The folder list sits in a vertical viewport. Keep the original
            // pager controls reachable when their measured DIPs no longer fit.
            var pager = new MediaOutputActionPanel();
            SetFolderActionLabel(_previousFolderPage, T("Previous", "Precedente"));
            SetFolderActionLabel(_nextFolderPage, T("Next", "Successiva"));
            _folderPageText.TextWrapping = TextWrapping.Wrap;
            AutomationProperties.SetAutomationId(_previousFolderPage, "DocSearch_PrevFolderPage_Button");
            AutomationProperties.SetAutomationId(_nextFolderPage, "DocSearch_NextFolderPage_Button");
            AutomationProperties.SetAutomationId(_folderPageText, "DocSearch_FolderPage_Text");
            _previousFolderPage.Click += async (_, _) => await NavigateFolderPageAsync(_previousFolderPage, -1);
            _nextFolderPage.Click += async (_, _) => await NavigateFolderPageAsync(_nextFolderPage, 1);
            pager.Children.Add(_previousFolderPage);
            pager.Children.Add(_folderPageText);
            pager.Children.Add(_nextFolderPage);
            root.Children.Add(pager);
            _folderFilterDelay.Tick += async (_, _) =>
            {
                _folderFilterDelay.Stop();
                if (_shown) await RefreshFoldersAsync(false, retryIfBusy: true);
            };
            var add = new Button { Content = T("Add folder…", "Aggiungi cartella…") };
            AutomationProperties.SetAutomationId(add, "DocSearch_AddFolder_Button");
            add.Click += async (_, _) => await AddFolderAsync();
            root.Children.Add(add);
            var addFiles = new Button { Content = T("Add files…", "Aggiungi file…"), MinHeight = 40 };
            AutomationProperties.SetAutomationId(addFiles, "DocSearch_AddFiles_Button");
            addFiles.Click += async (_, _) => await PickDocumentsAsync(addFiles);
            root.Children.Add(addFiles);

            var searchHeading = new TextBlock { Text = T("SEARCH", "RICERCA"), FontSize = 12,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Opacity = 0.72, Margin = new Thickness(0, 8, 0, 0) };
            AutomationProperties.SetHeadingLevel(searchHeading, AutomationHeadingLevel.Level2);
            root.Children.Add(searchHeading);
            var jumpToFolders = new Button { Content = T("Jump to indexed folders", "Vai alle cartelle indicizzate"), MinHeight = 40 };
            AutomationProperties.SetAutomationId(jumpToFolders, "DocSearch_JumpToFolders_Button");
            jumpToFolders.Click += (_, _) => FocusDocumentControl(_folderFilter);
            root.Children.Add(jumpToFolders);
            AutomationProperties.SetAutomationId(_searchScope, "DocSearch_SearchScope_Text");
            AutomationProperties.SetLiveSetting(_searchScope, AutomationLiveSetting.Polite);
            AutomationProperties.SetAutomationId(_clearSearchScope, "DocSearch_ClearScope_Button");
            _clearSearchScope.Content = T("Search all indexed folders", "Cerca in tutte le cartelle indicizzate");
            _clearSearchScope.Click += (_, _) => SetSearchScope(null);
            UpdateSearchScopeLabel();
            root.Children.Add(_searchScope);
            root.Children.Add(_clearSearchScope);
            _query.PlaceholderText = T("Words, a file name, or an exact code (e.g. ABC_1234)", "Parole, nome di un file o un codice esatto (es. ABC_1234)");
            AutomationProperties.SetAutomationId(_query, "DocSearch_Query_TextBox");
            AutomationProperties.SetName(_query, T("Search documents", "Cerca nei documenti"));
            _query.KeyDown += OnQueryKeyDown;
            _query.TextChanged += (_, _) => InvalidateEditedSearch();
            foreach ((string tag, string en, string it) in new[] { ("Auto", "Automatic", "Automatica"), ("Exact", "Exact", "Esatta"), ("Lexical", "Words", "Parole"), ("Hybrid", "Meaning + words", "Significato + parole") })
            {
                string label = T(en, it);
                var option = new ComboBoxItem
                {
                    Tag = tag,
                    HorizontalContentAlignment = HorizontalAlignment.Stretch,
                    Content = new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap }
                };
                AutomationProperties.SetName(option, label);
                _mode.Items.Add(option);
            }
            _mode.SelectedIndex = 0;
            _mode.SelectionChanged += (_, _) => InvalidateEditedSearch();
            AutomationProperties.SetAutomationId(_mode, "DocSearch_Mode_ComboBox");
            AutomationProperties.SetName(_mode, T("Search mode", "Modalità di ricerca"));
            var go = new Button { Style = (Style)Application.Current.Resources["AccentButtonStyle"], MinHeight = 44 };
            SetFolderActionLabel(go, T("Search", "Cerca"));
            AutomationProperties.SetAutomationId(go, "DocSearch_Search_Button");
            go.Click += async (_, _) => await SearchAsync();
            // Measure the localized controls instead of squeezing the mode
            // into a leftover Grid column. At narrow widths they stack in the
            // same keyboard order, with the same control and selection owners.
            root.Children.Add(_query);
            var searchActions = new MediaOutputActionPanel();
            AutomationProperties.SetAutomationId(searchActions, "DocSearch_SearchActions_Panel");
            searchActions.Children.Add(_mode);
            searchActions.Children.Add(go);
            root.Children.Add(searchActions);
            string limitLabel = T("Results per search", "Risultati per ricerca");
            _resultLimit.Header = limitLabel;
            AutomationProperties.SetName(_resultLimit, limitLabel);
            AutomationProperties.SetAutomationId(_resultLimit, "DocSearch_ResultLimit_ComboBox");
            AutomationProperties.SetHelpText(_resultLimit, T(
                "Applies the next time you select Search. The selected folder is unchanged.",
                "Si applica la prossima volta che selezioni Cerca. La cartella selezionata non cambia."));
            foreach (int number in DocumentSearchResultLimit.Choices)
                _resultLimit.Items.Add(number);
            _resultLimit.SelectedIndex = 0;
            _resultLimit.SelectionChanged += (_, _) => InvalidateEditedSearch();
            root.Children.Add(_resultLimit);
            root.Children.Add(_searchStop);
            AutomationProperties.SetAutomationId(_status, "DocSearch_Status_Text");
            AutomationProperties.SetLiveSetting(_status, AutomationLiveSetting.Polite);
            root.Children.Add(_status);
            var chatHint = new TextBlock
            {
                Text = T("To ask questions about these documents with cited answers, use Chat and switch on the Documents button next to the message box.",
                    "Per fare domande su questi documenti con risposte citate, usa la Chat e attiva il pulsante Documenti accanto alla casella del messaggio."),
                TextWrapping = TextWrapping.Wrap, Opacity = 0.7, FontSize = 12
            };
            AutomationProperties.SetAutomationId(chatHint, "DocSearch_ChatHint_Text");
            root.Children.Add(chatHint);
            void UpdateFilterLabel()
            {
                string filterLabel = _filterByExcerpt.IsChecked == true
                    ? T("Filter returned results by excerpt", "Filtra i risultati per estratto")
                    : T("Filter returned results by file or citation", "Filtra i risultati per file o citazione");
                _resultFilter.PlaceholderText = filterLabel;
                AutomationProperties.SetName(_resultFilter, filterLabel);
            }
            string excerptFilterLabel = T("Filter only within excerpts", "Filtra solo negli estratti");
            _filterByExcerpt.Content = new TextBlock { Text = excerptFilterLabel, TextWrapping = TextWrapping.Wrap };
            AutomationProperties.SetName(_filterByExcerpt, excerptFilterLabel);
            AutomationProperties.SetAutomationId(_filterByExcerpt, "DocSearch_FilterByExcerpt");
            AutomationProperties.SetHelpText(_filterByExcerpt, T(
                "Matches the available excerpt for each returned result, not the whole document. Expand a result to see more of its excerpt.",
                "Cerca nell’estratto disponibile di ogni risultato, non nell’intero documento. Espandi un risultato per vedere altro dell’estratto."));
            string allTermsLabel = T("Require every word in the excerpt", "Richiedi tutte le parole nell’estratto");
            _matchAllExcerptTerms.Content = new TextBlock { Text = allTermsLabel, TextWrapping = TextWrapping.Wrap };
            AutomationProperties.SetName(_matchAllExcerptTerms, allTermsLabel);
            AutomationProperties.SetAutomationId(_matchAllExcerptTerms, "DocSearch_MatchAllExcerptTerms");
            AutomationProperties.SetHelpText(_matchAllExcerptTerms, T(
                "Every space-separated term must appear in the same returned excerpt, in any order. With this off, the whole phrase is matched.",
                "Ogni termine separato da spazi deve comparire nello stesso estratto restituito, in qualsiasi ordine. Con l’opzione disattivata, si cerca la frase intera."));
            _matchAllExcerptTerms.Checked += (_, _) => ApplyReturnedResultFilter();
            _matchAllExcerptTerms.Unchecked += (_, _) => ApplyReturnedResultFilter();
            _filterByExcerpt.Checked += (_, _) => { UpdateFilterLabel(); ApplyReturnedResultFilter(); };
            _filterByExcerpt.Unchecked += (_, _) => { UpdateFilterLabel(); ApplyReturnedResultFilter(); };
            UpdateFilterLabel();
            AutomationProperties.SetAutomationId(_resultFilter, "DocSearch_ResultFilter_TextBox");
            AutomationProperties.SetLiveSetting(_resultFilterStatus, AutomationLiveSetting.Polite);
            AutomationProperties.SetAutomationId(_resultFilterStatus, "DocSearch_ResultFilterStatus_Text");
            _resultFilter.TextChanged += (_, _) => ApplyReturnedResultFilter();
            _clearResultFilter.Content = T("Clear result filter", "Azzera filtro risultati");
            AutomationProperties.SetAutomationId(_clearResultFilter, "DocSearch_ClearResultFilter_Button");
            _clearResultFilter.Click += (_, _) =>
            {
                if (!_shown || _displayedResults is not { } displayed || !_openFeedback.IsDisplayed(displayed)) return;
                _resultFilter.Text = string.Empty;
                _resultFilter.Focus(FocusState.Programmatic);
            };
            _clearDocumentGroup.Content = T("Clear document filter", "Azzera filtro documento");
            AutomationProperties.SetAutomationId(_clearDocumentGroup, "DocSearch_ClearDocumentFilter_Button");
            _clearDocumentGroup.Click += (_, _) =>
            {
                if (!_shown || _selectedDocumentGroup == null || _displayedResults is not { } displayed
                    || !_openFeedback.IsDisplayed(displayed)) return;
                _selectedDocumentGroup = null;
                _openFeedback.RetirePendingOpen();
                ApplyReturnedResultFilter();
                _resultFilter.Focus(FocusState.Programmatic);
            };
            string hidePreviousLabel = T("Hide previous indexed copies", "Nascondi le copie indicizzate precedenti");
            _hidePreviousVersions.Content = new TextBlock { Text = hidePreviousLabel, TextWrapping = TextWrapping.Wrap };
            AutomationProperties.SetName(_hidePreviousVersions, hidePreviousLabel);
            AutomationProperties.SetAutomationId(_hidePreviousVersions, "DocSearch_HidePreviousIndexedCopies");
            AutomationProperties.SetHelpText(_hidePreviousVersions, T(
                "Hides only results explicitly marked as previous. The remaining results are indexed text, not a check of the current file.",
                "Nasconde solo i risultati contrassegnati come precedenti. Gli altri risultati sono testo indicizzato, non una verifica del file corrente."));
            _hidePreviousVersions.Checked += (_, _) => ApplyReturnedResultFilter();
            _hidePreviousVersions.Unchecked += (_, _) => ApplyReturnedResultFilter();
            root.Children.Add(_filterByExcerpt);
            root.Children.Add(_matchAllExcerptTerms);
            root.Children.Add(_resultFilter);
            root.Children.Add(_clearResultFilter);
            root.Children.Add(_clearDocumentGroup);
            root.Children.Add(_hidePreviousVersions);
            root.Children.Add(_resultFilterStatus);
            string orderLabel = T("Order returned results", "Ordina i risultati restituiti");
            _returnedResultOrder.Header = orderLabel;
            AutomationProperties.SetName(_returnedResultOrder, orderLabel);
            AutomationProperties.SetAutomationId(_returnedResultOrder, "DocSearch_ResultOrder_Combo");
            AutomationProperties.SetHelpText(_returnedResultOrder, T(
                "Changes only the display order of these results. It does not search the index again.",
                "Cambia solo l’ordine di questi risultati. Non esegue un’altra ricerca nell’indice."));
            _returnedResultOrder.Items.Add(T("As returned by search", "Ordine della ricerca"));
            _returnedResultOrder.Items.Add(T("File name (A–Z)", "Nome file (A–Z)"));
            _returnedResultOrder.SelectedIndex = 0;
            _returnedResultOrder.SelectionChanged += (_, _) => ApplyReturnedResultOrder();
            root.Children.Add(_returnedResultOrder);
            AutomationProperties.SetAutomationId(_comparisonPanel, "DocSearch_ExcerptComparison");
            AutomationProperties.SetLiveSetting(_comparisonStatus, AutomationLiveSetting.Polite);
            _clearExcerptComparison.Content = T("Clear excerpt comparison", "Azzera confronto estratti");
            AutomationProperties.SetAutomationId(_clearExcerptComparison, "DocSearch_ClearExcerptComparison_Button");
            _clearExcerptComparison.Click += (_, _) =>
            {
                if (!_shown || _displayedResults is not { } displayed || !_openFeedback.IsDisplayed(displayed)) return;
                _comparison.Clear();
                RefreshExcerptComparison();
                _resultFilter.Focus(FocusState.Programmatic);
            };
            _comparisonPanel.Children.Add(_comparisonStatus);
            _comparisonPanel.Children.Add(_clearExcerptComparison);
            _comparisonPanel.Children.Add(_comparisonRows);
            root.Children.Add(_comparisonPanel);
            root.Children.Add(_results);

            Content = new ScrollViewer
            {
                Content = root, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollMode = ScrollMode.Disabled, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
            };
            _poll.Tick += async (_, _) => { if (!UiPollCadence.IsWindowHidden()) await RefreshFoldersAsync(false); };
            Unloaded += (_, _) => OnHidden();
        }

        private void FocusDocumentControl(Control target)
        {
            if (XamlRoot is not { } root) return;
            bool IsCurrent() => _shown && IsLoaded && Visibility == Visibility.Visible
                && ReferenceEquals(XamlRoot, root) && ReferenceEquals(target.XamlRoot, root);
            // Move focus only. A navigation shortcut cannot change the active
            // folder scope or dispatch Search/Index on its owner's behalf.
            if (IsCurrent() && target.Focus(FocusState.Programmatic) && IsCurrent())
                target.StartBringIntoView();
        }

        private async Task NavigateFolderPageAsync(Button outgoing, int direction)
        {
            if (!_shown || !IsLoaded || Visibility != Visibility.Visible || XamlRoot is not { } root
                || !outgoing.IsLoaded || !outgoing.IsEnabled || !ReferenceEquals(outgoing.XamlRoot, root)) return;
            int requested = _folderPageIndex + direction;
            if (requested < 0 || requested >= _folderPageCount) return;
            _folderPagerFocus = outgoing.FocusState == FocusState.Keyboard
                && ReferenceEquals(FocusManager.GetFocusedElement(root), outgoing)
                ? (outgoing, root, _folderVisit, _folderFilter.Text, requested) : null;
            _folderPageIndex = requested;
            await RefreshFoldersAsync(false, retryIfBusy: true);
        }

        private void ApplyFolderPager(DocumentSourcePage page)
        {
            bool previousEnabled = page.PageIndex > 0;
            bool nextEnabled = page.PageIndex + 1 < page.PageCount;
            var request = _folderPagerFocus;
            _folderPagerFocus = null;
            if (request is { } anchor && _shown && IsLoaded && Visibility == Visibility.Visible
                && anchor.Visit == _folderVisit && anchor.Filter == _folderFilter.Text
                && anchor.RequestedPage == page.PageIndex && ReferenceEquals(XamlRoot, anchor.Root)
                && ReferenceEquals(anchor.Button.XamlRoot, anchor.Root) && anchor.Button.IsLoaded
                && anchor.Button.FocusState == FocusState.Keyboard
                && ReferenceEquals(FocusManager.GetFocusedElement(anchor.Root), anchor.Button))
            {
                Button? reverse = ReferenceEquals(anchor.Button, _nextFolderPage) && !nextEnabled && previousEnabled
                    ? _previousFolderPage
                    : ReferenceEquals(anchor.Button, _previousFolderPage) && !previousEnabled && nextEnabled
                        ? _nextFolderPage : null;
                if (reverse is { IsLoaded: true, Visibility: Visibility.Visible }
                    && ReferenceEquals(reverse.XamlRoot, anchor.Root))
                {
                    // Enable and transfer keyboard focus before disabling the outgoing button.
                    reverse.IsEnabled = true;
                    reverse.Focus(FocusState.Keyboard);
                }
            }
            _previousFolderPage.IsEnabled = previousEnabled;
            _nextFolderPage.IsEnabled = nextEnabled;
        }

        public async void OnShown()
        {
            _shown = true;
            _openFeedback.Resume();
            ApplyReturnedResultOrder();
            ApplyReturnedResultFilter();
            await RefreshFoldersAsync(true, retryIfBusy: true);
        }

        /// <summary>Explicit lifecycle hook: Collapsed WinUI pages may stay loaded.</summary>
        public void OnHidden()
        {
            _shown = false;
            _folderVisit++;
            foreach (FolderRowUi row in _rows.Values) ClearIssueReport(row);
            _fileImportVisit.Retire();
            _folderIntakeVisit.Retire();
            _folderPagerFocus = null;
            foreach (FolderRowUi row in _rows.Values)
            {
                if (row.ResumePending is null) continue;
                row.ResumePending = null;
                row.ControlStatus.Visibility = Visibility.Collapsed;
                row.ControlStatus.Text = string.Empty;
            }
            _retireFolderRemoval?.Invoke();
            _poll.Stop();
            _folderFilterDelay.Stop();
            if (_activeSearch is not null)
            {
                _hasSearchFeedback = false;
                _status.Text = "";
            }
            _openFeedback.Suspend();
            RefreshExcerptComparison();
            CancelPendingSearch();
        }

        private async Task RefreshFoldersAsync(bool reload, bool retryIfBusy = false)
        {
            // Timer ticks and user actions can overlap. Keep the existing folder
            // rows and keyboard focus; only refresh their text and progress.
            if (_refreshingFolders)
            {
                if (retryIfBusy) _folderRefreshRequestedByAction = true;
                return;
            }
            _refreshingFolders = true;
            long folderVisit = _folderVisit;
            XamlRoot? root = XamlRoot;
            bool IsCurrent() => !App.IsShuttingDown && _shown && _folderVisit == folderVisit
                && (root is null || ReferenceEquals(root, XamlRoot));
            try
            {
                if (reload)
                {
                    WorkflowQueueIdentity? current = PaRuXServerController.TryReadReviewedCoreIdentity();
                    List<RagSourceDto>? initial = null;
                    if (current is null)
                    {
                        // Retain ordinary startup/display, but not a proof from the unattested list.
                        initial = await RagClient.Current.ListSourcesAsync(CancellationToken.None);
                        current = PaRuXServerController.TryReadReviewedCoreIdentity();
                    }
                    if (!IsCurrent()) return;
                    List<RagSourceDto> observed = current is null ? initial!
                        : await KnowledgeClient.Current.ListReviewedFoldersAsync(current, CancellationToken.None);
                    if (!IsCurrent() || (current is not null && PaRuXServerController.TryReadReviewedCoreIdentity() != current)) return;
                    if (_reviewedFolderCore != current) _statusCache.Clear();
                    _reviewedFolderCore = current;
                    _sources = observed;
                    _recheckFolderRemoval?.Invoke();
                    var valid = new HashSet<string>(_sources.Select(x => x.Id), StringComparer.Ordinal);
                    foreach (string obsolete in _statusCache.Keys.Where(x => !valid.Contains(x)).ToArray())
                        _statusCache.Remove(obsolete);
                }
                // Source registry listing remains complete, but the management
                // page builds no more than 40 folder controls. The full
                // registry stays searchable by name/path and disabled sources
                // remain reachable for management.
                if (_selectedSearchSource is { } selected && !selected.IsAvailable(_sources))
                    ShowUnavailableSearchScope();
                DocumentSourcePage page = DocumentSourcePicker.Filter(
                    _sources, _folderFilter.Text, _folderPageIndex, includeDisabled: true);
                _folderPageIndex = page.PageIndex;
                _folderPageText.Text = page.TotalMatches.ToString("N0") + T(" folders · page ", " cartelle · pagina ")
                    + (page.PageIndex + 1) + "/" + page.PageCount;
                _folderPageCount = page.PageCount;
                ApplyFolderPager(page);
                // Status is queried only for visible sources, and then only
                // for running jobs until the next explicit refresh.
                var pending = page.Visible.Where(source => reload
                    || !_statusCache.TryGetValue(source.Id, out var cached)
                    || cached.Identity != DocumentSearchSourceIdentity.Capture(source)
                    || cached.Status.State is "running" or "paused").ToArray();
                WorkflowQueueIdentity? reviewedCore = _reviewedFolderCore;
                using var limiter = new SemaphoreSlim(4);
                var updated = await Task.WhenAll(pending.Select(async source =>
                {
                    await limiter.WaitAsync().ConfigureAwait(false);
                    try
                    {
                        KnowledgeSourceStatus status = await KnowledgeClient.Current.StatusAsync(source.Id, reviewedCore, CancellationToken.None).ConfigureAwait(false);
                        return (Source: source, Status: status);
                    }
                    finally { limiter.Release(); }
                }));
                if (!IsCurrent() || (reviewedCore is not null && PaRuXServerController.TryReadReviewedCoreIdentity() != reviewedCore)) return;
                foreach (var item in updated)
                    _statusCache[item.Source.Id] = (DocumentSearchSourceIdentity.Capture(item.Source), item.Status);
                var states = page.Visible.Where(source => _statusCache.TryGetValue(source.Id, out var cached)
                        && cached.Identity == DocumentSearchSourceIdentity.Capture(source))
                    .Select(source => (Source: source, Status: _statusCache[source.Id].Status)).ToArray();
                // Rebuild a row if its ID is reused for another path or registration.
                // Its click handler must never carry the older displayed identity.
                DocumentSearchSourceIdentity[] newOrder = states.Select(item =>
                    DocumentSearchSourceIdentity.Capture(item.Source)).ToArray();
                bool rowsChanged = !_rowOrder.SequenceEqual(newOrder);
                if (rowsChanged)
                {
                    _retireFolderRemoval?.Invoke();
                    _folders.Children.Clear();
                    _rows.Clear();
                    _rowOrder.Clear();
                    foreach (var item in states)
                    {
                        FolderRowUi row = FolderRow(item.Source);
                        _rows.Add(item.Source.Id, row);
                        _rowOrder.Add(DocumentSearchSourceIdentity.Capture(item.Source));
                        _folders.Children.Add(row.Container);
                    }
                }
                if (states.Length == 0)
                {
                    _folders.Children.Clear();
                    _folders.Children.Add(new TextBlock
                    {
                        Text = _sources.Count == 0
                            ? T("No folder yet. Add one to start.", "Nessuna cartella. Aggiungine una per iniziare.")
                            : T("No matching folder. Try another name or clear the filter.",
                                "Nessuna cartella corrispondente. Prova un altro nome o cancella il filtro."),
                        Opacity = 0.75, TextWrapping = TextWrapping.Wrap
                    });
                }
                bool running = false;
                var freshIds = new HashSet<string>(updated.Select(item => item.Source.Id), StringComparer.Ordinal);
                foreach (var item in states)
                {
                    // Updating every completed row on each 2-second tick caused
                    // expensive text layout even though those values did not
                    // change. Preserve those controls and their keyboard focus.
                    if (rowsChanged || reload || freshIds.Contains(item.Source.Id))
                        UpdateFolderRow(_rows[item.Source.Id], item.Source, item.Status, reviewedCore);
                    FolderRowUi row = _rows[item.Source.Id];
                    running |= KnowledgeIndexRunControl.ShouldPoll(item.Status.State, item.Status.ControlRevision,
                        row.StopPendingRevision);
                    if (row.ResumePending is { } resume
                        && KnowledgeIndexRunControl.ShouldPollForResume(item.Status.State, item.Status.ControlRevision,
                            resume.Revision, Environment.TickCount64, resume.Deadline))
                        running = true;
                }
                if (running && _shown) _poll.Start(); else _poll.Stop();
            }
            catch (Exception ex)
            {
                if (IsCurrent())
                    _status.Text = T("Could not reach the PaRuX Core: ", "Impossibile raggiungere il Core PaRuX: ") + ex.Message;
            }
            finally
            {
                _refreshingFolders = false;
                if (_folderRefreshRequestedByAction)
                {
                    _folderRefreshRequestedByAction = false;
                    _ = RefreshFoldersAsync(true);
                }
            }
        }

        private static void SetFolderActionLabel(Button button, string text)
        {
            button.Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap };
            AutomationProperties.SetName(button, text);
        }

        private FolderRowUi FolderRow(RagSourceDto source)
        {
            var row = new FolderRowUi();
            var panel = new StackPanel { Spacing = 6 };
            panel.Children.Add(new TextBlock
            {
                Text = source.FolderPath,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                TextTrimming = TextTrimming.CharacterEllipsis,
                TextWrapping = TextWrapping.Wrap
            });
            row.Status = new TextBlock { FontSize = 12, Opacity = 0.8, TextWrapping = TextWrapping.Wrap };
            AutomationProperties.SetAutomationId(row.Status, "DocSearch_FolderStatus_" + source.Id);
            row.UpdateEvidence = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
            AutomationProperties.SetAutomationId(row.UpdateEvidence, "DocSearch_FolderUpdateEvidence_" + source.Id);
            row.ControlStatus = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
            AutomationProperties.SetAutomationId(row.ControlStatus, "DocSearch_FolderControlStatus_" + source.Id);
            AutomationProperties.SetLiveSetting(row.ControlStatus, AutomationLiveSetting.Polite);
            row.IssueReport = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
            AutomationProperties.SetAutomationId(row.IssueReport, "DocSearch_FolderIssuesReport_" + source.Id);
            AutomationProperties.SetLiveSetting(row.IssueReport, AutomationLiveSetting.Polite);
            row.Progress = new ProgressBar { Visibility = Visibility.Collapsed, Height = 4, Maximum = 1 };
            AutomationProperties.SetAutomationId(row.Progress, "DocSearch_FolderProgress_" + source.Id);
            // The same reviewed action elements keep their order and retain
            // focus; changing a constraint only remeasures and arranges them.
            row.Actions = new MediaOutputActionPanel();
            panel.Children.Add(row.Status);
            panel.Children.Add(row.UpdateEvidence);
            panel.Children.Add(row.Progress);
            panel.Children.Add(row.Actions);
            panel.Children.Add(row.ControlStatus);
            panel.Children.Add(row.IssueReport);
            row.Search = new Button { Content = T("Search this folder", "Cerca in questa cartella"), MinHeight = 40 };
            AutomationProperties.SetAutomationId(row.Search, "DocSearch_SelectScope_" + source.Id);
            DocumentSearchSourceIdentity identity = DocumentSearchSourceIdentity.Capture(source);
            row.Search.Click += (_, _) =>
            {
                if (!_shown || !row.Search.IsEnabled || !_rows.TryGetValue(identity.Id, out var activeRow)
                    || !ReferenceEquals(activeRow, row) || !identity.IsAvailable(_sources)) return;
                SetSearchScope(identity);
            };
            panel.Children.Add(row.Search);
            row.Container = new Border { Padding = new Thickness(12), CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1), Child = panel };
            return row;
        }

        private static void ClearIssueReport(FolderRowUi row)
        {
            row.IssueReport.Visibility = Visibility.Collapsed;
            row.IssueReport.Text = string.Empty;
            if (row.ReviewIssues is { } button)
                SetFolderActionLabel(button, T("Review indexing issues", "Controlla problemi di indicizzazione"));
        }

        private void AddFolderIssuesAction(FolderRowUi row, DocumentSearchSourceIdentity identity,
            ReviewedDocumentIndexProof proof, WorkflowQueueIdentity core, long epoch)
        {
            var button = new Button { MinHeight = 40 };
            string caption = T("Review indexing issues", "Controlla problemi di indicizzazione");
            SetFolderActionLabel(button, caption);
            AutomationProperties.SetAutomationId(button, "DocSearch_ReviewFolderIssues_" + identity.Id);
            button.Click += async (_, _) =>
            {
                if (!button.IsEnabled) return;
                XamlRoot? root = XamlRoot;
                Func<bool> visit = CaptureFileImportVisit();
                long folderVisit = _folderVisit;
                bool Current() => !App.IsShuttingDown && visit() && _shown && _folderVisit == folderVisit
                    && root is not null && row.Container.IsLoaded && row.Container.Visibility == Visibility.Visible
                    && ReferenceEquals(row.Container.XamlRoot, root) && row.ActionEpoch == epoch
                    && row.IndexReview == proof && row.IndexReviewCore == core
                    && _reviewedFolderCore == core && PaRuXServerController.TryReadReviewedCoreIdentity() == core
                    && _rows.TryGetValue(identity.Id, out FolderRowUi? shown) && ReferenceEquals(shown, row)
                    && _sources.Where(item => item.Id == identity.Id).Take(2).ToArray() is [var source]
                    && DocumentSearchSourceIdentity.Capture(source) == identity;
                if (!Current()) return;
                if (row.IssueReport.Visibility == Visibility.Visible)
                {
                    ClearIssueReport(row);
                    SetFolderActionLabel(button, caption);
                    return;
                }

                button.IsEnabled = false;
                string message;
                try
                {
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                    ReviewedDocumentIssues report = await KnowledgeClient.Current.ReadReviewedFolderIssuesAsync(core,
                        identity, proof, timeout.Token);
                    message = T("Indexing issues: ", "Problemi di indicizzazione: ") + report.Total.ToString("N0")
                        + (report.Sample.Count < report.Total
                            ? T(" · Showing a limited sample.", " · È mostrato un campione limitato.") : string.Empty);
                    foreach (ReviewedDocumentIssue issue in report.Sample)
                    {
                        string label = issue.Label == "." ? T("This folder", "Questa cartella") : issue.Label;
                        message += "\n" + label + " · " + DescribeIssue(issue.Kind);
                    }
                }
                catch (Exception)
                {
                    message = T("The completed scan’s issues could not be confirmed.", "Impossibile confermare i problemi della scansione completata.");
                }
                finally
                {
                    if (row.ActionEpoch == epoch && ReferenceEquals(row.ReviewIssues, button)) button.IsEnabled = true;
                }
                if (!Current()) return;
                row.IssueReport.Text = message;
                row.IssueReport.Visibility = Visibility.Visible;
                SetFolderActionLabel(button, T("Hide indexing issues", "Nascondi problemi di indicizzazione"));
            };
            row.ReviewIssues = button;
            row.Actions.Children.Add(button);
        }

        private static string DescribeIssue(string kind) => kind switch
        {
            "access" => T("Access unavailable", "Accesso non disponibile"),
            "changed" => T("Changed during indexing", "Modificato durante l’indicizzazione"),
            "failed" => T("Could not index", "Impossibile indicizzare"),
            "folder" => T("Folder unavailable", "Cartella non disponibile"),
            "io" => T("Could not read", "Impossibile leggere"),
            "metadata-only" => T("Metadata only", "Solo metadati"),
            "partial" => T("Partly indexed", "Indicizzato in parte"),
            "skipped" => T("Skipped", "Ignorato"),
            "skipped(policy)" => T("Skipped by policy", "Ignorato per criterio di sicurezza"),
            "truncated" => T("Only part of the text was retained", "È stata conservata solo una parte del testo"),
            _ => T("Unknown issue", "Problema sconosciuto")
        };

        private void UpdateFolderRow(FolderRowUi row, RagSourceDto source, KnowledgeSourceStatus st, WorkflowQueueIdentity? reviewedCore)
        {
            string state = st.State switch
            {
                "running" => T("Indexing", "Indicizzazione"),
                "paused" => T("Paused", "In pausa"),
                "done" => DocumentIndexStatusEvidence.CompletedLabel(st.Failed, st.Problems, st.IndexEvidence, UiText.IsItalian),
                "cancelled" => T("Stopped", "Interrotta"),
                "failed" => T("Failed", "Non riuscita"),
                _ => DocumentIndexStatusEvidence.IdleLabel(st.Files, st.Chunks, st.IndexEvidence, UiText.IsItalian)
            };
            string page = st.CurrentPage is > 0 && st.TotalPages is > 0
                ? T(" · PDF page ", " · PDF pagina ") + st.CurrentPage.Value.ToString("N0")
                    + "/" + st.TotalPages.Value.ToString("N0")
                : st.State == "running" && !string.IsNullOrWhiteSpace(st.Current)
                    ? " · " + st.Current : string.Empty;
            row.Status.Text = state
                + (!source.Enabled ? T(" · Disabled for Chat", " · Disattivata per la Chat") : string.Empty)
                + " · " + st.Files + T(" documents", " documenti")
                + " · " + st.Chunks + T(" passages", " passaggi")
                + (st.Problems > 0 ? " · " + st.Problems + T(" need attention", " da controllare") : string.Empty)
                + page;
            string? evidence = st.IndexEvidence?.Summary(st.State == "done", UiText.IsItalian);
            row.UpdateEvidence.Text = evidence ?? string.Empty;
            row.UpdateEvidence.Visibility = evidence is null ? Visibility.Collapsed : Visibility.Visible;
            row.Search.IsEnabled = source.Enabled;
            row.Progress.Visibility = st.State == "running" ? Visibility.Visible : Visibility.Collapsed;
            bool hasPages = st.CurrentPage is > 0 && st.TotalPages is > 0;
            row.Progress.IsIndeterminate = !hasPages;
            if (hasPages)
            {
                row.Progress.Maximum = st.TotalPages!.Value;
                row.Progress.Value = Math.Min(st.CurrentPage!.Value, st.TotalPages.Value);
            }

            if (row.ResumePending is { } resume && !KnowledgeIndexRunControl.ShouldPollForResume(
                    st.State, st.ControlRevision, resume.Revision, Environment.TickCount64, resume.Deadline))
            {
                row.ResumePending = null;
                if (st.State == "paused" && st.ControlRevision == resume.Revision)
                    row.ControlStatus.Text = T("Indexing is still paused. The resume request did not confirm a restart.",
                        "L’indicizzazione è ancora in pausa. La richiesta di ripresa non ha confermato il riavvio.");
                else
                {
                    row.ControlStatus.Visibility = Visibility.Collapsed;
                    row.ControlStatus.Text = string.Empty;
                }
            }

            bool canReviewIssues = st.State == "done" && st.Problems > 0 && st.CanReviewIndexIssues
                && st.IndexReview is not null && reviewedCore is not null;
            // Avoid destroying/recreating focused buttons on each polling tick.
            if (row.ActionState == st.State && row.ActionRevision == st.ControlRevision
                && row.IndexReview == st.IndexReview && row.RunControlReview == st.RunControlReview
                && row.IndexReviewCore == reviewedCore && row.CanReviewIssues == canReviewIssues) return;
            ClearIssueReport(row);
            row.ReviewIssues = null;
            row.CanReviewIssues = canReviewIssues;
            row.IndexReview = st.IndexReview;
            bool controlScopeChanged = row.IndexReviewCore != reviewedCore;
            bool controlDisplayChanged = row.ActionState != st.State || (row.RunControlReview is null && st.RunControlReview is not null);
            row.IndexReviewCore = reviewedCore;
            row.RunControlReview = st.RunControlReview;
            row.RunControlPending = null;
            row.ActionState = st.State;
            row.ActionEpoch++;
            if (controlScopeChanged || row.ActionRevision != st.ControlRevision)
            {
                row.StopPendingRevision = null;
                row.ResumePending = null;
                row.ControlStatus.Visibility = Visibility.Collapsed;
                row.ControlStatus.Text = string.Empty;
            }
            else if (controlDisplayChanged && row.StopPendingRevision is null && row.ResumePending is null)
            {
                row.ControlStatus.Visibility = Visibility.Collapsed;
                row.ControlStatus.Text = string.Empty;
            }
            row.ActionRevision = st.ControlRevision;
            row.Actions.Children.Clear();
            string id = source.Id;
            Button B(string text, string autoId, Func<Task> action, bool refresh = true)
            {
                var button = new Button { MinHeight = 40 };
                SetFolderActionLabel(button, text);
                AutomationProperties.SetAutomationId(button, autoId + "_" + id);
                button.Click += async (_, _) =>
                {
                    button.IsEnabled = false;
                    try { await action(); }
                    catch (Exception ex) { _status.Text = ex.Message; }
                    finally
                    {
                        button.IsEnabled = true;
                        if (refresh) await RefreshFoldersAsync(true, retryIfBusy: true);
                    }
                };
                return button;
            }
            if (st.State is "running" or "paused")
            {
                if (KnowledgeIndexRunControl.CanShowStop(st.State, st.ControlRevision) && st.ControlRevision is Guid bound
                    && reviewedCore is { } exactCore && st.RunControlReview is { } review
                    && DocumentSearchSourceIdentity.Capture(source) is { } identity
                    && identity.RegistrationFingerprint == review.Registration)
                {
                    bool pause = st.State == "running";
                    long actionEpoch = row.ActionEpoch;
                    Func<bool> visit = CaptureFileImportVisit();
                    XamlRoot? root = XamlRoot;
                    Button pauseResume = B(pause ? T("Pause", "Pausa") : T("Resume", "Riprendi"),
                        pause ? "DocSearch_Pause" : "DocSearch_Resume", () => RequestControlAsync(pause ? "pause" : "resume"), refresh: false);
                    Button stop = B(T("Stop", "Ferma"), "DocSearch_Cancel", () => RequestControlAsync("stop"), refresh: false);
                    row.Actions.Children.Add(pauseResume);
                    row.Actions.Children.Add(stop);

                    bool OwnsVisibleControl() => !App.IsShuttingDown && visit() && root is not null
                        && row.Container.IsLoaded && row.Container.Visibility == Visibility.Visible
                        && ReferenceEquals(root, row.Container.XamlRoot) && _reviewedFolderCore == exactCore
                        && PaRuXServerController.TryReadReviewedCoreIdentity() == exactCore
                        && row.ActionEpoch == actionEpoch && row.ActionRevision == bound && row.RunControlReview == review
                        && _rows.TryGetValue(id, out FolderRowUi? current) && ReferenceEquals(row, current)
                        && _sources.Where(item => item.Id == id).Take(2).ToArray() is [var match]
                        && DocumentSearchSourceIdentity.Capture(match) == identity;

                    async Task RequestControlAsync(string action)
                    {
                        if (!OwnsVisibleControl() || row.RunControlPending is not null || row.StopPendingRevision == bound) return;
                        object pending = new();
                        row.RunControlPending = pending;
                        try
                        {
                            await KnowledgeClient.Current.ControlReviewedFolderAsync(exactCore, identity, review, bound,
                                action, OwnsVisibleControl, CancellationToken.None);
                            if (!OwnsVisibleControl() || row.RunControlPending != pending) return;
                            if (action == "stop")
                            {
                                row.StopPendingRevision = bound;
                                row.ResumePending = null;
                                row.ControlStatus.Text = T("Stop requested. Waiting for the folder status to confirm indexing has ended.",
                                    "Interruzione richiesta. In attesa che lo stato della cartella confermi la fine dell'indicizzazione.");
                            }
                            else if (action == "resume")
                            {
                                row.ResumePending = (bound, Environment.TickCount64 + KnowledgeIndexRunControl.ResumeObservationMilliseconds);
                                row.ControlStatus.Text = T("Resume requested. Waiting for indexing to restart.",
                                    "Ripresa richiesta. In attesa che l’indicizzazione riparta.");
                            }
                            else row.ControlStatus.Text = T("Pause requested. Waiting for the folder status.",
                                "Pausa richiesta. In attesa dello stato della cartella.");
                            row.ControlStatus.Visibility = Visibility.Visible;
                            // Continue the existing same-Core status cadence. No reload or Core startup.
                            _poll.Start();
                        }
                        catch (Exception)
                        {
                            if (!OwnsVisibleControl() || row.RunControlPending != pending) return;
                            row.ControlStatus.Text = T("Cannot confirm this request. Refresh the folder status before retrying.",
                                "Impossibile confermare la richiesta. Aggiorna lo stato della cartella prima di riprovare.");
                            row.ControlStatus.Visibility = Visibility.Visible;
                        }
                        finally
                        {
                            if (row.RunControlPending == pending) row.RunControlPending = null;
                        }
                    }
                }
            }
            else
            {
                var identity = DocumentSearchSourceIdentity.Capture(source);
                ReviewedDocumentIndexProof? review = st.IndexReview;
                long actionEpoch = row.ActionEpoch;
                row.Actions.Children.Add(B(st.Files == 0 ? T("Index now", "Indicizza ora") : T("Update", "Aggiorna"), "DocSearch_Index",
                    async () =>
                    {
                        XamlRoot? root = XamlRoot;
                        Func<bool> visit = CaptureFileImportVisit();
                        bool VisibleReview() => !App.IsShuttingDown && visit() && root is not null && row.Container.IsLoaded
                            && row.Container.Visibility == Visibility.Visible && ReferenceEquals(row.Container.XamlRoot, root)
                            && _rows.TryGetValue(id, out FolderRowUi? currentRow) && ReferenceEquals(row, currentRow)
                            && row.ActionEpoch == actionEpoch
                            && _sources.Where(item => string.Equals(item.Id, id, StringComparison.Ordinal)).Take(2).ToArray()
                                is [var match] && DocumentSearchSourceIdentity.Capture(match) == identity;
                        bool SameCore() => reviewedCore is not null
                            && PaRuXServerController.TryReadReviewedCoreIdentity() == reviewedCore
                            && _reviewedFolderCore == reviewedCore;
                        if (!VisibleReview()) return;
                        void ShowUnconfirmed()
                        {
                            row.ControlStatus.Text = T("Indexing could not be confirmed. Refresh this folder before trying again.",
                                "Impossibile confermare l’indicizzazione. Aggiorna questa cartella prima di riprovare.");
                            row.ControlStatus.Visibility = Visibility.Visible;
                        }

                        if (!SameCore() || review is null)
                        {
                            ShowUnconfirmed();
                            return;
                        }

                        try
                        {
                            await KnowledgeClient.Current.StartReviewedFolderAsync(reviewedCore!, identity, review, CancellationToken.None);
                            if (!VisibleReview() || !SameCore()) return;
                            row.ControlStatus.Text = T("Index request accepted. Checking folder progress.",
                                "Richiesta di indicizzazione accettata. Verifica dell’avanzamento.");
                            row.ControlStatus.Visibility = Visibility.Visible;
                        }
                        catch (Exception)
                        {
                            if (VisibleReview()) ShowUnconfirmed();
                        }
                    }));
                if (canReviewIssues && review is not null && reviewedCore is not null)
                    AddFolderIssuesAction(row, identity, review, reviewedCore, actionEpoch);
            }

            row.Actions.Children.Add(B(T("Remove", "Rimuovi"), "DocSearch_Remove",
                () => ReviewFolderRemovalAsync(row, id, source.FolderPath, source.AddedUtc)));
        }

        private async Task ReviewFolderRemovalAsync(FolderRowUi row, string id, string path, DateTime addedUtc)
        {
            if (_retireFolderRemoval is not null || XamlRoot is not { } root) return;

            bool retired = false;
            bool IsCurrent() => !retired && _shown && IsLoaded && Visibility == Visibility.Visible
                && ReferenceEquals(XamlRoot, root) && row.Container.IsLoaded
                && row.Container.Visibility == Visibility.Visible && ReferenceEquals(row.Container.XamlRoot, root)
                && _rows.TryGetValue(id, out FolderRowUi? current) && ReferenceEquals(current, row)
                && _sources.Where(item => string.Equals(item.Id, id, StringComparison.Ordinal))
                    .Take(2).ToArray() is [var match]
                && string.Equals(match.FolderPath, path, StringComparison.Ordinal) && match.AddedUtc == addedUtc;
            if (!IsCurrent()) return;

            var dialog = new ContentDialog
            {
                XamlRoot = root,
                Title = T("Remove this indexed folder?", "Rimuovere questa cartella dall'indice?"),
                Content = new TextBlock
                {
                    Text = path + "\n\n" + T("PaRuX will stop searching this folder and remove its indexed data. Original files will not be deleted.",
                        "PaRuX smetterà di cercare in questa cartella e ne rimuoverà i dati indicizzati. I file originali non verranno eliminati."),
                    TextWrapping = TextWrapping.Wrap
                },
                PrimaryButtonText = T("Remove from index", "Rimuovi dall'indice"),
                CloseButtonText = T("Cancel", "Annulla"),
                DefaultButton = ContentDialogButton.Close
            };
            AutomationProperties.SetAutomationId(dialog, "DocSearch_RemoveConfirm_Dialog");
            bool showing = true;
            void Retire()
            {
                if (retired) return;
                retired = true;
                if (showing) dialog.Hide();
            }
            void Recheck()
            {
                if (!IsCurrent()) Retire();
            }
            RoutedEventHandler rowUnloaded = (_, _) => Retire();
            _retireFolderRemoval = Retire;
            _recheckFolderRemoval = Recheck;
            row.Container.Unloaded += rowUnloaded;
            try
            {
                ContentDialogResult choice = await dialog.ShowAsync();
                showing = false;
                if (choice != ContentDialogResult.Primary || !IsCurrent()) return;

                // Dispatch only the explicit same-row confirmation; the existing action wrapper refreshes afterwards.
                // This checks the observed registry, not a server-side compare-and-remove.
                await RagClient.Current.RemoveSourceAsync(id, CancellationToken.None);
            }
            finally
            {
                row.Container.Unloaded -= rowUnloaded;
                _retireFolderRemoval = null;
                _recheckFolderRemoval = null;
            }
        }

        private async Task AddFolderAsync()
        {
            using var visit = _folderIntakeVisit.Begin(CaptureFileImportVisit());
            if (visit is null) return;
            try
            {
                var picker = new FolderPicker { SuggestedStartLocation = PickerLocationId.DocumentsLibrary };
                picker.FileTypeFilter.Add("*");
                WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(App.MainWin));
                var folder = await picker.PickSingleFolderAsync();
                if (!visit.IsCurrent() || folder == null) return;
                if (await AddFolderPathAsync(folder.Path, visit) is { } outcome && visit.IsCurrent())
                    _status.Text = outcome;
            }
            catch (Exception)
            {
                if (visit.IsCurrent())
                    _status.Text = T("Could not select or add the folder.", "Impossibile selezionare o aggiungere la cartella.");
            }
        }

        private Func<bool> CaptureFileImportVisit()
        {
            long visit = _folderVisit;
            XamlRoot? root = XamlRoot;
            return () => _shown && IsLoaded && Visibility == Visibility.Visible
                && root is not null && ReferenceEquals(XamlRoot, root) && _folderVisit == visit;
        }

        private async Task PickDocumentsAsync(Button button)
        {
            var current = CaptureFileImportVisit();
            if (_fileImportPending || !current()) return;
            _fileImportPending = true;
            button.IsEnabled = false;
            try
            {
                var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.DocumentsLibrary };
                foreach (string extension in AttachmentDropPolicy.DocumentExtensions)
                    picker.FileTypeFilter.Add(extension);
                WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(App.MainWin));
                var selected = await picker.PickMultipleFilesAsync();
                if (!current() || selected.Count == 0) return;
                await ImportDocumentFilesAsync(selected.Select(file => file.Path), current);
            }
            catch (Exception)
            {
                if (current()) _status.Text = T("Could not select or add the files.", "Impossibile selezionare o aggiungere i file.");
            }
            finally
            {
                _fileImportPending = false;
                button.IsEnabled = true;
            }
        }

        private async void OnDocumentDragOver(object sender, DragEventArgs e)
        {
            if (!e.DataView.Contains(Windows.ApplicationModel.DataTransfer.StandardDataFormats.StorageItems)) return;
            var deferral = e.GetDeferral();
            try
            {
                e.AcceptedOperation = Windows.ApplicationModel.DataTransfer.DataPackageOperation.Copy;
                DropPlan plan = await PlanDropAsync(await e.DataView.GetStorageItemsAsync());
                e.DragUIOverride.Caption = plan.DragCaption(UiText.IsItalian);
                e.DragUIOverride.IsGlyphVisible = false;
                if (plan.Accepted.Count == 0) e.AcceptedOperation = Windows.ApplicationModel.DataTransfer.DataPackageOperation.None;
            }
            catch (Exception ex) { Log.Write("Knowledge drag-over failed: " + ex.Message); }
            finally { deferral.Complete(); }
        }

        private static async Task<DropPlan> PlanDropAsync(IReadOnlyList<Windows.Storage.IStorageItem> items)
        {
            var dropped = new List<DroppedItem>();
            foreach (Windows.Storage.IStorageItem item in items)
            {
                if (item is Windows.Storage.StorageFile file)
                {
                    long size = 0; bool link = false;
                    try { size = (long)(await file.GetBasicPropertiesAsync()).Size; } catch (Exception) { }
                    try { link = (System.IO.File.GetAttributes(file.Path) & System.IO.FileAttributes.ReparsePoint) != 0; } catch (Exception) { }
                    dropped.Add(new DroppedItem(file.Name, false, size, link));
                }
                else
                {
                    bool link = false;
                    try { link = (System.IO.File.GetAttributes(item.Path) & System.IO.FileAttributes.ReparsePoint) != 0; } catch (Exception) { }
                    dropped.Add(new DroppedItem(item.Name, true, 0, link));
                }
            }
            return AttachmentDropPolicy.Plan(dropped, DropTarget.Knowledge);
        }

        private async void OnDocumentDrop(object sender, DragEventArgs e)
        {
            var current = CaptureFileImportVisit();
            if (_fileImportPending || !current()) return;
            var deferral = e.GetDeferral();
            _fileImportPending = true;
            DocumentFolderIntakeVisit.Lease? folderVisit = null;
            try
            {
                IReadOnlyList<Windows.Storage.IStorageItem> items = await e.DataView.GetStorageItemsAsync();
                if (!current()) return;
                DropPlan plan = await PlanDropAsync(items);
                if (!current()) return;
                var files = new List<string>();
                var folderOutcomes = new List<string>();
                void AddFolderOutcome(string? outcome)
                {
                    if (outcome != null && !folderOutcomes.Contains(outcome)) folderOutcomes.Add(outcome);
                }
                for (int i = 0; i < items.Count && i < plan.Decisions.Count; i++)
                {
                    if (!current()) return;
                    if (!plan.Decisions[i].Accepted) continue;
                    if (items[i] is Windows.Storage.StorageFolder dropped)
                    {
                        folderVisit ??= _folderIntakeVisit.Begin(current);
                        if (folderVisit is not null) AddFolderOutcome(await AddFolderPathAsync(dropped.Path, folderVisit));
                        else if (current())
                            AddFolderOutcome(T("Finish the other folder selection first.", "Completa prima l’altra selezione della cartella."));
                    }
                    else if (items[i] is Windows.Storage.StorageFile file) files.Add(file.Path);
                }
                if (files.Count > 0) await ImportDocumentFilesAsync(files, current);
                if (current() && folderOutcomes.Count > 0)
                {
                    if (files.Count > 0 && !string.IsNullOrEmpty(_status.Text)) folderOutcomes.Add(_status.Text);
                    _status.Text = string.Join(" ", folderOutcomes);
                }
                if (current() && plan.Rejected.Count > 0)
                {
                    string refused = plan.RejectedSummary(UiText.IsItalian);
                    _status.Text = (files.Count > 0 || folderOutcomes.Count > 0) && !string.IsNullOrEmpty(_status.Text)
                        ? _status.Text + " " + refused : refused;
                }
            }
            catch (Exception)
            {
                if (current()) _status.Text = T("Could not add the dropped items.", "Impossibile aggiungere gli elementi trascinati.");
            }
            finally
            {
                folderVisit?.Dispose();
                _fileImportPending = false;
                deferral.Complete();
            }
        }

        private async Task ImportDocumentFilesAsync(IEnumerable<string> paths, Func<bool> current)
        {
            if (!current()) return;
            string destination = System.IO.Path.Combine(AppPaths.PaRuXRoot, "knowledge", "dropped-documents");
            var selected = paths.ToArray();
            var stillStaging = _fileImportVisit.Capture();
            var staged = await Task.Run(() => DocumentFileIntake.Stage(selected, destination, stillStaging));
            if (!current()) return;
            if (!staged.HasCollectionFiles)
            {
                _status.Text = T("No file could be copied or reused. Select a supported, nonempty local file.",
                    "Nessun file copiato o riutilizzato. Seleziona un file locale supportato e non vuoto.");
                return;
            }

            var state = DocumentFileIndexRequest.NotConfirmed;
            try
            {
                List<RagSourceDto> known = await RagClient.Current.ListSourcesAsync(CancellationToken.None);
                if (!current()) return;
                bool MatchesCollection(RagSourceDto source) => System.IO.Path.IsPathFullyQualified(source.FolderPath)
                    && string.Equals(System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(source.FolderPath)),
                        destination, StringComparison.OrdinalIgnoreCase);
                RagSourceDto source = known.SingleOrDefault(MatchesCollection)
                    ?? await RagClient.Current.AddSourceAsync(destination, CancellationToken.None);
                if (!current()) return;
                if (!MatchesCollection(source) || string.IsNullOrWhiteSpace(source.Id))
                    throw new InvalidOperationException("The managed collection was not confirmed.");
                if (!source.Enabled)
                    state = DocumentFileIndexRequest.CollectionDisabled;
                else
                {
                    await KnowledgeClient.Current.StartAsync(source.Id, CancellationToken.None);
                    state = DocumentFileIndexRequest.Acknowledged;
                }
            }
            catch (Exception)
            {
                // The local copies are already staged. Do not silently remove them
                // or promise that the Core accepted an indexing request.
            }

            if (!current()) return;
            await RefreshFoldersAsync(true, retryIfBusy: true);
            if (current()) _status.Text = staged.Summary(state, UiText.IsItalian);
        }

        private async Task<string?> AddFolderPathAsync(string folderPath, DocumentFolderIntakeVisit.Lease visit)
        {
            DocumentFolderIntakeResult result = await DocumentFolderIntake.RunAsync(folderPath, visit,
                (path, consent, ct) => RagClient.Current.AddSourceAsync(path, ct, consentSensitive: consent),
                (path, reason, ct) => ReviewBroadFolderIntakeAsync(path, reason, visit, ct),
                (id, ct) => KnowledgeClient.Current.StartAsync(id, ct));
            if (!visit.IsCurrent() || result is DocumentFolderIntakeResult.Cancelled or DocumentFolderIntakeResult.Retired) return null;
            if (result is DocumentFolderIntakeResult.IndexAcknowledged or DocumentFolderIntakeResult.RegisteredDisabled
                or DocumentFolderIntakeResult.RegisteredIndexUnconfirmed)
                await RefreshFoldersAsync(true, retryIfBusy: true);
            if (!visit.IsCurrent()) return null;
            return result switch
            {
                DocumentFolderIntakeResult.IndexAcknowledged => T(
                    "Folder registered. The indexing request was acknowledged; wait for its status before searching.",
                    "Cartella registrata. La richiesta di indicizzazione è stata ricevuta; attendi lo stato prima di cercare."),
                DocumentFolderIntakeResult.RegisteredDisabled => T(
                    "Folder registered but disabled. Indexing was not requested.",
                    "Cartella registrata ma disattivata. L’indicizzazione non è stata richiesta."),
                DocumentFolderIntakeResult.RegisteredIndexUnconfirmed => T(
                    "Folder registered, but indexing was not confirmed. Check the folder row before retrying.",
                    "Cartella registrata, ma l’indicizzazione non è stata confermata. Controlla la riga della cartella prima di riprovare."),
                DocumentFolderIntakeResult.Blocked => T(
                    "This protected folder is not eligible for indexing.", "Questa cartella protetta non è idonea all’indicizzazione."),
                DocumentFolderIntakeResult.Invalid => T("Choose a valid folder.", "Scegli una cartella valida."),
                _ => T("Folder registration was not confirmed. Check the folder list before retrying.",
                    "La registrazione della cartella non è stata confermata. Controlla l’elenco prima di riprovare.")
            };
        }

        private async Task<bool> ReviewBroadFolderIntakeAsync(string folderPath, string reason, DocumentFolderIntakeVisit.Lease visit,
            CancellationToken ct)
        {
            if (!visit.IsCurrent() || XamlRoot is not { } root) return false;
            var dialog = new ContentDialog
            {
                XamlRoot = root, Title = T("Index this broad location?", "Indicizzare questa posizione ampia?"),
                Content = new TextBlock { Text = reason + "\n\n" + folderPath, TextWrapping = TextWrapping.Wrap },
                PrimaryButtonText = T("Index it", "Indicizza"), CloseButtonText = T("Cancel", "Annulla"), DefaultButton = ContentDialogButton.Close
            };
            AutomationProperties.SetAutomationId(dialog, "DocSearch_Consent_Dialog");
            using var retire = ct.Register(() =>
            {
                void Hide()
                {
                    try { dialog.Hide(); }
                    catch (InvalidOperationException) { }
                }
                if (DispatcherQueue.HasThreadAccess) Hide();
                else DispatcherQueue.TryEnqueue(Hide);
            });
            return visit.IsCurrent() && await dialog.ShowAsync() == ContentDialogResult.Primary && visit.IsCurrent();
        }

        private void UpdateSearchScopeLabel()
        {
            _searchScope.Text = _selectedSearchSource is { } selected
                ? T("Search only in: ", "Cerca solo in: ") + selected.Path
                : T("Search in all indexed folders", "Cerca in tutte le cartelle indicizzate");
            _clearSearchScope.Visibility = _selectedSearchSource is null ? Visibility.Collapsed : Visibility.Visible;
        }

        private void InvalidateEditedSearch()
        {
            if (_activeSearch is null && !_hasSearchFeedback) return;
            CancelSearch();
            _hasSearchFeedback = false;
            _status.Text = string.IsNullOrWhiteSpace(_query.Text) ? string.Empty
                : T("Search again to see results for the current inputs.", "Cerca di nuovo per vedere i risultati con i criteri attuali.");
        }

        private void ShowUnavailableSearchScope()
        {
            CancelSearch();
            _hasSearchFeedback = false;
            _status.Text = T("The selected folder is no longer available. Choose another folder or explicitly search all.",
                "La cartella scelta non è più disponibile. Scegline un’altra o estendi esplicitamente la ricerca.");
        }

        private void SetSearchScope(DocumentSearchSourceIdentity? selected)
        {
            _selectedSearchSource = selected;
            CancelSearch();
            _hasSearchFeedback = false;
            _status.Text = "";
            UpdateSearchScopeLabel();
            _query.Focus(FocusState.Programmatic);
        }

        private void CancelSearch()
        {
            RetireDisplayedResults();
            CancelPendingSearch();
        }

        private void RetireDisplayedResults()
        {
            _openFeedback.RetireResults();
            _displayedResults = null;
            _returnedResultOrder.Visibility = Visibility.Collapsed;
            _returnedResultOrder.SelectedIndex = 0;
            _comparison.Clear();
            RefreshExcerptComparison();
            _selectedDocumentGroup = null;
            _clearDocumentGroup.Visibility = Visibility.Collapsed;
            _hidePreviousVersions.Visibility = Visibility.Collapsed;
            _hidePreviousVersions.IsChecked = false;
            _resultRows.Clear();
            _returnedExcerptNavigation.Clear();
            _filterByExcerpt.Visibility = Visibility.Collapsed;
            _filterByExcerpt.IsChecked = false;
            _matchAllExcerptTerms.Visibility = Visibility.Collapsed;
            _matchAllExcerptTerms.IsChecked = false;
            _results.Children.Clear();
            _resultFilter.Text = string.Empty;
            _resultFilter.Visibility = Visibility.Collapsed;
            _clearResultFilter.Visibility = Visibility.Collapsed;
            _resultFilterStatus.Text = string.Empty;
            _resultFilterStatus.Visibility = Visibility.Collapsed;
        }

        private void ApplyReturnedResultOrder()
        {
            if (!_shown || _displayedResults is not { } displayed || !_openFeedback.IsDisplayed(displayed)
                || _resultRows.Count < 2 || _results.Children.Count != _resultRows.Count
                || (_returnedResultOrder.SelectedIndex is not (0 or 1))) return;

            var order = DocumentSearchResultOrder.Project(_resultRows, row => row.FileName,
                _returnedResultOrder.SelectedIndex == 1);
            // Move existing cards so the exact comparison rows, excerpt expansion,
            // filter visibility and per-card actions survive the local reordering.
            bool changed = false;
            for (int i = 0; i < order.Count; i++)
            {
                Border card = order[i].Card;
                if (ReferenceEquals(_results.Children[i], card)) continue;
                if (!changed) _openFeedback.RetirePendingOpen();
                changed = true;
                _results.Children.Remove(card);
                _results.Children.Insert(i, card);
            }
            if (changed) RefreshReturnedExcerptNavigation();
        }

        private DocumentSearchReturnedNavigation.Row[] CaptureReturnedExcerptOrder() =>
            _results.Children.OfType<Border>().Where(_returnedExcerptNavigation.ContainsKey).Select(card =>
            {
                var row = _returnedExcerptNavigation[card];
                return new DocumentSearchReturnedNavigation.Row(card, row.Group, row.Previous, card.Visibility == Visibility.Visible);
            }).ToArray();

        private void RefreshReturnedExcerptNavigation()
        {
            string? group = _selectedDocumentGroup;
            var order = group is null ? Array.Empty<DocumentSearchReturnedNavigation.Row>() : CaptureReturnedExcerptOrder();
            foreach (var (card, row) in _returnedExcerptNavigation)
            {
                var adjacent = DocumentSearchReturnedNavigation.Neighbors(order, card, _selectedDocumentGroup);
                row.Back.IsEnabled = adjacent.Previous is not null;
                row.Forward.IsEnabled = adjacent.Next is not null;
                row.Panel.Visibility = row.Back.IsEnabled || row.Forward.IsEnabled ? Visibility.Visible : Visibility.Collapsed;
            }
        }

        private void AddReturnedExcerptNavigation(StackPanel item, Border card, KnowledgeHitView hit,
            DocumentSearchOpenFeedback.ResultList displayed, string group)
        {
            var panel = new StackPanel { Spacing = 4, Visibility = Visibility.Collapsed };
            Button back = MakeButton(T("Previous matching excerpt", "Estratto precedente"), "DocSearch_PreviousSameDocumentExcerpt");
            Button forward = MakeButton(T("Next matching excerpt", "Estratto successivo"), "DocSearch_NextSameDocumentExcerpt");
            back.Click += (_, _) => Navigate(back, backwards: true);
            forward.Click += (_, _) => Navigate(forward, backwards: false);
            panel.Children.Add(back);
            panel.Children.Add(forward);
            item.Children.Add(panel);
            _returnedExcerptNavigation.Add(card, new(group, hit.IsPreviousIndexedVersion, panel, back, forward));

            Button MakeButton(string label, string id)
            {
                var button = new Button { Content = new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap },
                    IsEnabled = false };
                AutomationProperties.SetAutomationId(button, id);
                AutomationProperties.SetName(button, label + ": " + hit.Citation);
                return button;
            }

            void Navigate(Button outgoing, bool backwards)
            {
                if (XamlRoot is not { } root) return;
                bool Owns() => _shown && IsLoaded && Visibility == Visibility.Visible
                    && ReferenceEquals(XamlRoot, root) && ReferenceEquals(outgoing.XamlRoot, root)
                    && ReferenceEquals(_displayedResults, displayed) && _openFeedback.IsDisplayed(displayed)
                    && _selectedDocumentGroup == group && card.Visibility == Visibility.Visible && _results.Children.Contains(card)
                    && item.Children.Contains(panel) && panel.Visibility == Visibility.Visible
                    && panel.Children.Contains(outgoing) && outgoing.IsEnabled;

                if (!Owns()) return;
                var adjacent = DocumentSearchReturnedNavigation.Neighbors(CaptureReturnedExcerptOrder(), card, group);
                if ((backwards ? adjacent.Previous : adjacent.Next) is not Border destination
                    || !_returnedExcerptNavigation.TryGetValue(destination, out var neighbor)) return;
                Button target = backwards ? neighbor.Back : neighbor.Forward;
                if (!target.IsEnabled) target = backwards ? neighbor.Forward : neighbor.Back;
                if (Owns() && destination is { Visibility: Visibility.Visible, Child: Panel destinationItem }
                    && destinationItem.Children.Contains(neighbor.Panel) && neighbor.Panel.Children.Contains(target)
                    && target.IsLoaded && target.IsEnabled && ReferenceEquals(target.XamlRoot, root))
                    FocusDocumentControl(target);
            }
        }

        private void ApplyReturnedResultFilter()
        {
            if (!_shown || _displayedResults is not { } displayed || !_openFeedback.IsDisplayed(displayed)
                || _resultRows.Count == 0) return;
            bool filterExcerpts = _filterByExcerpt.IsChecked == true;
            _matchAllExcerptTerms.Visibility = filterExcerpts ? Visibility.Visible : Visibility.Collapsed;
            string filterText = _resultFilter.Text;
            var excerptQuery = filterExcerpts
                ? new DocumentSearchResultFilter.ExcerptQuery(filterText, _matchAllExcerptTerms.IsChecked == true)
                : default;
            bool canFilterVersions = _resultRows.Any(row => row.Previous);
            _hidePreviousVersions.Visibility = canFilterVersions ? Visibility.Visible : Visibility.Collapsed;
            bool filteringVersions = canFilterVersions && _hidePreviousVersions.IsChecked == true;
            int showing = 0;
            bool changedSubset = false;
            var visibleGroupCounts = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var row in _resultRows)
            {
                bool matches = (filterExcerpts
                    ? excerptQuery.Matches(row.Excerpt)
                    : DocumentSearchResultFilter.Matches(row.FileName, row.Citation, filterText))
                    && DocumentSearchResultFilter.MatchesDocumentGroup(_selectedDocumentGroup, row.Group)
                    && DocumentSearchResultFilter.MatchesVersion(row.Previous, filteringVersions);
                if (matches && row.Group is { } group)
                    visibleGroupCounts[group] = visibleGroupCounts.TryGetValue(group, out int count) ? count + 1 : 1;
                var desired = matches ? Visibility.Visible : Visibility.Collapsed;
                if (matches) showing++;
                if (row.Card.Visibility == desired) continue;
                changedSubset = true;
                row.Card.Visibility = desired;
            }
            foreach (var row in _resultRows)
            {
                if (row.RestrictToGroup is not { } button) continue;
                button.Visibility = _selectedDocumentGroup == null && row.Card.Visibility == Visibility.Visible
                    && row.Group is { } group && visibleGroupCounts.TryGetValue(group, out int count) && count >= 2
                    ? Visibility.Visible : Visibility.Collapsed;
            }
            RefreshReturnedExcerptNavigation();
            if (changedSubset) _openFeedback.RetirePendingOpen();
            if (changedSubset) RefreshExcerptComparison();
            bool filteringText = !string.IsNullOrWhiteSpace(_resultFilter.Text);
            bool filteringDocument = _selectedDocumentGroup != null;
            _clearResultFilter.Visibility = filteringText ? Visibility.Visible : Visibility.Collapsed;
            _clearDocumentGroup.Visibility = filteringDocument ? Visibility.Visible : Visibility.Collapsed;
            bool filtering = filteringDocument || filteringText || filteringVersions;
            _resultFilterStatus.Visibility = filtering ? Visibility.Visible : Visibility.Collapsed;
            _resultFilterStatus.Text = !filtering ? string.Empty
                : showing == 0
                    ? T($"None of the {_resultRows.Count} returned results match the active filters. Clear a filter to see more results.",
                        $"Nessuno dei {_resultRows.Count} risultati corrisponde ai filtri attivi. Disattiva un filtro per vedere più risultati.")
                    : T($"Showing {showing} of {_resultRows.Count} returned results. No new search.",
                        $"Visualizzati {showing} di {_resultRows.Count} risultati. Nessuna nuova ricerca.");
            if (filteringVersions)
                _resultFilterStatus.Text += T(" The current files were not checked.",
                    " Non è stata verificata la versione corrente dei file.");
        }

        private bool IsVisibleComparisonCard(object candidate) =>
            candidate is Border card && card.Visibility == Visibility.Visible && _results.Children.Contains(card);

        private void RefreshExcerptComparison(bool announceFull = false, bool showCompletedPair = false)
        {
            var current = _shown && _displayedResults is { } displayed && _openFeedback.IsDisplayed(displayed)
                ? displayed : null;
            var (first, second) = _comparison.RetainVisible(current, IsVisibleComparisonCard);
            _comparisonRows.Children.Clear();
            _comparisonPanel.Visibility = first is null ? Visibility.Collapsed : Visibility.Visible;
            _comparisonStatus.Text = first is null ? "" : second is null
                ? T("First excerpt selected. Choose a different returned excerpt to compare.",
                    "Primo estratto selezionato. Scegli un altro estratto restituito da confrontare.")
                : announceFull
                    ? T("Two excerpts are selected. Remove one to keep the other, or clear both.",
                        "Sono selezionati due estratti. Rimuovine uno per mantenere l’altro, oppure azzerali entrambi.")
                    : T("Comparing two saved excerpts. The current files were not checked.",
                        "Confronto tra due estratti salvati. Non è stata verificata la versione corrente dei file.");
            if (first is not null) AddExcerpt(first, "A");
            if (second is not null)
            {
                AddExcerpt(second, "B");
                if (first is not null) AddLineDifferenceReview(first, second);
                if (showCompletedPair) _comparisonPanel.StartBringIntoView();
            }

            void AddLineDifferenceReview(DocumentSearchExcerptComparison.Row a, DocumentSearchExcerptComparison.Row b)
            {
                var review = new Button { Content = T("Review line differences", "Rivedi le differenze per riga") };
                var lines = new StackPanel { Spacing = 4, Visibility = Visibility.Collapsed };
                AutomationProperties.SetAutomationId(review, "DocSearch_ReviewLineDifferences_Button");
                AutomationProperties.SetAutomationId(lines, "DocSearch_LineDifferences_Panel");
                review.Click += (_, _) =>
                {
                    if (XamlRoot is not { } root || _displayedResults is not { } shown || !OwnsReview()) return;
                    bool OwnsReview() => _shown && IsLoaded && Visibility == Visibility.Visible
                        && ReferenceEquals(XamlRoot, root) && ReferenceEquals(_displayedResults, shown)
                        && _openFeedback.IsDisplayed(shown) && review.IsLoaded
                        && _comparisonRows.Children.Contains(review) && _comparisonRows.Children.Contains(lines);
                    if (_comparison.ReviewLineDifferences(shown, a, b, IsVisibleComparisonCard) is not { } difference
                        || !OwnsReview()) return;
                    lines.Children.Clear();
                    string message = difference.Outcome switch
                    {
                        DocumentSearchExcerptLineDifference.Outcome.ClippedExcerpt =>
                            T("A returned excerpt is clipped here. No line comparison is available.",
                                "Uno degli estratti restituiti è troncato qui. Il confronto per riga non è disponibile."),
                        DocumentSearchExcerptLineDifference.Outcome.TooManyLines =>
                            T("Too many lines for the local excerpt comparison.", "Troppe righe per il confronto locale degli estratti."),
                        DocumentSearchExcerptLineDifference.Outcome.UnsupportedText =>
                            T("The returned text cannot be compared safely by line.", "Impossibile confrontare per riga il testo restituito in modo affidabile."),
                        _ when difference.Lines.Count == 0 =>
                            T("No literal line differences in these returned excerpts. End-of-line styles are ignored; the documents were not checked.",
                                "Nessuna differenza letterale per riga negli estratti restituiti. Gli stili di fine riga sono ignorati; i documenti non sono stati verificati."),
                        _ => T("Only the returned excerpts are aligned by line. End-of-line styles are ignored; the documents were not checked.",
                            "L’allineamento per riga riguarda solo gli estratti restituiti. Gli stili di fine riga sono ignorati; i documenti non sono stati verificati.")
                    };
                    var headline = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap };
                    AutomationProperties.SetLiveSetting(headline, AutomationLiveSetting.Polite);
                    lines.Children.Add(headline);
                    foreach (var line in difference.Lines)
                    {
                        string side = line.FromFirst ? "A" : "B";
                        lines.Children.Add(new TextBlock
                        {
                            Text = side + T(" · Unmatched line ", " · Riga senza corrispondenza ") + line.LineNumber,
                            TextWrapping = TextWrapping.Wrap, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
                        });
                        lines.Children.Add(new TextBlock
                        {
                            Text = line.Text.Length == 0 ? T("(blank line)", "(riga vuota)") : line.Text,
                            TextWrapping = TextWrapping.Wrap
                        });
                    }
                    if (difference.AdditionalChanges > 0) lines.Children.Add(new TextBlock
                    {
                        Text = T($"Additional unmatched lines not shown: {difference.AdditionalChanges}.",
                            $"Ulteriori righe senza corrispondenza non mostrate: {difference.AdditionalChanges}."),
                        TextWrapping = TextWrapping.Wrap
                    });
                    lines.Visibility = Visibility.Visible;
                };
                _comparisonRows.Children.Add(review);
                _comparisonRows.Children.Add(lines);
            }

            void AddExcerpt(DocumentSearchExcerptComparison.Row row, string label)
            {
                _comparisonRows.Children.Add(new TextBlock
                {
                    Text = label + " · " + row.Citation, TextWrapping = TextWrapping.Wrap,
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
                });
                if (row.Previous)
                    _comparisonRows.Children.Add(new TextBlock
                    {
                        Text = T("Previous indexed version", "Versione indicizzata precedente"),
                        TextWrapping = TextWrapping.Wrap
                    });
                _comparisonRows.Children.Add(new TextBlock
                {
                    Text = row.Excerpt.Expanded ?? row.Excerpt.Summary, TextWrapping = TextWrapping.Wrap
                });
                string locateLabel = T("Show result card", "Mostra la scheda del risultato");
                var locate = new Button { Content = locateLabel };
                AutomationProperties.SetAutomationId(locate, "DocSearch_ShowComparedResult_" + label);
                AutomationProperties.SetName(locate, locateLabel + " " + label + ": " + row.Citation);
                locate.Click += (_, _) =>
                {
                    if (!_shown || !_comparisonRows.Children.Contains(locate)
                        || _displayedResults is not { } shown || !_openFeedback.IsDisplayed(shown)
                        || _comparison.FindVisibleResultControl(shown, row, IsVisibleComparisonCard) is not Button target
                        || row.Card is not Border { Child: Panel resultCard } || !resultCard.Children.Contains(target)
                        || !target.IsLoaded || !target.IsEnabled)
                        return;
                    FocusDocumentControl(target);
                };
                _comparisonRows.Children.Add(locate);
                string removeLabel = T("Remove this excerpt", "Rimuovi questo estratto");
                var remove = new Button { Content = removeLabel };
                AutomationProperties.SetAutomationId(remove, "DocSearch_RemoveComparedExcerpt_" + label);
                AutomationProperties.SetName(remove, removeLabel + " " + label + ": " + row.Citation);
                remove.Click += (_, _) => RemoveComparedExcerpt(remove, row);
                _comparisonRows.Children.Add(remove);
            }
        }

        private void RemoveComparedExcerpt(Button remove, DocumentSearchExcerptComparison.Row row)
        {
            if (XamlRoot is not { } root || _displayedResults is not { } shown || !OwnsRemove()) return;
            bool OwnsRemove() => _shown && IsLoaded && Visibility == Visibility.Visible
                && ReferenceEquals(XamlRoot, root) && ReferenceEquals(_displayedResults, shown)
                && _openFeedback.IsDisplayed(shown) && _comparisonRows.Children.Contains(remove);
            if (!_comparison.TryRemove(shown, row, IsVisibleComparisonCard)) return;

            // Focus the stable anchor before rebuilding the selected rows. A mouse
            // action, passive update or another focused control never transfers focus.
            if (OwnsRemove() && ReferenceEquals(remove.XamlRoot, root) && remove.FocusState == FocusState.Keyboard
                && ReferenceEquals(FocusManager.GetFocusedElement(root), remove))
            {
                var (remaining, _) = _comparison.RetainVisible(shown, IsVisibleComparisonCard);
                Control target = remaining is null ? _resultFilter : _clearExcerptComparison;
                if (target.IsLoaded && target.IsEnabled && target.Visibility == Visibility.Visible
                    && ReferenceEquals(target.XamlRoot, root))
                    target.Focus(FocusState.Keyboard);
            }
            // Focus changes can synchronously close or replace this result list.
            if (OwnsRemove()) RefreshExcerptComparison();
        }

        private void CancelPendingSearch()
        {
            CancellationTokenSource? active = _activeSearch;
            _activeSearch = null;
            HideSearchStop();
            try { active?.Cancel(); }
            catch (AggregateException) { /* The displayed request is already retired. */ }
        }

        private void HideSearchStop()
        {
            object? previous = _searchStop.Content;
            // Keep a keyboard anchor only for the user who was on this retiring Stop.
            // Transfer focus before WinUI removes it; a different focused control is left alone.
            if (_shown && IsLoaded && Visibility == Visibility.Visible
                && _searchStop.Visibility == Visibility.Visible
                && previous is Button stop && XamlRoot is { } root
                && ReferenceEquals(stop.XamlRoot, root)
                && ReferenceEquals(FocusManager.GetFocusedElement(root), stop))
                FocusDocumentControl(_query);

            // Focus can synchronously run callbacks; never hide a replacement search's Stop.
            if (!ReferenceEquals(_searchStop.Content, previous)) return;
            _searchStop.Content = null;
            _searchStop.Visibility = Visibility.Collapsed;
        }

        private void OfferSearchStop(CancellationTokenSource search)
        {
            var offer = new DocumentSearchStopOffer(search);
            var stop = new Button { Content = T("Stop search", "Ferma ricerca"), MinHeight = 44 };
            AutomationProperties.SetAutomationId(stop, "DocSearch_StopSearch_Button");
            stop.Click += (_, _) =>
            {
                if (!_shown || !ReferenceEquals(_searchStop.Content, stop)) return;
                if (offer.TryStop(_activeSearch, CancelSearch) && _shown && _activeSearch is null)
                    _status.Text = T("Search cancelled here. Late results are ignored. Search again when ready.",
                        "Ricerca annullata qui. I risultati tardivi vengono ignorati. Puoi cercare di nuovo.");
            };
            _searchStop.Content = stop;
            _searchStop.Visibility = Visibility.Visible;
        }

        private async Task<string?> ReviewOriginalAsync(string path, Func<bool> isCurrent, bool previousIndexedVersion,
            bool positionUnconfirmed = false)
        {
            if (!isCurrent()) return null;
            if (DocumentOpener.ReviewCorporateOriginal(path) is not { } reviewed)
                return T("PaRuX could not confirm an ordinary local document for this citation.",
                    "PaRuX non ha potuto confermare un documento locale ordinario per questo riferimento.");

            var dialog = new ContentDialog
            {
                XamlRoot = XamlRoot,
                Title = previousIndexedVersion || positionUnconfirmed
                    ? T("Open the current file in Windows?", "Aprire il file attuale in Windows?")
                    : T("Open the original in Windows?", "Aprire l'originale in Windows?"),
                Content = new TextBlock
                {
                    Text = previousIndexedVersion
                        ? T("This citation belongs to a previous indexed version. Windows will open the file now at this path, not that version. It will not jump to the old citation. The external app may allow edits or use the network. Follow your organization's policy.",
                            "Questo riferimento appartiene a una versione indicizzata precedente. Windows aprirà il file attualmente presente in questo percorso, non quella versione, e non salterà al vecchio riferimento. L’app esterna potrebbe consentire modifiche o usare la rete. Segui le regole della tua organizzazione.")
                        : positionUnconfirmed
                        ? T("PaRuX could not verify the current file against the indexed citation. This opens the current file outside PaRuX without jumping to the citation. The external app may allow edits or use the network. Follow your organization's policy.",
                            "PaRuX non ha potuto verificare il file attuale rispetto al riferimento indicizzato. Windows aprirà il file attuale fuori da PaRuX, senza saltare al riferimento. L’app esterna potrebbe consentire modifiche o usare la rete. Segui le regole della tua organizzazione.")
                        : T("Windows will open this document in its associated app, outside PaRuX. There is no automatic jump to the citation. PaRuX cannot guarantee the external app stays offline. Follow your organization's policy.",
                        "Windows aprirà il documento nell'app associata, fuori da PaRuX. Non verrà aperto direttamente al riferimento. PaRuX non può garantire che l'app esterna resti offline. Segui le regole della tua organizzazione."),
                    TextWrapping = TextWrapping.Wrap
                },
                PrimaryButtonText = T("Ask Windows to open", "Chiedi a Windows di aprire"),
                CloseButtonText = T("Cancel", "Annulla"),
                DefaultButton = ContentDialogButton.Close
            };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary || !isCurrent()) return null;
            return DocumentOpener.OpenReviewedCorporateOriginal(reviewed, UiText.IsItalian);
        }

        private void AddCitationCopyAction(StackPanel item, string displayedCitation, bool previous, Func<bool> canUseRow)
        {
            if (DocumentSearchCitationCopy.ReadDisplayedLabel(displayedCitation, previous, UiText.IsItalian) is not { } text) return;
            var copy = new Button { Content = T("Copy citation", "Copia citazione"), HorizontalAlignment = HorizontalAlignment.Left };
            AutomationProperties.SetAutomationId(copy, "DocSearch_CopyCitation_Button");
            AutomationProperties.SetHelpText(copy, T(
                "Copies only this citation to the Windows clipboard with history and roaming disabled for this copy. Other apps can still read it.",
                "Copia solo questa citazione negli appunti di Windows con cronologia e sincronizzazione disattivate per questa copia. Le altre app possono comunque leggerla."));
            var status = new TextBlock { TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed, FontSize = 12 };
            AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
            copy.Click += (_, _) =>
            {
                if (XamlRoot is not { } root) return;
                bool OwnsCopy() => canUseRow() && IsLoaded && item.IsLoaded && item.Children.Contains(copy)
                    && ReferenceEquals(XamlRoot, root) && ReferenceEquals(item.XamlRoot, root);
                if (!OwnsCopy()) return;

                bool copied;
                try
                {
                    var package = new DataPackage();
                    package.SetText(text);
                    if (!OwnsCopy()) return;
                    copied = Clipboard.SetContentWithOptions(package, new ClipboardContentOptions
                    {
                        IsAllowedInHistory = false,
                        IsRoamable = false
                    });
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException)
                {
                    copied = false;
                }
                if (!OwnsCopy()) return;
                status.Text = copied ? T("Citation copied.", "Citazione copiata.")
                    : T("Could not copy the citation.", "Impossibile copiare la citazione.");
                status.Visibility = Visibility.Visible;
            };
            item.Children.Add(copy);
            item.Children.Add(status);
        }

        private void AddOpenAction(StackPanel item, KnowledgeHitView hit, DocumentSearchOpenFeedback.ResultList displayed,
            Func<bool> canUseRow, WorkflowQueueIdentity? reviewedCore)
        {
            bool previous = hit.IsPreviousIndexedVersion;
            bool corporate = CorporateMode.IsActive;
            string where = DocumentOpenPlanner.Describe(hit.Page, hit.Sheet, hit.CellRange, hit.Slide, hit.Heading);
            bool canVerifyPosition = !previous && !corporate && where.Length > 0 && reviewedCore is not null
                && DocumentPositionHandoff.ReadDigest(hit.IndexedPositionSha256) is not null
                && CorporateDocumentHandoff.CanReview(hit.FilePath);
            bool positionUnconfirmed = !previous && !corporate && where.Length > 0 && !canVerifyPosition;
            bool reviewOriginal = previous || corporate || positionUnconfirmed;
            bool available = !reviewOriginal || CorporateDocumentHandoff.CanReview(hit.FilePath);
            var open = new Button
            {
                Content = previous || positionUnconfirmed ? T("Review opening the current file", "Valuta l’apertura del file attuale")
                    : corporate ? T("Review opening the original", "Valuta l'apertura dell'originale")
                    : where.Length == 0 ? T("Open file", "Apri file") : T("Open at ", "Apri a ") + where,
                HorizontalAlignment = HorizontalAlignment.Left
            };
            AutomationProperties.SetName(open, previous || positionUnconfirmed
                ? T("Review opening the current file: ", "Valuta l’apertura del file attuale: ") + hit.FileName
                : corporate
                ? T("Review opening ", "Valuta l'apertura di ") + hit.FileName
                : T("Open ", "Apri ") + hit.FileName + (where.Length == 0 ? string.Empty : " " + where));
            AutomationProperties.SetAutomationId(open, "DocSearch_Open_Button");
            KnowledgeHitView captured = hit;
            if (available)
            {
                if (reviewOriginal)
                    open.Click += async (_, _) =>
                    {
                        if (!canUseRow()) return;
                        await _openFeedback.OpenReviewedAsync(displayed,
                            isCurrent => ReviewOriginalAsync(captured.FilePath, () => canUseRow() && isCurrent(), previous, positionUnconfirmed),
                            status => _status.Text = status);
                    };
                else if (canVerifyPosition && reviewedCore is { } core)
                    open.Click += async (_, _) =>
                    {
                        if (!canUseRow()) return;
                        await _openFeedback.OpenReviewedAsync(displayed, async isCurrent =>
                        {
                            bool OwnsClick() => canUseRow() && isCurrent();
                            bool CoreUnchanged() => PaRuXServerController.TryReadReviewedCoreIdentity() == core;
                            bool Current() => OwnsClick() && !CorporateMode.IsActive && CoreUnchanged();
                            string? NoLongerVerified() => !OwnsClick() ? null : CorporateMode.IsActive
                                ? T("Positional verification is unavailable in Corporate mode. No file was opened. Search again to review the original.",
                                    "La verifica della posizione non è disponibile in modalità Corporate. Nessun file è stato aperto. Ripeti la ricerca per valutare l’apertura dell’originale.")
                                : T("The reviewed local Core changed or is no longer available. The citation position is unconfirmed and no file was opened. Search again to refresh the citation.",
                                    "Il Core locale verificato è cambiato o non è più disponibile. La posizione del riferimento non è confermata e nessun file è stato aperto. Ripeti la ricerca per aggiornare il riferimento.");
                            if (!Current()) return NoLongerVerified();
                            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
                            DocumentPositionHandoff.VerifiedRead? verified = null;
                            try
                            {
                                verified = await DocumentPositionHandoff.VerifyAsync(captured.FilePath, captured.IndexedPositionSha256,
                                    DocumentOpener.ReviewCorporateOriginal, deadline.Token);
                            }
                            catch (OperationCanceledException) when (deadline.IsCancellationRequested) { }
                            using (verified)
                            {
                                if (!Current()) return NoLongerVerified();
                                if (verified is not null && await verified.OpenCurrentAsync(Current,
                                    () => DocumentOpener.OpenVerifiedPositionAsync(captured.FilePath, captured.Page, captured.Sheet,
                                        captured.CellRange, captured.Slide, captured.Heading, Current, UiText.IsItalian)) is { } opened)
                                {
                                    // Do not open or fall back after a native attempt. It may already have
                                    // opened a window even if Core ownership retired before it returned.
                                    if (!OwnsClick()) return null;
                                    return Current() ? opened : T(
                                        "The reviewed result is no longer current. The external app may already have received the open request. No second open was requested.",
                                        "Il risultato verificato non è più attuale. L’app esterna potrebbe avere già ricevuto la richiesta di apertura. Non è stata inviata una seconda richiesta.");
                                }
                            }

                            if (!Current()) return NoLongerVerified();
                            string? review = await ReviewOriginalAsync(captured.FilePath, Current,
                                previousIndexedVersion: false, positionUnconfirmed: true);
                            return review ?? (Current() ? null : NoLongerVerified());
                        }, status => _status.Text = status);
                    };
                else
                    open.Click += async (_, _) =>
                    {
                        if (!canUseRow()) return;
                        await _openFeedback.OpenAsync(displayed,
                            () => DocumentOpener.OpenAsync(captured.FilePath, null, null, null, null, null),
                            status => _status.Text = status);
                    };
                item.Children.Add(open);
            }
            else
                item.Children.Add(new TextBlock
                {
                    Text = previous
                        ? T("Opening the current file is not available for this result. The previous indexed excerpt remains above.",
                            "Non è possibile proporre l’apertura del file attuale per questo risultato. L’estratto indicizzato precedente rimane qui sopra.")
                        : positionUnconfirmed
                        ? T("PaRuX could not verify this citation's current file. No open was offered.",
                            "PaRuX non ha potuto verificare il file attuale del riferimento. Non è stata proposta alcuna apertura.")
                        : T("Corporate did not offer to open this original. The citation remains available above.",
                        "Corporate non offre l'apertura di questo originale. Il riferimento resta disponibile qui sopra."),
                    TextWrapping = TextWrapping.Wrap, Opacity = 0.8
                });
        }

        private async void OnQueryKeyDown(object sender, KeyRoutedEventArgs e)
        {
            if (e.Handled || e.Key != Windows.System.VirtualKey.Enter || e.KeyStatus.WasKeyDown
                || !_shown || !IsLoaded || Visibility != Visibility.Visible || XamlRoot is not { } root
                || !ReferenceEquals(sender, _query) || !_query.IsLoaded || !_query.IsEnabled
                || !ReferenceEquals(_query.XamlRoot, root) || !ReferenceEquals(FocusManager.GetFocusedElement(root), _query)
                || _activeSearch is not null || string.IsNullOrWhiteSpace(_query.Text)
                || DocumentSearchResultLimit.Resolve(_resultLimit.SelectedIndex) is null)
                return;

            static bool Down(Windows.System.VirtualKey key) =>
                (Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(key)
                    & Windows.UI.Core.CoreVirtualKeyStates.Down) != 0;
            if (Down(Windows.System.VirtualKey.Control) || Down(Windows.System.VirtualKey.Shift)
                || Down(Windows.System.VirtualKey.Menu) || Down(Windows.System.VirtualKey.LeftWindows)
                || Down(Windows.System.VirtualKey.RightWindows)) return;

            e.Handled = true;
            await SearchAsync();
        }

        private async Task SearchAsync()
        {
            string q = _query.Text.Trim();
            if (!_shown || q.Length == 0 || _activeSearch is not null
                || DocumentSearchResultLimit.Resolve(_resultLimit.SelectedIndex) is not int requested) return;
            DocumentSearchSourceIdentity? scope = _selectedSearchSource;
            if (scope is not null && !scope.IsAvailable(_sources))
            {
                ShowUnavailableSearchScope();
                return;
            }
            using var search = new CancellationTokenSource();
            _activeSearch = search;
            OfferSearchStop(search);
            _hasSearchFeedback = true;
            string? sourceId = scope?.Id;
            RetireDisplayedResults();
            _status.Text = T("Searching…", "Ricerca…");
            try
            {
                string mode = (_mode.SelectedItem as ComboBoxItem)?.Tag as string ?? "Auto";
                var (hits, reviewedCore) = await KnowledgeClient.Current.SearchAsync(q, mode, requested, search.Token, scope);
                if (!ReferenceEquals(_activeSearch, search)) return;
                if (scope is not null && (!scope.IsAvailable(_sources) || reviewedCore is null
                    || PaRuXServerController.TryReadReviewedCoreIdentity() != reviewedCore))
                {
                    ShowUnavailableSearchScope();
                    return;
                }
                int displayedCount = Math.Min(hits.Count, requested);
                _status.Text = displayedCount == 0
                    ? sourceId != null
                        ? T("Nothing found in this folder. No other folders were searched.", "Nessun risultato in questa cartella. Nessuna ricerca nelle altre cartelle.")
                        : T("Nothing found in the indexed folders. Try other words, or check that the folder is indexed.", "Nessun risultato nelle cartelle indicizzate. Prova altre parole o controlla che la cartella sia indicizzata.")
                    : DocumentSearchResultLimit.Describe(displayedCount, requested, UiText.IsItalian);
                var displayed = _displayedResults = _openFeedback.BeginResults();
                var returned = hits.Take(requested).ToArray();
                var citationQualifiers = DocumentCitationLabels.ForReturnedRows(returned.Select(hit =>
                    new DocumentCitationLabels.Row(hit.Citation, hit.ReturnedDocumentGroup)).ToArray());
                for (int index = 0; index < returned.Length; index++)
                {
                    KnowledgeHitView hit = returned[index];
                    string displayCitation = hit.Citation;
                    if (citationQualifiers[index] is { } qualifier)
                        displayCitation += " · " + (qualifier.IsSource
                            ? T($"Source {qualifier.Number}", $"Fonte {qualifier.Number}")
                            : T($"Result {qualifier.Number}", $"Risultato {qualifier.Number}"));
                    var item = new StackPanel { Spacing = 3 };
                    var card = new Border { Padding = new Thickness(12), CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1), Child = item };
                    bool CanUseRow() => _shown && _openFeedback.IsDisplayed(displayed) && card.Visibility == Visibility.Visible;
                    item.Children.Add(new TextBlock { Text = displayCitation, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
                    if (hit.IsPreviousIndexedVersion)
                        item.Children.Add(new TextBlock
                        {
                            Text = T("Previous indexed version. The document update could not be read.",
                                "Versione indicizzata precedente. Non è stato possibile leggere l’aggiornamento del documento."),
                            TextWrapping = TextWrapping.Wrap,
                            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
                        });
                    var excerpt = DocumentSearchExcerpt.FromReturnedText(hit.Text);
                    var snippet = new TextBlock { Text = excerpt.Summary, TextWrapping = TextWrapping.Wrap, Opacity = 0.85, FontSize = 13 };
                    item.Children.Add(snippet);
                    if (excerpt.Expanded is { } fullExcerpt)
                    {
                        bool expanded = false;
                        var toggleExcerpt = new Button
                        {
                            Content = T("Show more of the excerpt", "Mostra altro dell’estratto"),
                            HorizontalAlignment = HorizontalAlignment.Left
                        };
                        AutomationProperties.SetAutomationId(toggleExcerpt, "DocSearch_ToggleExcerpt");
                        toggleExcerpt.Click += (_, _) =>
                        {
                            if (!CanUseRow()) return;
                            expanded = !expanded;
                            snippet.Text = expanded ? fullExcerpt : excerpt.Summary;
                            toggleExcerpt.Content = expanded ? T("Show less", "Mostra meno")
                                : T("Show more of the excerpt", "Mostra altro dell’estratto");
                        };
                        item.Children.Add(toggleExcerpt);
                    }
                    if (displayedCount >= 2 && !string.IsNullOrWhiteSpace(hit.Citation)
                        && !string.IsNullOrWhiteSpace(excerpt.Expanded ?? excerpt.Summary))
                    {
                        string compareLabel = T("Add to excerpt comparison", "Aggiungi al confronto estratti");
                        var compare = new Button { Content = compareLabel };
                        var comparisonRow = new DocumentSearchExcerptComparison.Row(displayed, card, displayCitation,
                            excerpt, hit.IsPreviousIndexedVersion) { ResultControl = compare };
                        AutomationProperties.SetAutomationId(compare, "DocSearch_CompareExcerpt");
                        AutomationProperties.SetName(compare, compareLabel + ": " + displayCitation);
                        compare.Click += (_, _) =>
                        {
                            if (!CanUseRow() || !item.Children.Contains(compare)) return;
                            bool added = _comparison.TryAdd(_displayedResults, comparisonRow, IsVisibleComparisonCard);
                            RefreshExcerptComparison(announceFull: !added, showCompletedPair: added);
                        };
                        item.Children.Add(compare);
                    }
                    AddCitationCopyAction(item, hit.Citation, hit.IsPreviousIndexedVersion, CanUseRow);
                    AddOpenAction(item, hit, displayed, CanUseRow, reviewedCore);
                    Button? restrictToGroup = null;
                    if (hit.ReturnedDocumentGroup is { } group)
                    {
                        string title = T("Show returned matches from this document", "Mostra i risultati restituiti per questo documento");
                        var button = new Button
                        {
                            Content = new TextBlock { Text = title, TextWrapping = TextWrapping.Wrap },
                            Visibility = Visibility.Collapsed,
                            HorizontalAlignment = HorizontalAlignment.Stretch
                        };
                        AutomationProperties.SetName(button, title);
                        AutomationProperties.SetAutomationId(button, "DocSearch_RestrictToDocument_Button");
                        button.Click += (_, _) =>
                        {
                            if (!CanUseRow() || !ReferenceEquals(_displayedResults, displayed) || _selectedDocumentGroup != null
                                || button.Visibility != Visibility.Visible
                                || _resultRows.Count(row => row.Card.Visibility == Visibility.Visible
                                    && string.Equals(row.Group, group, StringComparison.Ordinal)) < 2) return;
                            _selectedDocumentGroup = group;
                            _openFeedback.RetirePendingOpen();
                            ApplyReturnedResultFilter();
                            _clearDocumentGroup.Focus(FocusState.Programmatic);
                        };
                        restrictToGroup = button;
                        item.Children.Add(button);
                        AddReturnedExcerptNavigation(item, card, hit, displayed, group);
                    }
                    _resultRows.Add((hit.FileName, hit.Citation, new DocumentSearchResultFilter.SearchableExcerpt(excerpt),
                        card, hit.ReturnedDocumentGroup, restrictToGroup,
                        hit.IsPreviousIndexedVersion));
                    _results.Children.Add(card);
                }
                _returnedResultOrder.Visibility = _resultRows.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
                _resultFilter.Visibility = _filterByExcerpt.Visibility = _resultRows.Count > 0
                    ? Visibility.Visible : Visibility.Collapsed;
                ApplyReturnedResultFilter();
            }
            catch (OperationCanceledException) when (search.IsCancellationRequested) { }
            catch (EnabledDocumentSourcesChangedException)
            {
                if (ReferenceEquals(_activeSearch, search))
                    _status.Text = T("The enabled folders changed during search. Run the search again.",
                        "Le cartelle abilitate sono cambiate durante la ricerca. Esegui di nuovo la ricerca.");
            }
            catch (Exception ex)
            {
                if (ReferenceEquals(_activeSearch, search))
                    _status.Text = scope is not null
                        ? T("Search in the reviewed folder could not be verified. No other folder was searched. Refresh and reselect the folder to try again.",
                            "Non è stato possibile verificare la ricerca nella cartella scelta. Nessun’altra cartella è stata cercata. Aggiorna e seleziona di nuovo la cartella.")
                        : T("Search failed: ", "Ricerca non riuscita: ") + ex.Message;
            }
            finally
            {
                if (ReferenceEquals(_activeSearch, search))
                {
                    _activeSearch = null;
                    HideSearchStop();
                }
            }
        }
    }
}
