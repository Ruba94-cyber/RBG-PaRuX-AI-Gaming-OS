using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using PaRuX.Contracts;
using PaRuX.Services;
using Windows.Foundation;

namespace PaRuX.Views
{
    /// <summary>
    /// Version-aware Workflow Builder surface. The Core never edits a workflow row: saving a
    /// revision creates a new immutable version linked through PreviousVersionId. This view makes
    /// that rule visible by grouping lineage, exposing history and allowing revisions only from the
    /// current leaf.
    /// </summary>
    public sealed class WorkflowWorkspaceView : UserControl
    {
        private static string T(string en, string it) => PaRuX.Services.UiText.Pick(en, it);
        private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
        {
            WriteIndented = true
        };

        private readonly TextBlock _status = new TextBlock { TextWrapping = TextWrapping.Wrap };
        private readonly ProgressBar _busy = new ProgressBar { IsIndeterminate = true, Visibility = Visibility.Collapsed };
        private readonly StackPanel _families = new StackPanel { Spacing = 12 };
        private readonly WorkflowHistoryRefresh _historyRefresh = new();
        private readonly GoalAutomationPreviewVisit _goalPreviewVisits = new();
        private WorkflowAuthoringSnapshot? _workflowHistory;
        private IReadOnlyList<WorkflowDto> _snapshot => _workflowHistory?.Rows ?? Array.Empty<WorkflowDto>();
        private Action? _retireDraftRevision;
        private Action? _retireVersionComparison;
        private Action? _retireVersionInspection;
        private sealed record KeptEditorDraft(WorkflowKeptDraft Snapshot, XamlRoot Root);
        private KeptEditorDraft? _keptEditorDraft;
        private readonly StackPanel _keptDraftActions = new() { Visibility = Visibility.Collapsed, Spacing = 6 };
        // The exact receipt request can contain workflow input. Keep only the most
        // recent ticket in this visible workspace; never persist or display its input.
        private sealed record RetainedRunReview(WorkflowDto Workflow, XamlRoot Root,
            WorkflowQueueSession Session, WorkflowQueueAttempt Attempt);
        private RetainedRunReview? _retainedRunReview;
        // The shared workspace status belongs only to the latest visible run review.
        private object? _runReviewVisit;
        private readonly Button _reviewLastRun = new() { Visibility = Visibility.Collapsed };


        public WorkflowWorkspaceView()
        {
            AutomationProperties.SetAutomationId(_status, "Workflows_Status_Text");
            AutomationProperties.SetName(_status, T("Workflows status", "Stato dei workflow"));
            AutomationProperties.SetAutomationId(_busy, "Workflows_Busy_ProgressBar");
            AutomationProperties.SetName(_busy, T("Workflows loading indicator", "Indicatore di caricamento dei workflow"));
            AutomationProperties.SetAutomationId(_families, "Workflows_Families_List");
            Content = BuildUi();
            Loaded += async (_, _) => { if (Visibility == Visibility.Visible) await RefreshAsync(); };
            Unloaded += (_, _) => ClearRetainedRunReview();
            Unloaded += (_, _) => RetireHistoryRead();
            Unloaded += (_, _) => _goalPreviewVisits.Retire();
            RegisterPropertyChangedCallback(VisibilityProperty, (_, _) =>
            {
                if (Visibility != Visibility.Visible) ClearRetainedRunReview();
                if (Visibility != Visibility.Visible) RetireHistoryRead();
                if (Visibility != Visibility.Visible) _goalPreviewVisits.Retire();
            });
        }

        public async void OnShown() => await RefreshAsync();

        private UIElement BuildUi()
        {
            var scroll = new ScrollViewer
            {
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollMode = ScrollMode.Disabled,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
            };
            var body = new StackPanel
            {
                Spacing = 16,
                Margin = new Thickness(24),
                MaxWidth = 1100,
                HorizontalAlignment = HorizontalAlignment.Center
            };
            scroll.Content = body;

            var header = new Grid { ColumnSpacing = 8 };
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            header.Children.Add(new TextBlock { Text = T("Workflows", "Workflow"), FontSize = 28, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
            AutomationProperties.SetAutomationId((FrameworkElement)header.Children[0], "Workflows_Title_Text");
            var refresh = new Button { Content = T("Refresh", "Aggiorna") };
            AutomationProperties.SetAutomationId(refresh, "Workflows_Refresh_Button");
            refresh.Click += async (_, _) => await RefreshAsync();
            Grid.SetColumn(refresh, 1); header.Children.Add(refresh);
            body.Children.Add(header);
            _reviewLastRun.Content = T("Review last run receipt…", "Rivedi l’ultima ricevuta di esecuzione…");
            AutomationProperties.SetAutomationId(_reviewLastRun, "Workflows_ReviewLastRunReceipt_Button");
            _reviewLastRun.Click += async (_, _) =>
            {
                if (!_reviewLastRun.IsEnabled || _retainedRunReview is not { } retained
                    || !IsLoaded || Visibility != Visibility.Visible || !ReferenceEquals(XamlRoot, retained.Root))
                    return;
                _reviewLastRun.IsEnabled = false;
                try { await RunAsync(retained.Workflow, retained); }
                finally { _reviewLastRun.IsEnabled = true; }
            };
            body.Children.Add(_reviewLastRun);
            body.Children.Add(new TextBlock
            {
                Text = T("Reusable AgentTask graphs with immutable version history. Revising never overwrites a version; every saved change becomes the next version in the same lineage.", "Grafi AgentTask riutilizzabili con cronologia di versioni immutabili. Rivedere non sovrascrive mai una versione; ogni modifica salvata diventa la versione successiva nella stessa linea."),
                TextWrapping = TextWrapping.Wrap,
                Opacity = 0.78
            });
            var previewGoal = new Button { Content = T("Preview automation from a goal…", "Anteprima automazione da un obiettivo…") };
            AutomationProperties.SetAutomationId(previewGoal, "Workflows_PreviewGoal_Button");
            previewGoal.Click += async (_, _) => await PreviewGoalAsync();
            body.Children.Add(previewGoal);
            var schedules = new Button { Content = T("Scheduled research…", "Ricerche pianificate…") };
            AutomationProperties.SetAutomationId(schedules, "Workflows_ResearchSchedules_Button");
            schedules.Click += async (_, _) => await ManageGoalSchedulesAsync();
            body.Children.Add(schedules);
            var proposals = new Button { Content = T("Phone research proposals…", "Proposte di ricerca dal telefono…") };
            AutomationProperties.SetAutomationId(proposals, "Workflows_ResearchProposals_Button");
            proposals.Click += async (_, _) =>
            {
                proposals.IsEnabled = false;
                try { await ReviewGoalResearchProposalsAsync(); }
                finally { proposals.IsEnabled = true; }
            };
            body.Children.Add(proposals);
            var create = new Button { Content = T("New workflow…", "Nuovo workflow…") };
            AutomationProperties.SetAutomationId(create, "Workflows_New_Button");
            create.Click += async (_, _) => await CreateOrReviseAsync(null);
            body.Children.Add(create);
            var resumeDraft = new Button { Content = T("Resume unsaved draft…", "Riprendi la bozza non salvata…") };
            AutomationProperties.SetAutomationId(resumeDraft, "Workflows_ResumeKeptDraft_Button");
            resumeDraft.Click += async (_, _) =>
            {
                if (_keptEditorDraft is not { } kept || !IsLoaded || Visibility != Visibility.Visible) return;
                if (!ReferenceEquals(XamlRoot, kept.Root)
                    || !kept.Snapshot.TryResolve(PaRuXServerController.TryReadReviewedCoreIdentity(), _workflowHistory, out var previous))
                {
                    _status.Text = T("The kept draft no longer matches the reviewed Core or workflow version. Nothing was saved.",
                        "La bozza conservata non corrisponde più al Core o alla versione verificati. Non è stato salvato nulla.");
                    return;
                }
                await CreateOrReviseAsync(previous, resume: kept);
            };
            var discardDraft = new Button { Content = T("Discard kept draft…", "Elimina la bozza conservata…") };
            AutomationProperties.SetAutomationId(discardDraft, "Workflows_DiscardKeptDraft_Button");
            discardDraft.Click += async (_, _) => await ConfirmDiscardKeptDraftAsync(discardDraft);
            var detachSuperseded = new Button
            {
                Content = new TextBlock
                {
                    Text = T("Keep superseded edits as a separate draft…", "Conserva le modifiche superate come bozza separata…"),
                    TextWrapping = TextWrapping.Wrap
                }
            };
            AutomationProperties.SetAutomationId(detachSuperseded, "Workflows_DetachKeptDraft_Button");
            detachSuperseded.Click += async (_, _) =>
            {
                if (_keptEditorDraft is not { } kept || _workflowHistory is not { } reviewed
                    || !IsLoaded || Visibility != Visibility.Visible || XamlRoot is not { } root
                    || !ReferenceEquals(root, kept.Root))
                    return;

                if (kept.Snapshot.DetachSuperseded(PaRuXServerController.TryReadReviewedCoreIdentity(), reviewed,
                    out var reviewedSuccessor) is null)
                {
                    _status.Text = T("A separate draft is available only after this exact saved version was superseded. No draft was changed.",
                        "Puoi conservare una bozza separata solo dopo che questa esatta versione salvata è stata superata. Nessuna bozza è stata modificata.");
                    return;
                }

                bool OwnsReview() => IsLoaded && Visibility == Visibility.Visible && ReferenceEquals(XamlRoot, root)
                    && ReferenceEquals(_workflowHistory, reviewed) && ReferenceEquals(_keptEditorDraft, kept)
                    && PaRuXServerController.TryReadReviewedCoreIdentity() == reviewed.Core;
                using var visit = new CancellationTokenSource();
                void Retire(object sender, RoutedEventArgs args) => visit.Cancel();
                Unloaded += Retire;
                long visibility = RegisterPropertyChangedCallback(VisibilityProperty, (_, _) =>
                {
                    if (Visibility != Visibility.Visible) visit.Cancel();
                });
                detachSuperseded.IsEnabled = false;
                try
                {
                    var confirmation = new ContentDialog
                    {
                        Title = T("Keep the unsent edits as a separate draft?", "Conservare le modifiche non inviate come bozza separata?"),
                        Content = T("This keeps the text and steps in this session without a link to the old version. Nothing will be saved or run.",
                            "Testo e passaggi saranno conservati per questa sessione senza legame con la vecchia versione. Non verrà salvato né eseguito nulla."),
                        PrimaryButtonText = T("Keep separate draft", "Conserva bozza separata"),
                        CloseButtonText = T("Cancel", "Annulla"),
                        DefaultButton = ContentDialogButton.Close, XamlRoot = root
                    };
                    if (await confirmation.ShowAsync() != ContentDialogResult.Primary
                        || visit.IsCancellationRequested || !OwnsReview()) return;

                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(visit.Token);
                    timeout.CancelAfter(TimeSpan.FromSeconds(12));
                    var observed = await WorkflowClient.Current.ReadAuthoringHistoryAsync(
                        reviewed.Core, allowInitialStart: false, timeout.Token);
                    if (timeout.IsCancellationRequested || !OwnsReview()) return;
                    if (kept.Snapshot.DetachSuperseded(reviewed.Core, observed, out var currentSuccessor) is not { } detached
                        || !WorkflowKeptDraft.SameVersion(currentSuccessor, reviewedSuccessor)
                        || !ReplaceKeptEditorDraft(kept, new(detached, root)))
                    {
                        _status.Text = T("The reviewed history or draft changed. No draft was replaced.",
                            "La cronologia verificata o la bozza è cambiata. Nessuna bozza è stata sostituita.");
                        return;
                    }

                    _status.Text = T("Edits kept as a separate unsaved draft. Use Resume to edit them. Nothing was saved or run.",
                        "Modifiche conservate come bozza separata non salvata. Usa Riprendi per modificarla. Non è stato salvato né eseguito nulla.");
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    if (!visit.IsCancellationRequested && OwnsReview())
                        _status.Text = T("The exact workflow history could not be verified. Your kept draft was not changed.",
                            "Impossibile verificare la cronologia esatta del workflow. La bozza conservata non è stata modificata.");
                }
                finally
                {
                    Unloaded -= Retire;
                    UnregisterPropertyChangedCallback(VisibilityProperty, visibility);
                    detachSuperseded.IsEnabled = true;
                }
            };
            _keptDraftActions.Children.Add(resumeDraft);
            _keptDraftActions.Children.Add(detachSuperseded);
            _keptDraftActions.Children.Add(discardDraft);
            body.Children.Add(_keptDraftActions);
            var paste = new Button { Content = T("Review pasted template…", "Rivedi modello incollato…") };
            AutomationProperties.SetAutomationId(paste, "Workflows_PasteTemplate_Button");
            paste.Click += async (_, _) => await ImportTemplateTextAsync();
            body.Children.Add(paste);
            body.Children.Add(_busy);
            body.Children.Add(_status);
            body.Children.Add(_families);
            return scroll;
        }

        private async Task PreviewGoalAsync()
        {
            if (!IsLoaded || Visibility != Visibility.Visible || XamlRoot is not { } root) return;
            var visit = _goalPreviewVisits.Begin(root);
            bool OwnsPreview() => _goalPreviewVisits.Owns(visit, XamlRoot, IsLoaded && Visibility == Visibility.Visible);
            var goal = new TextBox
            {
                Header = T("What should the automation deliver?", "Quale risultato deve produrre l’automazione?"),
                PlaceholderText = T("For example, find trends and draft five post ideas.",
                    "Per esempio, trova le tendenze e proponi cinque bozze di post."),
                MaxLength = GoalAutomationDraft.MaximumGoalCharacters,
                AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 90
            };
            AutomationProperties.SetAutomationId(goal, "Workflows_PreviewGoal_TextBox");
            var research = new CheckBox { Content = T("Include public Internet sources in the plan", "Includi fonti Internet pubbliche nel piano") };
            AutomationProperties.SetAutomationId(research, "Workflows_PreviewGoal_PublicSources");
            var panel = new StackPanel { Spacing = 8 };
            panel.Children.Add(goal);
            panel.Children.Add(research);
            var prompt = new ContentDialog
            {
                Title = T("Describe your goal", "Descrivi il tuo obiettivo"),
                Content = panel,
                PrimaryButtonText = T("Preview steps", "Vedi i passaggi"),
                CloseButtonText = T("Cancel", "Annulla"),
                DefaultButton = ContentDialogButton.Close,
                XamlRoot = root
            };
            AutomationProperties.SetAutomationId(prompt, "Workflows_PreviewGoal_InputDialog");
            if (await prompt.ShowAsync() != ContentDialogResult.Primary || !OwnsPreview()) return;

            GoalAutomationDraft draft;
            try { draft = GoalAutomationDraft.Create(goal.Text, research.IsChecked == true); }
            catch (ArgumentException)
            {
                _status.Text = T("Enter a goal before opening the preview.", "Inserisci un obiettivo prima di aprire l’anteprima.");
                return;
            }

            var steps = new StackPanel { Spacing = 10 };
            steps.Children.Add(new TextBlock { Text = draft.Goal, TextWrapping = TextWrapping.Wrap });
            steps.Children.Add(new TextBlock
            {
                Text = draft.WantsPublicResearch
                    ? T("Preview only. No websites were opened. Sources must be approved before running.",
                        "Solo anteprima. Nessun sito è stato aperto. Le fonti vanno approvate prima dell’esecuzione.")
                    : T("Preview only. Nothing was run, saved or scheduled.",
                        "Solo anteprima. Nulla è stato eseguito, salvato o pianificato."),
                TextWrapping = TextWrapping.Wrap
            });
            for (int i = 0; i < draft.Steps.Count; i++)
            {
                var step = draft.Steps[i];
                string description = step.Stage switch
                {
                    GoalAutomationDraftStage.CollectPublicSources => T("Collect approved public sources", "Raccogli fonti pubbliche approvate"),
                    GoalAutomationDraftStage.AcceptSuppliedMaterial => T("Receive material supplied by you", "Ricevi il materiale che fornisci"),
                    GoalAutomationDraftStage.OrganizeEvidence => T("Remove duplicates and organize sources", "Elimina duplicati e ordina le fonti"),
                    GoalAutomationDraftStage.AnalyzeEvidence => T("Analyze evidence and separate facts from estimates", "Analizza le fonti e separa fatti e stime"),
                    _ => T("Draft the requested result with sources", "Prepara il risultato richiesto con le fonti")
                };
                string model = step.Model == GoalAutomationLocalModel.Auto
                    ? T("Local model selected when running", "Modello locale scelto all’esecuzione")
                    : T("No AI model needed", "Non serve un modello AI");
                steps.Children.Add(new TextBlock { Text = $"{i + 1}. {description} ({model})", TextWrapping = TextWrapping.Wrap });
            }
            var preview = new ContentDialog
            {
                Title = T("Automation preview", "Anteprima automazione"),
                Content = new ScrollViewer { Content = steps, MaxHeight = 350 },
                PrimaryButtonText = draft.WantsPublicResearch ? T("Review source scope…", "Rivedi il perimetro delle fonti…") : string.Empty,
                CloseButtonText = T("Close", "Chiudi"),
                DefaultButton = ContentDialogButton.Close,
                XamlRoot = root
            };
            AutomationProperties.SetAutomationId(preview, "Workflows_PreviewGoal_ResultDialog");
            if (OwnsPreview() && await preview.ShowAsync() == ContentDialogResult.Primary
                && OwnsPreview() && draft.WantsPublicResearch)
                await CollectGoalSourcesAsync(draft.Goal, root, OwnsPreview);
        }

        private async Task CollectGoalSourcesAsync(string privateGoal, XamlRoot root, Func<bool> ownsPreview)
        {
            // The public query is separately authored; never prefill the private goal.
            var phrase = new TextBox { Header = T("Public search phrase", "Frase di ricerca pubblica"), MaxLength = 240 };
            var domains = new TextBox
            {
                Header = T("Up to three approved domains, separated by commas", "Fino a tre domini approvati, separati da virgole"),
                MaxLength = 761, PlaceholderText = T("example.org, news.example.com", "esempio.org, notizie.esempio.com")
            };
            var interval = new NumberBox
            {
                Header = T("Minutes between runs (saved approval only)", "Minuti tra le esecuzioni (solo approvazione salvata)"),
                Minimum = 60, Maximum = 43200, Value = 1440, SmallChange = 60,
                SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact
            };
            var localDraft = new CheckBox
            {
                Content = T("Also prepare a draft using local AI when scheduled",
                    "Prepara anche una bozza con l’IA locale quando la ricerca è pianificata")
            };
            var maximumIdeas = new NumberBox
            {
                Header = T("Maximum ideas in a draft", "Numero massimo di proposte nella bozza"),
                Minimum = 1, Maximum = 10, Value = 5, IsEnabled = false,
                SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact
            };
            var socialPost = new CheckBox
            {
                Content = new TextBlock
                {
                    Text = T("Draft social posts for review only (no publication)", "Prepara post social da rivedere (nessuna pubblicazione)"),
                    TextWrapping = TextWrapping.Wrap
                },
                IsEnabled = false
            };
            AutomationProperties.SetAutomationId(socialPost, "Workflows_PublicSearch_SocialDraft");
            localDraft.Checked += (_, _) => { maximumIdeas.IsEnabled = true; socialPost.IsEnabled = true; };
            localDraft.Unchecked += (_, _) => { maximumIdeas.IsEnabled = false; socialPost.IsChecked = false; socialPost.IsEnabled = false; };
            AutomationProperties.SetAutomationId(localDraft, "Workflows_PublicSearch_LocalDraft");
            AutomationProperties.SetAutomationId(maximumIdeas, "Workflows_PublicSearch_MaximumIdeas");
            AutomationProperties.SetAutomationId(interval, "Workflows_PublicSearch_Interval");
            AutomationProperties.SetAutomationId(phrase, "Workflows_PublicSearch_Phrase");
            AutomationProperties.SetAutomationId(domains, "Workflows_PublicSearch_Hosts");
            var panel = new StackPanel { Spacing = 8 };
            panel.Children.Add(new TextBlock
            {
                Text = T("This run searches only the public phrase and reads up to four pages from the domains below, without asking for each link. It does not publish or schedule anything.",
                    "Questa prova cerca la frase pubblica e legge fino a quattro pagine dei domini sotto, senza chiedere conferma per ogni link. Non pubblica né pianifica nulla."),
                TextWrapping = TextWrapping.Wrap
            });
            // The search engine is a dependency of this research, so its setup sits where the search is asked for.
            panel.Children.Add(new PaRuX.Controls.SearchEngineSetupPanel());
            panel.Children.Add(phrase);
            panel.Children.Add(domains);
            panel.Children.Add(interval);
            panel.Children.Add(new TextBlock
            {
                Text = T("Private goal, kept on this PC: ", "Obiettivo privato, conservato su questo PC: ") + privateGoal,
                TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true
            });
            panel.Children.Add(localDraft);
            panel.Children.Add(maximumIdeas);
            panel.Children.Add(socialPost);
            panel.Children.Add(new TextBlock
            {
                Text = T("New drafts use only sources with a declared publication date within 30 days of retrieval. Older or undated pages remain available in the source collection.",
                    "Le nuove bozze usano solo fonti con data di pubblicazione dichiarata nei 30 giorni precedenti la consultazione. Le pagine più vecchie o senza data restano consultabili nella raccolta."),
                TextWrapping = TextWrapping.Wrap
            });
            var prompt = new ContentDialog
            {
                Title = T("Review research and draft permissions", "Rivedi le autorizzazioni per ricerca e bozza"),
                Content = new ScrollViewer { Content = panel, MaxHeight = 430 },
                PrimaryButtonText = T("Collect once", "Raccogli una volta"),
                SecondaryButtonText = T("Save approval only", "Salva solo l’approvazione"),
                CloseButtonText = T("Cancel", "Annulla"),
                DefaultButton = ContentDialogButton.Close,
                XamlRoot = root
            };
            AutomationProperties.SetAutomationId(prompt, "Workflows_PublicSearch_ConfirmScopeDialog");
            if (!ownsPreview()) return;
            var choice = await prompt.ShowAsync();
            if (!ownsPreview() || choice is not (ContentDialogResult.Primary or ContentDialogResult.Secondary)) return;
            string[] hosts = domains.Text.Split(',').Select(value => value.Trim()).ToArray();
            if (string.IsNullOrWhiteSpace(phrase.Text) || hosts.Length > 3 || hosts.Any(string.IsNullOrWhiteSpace))
            {
                _status.Text = T("Enter a phrase and one to three approved domains.", "Inserisci una frase e da uno a tre domini approvati.");
                return;
            }

            try
            {
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(100));
                var scope = new GoalResearchScope(phrase.Text.Trim(), hosts, MaxPages: 4);
                if (choice == ContentDialogResult.Secondary)
                {
                    if (!double.IsFinite(interval.Value) || interval.Value < 60 || interval.Value > 43200 ||
                        interval.Value != Math.Truncate(interval.Value))
                    {
                        _status.Text = T("Use a whole-minute interval from 60 to 43200.", "Scegli un intervallo in minuti interi da 60 a 43200.");
                        return;
                    }
                    GoalResearchScopeApproval approved;
                    if (localDraft.IsChecked == true)
                    {
                        if (privateGoal.Length > ApproveGoalResearchDraftRequest.MaximumPrivateGoalCharacters)
                        {
                            _status.Text = T("Shorten the private goal to at most 1024 characters before saving a draft.",
                                "Riduci l’obiettivo privato a un massimo di 1024 caratteri prima di salvare la bozza.");
                            return;
                        }
                        if (!double.IsFinite(maximumIdeas.Value) || maximumIdeas.Value is < 1 or > 10
                            || maximumIdeas.Value != Math.Truncate(maximumIdeas.Value))
                        {
                            _status.Text = T("Choose 1 to 10 ideas.", "Scegli da 1 a 10 proposte.");
                            return;
                        }
                        var draftRequest = new ApproveGoalResearchDraftRequest(scope, (int)interval.Value,
                            ConfirmStandingScope: true, PrivateGoal: privateGoal, MaximumIdeas: (int)maximumIdeas.Value,
                            ConfirmLocalDraft: true, OutputFormat: socialPost.IsChecked == true
                                ? ApproveGoalResearchDraftRequest.SocialPostFormat : null);
                        approved = await WorkflowClient.Current.SaveGoalResearchDraftApprovalAsync(draftRequest, deadline.Token);
                        if (draftRequest.OutputFormat is not null)
                        {
                            var saved = await WorkflowClient.Current.GetGoalResearchScheduleAsync(approved.Revision, deadline.Token);
                            if (saved.OwnerDraft is not { } recipe || recipe.OutputFormat != draftRequest.OutputFormat
                                || recipe.PrivateGoal != draftRequest.PrivateGoal || recipe.MaximumIdeas != draftRequest.MaximumIdeas
                                || saved.Overview.Approval.Revision != approved.Revision)
                            {
                                _status.Text = T("The saved social format could not be verified. No schedule was changed.",
                                    "Impossibile verificare il formato social salvato. Nessuna pianificazione modificata.");
                                return;
                            }
                        }
                    }
                    else
                    {
                        approved = await WorkflowClient.Current.SaveGoalResearchApprovalAsync(
                            new(scope, (int)interval.Value, ConfirmStandingScope: true), deadline.Token);
                    }
                    _status.Text = T("Approval saved without changing the schedule. Open Scheduled research to review it. Revision: ",
                        "Approvazione salvata senza modificare la pianificazione. Apri Ricerche pianificate per rivederla. Revisione: ") + approved.Revision;
                    return;
                }
                var request = new GoalResearchBatchRequest(scope, ConfirmScopedRead: true);
                var result = await WorkflowClient.Current.CollectGoalSourcesAsync(request, deadline.Token);
                var evidence = new StackPanel { Spacing = 8 };
                evidence.Children.Add(new TextBlock
                {
                    Text = T($"Read {result.Pages.Count} excerpts from {result.AttemptedPages} attempts. Identical or nearly identical excerpts omitted: {result.DuplicateExcerpts}. Unreadable pages: {result.UnreadablePages}. Unavailable domains: {result.UnavailableHosts}. Publication dates not verified.",
                        $"Letti {result.Pages.Count} estratti su {result.AttemptedPages} tentativi. Estratti uguali o quasi uguali omessi: {result.DuplicateExcerpts}. Pagine illeggibili: {result.UnreadablePages}. Domini non disponibili: {result.UnavailableHosts}. Date di pubblicazione non verificate."),
                    TextWrapping = TextWrapping.Wrap
                });
                foreach (GoalResearchPage page in result.Pages)
                {
                    evidence.Children.Add(new TextBlock
                    {
                        Text = page.Title + "\n" + page.Url + "\n"
                            + T("Retrieved ", "Consultata il ") + page.RetrievedUtc.ToLocalTime().ToString("g")
                            + (page.Truncated ? T(" (shortened)", " (estratto abbreviato)") : string.Empty)
                            + "\n" + PublicationCaption(page) + "\n" + page.Excerpt,
                        TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true
                    });
                }
                var found = new ContentDialog
                {
                    Title = T("Collected source excerpts", "Estratti delle fonti raccolte"),
                    Content = new ScrollViewer { Content = evidence, MaxHeight = 360 },
                    CloseButtonText = T("Close", "Chiudi"),
                    DefaultButton = ContentDialogButton.Close,
                    XamlRoot = XamlRoot
                };
                AutomationProperties.SetAutomationId(found, "Workflows_PublicSearch_CollectedDialog");
                await found.ShowAsync();
            }
            catch (OperationCanceledException)
            { _status.Text = T("Collection exceeded its time limit.", "La raccolta ha superato il tempo disponibile."); }
            catch (Exception ex)
            { _status.Text = T("Source collection did not complete: ", "La raccolta di fonti non è riuscita: ") + ex.Message; }
        }

        private async Task ReviewGoalResearchProposalsAsync()
        {
            _status.Text = string.Empty;
            try
            {
                List<GoalResearchProposalReview> entries;
                using (var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15)))
                    entries = await WorkflowClient.Current.ListGoalResearchProposalsAsync(deadline.Token);
                if (entries.Count == 0)
                {
                    _status.Text = T("No phone research proposals awaiting review.", "Nessuna proposta di ricerca dal telefono da esaminare.");
                    return;
                }
                var list = new ListBox { SelectionMode = SelectionMode.Single, MaxHeight = 340 };
                AutomationProperties.SetAutomationId(list, "Workflows_ResearchProposals_List");
                foreach (var entry in entries)
                    list.Items.Add(new TextBlock
                    {
                        Text = entry.Scope.SearchPhrase + "\n" + entry.SubmittedUtc.ToLocalTime().ToString("g")
                            + " · " + T("Device: ", "Dispositivo: ") + entry.DeviceId,
                        TextWrapping = TextWrapping.Wrap
                    });
                var pick = new ContentDialog
                {
                    Title = T("Phone research proposals", "Proposte di ricerca dal telefono"),
                    Content = list, PrimaryButtonText = T("Review selected", "Esamina selezionata"),
                    CloseButtonText = T("Close", "Chiudi"), DefaultButton = ContentDialogButton.Close,
                    IsPrimaryButtonEnabled = false, XamlRoot = XamlRoot
                };
                list.SelectionChanged += (_, _) => pick.IsPrimaryButtonEnabled = list.SelectedIndex >= 0;
                if (await pick.ShowAsync() != ContentDialogResult.Primary ||
                    list.SelectedIndex < 0 || list.SelectedIndex >= entries.Count) return;

                var chosen = entries[list.SelectedIndex];
                if (!IsResearchDigest(chosen.ProposalId))
                    throw new InvalidOperationException();
                var panel = new StackPanel { Spacing = 8 };
                void Add(string value) => panel.Children.Add(new TextBlock
                {
                    Text = value, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true
                });
                Add(T("Private goal, used only by local models:", "Obiettivo privato, usato solo dai modelli locali:"));
                Add(chosen.PrivateGoal);
                Add(T("Public search query: ", "Ricerca pubblica: ") + chosen.Scope.SearchPhrase);
                Add(T("Allowed hostnames: ", "Domini consentiti: ") + string.Join(", ", chosen.Scope.ApprovedHosts));
                Add(T($"Every {chosen.IntervalMinutes} min; up to {chosen.Scope.MaxPages} pages and {chosen.MaximumIdeas} ideas.",
                    $"Ogni {chosen.IntervalMinutes} min; al massimo {chosen.Scope.MaxPages} pagine e {chosen.MaximumIdeas} idee."));
                Add(T("Review deadline: ", "Scadenza per la revisione: ") + chosen.ExpiresUtc.ToLocalTime().ToString("g"));
                Add(T("Approval saves this scope. It does not activate the schedule or share results with the phone. Check that the public query contains no private information.",
                    "L’approvazione salva questo perimetro. Non attiva la ricerca e non condivide risultati con il telefono. Verifica che la ricerca pubblica non contenga informazioni private."));
                var review = new ContentDialog
                {
                    Title = T("Review exact proposal", "Esamina la proposta"),
                    Content = new ScrollViewer { Content = panel, MaxHeight = 360, VerticalScrollBarVisibility = ScrollBarVisibility.Auto },
                    PrimaryButtonText = T("Approve scope", "Approva perimetro"),
                    SecondaryButtonText = T("Dismiss proposal", "Rifiuta proposta"),
                    CloseButtonText = T("Close", "Chiudi"), DefaultButton = ContentDialogButton.Close, XamlRoot = XamlRoot
                };
                AutomationProperties.SetAutomationId(review, "Workflows_ResearchProposals_Review");
                var action = await review.ShowAsync();
                if (action is not (ContentDialogResult.Primary or ContentDialogResult.Secondary)) return;
                bool approve = action == ContentDialogResult.Primary;
                using var changeDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                var decision = await WorkflowClient.Current.ReviewGoalResearchProposalAsync(chosen.ProposalId, approve, changeDeadline.Token);
                if (!string.Equals(decision.ProposalId, chosen.ProposalId, StringComparison.Ordinal) ||
                    decision.Status != (approve ? "approved" : "dismissed") ||
                    (approve ? !IsResearchDigest(decision.ApprovalRevision) : decision.ApprovalRevision is not null))
                    throw new InvalidOperationException();
                _status.Text = approve
                    ? T("Scope approved, not active. Open Scheduled research to enable it or share access.",
                        "Perimetro approvato, non attivo. Apri Ricerche pianificate per attivarlo o condividerne l’accesso.")
                    : T("Proposal dismissed.", "Proposta rifiutata.");
            }
            catch (Exception)
            {
                _status.Text = T("Could not confirm the proposal state. Reopen Phone research proposals and Scheduled research before trying again.",
                    "Impossibile confermare lo stato. Riapri Proposte di ricerca dal telefono e Ricerche pianificate prima di riprovare.");
            }
        }

        private static bool IsResearchDigest(string? value) =>
            value is { Length: 64 } && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

        private async Task ManageGoalSchedulesAsync()
        {
            if (!IsLoaded || Visibility != Visibility.Visible || XamlRoot is not { } reviewRoot) return;
            using var visitLifetime = new CancellationTokenSource();
            bool reviewRetired = false;
            ContentDialog? openDialog = null;
            bool IsCurrentVisit() => !reviewRetired && IsLoaded && Visibility == Visibility.Visible
                && ReferenceEquals(XamlRoot, reviewRoot);
            void RetireReview()
            {
                if (reviewRetired) return;
                reviewRetired = true;
                visitLifetime.Cancel();
                openDialog?.Hide();
            }
            void OnVisitDialogClosed(ContentDialog sender, ContentDialogClosedEventArgs args)
            {
                if (ReferenceEquals(openDialog, sender)) openDialog = null;
            }
            RoutedEventHandler onReviewUnloaded = (_, _) => RetireReview();
            Unloaded += onReviewUnloaded;
            long reviewVisibility = RegisterPropertyChangedCallback(VisibilityProperty, (_, _) =>
            {
                // MainWindow collapses the cached workspace without unloading it.
                if (Visibility != Visibility.Visible) RetireReview();
            });
            try
            {
                if (PaRuXServerController.TryReadReviewedCoreIdentity() is not { } reviewPeer)
                {
                    _status.Text = T("Start Core, then reopen Scheduled research to review the saved runs.",
                        "Avvia Core, poi riapri Ricerche pianificate per rivedere le esecuzioni salvate.");
                    return;
                }
                List<GoalResearchScheduleOverview> entries;
                using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(visitLifetime.Token))
                {
                    deadline.CancelAfter(TimeSpan.FromSeconds(15));
                    entries = await WorkflowClient.Current.ListGoalResearchSchedulesReviewedAsync(reviewPeer, deadline.Token);
                    deadline.Token.ThrowIfCancellationRequested();
                }
                if (!IsCurrentVisit()) return;
                if (entries.Count == 0)
                {
                    _status.Text = T("No saved research approval. Preview a goal and save its source scope first.",
                        "Nessuna approvazione salvata. Apri l’anteprima di un obiettivo e salva prima il perimetro delle fonti.");
                    return;
                }
                var list = new ListBox { SelectionMode = SelectionMode.Single, MaxHeight = 340 };
                AutomationProperties.SetAutomationId(list, "Workflows_ResearchSchedules_List");
                foreach (var entry in entries)
                    list.Items.Add(new TextBlock
                    {
                        Text = entry.Approval.Scope.SearchPhrase + " • " + ScheduleState(entry) + "\n"
                        + (entry.LocalDraft ? T("Research + local draft", "Ricerca + bozza locale") : T("Sources only", "Solo fonti")) + "\n"
                            + string.Join(", ", entry.Approval.Scope.ApprovedHosts)
                            + $" ({entry.Approval.IntervalMinutes} min)",
                        TextWrapping = TextWrapping.Wrap
                    });
                var pick = new ContentDialog
                {
                    Title = T("Scheduled research", "Ricerche pianificate"), Content = list,
                    PrimaryButtonText = T("Review selected", "Rivedi selezionata"),
                    CloseButtonText = T("Close", "Chiudi"), DefaultButton = ContentDialogButton.Close,
                    IsPrimaryButtonEnabled = false, XamlRoot = XamlRoot
                };
                bool CanReviewSelection() => list.SelectedIndex >= 0 && list.SelectedIndex < entries.Count
                    && !entries[list.SelectedIndex].StateUnavailable;
                list.SelectionChanged += (_, _) => pick.IsPrimaryButtonEnabled = CanReviewSelection();
                ContentDialogResult selected;
                openDialog = pick;
                pick.Closed += OnVisitDialogClosed;
                try { selected = await pick.ShowAsync(); }
                finally
                {
                    pick.Closed -= OnVisitDialogClosed;
                    if (ReferenceEquals(openDialog, pick)) openDialog = null;
                }
                if (!IsCurrentVisit() || selected != ContentDialogResult.Primary || !CanReviewSelection()) return;
                var selectedApproval = entries[list.SelectedIndex].Approval;
                var revision = selectedApproval.Revision;
                WorkflowClient.GoalResearchPolicyReview policy;
                using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(visitLifetime.Token))
                {
                    deadline.CancelAfter(TimeSpan.FromSeconds(15));
                    policy = await WorkflowClient.Current.GetGoalResearchPolicyReviewAsync(reviewPeer, revision, deadline.Token);
                    deadline.Token.ThrowIfCancellationRequested();
                }
                if (!IsCurrentVisit()) return;
                GoalResearchScheduleDetails details = policy.Details;
                if (PaRuXServerController.TryReadReviewedCoreIdentity() != reviewPeer
                    || !GoalResearchSavedCollectionPresenter.MatchesReviewedApproval(selectedApproval, details.Overview))
                    throw new InvalidOperationException(T("The reviewed schedule state could not be confirmed.", "Impossibile confermare lo stato della pianificazione selezionata."));
                var overview = details.Overview;
                var settledOpening = GoalResearchSavedCollectionPresenter.PresentSettledOpening(
                    selectedApproval, details, PaRuX.Services.UiText.IsItalian);
                var approval = overview.Approval;
                var panel = new StackPanel { Spacing = 8 };
                void Add(string value) => panel.Children.Add(new TextBlock
                {
                    Text = value, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true
                });
                Add(approval.Scope.SearchPhrase + "\n" + string.Join(", ", approval.Scope.ApprovedHosts));
                Add(T($"Every {approval.IntervalMinutes} min; up to {approval.Scope.MaxPages} pages.",
                    $"Ogni {approval.IntervalMinutes} min; fino a {approval.Scope.MaxPages} pagine."));
                Add(ScheduleState(overview));
                if (policy.PolicyRevision is null)
                    Add(T("This Core cannot confirm a reviewed schedule change. Pause and Enable are unavailable in this review.",
                        "Questo Core non può confermare una modifica verificata. Pausa e Attiva non sono disponibili in questa revisione."));
                if (details.OwnerDraft is { } recipe)
                {
                    Add(T("Private goal: ", "Obiettivo privato: ") + recipe.PrivateGoal);
                    Add(recipe.OutputFormat == ApproveGoalResearchDraftRequest.SocialPostFormat
                        ? T($"Up to {recipe.MaximumIdeas} local social-post drafts for review only. Never published by this workflow.",
                            $"Fino a {recipe.MaximumIdeas} bozze social locali da rivedere. Questo workflow non le pubblica.")
                        : T($"Local draft with up to {recipe.MaximumIdeas} ideas.",
                            $"Bozza locale con un massimo di {recipe.MaximumIdeas} proposte."));
                }
                if (overview.NextDueUtc is { } due)
                    Add(T("Next eligible run: ", "Prossima esecuzione prevista: ") + due.ToLocalTime().ToString("g"));
                Add(T("PaRuX Core must be running on the PC at execution time.", "PaRuX Core deve essere in esecuzione sul PC al momento della ricerca."));
                Add(overview.Enabled
                    ? T("Pause prevents future runs; a collection already running is not stopped by Pause.",
                        "La pausa impedisce le esecuzioni future; una raccolta già in corso non viene fermata.")
                    : overview.LocalDraft
                        ? T("Enable allows the approved search and local drafting to repeat without asking again. Nothing is published.",
                            "Attiva ripete la ricerca e prepara bozze in locale senza chiedere ogni volta. Non pubblica nulla.")
                        : T("Enable allows the PC to search these exact sources on this schedule without asking again. It does not publish.",
                            "Attiva consente al PC di cercare su queste fonti all’orario previsto, senza chiedere ogni volta. Non pubblica nulla."));
                if (settledOpening is null && overview.LastOutcome is { } outcome)
                    Add(outcome switch
                    {
                        "collected" => T("Last run: sources collected.", "Ultima esecuzione: fonti raccolte."),
                        "draft_ready" => T("Last recorded status: draft reported ready.", "Ultimo stato registrato: bozza segnalata come pronta."),
                        "failed" => T("Last run: no usable result.", "Ultima esecuzione: nessun risultato utilizzabile."),
                        "interrupted" => T("Last run: interrupted.", "Ultima esecuzione: interrotta."),
                        _ => T("Last run: status unavailable.", "Ultima esecuzione: stato non disponibile.")
                    });
                var resultPanel = new StackPanel { Spacing = 8, Visibility = Visibility.Collapsed };
                AutomationProperties.SetAutomationId(resultPanel, "Workflows_ResearchSchedules_ExactRunResult");
                panel.Children.Add(resultPanel);
                var savedAtOpeningPanel = new StackPanel { Spacing = 8, Visibility = Visibility.Collapsed };
                AutomationProperties.SetAutomationId(savedAtOpeningPanel, "Workflows_ResearchSchedules_SavedAtOpening");
                panel.Children.Add(savedAtOpeningPanel);

                void AddResultLine(string value) => AddSavedResultLine(savedAtOpeningPanel, value);
                void RenderResultContent(GoalResearchSavedCollection collection, GoalResearchSavedDraft? draft,
                    StackPanel? target = null)
                {
                    var result = target ?? savedAtOpeningPanel;
                    void AddContent(string value) => AddSavedResultLine(result, value);
                    if (draft is not null) AddDraftResult(draft, collection, approval.Scope.ApprovedHosts, result,
                        target is null ? "SavedAtOpening" : "ExactRunResult");
                    int sourceNumber = 0;
                    foreach (var page in collection.Result.Pages)
                        AddContent($"{++sourceNumber}. " + page.Title + "\n"
                            + GoalResearchSavedCollectionPresenter.PresentSavedSourceAddress(page.Url, approval.Scope.ApprovedHosts, PaRuX.Services.UiText.IsItalian)
                            + "\n" + T("Retrieved ", "Consultata il ")
                            + page.RetrievedUtc.ToLocalTime().ToString("g")
                            + (page.Truncated ? T(" (shortened)", " (estratto abbreviato)") : string.Empty)
                            + "\n" + PublicationCaption(page) + "\n" + page.Excerpt);
                }
                void RenderExactRunResult(GoalResearchSavedCollectionPresenter.ExactRunResult result, bool bringIntoView)
                {
                    resultPanel.Children.Clear();
                    AddSavedResultLine(resultPanel, result.Summary);
                    if (result.Collection is { } collection) RenderResultContent(collection, result.Draft, resultPanel);
                    resultPanel.Visibility = Visibility.Visible;
                    if (bringIntoView) resultPanel.StartBringIntoView();
                }
                if (settledOpening is { } settled)
                    RenderExactRunResult(settled.Result, bringIntoView: false);

                if (details.LastCollection is { } previousCollection && previousCollection.RunId != settledOpening?.RunId)
                {
                    // When a run is being watched, a contradictory collection naming that
                    // same active run is not previous saved evidence.
                    bool activeCollection = overview.Running && overview.ActiveRunId == previousCollection.RunId;
                    if (!activeCollection)
                    {
                        savedAtOpeningPanel.Visibility = Visibility.Visible;
                        AddResultLine(settledOpening is not null
                            ? T("Earlier saved evidence, not the result of the run above.",
                                "Evidenze salvate in precedenza, non il risultato dell’esecuzione sopra.")
                            : T("Saved when this review opened (not a live result).",
                                "Salvato all’apertura di questa revisione (non è un risultato in tempo reale)."));
                        if (GoalResearchSavedCollectionPresenter.Present(details, PaRuX.Services.UiText.IsItalian) is { } savedSources)
                        {
                            AddResultLine(savedSources.Heading);
                            if (savedSources.SavedTime is { } savedTime) AddResultLine(savedTime);
                        }
                        if (GoalResearchSavedCollectionPresenter.HasReviewableSavedSources(previousCollection, approval.Scope, allowEmpty: true))
                        {
                            var savedDraft = overview.LocalDraft ? details.OwnerDraft?.LastDraft : null;
                            var reviewableDraft = GoalResearchSavedCollectionPresenter.ReviewSavedDraft(savedDraft, previousCollection, approval.Scope);
                            RenderResultContent(previousCollection, reviewableDraft);
                            if (savedDraft is { Outcome: "ready" } && reviewableDraft is null)
                                AddResultLine(T("The saved draft’s citations could not be confirmed.",
                                    "Non è stato possibile confermare le citazioni della bozza salvata."));
                        }
                        else AddResultLine(T("The saved sources could not be confirmed for this schedule.",
                            "Non è stato possibile confermare le fonti salvate per questa pianificazione."));
                    }
                }
                if (!IsCurrentVisit() || PaRuXServerController.TryReadReviewedCoreIdentity() != reviewPeer) return;
                var review = new ContentDialog
                {
                    Title = T("Review recurring research", "Rivedi la ricerca ricorrente"),
                    Content = new ScrollViewer { Content = panel, MaxHeight = 400 },
                    PrimaryButtonText = overview.Enabled ? T("Pause future runs", "Metti in pausa") : T("Enable schedule", "Attiva pianificazione"),
                    IsPrimaryButtonEnabled = policy.PolicyRevision.HasValue,
                    SecondaryButtonText = T("Paired phone…", "Telefono associato…"),
                    CloseButtonText = T("Close", "Chiudi"), DefaultButton = ContentDialogButton.Close, XamlRoot = reviewRoot
                };
                AutomationProperties.SetAutomationId(review, "Workflows_ResearchSchedules_Review");
                bool reviseDraft = false;
                Button? revise = null;
                if (overview.LocalDraft && details.OwnerDraft != null)
                {
                    revise = new Button { Content = T("Revise local draft…", "Rivedi la bozza locale…") };
                    AutomationProperties.SetAutomationId(revise, "Workflows_ResearchSchedules_ReviseDraft");
                    revise.Click += (_, _) => { reviseDraft = true; review.Hide(); };
                    panel.Children.Insert(4, revise);
                }
                using var reviewLifetime = CancellationTokenSource.CreateLinkedTokenSource(visitLifetime.Token);
                bool reviewOpen = true;
                void EndReview()
                {
                    if (!reviewOpen) return;
                    reviewOpen = false;
                    reviewLifetime.Cancel();
                }
                void OnReviewClosed(ContentDialog sender, ContentDialogClosedEventArgs args)
                {
                    OnVisitDialogClosed(sender, args);
                    EndReview();
                }
                bool OwnsReview() => reviewOpen && IsCurrentVisit();
                if (overview.ActiveRunId is { } runId && runId != Guid.Empty && overview.Running)
                {
                    bool italian = T("en", "it") == "it";
                    var runObservation = new TextBlock { TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
                    AutomationProperties.SetAutomationId(runObservation, "Workflows_ResearchSchedules_RunStatus");
                    AutomationProperties.SetLiveSetting(runObservation, AutomationLiveSetting.Polite);
                    void ShowObservation(string message)
                    {
                        runObservation.Text = message;
                        runObservation.Visibility = Visibility.Visible;
                    }

                    bool stopAttempted = GoalResearchSavedCollectionPresenter.RetainStopEvidence(false, revision, runId, overview);
                    bool endedObserved = GoalResearchSavedCollectionPresenter.RetainEndedEvidence(false, revision, runId, overview);
                    Button? stopControl = null;
                    var checkRun = new Button
                    {
                        Content = T("Check this run status", "Controlla lo stato di questa esecuzione")
                    };
                    AutomationProperties.SetAutomationId(checkRun, "Workflows_ResearchSchedules_CheckRun");
                    var watchRun = new Button
                    {
                        Content = T("Watch this run briefly", "Segui brevemente questa esecuzione")
                    };
                    AutomationProperties.SetAutomationId(watchRun, "Workflows_ResearchSchedules_WatchRun");
                    Action? cancelStatusWatch = null;
                    GoalResearchScheduleOverview? latest = overview;
                    long statusGeneration = 0;
                    bool DetachStatusWatch()
                    {
                        if (cancelStatusWatch is not { } cancel) return false;
                        // Retire the view's read intent before signalling the transport.
                        statusGeneration++;
                        cancelStatusWatch = null;
                        cancel();
                        return true;
                    }
                    void RestoreStatusControls()
                    {
                        watchRun.Content = T("Watch this run briefly", "Segui brevemente questa esecuzione");
                        watchRun.IsEnabled = !endedObserved;
                        checkRun.IsEnabled = true;
                        if (stopControl != null)
                            stopControl.IsEnabled = !stopAttempted
                                && GoalResearchSavedCollectionPresenter.MayRequestStop(revision, runId, latest, previouslyEnded: endedObserved);
                    }
                    checkRun.Click += async (_, _) => await ReadRunStatusAsync(follow: false);
                    watchRun.Click += async (_, _) =>
                    {
                        if (!OwnsReview() || !watchRun.IsEnabled) return;
                        if (DetachStatusWatch())
                        {
                            RestoreStatusControls();
                            ShowObservation(T("Watch cancelled. Cancelling a status watch does not send Stop.",
                                "Controllo annullato. Annullare il controllo non invia lo stop."));
                            return;
                        }
                        await ReadRunStatusAsync(follow: true);
                    };
                    async Task ReadRunStatusAsync(bool follow)
                    {
                        if (!OwnsReview() || !checkRun.IsEnabled || (follow && endedObserved)) return;
                        long generation = ++statusGeneration;
                        bool OwnsStatusRead() => generation == statusGeneration && OwnsReview();
                        bool published = false;
                        checkRun.IsEnabled = false;
                        using var statusLifetime = CancellationTokenSource.CreateLinkedTokenSource(reviewLifetime.Token);
                        statusLifetime.CancelAfter(follow ? GoalResearchSavedCollectionPresenter.WatchBudget : TimeSpan.FromSeconds(15));
                        Task? cancellationNotifications = null;
                        if (follow)
                        {
                            cancelStatusWatch = () => cancellationNotifications = statusLifetime.CancelAsync();
                            watchRun.Content = T("Stop watching (keep the run)", "Smetti di seguire (non ferma l’esecuzione)");
                            ShowObservation(T("Watching only this run…", "Controllo solo questa esecuzione…"));
                        }
                        else
                        {
                            latest = null;
                            watchRun.IsEnabled = false;
                            if (stopControl != null) stopControl.IsEnabled = false;
                        }
                        try
                        {
                            await GoalResearchSavedCollectionPresenter.ReadExactRunStatusAsync(
                                approval, runId, follow, ReadStatusAsync, ShowRunStatus, OwnsStatusRead,
                                ct => Task.Delay(GoalResearchSavedCollectionPresenter.WatchCadence, ct), statusLifetime.Token);
                        }
                        finally
                        {
                            if (OwnsStatusRead())
                            {
                                cancelStatusWatch = null;
                                if (!published)
                                {
                                    latest = null;
                                    ShowObservation(GoalResearchSavedCollectionPresenter.PresentRunObservation(
                                        revision, runId, latest, italian, afterStop: stopAttempted, previouslyEnded: endedObserved));
                                }
                                RestoreStatusControls();
                            }
                            // The old watch owns CTS cleanup. Stop and Cancel Watch do not
                            // wait on a transport cancellation callback before returning.
                            if (cancellationNotifications is { } notifications)
                            {
                                try { await notifications; }
                                catch (Exception) { /* The retired watch cannot publish. */ }
                            }
                        }

                        async Task<GoalResearchScheduleDetails?> ReadStatusAsync(CancellationToken ct)
                        {
                            try
                            {
                                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                                deadline.CancelAfter(follow ? TimeSpan.FromSeconds(5) : TimeSpan.FromSeconds(15));
                                var observed = await WorkflowClient.Current.GetGoalResearchScheduleReviewedAsync(reviewPeer, revision, deadline.Token);
                                deadline.Token.ThrowIfCancellationRequested();
                                return observed;
                            }
                            catch (Exception)
                            {
                                // A read failure never confirms the state of this run.
                                return null;
                            }
                        }

                        bool ShowRunStatus(GoalResearchScheduleDetails? exactDetails)
                        {
                            published = true;
                            latest = exactDetails?.Overview;
                            stopAttempted = GoalResearchSavedCollectionPresenter.RetainStopEvidence(stopAttempted, revision, runId, latest);
                            endedObserved = GoalResearchSavedCollectionPresenter.RetainEndedEvidence(endedObserved, revision, runId, latest);
                            var exactResult = GoalResearchSavedCollectionPresenter.PresentExactRunResult(approval, runId, exactDetails, italian);
                            if (exactResult is { Historical: true })
                            {
                                // The exact earlier collection remains available, but a
                                // stale active response must never re-enable its Stop.
                                endedObserved = true;
                                ShowObservation(T("The saved evidence below is from the earlier run you were reviewing.",
                                    "Le evidenze salvate sotto appartengono all’esecuzione precedente che stavi rivedendo."));
                            }
                            else
                                ShowObservation(GoalResearchSavedCollectionPresenter.PresentRunObservation(
                                    revision, runId, latest, italian, afterStop: stopAttempted, exactResultShown: exactResult is not null,
                                    previouslyEnded: endedObserved));
                            if (exactResult is { } result)
                                RenderExactRunResult(result, bringIntoView: true);
                            else
                            {
                                // Retire only the exact-run panel. The separate opening observation
                                // is historical and never treated as this run’s result.
                                resultPanel.Children.Clear();
                                resultPanel.Visibility = Visibility.Collapsed;
                            }
                            if (follow && OwnsStatusRead() && stopControl != null)
                                stopControl.IsEnabled = !stopAttempted
                                    && GoalResearchSavedCollectionPresenter.MayRequestStop(revision, runId, latest, previouslyEnded: endedObserved);
                            return !endedObserved;
                        }
                    }
                    panel.Children.Insert(4, runObservation);
                    panel.Children.Insert(5, checkRun);
                    panel.Children.Insert(6, watchRun);

                    if (stopAttempted)
                        ShowObservation(GoalResearchSavedCollectionPresenter.PresentStopObservation(revision, runId, overview, italian));
                    else
                    {
                        var stop = new Button { Content = T("Stop current research", "Ferma la ricerca in corso"),
                            IsEnabled = GoalResearchSavedCollectionPresenter.MayRequestStop(revision, runId, overview, previouslyEnded: endedObserved) };
                        stopControl = stop;
                        AutomationProperties.SetAutomationId(stop, "Workflows_ResearchSchedules_Stop");
                        panel.Children.Insert(4, stop);
                        stop.Click += async (_, _) =>
                        {
                            if (!OwnsReview() || !stop.IsEnabled || (!checkRun.IsEnabled && cancelStatusWatch is null)
                                || stopAttempted || endedObserved) return;
                            DetachStatusWatch(); // Explicit Stop takes priority over a read in flight.
                            stopAttempted = true;
                            stop.IsEnabled = false;
                            checkRun.IsEnabled = false;
                            watchRun.IsEnabled = false;
                            review.IsPrimaryButtonEnabled = false;
                            review.IsSecondaryButtonEnabled = false;
                            if (revise != null) revise.IsEnabled = false;
                            ShowObservation(T("Requesting Stop…", "Richiesta di stop in corso…"));
                            bool accepted = false;
                            try
                            {
                                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                                var receipt = await WorkflowClient.Current.StopGoalResearchRunReviewedAsync(reviewPeer, revision, runId, deadline.Token);
                                accepted = receipt.RunId == runId && receipt.Status == "requested";
                            }
                            catch (Exception)
                            {
                                // A missing receipt is not a reason to replay the mutation.
                            }
                            string message = accepted
                                ? T("Stop requested for this run. Future scheduling is unchanged.",
                                    "Stop richiesto per questa esecuzione. La pianificazione futura non cambia.")
                                : T("Stop not confirmed. Check this exact run; this review will not resend Stop.",
                                    "Stop non confermato. Controlla questa esecuzione esatta: la revisione non invierà di nuovo lo stop.");
                            if (OwnsReview())
                            {
                                _status.Text = message;
                                ShowObservation(message);
                                RestoreStatusControls();
                            }
                        };
                    }
                }
                else if (overview.StopRequested)
                {
                    Add(T("Stop status is unavailable for an unknown run.", "Lo stato dello stop non è disponibile per un’esecuzione non identificata."));
                }
                ContentDialogResult action;
                openDialog = review;
                review.Closed += OnReviewClosed;
                try { action = await review.ShowAsync(); }
                finally
                {
                    EndReview();
                    review.Closed -= OnReviewClosed;
                    if (ReferenceEquals(openDialog, review)) openDialog = null;
                }
                if (!IsCurrentVisit()) return;
                if (action == ContentDialogResult.None && !reviseDraft) return;
                if (PaRuXServerController.TryReadReviewedCoreIdentity() != reviewPeer)
                    throw new InvalidOperationException(T("Core changed. Reopen this schedule to make another change.",
                        "Core è cambiato. Riapri la pianificazione prima di fare un’altra modifica."));
                if (reviseDraft)
                {
                    await ReviseGoalResearchDraftAsync(reviewPeer, details);
                    return;
                }
                if (action == ContentDialogResult.Secondary)
                {
                    await ManageGoalSchedulePhoneAsync(approval, overview.LocalDraft);
                    return;
                }
                if (action != ContentDialogResult.Primary || policy.PolicyRevision is not long observedPolicyRevision) return;
                using var changeDeadline = CancellationTokenSource.CreateLinkedTokenSource(visitLifetime.Token);
                changeDeadline.CancelAfter(TimeSpan.FromSeconds(15));
                bool enable = !overview.Enabled;
                var proposed = new ReviewedGoalResearchScheduleChange(observedPolicyRevision, overview.Enabled,
                    overview.ActiveRunId, overview.LastSettledRunId, overview.WaitingToResume, overview.StopRequested,
                    enable, ConfirmEnable: enable);
                var result = await WorkflowClient.Current.SetGoalResearchScheduleReviewedAsync(reviewPeer, revision,
                    proposed, changeDeadline.Token);
                if (!IsCurrentVisit()) return;
                if (!result.Matches(revision, proposed))
                    throw new InvalidOperationException(T("The saved state could not be confirmed.", "Impossibile confermare lo stato salvato."));
                _status.Text = result.Outcome switch
                {
                    ReviewedGoalResearchScheduleReceipt.Applied => enable
                        ? T("Schedule enabled. Existing execution and Stop rules still apply.",
                            "Pianificazione attivata. Le regole di esecuzione e di stop restano invariate.")
                        : T("Future runs paused. This did not stop an active run.", "Esecuzioni future in pausa. Nessuna esecuzione in corso è stata fermata."),
                    ReviewedGoalResearchScheduleReceipt.NoChange => T("No change was needed.", "Non era necessaria alcuna modifica."),
                    _ => T("The schedule changed after your review. Nothing was changed by this request; reopen Scheduled research.",
                        "La pianificazione è cambiata dopo la revisione. Questa richiesta non ha modificato nulla: riapri Ricerche pianificate.")
                };
            }
            catch (Exception)
            {
                if (!IsCurrentVisit()) return;
                _status.Text = T("Could not confirm the schedule state. Reopen Scheduled research to check before trying again.",
                    "Impossibile confermare lo stato. Riapri Ricerche pianificate per controllare prima di riprovare.");
            }
            finally
            {
                Unloaded -= onReviewUnloaded;
                UnregisterPropertyChangedCallback(VisibilityProperty, reviewVisibility);
            }
        }

        private async Task ReviseGoalResearchDraftAsync(WorkflowQueueIdentity reviewPeer, GoalResearchScheduleDetails details)
        {
            if (!details.Overview.LocalDraft || details.OwnerDraft is not { } recipe) return;
            if (!IsLoaded || Visibility != Visibility.Visible || XamlRoot is not { } reviewRoot) return;
            GoalResearchScopeApproval sourceApproval = details.Overview.Approval;
            var approval = sourceApproval with
            {
                Scope = sourceApproval.Scope with
                {
                    ApprovedHosts = Array.AsReadOnly(sourceApproval.Scope.ApprovedHosts.ToArray())
                }
            };
            var goal = new TextBox
            {
                Header = T("Private goal, used only for local drafting", "Obiettivo privato, usato solo per la bozza locale"),
                Text = recipe.PrivateGoal, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 90,
                MaxLength = ApproveGoalResearchDraftRequest.MaximumPrivateGoalCharacters
            };
            // The bounded count is a select-only control: no pending typed text can
            // diverge from the value that the owner reviewed and approved.
            var maximumIdeas = new ComboBox
            {
                Header = T("Maximum ideas", "Numero massimo di proposte"),
                ItemsSource = Enumerable.Range(1, 10).ToArray(),
                SelectedIndex = recipe.MaximumIdeas is >= 1 and <= 10 ? recipe.MaximumIdeas - 1 : -1,
                IsEditable = false
            };
            int? IdeaCount() => maximumIdeas.SelectedItem is int count ? count : null;
            var socialPost = new CheckBox
            {
                IsChecked = recipe.OutputFormat == ApproveGoalResearchDraftRequest.SocialPostFormat,
                Content = T("Social post drafts (review only)", "Bozze per post social (solo revisione)")
            };
            AutomationProperties.SetAutomationId(socialPost, "Workflows_ResearchDraftRevision_SocialDraft");
            string? Format() => socialPost.IsChecked == true ? ApproveGoalResearchDraftRequest.SocialPostFormat : null;
            var confirm = new CheckBox
            {
                Content = new TextBlock
                {
                    Text = T("I approve this exact public scope and private local draft for a new revision.",
                        "Approvo questo esatto perimetro pubblico e la bozza privata locale per una nuova revisione."),
                    TextWrapping = TextWrapping.Wrap
                }
            };
            AutomationProperties.SetAutomationId(goal, "Workflows_ResearchDraftRevision_PrivateGoal");
            AutomationProperties.SetAutomationId(maximumIdeas, "Workflows_ResearchDraftRevision_MaximumIdeas");
            AutomationProperties.SetName(maximumIdeas, T("Maximum ideas", "Numero massimo di proposte"));
            AutomationProperties.SetAutomationId(confirm, "Workflows_ResearchDraftRevision_ConfirmExactScope");
            var editor = new StackPanel { Spacing = 8 };
            editor.Children.Add(new TextBlock
            {
                Text = T("This saves a separate, inactive version. No research runs now. The prior version, its schedule, results and phone sharing are unchanged.",
                    "Salva una versione separata e inattiva. Non avvia ricerche. La versione precedente, la pianificazione, i risultati e la condivisione col telefono non cambiano."),
                TextWrapping = TextWrapping.Wrap
            });
            editor.Children.Add(new TextBlock
            {
                Text = T("Public scope (unchanged):", "Perimetro pubblico (invariato):")
                    + Environment.NewLine + approval.Scope.SearchPhrase
                    + Environment.NewLine + string.Join(", ", approval.Scope.ApprovedHosts)
                    + Environment.NewLine + T($"Every {approval.IntervalMinutes} min; up to {approval.Scope.MaxPages} pages.",
                        $"Ogni {approval.IntervalMinutes} min; fino a {approval.Scope.MaxPages} pagine."),
                TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true
            });
            editor.Children.Add(goal);
            editor.Children.Add(maximumIdeas);
            editor.Children.Add(socialPost);
            editor.Children.Add(confirm);
            var prompt = new ContentDialog
            {
                Title = T("Revise local draft", "Rivedi la bozza locale"),
                Content = new ScrollViewer { Content = editor, MaxHeight = 400 },
                PrimaryButtonText = T("Save new inactive revision", "Salva nuova revisione inattiva"),
                CloseButtonText = T("Cancel", "Annulla"), DefaultButton = ContentDialogButton.Close,
                IsPrimaryButtonEnabled = false, XamlRoot = reviewRoot
            };
            AutomationProperties.SetAutomationId(prompt, "Workflows_ResearchDraftRevision_Dialog");

            var consent = new GoalDraftRevisionConsent(
                new GoalDraftRevisionConsent.Recipe(recipe.PrivateGoal, recipe.MaximumIdeas, recipe.OutputFormat));
            void RetireApproval()
            {
                consent.Retire();
                if (confirm.IsChecked == true) confirm.IsChecked = false;
                prompt.IsPrimaryButtonEnabled = false;
            }
            using var lifetime = new CancellationTokenSource();
            void InvalidateView()
            {
                if (lifetime.IsCancellationRequested) return;
                lifetime.Cancel();
                RetireApproval();
            }
            _retireDraftRevision?.Invoke();
            _retireDraftRevision = InvalidateView;
            RoutedEventHandler unloaded = (_, _) => InvalidateView();
            Unloaded += unloaded;
            long visibilityCallback = RegisterPropertyChangedCallback(VisibilityProperty, (_, _) =>
            {
                if (Visibility != Visibility.Visible) InvalidateView();
            });
            bool IsCurrentReview() => !lifetime.IsCancellationRequested
                && IsLoaded && Visibility == Visibility.Visible && ReferenceEquals(XamlRoot, reviewRoot);
            goal.TextChanged += (_, _) => RetireApproval();
            maximumIdeas.SelectionChanged += (_, _) => RetireApproval();
            socialPost.Checked += (_, _) => RetireApproval();
            socialPost.Unchecked += (_, _) => RetireApproval();
            confirm.Checked += (_, _) =>
            {
                if (!IsCurrentReview() || !consent.Approve(goal.Text, IdeaCount(), Format())) RetireApproval();
                else prompt.IsPrimaryButtonEnabled = true;
            };
            confirm.Unchecked += (_, _) => RetireApproval();
            bool submitted = false;
            try
            {
                if (await prompt.ShowAsync() != ContentDialogResult.Primary || !IsCurrentReview() || confirm.IsChecked != true)
                    return;
                var exactRecipe = consent.GetExactApproval(goal.Text, IdeaCount(), Format());
                consent.Retire();
                if (exactRecipe is null) return;

                // Retirement stops this view's wait and readbacks, not a save already accepted by Core.
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                deadline.CancelAfter(TimeSpan.FromSeconds(15));
                // No public strings are derived from the edited goal. This endpoint saves approval
                // only: it cannot enable, share, stop, replace or run any schedule.
                var request = new ApproveGoalResearchDraftRequest(approval.Scope, approval.IntervalMinutes,
                    ConfirmStandingScope: true, PrivateGoal: exactRecipe.PrivateGoal, MaximumIdeas: exactRecipe.MaximumIdeas,
                    ConfirmLocalDraft: true, OutputFormat: exactRecipe.OutputFormat);
                submitted = true;
                var saved = await WorkflowClient.Current.CreateGoalResearchDraftRevisionReviewedAsync(reviewPeer, request, deadline.Token);
                if (!IsCurrentReview()) return;
                deadline.Token.ThrowIfCancellationRequested();
                if (!IsResearchDigest(saved.Revision) || saved.Revision == approval.Revision
                    || !MatchesReviewedScope(saved, approval))
                    throw new InvalidOperationException();
                var created = await WorkflowClient.Current.GetGoalResearchScheduleReviewedAsync(reviewPeer, saved.Revision, deadline.Token);
                if (!IsCurrentReview()) return;
                deadline.Token.ThrowIfCancellationRequested();
                if (created.Overview.Approval.Revision != saved.Revision
                    || !MatchesReviewedScope(created.Overview.Approval, approval)
                    || created.Overview.Enabled || created.Overview.Running || created.Overview.NextDueUtc != null
                    || created.Overview.LastOutcome != null || created.LastCollection != null
                    || !created.Overview.LocalDraft || created.OwnerDraft is not { LastDraft: null } savedRecipe
                    || savedRecipe.PrivateGoal != request.PrivateGoal || savedRecipe.MaximumIdeas != request.MaximumIdeas
                    || savedRecipe.OutputFormat != request.OutputFormat)
                    throw new InvalidOperationException();
                var grant = await WorkflowClient.Current.GetGoalResearchPhoneGrantReviewedAsync(reviewPeer, saved.Revision, deadline.Token);
                if (!IsCurrentReview()) return;
                deadline.Token.ThrowIfCancellationRequested();
                if (grant.DeviceId != null || grant.SharesDraft) throw new InvalidOperationException();
                _status.Text = T("New inactive revision saved. Open Scheduled research to review it. Revision: ",
                    "Nuova revisione inattiva salvata. Apri Ricerche pianificate per rivederla. Revisione: ") + saved.Revision;
            }
            catch (Exception) when (submitted)
            {
                if (!IsCurrentReview()) return;
                _status.Text = T("A new inactive revision could not be confirmed. Reopen Scheduled research to check before trying again.",
                    "Impossibile confermare una nuova revisione inattiva. Riapri Ricerche pianificate per controllare prima di riprovare.");
            }
            finally
            {
                Unloaded -= unloaded;
                UnregisterPropertyChangedCallback(VisibilityProperty, visibilityCallback);
                if (_retireDraftRevision == InvalidateView) _retireDraftRevision = null;
                consent.Retire();
            }
        }

        private static bool MatchesReviewedScope(GoalResearchScopeApproval observed, GoalResearchScopeApproval reviewed) =>
            observed.IntervalMinutes == reviewed.IntervalMinutes
            && observed.Scope.MaxPages == reviewed.Scope.MaxPages
            && string.Equals(observed.Scope.SearchPhrase, reviewed.Scope.SearchPhrase, StringComparison.Ordinal)
            && observed.Scope.ApprovedHosts.SequenceEqual(reviewed.Scope.ApprovedHosts, StringComparer.Ordinal);

        private static void AddSavedResultLine(StackPanel target, string value) => target.Children.Add(new TextBlock
        {
            Text = value, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true
        });

        private static void AddDraftResult(GoalResearchSavedDraft draft, GoalResearchSavedCollection collection,
            IReadOnlyList<string> approvedHosts, StackPanel result, string observation)
        {
            void Add(string value) => AddSavedResultLine(result, value);
            Add(draft.Outcome switch
            {
                "ready" => T("Saved draft: ideas for review, not verified claims.", "Bozza salvata: proposte da valutare, non fatti accertati."),
                "no_evidence" => T("Not enough eligible saved source evidence for a draft. This does not show that no relevant sources exist.",
                    "Riscontri salvati idonei insufficienti per una bozza. Questo non dimostra che non esistano fonti pertinenti."),
                "model_unavailable" => T("The local model did not return a usable result.", "Il modello locale non ha restituito un risultato utilizzabile."),
                _ => T("Draft rejected: the model output did not match the evidence format.",
                    "Bozza scartata: la risposta del modello non rispettava il formato delle fonti.")
            });
            if (draft.Outcome != "ready") return;
            if (draft.Ideas is not { Count: > 0 } ideas || draft.Evidence is not { Count: > 0 })
            {
                Add(T("Saved draft evidence is unavailable or incomplete.", "I riscontri della bozza salvata non sono disponibili o sono incompleti."));
                return;
            }
            bool italian = T("en", "it") == "it";
            Add(T("Saved extraction model name: ", "Nome salvato del modello di estrazione: ")
                + GoalResearchSavedCollectionPresenter.PresentDraftRoute(GoalResearchSavedCollectionPresenter.DraftStage.Extraction,
                    draft.ExtractionModel, draft.ExtractionRoute, draft.ExtractionUsedFallback, italian)
                + "\n" + T("Saved draft model name: ", "Nome salvato del modello per la bozza: ")
                + GoalResearchSavedCollectionPresenter.PresentDraftRoute(GoalResearchSavedCollectionPresenter.DraftStage.Synthesis,
                    draft.SynthesisModel, draft.SynthesisRoute, draft.SynthesisUsedFallback, italian));
            Add(GoalResearchSavedCollectionPresenter.PresentExtractionAndDraftModelFileRelation(draft, italian));
            // A printing draft names the ideas that got no STL, so a missing file is never silent.
            bool printing = draft.PrintableDesignRequested || ideas.Any(idea => idea.PrintablePairRecorded);
            int ordinal = 0;
            foreach (var idea in ideas)
            {
                ordinal++;
                var details = new StackPanel { Spacing = 6 };
                var section = new Expander
                {
                    Header = T($"Draft idea {ordinal} of {ideas.Count}", $"Proposta {ordinal} di {ideas.Count}"),
                    Content = details,
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    IsExpanded = false
                };
                AutomationProperties.SetAutomationId(section,
                    "Workflows_ResearchSchedules_" + observation + "_DraftIdea_" + ordinal);
                result.Children.Add(section);

                void AddIdea(string value) => AddSavedResultLine(details, value);
                if (idea.SocialPost is { } post)
                {
                    AddIdea(T("Suggested copy only. Not a verified trend; nothing was published.",
                        "Solo una proposta di testo. Non è una tendenza verificata; non è stato pubblicato nulla."));
                    AddIdea(T("Hook: ", "Apertura: ") + post.Hook + "\n"
                        + T("Body: ", "Testo: ") + post.Body + "\n"
                        + T("Call to action: ", "Invito all’azione: ") + post.CallToAction);
                    AddIdea(T("Uncertainty: ", "Incertezza: ") + idea.Uncertainty);
                }
                else AddIdea(idea.Idea + "\n" + T("Uncertainty: ", "Incertezza: ") + idea.Uncertainty);
                if (idea.CitedHostCount is int hostCount && hostCount is >= 1 and <= 4)
                    AddIdea(hostCount == 1
                        ? T("Citations come from one site only.", "Le citazioni provengono da un solo sito.")
                        : T($"Citations come from {hostCount} distinct site hosts; this does not verify a trend.",
                            $"Le citazioni provengono da {hostCount} host distinti; questo non conferma una tendenza."));
                if (idea.StlPath is { } stl)
                    AddIdea(T("Printable STL (check it in your slicer first): ", "STL stampabile (controllalo prima nello slicer): ") + stl);
                else if (printing)
                    AddIdea(T("No printable file is available for this idea. The text is still available.",
                        "Non è disponibile un file stampabile per questa idea. Il testo resta disponibile."));
                if (idea.Design is { Kind: "reference_template" })
                    AddIdea(T("Design: local template (no AI model).", "Progetto: modello geometrico locale (senza IA)."));
                else if (idea.Design is { Kind: "local_model" } observed)
                    AddIdea(T("Saved design model name: ", "Nome salvato del modello per il progetto: ")
                        + GoalResearchSavedCollectionPresenter.PresentDraftRoute(GoalResearchSavedCollectionPresenter.DraftStage.Design,
                            observed.ModelFile, observed.Route, observed.UsedStandardFallback, italian));
                if (idea.EvidenceIds is not { Count: > 0 and <= 4 } evidenceIds)
                    AddIdea(T("Saved citation references are unavailable.", "Riferimenti alle citazioni salvate non disponibili."));
                else
                    foreach (int id in evidenceIds)
                        AddIdea(GoalResearchSavedCollectionPresenter.PresentSavedCitation(draft, collection, id, approvedHosts, italian));
            }
        }

        private async Task ManageGoalSchedulePhoneAsync(GoalResearchScopeApproval approval, bool localDraft)
        {
            GoalResearchPhoneGrant existing;
            RemoteAccessStatus remote;
            using (var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15)))
            {
                existing = await WorkflowClient.Current.GetGoalResearchPhoneGrantAsync(approval.Revision, deadline.Token);
                remote = await WorkflowClient.Current.GetPairedPhonesAsync(deadline.Token);
            }
            var phones = remote.Devices.Where(device => !device.Expired).ToList();
            var savedGrant = GoalResearchSavedCollectionPresenter.PresentPhoneGrant(existing, remote, T("en", "it") == "it");
            var panel = new StackPanel { Spacing = 8 };
            var grantStatus = new TextBlock
            {
                Text = approval.Scope.SearchPhrase + "\n" + savedGrant.Pairing,
                TextWrapping = TextWrapping.Wrap
            };
            AutomationProperties.SetAutomationId(grantStatus, "Workflows_ResearchSchedules_PhoneGrant_Status");
            panel.Children.Add(grantStatus);
            panel.Children.Add(new TextBlock
            {
                Text = T("A saved grant does not confirm that the phone is connected or authorized now. An authorized Viewer can read this revision. An authorized Operator can also enable or pause the schedule and request Stop for the current run. Choosing a new phone replaces the previous grant.",
                    "Un accesso salvato non conferma che il telefono sia ora connesso o autorizzato. Un lettore autorizzato può consultare questa revisione. Un operatore autorizzato può anche attivare o mettere in pausa la pianificazione e richiedere lo stop dell’esecuzione corrente. Scegliere un altro telefono sostituisce l’accesso precedente."),
                TextWrapping = TextWrapping.Wrap
            });
            var shareDraft = new CheckBox
            {
                Content = new TextBlock
                {
                    Text = T("Also share drafts, citations and model names with this phone",
                        "Condividi con questo telefono anche bozze, citazioni e nomi dei modelli"),
                    TextWrapping = TextWrapping.Wrap
                }
            };
            AutomationProperties.SetAutomationId(shareDraft, "Workflows_ResearchSchedules_PhoneDraft");
            if (localDraft)
            {
                panel.Children.Add(new TextBlock
                {
                    Text = T("The original private goal stays on the PC. Generated drafts may reveal details about it.",
                        "L’obiettivo privato originale resta sul PC. Le bozze generate potrebbero rivelarne alcuni dettagli."),
                    TextWrapping = TextWrapping.Wrap
                });
                panel.Children.Add(new TextBlock
                {
                    Text = savedGrant.DraftPreference,
                    TextWrapping = TextWrapping.Wrap
                });
                panel.Children.Add(shareDraft);
            }
            var devicePicker = new ListBox { SelectionMode = SelectionMode.Single, MaxHeight = 250 };
            AutomationProperties.SetAutomationId(devicePicker, "Workflows_ResearchSchedules_PhoneList");
            foreach (var device in phones)
                devicePicker.Items.Add(device.Name + " (" + device.Id[..Math.Min(device.Id.Length, 8)] + ")");
            if (phones.Count != 0) panel.Children.Add(devicePicker);
            else panel.Children.Add(new TextBlock { Text = T("Pair a phone in Settings first.", "Associa prima un telefono dalle Impostazioni.") });
            var review = new ContentDialog
            {
                Title = T("Research schedule phone access", "Accesso dal telefono alla ricerca"),
                Content = panel,
                PrimaryButtonText = phones.Count == 0 ? string.Empty : T("Share with selected", "Condividi con il selezionato"),
                SecondaryButtonText = existing.DeviceId is null ? string.Empty : T("Remove phone access", "Rimuovi l’accesso"),
                CloseButtonText = T("Close", "Chiudi"), DefaultButton = ContentDialogButton.Close,
                IsPrimaryButtonEnabled = false, XamlRoot = XamlRoot
            };
            devicePicker.SelectionChanged += (_, _) => review.IsPrimaryButtonEnabled = devicePicker.SelectedIndex >= 0;
            var action = await review.ShowAsync();
            string? id;
            if (action == ContentDialogResult.Primary && devicePicker.SelectedIndex >= 0 && devicePicker.SelectedIndex < phones.Count)
                id = phones[devicePicker.SelectedIndex].Id;
            else if (action == ContentDialogResult.Secondary && existing.DeviceId is not null) id = null;
            else return;
            using var save = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            bool includeDraft = localDraft && id is not null && shareDraft.IsChecked == true;
            var changed = await WorkflowClient.Current.SetGoalResearchPhoneGrantAsync(approval.Revision,
                new(id, ConfirmChange: true, ShareDraft: includeDraft), save.Token);
            if (!string.Equals(id, changed.DeviceId, StringComparison.Ordinal) || changed.SharesDraft != includeDraft)
                throw new InvalidOperationException(T("Phone access could not be confirmed.", "Impossibile confermare l’accesso del telefono."));
            _status.Text = id is null ? T("Phone access removed.", "Accesso del telefono rimosso.")
                : T("Research schedule shared with the selected phone.", "Ricerca condivisa con il telefono selezionato.");
        }

        private static string PublicationCaption(GoalResearchPage page)
        {
            if (page.DeclaredPublication is not { } publication)
                return T("Publication date not declared or ambiguous.", "Data di pubblicazione non dichiarata o ambigua.");
            string value = publication.Value;
            if (publication.Precision == "instant" && DateTimeOffset.TryParse(value, out var instant))
                value = instant.ToLocalTime().ToString("g");
            return T("Publication date declared by source (unverified): ", "Data dichiarata dalla fonte (non verificata): ") + value;
        }

        private static string ScheduleState(GoalResearchScheduleOverview overview)
        {
            if (overview.StateUnavailable)
                return T("Schedule state unavailable; reopen this list to retry.", "Stato della pianificazione non disponibile; riapri l’elenco per riprovare.");
            if (overview.StopRequested) return T("Stop requested", "Arresto richiesto");
            string state = overview.WaitingToResume
                ? GoalResearchSavedCollectionPresenter.PresentParkedSchedule(overview, PaRuX.Services.UiText.IsItalian)
                : overview.Enabled
                    ? (overview.Running ? T("Enabled, work in progress", "Attiva, elaborazione in corso") : T("Schedule enabled", "Pianificazione attiva"))
                    : (overview.Running ? T("Future runs paused, work still in progress", "In pausa per il futuro, elaborazione in corso") : T("Schedule paused or not enabled", "Pianificazione in pausa o non attiva"));
            string? saved = overview.LastCompletedCheckpoint switch
            {
                GoalResearchCheckpointNames.SourcesSaved => T("Sources saved for this run", "Fonti salvate per questa esecuzione"),
                GoalResearchCheckpointNames.EvidenceSelected => T("Evidence selected and saved", "Evidenze selezionate e salvate"),
                GoalResearchCheckpointNames.TextDraftSaved when overview.LocalDraft && overview.Running
                    && overview.ActiveRunId is Guid run && run != Guid.Empty && overview.LastSettledRunId != run =>
                    T("Draft text saved; result not yet available", "Testo della bozza salvato; risultato non ancora disponibile"),
                GoalResearchCheckpointNames.PrintableDraftSaved => T("Design text saved; files not yet published", "Testo salvato; file non ancora disponibili"),
                _ => null
            };
            return saved is null ? state : state + " • " + saved;
        }

        private void RetireHistoryRead()
        {
            _historyRefresh.Retire();
            SetBusy(false);
        }

        private Task RefreshAsync() => RefreshAsync(requiredPeer: null);

        private Task RefreshAsync(WorkflowQueueIdentity? requiredPeer)
        {
            XamlRoot? root = XamlRoot;
            bool IsCurrent() => IsLoaded && Visibility == Visibility.Visible
                && root is not null && ReferenceEquals(XamlRoot, root);
            if (!IsCurrent()) return Task.CompletedTask;
            if (requiredPeer is not null && PaRuXServerController.TryReadReviewedCoreIdentity() != requiredPeer)
                return Task.CompletedTask;
            bool allowInitialStart = requiredPeer is null && _workflowHistory is null;
            SetBusy(true, T("Loading workflow history…", "Caricamento della cronologia dei workflow…"));
            return _historyRefresh.RunAsync(
                ct => WorkflowClient.Current.ReadAuthoringHistoryAsync(requiredPeer, allowInitialStart, ct),
                history =>
                {
                    if (!IsCurrent()) return;
                    if (PaRuXServerController.TryReadReviewedCoreIdentity() != history.Core)
                    {
                        _status.Text = T("The history Core changed. Previous results, if any, were kept.",
                            "Il Core della cronologia è cambiato. I risultati precedenti, se presenti, sono stati conservati.");
                        return;
                    }
                    _workflowHistory = history;
                    Render();
                    _status.Text = _snapshot.Count == 0
                        ? T("No workflows yet.", "Nessun workflow per ora.")
                        : _snapshot.Count + T(" immutable workflow version(s) loaded.", " versioni di workflow immutabili caricate.");
                },
                ex =>
                {
                    if (!IsCurrent()) return;
                    _status.Text = ex is TimeoutException
                        ? T("Workflow history did not respond in time. Previous results, if any, were kept.",
                            "La cronologia non ha risposto in tempo. I risultati precedenti, se presenti, sono stati conservati.")
                        : T("Workflow history could not be verified. Previous results, if any, were kept.",
                            "Non è stato possibile verificare la cronologia. I risultati precedenti, se presenti, sono stati conservati.");
                },
                () => { if (IsCurrent()) SetBusy(false); });
        }

        private void Render()
        {
            _retireVersionComparison?.Invoke();
            _retireVersionInspection?.Invoke();
            _families.Children.Clear();
            if (_snapshot.Count == 0)
            {
                _families.Children.Add(new TextBlock { Text = T("Create a workflow to start a version lineage.", "Crea un workflow per iniziare una linea di versioni."), Opacity = 0.7 });
                return;
            }

            Dictionary<string, WorkflowDto> byId = _snapshot.ToDictionary(w => w.Id, StringComparer.Ordinal);
            var successorIds = new HashSet<string>(
                _snapshot.Where(w => !string.IsNullOrWhiteSpace(w.PreviousVersionId))
                    .Select(w => w.PreviousVersionId!), StringComparer.Ordinal);
            List<WorkflowDto> leaves = _snapshot.Where(w => !successorIds.Contains(w.Id))
                .OrderBy(w => w.Name, StringComparer.OrdinalIgnoreCase)
                .ThenByDescending(w => w.VersionNumber)
                .ToList();

            foreach (WorkflowDto leaf in leaves)
            {
                List<WorkflowDto> lineage = BuildLineage(leaf, byId);
                _families.Children.Add(BuildFamilyCard(leaf, lineage));
            }
        }

        private Border BuildFamilyCard(WorkflowDto latest, IReadOnlyList<WorkflowDto> lineage)
        {
            var card = new Border { Padding = new Thickness(14), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(10) };
            var body = new StackPanel { Spacing = 8 };
            card.Child = body;

            body.Children.Add(new TextBlock
            {
                Text = latest.Name + T(" · current v", " · attuale v") + latest.VersionNumber,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                FontSize = 17,
                TextWrapping = TextWrapping.Wrap
            });
            if (!string.IsNullOrWhiteSpace(latest.Description))
                body.Children.Add(new TextBlock { Text = latest.Description, TextWrapping = TextWrapping.Wrap, Opacity = 0.74 });
            body.Children.Add(new TextBlock
            {
                Text = latest.Steps.Count + T(" step(s) · ", " passaggi · ") + lineage.Count + T(" saved version(s) · updated ", " versioni salvate · aggiornato ") + latest.UpdatedUtc.ToLocalTime().ToString("g"),
                FontSize = 12,
                Opacity = 0.66
            });

            var actions = new WorkflowFamilyActionPanel();
            var run = FamilyActionButton(T("Run current…", "Esegui la versione attuale…"));
            AutomationProperties.SetAutomationId(run, "Workflows_RunCurrent_Button");
            run.Click += async (_, _) => await RunAsync(latest);
            actions.Children.Add(run);
            var revise = FamilyActionButton(T("Revise as v", "Rivedi come v") + (latest.VersionNumber + 1) + "…");
            AutomationProperties.SetAutomationId(revise, "Workflows_Revise_Button");
            revise.Click += async (_, _) => await CreateOrReviseAsync(latest);
            actions.Children.Add(revise);
            var delete = FamilyActionButton(T("Delete current leaf", "Elimina l'ultima versione attuale"));
            AutomationProperties.SetAutomationId(delete, "Workflows_DeleteLeaf_Button");
            delete.Click += async (_, _) => await DeleteLeafAsync(latest);
            actions.Children.Add(delete);
            body.Children.Add(actions);

            var history = new Expander { Header = T("Version history", "Cronologia delle versioni"), IsExpanded = false };
            AutomationProperties.SetAutomationId(history, "Workflows_VersionHistory_Expander");
            var versions = new StackPanel { Spacing = 7, Margin = new Thickness(4, 8, 0, 0) };
            var lineageById = lineage.ToDictionary(v => v.Id, StringComparer.Ordinal);
            IReadOnlySet<WorkflowDto>? restorable = lineage.Count > 1
                ? WorkflowStepEditor.RestorablePreviousVersions(_snapshot, latest) : null;
            foreach (WorkflowDto version in lineage.OrderByDescending(v => v.VersionNumber))
            {
                WorkflowDto? previous = version.PreviousVersionId is { } parent
                    && lineageById.TryGetValue(parent, out var predecessor) ? predecessor : null;
                versions.Children.Add(BuildVersionRow(version, previous, latest, restorable?.Contains(version) == true));
            }
            history.Content = versions;
            body.Children.Add(history);
            return card;
        }

        private static Button FamilyActionButton(string title)
        {
            var button = new Button { Content = new TextBlock { Text = title, TextWrapping = TextWrapping.Wrap } };
            AutomationProperties.SetName(button, title);
            return button;
        }

        // The actions remain the same logical children during layout. No reparenting or
        // focus action is needed when changing the window width or system text size.
        private sealed class WorkflowFamilyActionPanel : Panel
        {
            private bool _oneRow;

            protected override Size MeasureOverride(Size availableSize)
            {
                Span<double> naturalWidths = Children.Count <= 4 ? stackalloc double[Children.Count] : new double[Children.Count];
                for (int i = 0; i < Children.Count; i++)
                {
                    Children[i].Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                    naturalWidths[i] = Children[i].DesiredSize.Width;
                }

                _oneRow = WorkflowActionLayout.FitsOneRow(availableSize.Width, naturalWidths);
                double height = 0, width = 0;
                foreach (UIElement child in Children)
                {
                    if (!_oneRow)
                        child.Measure(new Size(availableSize.Width, double.PositiveInfinity));
                    Size desired = child.DesiredSize;
                    width = _oneRow ? width + desired.Width : Math.Max(width, desired.Width);
                    height = _oneRow ? Math.Max(height, desired.Height) : height + desired.Height;
                }

                double gaps = Math.Max(0, Children.Count - 1) * WorkflowActionLayout.Spacing;
                return new Size(Math.Min(availableSize.Width, width + (_oneRow ? gaps : 0)),
                    height + (_oneRow ? 0 : gaps));
            }

            protected override Size ArrangeOverride(Size finalSize)
            {
                double offset = 0;
                foreach (UIElement child in Children)
                {
                    Size desired = child.DesiredSize;
                    double widthLeft = Math.Max(0, finalSize.Width - (_oneRow ? offset : 0));
                    child.Arrange(new Rect(_oneRow ? offset : 0, _oneRow ? 0 : offset,
                        Math.Min(widthLeft, desired.Width), desired.Height));
                    offset += (_oneRow ? desired.Width : desired.Height) + WorkflowActionLayout.Spacing;
                }
                return finalSize;
            }
        }

        private UIElement BuildVersionRow(WorkflowDto workflow, WorkflowDto? previous, WorkflowDto head, bool canRestore)
        {
            bool current = ReferenceEquals(workflow, head);
            var text = new StackPanel { Spacing = 2 };
            text.Children.Add(new TextBlock
            {
                Text = "v" + workflow.VersionNumber + (current ? T(" · current", " · attuale") : string.Empty) + " · " + workflow.Name,
                FontWeight = current ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal,
                TextWrapping = TextWrapping.Wrap
            });
            text.Children.Add(new TextBlock
            {
                Text = workflow.Steps.Count + T(" step(s) · saved ", " passaggi · salvato ") + workflow.CreatedUtc.ToLocalTime().ToString("g")
                    + (string.IsNullOrWhiteSpace(workflow.PreviousVersionId) ? T(" · root", " · radice") : T(" · previous ", " · precedente ") + workflow.PreviousVersionId[..Math.Min(8, workflow.PreviousVersionId.Length)]),
                FontSize = 11,
                Opacity = 0.65,
                TextWrapping = TextWrapping.Wrap
            });

            var run = VersionActionButton(T("Run v", "Esegui la v") + workflow.VersionNumber);
            AutomationProperties.SetAutomationId(run, "Workflows_RunVersion_Button");
            run.Click += async (_, _) => await RunAsync(workflow);
            var inspect = VersionActionButton(T("Inspect…", "Ispeziona…"));
            AutomationProperties.SetAutomationId(inspect, "Workflows_InspectVersion_Button");
            AutomationProperties.SetName(inspect, T("Inspect saved workflow version ", "Ispeziona la versione salvata ") + workflow.VersionNumber);
            inspect.Click += async (_, _) => await InspectSavedVersionAsync(workflow, inspect);
            var actions = new StackPanel { Spacing = 4 };
            var copy = VersionActionButton(T("Use as new workflow…", "Usa come nuovo workflow…"));
            AutomationProperties.SetAutomationId(copy, "Workflows_CopyVersion_Button");
            AutomationProperties.SetName(copy, T("Use saved workflow version ", "Usa la versione salvata ") + workflow.VersionNumber
                + T(" as a new workflow", " come nuovo workflow"));
            copy.Click += async (_, _) => await CreateOrReviseAsync(previous: null, copyFrom: workflow);
            actions.Children.Add(inspect);
            if (previous != null)
            {
                var compare = VersionActionButton(T("Compare versions…", "Confronta versioni…"));
                AutomationProperties.SetAutomationId(compare, "Workflows_ComparePreviousVersion_Button");
                compare.Click += async (_, _) =>
                {
                    var root = XamlRoot;
                    bool retired = false;
                    bool ReviewIsCurrent() => !retired && IsLoaded && compare.IsLoaded && Visibility == Visibility.Visible
                        && root is not null && ReferenceEquals(XamlRoot, root) && ReferenceEquals(compare.XamlRoot, root)
                        && _snapshot.Any(v => ReferenceEquals(v, workflow))
                        && _snapshot.Any(v => ReferenceEquals(v, previous));
                    if (_retireVersionComparison != null || !ReviewIsCurrent()) return;
                    bool italian = T("en", "it") == "it";
                    var choices = WorkflowStepEditor.ComparablePreviousVersions(_snapshot, workflow);
                    var earlier = new ComboBox { Header = T("Earlier saved version", "Versione precedente salvata") };
                    AutomationProperties.SetAutomationId(earlier, "Workflows_VersionComparison_EarlierVersion");
                    foreach (WorkflowDto option in choices) earlier.Items.Add("v" + option.VersionNumber);
                    earlier.SelectedIndex = choices.Count > 0 ? 0 : -1;
                    earlier.Visibility = choices.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
                    WorkflowDto? SelectedEarlier() => earlier.SelectedIndex >= 0 && earlier.SelectedIndex < choices.Count
                        ? choices[earlier.SelectedIndex] : null;
                    string? CompareSelected(bool showValues = false) => SelectedEarlier() is { } selected
                        ? WorkflowStepEditor.CompareSavedAncestorVersions(_snapshot, workflow, selected, italian, showValues)
                        : null;
                    string? diff = CompareSelected();
                    string unavailable = T("The saved versions could not be compared safely.",
                        "Impossibile confrontare in sicurezza le versioni salvate.");
                    var details = new TextBlock
                    {
                        IsTextSelectionEnabled = false, TextWrapping = TextWrapping.Wrap, Text = diff ?? unavailable
                    };
                    AutomationProperties.SetAutomationId(details, "Workflows_VersionComparison_Text");
                    var reveal = new CheckBox
                    {
                        Content = T("Show previous and newer values", "Mostra valori precedenti e più recenti"),
                        IsEnabled = diff != null
                    };
                    AutomationProperties.SetAutomationId(reveal, "Workflows_VersionComparison_RevealValues");
                    var body = new StackPanel { Spacing = 8 };
                    body.Children.Add(earlier);
                    body.Children.Add(reveal);
                    body.Children.Add(new ScrollViewer
                    {
                        Content = details, MaxHeight = 440, VerticalScrollBarVisibility = ScrollBarVisibility.Auto
                    });
                    var dialog = new ContentDialog
                    {
                        Title = SelectedEarlier() is { } initial
                            ? "v" + initial.VersionNumber + " → v" + workflow.VersionNumber
                            : T("Compare saved versions", "Confronta versioni salvate"),
                        XamlRoot = root, Content = body, CloseButtonText = T("Close", "Chiudi")
                    };

                    bool showing = false;
                    void RetireReview()
                    {
                        if (retired) return;
                        retired = true;
                        details.Text = string.Empty;
                        reveal.IsEnabled = false;
                        earlier.IsEnabled = false;
                        if (showing) dialog.Hide();
                    }
                    RoutedEventHandler unloaded = (_, _) => RetireReview();
                    RoutedEventHandler revealChecked = (_, _) =>
                    {
                        if (!ReviewIsCurrent()) { RetireReview(); return; }
                        details.Text = CompareSelected(showValues: true) ?? unavailable;
                    };
                    RoutedEventHandler revealUnchecked = (_, _) =>
                    {
                        if (!ReviewIsCurrent()) { RetireReview(); return; }
                        details.Text = CompareSelected() ?? unavailable;
                    };
                    SelectionChangedEventHandler earlierChanged = (_, _) =>
                    {
                        if (!ReviewIsCurrent()) { RetireReview(); return; }
                        details.Text = string.Empty;
                        reveal.IsChecked = false; // Revealing one pair never opts into revealing the next.
                        string? summary = CompareSelected();
                        reveal.IsEnabled = summary != null;
                        details.Text = summary ?? unavailable;
                        dialog.Title = SelectedEarlier() is { } selected
                            ? "v" + selected.VersionNumber + " → v" + workflow.VersionNumber
                            : T("Compare saved versions", "Confronta versioni salvate");
                    };
                    _retireVersionComparison = RetireReview;
                    Unloaded += unloaded;
                    compare.Unloaded += unloaded;
                    reveal.Checked += revealChecked;
                    reveal.Unchecked += revealUnchecked;
                    earlier.SelectionChanged += earlierChanged;
                    long visibilityCallback = RegisterPropertyChangedCallback(VisibilityProperty, (_, _) =>
                    {
                        if (Visibility != Visibility.Visible) RetireReview();
                    });
                    try
                    {
                        if (!ReviewIsCurrent()) return;
                        showing = true;
                        await dialog.ShowAsync();
                    }
                    finally
                    {
                        showing = false;
                        RetireReview();
                        Unloaded -= unloaded;
                        compare.Unloaded -= unloaded;
                        reveal.Checked -= revealChecked;
                        reveal.Unchecked -= revealUnchecked;
                        earlier.SelectionChanged -= earlierChanged;
                        UnregisterPropertyChangedCallback(VisibilityProperty, visibilityCallback);
                        if (_retireVersionComparison == RetireReview) _retireVersionComparison = null;
                    }
                };
                actions.Children.Add(compare);
            }
            actions.Children.Add(copy);
            if (!current && canRestore)
            {
                var restore = VersionActionButton(T("Restore steps as a draft…", "Ripristina passaggi in una bozza…"));
                AutomationProperties.SetAutomationId(restore, "Workflows_RestorePreviousSteps_Button");
                restore.Click += async (_, _) =>
                {
                    if (restore.IsLoaded) await CreateOrReviseAsync(head, restoreStepsFrom: workflow);
                };
                actions.Children.Add(restore);
            }
            actions.Children.Add(run);
            return new WorkflowVersionRowPanel(text, actions);
        }

        private static Button VersionActionButton(string title)
        {
            Button button = FamilyActionButton(title);
            button.FontSize = 12;
            return button;
        }

        // One stable set of controls: narrowing the window must not move
        // focus or squeeze the version label behind a translated action.
        private sealed class WorkflowVersionRowPanel : Panel
        {
            private readonly UIElement _details;
            private readonly UIElement _actions;
            private double? _inlineWidth;

            internal WorkflowVersionRowPanel(UIElement details, UIElement actions)
            {
                _details = details;
                _actions = actions;
                Children.Add(details);
                Children.Add(actions);
            }

            protected override Size MeasureOverride(Size availableSize)
            {
                _actions.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                _inlineWidth = WorkflowActionLayout.InlineVersionActionsWidth(availableSize.Width, _actions.DesiredSize.Width);
                if (_inlineWidth is double actionWidth)
                {
                    _details.Measure(new Size(availableSize.Width - actionWidth - WorkflowActionLayout.Spacing,
                        double.PositiveInfinity));
                    return new Size(availableSize.Width, Math.Max(_details.DesiredSize.Height, _actions.DesiredSize.Height));
                }

                _details.Measure(new Size(availableSize.Width, double.PositiveInfinity));
                _actions.Measure(new Size(availableSize.Width, double.PositiveInfinity));
                return new Size(Math.Max(_details.DesiredSize.Width, _actions.DesiredSize.Width),
                    _details.DesiredSize.Height + WorkflowActionLayout.Spacing + _actions.DesiredSize.Height);
            }

            protected override Size ArrangeOverride(Size finalSize)
            {
                if (_inlineWidth is double measuredWidth)
                {
                    double actionWidth = Math.Min(finalSize.Width, measuredWidth);
                    double gap = Math.Min(WorkflowActionLayout.Spacing, finalSize.Width - actionWidth);
                    double detailsWidth = finalSize.Width - actionWidth - gap;
                    _details.Arrange(new Rect(0, 0, detailsWidth, finalSize.Height));
                    _actions.Arrange(new Rect(detailsWidth + gap, 0, actionWidth, finalSize.Height));
                }
                else
                {
                    _details.Arrange(new Rect(0, 0, finalSize.Width, _details.DesiredSize.Height));
                    _actions.Arrange(new Rect(0, _details.DesiredSize.Height + WorkflowActionLayout.Spacing,
                        finalSize.Width, _actions.DesiredSize.Height));
                }
                return finalSize;
            }
        }

        private async Task InspectSavedVersionAsync(WorkflowDto workflow, Button origin)
        {
            var root = XamlRoot;
            bool retired = false;
            bool OwnsReview() => !retired && IsLoaded && origin.IsLoaded && Visibility == Visibility.Visible
                && root is not null && ReferenceEquals(XamlRoot, root) && ReferenceEquals(origin.XamlRoot, root)
                && _snapshot.Any(v => ReferenceEquals(v, workflow));
            if (_retireVersionInspection is not null || !OwnsReview()) return;

            string? snapshot = WorkflowStepEditor.InspectSavedSteps(workflow.Steps, T("en", "it") == "it");
            var content = new TextBox
            {
                IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MaxHeight = 440,
                Header = T("Saved steps (read-only)", "Passaggi salvati (sola lettura)"),
                Text = snapshot ?? T("The stored steps could not be displayed safely.",
                    "Impossibile mostrare in sicurezza i passaggi salvati.")
            };
            ScrollViewer.SetVerticalScrollBarVisibility(content, ScrollBarVisibility.Auto);
            AutomationProperties.SetAutomationId(content, "Workflows_InspectVersion_Steps");
            var dialog = new ContentDialog
            {
                Title = workflow.Name + " · v" + workflow.VersionNumber,
                Content = content,
                SecondaryButtonText = T("Show template text…", "Mostra testo modello…"),
                CloseButtonText = T("Close", "Chiudi"),
                DefaultButton = ContentDialogButton.Close,
                XamlRoot = root
            };
            ContentDialog? showing = null;
            TextBox? preview = null;
            void RetireReview()
            {
                if (retired) return;
                retired = true;
                content.Text = string.Empty;
                dialog.Title = string.Empty;
                if (preview is not null) preview.Text = string.Empty;
                showing?.Hide();
            }

            RoutedEventHandler unloaded = (_, _) => RetireReview();
            _retireVersionInspection = RetireReview;
            Unloaded += unloaded;
            origin.Unloaded += unloaded;
            long visibilityCallback = RegisterPropertyChangedCallback(VisibilityProperty, (_, _) =>
            {
                if (Visibility != Visibility.Visible) RetireReview();
            });

            try
            {
                if (!OwnsReview()) return;
                showing = dialog;
                ContentDialogResult choice = await dialog.ShowAsync();
                showing = null;
                content.Text = string.Empty;
                if (choice != ContentDialogResult.Secondary || !OwnsReview()) return;

                string? template = WorkflowTemplateExchange.Format(workflow);
                if (template is null)
                {
                    _status.Text = T("This version cannot be shown in the portable template format. Nothing was shared.",
                        "Questa versione non può essere mostrata come modello trasferibile. Non è stato condiviso nulla.");
                    return;
                }
                preview = new TextBox
                {
                    Header = T("Template only. Review it for private text before sharing manually.",
                        "Solo modello. Controlla che non contenga testo riservato prima di condividerlo manualmente."),
                    Text = template, IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MaxHeight = 440
                };
                AutomationProperties.SetAutomationId(preview, "Workflows_TemplateText_ReadOnly");
                ScrollViewer.SetVerticalScrollBarVisibility(preview, ScrollBarVisibility.Auto);
                if (!OwnsReview()) return;
                showing = new ContentDialog
                {
                    Title = T("Workflow template text", "Testo del modello workflow"),
                    Content = preview, CloseButtonText = T("Close", "Chiudi"), DefaultButton = ContentDialogButton.Close,
                    XamlRoot = root
                };
                await showing.ShowAsync();
            }
            finally
            {
                showing = null;
                RetireReview();
                Unloaded -= unloaded;
                origin.Unloaded -= unloaded;
                UnregisterPropertyChangedCallback(VisibilityProperty, visibilityCallback);
                if (_retireVersionInspection == RetireReview) _retireVersionInspection = null;
            }
        }

        private async Task ImportTemplateTextAsync()
        {
            var text = new TextBox
            {
                Header = T("Paste PaRuX workflow template JSON", "Incolla il JSON del modello workflow PaRuX"),
                AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 110, MaxHeight = 400
            };
            AutomationProperties.SetAutomationId(text, "Workflows_PasteTemplate_Text");
            ScrollViewer.SetVerticalScrollBarVisibility(text, ScrollBarVisibility.Auto);
            var problem = new TextBlock { TextWrapping = TextWrapping.Wrap };
            AutomationProperties.SetLiveSetting(problem, AutomationLiveSetting.Polite);
            bool rejectedInput = false;
            text.BeforeTextChanging += (_, args) =>
            {
                if (args.NewText.Length > WorkflowTemplateExchange.MaximumTextCharacters)
                {
                    args.Cancel = true;
                    rejectedInput = true;
                    problem.Text = T("The pasted text exceeds the template limit and was not loaded. Edit the field or paste a smaller template.",
                        "Il testo incollato supera il limite e non è stato caricato. Modifica il campo o incolla un modello più piccolo.");
                }
                else rejectedInput = false;
            };
            var dialog = new ContentDialog
            {
                Title = T("Review an untrusted workflow template", "Rivedi un modello workflow non attendibile"),
                Content = new StackPanel { Spacing = 8, Children = { text, problem } },
                PrimaryButtonText = T("Open unsaved draft", "Apri bozza non salvata"),
                CloseButtonText = T("Cancel", "Annulla"), DefaultButton = ContentDialogButton.Close,
                XamlRoot = XamlRoot
            };
            CreateWorkflowRequest? imported = null;
            dialog.PrimaryButtonClick += (_, args) =>
            {
                if (rejectedInput) { args.Cancel = true; return; }
                imported = WorkflowTemplateExchange.Parse(text.Text);
                if (imported is not null) return;
                args.Cancel = true;
                problem.Text = T("Not a supported template. Only bounded template fields, supported roles and earlier dependencies are accepted. Nothing was saved.",
                    "Modello non supportato. Sono accettati solo i campi previsti, i ruoli supportati e le dipendenze da passaggi precedenti. Nulla è stato salvato.");
            };
            if (await dialog.ShowAsync() == ContentDialogResult.Primary && imported is not null)
                await CreateOrReviseAsync(previous: null, imported: imported);
        }

        private readonly record struct WorkflowStarter(string Title, string StepsJson);

        /// <summary>Working step graphs to start from, so the first workflow does not begin with an
        /// empty editor. Each one uses roles that exist and dependencies that point backwards.</summary>
        private static readonly WorkflowStarter[] WorkflowStarters =
        {
            new("Plan, then build",
                "[\n  {\"name\":\"Plan\",\"goal\":\"Plan {{input}}\",\"role\":\"planner\",\"dependsOnStepIndexes\":[]},\n"
                + "  {\"name\":\"Execute\",\"goal\":\"Execute the plan for {{input}}\",\"role\":\"coding\",\"dependsOnStepIndexes\":[0]}\n]"),
            new("Research, then write it up",
                "[\n  {\"name\":\"Research\",\"goal\":\"Research {{input}} and collect the evidence\",\"role\":\"research\",\"dependsOnStepIndexes\":[]},\n"
                + "  {\"name\":\"Document\",\"goal\":\"Write up the findings on {{input}}\",\"role\":\"documentation\",\"dependsOnStepIndexes\":[0]}\n]"),
            new("Build, test, review",
                "[\n  {\"name\":\"Build\",\"goal\":\"Implement {{input}}\",\"role\":\"coding\",\"dependsOnStepIndexes\":[]},\n"
                + "  {\"name\":\"Test\",\"goal\":\"Write and run tests covering {{input}}\",\"role\":\"testing\",\"dependsOnStepIndexes\":[0]},\n"
                + "  {\"name\":\"Review\",\"goal\":\"Review the change for {{input}}\",\"role\":\"review\",\"dependsOnStepIndexes\":[1]}\n]"),
            new("Security review of a change",
                "[\n  {\"name\":\"Inspect\",\"goal\":\"Inspect {{input}} for security-relevant behaviour\",\"role\":\"security\",\"dependsOnStepIndexes\":[]},\n"
                + "  {\"name\":\"Report\",\"goal\":\"Report the security findings for {{input}}\",\"role\":\"documentation\",\"dependsOnStepIndexes\":[0]}\n]")
        };

        private async Task ConfirmDiscardKeptDraftAsync(Button origin)
        {
            if (_keptEditorDraft is not { } kept || XamlRoot is not { } root) return;
            bool retired = false;
            bool OwnsPrompt() => !retired && IsLoaded && origin.IsLoaded && Visibility == Visibility.Visible
                && ReferenceEquals(XamlRoot, root) && ReferenceEquals(origin.XamlRoot, root)
                && ReferenceEquals(_keptEditorDraft, kept);
            if (!origin.IsEnabled || !OwnsPrompt()) return;

            void Retire(object sender, RoutedEventArgs args) => retired = true;
            Unloaded += Retire;
            origin.Unloaded += Retire;
            long visibility = RegisterPropertyChangedCallback(VisibilityProperty, (_, _) =>
            {
                if (Visibility != Visibility.Visible) retired = true;
            });
            origin.IsEnabled = false;
            try
            {
                var confirm = new ContentDialog
                {
                    Title = T("Discard the unsaved draft?", "Eliminare la bozza non salvata?"),
                    Content = T("The kept text will be lost. Saved workflows are not changed.",
                        "Il testo conservato andrà perso. I workflow salvati non cambiano."),
                    PrimaryButtonText = T("Discard draft", "Elimina bozza"),
                    CloseButtonText = T("Cancel", "Annulla"),
                    DefaultButton = ContentDialogButton.Close, XamlRoot = root
                };
                if (await confirm.ShowAsync() == ContentDialogResult.Primary && OwnsPrompt())
                    ReplaceKeptEditorDraft(kept, null);
            }
            finally
            {
                Unloaded -= Retire;
                origin.Unloaded -= Retire;
                UnregisterPropertyChangedCallback(VisibilityProperty, visibility);
                origin.IsEnabled = true;
            }
        }

        private bool ReplaceKeptEditorDraft(KeptEditorDraft? presented, KeptEditorDraft? replacement)
        {
            if (!WorkflowKeptDraft.ReplaceExactSlot(ref _keptEditorDraft, presented, replacement)) return false;
            _keptDraftActions.Visibility = replacement is null ? Visibility.Collapsed : Visibility.Visible;
            return true;
        }

        private async Task CreateOrReviseAsync(WorkflowDto? previous, WorkflowDto? copyFrom = null,
            CreateWorkflowRequest? imported = null, WorkflowDto? restoreStepsFrom = null, KeptEditorDraft? resume = null)
        {
            if (!IsLoaded || Visibility != Visibility.Visible || XamlRoot is not { } editorRoot) return;
            bool ResumeMatchesCurrent() => resume is null || (ReferenceEquals(resume.Root, editorRoot)
                && resume.Snapshot.TryResolve(PaRuXServerController.TryReadReviewedCoreIdentity(), _workflowHistory, out var exact)
                && ReferenceEquals(previous, exact));
            if (resume is not null && (!ReferenceEquals(_keptEditorDraft, resume) || copyFrom is not null
                || imported is not null || restoreStepsFrom is not null || !ResumeMatchesCurrent())) return;
            bool EditorWorkspaceCurrent() => IsLoaded && Visibility == Visibility.Visible
                && ReferenceEquals(XamlRoot, editorRoot);
            WorkflowQueueIdentity? editorPeer;
            if (previous is not null || copyFrom is not null || restoreStepsFrom is not null)
            {
                if (_workflowHistory is not { } history || !history.Owns(previous) || !history.Owns(copyFrom)
                    || !history.Owns(restoreStepsFrom) || PaRuXServerController.TryReadReviewedCoreIdentity() != history.Core)
                {
                    _status.Text = T("The reviewed history is no longer current. Refresh it before opening this version.",
                        "La cronologia verificata non è più attuale. Aggiornala prima di aprire questa versione.");
                    return;
                }
                editorPeer = history.Core;
            }
            else
                editorPeer = PaRuXServerController.TryReadReviewedCoreIdentity();
            bool SameAuthoringCore() => editorPeer is not null
                && PaRuXServerController.TryReadReviewedCoreIdentity() == editorPeer;
            var restoration = resume?.Snapshot.Restoration
                ?? (previous is not null && restoreStepsFrom is not null
                    ? WorkflowKeptDraft.RestorationReview.Capture(editorPeer, _workflowHistory, previous, restoreStepsFrom) : null);
            bool RestorationReviewCurrent() => restoration is null || restoration.Matches(
                PaRuXServerController.TryReadReviewedCoreIdentity(), _workflowHistory, previous);
            bool RestoreIsCurrent() => restoreStepsFrom is null || (previous is not null && editorRoot is not null
                && IsLoaded && Visibility == Visibility.Visible && ReferenceEquals(XamlRoot, editorRoot)
                && WorkflowStepEditor.CanRestorePreviousSteps(_snapshot, previous, restoreStepsFrom));
            if (restoreStepsFrom is not null && (copyFrom is not null || imported is not null || !RestoreIsCurrent()))
                return;
            if (imported is not null && (previous is not null || copyFrom is not null || imported.PreviousVersionId is not null)) return;
            bool importedTemplate = imported is not null || resume?.Snapshot.IsImportedTemplate == true;
            if (importedTemplate && (previous is not null || copyFrom is not null || restoreStepsFrom is not null)) return;
            var importedSteps = copyFrom is not null && previous is null
                ? WorkflowStepEditor.CopySavedStepsAsNewDraft(copyFrom) : null;
            if (copyFrom is not null && importedSteps is null)
            {
                _status.Text = T("This saved version could not be copied safely. Nothing was changed.",
                    "Impossibile copiare in sicurezza questa versione salvata. Nessuna modifica effettuata.");
                return;
            }
            string? sourceId = copyFrom?.Id;
            var name = new TextBox
            {
                Text = resume?.Snapshot.Name
                    ?? (copyFrom is not null ? T("Copy of ", "Copia di ") + copyFrom.Name : imported?.Name ?? previous?.Name ?? string.Empty),
                Header = T("Workflow name", "Nome del workflow")
            };
            var description = new TextBox { Text = resume?.Snapshot.Description ?? imported?.Description ?? (copyFrom ?? previous)?.Description ?? string.Empty, Header = T("Optional description", "Descrizione (facoltativa)") };
            AutomationProperties.SetAutomationId(name, "Workflows_Name_TextBox");
            AutomationProperties.SetAutomationId(description, "Workflows_Description_TextBox");

            if (previous != null && (previous.Steps is not { Count: > 0 and <= WorkflowStepEditor.MaximumSteps }
                || previous.Steps.Any(step => step?.DependsOnStepIndexes is null)))
            {
                _status.Text = T("The stored steps could not be opened safely. The existing version was not changed.",
                    "Impossibile aprire in sicurezza i passaggi salvati. La versione esistente non è stata modificata.");
                return;
            }

            var steps = resume?.Snapshot.OpenSteps() ?? (restoreStepsFrom is not null ? WorkflowStepEditor.Copy(restoreStepsFrom.Steps)
                : imported?.Steps ?? importedSteps ?? (previous == null ? new List<WorkflowStepTemplate> { new() } : WorkflowStepEditor.Copy(previous.Steps)));
            var cards = new StackPanel { Spacing = 16 };
            var error = new TextBlock { TextWrapping = TextWrapping.Wrap };
            AutomationProperties.SetAutomationId(error, "Workflows_EditorError_Text");
            AutomationProperties.SetLiveSetting(error, AutomationLiveSetting.Polite);
            var add = new Button { Content = T("Add step", "Aggiungi passaggio") };
            AutomationProperties.SetAutomationId(add, "Workflows_AddStep_Button");
            WorkflowStepEditor.RemovedStep? lastRemoval = null;
            var undoRemove = new Button { Content = T("Undo step removal", "Annulla rimozione passaggio"), IsEnabled = false };
            AutomationProperties.SetAutomationId(undoRemove, "Workflows_UndoStepRemoval_Button");
            WorkflowStepEditor.ReconnectedRemoval? lastReconnection = null;
            long reconnectDraftEpoch = 0;
            bool reconnectEditorOpen = false;
            bool ReconnectVisitCurrent() => reconnectEditorOpen && editorRoot is not null && IsLoaded
                && Visibility == Visibility.Visible && ReferenceEquals(XamlRoot, editorRoot) && RestoreIsCurrent();
            var undoReconnect = new Button
            {
                Content = new TextBlock { Text = T("Undo removal and reconnection", "Annulla rimozione e riconnessione"), TextWrapping = TextWrapping.Wrap },
                Visibility = Visibility.Collapsed
            };
            AutomationProperties.SetAutomationId(undoReconnect, "Workflows_UndoReconnectRemoval_Button");
            void UpdateReconnectUndo()
            {
                if (lastReconnection is { } ticket && !ticket.CanUndo(steps)) lastReconnection = null;
                undoReconnect.IsEnabled = lastReconnection is not null;
                undoReconnect.Visibility = lastReconnection is null ? Visibility.Collapsed : Visibility.Visible;
            }
            WorkflowStepEditor.MovedStep? lastMove = null;
            var undoMove = new Button { Content = T("Undo step move", "Annulla spostamento passaggio"), IsEnabled = false };
            AutomationProperties.SetAutomationId(undoMove, "Workflows_UndoStepMove_Button");

            WorkflowStepEditor.SplicedStep? lastSplice = null;
            var undoSplice = new Button
            {
                Content = new TextBlock { Text = T("Undo intermediate step", "Annulla passaggio intermedio"), TextWrapping = TextWrapping.Wrap },
                Visibility = Visibility.Collapsed
            };
            AutomationProperties.SetAutomationId(undoSplice, "Workflows_UndoIntermediateStep_Button");
            void UpdateSpliceUndo()
            {
                if (lastSplice is { } splice && !WorkflowStepEditor.MatchesSpliceDraft(steps, splice))
                    lastSplice = null;
                undoSplice.IsEnabled = lastSplice is not null;
                undoSplice.Visibility = lastSplice is null ? Visibility.Collapsed : Visibility.Visible;
            }

            WorkflowStepEditor.InputPriorityChange? lastPriorityChange = null;
            var undoPriorityChange = new Button
            {
                Content = new TextBlock { Text = T("Undo input reorder", "Annulla riordino input"), TextWrapping = TextWrapping.Wrap },
                Visibility = Visibility.Collapsed
            };
            AutomationProperties.SetAutomationId(undoPriorityChange, "Workflows_UndoInputReorder_Button");
            void UpdatePriorityUndo()
            {
                if (lastPriorityChange is { } ticket && !ticket.Matches(steps))
                    lastPriorityChange = null;
                undoPriorityChange.IsEnabled = lastPriorityChange is not null;
                undoPriorityChange.Visibility = lastPriorityChange is null ? Visibility.Collapsed : Visibility.Visible;
            }

            WorkflowStepEditor.ReplacedInput? lastReplacement = null;
            var undoReplacement = new Button
            {
                Content = new TextBlock { Text = T("Undo input replacement", "Annulla sostituzione input"), TextWrapping = TextWrapping.Wrap },
                Visibility = Visibility.Collapsed
            };
            AutomationProperties.SetAutomationId(undoReplacement, "Workflows_UndoInputReplacement_Button");
            void UpdateReplacementUndo()
            {
                if (lastReplacement is { } ticket && !ticket.Matches(steps))
                    lastReplacement = null;
                undoReplacement.IsEnabled = lastReplacement is not null;
                undoReplacement.Visibility = lastReplacement is null ? Visibility.Collapsed : Visibility.Visible;
            }

            WorkflowStepEditor.RemovedInput? lastInputRemoval = null;
            var inputRemovalActions = new Dictionary<int, Button>();
            void UpdateInputRemovalUndo()
            {
                if (lastInputRemoval is { } ticket && !ticket.CanUndo(steps)) lastInputRemoval = null;
                foreach (var (position, action) in inputRemovalActions)
                {
                    bool canUndo = lastInputRemoval?.Consumer == position;
                    action.IsEnabled = canUndo;
                    action.Visibility = canUndo ? Visibility.Visible : Visibility.Collapsed;
                }
            }

            WorkflowStepEditor.DuplicatedStep? lastDuplicate = null;
            var undoDuplicate = new Button
            {
                Content = new TextBlock { Text = T("Undo step duplication", "Annulla duplicazione passaggio"), TextWrapping = TextWrapping.Wrap },
                Visibility = Visibility.Collapsed
            };
            AutomationProperties.SetAutomationId(undoDuplicate, "Workflows_UndoStepDuplication_Button");
            void UpdateDuplicateUndo()
            {
                if (lastDuplicate is { } ticket && !ticket.CanUndo(steps))
                    lastDuplicate = null;
                undoDuplicate.IsEnabled = lastDuplicate is not null;
                undoDuplicate.Visibility = lastDuplicate is null ? Visibility.Collapsed : Visibility.Visible;
            }

            WorkflowStepEditor.AddedDraftStep? lastBlank = null;
            var undoBlank = new Button
            {
                Content = new TextBlock { Text = T("Undo blank step", "Annulla passaggio vuoto"),
                    TextWrapping = TextWrapping.Wrap },
                Visibility = Visibility.Collapsed
            };
            AutomationProperties.SetAutomationId(undoBlank, "Workflows_UndoBlankStep_Button");
            void UpdateBlankUndo()
            {
                if (lastBlank is { } ticket && !ticket.CanUndo(steps)) lastBlank = null;
                undoBlank.IsEnabled = lastBlank is not null;
                undoBlank.Visibility = lastBlank is null ? Visibility.Collapsed : Visibility.Visible;
            }

            WorkflowStepEditor.FollowUpInsertion? lastFollowUp = null;
            var undoFollowUp = new Button
            {
                Content = new TextBlock { Text = T("Undo blank follow-up", "Annulla passaggio vuoto a valle"),
                    TextWrapping = TextWrapping.Wrap },
                Visibility = Visibility.Collapsed
            };
            AutomationProperties.SetAutomationId(undoFollowUp, "Workflows_UndoFollowUp_Button");
            WorkflowStepEditor.JoinedInputChange? lastJoinedInputChange = null;
            var undoJoinedInputs = new Button
            {
                Content = new TextBlock { Text = T("Undo combined input replacement", "Annulla sostituzione combinata degli input"),
                    TextWrapping = TextWrapping.Wrap },
                Visibility = Visibility.Collapsed
            };
            AutomationProperties.SetAutomationId(undoJoinedInputs, "Workflows_UndoJoinedInputs");
            void UpdateJoinedInputsUndo()
            {
                if (lastJoinedInputChange is { } ticket && !ticket.CanUndo(steps)) lastJoinedInputChange = null;
                undoJoinedInputs.IsEnabled = lastJoinedInputChange is not null;
                undoJoinedInputs.Visibility = lastJoinedInputChange is null ? Visibility.Collapsed : Visibility.Visible;
            }
            var rangeActions = new StackPanel();
            WorkflowStepEditor.DraftRoleUndo? lastRangeRole = null;
            var undoRangeRole = new Button
            {
                Content = new TextBlock { Text = T("Undo requested role changes", "Annulla modifiche ai ruoli richiesti"), TextWrapping = TextWrapping.Wrap },
                Visibility = Visibility.Collapsed
            };
            AutomationProperties.SetAutomationId(undoRangeRole, "Workflows_RangeRole_Undo");
            void UpdateRangeRoleUndo()
            {
                if (lastRangeRole is { } ticket && !ticket.CanUndo(steps)) lastRangeRole = null;
                undoRangeRole.IsEnabled = lastRangeRole is not null;
                undoRangeRole.Visibility = lastRangeRole is null ? Visibility.Collapsed : Visibility.Visible;
            }
            var finderQuery = new TextBox
            {
                Header = T("Step title or #number", "Titolo o #numero del passaggio"),
                MaxLength = WorkflowStepEditor.MaximumStepFinderQuery
            };
            var finderByRole = new CheckBox { Content = T("Search requested roles", "Cerca nei ruoli richiesti") };
            AutomationProperties.SetAutomationId(finderByRole, "Workflows_DraftFinder_ByRole");
            var finderResults = new ComboBox { Header = T("Matching draft steps", "Passaggi corrispondenti") };
            var finderGo = new Button { Content = T("Go to selected step", "Vai al passaggio selezionato"), IsEnabled = false };
            var finderStatus = new TextBlock { TextWrapping = TextWrapping.Wrap };
            var stepFinder = new Expander
            {
                Header = T("Find a draft step", "Trova un passaggio della bozza"),
                Content = new StackPanel { Spacing = 6, Children = { finderByRole, finderQuery, finderResults, finderGo, finderStatus } }
            };
            AutomationProperties.SetAutomationId(finderQuery, "Workflows_DraftFinder_Query");
            AutomationProperties.SetAutomationId(finderResults, "Workflows_DraftFinder_Results");
            AutomationProperties.SetAutomationId(finderGo, "Workflows_DraftFinder_Go");
            AutomationProperties.SetLiveSetting(finderStatus, AutomationLiveSetting.Polite);
            var draftTargets = new List<(WorkflowStepTemplate Step, StackPanel Card, TextBox NameBox)>();
            bool saving = false;
            bool rangeVisitRetired = false;
            bool RangeVisitCurrent() => !saving && !rangeVisitRetired && ReconnectVisitCurrent();
            Action? retireConnectionReview = null;
            void ClearConnectionReview()
            {
                Action? retire = retireConnectionReview;
                retireConnectionReview = null;
                retire?.Invoke();
            }

            var sampleInput = new TextBox
            {
                Header = T("Example input (not saved)", "Input di esempio (non salvato)"),
                AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MaxHeight = 120,
                MaxLength = WorkflowRunExpansion.MaximumInputCharacters
            };
            var sampleCheck = new Button { Content = T("Check all draft steps", "Controlla tutti i passaggi della bozza") };
            var sampleSummary = new TextBlock { TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = false };
            var draftInputReview = new Expander
            {
                Header = T("Test an input across the draft", "Prova un input nell’intera bozza"),
                Content = new StackPanel
                {
                    Spacing = 6, Children =
                    {
                        new TextBlock
                        {
                            TextWrapping = TextWrapping.Wrap,
                            Text = T("Checks placeholder substitutions only. No step runs and the sample is not saved.",
                                "Controlla solo le sostituzioni dei segnaposto. Nessun passaggio viene eseguito e l’esempio non viene salvato.")
                        },
                        sampleInput, sampleCheck, sampleSummary
                    }
                }
            };
            AutomationProperties.SetAutomationId(sampleInput, "Workflows_DraftInputReview_Input");
            AutomationProperties.SetAutomationId(sampleCheck, "Workflows_DraftInputReview_Check");
            AutomationProperties.SetAutomationId(sampleSummary, "Workflows_DraftInputReview_Summary");
            AutomationProperties.SetLiveSetting(sampleSummary, AutomationLiveSetting.Polite);
            void ClearDraftInputResult() => sampleSummary.Text = string.Empty;
            void ClearDraftInputReview()
            {
                sampleInput.Text = string.Empty;
                ClearDraftInputResult();
            }
            sampleInput.TextChanged += (_, _) => ClearDraftInputResult();
            draftInputReview.Collapsed += (_, _) => ClearDraftInputReview();
            sampleCheck.Click += (_, _) =>
            {
                if (!RangeVisitCurrent() || !draftInputReview.IsExpanded) return;
                sampleSummary.Text = WorkflowStepEditor.ReviewDraftInputOverview(steps, sampleInput.Text, T("en", "it") == "it");
            };

            var checkRoles = new Button { Content = T("Review requested roles", "Rivedi i ruoli richiesti") };
            AutomationProperties.SetAutomationId(checkRoles, "Workflows_DraftRoles_Check");
            var roleSummary = new TextBox
            {
                IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MaxHeight = 210,
                Visibility = Visibility.Collapsed
            };
            AutomationProperties.SetAutomationId(roleSummary, "Workflows_DraftRoles_Summary");
            var draftRoleReview = new Expander
            {
                Header = T("Roles and model routing", "Ruoli e scelta del modello"),
                Content = new StackPanel
                {
                    Spacing = 6, Children =
                    {
                        new TextBlock
                        {
                            TextWrapping = TextWrapping.Wrap,
                            Text = T("Shows requested roles only. No model is resolved and no step is run.",
                                "Mostra solo i ruoli richiesti. Non viene scelto alcun modello né eseguito alcun passaggio.")
                        },
                        checkRoles, roleSummary
                    }
                }
            };
            void ClearDraftRoleReview()
            {
                roleSummary.Text = string.Empty;
                roleSummary.Visibility = Visibility.Collapsed;
            }
            draftRoleReview.Collapsed += (_, _) => ClearDraftRoleReview();
            checkRoles.Click += (_, _) =>
            {
                if (!RangeVisitCurrent() || !draftRoleReview.IsExpanded) return;
                roleSummary.Text = WorkflowStepEditor.ReviewDraftRoles(steps, UiText.IsItalian)
                    ?? T("The draft roles could not be reviewed.", "Impossibile rivedere i ruoli della bozza.");
                roleSummary.Visibility = Visibility.Visible;
            };

            var checkDraftDependencies = new Button
            {
                Content = T("Review dependency order", "Verifica l’ordine delle dipendenze")
            };
            AutomationProperties.SetAutomationId(checkDraftDependencies, "Workflows_DraftDependencies_Check");
            var draftDependencySummary = new TextBox
            {
                IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MaxHeight = 210,
                Visibility = Visibility.Collapsed
            };
            AutomationProperties.SetAutomationId(draftDependencySummary, "Workflows_DraftDependencies_Summary");
            var draftDependencyReview = new Expander
            {
                Header = T("Inspect draft dependencies", "Esamina le dipendenze della bozza"),
                Content = new StackPanel
                {
                    Spacing = 6, Children = { checkDraftDependencies, draftDependencySummary }
                }
            };
            void ClearDraftDependencyReview()
            {
                draftDependencySummary.Text = string.Empty;
                draftDependencySummary.Visibility = Visibility.Collapsed;
            }
            draftDependencyReview.Collapsed += (_, _) => ClearDraftDependencyReview();
            checkDraftDependencies.Click += (_, _) =>
            {
                if (!RangeVisitCurrent() || !draftDependencyReview.IsExpanded) return;
                draftDependencySummary.Text = WorkflowStepEditor.ReviewDraftDependencyOrder(steps, UiText.IsItalian);
                draftDependencySummary.Visibility = Visibility.Visible;
            };

            WorkflowStepEditor.DuplicatedDraftRange? lastRangeCopy = null;
            var undoRangeCopy = new Button
            {
                Content = T("Undo range copy", "Annulla copia intervallo"), Visibility = Visibility.Collapsed
            };
            AutomationProperties.SetAutomationId(undoRangeCopy, "Workflows_UndoRangeCopy_Button");
            WorkflowStepEditor.MovedDraftRange? lastRangeMove = null;
            var undoRangeMove = new Button
            {
                Content = T("Undo range move", "Annulla spostamento intervallo"), Visibility = Visibility.Collapsed
            };
            AutomationProperties.SetAutomationId(undoRangeMove, "Workflows_UndoRangeMove_Button");
            WorkflowStepEditor.RemovedDraftRange? lastRangeRemove = null;
            var undoRangeRemove = new Button
            {
                Content = T("Undo range removal", "Annulla rimozione intervallo"), Visibility = Visibility.Collapsed
            };
            AutomationProperties.SetAutomationId(undoRangeRemove, "Workflows_UndoRangeRemove_Button");

            void UpdateRangeMoveUndo()
            {
                if (lastRangeMove is { } ticket && !ticket.CanUndo(steps)) lastRangeMove = null;
                undoRangeMove.Visibility = lastRangeMove is null ? Visibility.Collapsed : Visibility.Visible;
                if (lastRangeRemove is { } removed && !removed.CanUndo(steps)) lastRangeRemove = null;
                undoRangeRemove.Visibility = lastRangeRemove is null ? Visibility.Collapsed : Visibility.Visible;
            }

            void RetireRangeVisit()
            {
                rangeVisitRetired = true;
                ClearConnectionReview();
                draftDependencyReview.IsExpanded = false;
                draftDependencyReview.IsEnabled = false;
                ClearDraftDependencyReview();
                draftRoleReview.IsExpanded = false;
                draftRoleReview.IsEnabled = false;
                ClearDraftRoleReview();
                draftInputReview.IsExpanded = false;
                draftInputReview.IsEnabled = false;
                ClearDraftInputReview();
                stepFinder.IsExpanded = false;
                stepFinder.IsEnabled = false;
                finderByRole.IsChecked = false;
                finderQuery.Text = string.Empty;
                finderResults.Items.Clear();
                finderStatus.Text = string.Empty;
                draftTargets.Clear();
                rangeActions.Children.Clear();
                UpdateRangeRoleUndo();
                Action? invalidateRangeRoleReview = null;
                if (!rangeVisitRetired && steps.Count >= 2)
                    rangeActions.Children.Add(BuildDraftRoleRangeEditor(steps,
                        () => RangeVisitCurrent() && rendered == editorRender, () => reconnectDraftEpoch,
                        ticket =>
                        {
                            lastRangeRole = ticket;
                            error.Text = T("Requested roles changed in this draft. Nothing was saved or run.",
                                "Ruoli richiesti modificati nella bozza. Nulla è stato salvato o eseguito.");
                            RenderSteps(ticket.FirstChanged, focusGoal: true);
                        }, out invalidateRangeRoleReview));
                lastJoinedInputChange = null;
                UpdateJoinedInputsUndo();
                lastRangeCopy = null;
                lastBlank = null;
                UpdateBlankUndo();
                lastInputRemoval = null;
                UpdateInputRemovalUndo();
                undoRangeCopy.Visibility = Visibility.Collapsed;
                lastRangeMove = null;
                lastRangeRemove = null;
                UpdateRangeMoveUndo();
            }

            void UpdateRangeUndo()
            {
                if (lastRangeCopy is { } ticket && !ticket.CanUndo(steps)) lastRangeCopy = null;
                undoRangeCopy.Visibility = lastRangeCopy is null ? Visibility.Collapsed : Visibility.Visible;
            }

            void UpdateFollowUpUndo()
            {
                if (lastFollowUp is { } ticket && !ticket.Added.CanUndo(steps)) lastFollowUp = null;
                undoFollowUp.IsEnabled = lastFollowUp is not null;
                undoFollowUp.Visibility = lastFollowUp is null ? Visibility.Collapsed : Visibility.Visible;
            }

            bool offersStarter = previous is null && copyFrom is null && !importedTemplate;
            bool starterVisitRetired = false;
            bool StarterVisitCurrent() => !starterVisitRetired && ReconnectVisitCurrent();
            WorkflowStepEditor.StarterReplacement? lastStarterReplacement = null;
            var undoStarter = new Button
            {
                Content = new TextBlock { Text = T("Undo template replacement", "Annulla sostituzione con modello"), TextWrapping = TextWrapping.Wrap },
                Visibility = Visibility.Collapsed
            };
            AutomationProperties.SetAutomationId(undoStarter, "Workflows_UndoStarterReplacement_Button");
            void UpdateStarterUndo()
            {
                if (lastStarterReplacement is { } ticket && (!StarterVisitCurrent() || !ticket.CanUndo(steps)))
                    lastStarterReplacement = null;
                undoStarter.IsEnabled = lastStarterReplacement is not null;
                undoStarter.Visibility = lastStarterReplacement is null ? Visibility.Collapsed : Visibility.Visible;
            }
            void RetireStarterVisit()
            {
                starterVisitRetired = true;
                UpdateStarterUndo();
            }

            long editorRender = 0;
            void RefreshDraftFinder(bool expanding = false)
            {
                if (!RangeVisitCurrent() || (!expanding && !stepFinder.IsExpanded)) return;
                finderResults.Items.Clear();
                var matches = WorkflowStepEditor.FindDraftSteps(steps, finderQuery.Text, searchRoles: finderByRole.IsChecked == true);
                foreach (var match in matches)
                {
                    string label = T("Step ", "Passaggio ") + (match.Index + 1);
                    label += " · " + (match.DisplayTitle is { Length: > 0 } title ? title : T("Untitled", "Senza titolo"));
                    if (match.RequestedRole is { } requestedRole)
                        label += " · " + (requestedRole.Length > 0 ? requestedRole : T("Default role", "Ruolo predefinito"));
                    finderResults.Items.Add(new ComboBoxItem { Content = label, Tag = match });
                }
                finderStatus.Text = matches.Count == 0 ? T("No matching draft steps.", "Nessun passaggio corrispondente.")
                    : T($"Matches: {matches.Count}.", $"Risultati: {matches.Count}.");
            }

            finderResults.SelectionChanged += (_, _) => finderGo.IsEnabled = finderResults.SelectedItem is ComboBoxItem;
            finderQuery.TextChanged += (_, _) => RefreshDraftFinder();
            void FinderModeChanged(bool searchRoles)
            {
                finderQuery.Header = searchRoles ? T("Requested role", "Ruolo richiesto")
                    : T("Step title or #number", "Titolo o #numero del passaggio");
                RefreshDraftFinder();
            }
            finderByRole.Checked += (_, _) => FinderModeChanged(true);
            finderByRole.Unchecked += (_, _) => FinderModeChanged(false);
            stepFinder.Expanding += (_, _) => RefreshDraftFinder(expanding: true);
            stepFinder.Collapsed += (_, _) =>
            {
                finderByRole.IsChecked = false;
                finderQuery.Text = string.Empty;
                finderResults.Items.Clear();
                finderStatus.Text = string.Empty;
            };
            finderGo.Click += (_, _) =>
            {
                if (!RangeVisitCurrent() || !stepFinder.IsExpanded
                    || finderResults.SelectedItem is not ComboBoxItem { Tag: WorkflowStepEditor.DraftStepMatch match } selected
                    || !finderResults.Items.Contains(selected) || !match.IsCurrent(steps)
                    || match.Index >= draftTargets.Count)
                    return;
                var target = draftTargets[match.Index];
                if (!ReferenceEquals(target.Step, match.Step) || !cards.Children.Contains(target.Card)
                    || !target.NameBox.IsLoaded || !target.Card.Children.Contains(target.NameBox)) return;
                target.NameBox.StartBringIntoView();
                target.NameBox.Focus(FocusState.Programmatic);
            };

            void RenderSteps(int focusIndex = -1, int focusDirection = 0, bool focusPosition = false,
                bool focusGoal = false, int focusDependency = -1)
            {
                long rendered = ++editorRender;
                ClearDraftDependencyReview();
                ClearConnectionReview();
                ClearDraftRoleReview();
                ClearDraftInputResult();
                cards.Children.Clear();
                inputRemovalActions.Clear();
                UpdateInputRemovalUndo();
                draftTargets.Clear();
                UpdateStarterUndo();
                UpdateSpliceUndo();
                UpdateReplacementUndo();
                UpdatePriorityUndo();
                UpdateDuplicateUndo();
                UpdateFollowUpUndo();
                UpdateJoinedInputsUndo();
                UpdateBlankUndo();
                UpdateReconnectUndo();
                if (lastRemoval is { } ticket && !WorkflowStepEditor.MatchesRemovalDraft(steps, ticket))
                    lastRemoval = null;
                undoRemove.IsEnabled = lastRemoval is not null;
                if (lastMove is { } move && !WorkflowStepEditor.MatchesMoveDraft(steps, move))
                    lastMove = null;
                undoMove.IsEnabled = lastMove is not null;
                add.IsEnabled = steps.Count < WorkflowStepEditor.MaximumSteps;
                rangeActions.Children.Clear();
                int remaining = WorkflowStepEditor.MaximumSteps - steps.Count;
                if (!rangeVisitRetired && steps.Count >= 2 && remaining >= 2)
                    rangeActions.Children.Add(BuildRangeCopyEditor(steps, remaining,
                        () => RangeVisitCurrent() && rendered == editorRender,
                        rangeTicket =>
                        {
                            lastRangeCopy = rangeTicket;
                            error.Text = T("Copied the reviewed range into this draft. Nothing was saved or run.",
                                "Intervallo verificato copiato nella bozza. Nulla è stato salvato o eseguito.");
                            RenderSteps(rangeTicket.FirstCopy, focusGoal: true);
                        }));
                UpdateRangeMoveUndo();
                if (!rangeVisitRetired && steps.Count >= 3)
                {
                    var first = new ComboBox { Header = T("First step", "Primo passaggio") };
                    var last = new ComboBox { Header = T("Last step", "Ultimo passaggio") };
                    var destination = new ComboBox { Header = T("First position after the move", "Prima posizione dopo lo spostamento") };
                    var moveRange = new Button { Content = T("Move selected range", "Sposta intervallo selezionato"), IsEnabled = false };
                    var reviewStatus = new TextBlock { TextWrapping = TextWrapping.Wrap };
                    AutomationProperties.SetAutomationId(first, "Workflows_MoveRange_First");
                    AutomationProperties.SetAutomationId(last, "Workflows_MoveRange_Last");
                    AutomationProperties.SetAutomationId(destination, "Workflows_MoveRange_Destination");
                    AutomationProperties.SetAutomationId(moveRange, "Workflows_MoveRange_Apply");
                    AutomationProperties.SetLiveSetting(reviewStatus, AutomationLiveSetting.Polite);
                    WorkflowStepEditor.DraftRangeMoveReview? review = null;
                    for (int i = 0; i < steps.Count - 1; i++)
                        first.Items.Add(new ComboBoxItem { Content = WorkflowStepEditor.StepLabel(steps[i], i, UiText.IsItalian), Tag = i });
                    first.SelectionChanged += (_, _) =>
                    {
                        last.SelectedIndex = -1;
                        last.Items.Clear();
                        if (!RangeVisitCurrent() || rendered != editorRender || first.SelectedIndex < 0) return;
                        for (int i = first.SelectedIndex + 1; i < steps.Count; i++)
                        {
                            if (first.SelectedIndex == 0 && i == steps.Count - 1) continue;
                            last.Items.Add(new ComboBoxItem { Content = WorkflowStepEditor.StepLabel(steps[i], i, UiText.IsItalian), Tag = i });
                        }
                    };
                    void RefreshReview()
                    {
                        review = null;
                        destination.SelectedIndex = -1;
                        destination.Items.Clear();
                        moveRange.IsEnabled = false;
                        reviewStatus.Text = string.Empty;
                        if (!RangeVisitCurrent() || rendered != editorRender
                            || first.SelectedItem is not ComboBoxItem { Tag: int start }
                            || last.SelectedItem is not ComboBoxItem { Tag: int end }) return;
                        review = WorkflowStepEditor.ReviewRangeMove(steps, start, end);
                        if (review is not { Destinations.Count: > 0 })
                            reviewStatus.Text = T("No other position preserves the current dependencies.",
                                "Nessun’altra posizione conserva le dipendenze attuali.");
                        else
                            foreach (int target in review.Destinations) destination.Items.Add(target + 1);
                    }
                    last.SelectionChanged += (_, _) => RefreshReview();
                    destination.SelectionChanged += (_, _) => moveRange.IsEnabled = destination.SelectedItem is int;
                    moveRange.Click += (_, _) =>
                    {
                        if (!RangeVisitCurrent() || rendered != editorRender || review is null
                            || destination.SelectedItem is not int position) return;
                        if (review.TryApply(steps, position - 1) is not { } moved)
                        {
                            RefreshReview();
                            error.Text = T("The reviewed order or dependencies changed. Choose a position again. Nothing moved.",
                                "L’ordine o le dipendenze sono cambiati. Scegli di nuovo una posizione. Nessun passaggio è stato spostato.");
                            return;
                        }
                        lastRangeMove = moved;
                        lastRemoval = null;
                        lastMove = null;
                        error.Text = T("Range moved in the draft. Nothing was saved or run.",
                            "Intervallo spostato nella bozza. Nulla è stato salvato o eseguito.");
                        RenderSteps(position - 1, focusGoal: true);
                    };
                    var rangeEditor = new Expander
                    {
                        Header = T("Move a range of steps", "Sposta un intervallo di passaggi"),
                        Content = new StackPanel
                        {
                            Spacing = 6,
                            Children =
                            {
                                new TextBlock
                                {
                                    Text = T("Move consecutive steps together. Positions that break dependencies are not offered.",
                                        "Sposta insieme passaggi consecutivi. Le posizioni che interrompono le dipendenze non sono disponibili."),
                                    TextWrapping = TextWrapping.Wrap
                                },
                                first, last, destination, moveRange, reviewStatus
                            }
                        }
                    };
                    rangeEditor.Expanding += (_, _) => RefreshReview();
                    rangeActions.Children.Add(rangeEditor);
                }
                if (!rangeVisitRetired && steps.Count >= 3)
                {
                    var first = new ComboBox { Header = T("First step to remove", "Primo passaggio da rimuovere") };
                    var last = new ComboBox { Header = T("Last step to remove", "Ultimo passaggio da rimuovere") };
                    var reviewText = new TextBlock { TextWrapping = TextWrapping.Wrap };
                    var removeRange = new Button
                    {
                        Content = T("Remove reviewed range", "Rimuovi intervallo verificato"), IsEnabled = false
                    };
                    AutomationProperties.SetAutomationId(first, "Workflows_RemoveRange_First");
                    AutomationProperties.SetAutomationId(last, "Workflows_RemoveRange_Last");
                    AutomationProperties.SetAutomationId(reviewText, "Workflows_RemoveRange_Preview");
                    AutomationProperties.SetLiveSetting(reviewText, AutomationLiveSetting.Polite);
                    AutomationProperties.SetAutomationId(removeRange, "Workflows_RemoveRange_Apply");
                    WorkflowStepEditor.DraftRangeRemovalReview? removal = null;
                    for (int i = 0; i < steps.Count - 1; i++)
                        first.Items.Add(i + 1);
                    first.SelectionChanged += (_, _) =>
                    {
                        last.SelectedIndex = -1;
                        last.Items.Clear();
                        if (!RangeVisitCurrent() || rendered != editorRender || first.SelectedItem is not int begin)
                            return;
                        for (int i = begin + 1; i <= steps.Count; i++)
                            if (!(begin == 1 && i == steps.Count)) last.Items.Add(i);
                    };

                    void ReviewRemoval()
                    {
                        removal = null;
                        removeRange.IsEnabled = false;
                        reviewText.Text = string.Empty;
                        if (!RangeVisitCurrent() || rendered != editorRender ||
                            first.SelectedItem is not int begin || last.SelectedItem is not int end)
                            return;
                        removal = WorkflowStepEditor.ReviewRangeRemoval(steps, begin - 1, end - 1);
                        if (removal is null)
                        {
                            reviewText.Text = T("This range cannot be removed while another step depends on it.",
                                "Non puoi rimuovere l’intervallo finché un altro passaggio ne dipende.");
                            return;
                        }
                        reviewText.Text = T($"Remove steps {begin} through {end} from this draft?",
                            $"Rimuovere dalla bozza i passaggi da {begin} a {end}?") + "\n"
                            + string.Join("\n", Enumerable.Range(begin - 1, end - begin + 1)
                                .Select(i => WorkflowStepEditor.StepLabel(steps[i], i, UiText.IsItalian)));
                        removeRange.IsEnabled = true;
                    }
                    last.SelectionChanged += (_, _) => ReviewRemoval();
                    removeRange.Click += (_, _) =>
                    {
                        if (!RangeVisitCurrent() || rendered != editorRender || removal is not { } confirmed)
                            return;
                        if (confirmed.TryApply(steps) is not { } removed)
                        {
                            ReviewRemoval();
                            error.Text = T("The draft changed. Review the range again; no steps were removed.",
                                "La bozza è cambiata. Rivedi l’intervallo: nessun passaggio è stato rimosso.");
                            return;
                        }
                        lastRangeRemove = removed;
                        error.Text = T("The range was removed from the draft. Nothing was saved or run.",
                            "L’intervallo è stato rimosso dalla bozza. Nulla è stato salvato o eseguito.");
                        RenderSteps(Math.Min(removed.OriginalPosition, steps.Count - 1), focusGoal: true);
                    };
                    var removeEditor = new Expander
                    {
                        Header = T("Remove a range of steps", "Rimuovi un intervallo di passaggi"),
                        Content = new StackPanel
                        {
                            Spacing = 6,
                            Children = { first, last, reviewText, removeRange }
                        }
                    };
                    removeEditor.Expanding += (_, _) => ReviewRemoval();
                    rangeActions.Children.Add(removeEditor);
                }
                Action? refreshJoinLabels = null;
                Action? invalidateReviewedJoin = null;
                void ObserveJoinedInputDraftEdit()
                {
                    reconnectDraftEpoch++;
                    invalidateReviewedJoin?.Invoke();
                    invalidateRangeRoleReview?.Invoke();
                    UpdateJoinedInputsUndo();
                    UpdateRangeRoleUndo();
                }
                if (!rangeVisitRetired && (steps.Count >= 3 || (steps.Count >= 2 && remaining >= 1)))
                {
                    var joinSources = steps.ToArray();
                    var ordered = new List<(int Index, WorkflowStepTemplate Card)>();
                    var next = new ComboBox { Header = T("Next input", "Prossimo input") };
                    var append = new Button { Content = T("Add input", "Aggiungi input"), IsEnabled = false };
                    var removeSelected = new Button { Content = T("Remove selected input", "Rimuovi l’input selezionato"), IsEnabled = false };
                    var order = new TextBlock { TextWrapping = TextWrapping.Wrap };
                    var selectedInput = new ComboBox { Header = T("Selected input", "Input selezionato"), IsEnabled = false };
                    var earlier = new Button { Content = T("Move input earlier", "Anticipa input"), IsEnabled = false };
                    var later = new Button { Content = T("Move input later", "Posticipa input"), IsEnabled = false };
                    AutomationProperties.SetAutomationId(selectedInput, "Workflows_JoinOutputs_SelectedInput");
                    AutomationProperties.SetAutomationId(earlier, "Workflows_JoinOutputs_MoveEarlier");
                    AutomationProperties.SetAutomationId(later, "Workflows_JoinOutputs_MoveLater");
                    var join = new Button { Content = T("Add blank step using the selected outputs",
                        "Aggiungi passaggio vuoto con gli output selezionati"), IsEnabled = false };
                    var insertJoin = new Button { Content = T("Insert blank step after the last selected source",
                        "Inserisci un passaggio vuoto dopo l’ultima sorgente selezionata"), IsEnabled = false };
                    AutomationProperties.SetAutomationId(insertJoin, "Workflows_JoinOutputs_InsertAfterSources");
                    AutomationProperties.SetAutomationId(next, "Workflows_JoinOutputs_Next");
                    AutomationProperties.SetAutomationId(append, "Workflows_JoinOutputs_AddInput");
                    AutomationProperties.SetAutomationId(removeSelected, "Workflows_JoinOutputs_RemoveSelected");
                    AutomationProperties.SetAutomationId(order, "Workflows_JoinOutputs_Order");
                    AutomationProperties.SetAutomationId(join, "Workflows_JoinOutputs_Apply");
                    var joinTarget = new ComboBox { Header = T("Later step to edit",
                        "Passaggio successivo da modificare"), IsEnabled = false };
                    var keepJoinedInputs = new CheckBox
                    {
                        Content = T("Keep existing inputs; append only missing selections",
                            "Mantieni gli input esistenti e aggiungi solo quelli mancanti")
                    };
                    AutomationProperties.SetAutomationId(keepJoinedInputs, "Workflows_JoinExisting_KeepInputs");
                    var reviewJoinedInputs = new Button { Content = T("Review input replacement", "Rivedi sostituzione input"), IsEnabled = false };
                    var joinedInputPreview = new TextBlock { TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
                    var applyJoinedInputs = new Button { Content = T("Replace reviewed inputs in draft", "Sostituisci gli input verificati nella bozza"), IsEnabled = false };
                    AutomationProperties.SetAutomationId(joinTarget, "Workflows_JoinExisting_Target");
                    AutomationProperties.SetAutomationId(reviewJoinedInputs, "Workflows_JoinExisting_Review");
                    AutomationProperties.SetAutomationId(joinedInputPreview, "Workflows_JoinExisting_Preview");
                    AutomationProperties.SetLiveSetting(joinedInputPreview, AutomationLiveSetting.Polite);
                    AutomationProperties.SetAutomationId(applyJoinedInputs, "Workflows_JoinExisting_Apply");
                    WorkflowStepEditor.ReviewedJoinedInputs? reviewedJoin = null;
                    long reviewedJoinEpoch = 0;
                    bool OwnsJoinEditor() => RangeVisitCurrent() && rendered == editorRender;
                    var joinEditor = new Expander
                    {
                        Header = T("Combine step outputs", "Combina gli output dei passaggi")
                    };

                    int? CurrentPickedInput() => next.SelectedItem is ComboBoxItem { Tag: int index } option
                        && next.Items.Contains(option) ? index : null;

                    (int Slot, int Index, WorkflowStepTemplate Card)? CurrentOrderSelection() =>
                        selectedInput.SelectedItem is ComboBoxItem { Tag: ValueTuple<int, int, WorkflowStepTemplate> choice } item
                        && selectedInput.Items.Contains(item) ? choice : null;

                    bool CanChangeJoinSelection() => OwnsJoinEditor() && joinEditor.IsExpanded;

                    int? CurrentJoinTarget() => joinTarget.SelectedItem is ComboBoxItem { Tag: int index } option
                        && joinTarget.Items.Contains(option) && index >= 0 && index < joinSources.Length
                        && index < steps.Count && ReferenceEquals(joinSources[index], steps[index]) ? index : null;

                    void ClearJoinedInputReview()
                    {
                        reviewedJoin = null;
                        applyJoinedInputs.IsEnabled = false;
                        joinedInputPreview.Text = string.Empty;
                        joinedInputPreview.Visibility = Visibility.Collapsed;
                        bool appendMissing = keepJoinedInputs.IsChecked == true;
                        reviewJoinedInputs.Content = appendMissing ? T("Review input merge", "Rivedi unione input")
                            : T("Review input replacement", "Rivedi sostituzione input");
                        applyJoinedInputs.Content = appendMissing
                            ? T("Append reviewed missing inputs to draft", "Aggiungi alla bozza gli input mancanti verificati")
                            : T("Replace reviewed inputs in draft", "Sostituisci gli input verificati nella bozza");
                        reviewJoinedInputs.IsEnabled = CanChangeJoinSelection() && CurrentJoinTarget() is not null;
                    }

                    void RefreshJoinTargets()
                    {
                        int? prior = CurrentJoinTarget();
                        joinTarget.Items.Clear();
                        if (ordered.Count >= 2)
                            for (int i = ordered.Max(source => source.Index) + 1; i < joinSources.Length; i++)
                            {
                                var option = new ComboBoxItem { Tag = i, Content = WorkflowStepEditor.StepLabel(joinSources[i], i, UiText.IsItalian) };
                                joinTarget.Items.Add(option);
                                if (prior == i) joinTarget.SelectedItem = option;
                            }
                        joinTarget.IsEnabled = joinTarget.Items.Count > 0;
                        ClearJoinedInputReview();
                    }

                    invalidateReviewedJoin = ClearJoinedInputReview;
                    joinTarget.SelectionChanged += (_, _) => ClearJoinedInputReview();
                    keepJoinedInputs.Checked += (_, _) => ClearJoinedInputReview();
                    keepJoinedInputs.Unchecked += (_, _) => ClearJoinedInputReview();
                    reviewJoinedInputs.Click += (_, _) =>
                    {
                        ClearJoinedInputReview();
                        if (!CanChangeJoinSelection() || CurrentJoinTarget() is not int target) return;
                        reviewedJoin = WorkflowStepEditor.ReviewJoinedInputs(steps, ordered, target, joinSources[target], UiText.IsItalian,
                            appendMissing: keepJoinedInputs.IsChecked == true);
                        reviewedJoinEpoch = reconnectDraftEpoch;
                        joinedInputPreview.Visibility = Visibility.Visible;
                        if (reviewedJoin is not { } exact)
                        {
                            joinedInputPreview.Text = T("No input change is available for this step in the current draft.",
                                "Non è disponibile una modifica degli input per questo passaggio nella bozza corrente.");
                            return;
                        }
                        string FormatInputs(IReadOnlyList<string> labels) => labels.Count == 0 ? T("None", "Nessuno")
                            : string.Join("\n", labels.Select((label, i) => $"{i + 1}. {label}"));
                        joinedInputPreview.Text = exact.TargetLabel + "\n"
                            + T("Current inputs (in order):", "Input correnti (in ordine):") + "\n" + FormatInputs(exact.Before) + "\n"
                            + (exact.AppendMissing
                                ? T("Merged inputs (existing first, then new):", "Input uniti (prima quelli esistenti, poi i nuovi):")
                                : T("Replacement inputs (in order):", "Input sostitutivi (in ordine):")) + "\n" + FormatInputs(exact.After)
                            + "\n" + T("Only this draft step changes. Nothing will be saved or run.",
                                "Cambia solo questo passaggio della bozza. Nulla verrà salvato o eseguito.");
                        applyJoinedInputs.IsEnabled = true;
                    };
                    applyJoinedInputs.Click += (_, _) =>
                    {
                        if (!CanChangeJoinSelection() || reviewedJoin is not { } exact
                            || CurrentJoinTarget() != exact.Consumer
                            || exact.AppendMissing != (keepJoinedInputs.IsChecked == true)) return;
                        var applied = exact.TryApply(steps, CanChangeJoinSelection(), reviewedJoinEpoch, reconnectDraftEpoch);
                        ClearJoinedInputReview();
                        if (applied is null)
                        {
                            error.Text = T("The draft changed. Review the inputs again; nothing was replaced.",
                                "La bozza è cambiata. Rivedi gli input: non è stato sostituito nulla.");
                            return;
                        }
                        lastJoinedInputChange = applied;
                        error.Text = exact.AppendMissing
                            ? T("Kept existing inputs and appended only the reviewed missing inputs. Nothing was saved or run.",
                                "Gli input esistenti sono stati mantenuti e sono stati aggiunti solo quelli mancanti verificati. Nulla è stato salvato o eseguito.")
                            : T("Replaced only the reviewed draft inputs. Nothing was saved or run.",
                                "Sono stati sostituiti solo gli input verificati della bozza. Nulla è stato salvato o eseguito.");
                        RenderSteps(applied.Consumer, focusGoal: true);
                    };

                    void RefreshOrderButtons()
                    {
                        var selection = OwnsJoinEditor() ? CurrentOrderSelection() : null;
                        removeSelected.IsEnabled = selection is not null;
                        earlier.IsEnabled = selection is { Slot: > 0 } previous && previous.Slot < ordered.Count;
                        later.IsEnabled = selection is { Slot: >= 0 } following && following.Slot + 1 < ordered.Count;
                    }

                    void RefreshJoin(int? preservePicker = null, int? preserveOrderInput = null)
                    {
                        if (!OwnsJoinEditor()) return;
                        var selectedIndexes = ordered.Select(source => source.Index).ToHashSet();
                        next.Items.Clear();
                        for (int i = 0; i < joinSources.Length; i++)
                        {
                            if (selectedIndexes.Contains(i)) continue;
                            var option = new ComboBoxItem
                            {
                                Tag = i, Content = WorkflowStepEditor.StepLabel(joinSources[i], i, UiText.IsItalian)
                            };
                            next.Items.Add(option);
                            if (preservePicker == i) next.SelectedItem = option;
                        }
                        append.IsEnabled = next.SelectedItem is ComboBoxItem;
                        join.IsEnabled = remaining >= 1 && ordered.Count >= 2;
                        insertJoin.IsEnabled = remaining >= 1 && ordered.Count >= 2 && ordered.Max(source => source.Index) < steps.Count - 1;
                        selectedInput.Items.Clear();
                        for (int i = 0; i < ordered.Count; i++)
                        {
                            var (index, card) = ordered[i];
                            var option = new ComboBoxItem
                            {
                                Tag = (i, index, card),
                                Content = $"{i + 1}. " + WorkflowStepEditor.StepLabel(card, index, UiText.IsItalian)
                            };
                            selectedInput.Items.Add(option);
                            if (preserveOrderInput == index) selectedInput.SelectedItem = option;
                        }
                        selectedInput.IsEnabled = ordered.Count > 0;
                        RefreshOrderButtons();
                        RefreshJoinTargets();
                        order.Text = ordered.Count == 0 ? T("No inputs selected", "Nessun input selezionato")
                            : string.Join("\n", ordered.Select((source, i) => $"{i + 1}. "
                                + WorkflowStepEditor.StepLabel(source.Card, source.Index, UiText.IsItalian)));
                    }
                    refreshJoinLabels = () => RefreshJoin(CurrentPickedInput(), CurrentOrderSelection()?.Index);
                    selectedInput.SelectionChanged += (_, _) => RefreshOrderButtons();
                    void MoveInput(int offset)
                    {
                        if (!CanChangeJoinSelection() || CurrentOrderSelection() is not { } selected
                            || !WorkflowStepEditor.TryMoveJoinOutput(steps, ordered, selected.Slot,
                                selected.Index, selected.Card, offset))
                            return;
                        RefreshJoin(CurrentPickedInput(), selected.Index);
                    }
                    earlier.Click += (_, _) => MoveInput(-1);
                    later.Click += (_, _) => MoveInput(1);
                    next.SelectionChanged += (_, _) => append.IsEnabled =
                        CanChangeJoinSelection() && CurrentPickedInput() is not null;
                    append.Click += (_, _) =>
                    {
                        if (!CanChangeJoinSelection() || next.SelectedItem is not ComboBoxItem { Tag: int index } option
                            || !next.Items.Contains(option) || index < 0 || index >= joinSources.Length
                            || index >= steps.Count || !ReferenceEquals(steps[index], joinSources[index])
                            || ordered.Any(source => source.Index == index)) return;
                        ordered.Add((index, joinSources[index]));
                        RefreshJoin(preserveOrderInput: index);
                    };
                    removeSelected.Click += (_, _) =>
                    {
                        if (!CanChangeJoinSelection() || CurrentOrderSelection() is not { } selected
                            || selected.Slot < 0 || selected.Slot >= ordered.Count
                            || ordered[selected.Slot].Index != selected.Index
                            || !ReferenceEquals(ordered[selected.Slot].Card, selected.Card)
                            || selected.Index < 0 || selected.Index >= steps.Count
                            || !ReferenceEquals(steps[selected.Index], selected.Card)) return;
                        ordered.RemoveAt(selected.Slot);
                        int? neighbor = ordered.Count == 0 ? null
                            : ordered[Math.Min(selected.Slot, ordered.Count - 1)].Index;
                        RefreshJoin(selected.Index, neighbor);
                    };
                    join.Click += (_, _) =>
                    {
                        if (!CanChangeJoinSelection() || ordered.Count < 2) return;
                        if (WorkflowStepEditor.JoinOutputsWithUndo(steps, ordered) is not { } joined)
                        {
                            error.Text = T("Review the selected steps again. Nothing was changed.",
                                "Rivedi i passaggi selezionati. Nessuna modifica effettuata.");
                            return;
                        }
                        lastFollowUp = joined;
                        error.Text = T("Added a blank step in the selected input order. Nothing was saved or run.",
                            "Aggiunto un passaggio vuoto nell’ordine degli input selezionato. Nulla è stato salvato o eseguito.");
                        RenderSteps(joined.Added.Position, focusGoal: true);
                    };
                    insertJoin.Click += (_, _) =>
                    {
                        if (!CanChangeJoinSelection() || ordered.Count < 2) return;
                        if (WorkflowStepEditor.InsertJoinAfterLastSourceWithUndo(steps, ordered) is not { } inserted)
                        {
                            error.Text = T("This insertion is no longer available. Nothing was changed.",
                                "Questo inserimento non è più disponibile. Nessuna modifica effettuata.");
                            return;
                        }
                        lastFollowUp = inserted;
                        error.Text = T("Inserted a blank step in the selected input order. Nothing was saved or run.",
                            "Inserito un passaggio vuoto nell’ordine degli input selezionato. Nulla è stato salvato o eseguito.");
                        RenderSteps(inserted.Added.Position, focusGoal: true);
                    };
                    joinEditor.Content = new StackPanel
                    {
                        Spacing = 6,
                        Children =
                        {
                            new TextBlock
                            {
                                Text = remaining >= 1
                                    ? T("Choose at least two inputs in order. Add a blank step, or review merging or replacing inputs of an existing later step.",
                                        "Scegli almeno due input in ordine. Aggiungi un passaggio vuoto o rivedi l’unione o la sostituzione degli input di un passaggio successivo.")
                                    : T("The draft is full. You can still review merging or replacing the inputs of an existing later step.",
                                        "La bozza è piena. Puoi ancora rivedere l’unione o la sostituzione degli input di un passaggio successivo."),
                                TextWrapping = TextWrapping.Wrap
                            },
                            next, append, order, selectedInput, earlier, later, removeSelected, join, insertJoin,
                            joinTarget, keepJoinedInputs, reviewJoinedInputs, joinedInputPreview, applyJoinedInputs
                        }
                    };
                    joinEditor.Expanding += (_, _) => refreshJoinLabels?.Invoke();
                    joinEditor.Collapsed += (_, _) => ClearJoinedInputReview();
                    rangeActions.Children.Add(joinEditor);
                }
                UpdateRangeUndo();

                Action? refreshDependencyImpact = null;
                for (int i = 0; i < steps.Count; i++)
                {
                    int index = i;
                    WorkflowStepTemplate step = steps[i];
                    var fields = new StackPanel { Spacing = 6 };
                    fields.Children.Add(new TextBlock
                    {
                        Text = T("Step ", "Passaggio ") + (i + 1),
                        FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
                    });
                    var stepName = new TextBox { Header = T("Step name", "Nome del passaggio"), Text = step.Name ?? string.Empty };
                    var goal = new TextBox
                    {
                        Header = T("Goal (use {{input}} for run input)", "Obiettivo (usa {{input}} per l’input di esecuzione)"),
                        Text = step.Goal ?? string.Empty, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MaxHeight = 120
                    };
                    AutomationProperties.SetAutomationId(stepName, "Workflows_StepName_" + i);
                    AutomationProperties.SetAutomationId(goal, "Workflows_StepGoal_" + i);
                    bool OwnsRenderedStep() => rendered == editorRender && index < steps.Count
                        && ReferenceEquals(steps[index], step);
                    void CheckInsertedDraft()
                    {
                        ObserveJoinedInputDraftEdit();
                        UpdateStarterUndo();
                        if (lastSplice?.Position == index) UpdateSpliceUndo();
                        if (lastDuplicate?.Position == index) UpdateDuplicateUndo();
                        if (lastFollowUp?.Added.Position == index) UpdateFollowUpUndo();
                        if (lastBlank?.Position == index) UpdateBlankUndo();
                        if (lastRangeCopy is { } range && index >= range.FirstCopy) UpdateRangeUndo();
                    }
                    stepName.TextChanged += (_, _) =>
                    {
                        if (!OwnsRenderedStep() || step.Name == stepName.Text) return;
                        step.Name = stepName.Text;
                        ClearDraftRoleReview();
                        CheckInsertedDraft();
                        RefreshDraftFinder();
                        refreshJoinLabels?.Invoke();
                    };
                    goal.TextChanged += (_, _) =>
                    {
                        if (!OwnsRenderedStep() || step.Goal == goal.Text) return;
                        step.Goal = goal.Text;
                        ClearDraftInputResult();
                        CheckInsertedDraft();
                    };
                    if (index == focusIndex && focusGoal)
                        goal.Loaded += (_, _) => goal.Focus(FocusState.Programmatic);

                    var role = new ComboBox { Header = T("Existing agent role", "Ruolo agente esistente") };
                    AutomationProperties.SetAutomationId(role, "Workflows_StepRole_" + i);
                    var defaultRole = new ComboBoxItem { Content = T("Default role", "Ruolo predefinito") };
                    role.Items.Add(defaultRole);
                    ComboBoxItem selectedRole = defaultRole;
                    foreach (string value in WorkflowStepEditor.EditableDraftRoles)
                    {
                        var option = new ComboBoxItem { Content = value, Tag = value };
                        role.Items.Add(option);
                        if (string.Equals(step.Role, value, StringComparison.Ordinal)) selectedRole = option;
                    }
                    // Existing workflows can contain other Core-supported roles. Preserve the exact value
                    // without offering additional roles to new steps or changing role authority.
                    if (selectedRole == defaultRole && !string.IsNullOrEmpty(step.Role))
                    {
                        selectedRole = new ComboBoxItem { Content = step.Role, Tag = step.Role };
                        role.Items.Add(selectedRole);
                    }
                    role.SelectedItem = selectedRole;
                    role.SelectionChanged += (_, _) =>
                    {
                        if (!OwnsRenderedStep() || role.SelectedItem is not ComboBoxItem selected) return;
                        string? selectedRoleName = selected.Tag as string;
                        if (step.Role == selectedRoleName) return;
                        step.Role = selectedRoleName;
                        ClearDraftRoleReview();
                        RefreshDraftFinder();
                        CheckInsertedDraft();
                    };
                    fields.Children.Add(stepName);
                    fields.Children.Add(goal);
                    var insertInput = new Button
                    {
                        Content = T("Insert run-input placeholder", "Inserisci segnaposto per l’input")
                    };
                    AutomationProperties.SetAutomationId(insertInput, "Workflows_InsertRunInput_" + i);
                    insertInput.Click += (_, _) =>
                    {
                        if (!StarterVisitCurrent() || !OwnsRenderedStep()) return;
                        int start = goal.SelectionStart;
                        int length = goal.SelectionLength;
                        if (!WorkflowStepEditor.CanInsertRunInput(goal.Text, start, length))
                        {
                            error.Text = T("The placeholder would exceed the goal limit or leave invalid text. Nothing changed.",
                                "Il segnaposto supererebbe il limite dell’obiettivo o lascerebbe testo non valido. Nessuna modifica.");
                            return;
                        }
                        // Use the ordinary TextBox edit path, including TextChanged and its draft ownership.
                        goal.SelectedText = WorkflowRunExpansion.InputPlaceholder;
                        goal.Focus(FocusState.Programmatic);
                        goal.Select(start + WorkflowRunExpansion.InputPlaceholder.Length, 0);
                        error.Text = string.Empty;
                    };
                    fields.Children.Add(insertInput);
                    var samplePreview = new Expander
                    {
                        Header = T("Preview this goal with sample input", "Prova questo obiettivo con un input di esempio")
                    };
                    AutomationProperties.SetAutomationId(samplePreview, "Workflows_DraftGoalSample_" + index);
                    samplePreview.Expanding += (_, _) =>
                    {
                        if (!StarterVisitCurrent() || !OwnsRenderedStep() || samplePreview.Content is not null) return;
                        var sample = new TextBox
                        {
                            Header = T("Sample input (not saved)", "Input di esempio (non salvato)"),
                            AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MaxHeight = 120,
                            MaxLength = WorkflowRunExpansion.MaximumInputCharacters
                        };
                        var result = new TextBox
                        {
                            Header = T("Expanded goal (preview only)", "Obiettivo espanso (solo anteprima)"),
                            AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MaxHeight = 150,
                            IsReadOnly = true, Visibility = Visibility.Collapsed
                        };
                        var count = new TextBlock { TextWrapping = TextWrapping.Wrap };
                        var check = new Button { Content = T("Show expansion", "Mostra espansione") };
                        AutomationProperties.SetAutomationId(sample, "Workflows_DraftGoalSampleInput_" + index);
                        AutomationProperties.SetAutomationId(result, "Workflows_DraftGoalSampleResult_" + index);
                        AutomationProperties.SetAutomationId(check, "Workflows_DraftGoalSampleShow_" + index);
                        AutomationProperties.SetLiveSetting(count, AutomationLiveSetting.Polite);
                        void ClearPreview()
                        {
                            result.Text = string.Empty;
                            result.Visibility = Visibility.Collapsed;
                            count.Text = string.Empty;
                        }
                        sample.TextChanged += (_, _) => ClearPreview();
                        goal.TextChanged += (_, _) => ClearPreview();
                        samplePreview.Collapsed += (_, _) =>
                        {
                            sample.Text = string.Empty;
                            ClearPreview();
                        };
                        check.Click += (_, _) =>
                        {
                            if (!StarterVisitCurrent() || !OwnsRenderedStep() || !samplePreview.IsExpanded) return;
                            ClearPreview();
                            if (WorkflowStepEditor.PreviewDraftGoal(goal.Text, sample.Text) is not { } expanded)
                            {
                                count.Text = T("Preview unavailable. Check that the goal is not empty and the text fits the expansion limits.",
                                    "Anteprima non disponibile. Controlla che l’obiettivo non sia vuoto e che il testo rispetti i limiti di espansione.");
                                return;
                            }
                            result.Text = expanded.Goal;
                            result.Visibility = Visibility.Visible;
                            count.Text = T($"Literal replacements: {expanded.Substitutions}. Nothing was saved or run.",
                                $"Sostituzioni letterali: {expanded.Substitutions}. Nulla è stato salvato o eseguito.");
                        };
                        samplePreview.Content = new StackPanel { Spacing = 6, Children = { sample, check, count, result } };
                    };
                    fields.Children.Add(samplePreview);
                    fields.Children.Add(role);

                    if (WorkflowStepEditor.MayNeedInputRepair(step.DependsOnStepIndexes, index))
                    {
                        var repairInputs = new Expander
                        {
                            Header = T("Review invalid or repeated inputs", "Rivedi input non validi o ripetuti")
                        };
                        AutomationProperties.SetAutomationId(repairInputs, "Workflows_ReviewInputRepair_" + index);
                        repairInputs.Expanding += (_, _) =>
                        {
                            if (!RangeVisitCurrent() || !OwnsRenderedStep()) return;
                            if (WorkflowStepEditor.ReviewDraftInputRepair(steps, index, step) is not { } repair)
                            {
                                repairInputs.Content = new TextBlock
                                {
                                    Text = T("These inputs cannot be repaired safely in this view. Saved history has not changed.",
                                        "Impossibile riparare in sicurezza questi input qui. La cronologia salvata non è cambiata."),
                                    TextWrapping = TextWrapping.Wrap
                                };
                                return;
                            }
                            long reviewedEpoch = reconnectDraftEpoch;
                            var reviewPanel = new StackPanel { Spacing = 4 };
                            reviewPanel.Children.Add(new TextBlock
                            {
                                Text = T("Remove only the entries below. Valid earlier inputs keep their order; no other step changes.",
                                    "Rimuovi solo le voci qui sotto. Gli input precedenti validi mantengono l’ordine; nessun altro passaggio cambia."),
                                TextWrapping = TextWrapping.Wrap
                            });
                            var entries = new TextBlock
                            {
                                Text = string.Join("\n", repair.Removed.Select(item =>
                                    T($"Entry {item.Position + 1} (stored index {item.StoredIndex}): ",
                                        $"Voce {item.Position + 1} (indice salvato {item.StoredIndex}): ")
                                    + (item.Duplicate ? T("repeated earlier input", "input precedente ripetuto")
                                        : T("does not point to an earlier step", "non indica un passaggio precedente")))),
                                TextWrapping = TextWrapping.Wrap
                            };
                            AutomationProperties.SetAutomationId(entries, "Workflows_InputRepairReview_" + index);
                            reviewPanel.Children.Add(entries);
                            var apply = new Button { Content = T("Remove reviewed entries in draft", "Rimuovi nella bozza le voci verificate") };
                            AutomationProperties.SetAutomationId(apply, "Workflows_ApplyInputRepair_" + index);
                            reviewPanel.Children.Add(apply);
                            apply.Click += (_, _) =>
                            {
                                if (!RangeVisitCurrent() || !OwnsRenderedStep() || !repairInputs.IsExpanded
                                    || !ReferenceEquals(repairInputs.Content, reviewPanel)) return;
                                if (reviewedEpoch != reconnectDraftEpoch || !repair.TryApply(steps))
                                {
                                    apply.IsEnabled = false;
                                    error.Text = T("The draft changed. Reopen the review to see current inputs. Nothing changed.",
                                        "La bozza è cambiata. Riapri la verifica per vedere gli input attuali. Nessuna modifica effettuata.");
                                    return;
                                }
                                ObserveJoinedInputDraftEdit();
                                error.Text = T("Reviewed entries removed from this draft. Nothing was saved or run.",
                                    "Voci verificate rimosse da questa bozza. Non è stato salvato né eseguito nulla.");
                                RenderSteps(index);
                            };
                            repairInputs.Content = reviewPanel;
                        };
                        fields.Children.Add(repairInputs);
                    }

                    if (i > 0)
                    {
                        var dependencyEditor = new Expander
                        {
                            Header = T("Depends on earlier steps", "Dipende da passaggi precedenti")
                        };
                        void PopulateDependencies()
                        {
                            // A 64-step workflow has more than 2,000 possible edges.
                            // Build only the options a user explicitly opens.
                            if (dependencyEditor.Content != null || rendered != editorRender || index >= steps.Count
                                || !ReferenceEquals(steps[index], step)) return;
                            var dependencies = new StackPanel { Spacing = 2 };
                            var order = new TextBlock { TextWrapping = TextWrapping.Wrap };
                            AutomationProperties.SetAutomationId(order, "Workflows_DependencyPriority_" + index);
                            AutomationProperties.SetLiveSetting(order, AutomationLiveSetting.Polite);
                            dependencies.Children.Add(order);
                            var undoInputRemoval = new Button
                            {
                                Content = T("Undo input removal", "Annulla rimozione input"),
                                Visibility = Visibility.Collapsed
                            };
                            AutomationProperties.SetAutomationId(undoInputRemoval, "Workflows_UndoInputRemoval_" + index);
                            inputRemovalActions[index] = undoInputRemoval;
                            dependencies.Children.Add(undoInputRemoval);
                            undoInputRemoval.Click += (_, _) =>
                            {
                                if (!RangeVisitCurrent() || !OwnsRenderedStep() || !dependencyEditor.IsExpanded
                                    || !inputRemovalActions.TryGetValue(index, out var currentAction)
                                    || !ReferenceEquals(currentAction, undoInputRemoval)
                                    || lastInputRemoval is not { } ticket || ticket.Consumer != index) return;
                                lastInputRemoval = null;
                                if (!ticket.TryUndo(steps))
                                {
                                    UpdateInputRemovalUndo();
                                    return;
                                }
                                ObserveJoinedInputDraftEdit();
                                error.Text = T("Input restored at its original priority in the draft.",
                                    "Input ripristinato alla priorità originale nella bozza.");
                                RenderSteps(index, focusDependency: ticket.Predecessor);
                            };
                            var replacement = new StackPanel { Spacing = 4, Visibility = Visibility.Collapsed };
                            var originalInput = new ComboBox
                            {
                                Header = T("Current input", "Input attuale")
                            };
                            var substituteInput = new ComboBox
                            {
                                Header = T("Replace with an earlier step", "Sostituisci con un passaggio precedente")
                            };
                            var replaceInput = new Button
                            {
                                Content = T("Replace input at the same priority", "Sostituisci l’input mantenendo la priorità"),
                                IsEnabled = false
                            };
                            AutomationProperties.SetAutomationId(originalInput, "Workflows_ReplaceOriginalInput_" + index);
                            AutomationProperties.SetAutomationId(substituteInput, "Workflows_ReplaceSubstituteInput_" + index);
                            AutomationProperties.SetAutomationId(replaceInput, "Workflows_ReplaceInput_" + index);
                            replacement.Children.Add(originalInput);
                            replacement.Children.Add(substituteInput);
                            replacement.Children.Add(replaceInput);

                            int[] reviewedInputs = Array.Empty<int>();
                            void RefreshReplacementReview()
                            {
                                reviewedInputs = step.DependsOnStepIndexes.ToArray();
                                originalInput.SelectedIndex = -1;
                                substituteInput.SelectedIndex = -1;
                                originalInput.Items.Clear();
                                substituteInput.Items.Clear();
                                for (int candidate = 0; candidate < index; candidate++)
                                {
                                    var item = new ComboBoxItem
                                    {
                                        Content = WorkflowStepEditor.StepLabel(steps[candidate], candidate, UiText.IsItalian),
                                        Tag = (candidate, steps[candidate])
                                    };
                                    (reviewedInputs.Contains(candidate) ? originalInput : substituteInput).Items.Add(item);
                                }
                                replacement.Visibility = originalInput.Items.Count > 0 && substituteInput.Items.Count > 0
                                    ? Visibility.Visible : Visibility.Collapsed;
                                replaceInput.IsEnabled = false;
                            }

                            void UpdateReplacementAction() =>
                                replaceInput.IsEnabled = originalInput.SelectedIndex >= 0 && substituteInput.SelectedIndex >= 0;
                            originalInput.SelectionChanged += (_, _) => UpdateReplacementAction();
                            substituteInput.SelectionChanged += (_, _) => UpdateReplacementAction();
                            replaceInput.Click += (_, _) =>
                            {
                                if (rendered != editorRender || index >= steps.Count
                                    || !ReferenceEquals(steps[index], step)
                                    || originalInput.SelectedItem is not ComboBoxItem { Tag: ValueTuple<int, WorkflowStepTemplate> oldInput }
                                    || substituteInput.SelectedItem is not ComboBoxItem { Tag: ValueTuple<int, WorkflowStepTemplate> newInput })
                                    return;
                                if (WorkflowStepEditor.TryReplaceDependencyWithUndo(steps, index, oldInput.Item1, newInput.Item1,
                                    step, oldInput.Item2, newInput.Item2, reviewedInputs) is not { } replaced)
                                {
                                    error.Text = T("The reviewed inputs changed. No dependency was changed.",
                                        "Gli input verificati sono cambiati. Nessuna dipendenza è stata modificata.");
                                    RefreshReplacementReview();
                                    return;
                                }
                                lastReplacement = replaced;
                                error.Text = T("Input replaced at the same priority in the draft.",
                                    "Input sostituito nella bozza mantenendo la priorità.");
                                RenderSteps(index, focusDependency: newInput.Item1);
                            };
                            dependencies.Children.Add(replacement);

                            var priorityActions = new List<(int Predecessor, Button First, Button Earlier, Button Later)>();
                            void UpdatePriorityActions()
                            {
                                UpdateStarterUndo();
                                UpdateSpliceUndo();
                                UpdateReplacementUndo();
                                UpdatePriorityUndo();
                                UpdateInputRemovalUndo();
                                UpdateDuplicateUndo();
                                UpdateFollowUpUndo();
                                UpdateBlankUndo();
                                if (lastRangeCopy is { } range && index >= range.FirstCopy) UpdateRangeUndo();
                                UpdateReconnectUndo();
                                UpdateRangeMoveUndo();
                                var selected = step.DependsOnStepIndexes;
                                if (!reviewedInputs.SequenceEqual(selected)) RefreshReplacementReview();
                                order.Visibility = selected.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
                                order.Text = selected.Count > 1
                                    ? T("Input priority (first to last): ", "Priorità degli input (dal primo all’ultimo): ")
                                      + string.Join(", ", selected.Select(position => (position + 1).ToString()))
                                    : string.Empty;
                                foreach (var (predecessorIndex, first, earlier, later) in priorityActions)
                                {
                                    int position = selected.IndexOf(predecessorIndex);
                                    SetAvailable(first, position > 0);
                                    SetAvailable(earlier, position > 0);
                                    SetAvailable(later, position >= 0 && position < selected.Count - 1);
                                }

                                refreshDependencyImpact?.Invoke();

                                static void SetAvailable(Button action, bool available)
                                {
                                    action.Visibility = available ? Visibility.Visible : Visibility.Collapsed;
                                    action.IsEnabled = available;
                                }
                            }
                            for (int j = 0; j < index; j++)
                            {
                                int dependency = j;
                                WorkflowStepTemplate predecessor = steps[j];
                                bool OwnsEdgeEditor() => rendered == editorRender && index < steps.Count
                                    && ReferenceEquals(steps[index], step) && ReferenceEquals(steps[dependency], predecessor);
                                var check = new CheckBox
                                {
                                    Content = T("Step ", "Passaggio ") + (j + 1),
                                    IsChecked = step.DependsOnStepIndexes.Contains(j)
                                };
                                AutomationProperties.SetAutomationId(check, "Workflows_StepDependency_" + index + "_" + j);
                                if (index == focusIndex && j == focusDependency)
                                    check.Loaded += (_, _) =>
                                    {
                                        check.StartBringIntoView();
                                        check.Focus(FocusState.Programmatic);
                                    };
                                var splice = new Button
                                {
                                    Content = new TextBlock
                                    {
                                        Text = T("Insert an intermediate step after step ", "Inserisci un passaggio intermedio dopo il passaggio ") + (dependency + 1),
                                        TextWrapping = TextWrapping.Wrap
                                    },
                                    Visibility = check.IsChecked == true && steps.Count < WorkflowStepEditor.MaximumSteps
                                        ? Visibility.Visible : Visibility.Collapsed
                                };
                                AutomationProperties.SetAutomationId(splice, "Workflows_InsertBetween_" + dependency + "_" + index);
                                AutomationProperties.SetName(splice, T("Insert a step between ", "Inserisci un passaggio tra ")
                                    + (dependency + 1) + T(" and ", " e ") + (index + 1));
                                var prioritize = new Button
                                {
                                    Content = T("Use step ", "Usa il passaggio ") + (dependency + 1)
                                        + T(" first", " per primo")
                                };
                                AutomationProperties.SetAutomationId(prioritize, "Workflows_PrioritizeDependency_" + index + "_" + dependency);
                                Button CreateInputPriorityButton(string name, string label)
                                {
                                    var button = new Button { Content = label };
                                    AutomationProperties.SetAutomationId(button,
                                        "Workflows_" + name + "_" + index + "_" + dependency);
                                    AutomationProperties.SetName(button, label);
                                    return button;
                                }

                                var earlier = CreateInputPriorityButton("MoveInputEarlier",
                                    T("Move input from step ", "Sposta l’input del passaggio ") + (dependency + 1)
                                    + T(" earlier", " prima"));
                                var later = CreateInputPriorityButton("MoveInputLater",
                                    T("Move input from step ", "Sposta l’input del passaggio ") + (dependency + 1)
                                    + T(" later", " dopo"));
                                priorityActions.Add((dependency, prioritize, earlier, later));
                                prioritize.Click += (_, _) =>
                                {
                                    if (!OwnsEdgeEditor() || WorkflowStepEditor.ChangeDependencyPriorityWithUndo(
                                        steps, index, dependency, 0, step, predecessor) is not { } ticket) return;
                                    lastPriorityChange = ticket;
                                    ObserveJoinedInputDraftEdit();
                                    UpdatePriorityActions();
                                    check.Focus(FocusState.Programmatic);
                                };
                                void MoveInputPriority(int direction)
                                {
                                    if (!OwnsEdgeEditor() || WorkflowStepEditor.ChangeDependencyPriorityWithUndo(
                                        steps, index, dependency, direction, step, predecessor) is not { } ticket) return;
                                    lastPriorityChange = ticket;
                                    ObserveJoinedInputDraftEdit();
                                    UpdatePriorityActions();
                                    Button action = direction < 0 ? earlier : later;
                                    Control target = action.IsEnabled ? action : check;
                                    target.Focus(FocusState.Programmatic);
                                }

                                earlier.Click += (_, _) => MoveInputPriority(-1);
                                later.Click += (_, _) => MoveInputPriority(1);
                                check.Checked += (_, _) =>
                                {
                                    if (!OwnsEdgeEditor()) return;
                                    if (!step.DependsOnStepIndexes.Contains(dependency))
                                    {
                                        step.DependsOnStepIndexes.Add(dependency);
                                        ClearDraftDependencyReview();
                                        ClearDraftInputResult();
                                        ObserveJoinedInputDraftEdit();
                                    }
                                    if (steps.Count < WorkflowStepEditor.MaximumSteps) splice.Visibility = Visibility.Visible;
                                    UpdatePriorityActions();
                                };
                                check.Unchecked += (_, _) =>
                                {
                                    if (!RangeVisitCurrent() || !OwnsEdgeEditor()) return;
                                    if (WorkflowStepEditor.TryRemoveDependency(steps, index, dependency, step, predecessor, out var removed))
                                    {
                                        lastInputRemoval = removed;
                                        ObserveJoinedInputDraftEdit();
                                        ClearDraftDependencyReview();
                                        ClearDraftInputResult();
                                    }
                                    splice.Visibility = Visibility.Collapsed;
                                    UpdatePriorityActions();
                                };
                                splice.Click += (_, _) =>
                                {
                                    if (!OwnsEdgeEditor() || check.IsChecked != true || splice.Visibility != Visibility.Visible) return;
                                    if (WorkflowStepEditor.TryInsertBetweenWithUndo(steps, index, dependency, step, predecessor) is not { } inserted)
                                    {
                                        error.Text = T("The dependency could not be changed. No steps were added.",
                                            "Impossibile modificare la dipendenza. Nessun passaggio aggiunto.");
                                        return;
                                    }
                                    lastSplice = inserted;
                                    error.Text = T("Intermediate step inserted in the draft. Give it a goal before saving.",
                                        "Passaggio intermedio inserito nella bozza. Aggiungi un obiettivo prima di salvare.");
                                    RenderSteps(index, focusGoal: true);
                                };
                                dependencies.Children.Add(check);
                                dependencies.Children.Add(splice);
                                dependencies.Children.Add(prioritize);
                                dependencies.Children.Add(earlier);
                                dependencies.Children.Add(later);
                            }
                            UpdatePriorityActions();
                            dependencyEditor.Content = dependencies;
                        }
                        dependencyEditor.Expanding += (_, _) => PopulateDependencies();
                        if (index == focusIndex && focusDependency >= 0)
                        {
                            PopulateDependencies();
                            dependencyEditor.IsExpanded = true;
                        }
                        fields.Children.Add(dependencyEditor);
                    }

                    void MoveStep(int target, bool direct = false)
                    {
                        if (index >= steps.Count || !ReferenceEquals(steps[index], step) || target == index) return;
                        if (WorkflowStepEditor.MoveWithUndo(steps, index, target, direct) is not { } moved)
                        {
                            error.Text = T("That move would put a step before one it depends on. No steps were changed.",
                                "Lo spostamento metterebbe un passaggio prima di una sua dipendenza. Nessun passaggio è stato modificato.");
                            return;
                        }
                        lastMove = moved;
                        lastRemoval = null;
                        error.Text = T("Step moved to position ", "Passaggio spostato in posizione ") + (target + 1) + ".";
                        RenderSteps(target, target - index, focusPosition: direct);
                    }

                    var moveUp = new Button { Content = T("Move up", "Sposta su"), IsEnabled = i > 0 };
                    var moveDown = new Button { Content = T("Move down", "Sposta giù"), IsEnabled = i + 1 < steps.Count };
                    AutomationProperties.SetAutomationId(moveUp, "Workflows_MoveStepUp_" + i);
                    AutomationProperties.SetAutomationId(moveDown, "Workflows_MoveStepDown_" + i);
                    AutomationProperties.SetName(moveUp, T("Move step up: ", "Sposta su il passaggio ") + (i + 1));
                    AutomationProperties.SetName(moveDown, T("Move step down: ", "Sposta giù il passaggio ") + (i + 1));
                    moveUp.Click += (_, _) => MoveStep(index - 1);
                    moveDown.Click += (_, _) => MoveStep(index + 1);
                    var moveActions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
                    moveActions.Children.Add(moveUp);
                    moveActions.Children.Add(moveDown);
                    fields.Children.Add(moveActions);
                    if (index == focusIndex && !focusPosition && !focusGoal && focusDependency < 0)
                    {
                        Button preferred = focusDirection < 0 ? moveUp : moveDown;
                        Button fallback = focusDirection < 0 ? moveDown : moveUp;
                        Button focus = preferred.IsEnabled ? preferred : fallback;
                        focus.Loaded += (_, _) => focus.Focus(FocusState.Programmatic);
                    }

                    // Keep normal one-step keyboard actions compact. Open the numeric
                    // chooser only when a user wants to jump across several cards.
                    if (steps.Count > 2)
                    {
                        var directMove = new Expander { Header = T("Move to position", "Sposta in posizione") };
                        AutomationProperties.SetAutomationId(directMove, "Workflows_MoveStepPosition_" + i);
                        var position = new TextBox
                        {
                            Header = T("Destination (1–", "Destinazione (1–") + steps.Count + ")",
                            MaxLength = 16,
                            Text = (index + 1).ToString(System.Globalization.CultureInfo.InvariantCulture)
                        };
                        AutomationProperties.SetAutomationId(position, "Workflows_StepDestination_" + i);
                        var jump = new Button { Content = T("Move step here", "Sposta qui il passaggio") };
                        AutomationProperties.SetAutomationId(jump, "Workflows_ConfirmStepDestination_" + i);
                        AutomationProperties.SetName(jump, T("Move step ", "Sposta il passaggio ") + (i + 1)
                            + T(" to the destination", " nella destinazione"));
                        jump.Click += (_, _) =>
                        {
                            if (!int.TryParse(position.Text.Trim(), System.Globalization.NumberStyles.None,
                                System.Globalization.CultureInfo.InvariantCulture, out int destination)
                                || destination < 1 || destination > steps.Count)
                            {
                                error.Text = T("Enter a whole position from 1 to ", "Inserisci una posizione intera da 1 a ")
                                    + steps.Count + ".";
                                return;
                            }
                            if (destination == index + 1)
                            {
                                error.Text = T("The step is already at that position.", "Il passaggio è già in quella posizione.");
                                return;
                            }
                            MoveStep(destination - 1, direct: true);
                        };
                        var destinationControls = new StackPanel { Spacing = 6 };
                        destinationControls.Children.Add(position);
                        destinationControls.Children.Add(jump);
                        directMove.Content = destinationControls;
                        directMove.IsExpanded = index == focusIndex && focusPosition;
                        if (directMove.IsExpanded)
                            directMove.Loaded += (_, _) => position.Focus(FocusState.Programmatic);
                        fields.Children.Add(directMove);
                    }

                    var insert = new Button
                    {
                        Content = T("Insert blank step before", "Inserisci un passaggio vuoto prima"),
                        IsEnabled = steps.Count < WorkflowStepEditor.MaximumSteps
                    };
                    AutomationProperties.SetAutomationId(insert, "Workflows_InsertBlankStep_" + i);
                    AutomationProperties.SetName(insert, T("Insert blank step before step ", "Inserisci un passaggio vuoto prima del passaggio ") + (i + 1));
                    insert.Click += (_, _) =>
                    {
                        if (!OwnsRenderedStep() || !insert.IsLoaded) return;
                        InsertBlankAt(index);
                    };
                    fields.Children.Add(insert);

                    var duplicate = new Button
                    {
                        Content = T("Duplicate step", "Duplica passaggio"),
                        IsEnabled = steps.Count < WorkflowStepEditor.MaximumSteps
                    };
                    AutomationProperties.SetAutomationId(duplicate, "Workflows_DuplicateStep_" + i);
                    AutomationProperties.SetName(duplicate, T("Duplicate step ", "Duplica il passaggio ") + (i + 1));
                    void DuplicateDraftStep(bool atEnd)
                    {
                        if (rendered != editorRender || index >= steps.Count || !ReferenceEquals(steps[index], step)) return;
                        var copy = atEnd ? WorkflowStepEditor.DuplicateAtEndWithUndo(steps, index)
                            : WorkflowStepEditor.DuplicateWithUndo(steps, index);
                        if (copy is not { } ticket)
                        {
                            error.Text = T("Cannot duplicate this step. Check the dependencies and the 64-step limit. No steps were changed.",
                                "Impossibile duplicare il passaggio. Controlla le dipendenze e il limite di 64 passaggi. Nessun passaggio è stato modificato.");
                            return;
                        }
                        lastDuplicate = ticket;
                        error.Text = T("Step duplicated at position ", "Passaggio duplicato in posizione ") + (ticket.Position + 1) + ".";
                        RenderSteps(ticket.Position, focusGoal: true);
                    }
                    duplicate.Click += (_, _) => DuplicateDraftStep(atEnd: false);
                    fields.Children.Add(duplicate);
                    if (index < steps.Count - 1 && steps.Count < WorkflowStepEditor.MaximumSteps)
                    {
                        var appendCopy = new Button { Content = T("Duplicate at end", "Duplica in fondo") };
                        AutomationProperties.SetAutomationId(appendCopy, "Workflows_DuplicateStepAtEnd_" + index);
                        AutomationProperties.SetName(appendCopy, T("Duplicate at end: ", "Duplica in fondo: ")
                            + WorkflowStepEditor.StepLabel(step, index, T("en", "it") == "it"));
                        AutomationProperties.SetHelpText(appendCopy, T(
                            "Adds an independent copy with the same ordered inputs. Existing steps keep using the original.",
                            "Aggiunge una copia indipendente con gli stessi input nello stesso ordine. I passaggi esistenti continuano a usare l’originale."));
                        appendCopy.Click += (_, _) => DuplicateDraftStep(atEnd: true);
                        fields.Children.Add(appendCopy);
                    }

                    var followUp = new Button
                    {
                        Content = T("Add follow-up using this step", "Aggiungi passaggio a valle"),
                        IsEnabled = steps.Count < WorkflowStepEditor.MaximumSteps
                    };
                    AutomationProperties.SetAutomationId(followUp, "Workflows_AppendDependentStep_" + index);
                    AutomationProperties.SetHelpText(followUp, T(
                        "Adds a blank step at the end with this step as its only input. Existing inputs stay unchanged.",
                        "Aggiunge in fondo un passaggio vuoto con questo passaggio come unico input. Gli input esistenti non cambiano."));
                    void AddDraftFollowUp(bool immediatelyAfter)
                    {
                        if (!ReconnectVisitCurrent() || rendered != editorRender
                            || index >= steps.Count || !ReferenceEquals(steps[index], step)) return;
                        if (WorkflowStepEditor.AddFollowUpWithUndo(steps, index, step, immediatelyAfter) is not { } inserted)
                        {
                            error.Text = T("Cannot add a follow-up. Check the dependencies and the 64-step limit. No steps were changed.",
                                "Impossibile aggiungere il passaggio. Controlla le dipendenze e il limite di 64 passaggi. Nessun passaggio è stato modificato.");
                            return;
                        }
                        lastFollowUp = inserted;
                        error.Text = T("A blank follow-up was added to the draft. Enter its goal before saving.",
                            "Aggiunto un passaggio vuoto a valle nella bozza. Inserisci l’obiettivo prima di salvare.");
                        RenderSteps(inserted.Added.Position, focusGoal: true);
                    }
                    followUp.Click += (_, _) => AddDraftFollowUp(immediatelyAfter: false);
                    fields.Children.Add(followUp);

                    if (index < steps.Count - 1 && steps.Count < WorkflowStepEditor.MaximumSteps)
                    {
                        var insertFollowUp = new Button
                        {
                            Content = T("Insert follow-up directly after", "Inserisci un passaggio a valle subito dopo")
                        };
                        AutomationProperties.SetAutomationId(insertFollowUp, "Workflows_InsertNextDependentStep_" + index);
                        AutomationProperties.SetHelpText(insertFollowUp, T(
                            "Inserts a blank step with this step as its only input. Existing steps keep the same inputs in the same order.",
                            "Inserisce un passaggio vuoto con questo passaggio come unico input. I passaggi esistenti mantengono gli stessi input nello stesso ordine."));
                        insertFollowUp.Click += (_, _) => AddDraftFollowUp(immediatelyAfter: true);
                        fields.Children.Add(insertFollowUp);
                    }

                    var inspectImpact = new Button
                    {
                        Content = T("Inspect connected steps", "Controlla i passaggi collegati")
                    };
                    var impact = new TextBlock { TextWrapping = TextWrapping.Wrap };
                    var connectedChoice = new ComboBox
                    {
                        Header = T("Connected draft step", "Passaggio collegato della bozza")
                    };
                    var connectedGo = new Button
                    {
                        Content = T("Go to selected connected step", "Vai al passaggio collegato selezionato"), IsEnabled = false
                    };
                    var connectedActions = new StackPanel
                    {
                        Spacing = 6, Visibility = Visibility.Collapsed, Children = { connectedChoice, connectedGo }
                    };
                    var connectedPanel = new StackPanel
                    {
                        Spacing = 4, Visibility = Visibility.Collapsed, Children = { impact, connectedActions }
                    };
                    AutomationProperties.SetAutomationId(inspectImpact, "Workflows_InspectDownstream_" + index);
                    AutomationProperties.SetName(inspectImpact, T("Inspect connections of step ", "Controlla i collegamenti del passaggio ") + (index + 1));
                    AutomationProperties.SetAutomationId(impact, "Workflows_DownstreamImpact_" + index);
                    AutomationProperties.SetLiveSetting(impact, AutomationLiveSetting.Polite);
                    AutomationProperties.SetAutomationId(connectedChoice, "Workflows_ConnectedStep_Choice_" + index);
                    AutomationProperties.SetAutomationId(connectedGo, "Workflows_ConnectedStep_Go_" + index);

                    WorkflowStepEditor.DraftConnectionReview? connectionReview = null;
                    bool OwnsConnectionReview() => RangeVisitCurrent() && OwnsRenderedStep() && inspectImpact.IsLoaded;
                    void ResetConnectedChoices()
                    {
                        connectionReview = null;
                        connectedChoice.SelectedIndex = -1;
                        connectedChoice.Items.Clear();
                        connectedGo.IsEnabled = false;
                        connectedActions.Visibility = Visibility.Collapsed;
                    }
                    void RetireImpact()
                    {
                        ResetConnectedChoices();
                        impact.Text = string.Empty;
                        connectedPanel.Visibility = Visibility.Collapsed;
                    }
                    void RefreshImpact()
                    {
                        if (!OwnsConnectionReview() || connectedPanel.Visibility != Visibility.Visible) return;
                        if (connectionReview?.Matches(steps) == true) return;
                        ResetConnectedChoices();
                        connectionReview = WorkflowStepEditor.CaptureDraftConnections(steps, index, step);
                        string FormatPositions(IReadOnlyList<int> positions) => positions.Count == 0
                            ? T("none", "nessuno")
                            : string.Join(", ", positions.Select(position => (position + 1).ToString()));
                        if (connectionReview is not { } review)
                        {
                            impact.Text = T("Step connections are unavailable for this draft graph.",
                                "I collegamenti tra passaggi non sono disponibili per questa bozza.");
                            return;
                        }
                        impact.Text = T("Direct inputs (input order): ", "Input diretti (ordine di ingresso): ") + FormatPositions(review.Prerequisites.Direct)
                            + Environment.NewLine
                            + T("Indirect prerequisites only: ", "Solo prerequisiti indiretti: ") + FormatPositions(review.Prerequisites.IndirectOnly)
                            + Environment.NewLine
                            + T("Directly dependent steps: ", "Passaggi con dipendenza diretta: ") + FormatPositions(review.Consumers.Direct)
                            + Environment.NewLine
                            + T("Indirectly dependent only: ", "Solo dipendenza indiretta: ") + FormatPositions(review.Consumers.IndirectOnly);
                        foreach (var choice in review.Choices)
                        {
                            string kind = choice.Kind switch
                            {
                                WorkflowStepEditor.DraftConnectionKind.DirectInput => T("Direct input", "Input diretto"),
                                WorkflowStepEditor.DraftConnectionKind.IndirectInput => T("Indirect input", "Input indiretto"),
                                WorkflowStepEditor.DraftConnectionKind.DirectConsumer => T("Direct consumer", "Utilizzo diretto"),
                                _ => T("Indirect consumer", "Utilizzo indiretto")
                            };
                            connectedChoice.Items.Add(new ComboBoxItem
                            {
                                Content = kind + " · " + T("Step ", "Passaggio ") + (choice.Index + 1),
                                Tag = choice
                            });
                        }
                        connectedActions.Visibility = review.Choices.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
                    }
                    inspectImpact.Click += (_, _) =>
                    {
                        if (!OwnsConnectionReview()) return;
                        ClearConnectionReview();
                        retireConnectionReview = RetireImpact;
                        refreshDependencyImpact = RefreshImpact;
                        connectedPanel.Visibility = Visibility.Visible;
                        RefreshImpact();
                    };
                    connectedChoice.SelectionChanged += (_, _) =>
                        connectedGo.IsEnabled = connectedChoice.SelectedItem is ComboBoxItem;
                    connectedGo.Click += (_, _) =>
                    {
                        if (!OwnsConnectionReview() || !connectedGo.IsLoaded || connectedPanel.Visibility != Visibility.Visible
                            || connectedChoice.SelectedItem is not ComboBoxItem { Tag: WorkflowStepEditor.DraftConnectionChoice choice } selected
                            || !connectedChoice.Items.Contains(selected)
                            || connectionReview?.CanNavigate(steps, choice) != true
                            || choice.Index >= draftTargets.Count)
                            return;
                        var target = draftTargets[choice.Index];
                        if (!ReferenceEquals(target.Step, choice.Step) || !cards.Children.Contains(target.Card)
                            || !target.NameBox.IsLoaded || !target.Card.Children.Contains(target.NameBox)) return;
                        target.NameBox.StartBringIntoView();
                        target.NameBox.Focus(FocusState.Programmatic);
                    };
                    fields.Children.Add(inspectImpact);
                    fields.Children.Add(connectedPanel);

                    var remove = new Button { Content = T("Remove step", "Rimuovi passaggio"), IsEnabled = steps.Count > 1 };
                    AutomationProperties.SetAutomationId(remove, "Workflows_RemoveStep_" + i);
                    var dependents = new StackPanel { Spacing = 4 };
                    bool OwnsRemovalRow() => RangeVisitCurrent() && remove.IsLoaded && rendered == editorRender
                        && index < steps.Count && ReferenceEquals(steps[index], step);
                    remove.Click += (_, _) =>
                    {
                        if (!OwnsRemovalRow()) return;
                        dependents.Children.Clear();
                        if (WorkflowStepEditor.RemoveWithUndo(steps, index) is not { } removed)
                        {
                            int[] blockedBy = WorkflowStepEditor.DirectDependentIndexes(steps, index)
                                .Where(consumer => consumer > index).ToArray();
                            error.Text = blockedBy.Length == 0
                                ? T("This step could not be removed from the current draft. No steps were changed.",
                                    "Impossibile rimuovere il passaggio dalla bozza corrente. Nessun passaggio è stato modificato.")
                                : T("This step can’t be removed while other steps depend on it. No steps were changed.",
                                    "Questo passaggio non può essere rimosso finché altri passaggi ne dipendono. Nessun passaggio è stato modificato.");
                            foreach (int consumer in blockedBy)
                            {
                                WorkflowStepTemplate expected = steps[consumer];
                                string editLabel = T("Edit dependency in ", "Modifica la dipendenza in ")
                                    + T(WorkflowStepEditor.StepLabel(expected, consumer, italian: false),
                                        WorkflowStepEditor.StepLabel(expected, consumer, italian: true));
                                var editDependency = new Button
                                {
                                    Content = new TextBlock
                                    {
                                        Text = editLabel,
                                        TextWrapping = TextWrapping.Wrap
                                    }
                                };
                                AutomationProperties.SetName(editDependency, editLabel);
                                AutomationProperties.SetAutomationId(editDependency,
                                    "Workflows_EditBlockingDependency_" + index + "_" + consumer);
                                editDependency.Click += (_, _) =>
                                {
                                    if (!OwnsRemovalRow() || !editDependency.IsLoaded
                                        || !dependents.Children.Contains(editDependency)) return;
                                    if (consumer >= steps.Count
                                        || !ReferenceEquals(steps[consumer], expected)
                                        || expected.DependsOnStepIndexes?.Contains(index) != true)
                                    {
                                        dependents.Children.Remove(editDependency);
                                        error.Text = T("That dependency has changed. Check the step again.",
                                            "Quella dipendenza è cambiata. Controlla di nuovo il passaggio.");
                                        return;
                                    }
                                    error.Text = T("Review this dependency before removing the step. No dependency was changed.",
                                        "Controlla questa dipendenza prima di rimuovere il passaggio. Nessuna dipendenza è stata modificata.");
                                    RenderSteps(consumer, focusDependency: index);
                                };
                                dependents.Children.Add(editDependency);
                            }
                            var review = WorkflowStepEditor.ReviewReconnectRemoval(steps, index, step, UiText.IsItalian);
                            if (review is not null)
                            {
                                var reviewPanel = new StackPanel { Spacing = 6 };
                                var openReview = new Button
                                {
                                    Content = T("Review removal and reconnection", "Rivedi rimozione e riconnessione")
                                };
                                AutomationProperties.SetAutomationId(openReview, "Workflows_ReviewReconnectRemoval_" + index);
                                bool OwnsReview() => ReconnectVisitCurrent() && rendered == editorRender && index < steps.Count
                                    && ReferenceEquals(steps[index], step) && dependents.Children.Contains(reviewPanel);
                                openReview.Click += (_, _) =>
                                {
                                    if (!OwnsReview()) return;
                                    var exact = WorkflowStepEditor.ReviewReconnectRemoval(steps, index, step, UiText.IsItalian);
                                    if (exact is null)
                                    {
                                        error.Text = T("This draft cannot be reconnected safely. No steps were changed.",
                                            "Questa bozza non può essere riconnessa in sicurezza. Nessun passaggio è stato modificato.");
                                        return;
                                    }
                                    long reviewedEpoch = reconnectDraftEpoch;
                                    reviewPanel.Children.Clear();
                                    var preview = new TextBlock
                                    {
                                        Text = T($"Remove {exact.RemovedLabel}. Use {exact.SourceLabel} in the same input slot for each listed consumer.",
                                            $"Rimuovi {exact.RemovedLabel}. Usa {exact.SourceLabel} nella stessa posizione di input per ogni passaggio elencato."),
                                        TextWrapping = TextWrapping.Wrap
                                    };
                                    AutomationProperties.SetAutomationId(preview, "Workflows_ReconnectRemovalPreview_" + index);
                                    reviewPanel.Children.Add(preview);
                                    foreach (var consumer in exact.Consumers)
                                        reviewPanel.Children.Add(new TextBlock
                                        {
                                            Text = T($"{consumer.Label} becomes step {consumer.Position}: input {consumer.InputOrdinal + 1} stays in the same position.",
                                                $"{consumer.Label} diventa il passaggio {consumer.Position}: l’input {consumer.InputOrdinal + 1} resta nella stessa posizione."),
                                            TextWrapping = TextWrapping.Wrap
                                        });
                                    var confirm = new Button { Content = T("Remove and reconnect in draft", "Rimuovi e riconnetti nella bozza") };
                                    var cancel = new Button { Content = T("Cancel reconnection", "Annulla riconnessione") };
                                    AutomationProperties.SetAutomationId(confirm, "Workflows_ConfirmReconnectRemoval_" + index);
                                    confirm.Click += (_, _) =>
                                    {
                                        if (!OwnsReview() || !reviewPanel.Children.Contains(confirm)) return;
                                        if (reviewedEpoch != reconnectDraftEpoch || exact.TryApply(steps) is not { } ticket)
                                        {
                                            reviewPanel.Children.Clear();
                                            reviewPanel.Children.Add(openReview);
                                            openReview.Focus(FocusState.Programmatic);
                                            error.Text = T("The reviewed draft changed. Nothing was removed or reconnected.",
                                                "La bozza esaminata è cambiata. Nessun passaggio è stato rimosso o riconnesso.");
                                            return;
                                        }
                                        lastReconnection = ticket;
                                        error.Text = T("Step removed and its inputs reconnected in the draft. Nothing was saved or run.",
                                            "Passaggio rimosso e input riconnessi nella bozza. Non è stato salvato né eseguito nulla.");
                                        RenderSteps(Math.Min(index, steps.Count - 1), focusGoal: true);
                                    };
                                    cancel.Click += (_, _) =>
                                    {
                                        if (!OwnsReview() || !reviewPanel.Children.Contains(cancel)) return;
                                        reviewPanel.Children.Clear();
                                        reviewPanel.Children.Add(openReview);
                                        openReview.Focus(FocusState.Programmatic);
                                    };
                                    reviewPanel.Children.Add(confirm);
                                    reviewPanel.Children.Add(cancel);
                                    confirm.Focus(FocusState.Programmatic);
                                };
                                reviewPanel.Children.Add(openReview);
                                dependents.Children.Add(reviewPanel);
                            }
                            if (dependents.Children.Count > 0 && dependents.Children[0] is Button first)
                                first.Focus(FocusState.Programmatic);
                            return;
                        }
                        lastRemoval = removed;
                        error.Text = T("Step removed from the draft. You can undo it before the next change to the card order.",
                            "Passaggio rimosso dalla bozza. Puoi ripristinarlo prima della prossima modifica all’ordine dei passaggi.");
                        RenderSteps();
                    };
                    fields.Children.Add(remove);
                    fields.Children.Add(dependents);
                    cards.Children.Add(fields);
                    draftTargets.Add((step, fields, stepName));
                }
                RefreshDraftFinder();
            }

            void InsertBlankAt(int position)
            {
                if (!RangeVisitCurrent()) return;
                if (WorkflowStepEditor.InsertBlankWithUndo(steps, position) is not { } inserted)
                {
                    error.Text = T("Cannot insert a step. Check the dependencies and the 64-step limit. No steps were changed.",
                        "Impossibile inserire un passaggio. Controlla le dipendenze e il limite di 64 passaggi. Nessun passaggio è stato modificato.");
                    return;
                }
                lastBlank = inserted;
                error.Text = string.Empty;
                RenderSteps(position, focusGoal: true);
            }

            add.Click += (_, _) =>
            {
                if (add.IsLoaded) InsertBlankAt(steps.Count);
            };
            undoBlank.Click += (_, _) =>
            {
                if (!RangeVisitCurrent() || !undoBlank.IsLoaded || lastBlank is not { } ticket) return;
                lastBlank = null;
                if (!ticket.TryUndo(steps))
                {
                    UpdateBlankUndo();
                    error.Text = T("The blank step changed or is now used. Nothing was removed.",
                        "Il passaggio vuoto è cambiato o è in uso. Non è stato rimosso nulla.");
                    return;
                }
                error.Text = T("Blank step removed from the draft. Other edits were kept.",
                    "Passaggio vuoto rimosso dalla bozza. Le altre modifiche sono rimaste.");
                RenderSteps(Math.Min(ticket.Position, steps.Count - 1), focusGoal: true);
            };
            undoRangeCopy.Click += (_, _) =>
            {
                if (!RangeVisitCurrent() || !undoRangeCopy.IsLoaded || lastRangeCopy is not { } ticket) return;
                lastRangeCopy = null;
                if (!ticket.TryUndo(steps))
                {
                    UpdateRangeUndo();
                    error.Text = T("The copied range changed. Nothing was removed.",
                        "L’intervallo copiato è cambiato. Non è stato rimosso nulla.");
                    return;
                }
                error.Text = T("The copied range was removed from this draft.",
                    "L’intervallo copiato è stato rimosso dalla bozza.");
                RenderSteps();
            };
            undoReconnect.Click += (_, _) =>
            {
                if (!ReconnectVisitCurrent() || lastReconnection is not { } ticket) return;
                lastReconnection = null;
                if (!ticket.TryUndo(steps))
                {
                    UpdateReconnectUndo();
                    error.Text = T("The draft dependencies changed. Nothing was restored.",
                        "Le dipendenze della bozza sono cambiate. Non è stato ripristinato nulla.");
                    return;
                }
                error.Text = T("Removed step and its original inputs restored in the draft.",
                    "Passaggio rimosso e input originali ripristinati nella bozza.");
                RenderSteps(ticket.Position, focusGoal: true);
            };
            undoDuplicate.Click += (_, _) =>
            {
                if (!RangeVisitCurrent() || !undoDuplicate.IsLoaded || lastDuplicate is not { } ticket) return;
                lastDuplicate = null;
                if (!ticket.TryUndo(steps))
                {
                    UpdateDuplicateUndo();
                    error.Text = T("The draft changed. No step was removed.",
                        "La bozza è cambiata. Nessun passaggio è stato rimosso.");
                    return;
                }
                error.Text = T("Duplicate removed from the draft. Other steps were kept.",
                    "Duplicato rimosso dalla bozza. Gli altri passaggi sono rimasti invariati.");
                RenderSteps(ticket.Position - 1, focusGoal: true);
            };
            undoFollowUp.Click += (_, _) =>
            {
                if (!RangeVisitCurrent() || lastFollowUp is not { } ticket) return;
                lastFollowUp = null;
                if (!ticket.Added.TryUndo(steps))
                {
                    UpdateFollowUpUndo();
                    error.Text = T("The draft changed. No step was removed.",
                        "La bozza è cambiata. Nessun passaggio è stato rimosso.");
                    return;
                }
                error.Text = T("Blank follow-up removed from the draft. Other steps were kept.",
                    "Passaggio vuoto a valle rimosso dalla bozza. Gli altri passaggi sono rimasti invariati.");
                RenderSteps(ticket.Source, focusGoal: true);
            };
            undoJoinedInputs.Click += (_, _) =>
            {
                if (!RangeVisitCurrent() || lastJoinedInputChange is not { } ticket) return;
                lastJoinedInputChange = null;
                if (!ticket.TryUndo(steps))
                {
                    UpdateJoinedInputsUndo();
                    error.Text = T("The draft inputs changed. Nothing was restored.",
                        "Gli input della bozza sono cambiati. Non è stato ripristinato nulla.");
                    return;
                }
                error.Text = T("Restored the original input order in the draft. Nothing was saved or run.",
                    "Ripristinato l’ordine originale degli input nella bozza. Nulla è stato salvato o eseguito.");
                RenderSteps(ticket.Consumer, focusGoal: true);
            };
            undoPriorityChange.Click += (_, _) =>
            {
                if (!RangeVisitCurrent() || !undoPriorityChange.IsLoaded || lastPriorityChange is not { } ticket) return;
                lastPriorityChange = null;
                if (!ticket.TryUndo(steps))
                {
                    UpdatePriorityUndo();
                    error.Text = T("The draft changed. No input priority was restored.",
                        "La bozza è cambiata. Nessuna priorità degli input è stata ripristinata.");
                    return;
                }
                error.Text = T("Previous input order restored in the draft.",
                    "Ordine precedente degli input ripristinato nella bozza.");
                RenderSteps(ticket.Consumer, focusDependency: ticket.Predecessor);
            };
            undoReplacement.Click += (_, _) =>
            {
                if (!RangeVisitCurrent() || !undoReplacement.IsLoaded || lastReplacement is not { } ticket) return;
                lastReplacement = null;
                if (!ticket.TryUndo(steps))
                {
                    UpdateReplacementUndo();
                    error.Text = T("The draft changed. No input was restored.",
                        "La bozza è cambiata. Nessun input è stato ripristinato.");
                    return;
                }
                error.Text = T("Original input restored at the same priority in the draft.",
                    "Input originale ripristinato nella bozza mantenendo la priorità.");
                RenderSteps(ticket.Consumer, focusDependency: ticket.Original);
            };
            undoSplice.Click += (_, _) =>
            {
                if (!RangeVisitCurrent() || !undoSplice.IsLoaded || lastSplice is not { } splice) return;
                lastSplice = null;
                if (!WorkflowStepEditor.TryUndoSplice(steps, splice))
                {
                    UpdateSpliceUndo();
                    error.Text = T("The draft changed. No step or dependency was changed.",
                        "La bozza è cambiata. Nessun passaggio o dipendenza è stato modificato.");
                    return;
                }
                error.Text = T("The direct dependency was restored in the draft.",
                    "La dipendenza diretta è stata ripristinata nella bozza.");
                RenderSteps(splice.Position, focusDependency: splice.Predecessor);
            };
            undoRangeRemove.Click += (_, _) =>
            {
                if (!RangeVisitCurrent() || lastRangeRemove is not { } removed) return;
                lastRangeRemove = null;
                if (!removed.TryUndo(steps))
                {
                    UpdateRangeMoveUndo();
                    error.Text = T("The order or dependencies changed. No steps were restored.",
                        "L’ordine o le dipendenze sono cambiati. Nessun passaggio è stato ripristinato.");
                    return;
                }
                error.Text = T("The removed range was restored in the draft.",
                    "L’intervallo rimosso è stato ripristinato nella bozza.");
                RenderSteps(removed.OriginalPosition, focusGoal: true);
            };
            undoRangeRole.Click += (_, _) =>
            {
                if (!RangeVisitCurrent() || !undoRangeRole.IsLoaded || lastRangeRole is not { } ticket) return;
                lastRangeRole = null;
                if (!ticket.TryUndo(steps))
                {
                    UpdateRangeRoleUndo();
                    error.Text = T("The draft roles or cards changed. No roles were restored.",
                        "I ruoli o i passaggi della bozza sono cambiati. Nessun ruolo è stato ripristinato.");
                    return;
                }
                error.Text = T("Previous requested roles restored in this draft.",
                    "Ruoli richiesti precedenti ripristinati nella bozza.");
                RenderSteps(ticket.FirstChanged, focusGoal: true);
            };
            undoRangeMove.Click += (_, _) =>
            {
                if (!RangeVisitCurrent() || lastRangeMove is not { } ticket) return;
                lastRangeMove = null;
                if (!ticket.TryUndo(steps))
                {
                    UpdateRangeMoveUndo();
                    error.Text = T("The order or dependencies changed. No steps were moved.",
                        "L’ordine o le dipendenze sono cambiati. Nessun passaggio è stato spostato.");
                    return;
                }
                error.Text = T("Previous range order restored in the draft.", "Ordine precedente ripristinato nella bozza.");
                RenderSteps(ticket.OriginalPosition, focusGoal: true);
            };
            undoMove.Click += (_, _) =>
            {
                if (!RangeVisitCurrent() || !undoMove.IsLoaded || lastMove is not { } ticket) return;
                if (!WorkflowStepEditor.TryUndoMove(steps, ticket))
                {
                    error.Text = T("The previous order is no longer valid for this draft. No steps were changed.",
                        "L’ordine precedente non è più valido per questa bozza. Nessun passaggio è stato modificato.");
                    return;
                }
                lastMove = null;
                error.Text = T("Previous step order restored.", "Ordine precedente dei passaggi ripristinato.");
                RenderSteps(ticket.OriginalPosition, focusGoal: true);
            };
            undoRemove.Click += (_, _) =>
            {
                if (!RangeVisitCurrent() || !undoRemove.IsLoaded || lastRemoval is not { } ticket) return;
                if (!WorkflowStepEditor.TryUndoRemoval(steps, ticket))
                {
                    error.Text = T("The draft changed. No step was restored.",
                        "La bozza è cambiata. Nessun passaggio è stato ripristinato.");
                    return;
                }
                lastRemoval = null;
                error.Text = T("Step restored to the draft.", "Passaggio ripristinato nella bozza.");
                RenderSteps(ticket.Position, focusGoal: true);
            };

            var panel = new StackPanel { Spacing = 12 };
            panel.Children.Add(name);
            panel.Children.Add(description);
            if (offersStarter)
            {
                var starter = new ComboBox { PlaceholderText = T("Optional template…", "Modello facoltativo…"), MinWidth = 250 };
                foreach (WorkflowStarter template in WorkflowStarters)
                    starter.Items.Add(new ComboBoxItem { Content = template.Title, Tag = template.StepsJson });
                AutomationProperties.SetAutomationId(starter, "Workflows_Template_ComboBox");
                var loadTemplate = new Button { Content = T("Replace draft steps with template", "Sostituisci i passaggi della bozza con il modello") };
                loadTemplate.Click += (_, _) =>
                {
                    if (!StarterVisitCurrent() || starter.SelectedItem is not ComboBoxItem { Tag: string json }) return;
                    List<WorkflowStepTemplate>? selected = JsonSerializer.Deserialize<List<WorkflowStepTemplate>>(json, JsonOptions);
                    if (selected is null || WorkflowStepEditor.ReplaceWithStarter(steps, selected) is not { } replacement)
                        return; // A repeated no-op keeps the existing one-use undo.
                    steps = replacement.Draft;
                    lastStarterReplacement = replacement.Undo;
                    error.Text = T("Template applied to the draft. You can undo it before changing the template steps.",
                        "Modello applicato alla bozza. Puoi annullare prima di modificare i passaggi del modello.");
                    RenderSteps();
                };
                undoStarter.Click += (_, _) =>
                {
                    if (!StarterVisitCurrent() || lastStarterReplacement?.TryUndo(steps) is not { } restored)
                    {
                        UpdateStarterUndo();
                        return;
                    }
                    steps = restored;
                    lastStarterReplacement = null;
                    error.Text = T("Previous draft steps restored. Nothing was saved or run.",
                        "Passaggi precedenti ripristinati nella bozza. Nulla è stato salvato o eseguito.");
                    RenderSteps(0, focusGoal: true);
                };
                panel.Children.Add(starter);
                panel.Children.Add(loadTemplate);
                panel.Children.Add(undoStarter);
            }

            panel.Children.Add(new TextBlock
            {
                Text = importedTemplate
                    ? T("This text came from an untrusted template. Review every goal, role and dependency. Save creates only a local v1; running it is a separate action.",
                        "Il testo proviene da un modello non attendibile. Controlla ogni obiettivo, ruolo e dipendenza. Il salvataggio crea solo una v1 locale; l’esecuzione è separata.")
                    : copyFrom is not null
                    ? T("Only the selected version’s template was copied into this draft. Saving creates a separate v1, without running it or changing the original.",
                        "Solo il modello della versione selezionata è stato copiato nella bozza. Il salvataggio crea una v1 separata, senza eseguirla né modificare l’originale.")
                    : restoreStepsFrom is not null
                    ? T($"Steps from v{restoreStepsFrom.VersionNumber}, with the current workflow name and description. Saving creates a new revision without running it or changing history.",
                        $"Passaggi della v{restoreStepsFrom.VersionNumber}, con il nome e la descrizione attuali. Salvando crei una nuova revisione senza eseguire il workflow né modificare la cronologia.")
                    : previous == null
                    ? T("Saving a workflow does not run it.", "Salvare un workflow non lo esegue.")
                    : T("Saving creates a new revision without running it. Version ", "Il salvataggio crea una nuova revisione senza eseguirla. La versione ")
                        + previous.VersionNumber + T(" stays unchanged.", " rimane invariata."),
                TextWrapping = TextWrapping.Wrap
            });
            panel.Children.Add(draftInputReview);
            panel.Children.Add(draftRoleReview);
            panel.Children.Add(draftDependencyReview);
            panel.Children.Add(stepFinder);
            panel.Children.Add(cards);
            panel.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { add, undoRemove } });
            panel.Children.Add(undoMove);
            panel.Children.Add(undoReconnect);
            panel.Children.Add(undoSplice);
            panel.Children.Add(undoReplacement);
            panel.Children.Add(undoPriorityChange);
            panel.Children.Add(undoDuplicate);
            panel.Children.Add(undoFollowUp);
            panel.Children.Add(undoJoinedInputs);
            panel.Children.Add(undoBlank);
            panel.Children.Add(rangeActions);
            panel.Children.Add(undoRangeCopy);
            panel.Children.Add(undoRangeRole);
            panel.Children.Add(undoRangeMove);
            panel.Children.Add(undoRangeRemove);
            RenderSteps();

            var scroll = new ScrollViewer
            {
                Content = panel, MaxHeight = 410, VerticalScrollBarVisibility = ScrollBarVisibility.Auto
            };
            // The unconfirmed attempt lives outside the editable-card validation text.
            // Editing a card cannot erase this warning or replace the submitted snapshot.
            var saveStatus = new TextBlock { TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
            AutomationProperties.SetAutomationId(saveStatus, "Workflows_SaveStatus_Text");
            AutomationProperties.SetLiveSetting(saveStatus, AutomationLiveSetting.Polite);
            var submittedCopy = new TextBox
            {
                IsReadOnly = true, AcceptsReturn = true, MaxHeight = 150, TextWrapping = TextWrapping.Wrap
            };
            ScrollViewer.SetVerticalScrollBarVisibility(submittedCopy, ScrollBarVisibility.Auto);
            AutomationProperties.SetAutomationId(submittedCopy, "Workflows_SubmittedDraft_Text");
            AutomationProperties.SetName(submittedCopy, T("Submitted draft (read-only)", "Bozza inviata (sola lettura)"));
            var recovery = new Expander
            {
                Header = T("Review or select submitted draft text", "Rivedi o seleziona il testo della bozza inviata"),
                Content = submittedCopy, Visibility = Visibility.Collapsed
            };
            using var saveVisit = new CancellationTokenSource();
            bool resumeAdmitted = resume is null;
            bool OwnsSaveVisit() => resumeAdmitted && !saveVisit.IsCancellationRequested && ReconnectVisitCurrent();
            bool canKeep = copyFrom is null && (restoreStepsFrom is null || restoration is not null)
                && ReferenceEquals(_keptEditorDraft, resume);
            KeptEditorDraft? keepOnReturn = null;
            bool submitted = false;
            var dialog = new ContentDialog
            {
                Title = importedTemplate ? T("Review imported template", "Rivedi modello importato")
                    : copyFrom is not null ? T("New workflow from v", "Nuovo workflow dalla v") + copyFrom.VersionNumber
                    : previous == null ? T("Create workflow", "Crea il workflow")
                    : T("Revise workflow · current v", "Rivedi il workflow · attuale v") + previous.VersionNumber,
                Content = new StackPanel { Spacing = 10, Children = { scroll, error, saveStatus, recovery } },
                PrimaryButtonText = previous == null ? T("Create", "Crea") : T("Save new version", "Salva la nuova versione"),
                SecondaryButtonText = canKeep ? T("Keep for this session", "Tieni per questa sessione") : string.Empty,
                CloseButtonText = T("Cancel", "Annulla"),
                DefaultButton = ContentDialogButton.Close,
                XamlRoot = XamlRoot
            };
            AutomationProperties.SetAutomationId(dialog, "Workflows_CreateRevise_Dialog");
            dialog.Opened += (_, _) =>
            {
                reconnectEditorOpen = true;
                if (!SameAuthoringCore() || !ResumeMatchesCurrent()
                    || (resume is not null && !ReferenceEquals(_keptEditorDraft, resume)))
                {
                    RefuseUnavailableCore();
                    dialog.IsSecondaryButtonEnabled = false;
                }
                else if (resume is not null)
                {
                    resumeAdmitted = true;
                    error.Text = T("Closing without saving or keeping edits leaves the last kept draft unchanged.",
                        "Chiudere senza salvare o conservare le modifiche lascia invariata l’ultima bozza conservata.");
                }
            };
            dialog.Closed += (_, _) => reconnectEditorOpen = false;
            WorkflowDto? created = null;
            bool refreshRequired = false;
            void RefuseUnavailableCore()
            {
                dialog.IsPrimaryButtonEnabled = false;
                error.Text = T("The reviewed local Core is unavailable or changed. This draft was not submitted. Keep any text you need before opening a new editor.",
                    "Il Core locale verificato non è disponibile o è cambiato. Questa bozza non è stata inviata. Conserva il testo che ti serve prima di aprire un nuovo editor.");
            }
            dialog.Closing += (_, args) =>
            {
                if (saving) args.Cancel = true;
            };
            dialog.SecondaryButtonClick += (sender, args) =>
            {
                if (!canKeep || saving || submitted || refreshRequired || !ReferenceEquals(_keptEditorDraft, resume)
                    || !OwnsSaveVisit() || !SameAuthoringCore() || !ResumeMatchesCurrent()
                    || (restoration is not null
                        ? WorkflowKeptDraft.CaptureRestored(restoration, editorPeer, _workflowHistory, previous, name.Text, description.Text, steps)
                        : importedTemplate
                        ? WorkflowKeptDraft.CaptureImportedTemplate(editorPeer!, name.Text, description.Text, steps)
                        : WorkflowKeptDraft.Capture(editorPeer!, previous, name.Text, description.Text, steps)) is not { } draft
                    || !draft.TryResolve(editorPeer, _workflowHistory, out _))
                {
                    args.Cancel = true;
                    error.Text = T("This draft cannot be kept here. A kept draft is limited to one current, unsent workflow.",
                        "Non è possibile conservare questa bozza. Puoi tenere un solo workflow attuale e non inviato.");
                    return;
                }
                keepOnReturn = new(draft, editorRoot);
            };
            dialog.PrimaryButtonClick += async (_, args) =>
            {
                if (saving || submitted || refreshRequired) { args.Cancel = true; return; }
                if (!RestoreIsCurrent() || !RestorationReviewCurrent() || !ResumeMatchesCurrent())
                {
                    error.Text = T("The workflow history changed. Close this draft and open it again; nothing was saved.",
                        "La cronologia è cambiata. Chiudi e riapri la bozza; non è stato salvato nulla.");
                    args.Cancel = true;
                    return;
                }
                if (!OwnsSaveVisit())
                {
                    dialog.IsPrimaryButtonEnabled = false;
                    error.Text = T("This editor visit ended. Open a new editor to save; this draft was not submitted.",
                        "Questa sessione dell’editor è terminata. Apri un nuovo editor per salvare; questa bozza non è stata inviata.");
                    args.Cancel = true;
                    return;
                }
                if (!SameAuthoringCore())
                {
                    RefuseUnavailableCore();
                    args.Cancel = true;
                    return;
                }
                string draftName = name.Text.Trim();
                string? draftDescription = string.IsNullOrWhiteSpace(description.Text) ? null : description.Text.Trim();
                string? failure = WorkflowStepEditor.ValidateForSave(draftName, draftDescription, steps, T("en", "it") == "it");
                if (failure != null)
                {
                    error.Text = failure;
                    args.Cancel = true;
                    return;
                }

                var request = new CreateWorkflowRequest
                {
                    Name = draftName,
                    Description = draftDescription,
                    Steps = WorkflowStepEditor.Copy(steps),
                    PreviousVersionId = previous?.Id
                };
                var deferral = args.GetDeferral();
                ClearDraftDependencyReview();
                ClearDraftInputReview();
                saving = true;
                ClearConnectionReview();
                scroll.IsEnabled = false;
                dialog.IsPrimaryButtonEnabled = false;
                try
                {
                    error.Text = T("Saving…", "Salvataggio…");
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(saveVisit.Token);
                    timeout.CancelAfter(TimeSpan.FromSeconds(30));
                    if (!RestorationReviewCurrent())
                    {
                        args.Cancel = true;
                        error.Text = T("The reviewed restoration changed. Nothing was saved.",
                            "Il ripristino verificato è cambiato. Non è stato salvato nulla.");
                        return;
                    }
                    // The first dispatch consumes only the draft this editor borrowed.
                    // An ambiguous result cannot leave the submitted draft reusable.
                    if (resume is not null && !ReplaceKeptEditorDraft(resume, null))
                    {
                        args.Cancel = true;
                        error.Text = T("The kept draft changed before submission. Nothing was saved.",
                            "La bozza conservata è cambiata prima dell’invio. Non è stato salvato nulla.");
                        return;
                    }
                    submitted = true;
                    dialog.IsSecondaryButtonEnabled = false;
                    WorkflowDto receipt = await WorkflowClient.Current.SaveAuthoringDraftAsync(editorPeer!, request, timeout.Token);
                    if (!OwnsSaveVisit() || !SameAuthoringCore())
                        throw new OperationCanceledException(saveVisit.Token);
                    bool confirmed = sourceId is null ? WorkflowStepEditor.ConfirmsSavedVersion(request, previous, receipt)
                        : WorkflowStepEditor.ConfirmsIndependentCopy(request, sourceId, receipt);
                    if (!confirmed)
                        throw new InvalidOperationException("The saved workflow receipt did not match the submission.");
                    created = receipt;
                }
                catch (Exception)
                {
                    refreshRequired = true;
                    args.Cancel = true;
                    error.Text = string.Empty;
                    saveStatus.Text = T("The save could not be confirmed. No retry was sent. You can review or select the submitted text below before closing to check saved history.",
                        "Non è stato possibile confermare il salvataggio. Non è stato inviato un nuovo tentativo. Puoi rivedere o selezionare il testo inviato qui sotto prima di chiudere per controllare la cronologia.");
                    saveStatus.Visibility = Visibility.Visible;
                    submittedCopy.Text = JsonSerializer.Serialize(request, JsonOptions);
                    recovery.Visibility = Visibility.Visible;
                }
                finally
                {
                    saving = false;
                    scroll.IsEnabled = true;
                    dialog.IsPrimaryButtonEnabled = !submitted && !refreshRequired && OwnsSaveVisit() && SameAuthoringCore()
                        && (resume is null || ReferenceEquals(_keptEditorDraft, resume));
                    deferral.Complete();
                }
            };

            ContentDialogResult result;
            bool ownsReturn = false;
            long? starterVisibility = null;
            void OnStarterUnloaded(object sender, RoutedEventArgs args) => RetireStarterVisit();
            void RetireEditorVisit()
            {
                dialog.IsPrimaryButtonEnabled = false;
                saveVisit.Cancel();
                RetireRangeVisit();
            }
            void OnRangeUnloaded(object sender, RoutedEventArgs args) => RetireEditorVisit();
            Unloaded += OnRangeUnloaded;
            long rangeVisibility = RegisterPropertyChangedCallback(VisibilityProperty, (_, _) =>
            {
                if (Visibility != Visibility.Visible) RetireEditorVisit();
            });

            try
            {
                if (offersStarter)
                {
                    Unloaded += OnStarterUnloaded;
                    starterVisibility = RegisterPropertyChangedCallback(VisibilityProperty, (_, _) =>
                    {
                        if (Visibility != Visibility.Visible) RetireStarterVisit();
                    });
                }
                result = await dialog.ShowAsync();
                ownsReturn = !saveVisit.IsCancellationRequested && EditorWorkspaceCurrent() && SameAuthoringCore();
            }
            finally
            {
                Unloaded -= OnRangeUnloaded;
                UnregisterPropertyChangedCallback(VisibilityProperty, rangeVisibility);
                RetireRangeVisit();
                if (offersStarter)
                {
                    if (starterVisibility is long callback) UnregisterPropertyChangedCallback(VisibilityProperty, callback);
                    Unloaded -= OnStarterUnloaded;
                    RetireStarterVisit();
                }
            }
            if (!ownsReturn) return;
            if (result == ContentDialogResult.Secondary && keepOnReturn is { } kept && !submitted
                && kept.Snapshot.TryResolve(editorPeer, _workflowHistory, out _)
                && ReplaceKeptEditorDraft(resume, kept))
            {
                _status.Text = T("Draft kept in this workspace for this session. Nothing was saved or run.",
                    "Bozza conservata in quest’area per questa sessione. Non è stato salvato né eseguito nulla.");
                return;
            }
            if (result != ContentDialogResult.Primary || created is null)
            {
                if (refreshRequired) await RefreshAsync(editorPeer);
                return;
            }
            _status.Text = previous == null
                ? T("Workflow created as v1. It was not run.", "Workflow creato come v1. Non è stato eseguito.")
                : T("Saved immutable workflow v", "Workflow immutabile salvato: v") + created.VersionNumber + "; v" + previous.VersionNumber + T(" was preserved.", " è stata conservata.");
            await RefreshAsync(editorPeer);
        }

        private void ClearRetainedRunReview()
        {
            _retainedRunReview = null;
            _runReviewVisit = null;
            _reviewLastRun.Visibility = Visibility.Collapsed;
        }

        private bool OwnsRunReviewVisit(object visit, XamlRoot root) =>
            ReferenceEquals(_runReviewVisit, visit) && IsLoaded && Visibility == Visibility.Visible
            && ReferenceEquals(XamlRoot, root);

        private async Task RunAsync(WorkflowDto workflow) => await RunAsync(workflow, reopened: null);

        private async Task RunAsync(WorkflowDto workflow, RetainedRunReview? reopened)
        {
            if (!IsLoaded || Visibility != Visibility.Visible || XamlRoot is not { } reviewRoot
                || workflow.Steps is not { Count: > 0 and <= WorkflowStepEditor.MaximumSteps } runSteps)
                return;
            string workflowId = workflow.Id;
            int stepCount = runSteps.Count;
            WorkflowAuthoringSnapshot? reviewedHistory = _workflowHistory;
            bool OwnsReviewedRunCore() => reviewedHistory is not null && ReferenceEquals(_workflowHistory, reviewedHistory)
                && reviewedHistory.Owns(workflow) && workflow.Id == workflowId && ReferenceEquals(workflow.Steps, runSteps)
                && runSteps.Count == stepCount && PaRuXServerController.TryReadReviewedCoreIdentity() == reviewedHistory.Core;
            if (reopened is not null && (!ReferenceEquals(_retainedRunReview, reopened)
                || !ReferenceEquals(reviewRoot, reopened.Root) || !ReferenceEquals(workflow, reopened.Workflow)
                || !string.Equals(workflowId, reopened.Attempt.WorkflowId, StringComparison.Ordinal)
                || stepCount != reopened.Attempt.StepCount))
                return;
            object runReviewVisit = _runReviewVisit = new object();
            var input = new TextBox { PlaceholderText = T("Optional {{input}} value", "Valore {{input}} facoltativo"), AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 90 };
            AutomationProperties.SetAutomationId(input, "Workflows_RunInput_TextBox");
            var message = new TextBlock { TextWrapping = TextWrapping.Wrap };
            AutomationProperties.SetLiveSetting(message, AutomationLiveSetting.Polite);
            var content = new StackPanel { Spacing = 8 };
            var recoverable = new CheckBox { Content = T("Enable receipt check (requires a compatible local Core)",
                "Abilita la verifica della ricevuta (richiede un Core locale compatibile)") };
            content.Children.Add(input);
            var previewControls = new StackPanel { Spacing = 6 };
            Func<bool> ownsPreview = static () => false;
            Action retirePreview = static () => { };
            if (workflow.Steps is { Count: > 0 and <= WorkflowStepEditor.MaximumSteps } reviewedSteps)
            {
                var choose = new ComboBox { Header = T("Step to preview", "Passaggio da visualizzare") };
                AutomationProperties.SetAutomationId(choose, "Workflows_RunPreviewStep_ComboBox");
                for (int i = 0; i < reviewedSteps.Count; i++)
                    choose.Items.Add(WorkflowStepEditor.RunPreviewStepLabel(reviewedSteps[i], i, UiText.IsItalian));
                choose.SelectedIndex = 0;
                var preview = new Button { Content = T("Preview expanded goal", "Anteprima obiettivo con input") };
                AutomationProperties.SetAutomationId(preview, "Workflows_RunPreview_Button");
                var overview = new Button { Content = T("Review input across steps", "Verifica input in tutti i passaggi") };
                AutomationProperties.SetAutomationId(overview, "Workflows_RunInputOverview_Button");
                var dependenciesOverview = new Button
                {
                    Content = T("Review dependency order", "Verifica l’ordine delle dipendenze")
                };
                AutomationProperties.SetAutomationId(dependenciesOverview, "Workflows_RunDependencyOrder_Button");
                var inputChain = new Button
                {
                    Content = T("Review selected step’s inputs and consumers", "Verifica input e utilizzo dell’output del passaggio selezionato")
                };
                AutomationProperties.SetAutomationId(inputChain, "Workflows_RunInputChain_Button");
                var review = new TextBox
                {
                    Visibility = Visibility.Collapsed, IsReadOnly = true, AcceptsReturn = true, MaxHeight = 210,
                    TextWrapping = TextWrapping.Wrap, Header = T("Local preview only; nothing was queued", "Solo anteprima locale; nulla è stato accodato"),
                };
                AutomationProperties.SetAutomationId(review, "Workflows_RunPreview_Text");
                ScrollViewer.SetVerticalScrollBarVisibility(review, ScrollBarVisibility.Auto);
                void RetirePreview()
                {
                    review.Text = string.Empty;
                    review.Visibility = Visibility.Collapsed;
                }
                retirePreview = RetirePreview;
                choose.SelectionChanged += (_, _) => RetirePreview();
                input.TextChanged += (_, _) => RetirePreview();
                overview.Click += (_, _) =>
                {
                    if (!ownsPreview()) return;
                    review.Text = WorkflowStepEditor.ReviewRunInputOverview(workflow, input.Text, UiText.IsItalian);
                    review.Visibility = Visibility.Visible;
                };
                dependenciesOverview.Click += (_, _) =>
                {
                    if (!ownsPreview()) return;
                    review.Text = WorkflowStepEditor.ReviewRunDependencyOrder(workflow, UiText.IsItalian);
                    review.Visibility = Visibility.Visible;
                };
                inputChain.Click += (_, _) =>
                {
                    if (!ownsPreview()) return;
                    review.Text = WorkflowStepEditor.ReviewRunInputChain(workflow, choose.SelectedIndex, UiText.IsItalian)
                        ?? T("The selected step’s input chain cannot be verified from the saved workflow.",
                            "Impossibile verificare la catena di input del passaggio dal workflow salvato.");
                    review.Visibility = Visibility.Visible;
                };
                preview.Click += (_, _) =>
                {
                    if (!ownsPreview()) return;
                    if (WorkflowStepEditor.PreviewRunStep(workflow, choose.SelectedIndex, input.Text) is not { } selected)
                    {
                        review.Text = T("This step cannot be previewed with the current input. Check the saved template and length limits.",
                            "Impossibile visualizzare questo passaggio con l’input corrente. Controlla il modello salvato e i limiti di lunghezza.");
                    }
                    else
                    {
                        string dependencies = selected.Dependencies.Count == 0 ? T("None", "Nessuna")
                            : string.Join(", ", selected.Dependencies.Select(index => index + 1));
                        string inputUse = input.Text.Length == 0
                            ? T("No input provided; placeholders are left as written.",
                                "Nessun input fornito; i segnaposto restano invariati.")
                            : selected.InputSubstitutions == 0
                                ? T("This step does not use the entered input.",
                                    "Questo passaggio non usa l’input inserito.")
                                : T("Input substitutions in this step: ", "Sostituzioni dell’input in questo passaggio: ")
                                    + selected.InputSubstitutions;
                        string? graphIssue = WorkflowStepEditor.ReviewRunInputIssue(workflow, input.Text,
                            UiText.IsItalian, out int? usingInput);
                        string graphUse = graphIssue is not null
                            ? T("Saved workflow cannot run with this input: ", "Il workflow salvato non può partire con questo input: ") + graphIssue
                            : T("Steps using the entered input: ", "Passaggi che usano l’input inserito: ")
                                + $"{usingInput}/{stepCount}";
                        review.Text = selected.Name + "\n"
                            + T("Requested role: ", "Ruolo richiesto: ")
                            + (string.IsNullOrWhiteSpace(selected.RequestedRole)
                                ? T("Default, decided by Core", "Predefinito, deciso da Core") : selected.RequestedRole)
                            + "\n" + T("Previous steps: ", "Passaggi precedenti: ") + dependencies
                            + "\n" + inputUse + "\n" + graphUse + "\n\n"
                            + T("Expanded goal (literal):", "Obiettivo espanso (letterale):") + "\n" + selected.Goal;
                    }
                    review.Visibility = Visibility.Visible;
                };
                previewControls.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { choose, preview } });
                previewControls.Children.Add(overview);
                previewControls.Children.Add(dependenciesOverview);
                previewControls.Children.Add(inputChain);
                previewControls.Children.Add(review);
                content.Children.Add(previewControls);
            }
            content.Children.Add(recoverable);
            content.Children.Add(message);
            var stepCheckPanel = new StackPanel { Spacing = 6, Visibility = Visibility.Collapsed };
            var stepToCheck = new ComboBox { Header = T("Queued step", "Passaggio accodato") };
            var checkStep = new Button { Content = T("Check selected step", "Controlla il passaggio selezionato") };
            var checkRun = new Button { Content = T("Check all queued steps", "Controlla tutti i passaggi accodati") };
            var recordedRunStatus = new TextBlock { TextWrapping = TextWrapping.Wrap };
            var issueFilter = new CheckBox
            {
                Content = T("Show only steps needing attention", "Mostra solo i passaggi da controllare"),
                Visibility = Visibility.Collapsed
            };
            AutomationProperties.SetAutomationId(issueFilter, "Workflows_ConfirmedRun_IssuesOnly");
            AutomationProperties.SetHelpText(issueFilter, T(
                "Filters the last recorded check only. It does not check or retry any step.",
                "Filtra solo l’ultimo controllo registrato. Non controlla né riprova alcun passaggio."));
            var selectNeedsReview = new Button { IsEnabled = false, Visibility = Visibility.Collapsed };
            AutomationProperties.SetAutomationId(selectNeedsReview, "Workflows_ConfirmedRun_SelectStepNeedingReview");
            AutomationProperties.SetAutomationId(checkRun, "Workflows_ConfirmedRun_CheckAllSteps");
            AutomationProperties.SetAutomationId(recordedRunStatus, "Workflows_ConfirmedRun_AllStepStatuses");
            AutomationProperties.SetLiveSetting(recordedRunStatus, AutomationLiveSetting.Polite);
            var recordedStepStatus = new TextBlock { TextWrapping = TextWrapping.Wrap };
            AutomationProperties.SetAutomationId(stepToCheck, "Workflows_ConfirmedRun_Step");
            AutomationProperties.SetAutomationId(checkStep, "Workflows_ConfirmedRun_CheckStep");
            AutomationProperties.SetAutomationId(recordedStepStatus, "Workflows_ConfirmedRun_Status");
            AutomationProperties.SetLiveSetting(recordedStepStatus, AutomationLiveSetting.Polite);
            for (int i = 0; i < stepCount; i++)
                stepToCheck.Items.Add(T("Step ", "Passaggio ") + (i + 1));
            if (stepToCheck.Items.Count > 0) stepToCheck.SelectedIndex = 0;
            stepCheckPanel.Children.Add(stepToCheck);
            stepCheckPanel.Children.Add(checkStep);
            stepCheckPanel.Children.Add(recordedStepStatus);
            stepCheckPanel.Children.Add(checkRun);
            stepCheckPanel.Children.Add(issueFilter);
            stepCheckPanel.Children.Add(recordedRunStatus);
            stepCheckPanel.Children.Add(selectNeedsReview);
            var cancelQueue = new Expander
            {
                Header = T("Review cancelling queued steps", "Verifica annullamento dei passaggi accodati"),
                Visibility = Visibility.Collapsed
            };
            var confirmCancelQueue = new Button
            {
                Content = T("Cancel this run’s unstarted queued steps", "Annulla i passaggi accodati non avviati di questa esecuzione")
            };
            var cancelQueueStatus = new TextBlock { TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
            AutomationProperties.SetAutomationId(cancelQueue, "Workflows_ConfirmedRun_CancelQueuedReview");
            AutomationProperties.SetAutomationId(confirmCancelQueue, "Workflows_ConfirmedRun_CancelQueuedConfirm");
            AutomationProperties.SetAutomationId(cancelQueueStatus, "Workflows_ConfirmedRun_CancelQueuedStatus");
            AutomationProperties.SetLiveSetting(cancelQueueStatus, AutomationLiveSetting.Polite);
            cancelQueue.Content = new StackPanel
            {
                Spacing = 6,
                Children =
                {
                    new TextBlock { Text = T(
                        "This only cancels unchanged, not-yet-started queued steps in this run. Running, waiting and already settled steps are left alone. No step is restarted.",
                        "Annulla solo i passaggi ancora accodati e mai avviati di questa esecuzione. I passaggi in corso, in attesa o già conclusi non cambiano. Nessun passaggio viene riavviato."),
                        TextWrapping = TextWrapping.Wrap },
                    confirmCancelQueue
                }
            };
            stepCheckPanel.Children.Add(cancelQueue);
            stepCheckPanel.Children.Add(cancelQueueStatus);
            content.Children.Add(stepCheckPanel);
            var scroll = new ScrollViewer
            {
                Content = content, MaxHeight = 410, VerticalScrollBarVisibility = ScrollBarVisibility.Auto
            };
            var dialog = new ContentDialog
            {
                Title = (reopened is null ? T("Run ", "Esegui ") : T("Run receipt: ", "Ricevuta di esecuzione: "))
                    + workflow.Name + " · v" + workflow.VersionNumber,
                Content = scroll,
                PrimaryButtonText = reopened is null ? T("Create tasks", "Crea le attività") : string.Empty,
                IsPrimaryButtonEnabled = reopened is null,
                SecondaryButtonText = T("Check receipt", "Verifica la ricevuta"),
                IsSecondaryButtonEnabled = false,
                CloseButtonText = T("Close", "Chiudi"),
                DefaultButton = reopened is null ? ContentDialogButton.Primary : ContentDialogButton.Close,
                XamlRoot = reviewRoot
            };
            recoverable.Checked += (_, _) => dialog.DefaultButton = ContentDialogButton.Close;
            recoverable.Unchecked += (_, _) => dialog.DefaultButton = ContentDialogButton.Primary;
            using var lifetime = new CancellationTokenSource();
            CancellationToken reviewToken = lifetime.Token;
            bool closed = false;
            WorkflowQueueSession? session = reopened?.Session;
            WorkflowQueueAttempt? submitted = reopened?.Attempt;
            bool busy = false;
            bool confirmed = reopened is not null && reopened.Session.HasConfirmedReceipt(reopened.Attempt);
            if (reopened is not null)
            {
                input.Visibility = recoverable.Visibility = previewControls.Visibility = Visibility.Collapsed;
                stepCheckPanel.Visibility = confirmed ? Visibility.Visible : Visibility.Collapsed;
                dialog.IsSecondaryButtonEnabled = !confirmed;
                message.Text = confirmed
                    ? T("Core previously confirmed that this run was queued. Use the checks below to see recorded step statuses; this view does not run anything.",
                        "Core ha già confermato l’accodamento. Controlla sotto gli stati registrati; questa schermata non esegue nulla.")
                    : T("Queueing has not been confirmed. Check this exact receipt on the original Core; this view will not submit again.",
                        "Accodamento non confermato. Verifica questa ricevuta esatta sul Core originale; questa schermata non invierà di nuovo l’esecuzione.");
            }
            WorkflowLegacyQueueReview? legacyReview = null;
            bool checkingStep = false;
            IReadOnlyList<int> reviewOrdinals = Array.Empty<int>();
            IReadOnlyList<string?>? recordedRunStates = null;
            int reviewIssueIndex = 0;
            bool reviewHidden = false;
            long stepSelectionVersion = 0;
            bool OwnsReview() => !closed && !reviewHidden && !reviewToken.IsCancellationRequested
                && OwnsRunReviewVisit(runReviewVisit, reviewRoot);
            void RefreshCancelQueue()
            {
                bool offered = OwnsReview() && confirmed && session is not null && submitted is not null
                    && session.CanCancelQueued(submitted);
                cancelQueue.Visibility = offered ? Visibility.Visible : Visibility.Collapsed;
                confirmCancelQueue.IsEnabled = offered && !checkingStep;
            }
            RefreshCancelQueue();
            confirmCancelQueue.Click += async (_, _) =>
            {
                if (!OwnsReview() || !cancelQueue.IsExpanded || !confirmCancelQueue.IsEnabled || checkingStep
                    || !confirmed || session is not { } exactSession || submitted is not { } exactAttempt
                    || !exactSession.CanCancelQueued(exactAttempt)) return;
                checkingStep = true;
                confirmCancelQueue.IsEnabled = checkStep.IsEnabled = checkRun.IsEnabled = selectNeedsReview.IsEnabled = false;
                recordedStepStatus.Text = recordedRunStatus.Text = string.Empty;
                recordedRunStates = null;
                issueFilter.Visibility = Visibility.Collapsed;
                SetReviewOrdinals(Array.Empty<int>());
                cancelQueueStatus.Visibility = Visibility.Visible;
                cancelQueueStatus.Text = T("Checking which queued steps Core can still cancel…",
                    "Verifica dei passaggi accodati che Core può ancora annullare…");
                try
                {
                    var receipt = await exactSession.CancelQueuedOnceAsync(exactAttempt, reviewToken);
                    if (!OwnsReview() || !ReferenceEquals(session, exactSession) || !ReferenceEquals(submitted, exactAttempt)) return;
                    cancelQueueStatus.Text = receipt is null
                        ? T("Cancellation was not confirmed. Nothing was retried. You can check the recorded statuses below.",
                            "Annullamento non confermato. Nessun nuovo tentativo: puoi controllare sotto gli stati registrati.")
                        : T($"Cancelled queued steps: {receipt.CancelledQueued}. Other pending or running steps left alone: {receipt.UnchangedNonterminal}. Already settled: {receipt.UnchangedSettled}.",
                            $"Passaggi accodati annullati: {receipt.CancelledQueued}. Altri passaggi in attesa o in corso lasciati invariati: {receipt.UnchangedNonterminal}. Già conclusi: {receipt.UnchangedSettled}.");
                }
                finally
                {
                    checkingStep = false;
                    if (OwnsReview())
                    {
                        RefreshCancelQueue();
                        checkStep.IsEnabled = checkRun.IsEnabled = true;
                    }
                }
            };
            bool previewRetired = false;
            ownsPreview = () => !previewRetired && OwnsReview() && !busy && submitted is null;
            stepToCheck.SelectionChanged += (_, _) =>
            {
                stepSelectionVersion++;
                recordedStepStatus.Text = string.Empty;
            };
            checkStep.Click += async (_, _) =>
            {
                if (!OwnsReview() || !confirmed || checkingStep || session is null || submitted is null || stepToCheck.SelectedIndex < 0)
                    return;
                checkingStep = true;
                checkStep.IsEnabled = checkRun.IsEnabled = selectNeedsReview.IsEnabled = false;
                int index = stepToCheck.SelectedIndex;
                long selection = stepSelectionVersion;
                recordedStepStatus.Text = T("Checking recorded step status…", "Controllo dello stato registrato…");
                try
                {
                    string? observed = await session.CheckStepAsync(submitted, index, reviewToken);
                    if (!OwnsReview() || selection != stepSelectionVersion || stepToCheck.SelectedIndex != index) return;
                    string? status = StatusCaption(observed);
                    recordedStepStatus.Text = status is null
                        ? T("The original Core did not confirm this step’s status.", "Il Core originale non ha confermato lo stato del passaggio.")
                        : T($"Step {index + 1}, recorded at this check: {status}.", $"Passaggio {index + 1}, stato registrato al controllo: {status}.");
                }
                finally
                {
                    checkingStep = false;
                    if (OwnsReview())
                    {
                        checkStep.IsEnabled = checkRun.IsEnabled = true;
                        selectNeedsReview.IsEnabled = reviewOrdinals.Count > 0;
                    }
                }
            };
            string? StatusCaption(string? observed) => observed switch
            {
                AgentTaskStatus.Queued => T("Queued", "Accodato"),
                AgentTaskStatus.Waiting => T("Waiting", "In attesa"),
                AgentTaskStatus.Running => T("Running", "In corso"),
                AgentTaskStatus.Verifying => T("Verifying", "In verifica"),
                AgentTaskStatus.Blocked => T("Blocked", "Bloccato"),
                AgentTaskStatus.Failed => T("Failed", "Non riuscito"),
                AgentTaskStatus.Completed => T("Completed", "Completato"),
                AgentTaskStatus.Cancelled => T("Cancelled", "Annullato"),
                _ => null
            };
            void RefreshIssueAction()
            {
                bool hasIssue = reviewOrdinals.Count > 0;
                selectNeedsReview.Content = hasIssue
                    ? T($"Select step {reviewOrdinals[reviewIssueIndex] + 1} · issue {reviewIssueIndex + 1}/{reviewOrdinals.Count}",
                        $"Seleziona il passaggio {reviewOrdinals[reviewIssueIndex] + 1} · problema {reviewIssueIndex + 1}/{reviewOrdinals.Count}")
                    : string.Empty;
                selectNeedsReview.IsEnabled = hasIssue;
                selectNeedsReview.Visibility = hasIssue ? Visibility.Visible : Visibility.Collapsed;
            }
            void SetReviewOrdinals(IReadOnlyList<int> indices)
            {
                reviewOrdinals = indices;
                reviewIssueIndex = 0;
                RefreshIssueAction();
            }
            selectNeedsReview.Click += (_, _) =>
            {
                if (!OwnsReview() || !confirmed || checkingStep || submitted is null || reviewOrdinals.Count == 0)
                    return;
                int index = reviewOrdinals[reviewIssueIndex];
                if (index < 0 || index >= stepToCheck.Items.Count) return;
                // This only selects an ordinal from the same frozen check.
                // Reading it again still requires an explicit Check selected step.
                stepToCheck.SelectedIndex = index;
                reviewIssueIndex = (reviewIssueIndex + 1) % reviewOrdinals.Count;
                RefreshIssueAction();
                checkStep.Focus(FocusState.Programmatic);
            };
            void RenderRunCheck()
            {
                if (!OwnsReview() || !confirmed || recordedRunStates is not { } states) return;
                bool onlyIssues = issueFilter.IsChecked == true;
                var lines = new List<string>(states.Count + 1)
                {
                    T("Step statuses were checked separately, not at one instant. The check stops at the first unconfirmed step.",
                        "Gli stati sono stati controllati separatamente, non nello stesso istante. Il controllo si ferma al primo passaggio non confermato.")
                };
                int firstUnconfirmed = -1;
                for (int index = 0; index < states.Count; index++)
                {
                    string? status = StatusCaption(states[index]);
                    string caption = firstUnconfirmed >= 0 ? T("Not reached", "Non raggiunto")
                        : status ?? T("Unconfirmed", "Non confermato");
                    if (!onlyIssues || reviewOrdinals.Contains(index))
                        lines.Add(T($"Step {index + 1}: {caption}", $"Passaggio {index + 1}: {caption}"));
                    if (firstUnconfirmed < 0 && status is null) firstUnconfirmed = index;
                }
                if (onlyIssues)
                {
                    if (reviewOrdinals.Count == 0)
                        lines.Add(T("No steps needing attention were observed.", "Nessun passaggio da controllare è stato osservato."));
                    int notReached = firstUnconfirmed < 0 ? 0 : states.Count - firstUnconfirmed - 1;
                    if (notReached > 0)
                        lines.Add(T($"Steps not reached: {notReached}.", $"Passaggi non raggiunti: {notReached}."));
                }
                recordedRunStatus.Text = string.Join("\n", lines);
            }
            issueFilter.Checked += (_, _) => RenderRunCheck();
            issueFilter.Unchecked += (_, _) => RenderRunCheck();

            checkRun.Click += async (_, _) =>
            {
                if (!OwnsReview() || !confirmed || checkingStep || session is null || submitted is null) return;
                checkingStep = true;
                checkStep.IsEnabled = checkRun.IsEnabled = false;
                recordedStepStatus.Text = string.Empty;
                recordedRunStates = null;
                issueFilter.Visibility = Visibility.Collapsed;
                SetReviewOrdinals(Array.Empty<int>());
                recordedRunStatus.Text = T("Checking queued steps…", "Controllo dei passaggi accodati…");
                try
                {
                    var states = await session.CheckRunAsync(submitted, reviewToken);
                    if (!OwnsReview()) return;
                    if (states is null || states.Count != stepCount)
                    {
                        recordedRunStatus.Text = T("The original Core did not confirm this run’s steps.",
                            "Il Core originale non ha confermato i passaggi di questa esecuzione.");
                        return;
                    }
                    recordedRunStates = states;
                    SetReviewOrdinals(WorkflowQueueSession.ReviewIssueOrdinals(states));
                    issueFilter.Visibility = Visibility.Visible;
                    RenderRunCheck();
                }
                finally
                {
                    checkingStep = false;
                    if (OwnsReview()) checkStep.IsEnabled = checkRun.IsEnabled = true;
                }
            };
            async Task SendAsync(bool check)
            {
                busy = true;
                dialog.IsPrimaryButtonEnabled = false;
                dialog.IsSecondaryButtonEnabled = false;
                input.IsReadOnly = true;
                retirePreview();
                previewControls.Visibility = Visibility.Collapsed;
                message.Text = T("Waiting for Core. Closing cancels the local wait, not any tasks Core already accepted.",
                    "In attesa di Core. Chiudere interrompe l’attesa locale, non annulla le attività già accettate da Core.");
                if (!check) _status.Text = T("Queueing not yet confirmed. Closing the review won't undo an accepted run.",
                    "Accodamento non ancora confermato. Chiudere la verifica non annulla un’esecuzione già accettata.");
                try
                {
                    bool ok = session is not null && submitted is not null && await session.SendAsync(submitted, check, reviewToken);
                    if (!OwnsReview()) return;
                    if (ok)
                    {
                        confirmed = true;
                        stepCheckPanel.Visibility = Visibility.Visible;
                        RefreshCancelQueue();
                        message.Text = T("Core confirmed the task graph was queued. This does not confirm that the tasks ran.",
                            "Core ha confermato l’accodamento del grafo. Questo non conferma che le attività siano state eseguite.");
                    }
                    else
                    {
                        message.Text = T("Queueing not confirmed. This dialog will not submit again. Check the original Core before creating a new run to avoid duplicates.",
                            "Accodamento non confermato. Questa finestra non invierà di nuovo l’esecuzione. Verifica il Core originale prima di avviare una nuova esecuzione per evitare duplicati.");
                    }
                    _status.Text = message.Text;
                }
                finally
                {
                    busy = false;
                    if (!closed && !reviewToken.IsCancellationRequested)
                        dialog.IsSecondaryButtonEnabled = !confirmed && session is not null && submitted is not null;
                }
            }

            input.TextChanged += (_, _) =>
            {
                if (!busy && submitted is null) message.Text = string.Empty;
            };
            dialog.PrimaryButtonClick += async (_, args) =>
            {
                args.Cancel = true;
                if (reopened is not null || busy || submitted is not null || !OwnsReview()) return;
                string reviewedInput = input.Text;
                if (WorkflowStepEditor.ReviewRunInputIssue(workflow, reviewedInput, UiText.IsItalian) is { } issue)
                {
                    message.Text = issue;
                    return;
                }
                if (recoverable.IsChecked != true)
                {
                    if (legacyReview is not null) return;
                    if (!OwnsReviewedRunCore() || reviewedHistory is null)
                    {
                        message.Text = T("The Core that supplied this saved version could not be verified. Refresh workflow history; no tasks were requested.",
                            "Impossibile verificare il Core che ha fornito questa versione salvata. Aggiorna la cronologia; nessuna attività è stata richiesta.");
                        return;
                    }
                    legacyReview = WorkflowLegacyQueueReview.Capture(reviewedHistory.Core, workflowId, reviewedInput, stepCount);
                    if (legacyReview is null)
                    {
                        message.Text = T("The exact workflow input could not be verified. No tasks were requested.",
                            "Impossibile verificare il valore esatto di input del workflow. Nessuna attività è stata richiesta.");
                        return;
                    }
                    args.Cancel = false;
                    return;
                }
                if (!OwnsReviewedRunCore() || reviewedHistory is null
                    || PaRuXServerController.Current.TryCaptureWorkflowQueueSession(reviewedHistory.Core) is not { } captured)
                {
                    message.Text = T("The Core that supplied this saved version could not be verified. Refresh workflow history; no tasks were requested.",
                        "Impossibile verificare il Core che ha fornito questa versione salvata. Aggiorna la cronologia; nessuna attività è stata richiesta.");
                    return;
                }
                session = captured;
                recoverable.IsEnabled = false;
                submitted = new WorkflowQueueAttempt(workflowId, reviewedInput, stepCount);
                _retainedRunReview = new RetainedRunReview(workflow, reviewRoot, session, submitted);
                _reviewLastRun.Visibility = Visibility.Visible;
                // Cancel the automatic Primary close synchronously. Do not hold a
                // dialog deferral while awaiting Core: Close remains available.
                await SendAsync(check: false);
            };
            dialog.SecondaryButtonClick += async (_, args) =>
            {
                args.Cancel = true;
                if (busy || confirmed || submitted is null || !OwnsReview()) return;
                await SendAsync(check: true);
            };
            void RetireReview()
            {
                if (closed) return;
                closed = true;
                retirePreview();
                cancelQueue.IsExpanded = false;
                cancelQueue.Visibility = cancelQueueStatus.Visibility = Visibility.Collapsed;
                cancelQueueStatus.Text = string.Empty;
                recordedRunStates = null;
                issueFilter.Visibility = Visibility.Collapsed;
                recordedStepStatus.Text = recordedRunStatus.Text = string.Empty;
                SetReviewOrdinals(Array.Empty<int>());
                lifetime.Cancel();
            }
            dialog.Closing += (_, _) => RetireReview();
            RoutedEventHandler onUnloaded = (_, _) => RetireReview();
            Unloaded += onUnloaded;
            long previewVisibilityChanged = RegisterPropertyChangedCallback(VisibilityProperty, (_, _) =>
            {
                if (Visibility == Visibility.Visible) return;
                previewRetired = true;
                retirePreview();
                reviewHidden = true;
                RetireReview();
            });
            ContentDialogResult resultOfDialog;
            try { resultOfDialog = await dialog.ShowAsync(); }
            finally
            {
                RetireReview();
                Unloaded -= onUnloaded;
                UnregisterPropertyChangedCallback(VisibilityProperty, previewVisibilityChanged);
            }
            if (reopened is not null || resultOfDialog != ContentDialogResult.Primary || legacyReview is null || reviewHidden) return;
            // The request may finish after this dialog closes. A cached view can
            // become visible again with the same XamlRoot, but not the same review.
            bool OwnsLegacyStatus() => OwnsRunReviewVisit(runReviewVisit, reviewRoot);
            if (!OwnsLegacyStatus()) return;
            string unconfirmed = T("Queueing not confirmed. Check Core before starting another run to avoid duplicates.",
                "Accodamento non confermato. Controlla Core prima di avviare un’altra esecuzione per evitare duplicati.");
            if (!OwnsReviewedRunCore())
            {
                _status.Text = T("The reviewed Core or workflow history changed before submission. Refresh it before trying again; no tasks were requested.",
                    "Il Core o la cronologia verificata sono cambiati prima dell’invio. Aggiornali prima di riprovare; nessuna attività è stata richiesta.");
                return;
            }

            using var legacyWait = new CancellationTokenSource();
            RoutedEventHandler legacyUnload = (_, _) => legacyWait.Cancel();
            Unloaded += legacyUnload;
            long legacyVisibility = RegisterPropertyChangedCallback(VisibilityProperty, (_, _) =>
            {
                if (Visibility != Visibility.Visible) legacyWait.Cancel();
            });
            try
            {
                bool confirmedLegacy = await legacyReview.ConfirmOnceAsync(PaRuXServerController.TryReadReviewedCoreIdentity,
                    WorkflowQueueSession.SendAttestedLegacyAsync, legacyWait.Token);
                if (!OwnsLegacyStatus() || !ReferenceEquals(_workflowHistory, reviewedHistory)) return;
                _status.Text = confirmedLegacy && OwnsReviewedRunCore()
                    ? T($"Core confirmed {stepCount} tasks were queued, not that they ran.",
                        $"Core ha confermato l’accodamento di {stepCount} attività, non la loro esecuzione.")
                    : unconfirmed;
            }
            finally
            {
                Unloaded -= legacyUnload;
                UnregisterPropertyChangedCallback(VisibilityProperty, legacyVisibility);
            }
        }

        private async Task DeleteLeafAsync(WorkflowDto workflow)
        {
            var dialog = new ContentDialog
            {
                Title = T("Delete current workflow version?", "Eliminare la versione attuale del workflow?"),
                Content = T($"Delete v{workflow.VersionNumber} of “{workflow.Name}”? Earlier immutable versions remain. A version with a successor cannot be deleted.", $"Elimina la v{workflow.VersionNumber} di “{workflow.Name}”? Le versioni immutabili precedenti restano. Una versione con un successore non può essere eliminata."),
                PrimaryButtonText = T("Delete current leaf", "Elimina l'ultima versione attuale"),
                CloseButtonText = T("Cancel", "Annulla"),
                DefaultButton = ContentDialogButton.Close,
                XamlRoot = XamlRoot
            };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
            try
            {
                await WorkflowClient.Current.DeleteAsync(workflow.Id, CancellationToken.None);
                _status.Text = T("Current workflow leaf deleted; previous version, if any, is current again.", "Ultima versione del workflow eliminata; la versione precedente, se esiste, torna attuale.");
                await RefreshAsync();
            }
            catch (Exception ex) { _status.Text = T("Workflow delete failed: ", "Eliminazione del workflow non riuscita: ") + ex.Message; }
        }

        private static Expander BuildDraftRoleRangeEditor(List<WorkflowStepTemplate> steps, Func<bool> ownsVisit,
            Func<long> editEpoch, Action<WorkflowStepEditor.DraftRoleUndo> accept, out Action invalidate)
        {
            var first = new ComboBox { Header = T("First step", "Primo passaggio") };
            var last = new ComboBox { Header = T("Last step", "Ultimo passaggio") };
            var role = new ComboBox { Header = T("Requested agent role", "Ruolo agente richiesto") };
            var review = new Button { Content = T("Review role changes", "Rivedi modifiche ai ruoli") };
            var apply = new Button { Content = T("Apply reviewed roles", "Applica i ruoli verificati"), IsEnabled = false };
            var status = new TextBlock { TextWrapping = TextWrapping.Wrap };
            var preview = new TextBox
            {
                Header = T("Changed steps (current role → requested role)", "Passaggi modificati (ruolo attuale → ruolo richiesto)"),
                IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MaxHeight = 155,
                Visibility = Visibility.Collapsed
            };
            var editor = new Expander
            {
                Header = T("Change requested role for a draft range", "Cambia il ruolo richiesto per un intervallo della bozza"),
                Content = new StackPanel { Spacing = 6, Children = { first, last, role, review, status, preview, apply } }
            };
            AutomationProperties.SetAutomationId(first, "Workflows_RangeRole_First");
            AutomationProperties.SetAutomationId(last, "Workflows_RangeRole_Last");
            AutomationProperties.SetAutomationId(role, "Workflows_RangeRole_Role");
            AutomationProperties.SetAutomationId(review, "Workflows_RangeRole_Review");
            AutomationProperties.SetAutomationId(preview, "Workflows_RangeRole_Preview");
            AutomationProperties.SetAutomationId(apply, "Workflows_RangeRole_Apply");
            AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
            string RoleLabel(string? value) => value ?? T("Default role", "Ruolo predefinito");
            role.Items.Add(new ComboBoxItem { Content = RoleLabel(null) });
            foreach (string value in WorkflowStepEditor.EditableDraftRoles)
                role.Items.Add(new ComboBoxItem { Content = value, Tag = value });
            for (int i = 1; i <= steps.Count; i++) first.Items.Add(i);

            (int First, int Last, ComboBoxItem Option, WorkflowStepEditor.ReviewedDraftRoleRange Value)? pending = null;
            bool detached = false;
            bool Owns() => !detached && ownsVisit() && editor.IsExpanded;
            void Clear()
            {
                pending = null;
                preview.Text = string.Empty;
                preview.Visibility = Visibility.Collapsed;
                status.Text = string.Empty;
                apply.IsEnabled = false;
            }
            invalidate = Clear;
            first.SelectionChanged += (_, _) =>
            {
                Clear();
                last.SelectedIndex = -1;
                last.Items.Clear();
                if (Owns() && first.SelectedItem is int from)
                    for (int end = from; end <= steps.Count; end++) last.Items.Add(end);
            };
            last.SelectionChanged += (_, _) => Clear();
            role.SelectionChanged += (_, _) => Clear();
            editor.Collapsed += (_, _) => Clear();
            editor.Unloaded += (_, _) => { detached = true; Clear(); };
            review.Click += (_, _) =>
            {
                if (!Owns()) return;
                Clear();
                if (first.SelectedItem is not int from || last.SelectedItem is not int to
                    || role.SelectedItem is not ComboBoxItem option || !role.Items.Contains(option)) return;
                if (WorkflowStepEditor.ReviewDraftRoleRange(steps, from - 1, to - 1, option.Tag as string, editEpoch()) is not { } exact)
                {
                    status.Text = T("There are no reviewed role changes. Check the range, dependencies and existing roles.",
                        "Nessuna modifica ai ruoli da verificare. Controlla l’intervallo, le dipendenze e i ruoli esistenti.");
                    return;
                }
                pending = (from, to, option, exact);
                preview.Text = string.Join("\n", exact.Changes.Select(row =>
                    T("Step ", "Passaggio ") + (row.Index + 1) + ": " + RoleLabel(row.Before) + " → " + RoleLabel(exact.Role)));
                preview.Visibility = Visibility.Visible;
                status.Text = T("Requested roles only. No model will be selected and nothing will be saved or run.",
                    "Solo ruoli richiesti. Non verrà scelto alcun modello, né salvato o eseguito alcunché.");
                apply.IsEnabled = true;
            };
            apply.Click += (_, _) =>
            {
                if (!Owns() || !apply.IsEnabled || pending is not { } exact
                    || !Equals(first.SelectedItem, exact.First) || !Equals(last.SelectedItem, exact.Last)
                    || !ReferenceEquals(role.SelectedItem, exact.Option)) return;
                Clear();
                if (exact.Value.TryApply(steps, Owns(), editEpoch()) is not { } ticket)
                {
                    status.Text = T("The draft changed. Review the range again; no roles were changed.",
                        "La bozza è cambiata. Rivedi l’intervallo: nessun ruolo è stato modificato.");
                    return;
                }
                accept(ticket);
            };
            return editor;
        }

        private static Expander BuildRangeCopyEditor(List<WorkflowStepTemplate> steps, int remaining,
            Func<bool> ownsVisit, Action<WorkflowStepEditor.DuplicatedDraftRange> accept)
        {
            var first = new ComboBox { Header = T("First step", "Primo passaggio") };
            var last = new ComboBox { Header = T("Last step", "Ultimo passaggio") };
            var after = new CheckBox { Content = T("Insert copies immediately after the source range",
                "Inserisci le copie subito dopo l’intervallo sorgente"), IsChecked = false };
            var recheck = new Button { Content = T("Review range copy", "Rivedi copia dell’intervallo"), IsEnabled = false };
            var copyRange = new Button { Content = T("Copy reviewed range", "Copia intervallo verificato"), IsEnabled = false };
            var preview = new TextBlock { TextWrapping = TextWrapping.Wrap };
            AutomationProperties.SetAutomationId(first, "Workflows_CopyRange_First");
            AutomationProperties.SetAutomationId(last, "Workflows_CopyRange_Last");
            AutomationProperties.SetAutomationId(after, "Workflows_CopyRange_After");
            AutomationProperties.SetAutomationId(recheck, "Workflows_CopyRange_Review");
            AutomationProperties.SetAutomationId(copyRange, "Workflows_CopyRange_Apply");
            AutomationProperties.SetAutomationId(preview, "Workflows_CopyRange_Preview");
            AutomationProperties.SetLiveSetting(preview, AutomationLiveSetting.Polite);
            var editor = new Expander
            {
                Header = T("Reuse a range of steps", "Riutilizza un intervallo di passaggi"),
                Content = new StackPanel
                {
                    Spacing = 6,
                    Children =
                    {
                        new TextBlock
                        {
                            Text = T("Copies consecutive steps. Internal inputs point to the copies, and external inputs keep their original sources. Existing consumers keep their original inputs.",
                                "Copia passaggi consecutivi. Gli input interni puntano alle copie e quelli esterni mantengono le sorgenti originali. I passaggi esistenti conservano gli input originali."),
                            TextWrapping = TextWrapping.Wrap
                        },
                        first, last, after, recheck, preview, copyRange
                    }
                }
            };
            (WorkflowStepEditor.DraftRangeCopyReview Review, int First, int Last, bool After)? pending = null;
            bool detached = false;
            bool Owns() => !detached && ownsVisit() && editor.IsExpanded;
            void Clear()
            {
                pending = null;
                copyRange.IsEnabled = false;
                recheck.IsEnabled = false;
                preview.Text = string.Empty;
            }
            void Review(bool expanding = false)
            {
                Clear();
                if (detached || !ownsVisit() || (!expanding && !editor.IsExpanded)
                    || first.SelectedItem is not int from || last.SelectedItem is not int to) return;
                recheck.IsEnabled = true;
                bool immediatelyAfter = after.IsChecked == true;
                if (WorkflowStepEditor.ReviewRangeCopy(steps, from - 1, to - 1, immediatelyAfter) is not { } exact)
                {
                    preview.Text = T("This range cannot be copied in the current draft. Nothing changed.",
                        "Non puoi copiare l’intervallo nella bozza corrente. Non è stato modificato nulla.");
                    return;
                }
                pending = (exact, from, to, immediatelyAfter);
                int destination = exact.Destination + 1;
                preview.Text = T($"Copy steps {from}–{to} starting at draft position {destination}. Nothing will be saved or run.",
                    $"Copia i passaggi {from}–{to} a partire dalla posizione {destination} nella bozza. Nulla verrà salvato o eseguito.");
                copyRange.IsEnabled = true;
            }
            for (int i = 0; i < steps.Count - 1; i++) first.Items.Add(i + 1);
            first.SelectionChanged += (_, _) =>
            {
                Clear();
                last.SelectedIndex = -1;
                last.Items.Clear();
                int start = first.SelectedIndex;
                if (!Owns() || start < 0) return;
                for (int end = start + 1; end < Math.Min(steps.Count, start + remaining); end++)
                    last.Items.Add(end + 1);
            };
            last.SelectionChanged += (_, _) => Review();
            after.Checked += (_, _) => Review();
            after.Unchecked += (_, _) => Review();
            recheck.Click += (_, _) => { if (Owns()) Review(); };
            copyRange.Click += (_, _) =>
            {
                if (!Owns() || !copyRange.IsEnabled || pending is not { } exact
                    || !Equals(first.SelectedItem, exact.First) || !Equals(last.SelectedItem, exact.Last)
                    || (after.IsChecked == true) != exact.After) return;
                Clear();
                if (exact.Review.TryApply(steps) is not { } ticket)
                {
                    recheck.IsEnabled = true;
                    preview.Text = T("The draft changed. Review the range again; no steps were copied.",
                        "La bozza è cambiata. Rivedi l’intervallo: nessun passaggio è stato copiato.");
                    return;
                }
                accept(ticket);
            };
            editor.Expanding += (_, _) => Review(expanding: true);
            editor.Collapsed += (_, _) => Clear();
            editor.Unloaded += (_, _) =>
            {
                detached = true;
                Clear();
            };
            return editor;
        }

        private static List<WorkflowDto> BuildLineage(WorkflowDto leaf, IReadOnlyDictionary<string, WorkflowDto> byId)
        {
            var result = new List<WorkflowDto>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            WorkflowDto? current = leaf;
            while (current != null && seen.Add(current.Id))
            {
                result.Add(current);
                if (string.IsNullOrWhiteSpace(current.PreviousVersionId)
                    || !byId.TryGetValue(current.PreviousVersionId, out WorkflowDto? previous))
                    break;
                current = previous;
            }
            return result;
        }

        private void SetBusy(bool busy, string? message = null)
        {
            _busy.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
            if (!string.IsNullOrWhiteSpace(message)) _status.Text = message;
        }
    }
}
