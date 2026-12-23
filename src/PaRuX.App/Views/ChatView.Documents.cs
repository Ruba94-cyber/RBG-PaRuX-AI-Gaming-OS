using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using PaRuX.Contracts;
using PaRuX.Services;

namespace PaRuX.Views
{
    /// <summary>
    /// Composer control for document questions. All AI interaction stays in this Chat: with "Documents" on, the Core answers from the
    /// folders chosen here, cites the file and page/sheet/slide, answers exact lookups without a model, and says "not enough
    /// information" instead of guessing. The Document search page only manages and searches the index.
    /// </summary>
    public sealed partial class ChatView
    {
        private ToggleSwitch? _documentsSwitch;
        private StackPanel? _documentsSources;
        private TextBlock? _documentsNote;
        private TextBox? _documentsSourceFilter;
        private TextBlock? _documentsSourcePageLabel;
        private Button? _documentsPreviousPage;
        private Button? _documentsNextPage;
        private Button? _documentsAddFolder;
        private readonly List<Button> _documentSkillButtons = new();
        private List<RagSourceDto> _documentsAvailableSources = new List<RagSourceDto>();
        private int _documentsPageIndex;
        private int _documentsSourceLoadGeneration;
        private int _documentsSourceRenderGeneration;
        private bool _documentsScopeRevoked;
        private string? _documentsVisualConversationId;
        private string? _documentsFlyoutOwner;

        private bool DocumentsFlyoutOwnsConversation() =>
            string.Equals(_documentsFlyoutOwner, ChatSession.Current.Conversation.Id, StringComparison.Ordinal);
        private bool _documentsSourceSnapshotCurrent;
        private bool CanEditDocumentSources() =>
            _documentsSourceSnapshotCurrent && DocumentsFlyoutOwnsConversation();
        private int _documentsReadinessGeneration;
        private CancellationTokenSource? _documentsReadinessCancellation;
        private string _documentsReadiness = "unknown";
        private TextBlock? _documentsReadinessNote;

        private static string DT(string en, string it) =>
            System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "it" ? it : en;

        private void InitDocumentsButton()
        {
            if (DocumentsButton == null) return;
            var flyout = new Flyout();
            flyout.Opening += async (s, e) =>
            {
                _documentsFlyoutOwner = ChatSession.Current.Conversation.Id;
                EnsureDocumentsFlyoutContent(flyout);
                await LoadDocumentSourcesAsync();
            };
            flyout.Closed += (_, _) =>
            {
                _documentsFlyoutOwner = null;
                ++_documentsSourceLoadGeneration;
                _documentsSourceSnapshotCurrent = false;
                RenderDocumentSourcePage();
                InvalidateDocumentsReadiness("unknown");
            };
            DocumentsButton.Flyout = flyout;
            UpdateDocumentsButtonVisual();
        }

        private void EnsureDocumentsFlyoutContent(Flyout flyout)
        {
            if (flyout.Content != null)
            {
                if (_documentsSwitch != null) _documentsSwitch.IsOn = ChatDocumentScopeState.Enabled;
                return;
            }
            _documentsSwitch = new ToggleSwitch { Header = DT("Answer from my documents", "Rispondi dai miei documenti"), IsOn = ChatDocumentScopeState.Enabled, MinWidth = 280 };
            AutomationProperties.SetAutomationId(_documentsSwitch, "Chat_Documents_Switch");
            _documentsSwitch.Toggled += async (s, e) =>
            {
                if (!DocumentsFlyoutOwnsConversation()) return;
                // Keep an existing scope, and allow turning it off while a refresh is unconfirmed.
                // Do not turn on the empty=all scope from an unverified folder list.
                if (_documentsSwitch.IsOn && !ChatDocumentScopeState.Enabled && !CanEditDocumentSources())
                {
                    _documentsSwitch.IsOn = false;
                    return;
                }
                ChatDocumentScopeState.SetEnabled(_documentsSwitch.IsOn);
                bool wasRevoked = _documentsScopeRevoked;
                if (_documentsSwitch.IsOn) _documentsScopeRevoked = false;
                UpdateDocumentScopeControls();
                UpdateDocumentsButtonVisual();
                UpdateDocumentScopeSummary();
                if (wasRevoked && !_documentsScopeRevoked)
                    await UpdateDocumentsReadinessAsync();
            };
            _documentsNote = new TextBlock { TextWrapping = TextWrapping.Wrap, Opacity = 0.75, FontSize = 12, MaxWidth = 320 };
            AutomationProperties.SetAutomationId(_documentsNote, "Chat_Documents_Note");
            _documentsSources = new StackPanel { Spacing = 2 };
            AutomationProperties.SetAutomationId(_documentsSources, "Chat_Documents_Sources");
            // A fixed width keeps the flyout content inside the presenter: unconstrained, the wrapping hint and the stretched
            // search box were measured wider than the flyout and were cut off on its right edge.
            var panel = new StackPanel { Spacing = 8, Padding = new Thickness(4), Width = 360 };
            var headerRow = new Grid();
            headerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            headerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Grid.SetColumn(_documentsSwitch, 0);
            var closeFlyoutButton = new Button
            {
                Content = DT("Close", "Chiudi"),
                MinHeight = 32,
                VerticalAlignment = VerticalAlignment.Top
            };
            AutomationProperties.SetAutomationId(closeFlyoutButton, "Chat_Documents_Close_Button");
            closeFlyoutButton.Click += (_, _) => DocumentsButton?.Flyout?.Hide();
            Grid.SetColumn(closeFlyoutButton, 1);
            headerRow.Children.Add(_documentsSwitch);
            headerRow.Children.Add(closeFlyoutButton);
            panel.Children.Add(headerRow);
            if (CorporateMode.IsActive)
            {
                _documentsReadinessNote = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 12 };
                AutomationProperties.SetAutomationId(_documentsReadinessNote, "Chat_Documents_Readiness");
                AutomationProperties.SetLiveSetting(_documentsReadinessNote, AutomationLiveSetting.Polite);
                panel.Children.Add(_documentsReadinessNote);
            }
            panel.Children.Add(new TextBlock
            {
                Text = DT("Select folders to restrict the answer. Turning Documents on with no selection uses all enabled folders.",
                    "Seleziona le cartelle per limitare la risposta. Attivare Documenti senza selezione usa tutte le cartelle attive."),
                FontSize = 12, TextWrapping = TextWrapping.Wrap, Opacity = 0.8
            });
            _documentsSourceFilter = new TextBox
            {
                PlaceholderText = DT("Find a folder by name or path", "Trova una cartella per nome o percorso"),
                MinWidth = 0, MinHeight = 40, HorizontalAlignment = HorizontalAlignment.Stretch
            };
            AutomationProperties.SetAutomationId(_documentsSourceFilter, "Chat_Documents_SourceFilter_TextBox");
            _documentsSourceFilter.TextChanged += (_, _) =>
            {
                _documentsPageIndex = 0;
                RenderDocumentSourcePage();
            };
            panel.Children.Add(_documentsSourceFilter);
            var sourceScroll = new ScrollViewer
            {
                Content = _documentsSources, MaxHeight = 220,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto
            };
            AutomationProperties.SetAutomationId(sourceScroll, "Chat_Documents_Sources_Scroll");
            panel.Children.Add(sourceScroll);
            var pagination = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            _documentsPreviousPage = new Button { Content = DT("Previous", "Precedente"), MinHeight = 40 };
            _documentsNextPage = new Button { Content = DT("Next", "Successiva"), MinHeight = 40 };
            _documentsSourcePageLabel = new TextBlock { VerticalAlignment = VerticalAlignment.Center, FontSize = 12, Opacity = 0.8 };
            AutomationProperties.SetAutomationId(_documentsPreviousPage, "Chat_Documents_PrevPage_Button");
            AutomationProperties.SetAutomationId(_documentsNextPage, "Chat_Documents_NextPage_Button");
            AutomationProperties.SetAutomationId(_documentsSourcePageLabel, "Chat_Documents_Page_Text");
            _documentsPreviousPage.Click += (_, _) => { if (!CanEditDocumentSources()) return; _documentsPageIndex--; RenderDocumentSourcePage(); };
            _documentsNextPage.Click += (_, _) => { if (!CanEditDocumentSources()) return; _documentsPageIndex++; RenderDocumentSourcePage(); };
            pagination.Children.Add(_documentsPreviousPage);
            pagination.Children.Add(_documentsSourcePageLabel);
            pagination.Children.Add(_documentsNextPage);
            panel.Children.Add(pagination);
            panel.Children.Add(_documentsNote);
            _documentsAddFolder = new Button
            {
                Content = DT("Add a folder in Document search", "Aggiungi una cartella in Ricerca documenti"),
                Visibility = Visibility.Collapsed
            };
            AutomationProperties.SetAutomationId(_documentsAddFolder, "Chat_Documents_AddFolder_Button");
            _documentsAddFolder.Click += (_, _) =>
            {
                DocumentsButton?.Flyout?.Hide();
                App.MainWin?.ShowDocumentSearch();
            };
            panel.Children.Add(_documentsAddFolder);
            var skills = new StackPanel { Spacing = 8 };
            skills.Children.Add(SkillButton(DT("Summarize with sources", "Riassumi con le fonti"),
                "Chat_Documents_Skill_Summary",
                DT("Summarize only the retrieved passages relevant to this topic. Cite each key point, explain missing coverage, and do not claim to have read every file. Topic: ",
                   "Riassumi solo i passaggi recuperati pertinenti a questo argomento. Cita ogni punto, indica le parti non coperte e non affermare di aver letto tutti i file. Argomento: ")));
            skills.Children.Add(SkillButton(DT("Compare two versions", "Confronta due versioni"), "Chat_Documents_Skill_Diff", "/diff  |  ", caret: "/diff ".Length));
            skills.Children.Add(SkillButton(DT("List indexed sections", "Elenca le sezioni indicizzate"),
                "Chat_Documents_Skill_Outline", "/outline "));
            skills.Children.Add(SkillButton(DT("Check for contradictions", "Cerca contraddizioni"), "Chat_Documents_Skill_Contradictions", "/contradictions "));
            var skillsSection = GuidanceUi.Advanced(skills, "Chat_Documents_Skills_Expander");
            skillsSection.Header = DT("Work with evidence", "Lavora con le fonti");
            panel.Children.Add(skillsSection);
            flyout.Content = panel;
        }

        /// <summary>Quick action: turns Documents on and puts the command template in the composer for the person to complete and send.</summary>
        private Button SkillButton(string label, string automationId, string template, int? caret = null)
        {
            var button = new Button { Content = label, HorizontalAlignment = HorizontalAlignment.Stretch };
            AutomationProperties.SetAutomationId(button, automationId);
            button.Click += (s, e) =>
            {
                if (!CanEditDocumentSources() || _documentsScopeRevoked) return;
                // Never discard a draft merely because the user chose a shortcut.
                if (InputBox != null && !string.IsNullOrWhiteSpace(InputBox.Text))
                {
                    if (_documentsNote != null)
                        _documentsNote.Text = DT("Send or clear your current draft before inserting this action.",
                            "Invia o cancella la bozza attuale prima di inserire questa azione.");
                    return;
                }
                ChatDocumentScopeState.SetEnabled(true);
                if (_documentsSwitch != null) _documentsSwitch.IsOn = true;
                UpdateDocumentsButtonVisual();
                if (InputBox != null) { InputBox.Text = template; InputBox.Focus(FocusState.Programmatic); InputBox.SelectionStart = Math.Clamp(caret ?? template.Length, 0, template.Length); }
                DocumentsButton?.Flyout?.Hide();
            };
            _documentSkillButtons.Add(button);
            return button;
        }

        internal void DismissOpenFlyouts()
        {
            DocumentsButton?.Flyout?.Hide();
        }

        private void UpdateDocumentsButtonVisual()
        {
            if (DocumentsButton == null) return;
            bool on = ChatDocumentScopeState.Enabled;
            if (on) ThemeUi.Paint(DocumentsButton, Control.BackgroundProperty, "AccentFillColorDefaultBrush");
            else
            {
                ThemeUi.Unpaint(DocumentsButton, Control.BackgroundProperty);
                DocumentsButton.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
            }
            AutomationProperties.SetHelpText(DocumentsButton, on ? "On" : T("Off", "No"));
        }

        /// <summary>Synchronise the existing document toggle after a scoped
        /// Gaming guide handoff; the normal Chat source picker stays authoritative.</summary>
        private void RefreshDocumentScopeForConversation(string? conversationId)
        {
            if (string.Equals(_documentsVisualConversationId, conversationId, StringComparison.Ordinal)) return;
            _documentsVisualConversationId = conversationId;
            _documentsFlyoutOwner = null;
            ++_documentsSourceLoadGeneration;
            _documentsSourceSnapshotCurrent = false;
            _documentsScopeRevoked = false;
            InvalidateDocumentsReadiness("unknown");
            DocumentsButton?.Flyout?.Hide();
            RefreshGuideDocumentScopeVisual();
            RenderDocumentSourcePage();
        }

        public void RefreshGuideDocumentScopeVisual()
        {
            if (_documentsSwitch != null)
                _documentsSwitch.IsOn = ChatDocumentScopeState.Enabled;
            UpdateDocumentsButtonVisual();
            if (_documentsSourceSnapshotCurrent && !_documentsScopeRevoked)
                _ = UpdateDocumentsReadinessAsync();
        }

        private async Task LoadDocumentSourcesAsync()
        {
            if (_documentsSources == null || _documentsNote == null) return;
            int generation = ++_documentsSourceLoadGeneration;
            string owner = ChatSession.Current.Conversation.Id;
            _documentsSourceSnapshotCurrent = false;
            RenderDocumentSourcePage();
            InvalidateDocumentsReadiness("checking");
            if (_documentsAddFolder != null) _documentsAddFolder.Visibility = Visibility.Collapsed;
            _documentsNote.Text = DT("Loading local folders…", "Caricamento delle cartelle locali…");
            bool OwnsSourceRead() => generation == _documentsSourceLoadGeneration && DocumentsFlyoutOwnsConversation()
                && string.Equals(owner, ChatSession.Current.Conversation.Id, StringComparison.Ordinal);

            List<RagSourceDto> sources;
            try
            {
                sources = (await RagClient.Current.ListSourcesAsync(CancellationToken.None))
                    .Where(x => x.Enabled).ToList();
            }
            catch (Exception)
            {
                if (!OwnsSourceRead()) return;
                InvalidateDocumentsReadiness("unknown");
                _documentsNote.Text = DT("Could not verify the local folder list. Reopen this panel to retry.",
                    "Impossibile verificare l’elenco delle cartelle locali. Riapri questo pannello per riprovare.");
                return;
            }

            if (!OwnsSourceRead()) return;
            _documentsAvailableSources = sources;
            _documentsSourceSnapshotCurrent = true;
            ChatDocumentScopeState.SetKnownSources(sources.Select(x => (x.Id, x.FolderPath)));
            // A removed last selected source cannot silently become the
            // wire protocol's empty=all scope.
            if (ChatDocumentScopeState.Prune(sources.Select(x => x.Id)))
            {
                _documentsScopeRevoked = true;
                RefreshGuideDocumentScopeVisual();
            }
            RenderDocumentSourcePage();
            await UpdateDocumentsReadinessAsync();
        }

        private void UpdateDocumentScopeControls()
        {
            bool current = CanEditDocumentSources();
            if (_documentsSwitch != null) _documentsSwitch.IsEnabled = current || ChatDocumentScopeState.Enabled;
            if (_documentsSourceFilter != null) _documentsSourceFilter.IsEnabled = current;
            foreach (Button button in _documentSkillButtons) button.IsEnabled = current && !_documentsScopeRevoked;
        }

        private void RenderDocumentSourcePage()
        {
            if (_documentsSources == null || _documentsSourcePageLabel == null) return;
            int renderGeneration = ++_documentsSourceRenderGeneration;
            _documentsSources.Children.Clear();
            UpdateDocumentScopeControls();
            if (!CanEditDocumentSources())
            {
                if (_documentsPreviousPage != null) _documentsPreviousPage.IsEnabled = false;
                if (_documentsNextPage != null) _documentsNextPage.IsEnabled = false;
                _documentsSourcePageLabel.Text = string.Empty;
                return;
            }

            DocumentSourcePage page = DocumentSourcePicker.Filter(
                _documentsAvailableSources, _documentsSourceFilter?.Text, _documentsPageIndex);
            _documentsPageIndex = page.PageIndex;
            bool OwnsRenderedRows() => renderGeneration == _documentsSourceRenderGeneration
                && CanEditDocumentSources();
            foreach (RagSourceDto source in page.Visible)
            {
                string path = source.FolderPath;
                string label = System.IO.Path.GetFileName(path.TrimEnd('\\', '/')) is { Length: > 0 } name ? name : path;
                var box = new CheckBox { Content = label, IsChecked = ChatDocumentScopeState.IsSelected(source.Id), MinHeight = 36 };
                ToolTipService.SetToolTip(box, path);
                AutomationProperties.SetName(box, path);
                AutomationProperties.SetAutomationId(box, "Chat_Documents_Source_" + source.Id);
                string id = source.Id;
                box.Checked += async (_, _) =>
                {
                    if (!OwnsRenderedRows()) return;
                    ChatDocumentScopeState.SetSource(id, true);
                    _documentsScopeRevoked = false;
                    UpdateDocumentScopeControls();
                    UpdateDocumentScopeSummary();
                    await UpdateDocumentsReadinessAsync();
                };
                box.Unchecked += async (_, _) =>
                {
                    if (!OwnsRenderedRows()) return;
                    bool wasEnabled = ChatDocumentScopeState.Enabled;
                    ChatDocumentScopeState.SetSource(id, false);
                    if (wasEnabled && !ChatDocumentScopeState.Enabled)
                    {
                        _documentsScopeRevoked = true;
                        RefreshGuideDocumentScopeVisual();
                    }
                    UpdateDocumentScopeControls();
                    UpdateDocumentScopeSummary();
                    await UpdateDocumentsReadinessAsync();
                };
                _documentsSources.Children.Add(box);
            }
            if (page.TotalMatches == 0)
                _documentsSources.Children.Add(new TextBlock
                {
                    Text = DT("No matching folder.", "Nessuna cartella corrispondente."),
                    Opacity = 0.8, TextWrapping = TextWrapping.Wrap
                });
            if (_documentsPreviousPage != null) _documentsPreviousPage.IsEnabled = page.PageIndex > 0;
            if (_documentsNextPage != null) _documentsNextPage.IsEnabled = page.PageIndex + 1 < page.PageCount;
            _documentsSourcePageLabel.Text = page.TotalMatches + " · "
                + (page.PageIndex + 1) + "/" + page.PageCount;
            UpdateDocumentScopeSummary();
        }

        private void InvalidateDocumentsReadiness(string state)
        {
            ++_documentsReadinessGeneration;
            _documentsReadinessCancellation?.Cancel();
            _documentsReadiness = state;
            RenderDocumentsReadiness();
        }

        private async Task UpdateDocumentsReadinessAsync()
        {
            if (_documentsReadinessNote == null) return;
            InvalidateDocumentsReadiness("unknown");
            if (!_documentsSourceSnapshotCurrent || _documentsScopeRevoked) return;
            int selected = ChatDocumentScopeState.SelectedCount;
            string[]? ids = selected == 0 ? null : _documentsAvailableSources
                .Where(source => source.Enabled && ChatDocumentScopeState.IsSelected(source.Id))
                .Select(source => source.Id).ToArray();
            if (ids != null && ids.Length != selected)
            {
                InvalidateDocumentsReadiness("scope_unavailable");
                return;
            }

            int generation = _documentsReadinessGeneration;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            _documentsReadinessCancellation = timeout;
            _documentsReadiness = "checking";
            RenderDocumentsReadiness();
            try
            {
                string state = await KnowledgeClient.Current.ChatReadinessAsync(ids, timeout.Token);
                if (generation == _documentsReadinessGeneration && _documentsSourceSnapshotCurrent && !_documentsScopeRevoked)
                    _documentsReadiness = state;
            }
            catch (Exception)
            {
                if (generation == _documentsReadinessGeneration) _documentsReadiness = "unknown";
            }
            finally
            {
                if (ReferenceEquals(_documentsReadinessCancellation, timeout))
                    _documentsReadinessCancellation = null;
                if (generation == _documentsReadinessGeneration) RenderDocumentsReadiness();
            }
        }

        private void RenderDocumentsReadiness()
        {
            if (_documentsReadinessNote == null) return;
            _documentsReadinessNote.Text = _documentsScopeRevoked ? "" : _documentsReadiness switch
            {
                "ready" => DT("At least one folder in this scope has searchable passages. Use the switch to ask from your documents; an answer is not guaranteed.",
                    "Almeno una cartella in questo ambito contiene passaggi ricercabili. Usa l’interruttore per consultare i documenti; non è garantita una risposta."),
                "not_indexed" => DT("No searchable passages in this scope yet. In Document search, index or update a folder, or choose another folder here.",
                    "In questo ambito non ci sono ancora passaggi ricercabili. In Ricerca documenti, indicizza o aggiorna una cartella, oppure scegline un’altra qui."),
                "no_sources" => DT("No enabled folders. Add or enable a folder in Document search.",
                    "Nessuna cartella attiva. Aggiungine o attivane una in Ricerca documenti."),
                "scope_unavailable" => DT("Could not verify this selection. Reopen this panel and check which folders are enabled.",
                    "Impossibile verificare questa selezione. Riapri il pannello e controlla quali cartelle sono attive."),
                "checking" => DT("Checking searchable passages…", "Verifica dei passaggi ricercabili…"),
                _ => DT("Could not verify searchable passages. Reopen this panel to retry.",
                    "Impossibile verificare i passaggi ricercabili. Riapri il pannello per riprovare.")
            };
        }

        private void UpdateDocumentScopeSummary()
        {
            if (_documentsNote == null || !CanEditDocumentSources()) return;
            int selected = ChatDocumentScopeState.SelectedCount;
            if (_documentsAddFolder != null)
                _documentsAddFolder.Visibility = _documentsAvailableSources.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            if (_documentsScopeRevoked)
                _documentsNote.Text = DT(
                    "The last selected folder is no longer in scope. Documents were turned off to prevent searching all folders. Choose a folder and turn Documents on again.",
                    "L'ultima cartella selezionata non è più nell'ambito. Documenti è stato disattivato per evitare di cercare in tutte le cartelle. Scegli una cartella e riattiva Documenti.");
            else if (_documentsAvailableSources.Count == 0)
                _documentsNote.Text = DT("No enabled folder yet. Add one in Document search.",
                    "Nessuna cartella attiva. Aggiungine una in Ricerca documenti.");
            else if (!ChatDocumentScopeState.Enabled)
                _documentsNote.Text = DT("Document answers are off. Turn on the switch to use these sources.",
                    "Le risposte dai documenti sono disattivate. Attiva l'interruttore per usare queste fonti.");
            else if (selected == 0)
                _documentsNote.Text = DT("Using ALL ", "Usando TUTTE le ") + _documentsAvailableSources.Count
                    + DT(" enabled folders. Choose one or more to restrict the scope.",
                        " cartelle attive. Selezionane una o più per limitare l'ambito.");
            else
                _documentsNote.Text = selected + DT(" selected folder(s). Answers must cite the supporting source.",
                    " cartelle selezionate. Le risposte devono citare la fonte.");
        }
    }
}
