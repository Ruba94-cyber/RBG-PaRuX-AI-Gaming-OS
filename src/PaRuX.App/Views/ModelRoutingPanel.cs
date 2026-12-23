using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using PaRuX.Contracts;
using PaRuX.Services;

namespace PaRuX.Views
{
    /// <summary>
    /// Model-intelligence/routing surface. It makes capability, throughput and fit separate,
    /// exposes both one-shot and persistent user overrides, and can collect empirical Capability
    /// Profiler evidence for the exact selected candidate. Backend Race is read-only against an
    /// already-running loopback USER_MANAGED OpenAI-compatible backend.
    /// </summary>
    public sealed class ModelRoutingPanel : UserControl
    {
        private static string T(string en, string it) => PaRuX.Services.UiText.Pick(en, it);
        private readonly ComboBox _role = new ComboBox { MinWidth = 150 };
        private readonly ComboBox _mode = new ComboBox { MinWidth = 190 };
        private readonly ComboBox _installed = new ComboBox { MinWidth = 260, PlaceholderText = T("Choose a model…", "Scegli un modello…") };
        private readonly Button _addInstalled = new Button { Content = T("Add installed model to role", "Aggiungi il modello installato al ruolo"), IsEnabled = false };
        private readonly TextBlock _installedStatus = new TextBlock { TextWrapping = TextWrapping.Wrap, Opacity = 0.78 };
        private readonly ListView _candidates = new ListView { SelectionMode = ListViewSelectionMode.Single, MinHeight = 180, MaxHeight = 420 };
        private readonly TextBlock _status = new TextBlock { TextWrapping = TextWrapping.Wrap, Opacity = 0.78 };
        private readonly ProgressBar _busy = new ProgressBar { IsIndeterminate = true, Visibility = Visibility.Collapsed };
        private readonly TextBox _externalEndpoint = new TextBox { PlaceholderText = "http://127.0.0.1:11434", MinWidth = 260 };
        private readonly TextBox _externalModel = new TextBox { PlaceholderText = T("External model id", "ID del modello esterno"), MinWidth = 240 };
        private readonly CheckBox _sameWeights = new CheckBox { Content = T("Same weights + quantization confirmed", "Stessi pesi + quantizzazione confermati") };
        private readonly CheckBox _sustainedRace = new CheckBox { Content = T("Sustained validation", "Convalida sostenuta") };
        private readonly TextBlock _backendRaceResult = new TextBlock { TextWrapping = TextWrapping.Wrap, Opacity = 0.78 };
        private readonly CheckBox _codingAuto = new CheckBox { Content = T("Choose the coding model automatically from measured local results", "Scegli automaticamente il modello di programmazione dai risultati locali misurati") };
        private readonly TextBlock _codingSelection = new TextBlock { TextWrapping = TextWrapping.Wrap, Opacity = 0.82 };
        private readonly Button _codingDetailsButton = new Button { Content = T("Comparison details", "Dettagli del confronto"), IsEnabled = false };
        private string? _codingDetailsText;
        private bool _codingSelectionLoading;
        private readonly ComboBox _overrideMode = new ComboBox { MinWidth = 240 };
        private readonly ComboBox _overrideModel = new ComboBox { MinWidth = 260, PlaceholderText = T("Choose model for override…", "Scegli il modello per l'override…") };
        private readonly TextBlock _overrideStatus = new TextBlock { TextWrapping = TextWrapping.Wrap, Opacity = 0.82 };
        private readonly Button _saveOverride = new Button { Content = T("Save override", "Salva l'override") };
        private bool _overrideEventsSuppressed;
        private List<CandidateEvidenceDto> _current = new List<CandidateEvidenceDto>();
        private List<ManagedModelInfo> _installedModels = new List<ManagedModelInfo>();
        private bool _candidateEvidenceAvailable;
        private string? _candidateLoadError;

        public ModelRoutingPanel()
        {
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(_role, "ModelRouting_Role_ComboBox");
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(_role, T("Model role", "Ruolo del modello"));
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(_mode, "ModelRouting_Policy_ComboBox");
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(_mode, T("Routing policy", "Politica di instradamento"));
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(_installed, "ModelRouting_InstalledModel_ComboBox");
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(_installed, T("Select a managed model for this role", "Seleziona un modello gestito per questo ruolo"));
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(_candidates, "ModelRouting_Candidates_List");
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(_status, "ModelRouting_Status_Text");
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(_installedStatus, "ModelRouting_InstalledModelStatus_Text");
            foreach (string role in ModelRoleCatalog.TextRoles) _role.Items.Add(role);
            _role.SelectedIndex = 0;
            _role.SelectionChanged += async (_, _) => await RefreshAsync();
            _installed.SelectionChanged += (_, _) => UpdateInstalledStatus(null);

            AddMode(T("Smart · role-aware", "Intelligente · in base al ruolo"), RouteMode.Smart);
            AddMode(T("Quality · capability first", "Qualità · prima le capacità"), RouteMode.Quality);
            AddMode(T("Performance · tok/s first", "Prestazioni · prima i tok/s"), RouteMode.Performance);
            AddMode(T("Low VRAM · smallest compatible", "Poca VRAM · il più piccolo compatibile"), RouteMode.LowVram);
            AddMode(T("Manual · configured assignment", "Manuale · assegnazione configurata"), RouteMode.Manual);
            _mode.SelectedIndex = 0;

            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(_codingAuto, "ModelRouting_CodingAuto_CheckBox");
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(_codingSelection, "ModelRouting_CodingSelection_Text");
            _codingAuto.Checked += async (_, _) => await SetCodingModeAsync(CodingModelSelectionMode.Auto);
            _codingAuto.Unchecked += async (_, _) => await SetCodingModeAsync(CodingModelSelectionMode.Assigned);

#if DEBUG
            if (string.Equals(Environment.GetEnvironmentVariable("PARUX_UI_TESTS"), "1", StringComparison.Ordinal))
            {
                CapabilityOverrideClient.Current = new StubCapabilityOverrideClient();
            }
            else
            {
                CapabilityOverrideClient.Current = new HttpCapabilityOverrideClient();
            }
#else
            CapabilityOverrideClient.Current = new HttpCapabilityOverrideClient();
#endif

            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(_overrideMode, CapabilityOverridePresenter.OverrideComboBoxAutomationId);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(_overrideMode, CapabilityOverridePresenter.Localize(CapabilityOverridePresenter.OverrideComboBoxLabel, PaRuX.Services.UiText.IsItalian));

            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(_overrideModel, CapabilityOverridePresenter.OverrideModelComboBoxAutomationId);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(_overrideModel, CapabilityOverridePresenter.Localize(CapabilityOverridePresenter.OverrideModelComboBoxLabel, PaRuX.Services.UiText.IsItalian));

            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(_overrideStatus, CapabilityOverridePresenter.OverrideStatusTextAutomationId);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(_overrideStatus, CapabilityOverridePresenter.Localize(CapabilityOverridePresenter.OverrideStatusLabel, PaRuX.Services.UiText.IsItalian));

            foreach (CapabilityOverrideOptionPresentation opt in CapabilityOverridePresenter.GetStateOptions(PaRuX.Services.UiText.IsItalian))
            {
                _overrideMode.Items.Add(new ComboBoxItem
                {
                    Content = opt.Label,
                    Tag = opt.Mode
                });
            }
            _overrideMode.SelectedIndex = 0;
            _overrideMode.SelectionChanged += (_, _) => OnOverrideModeSelectionChanged();
            _overrideModel.SelectionChanged += (_, _) => OnOverrideModelSelectionChanged();
            _saveOverride.Click += async (_, _) => await SaveOverrideAsync();

            Content = BuildUi();
            Loaded += async (_, _) => { if (Visibility != Visibility.Visible) return; await RefreshAsync(); await RefreshCodingSelectionAsync(); };
        }

        private UIElement BuildCodingSelectionUi()
        {
            var body = new StackPanel { Spacing = 8 };
            body.Children.Add(new TextBlock
            {
                Text = T("Coding agent model", "Modello dell'agente di programmazione"),
                FontSize = 18,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
            });
            body.Children.Add(new TextBlock
            {
                Text = T("Automatic selection uses measured coding results when enough evidence is available.", "La selezione automatica usa i risultati di programmazione misurati quando ci sono prove sufficienti."),
                TextWrapping = TextWrapping.Wrap, FontSize = 12, Opacity = 0.76
            });
            body.Children.Add(_codingAuto);
            body.Children.Add(_codingSelection);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(
                _codingDetailsButton, "ModelRouting_CodingComparisonDetails_Button");
            _codingDetailsButton.Click += async (_, _) =>
            {
                if (string.IsNullOrWhiteSpace(_codingDetailsText)) return;
                var dialog = new ContentDialog
                {
                    Title = T("Coding model comparison", "Confronto dei modelli di programmazione"),
                    Content = new ScrollViewer
                    {
                        Content = new TextBlock
                        {
                            Text = T("Measured results: verified-task quality 50%, reliability 30%, speed 20%. ", "Risultati misurati: qualità sulle attività verificate 50%, affidabilità 30%, velocità 20%. ")
                                + T("Only fitting models with enough local evidence are compared.\n\n", "Vengono confrontati solo i modelli compatibili con prove locali sufficienti.\n\n")
                                + _codingDetailsText,
                            TextWrapping = TextWrapping.Wrap
                        },
                        MaxHeight = 440
                    },
                    CloseButtonText = T("Close", "Chiudi"),
                    XamlRoot = XamlRoot,
                    MaxWidth = 700
                };
                await dialog.ShowAsync();
            };
            body.Children.Add(_codingDetailsButton);
            return body;
        }

        private async Task RefreshCodingSelectionAsync()
        {
            try
            {
                CodingModelSelectionDto decision = await ModelRoutingClient.Current.GetCodingModelSelectionAsync(CancellationToken.None);
                _codingSelectionLoading = true;
                _codingAuto.IsChecked = decision.Mode == CodingModelSelectionMode.Auto;
                _codingSelectionLoading = false;
                _codingDetailsText = DescribeCodingSelection(decision);
                _codingDetailsButton.IsEnabled = true;
                _codingSelection.Text = T("In use for /code: ", "In uso per /code: ") + (decision.SelectedFileName ?? T("(no coding model assigned)", "(nessun modello di programmazione assegnato)"))
                    + (decision.EffectiveSource == CodingModelSelectionMode.Auto
                        ? T(" · automatic measured choice", " · scelta automatica misurata") : T(" · assigned model", " · modello assegnato"))
                    + "\n" + ModelHubRowPresentation.CompactDescription(
                        PaRuX.Services.ServerNoteText.Localize(decision.ReasonNote, decision.Reason, PaRuX.Services.UiText.IsItalian), 150);
            }
            catch (Exception ex)
            {
                _codingSelectionLoading = false;
                _codingDetailsText = null;
                _codingDetailsButton.IsEnabled = false;
                _codingSelection.Text = T("Coding model selection is unavailable: ", "La selezione del modello di programmazione non è disponibile: ") + ex.Message;
            }
        }

        private async Task SetCodingModeAsync(string mode)
        {
            if (_codingSelectionLoading) return;
            try
            {
                await ModelRoutingClient.Current.SetCodingModelSelectionModeAsync(mode, CancellationToken.None);
            }
            catch (Exception ex)
            {
                _codingSelection.Text = T("Could not change coding model selection: ", "Impossibile cambiare la selezione del modello di programmazione: ") + ex.Message;
                return;
            }
            await RefreshCodingSelectionAsync();
        }

        internal static string DescribeCodingSelection(CodingModelSelectionDto decision)
        {
            bool italian = PaRuX.Services.UiText.IsItalian;
            var text = new System.Text.StringBuilder();
            text.Append(T("In use for /code: ", "In uso per /code: "))
                .Append(decision.SelectedFileName ?? T("(no coding model assigned)", "(nessun modello di programmazione assegnato)"))
                .Append(decision.EffectiveSource == CodingModelSelectionMode.Auto
                    ? T(" · measured choice", " · scelta misurata") : T(" · assigned model", " · modello assegnato"))
                .Append('\n').Append(PaRuX.Services.ServerNoteText.Localize(decision.ReasonNote, decision.Reason, italian));
            foreach (CodingModelScoreDto score in decision.Candidates)
            {
                text.Append('\n').Append("• ").Append(score.FileName).Append(": ")
                    .Append(score.Verified).Append('/').Append(score.Attempts).Append(T(" verified", " verificati"));
                if (score.MedianVerifiedSeconds.HasValue)
                    text.Append(T(", median ", ", mediana ")).Append(score.MedianVerifiedSeconds.Value.ToString("0", System.Globalization.CultureInfo.InvariantCulture)).Append(" s");
                if (score.Utility.HasValue)
                    text.Append(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                        T(", utility {0:0.000} (quality {1:0.00}, reliability {2:0.00}, speed {3:0.00})",
                            ", utilità {0:0.000} (qualità {1:0.00}, affidabilità {2:0.00}, velocità {3:0.00})"),
                        score.Utility.Value, score.Quality, score.Reliability, score.Speed));
                text.Append(" — ").Append(PaRuX.Services.ServerNoteText.CodingStatus(score.Status, italian));
            }
            return text.ToString();
        }

        public async void OnShown()
        {
            // Hidden at startup, so the Loaded-time refresh is skipped; shown-time must load both parts.
            await RefreshAsync();
            await RefreshCodingSelectionAsync();
        }

        private UIElement BuildUi()
        {
            var scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
            var body = new StackPanel
            {
                Spacing = 12,
                Margin = new Thickness(24),
                MaxWidth = 1050,
                HorizontalAlignment = HorizontalAlignment.Stretch
            };
            scroll.Content = body;
            body.Children.Add(new TextBlock
            {
                Text = T("Model Routing", "Instradamento dei modelli"),
                FontSize = 28,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
            });
            body.Children.Add(new TextBlock
            {
                Text = T("Automatic routing is the default. Pick a role or override it when needed.", "L'instradamento automatico è il predefinito. Scegli un ruolo o sostituiscilo quando serve."),
                TextWrapping = TextWrapping.Wrap,
                Opacity = 0.76
            });
            body.Children.Add(GuidanceUi.Intro(WorkspaceGuideIds.Routing));
            body.Children.Add(new Border
            {
                Padding = new Thickness(16),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10),
                Child = BuildCodingSelectionUi()
            });

            var controls = new StackPanel { Spacing = 8 };
            var roleRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            roleRow.Children.Add(new TextBlock { Text = T("Role", "Ruolo"), Width = 56, VerticalAlignment = VerticalAlignment.Center });
            roleRow.Children.Add(_role);
            controls.Children.Add(roleRow);
            var policyRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            policyRow.Children.Add(new TextBlock { Text = T("Policy", "Criterio"), Width = 56, VerticalAlignment = VerticalAlignment.Center });
            policyRow.Children.Add(_mode);
            controls.Children.Add(policyRow);
            var refresh = new Button { Content = T("Refresh evidence", "Aggiorna le evidenze") };
            refresh.Click += async (_, _) => await RefreshAsync();
            controls.Children.Add(refresh);
            body.Children.Add(controls);

            body.Children.Add(new Border
            {
                Padding = new Thickness(16),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10),
                Child = BuildCapabilityOverrideUi()
            });

            var capabilities = new Expander
            {
                Header = T("Advanced capability modes", "Modalità avanzate delle capacità"),
                Content = new CapabilityModesSection(),
                IsExpanded = false
            };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(capabilities, "ModelRouting_Capabilities_Expander");
            body.Children.Add(capabilities);

            var arena = new Expander
            {
                Header = T("Compare models (Arena)", "Confronta i modelli (Arena)"),
                Content = new ModelArenaSection(),
                IsExpanded = false
            };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(arena, "ModelRouting_Arena_Expander");
            body.Children.Add(arena);

            var registration = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            registration.Children.Add(_installed);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(_addInstalled, "ModelRouting_AddInstalledModel_Button");
            _addInstalled.Click += async (_, _) => await AddInstalledCandidateAsync();
            registration.Children.Add(_addInstalled);
            var remove = new Button { Content = T("Remove selected candidate", "Rimuovi il candidato selezionato") };
            remove.Click += async (_, _) => await RemoveSelectedCandidateAsync();
            registration.Children.Add(remove);
            var candidateEditor = new StackPanel { Spacing = 8 };
            candidateEditor.Children.Add(registration);
            candidateEditor.Children.Add(_installedStatus);
            candidateEditor.Children.Add(new TextBlock
            {
                Text = T("Only registered models are considered for the selected role. Downloads never change routing automatically.", "Per il ruolo selezionato vengono considerati solo i modelli registrati. I download non cambiano mai l'instradamento in automatico."),
                TextWrapping = TextWrapping.Wrap,
                FontSize = 12, Opacity = 0.70
            });
            var candidateExpander = new Expander
            {
                Header = T("Manage role candidates", "Gestisci i candidati del ruolo"),
                Content = candidateEditor,
                IsExpanded = false
            };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(candidateExpander, "ModelRouting_Candidates_Expander");
            body.Children.Add(candidateExpander);

            body.Children.Add(_busy);
            body.Children.Add(_candidates);

            var actions = new StackPanel { Spacing = 8 };
            var modelDetailsButton = new Button { Content = T("Model details", "Dettagli del modello") };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(modelDetailsButton, "ModelRouting_CandidateDetails_Button");
            modelDetailsButton.Click += async (_, _) => await ShowSelectedCandidateDetailsAsync();
            actions.Children.Add(modelDetailsButton);
            var immediateActions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            var auto = new Button { Content = T("Use selected policy now", "Usa subito il criterio selezionato") };
            auto.Click += async (_, _) => await ApplyPolicyAsync();
            immediateActions.Children.Add(auto);
            var force = new Button { Content = T("Force selected model now", "Forza subito il modello selezionato") };
            force.Click += async (_, _) => await ForceSelectedAsync();
            immediateActions.Children.Add(force);
            actions.Children.Add(immediateActions);
            var defaultsActions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            var makeDefault = new Button { Content = T("Set as role default", "Imposta come predefinito del ruolo") };
            makeDefault.Click += async (_, _) => await SetSelectedAsRoleDefaultAsync();
            defaultsActions.Children.Add(makeDefault);
            var resetDefault = new Button { Content = T("Reset role default", "Reimposta il predefinito del ruolo") };
            resetDefault.Click += async (_, _) => await ResetRoleDefaultAsync();
            defaultsActions.Children.Add(resetDefault);
            actions.Children.Add(defaultsActions);
            body.Children.Add(actions);

            var evidenceActions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            var profile = new Button { Content = T("Profile selected model", "Profila il modello selezionato") };
            profile.Click += async (_, _) => await ProfileSelectedAsync();
            evidenceActions.Children.Add(profile);
            body.Children.Add(evidenceActions);
            body.Children.Add(new TextBlock
            {
                Text = T("Force applies once. Role defaults remain until reset. Profiling collects local evidence.", "Forza vale una volta. I predefiniti del ruolo restano finché non li reimposti. La profilazione raccoglie prove locali."),
                TextWrapping = TextWrapping.Wrap,
                FontSize = 12,
                Opacity = 0.70
            });
            body.Children.Add(_status);

            var backendRace = new Expander
            {
                Header = T("Advanced: compare runtime backends", "Avanzate: confronta i backend di runtime"),
                Content = BuildBackendRaceUi(),
                IsExpanded = false
            };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(backendRace, "ModelRouting_BackendRace_Expander");
            body.Children.Add(backendRace);
            return scroll;
        }

        private UIElement BuildBackendRaceUi()
        {
            var body = new StackPanel { Spacing = 9 };
            body.Children.Add(new TextBlock
            {
                Text = T("Backend Race · PaRuX vs local OpenAI-compatible runtime", "Gara tra backend · PaRuX contro runtime locale compatibile con OpenAI"),
                FontSize = 18,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
            });
            body.Children.Add(new TextBlock
            {
                Text = T("Select a registered PaRuX candidate above, then compare it with an already-running loopback backend such as Ollama or LM Studio. PaRuX only sends benchmark requests; it never starts, stops, updates or rewrites USER_MANAGED software. A winner is declared only when you confirm the exact same weights and quantization.", "Seleziona sopra un candidato PaRuX registrato, poi confrontalo con un backend loopback già in esecuzione come Ollama o LM Studio. PaRuX invia solo richieste di benchmark; non avvia, ferma, aggiorna né riscrive mai software USER_MANAGED. Un vincitore viene dichiarato solo se confermi esattamente gli stessi pesi e la stessa quantizzazione."),
                TextWrapping = TextWrapping.Wrap,
                FontSize = 12,
                Opacity = 0.72
            });
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            row.Children.Add(_externalEndpoint);
            row.Children.Add(_externalModel);
            body.Children.Add(row);
            var options = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
            options.Children.Add(_sameWeights);
            options.Children.Add(_sustainedRace);
            var run = new Button { Content = T("Run read-only Backend Race", "Esegui la gara tra backend in sola lettura") };
            run.Click += async (_, _) => await RunBackendRaceAsync();
            options.Children.Add(run);
            body.Children.Add(options);
            body.Children.Add(_backendRaceResult);
            return body;
        }

        private void AddMode(string label, string tag) =>
            _mode.Items.Add(new ComboBoxItem { Content = label, Tag = tag });

        private async Task RefreshAsync()
        {
            string role = SelectedRole();
            if (string.IsNullOrWhiteSpace(role)) return;
            _candidateEvidenceAvailable = false;
            _addInstalled.IsEnabled = false;
            _installed.IsEnabled = false;
            SetBusy(true, "Loading real candidate evidence…");

#if DEBUG
            if (string.Equals(Environment.GetEnvironmentVariable("PARUX_UI_TESTS"), "1", StringComparison.Ordinal)
                && Environment.GetEnvironmentVariable("PARUX_UI_TEST_MODEL_ROUTING") is string fixture
                && fixture.Length > 0)
            {
                _current = new List<CandidateEvidenceDto>();
                _candidateEvidenceAvailable = fixture != "candidate-error";
                _candidateLoadError = _candidateEvidenceAvailable ? null : "Candidate evidence request failed (fixture).";
                _installedModels = fixture is "models" or "candidate-error"
                    ? new List<ManagedModelInfo>
                    {
                        new ManagedModelInfo
                        {
                            FileName = "managed-fixture.gguf",
                            FilePath = @"C:\PaRuX-UiTest\managed-fixture.gguf",
                            Alias = "Routing fixture"
                        }
                    }
                    : new List<ManagedModelInfo>();
                RenderInstalledPicker();
                RenderCandidates();
                _status.Text = "Test fixture loaded.";
                UpdateInstalledStatus(null);
                await RefreshOverrideAsync(role);
                SetBusy(false, _status.Text);
                return;
            }
#endif

            string? candidateError = null;
            string? installedError = null;
            try
            {
                Task<(CandidatePoolResponse? Value, string? Error)> candidatesTask = LoadCandidatesAsync(role);
                Task<(List<ManagedModelInfo>? Value, string? Error)> installedTask = LoadInstalledModelsAsync();
                await Task.WhenAll(candidatesTask, installedTask);
                var candidates = await candidatesTask;
                candidateError = candidates.Error;
                _candidateEvidenceAvailable = candidateError == null;
                _candidateLoadError = candidateError;
                _current = candidates.Value?.Candidates ?? new List<CandidateEvidenceDto>();
                var installed = await installedTask;
                installedError = installed.Error;
                _installedModels = installed.Value ?? new List<ManagedModelInfo>();

                RenderInstalledPicker();
                RenderCandidates();
                UpdateInstalledStatus(installedError);
                await RefreshOverrideAsync(role);
                _status.Text = candidateError != null
                    ? candidateError.Contains("401", StringComparison.Ordinal)
                        ? T("PaRuX Core rejected its saved local credentials (HTTP 401). ", "PaRuX Core ha rifiutato le sue credenziali locali salvate (HTTP 401). ") + candidateError
                        : T("Candidate evidence could not be loaded: ", "Impossibile caricare le evidenze dei candidati: ") + candidateError
                    : _current.Count == 0
                        ? T("No registered candidates for ", "Nessun candidato registrato per ") + role + T(". Choose an installed GGUF above and add it to this role.", ". Scegli sopra un GGUF installato e aggiungilo a questo ruolo.")
                        : _current.Count + T(" candidate(s). Capability and throughput are shown independently.", " candidati. Capacità e velocità sono mostrate separatamente.");
            }
            catch (Exception ex)
            {
                _candidateEvidenceAvailable = false;
                _addInstalled.IsEnabled = false;
                _installed.IsEnabled = false;
                _status.Text = T("Model routing refresh failed: ", "Aggiornamento dell'instradamento dei modelli non riuscito: ") + ex.Message;
            }
            finally { SetBusy(false, _status.Text); }
        }

        private static async Task<(CandidatePoolResponse? Value, string? Error)> LoadCandidatesAsync(string role)
        {
            try
            {
                return (await ModelRoutingClient.Current.GetCandidatesAsync(role, CancellationToken.None), null);
            }
            catch (Exception ex) { return (null, ex.Message); }
        }

        private static async Task<(List<ManagedModelInfo>? Value, string? Error)> LoadInstalledModelsAsync()
        {
            try
            {
                return (await ModelDownloadClient.Current.ListManagedModelsAsync(CancellationToken.None), null);
            }
            catch (Exception ex) { return (null, ex.Message); }
        }

        private void UpdateInstalledStatus(string? error)
        {
            if (!_candidateEvidenceAvailable)
            {
                _installedStatus.Text = T("Model selection is disabled until candidate evidence loads. ", "La selezione del modello è disabilitata finché le evidenze dei candidati non si caricano. ")
                    + (_candidateLoadError ?? error ?? T("Refresh this view to retry.", "Aggiorna questa vista per riprovare."));
                return;
            }
            if (error != null)
            {
                _installedStatus.Text = error.Contains("401", StringComparison.Ordinal)
                    ? T("PaRuX Core rejected its saved local credentials (HTTP 401). ", "PaRuX Core ha rifiutato le sue credenziali locali salvate (HTTP 401). ") + error
                    : T("Installed models could not be loaded: ", "Impossibile caricare i modelli installati: ") + error;
                return;
            }

            _installedStatus.Text = _installed.Items.Count == 0
                ? T("No unassigned managed GGUF models are available for this role. Import or install a model in Model Hub, or choose another role.", "Nessun modello GGUF gestito non assegnato è disponibile per questo ruolo. Importa o installa un modello nel Model Hub, oppure scegli un altro ruolo.")
                : _installed.Items.Count + T(" installed model(s) available for this role.", " modelli installati disponibili per questo ruolo.");
        }

        private void RenderInstalledPicker()
        {
            string? previous = (_installed.SelectedItem as ComboBoxItem)?.Tag as string;
            _installed.Items.Clear();
            HashSet<string> registered = _current.Select(c => c.FileName).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (ManagedModelInfo model in _installedModels
                .Where(model => !registered.Contains(model.FileName))
                .OrderBy(model => model.Alias ?? model.FileName, StringComparer.OrdinalIgnoreCase))
            {
                var item = new ComboBoxItem
                {
                    Content = string.IsNullOrWhiteSpace(model.Alias) ? model.FileName : model.Alias,
                    Tag = model.FileName
                };
                ToolTipService.SetToolTip(item, model.FileName + " · " + model.Quantization
                    + (model.LastBenchmarkTokensPerSecond.HasValue
                        ? " · " + model.LastBenchmarkTokensPerSecond.Value.ToString("0.0") + T(" tok/s", " tok/s") : string.Empty));
                string key = string.Concat(model.FileName.Select(character => char.IsLetterOrDigit(character) ? character : '_'));
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(item, "ModelRouting_InstalledModel_" + key + "_Item");
                _installed.Items.Add(item);
                if (string.Equals(previous, model.FileName, StringComparison.OrdinalIgnoreCase))
                    _installed.SelectedItem = item;
            }
            if (_installed.SelectedIndex < 0 && _installed.Items.Count > 0) _installed.SelectedIndex = 0;
            _installed.IsEnabled = _candidateEvidenceAvailable && _installed.Items.Count > 0;
            _addInstalled.IsEnabled = _installed.IsEnabled;
        }

        private void RenderCandidates()
        {
            string? previous = (_candidates.SelectedItem as ListViewItem)?.Tag is CandidateEvidenceDto prior
                ? prior.FileName : null;
            _candidates.Items.Clear();
            foreach (CandidateEvidenceDto candidate in _current
                .OrderByDescending(c => c.IntelligenceScore ?? -1)
                .ThenBy(c => c.FileName, StringComparer.OrdinalIgnoreCase))
            {
                ManagedModelInfo? installed = _installedModels.FirstOrDefault(m =>
                    string.Equals(m.FileName, candidate.FileName, StringComparison.OrdinalIgnoreCase));
                string label = ModelHubRowPresentation.CompactManualLabel(installed?.Alias, candidate.FileName);
                string speed = CandidateSpeedLabel(candidate);
                string fit = candidate.HardwareCompatible switch
                {
                    true => "Fits this PC",
                    false => "Hardware mismatch",
                    _ => "Fit unknown"
                };
                string status = candidate.IsCurrentAssignment ? " · Assigned" : string.Empty;
                if (candidate.IsCurrentlyLoaded) status += " · Loaded";

                var item = new ListViewItem { Tag = candidate };
                var stack = new StackPanel { Spacing = 3, Padding = new Thickness(2, 4, 2, 4) };
                var title = new TextBlock
                {
                    Text = label + status,
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                    TextWrapping = TextWrapping.Wrap,
                    MaxLines = 2,
                    TextTrimming = TextTrimming.CharacterEllipsis
                };
                ToolTipService.SetToolTip(title, candidate.FileName);
                stack.Children.Add(title);
                stack.Children.Add(new TextBlock
                {
                    Text = speed + " · " + fit,
                    FontSize = 12,
                    Opacity = 0.76,
                    TextWrapping = TextWrapping.Wrap
                });
                item.Content = stack;
                _candidates.Items.Add(item);
                if (string.Equals(previous, candidate.FileName, StringComparison.OrdinalIgnoreCase))
                    _candidates.SelectedItem = item;
            }
            if (_candidates.SelectedIndex < 0 && _candidates.Items.Count > 0) _candidates.SelectedIndex = 0;
        }

        private async Task ShowSelectedCandidateDetailsAsync()
        {
            CandidateEvidenceDto? candidate = SelectedCandidate();
            if (candidate == null)
            {
                _status.Text = T("Select a registered model first.", "Seleziona prima un modello registrato.");
                return;
            }

            ManagedModelInfo? installed = _installedModels.FirstOrDefault(m =>
                string.Equals(m.FileName, candidate.FileName, StringComparison.OrdinalIgnoreCase));
            string estimatedCapability = candidate.IntelligenceScore.HasValue
                ? (candidate.IntelligenceScore.Value * 100).ToString("0.0") + T("% (estimated)", "% (stimata)")
                : T("Estimate unavailable", "Stima non disponibile");
            string? historicalCapability = candidate.HistoricalCapabilityScore is double history
                ? (history * 100).ToString("0.0") + T("% (path history; not used for routing)", "% (storico del percorso; non usato per la selezione)")
                : candidate.CapabilityScore is double legacy
                    ? (legacy * 100).ToString("0.0") + T("% (legacy profile; file not verified)", "% (profilo precedente; file non verificato)")
                    : null;
            string speed = CandidateSpeedLabel(candidate);
            string fit = candidate.HardwareCompatible switch
            {
                true => "Compatible",
                false => "Incompatible",
                _ => "Unknown"
            };

            var details = new StackPanel { Spacing = 10 };
            void AddDetail(string label, string? value)
            {
                var section = new StackPanel { Spacing = 3 };
                section.Children.Add(new TextBlock
                {
                    Text = label,
                    FontSize = 12,
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
                });
                section.Children.Add(new TextBlock
                {
                    Text = string.IsNullOrWhiteSpace(value) ? T("Unknown", "Sconosciuto") : value,
                    TextWrapping = TextWrapping.Wrap,
                    IsTextSelectionEnabled = true
                });
                details.Children.Add(section);
            }
            AddDetail("Model file", candidate.FileName);
            AddDetail("Quantization", installed?.Quantization);
            AddDetail("Parameter size", candidate.ParameterBillions.HasValue
                ? candidate.ParameterBillions.Value.ToString("0.#") + "B" : null);
            AddDetail("Hardware compatibility", fit);
            AddDetail(T("Capability estimate", "Stima delle capacità"), estimatedCapability);
            AddDetail(T("Previous capability profile", "Storico delle capacità"), historicalCapability);
            AddDetail(T("Speed evidence", "Evidenza velocità"), speed);
            AddDetail("Capability evidence", candidate.IntelligenceEvidence);

            var dialog = new ContentDialog
            {
                Title = ModelHubRowPresentation.CompactManualLabel(installed?.Alias, candidate.FileName),
                Content = new ScrollViewer
                {
                    Content = details,
                    MaxHeight = 440,
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto
                },
                CloseButtonText = T("Close", "Chiudi"),
                DefaultButton = ContentDialogButton.Close,
                XamlRoot = XamlRoot
            };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(dialog, "ModelRouting_CandidateDetails_Dialog");
            await dialog.ShowAsync();
        }

        private CandidateEvidenceDto? SelectedCandidate() =>
            _candidates.SelectedItem is ListViewItem item && item.Tag is CandidateEvidenceDto selected ? selected : null;

        private async Task AddInstalledCandidateAsync()
        {
            if (!_candidateEvidenceAvailable)
            {
                _status.Text = T("Candidate evidence is unavailable; refresh before adding a model to this role.", "Le evidenze dei candidati non sono disponibili; aggiorna prima di aggiungere un modello a questo ruolo.");
                return;
            }
            if (_installed.SelectedItem is not ComboBoxItem item || item.Tag is not string fileName)
            {
                _status.Text = T("No unregistered installed GGUF is selected.", "Nessun GGUF installato non registrato è selezionato.");
                return;
            }
            try
            {
                await ModelRoutingClient.Current.AddCandidateAsync(SelectedRole(), fileName, CancellationToken.None);
                _status.Text = fileName + T(" added to role ", " aggiunto al ruolo ") + SelectedRole() + ".";
                await RefreshAsync();
            }
            catch (Exception ex) { _status.Text = T("Could not add candidate: ", "Impossibile aggiungere il candidato: ") + ex.Message; }
        }

        private async Task RemoveSelectedCandidateAsync()
        {
            CandidateEvidenceDto? selected = SelectedCandidate();
            if (selected == null) { _status.Text = T("Select a candidate first.", "Seleziona prima un candidato."); return; }
            try
            {
                await ModelRoutingClient.Current.RemoveCandidateAsync(SelectedRole(), selected.FileName, CancellationToken.None);
                _status.Text = selected.FileName + T(" removed from role ", " rimosso dal ruolo ") + SelectedRole() + ".";
                await RefreshAsync();
            }
            catch (Exception ex) { _status.Text = T("Could not remove candidate: ", "Impossibile rimuovere il candidato: ") + ex.Message; }
        }

        private async Task ApplyPolicyAsync()
        {
            string role = SelectedRole();
            string mode = SelectedMode();
            SetBusy(true, "Applying " + mode + " routing for " + role + "…");
            try
            {
                RouteDecisionDto result = await ModelRoutingClient.Current.ResolveAsync(role, mode, null, CancellationToken.None);
                _status.Text = Describe(result);
                await RefreshAsync();
            }
            catch (Exception ex) { _status.Text = T("Routing failed: ", "Instradamento non riuscito: ") + ex.Message; }
            finally { SetBusy(false, _status.Text); }
        }

        private async Task ForceSelectedAsync()
        {
            CandidateEvidenceDto? selected = SelectedCandidate();
            if (selected == null) { _status.Text = T("Select a registered candidate first.", "Seleziona prima un candidato registrato."); return; }

            string role = SelectedRole();
            var dialog = new ContentDialog
            {
                Title = T("Force this model?", "Forzare questo modello?"),
                Content = T("The next eligible ordinary text message without attachments will use this local model once. If this conversation has earlier attachments, start a new chat first. Comic inference is paused while this selection is pending. Visual turns and external providers cannot use this forced route.\n\n", "Il prossimo messaggio di testo normale idoneo e senza allegati userà questo modello locale una volta. Se questa conversazione ha allegati precedenti, avvia prima una nuova chat. L’inferenza per i fumetti è sospesa finché il modello resta in coda. I turni visivi e i provider esterni non possono usare questo instradamento forzato.\n\n")
                    + selected.FileName + T("\n\nIf it does not fit or cannot start, PaRuX will fail instead of silently substituting another model.", "\n\nSe non entra o non riesce ad avviarsi, PaRuX fallirà invece di sostituire in silenzio un altro modello."),
                PrimaryButtonText = T("Force model", "Forza il modello"),
                CloseButtonText = T("Cancel", "Annulla"),
                DefaultButton = ContentDialogButton.Primary,
                XamlRoot = XamlRoot
            };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

            SetBusy(true, "Forcing " + selected.FileName + "…");
            try
            {
                ModelRoutingClient.Current.QueueForcedNextChat(role, selected.FileName);
                _status.Text = selected.FileName + T(" is queued for the next eligible ordinary text message with the ", " è in coda per il prossimo messaggio di testo normale idoneo con il ruolo ") + role + T(" role.", " .");
            }
            catch (Exception ex) { _status.Text = T("Forced model failed: ", "Modello forzato non riuscito: ") + ex.Message; }
            finally { SetBusy(false, _status.Text); }
        }

        private async Task SetSelectedAsRoleDefaultAsync()
        {
            CandidateEvidenceDto? selected = SelectedCandidate();
            if (selected == null) { _status.Text = T("Select a registered candidate first.", "Seleziona prima un candidato registrato."); return; }
            string role = SelectedRole();
            try
            {
                SetBusy(true, "Persisting " + selected.FileName + " as " + role + " default…");
                await ModelRolesClient.Current.SetRoleAsync(role, selected.FilePath, CancellationToken.None);
                RouteDecisionDto loaded = await ModelRoutingClient.Current.ResolveAsync(
                    role, RouteMode.Manual, selected.FileName, CancellationToken.None);
                if (!loaded.Success) throw new InvalidOperationException(loaded.Message);
                _status.Text = selected.FileName + T(" is now the persistent default for ", " è ora il predefinito persistente per ") + role
                    + (role == "standard" ? T(" and therefore ordinary Chat.", " e quindi per la Chat ordinaria.") : ".");
                await RefreshAsync();
            }
            catch (Exception ex) { _status.Text = T("Could not persist role default: ", "Impossibile rendere persistente il predefinito del ruolo: ") + ex.Message; }
            finally { SetBusy(false, _status.Text); }
        }

        private async Task ResetRoleDefaultAsync()
        {
            string role = SelectedRole();
            try
            {
                SetBusy(true, "Resetting " + role + " to its built-in/default assignment…");
                ModelRoleStatus reset = await ModelRolesClient.Current.ResetRoleAsync(role, CancellationToken.None);
                _status.Text = role + T(" reset to ", " reimpostato su ") + (string.IsNullOrWhiteSpace(reset.ModelPath) ? T("its default engine", "il suo motore predefinito") : Path.GetFileName(reset.ModelPath)) + ".";
                await RefreshAsync();
            }
            catch (Exception ex) { _status.Text = T("Could not reset role default: ", "Impossibile reimpostare il predefinito del ruolo: ") + ex.Message; }
            finally { SetBusy(false, _status.Text); }
        }

        private async Task ProfileSelectedAsync()
        {
            CandidateEvidenceDto? selected = SelectedCandidate();
            if (selected == null) { _status.Text = T("Select a registered candidate first.", "Seleziona prima un candidato registrato."); return; }
            string role = SelectedRole();
            SetBusy(true, "Loading exact model before capability profiling…");
            try
            {
                RouteDecisionDto loaded = await ModelRoutingClient.Current.ResolveAsync(
                    role, RouteMode.Manual, selected.FileName, CancellationToken.None);
                if (!loaded.Success) throw new InvalidOperationException(loaded.Message);

                CapabilityProfileRunDto started = await CapabilityProfilerClient.Current.StartRunAsync(CancellationToken.None);
                CapabilityProfileRunDetailDto final = await CapabilityProfilerClient.Current.WaitForRunAsync(
                    started.Id,
                    detail =>
                    {
                        int passed = detail.Results.Count(result => result.Passed);
                        _ = DispatcherQueue.TryEnqueue(() =>
                            _status.Text = T("Capability profiling ", "Profilazione delle capacità ") + selected.FileName + " · " + passed + "/" + detail.Results.Count + T(" passed so far…", " superate finora…"));
                    },
                    CancellationToken.None);

                if (final.Run.Status != CapabilityProfileRunStatus.Completed)
                    throw new InvalidOperationException(final.Run.Error ?? "Capability profiling did not complete.");
                if (!PathsEqual(final.Run.ModelPath, selected.FilePath))
                    throw new InvalidOperationException("The active model changed before the profiler captured it; PaRuX discarded this result for the selected candidate.");

                int total = final.Results.Count;
                int pass = final.Results.Count(result => result.Passed);
                string categories = string.Join(", ", final.Results.Select(result =>
                    result.Category + "=" + (result.Passed ? "pass" : "fail")));
                _status.Text = selected.FileName + T(" empirical capability: ", " capacità empirica: ") + pass + "/" + total
                    + (total > 0 ? " (" + (100.0 * pass / total).ToString("0.0") + "%)" : string.Empty)
                    + " · " + categories;
                await RefreshAsync();
            }
            catch (Exception ex) { _status.Text = T("Capability profiling failed: ", "Profilazione delle capacità non riuscita: ") + ex.Message; }
            finally { SetBusy(false, _status.Text); }
        }

        private async Task RunBackendRaceAsync()
        {
            CandidateEvidenceDto? selected = SelectedCandidate();
            if (selected == null) { _backendRaceResult.Text = T("Select the PaRuX candidate to benchmark first.", "Seleziona prima il candidato PaRuX da misurare."); return; }
            string endpoint = (_externalEndpoint.Text ?? string.Empty).Trim();
            string externalModel = (_externalModel.Text ?? string.Empty).Trim();
            if (endpoint.Length == 0 || externalModel.Length == 0)
            {
                _backendRaceResult.Text = T("Enter the loopback endpoint and exact external model id.", "Inserisci l'endpoint loopback e l'ID esatto del modello esterno.");
                return;
            }

            SetBusy(true, "Running read-only Backend Race…");
            _backendRaceResult.Text = T("Measuring both serving paths…", "Misurazione di entrambi i percorsi di servizio…");
            try
            {
                RuntimeBackendRaceResult result = await ModelRoutingClient.Current.RunBackendRaceAsync(
                    new RuntimeBackendRaceRequest
                    {
                        ManagedModelPath = selected.FilePath,
                        Workload = WorkloadForRole(SelectedRole()),
                        ExternalEndpoint = endpoint,
                        ExternalModel = externalModel,
                        SameWeightsConfirmed = _sameWeights.IsChecked == true,
                        SustainedValidation = _sustainedRace.IsChecked == true
                    }, CancellationToken.None);
                _backendRaceResult.Text = RenderBackendRace(result);
            }
            catch (Exception ex) { _backendRaceResult.Text = T("Backend Race failed: ", "Gara tra backend non riuscita: ") + ex.Message; }
            finally { SetBusy(false, _status.Text); }
        }

        private static string RenderBackendRace(RuntimeBackendRaceResult result)
        {
            var lines = new List<string>();
            foreach (RuntimeBackendRaceCandidateDto candidate in result.Candidates)
            {
                string metrics = candidate.Status == "completed"
                    ? (candidate.DecodeTokensPerSecond?.ToString("0.0") ?? "?") + " decode tok/s"
                        + (candidate.TimeToFirstTokenMilliseconds.HasValue ? " · TTFT " + candidate.TimeToFirstTokenMilliseconds.Value.ToString("0") + " ms" : string.Empty)
                        + (candidate.PromptTokensPerSecond.HasValue ? " · prompt " + candidate.PromptTokensPerSecond.Value.ToString("0") + " tok/s" : string.Empty)
                        + (candidate.SustainedDecodeTokensPerSecond.HasValue ? " · sustained " + candidate.SustainedDecodeTokensPerSecond.Value.ToString("0.0") : string.Empty)
                    : candidate.Status + (string.IsNullOrWhiteSpace(candidate.Error) ? string.Empty : " · " + candidate.Error);
                lines.Add(candidate.Backend + " · " + candidate.Model + " · " + metrics);
            }
            lines.Add(result.Winner == null ? "Winner: not declared" : "Winner: " + result.Winner);
            lines.Add(result.Explanation);
            return string.Join("\n", lines);
        }

        private static string WorkloadForRole(string role) => role switch
        {
            "coding" => "coding",
            "reasoning" or "planner" or "reviewer" => "long-context",
            _ => "chat"
        };

        private static bool PathsEqual(string a, string b)
        {
            try { return string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase); }
            catch { return string.Equals(a, b, StringComparison.OrdinalIgnoreCase); }
        }

        private static string CandidateSpeedLabel(CandidateEvidenceDto candidate) =>
            candidate.BenchmarkTokensPerSecond is { } speed
                ? speed.ToString("0.0") + " tok/s" + (candidate.BenchmarkIsHistorical
                    ? T(" (historical, path only)", " (storico, solo percorso)") : string.Empty)
                : T("Speed not measured", "Velocità non misurata");

        private static string Describe(RouteDecisionDto result)
        {
            string model = string.IsNullOrWhiteSpace(result.ModelPath)
                ? "no model" : Path.GetFileName(result.ModelPath);
            string quality = result.SelectedIntelligenceScore.HasValue
                ? result.Mode == RouteMode.Smart
                    ? T(" · capability ranking score ", " · punteggio di idoneità ") + result.SelectedIntelligenceScore.Value.ToString("0.000")
                    : " · capability " + (result.SelectedIntelligenceScore.Value * 100).ToString("0.0") + "%"
                : string.Empty;
            string speed = result.SelectedBenchmarkTokensPerSecond.HasValue
                ? " · " + result.SelectedBenchmarkTokensPerSecond.Value.ToString("0.0") + " tok/s"
                    + (result.SelectedBenchmarkIsHistorical ? T(" (historical)", " (storico)") : string.Empty)
                : string.Empty;
            return (result.Success ? "Selected " : "Selection failed for ") + model
                + quality + speed + "\n" + (result.SelectionReason ?? result.Message)
                + (result.SelectionReason == null ? string.Empty : "\n" + result.Message);
        }

        private string SelectedRole() => _role.SelectedItem as string ?? "standard";

        private string SelectedMode() =>
            _mode.SelectedItem is ComboBoxItem item && item.Tag is string value ? value : RouteMode.Smart;

        private void SetBusy(bool busy, string message)
        {
            _busy.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
            if (!string.IsNullOrWhiteSpace(message)) _status.Text = message;
        }
    
        private UIElement BuildCapabilityOverrideUi()
        {
            var panel = new StackPanel { Spacing = 8 };
            panel.Children.Add(new TextBlock
            {
                Text = T("Advanced capability overrides", "Override avanzati delle capacità"),
                FontSize = 16,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
            });
            panel.Children.Add(new TextBlock
            {
                Text = T("Configure a scoped routing override for this role: Automatic (PaRuX decides), Prefer (compatible model with fallback), or Force (strict model, fails if incompatible).", "Configura un override di instradamento limitato per questo ruolo: Automatico (decide PaRuX), Preferisci (modello compatibile con ripiego) o Forza (modello rigido, fallisce se incompatibile)."),
                TextWrapping = TextWrapping.Wrap,
                FontSize = 12,
                Opacity = 0.72
            });

            var controlsRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            controlsRow.Children.Add(new TextBlock { Text = CapabilityOverridePresenter.Localize(CapabilityOverridePresenter.OverrideComboBoxLabel, PaRuX.Services.UiText.IsItalian), VerticalAlignment = VerticalAlignment.Center });
            controlsRow.Children.Add(_overrideMode);
            controlsRow.Children.Add(new TextBlock { Text = CapabilityOverridePresenter.Localize(CapabilityOverridePresenter.OverrideModelComboBoxLabel, PaRuX.Services.UiText.IsItalian), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 0, 0) });
            controlsRow.Children.Add(_overrideModel);
            controlsRow.Children.Add(_saveOverride);
            panel.Children.Add(controlsRow);

            panel.Children.Add(_overrideStatus);

            panel.SizeChanged += (_, e) =>
            {
                if (e.NewSize.Width < 680)
                {
                    controlsRow.Orientation = Orientation.Vertical;
                }
                else
                {
                    controlsRow.Orientation = Orientation.Horizontal;
                }
            };

            return panel;
        }

        private void OnOverrideModeSelectionChanged()
        {
            if (_overrideEventsSuppressed) return;
            string mode = SelectedOverrideMode();
            bool requiresModel = CapabilityOverridePresenter.RequiresModelSelection(mode);
            _overrideModel.IsEnabled = requiresModel;

            string? selectedModel = SelectedOverrideModel();
            CapabilityOverridePresentation pres = CapabilityOverridePresenter.Present(mode, selectedModel, italian: PaRuX.Services.UiText.IsItalian);
            _overrideStatus.Text = pres.StatusText;
        }

        private void OnOverrideModelSelectionChanged()
        {
            if (_overrideEventsSuppressed) return;
            string mode = SelectedOverrideMode();
            string? selectedModel = SelectedOverrideModel();
            CapabilityOverridePresentation pres = CapabilityOverridePresenter.Present(mode, selectedModel, italian: PaRuX.Services.UiText.IsItalian);
            _overrideStatus.Text = pres.StatusText;
        }

        private async Task SaveOverrideAsync()
        {
            string role = SelectedRole();
            string mode = SelectedOverrideMode();
            string? selectedModel = SelectedOverrideModel();

            CapabilityOverrideValidationResult validation = CapabilityOverridePresenter.Validate(mode, selectedModel, PaRuX.Services.UiText.IsItalian);
            if (!validation.IsValid)
            {
                _overrideStatus.Text = validation.ErrorMessage ?? T("Invalid override selection.", "Selezione dell'override non valida.");
                return;
            }

            if (CapabilityOverridePresenter.RequiresConfirmation(mode))
            {
                var dialog = new ContentDialog
                {
                    Title = CapabilityOverridePresenter.Localize(CapabilityOverridePresenter.ForceConfirmationTitle, PaRuX.Services.UiText.IsItalian),
                    Content = CapabilityOverridePresenter.Localize(CapabilityOverridePresenter.ForceWarningText, PaRuX.Services.UiText.IsItalian) + "\n\n"
                        + T("Requests for ", "Le richieste per ") + role + T(" will use only ", " useranno solo ") + selectedModel
                        + T(" and will fail rather than use another model if it cannot run.\n\nAre you sure you want to force this model?", " e falliranno invece di usare un altro modello se non può girare.\n\nVuoi davvero forzare questo modello?"),
                    PrimaryButtonText = T("Force model", "Forza il modello"),
                    CloseButtonText = T("Cancel", "Annulla"),
                    DefaultButton = ContentDialogButton.Primary,
                    XamlRoot = XamlRoot
                };
                if (await dialog.ShowAsync() != ContentDialogResult.Primary)
                {
                    _overrideStatus.Text = T("Force override cancelled.", "Override forzato annullato.");
                    return;
                }
            }

            SetBusy(true, "Saving capability override for " + role + "…");
            try
            {
                var request = new SetScopedRoutingOverrideRequest
                {
                    Mode = mode,
                    ManagedFileName = CapabilityOverridePresenter.RequiresModelSelection(mode) ? selectedModel : null
                };

                await CapabilityOverrideClient.Current.SetOverrideAsync(
                    role, CapabilityOverridePresenter.DefaultProfile, request, CancellationToken.None);
                _overrideStatus.Text = CapabilityOverridePresenter.FormatSaveSuccess(role, mode, selectedModel, PaRuX.Services.UiText.IsItalian);
            }
            catch (Exception ex)
            {
                _overrideStatus.Text = T("Could not save override: ", "Impossibile salvare l'override: ") + ex.Message;
            }
            finally
            {
                SetBusy(false, _overrideStatus.Text);
            }
        }

        private async Task RefreshOverrideAsync(string role)
        {
            _overrideEventsSuppressed = true;
            try
            {
                PopulateOverrideModels();

                ScopedRoutingOverrideDto? existing = null;
                try
                {
                    existing = await CapabilityOverrideClient.Current.GetOverrideAsync(
                        role, CapabilityOverridePresenter.DefaultProfile, CancellationToken.None);
                }
                catch (Exception ex)
                {
                    _overrideStatus.Text = T("Override settings could not be loaded: ", "Impossibile caricare le impostazioni di override: ") + ex.Message;
                }

                if (existing != null)
                {
                    SelectOverrideModeByTag(existing.Mode);
                    if (!string.IsNullOrWhiteSpace(existing.ManagedFileName))
                    {
                        SelectOverrideModelByName(existing.ManagedFileName);
                    }
                    _overrideModel.IsEnabled = CapabilityOverridePresenter.RequiresModelSelection(existing.Mode);
                    string? model = SelectedOverrideModel();
                    CapabilityOverridePresentation pres = CapabilityOverridePresenter.Present(existing.Mode, model, italian: PaRuX.Services.UiText.IsItalian);
                    _overrideStatus.Text = pres.StatusText;
                }
                else
                {
                    SelectOverrideModeByTag(ScopedRouteMode.Automatic);
                    _overrideModel.IsEnabled = false;
                    _overrideStatus.Text = CapabilityOverridePresenter.Localize(CapabilityOverridePresenter.AutomaticExplanation, PaRuX.Services.UiText.IsItalian);
                }
            }
            finally
            {
                _overrideEventsSuppressed = false;
            }
        }

        private void PopulateOverrideModels()
        {
            string? previous = SelectedOverrideModel();
            _overrideModel.Items.Clear();
            var all = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (CandidateEvidenceDto c in _current) all.Add(c.FileName);
            foreach (ManagedModelInfo m in _installedModels) all.Add(m.FileName);

            foreach (string fileName in all.OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
            {
                _overrideModel.Items.Add(new ComboBoxItem
                {
                    Content = fileName,
                    Tag = fileName
                });
            }

            if (previous != null) SelectOverrideModelByName(previous);
            else if (_overrideModel.Items.Count > 0) _overrideModel.SelectedIndex = 0;
        }

        private string SelectedOverrideMode() =>
            (_overrideMode.SelectedItem as ComboBoxItem)?.Tag as string ?? ScopedRouteMode.Automatic;

        private string? SelectedOverrideModel() =>
            (_overrideModel.SelectedItem as ComboBoxItem)?.Tag as string;

        private void SelectOverrideModeByTag(string tag)
        {
            string normalized = CapabilityOverridePresenter.NormalizeMode(tag);
            for (int i = 0; i < _overrideMode.Items.Count; i++)
            {
                if (_overrideMode.Items[i] is ComboBoxItem item
                    && string.Equals(item.Tag as string, normalized, StringComparison.OrdinalIgnoreCase))
                {
                    _overrideMode.SelectedIndex = i;
                    return;
                }
            }
            if (_overrideMode.Items.Count > 0) _overrideMode.SelectedIndex = 0;
        }

        private void SelectOverrideModelByName(string fileName)
        {
            for (int i = 0; i < _overrideModel.Items.Count; i++)
            {
                if (_overrideModel.Items[i] is ComboBoxItem item
                    && string.Equals(item.Tag as string, fileName, StringComparison.OrdinalIgnoreCase))
                {
                    _overrideModel.SelectedIndex = i;
                    return;
                }
            }
            var missing = new ComboBoxItem { Content = fileName, Tag = fileName };
            _overrideModel.Items.Add(missing);
            _overrideModel.SelectedItem = missing;
        }
    }
}
