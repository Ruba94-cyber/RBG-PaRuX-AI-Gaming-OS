using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using PaRuX.Contracts;
using PaRuX.Server;
using PaRuX.Services;

namespace PaRuX.Views
{
    /// <summary>
    /// The "Use for" selector (Chat / Coding / Reasoning / Vision / Documents): shows the model PaRuX recommends for each use from
    /// what is already installed and this PC's hardware, and applies it through the existing role store. Shared by the Model Hub
    /// Start board and Settings. Nothing is downloaded; a role the person set is never replaced by "Apply recommended". The
    /// Advanced switch adds a per-row manual model choice. Decisions live in <see cref="RoleProfilePolicy"/> and
    /// <see cref="RoleProfilePresenter"/>; this class only reads the stores and draws.
    /// </summary>
    public sealed class RoleProfilePanel : UserControl
    {
        private static bool Italian => CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "it";

        private readonly StackPanel _rows = new StackPanel { Spacing = 8 };
        private readonly TextBlock _summary = new TextBlock { TextWrapping = TextWrapping.Wrap, Opacity = 0.85 };
        private readonly TextBlock _status = new TextBlock { TextWrapping = TextWrapping.Wrap, Opacity = 0.85 };
        private readonly Button _applyAll = new Button { IsEnabled = false };
        private readonly ToggleSwitch _advanced = new ToggleSwitch { OnContent = string.Empty, OffContent = string.Empty };
        private List<RoleModelCandidate> _installed = new List<RoleModelCandidate>();
        private RuntimeManagerHardwareStatus? _hardware;
        private List<RoleCurrentAssignment> _current = new List<RoleCurrentAssignment>();
        private RoleProfileBoard? _board;
        private (WorkflowQueueIdentity Peer, List<ManagedModelInfo> Models)? _taskNavigationInventory;
        private int _generation;
        private bool _busy;
        private bool _suppress;
        private readonly bool _chatAssignmentOnly;

        /// <summary>Raised after an explicit Chat-only assignment was accepted by the existing owner API.</summary>
        public event EventHandler? ChatAssignmentApplied;

        /// <summary>Snapshot-only picker for onboarding. Opening it does not refresh, load or assign models.</summary>
        public static RoleProfilePanel CreateChatAssignmentPicker(IReadOnlyList<ManagedModelInfo> installedChatModels) =>
            new RoleProfilePanel(installedChatModels);

        private RoleProfilePanel(IReadOnlyList<ManagedModelInfo> installedChatModels)
        {
            _chatAssignmentOnly = true;
            bool it = Italian;
            AutomationProperties.SetAutomationId(this, "RoleProfile_ChatAssignment_Panel");
            AutomationProperties.SetAutomationId(_status, "RoleProfile_ChatAssignment_Status");
            AutomationProperties.SetLiveSetting(_status, AutomationLiveSetting.Polite);
            var card = new StackPanel { Spacing = 8 };
            card.Children.Add(new TextBlock
            {
                Text = it
                    ? "Scegli un modello già presente sul PC. Usa per Chat salva la scelta senza avviare la verifica. Restano valide le preferenze di ottimizzazione automatica."
                    : "Choose a model already on this PC. Use for Chat saves your choice without running verification. Existing automatic tuning settings still apply.",
                TextWrapping = TextWrapping.Wrap
            });

            var combo = new ComboBox
            {
                MinHeight = 44,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                PlaceholderText = it ? "Scegli un modello locale…" : "Choose a local model…"
            };
            AutomationProperties.SetAutomationId(combo, "RoleProfile_ChatAssignment_Model");
            AutomationProperties.SetName(combo, it ? "Modello locale per Chat" : "Local model for Chat");
            var choices = installedChatModels.Where(IsChatPickerModel)
                .Select(m => new ChatAssignmentChoice(
                    new OnboardingChatAssignmentFile(m.FilePath, m.SizeBytes, m.LastWriteTimeUtc, m.SplitSet is not null),
                    ModelHubRowPresentation.CompactManualLabel(m.Alias, m.FileName)))
                .DistinctBy(choice => choice.File.Path, StringComparer.OrdinalIgnoreCase)
                .OrderBy(choice => choice.Name, StringComparer.OrdinalIgnoreCase).ToArray();
            foreach (ChatAssignmentChoice choice in choices)
                combo.Items.Add(new ComboBoxItem { Content = choice.Name, Tag = choice });
            combo.SelectedIndex = -1;
            combo.IsEnabled = choices.Length != 0;

            var apply = new Button { Content = it ? "Usa per Chat" : "Use for Chat", IsEnabled = false };
            AutomationProperties.SetAutomationId(apply, "RoleProfile_ChatAssignment_Apply");
            combo.SelectionChanged += (_, _) => apply.IsEnabled = !_busy && SelectedChatChoice(combo, choices) != null;
            apply.Click += async (_, _) => await ApplyChatPickerSelectionAsync(combo, apply, choices);
            Unloaded += (_, _) => Interlocked.Increment(ref _generation);
            card.Children.Add(combo);
            card.Children.Add(apply);
            bool containsSplit = installedChatModels.Any(model =>
                OnboardingChatAssignmentFile.IsUnreviewableSplit(model.FileName, model.SplitSet is not null));
            if (containsSplit)
                _status.Text = it ? "I modelli in più parti richiedono la verifica dell’intero set nel Centro modelli. Qui sono disponibili solo i modelli a file singolo."
                    : "Split models require whole-set review in Model Hub. Only single-file models are available here.";
            else if (choices.Length == 0)
                _status.Text = it ? "Non ci sono modelli locali idonei da scegliere." : "No eligible local models are available to choose.";
            card.Children.Add(_status);
            Content = card;
        }

        private static bool IsChatPickerModel(ManagedModelInfo model)
        {
            if (OnboardingChatAssignmentFile.IsUnreviewableSplit(model.FileName, model.SplitSet is not null)
                || !CorporateModelImportPolicy.IsAcceptableModel(model.FileName, model.SizeBytes))
                return false;
            string path = model.FilePath;
            return !string.IsNullOrEmpty(path) && Path.IsPathFullyQualified(path)
                && path.Length > 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] == '\\'
                && !path.Contains('/') && !path.Any(char.IsControl) && !path[2..].Contains(':')
                && string.Equals(Path.GetFileName(path), model.FileName, StringComparison.OrdinalIgnoreCase);
        }

        private sealed record ChatAssignmentChoice(OnboardingChatAssignmentFile File, string Name);

        private static ChatAssignmentChoice? SelectedChatChoice(ComboBox combo, IReadOnlyList<ChatAssignmentChoice> choices) =>
            combo.SelectedItem is ComboBoxItem { Tag: ChatAssignmentChoice selection }
                && choices.Any(choice => ReferenceEquals(choice, selection)) ? selection : null;

        private static bool IsLocalChatAssignmentPath(string path)
        {
            try
            {
                string root = path[..3];
                if (new DriveInfo(root).DriveType is not (DriveType.Fixed or DriveType.Removable or DriveType.Ram))
                    return false;
                string prefix = root;
                // Do not open a mapped drive or walk into a reparse point to inspect a model.
                foreach (string part in path[3..].Split(Path.DirectorySeparatorChar))
                {
                    if (part.Length == 0 || part[^1] is '.' or ' ') return false;
                    prefix = Path.Combine(prefix, part);
                    const FileAttributes remoteOrRedirected = FileAttributes.ReparsePoint | FileAttributes.Offline
                        | (FileAttributes)0x00040000 | (FileAttributes)0x00400000; // Recall on open/data access.
                    if ((File.GetAttributes(prefix) & remoteOrRedirected) != 0) return false;
                }
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                return false;
            }
        }

        private async Task ApplyChatPickerSelectionAsync(ComboBox combo, Button apply, IReadOnlyList<ChatAssignmentChoice> choices)
        {
            if (!_chatAssignmentOnly || !IsLoaded || _busy || SelectedChatChoice(combo, choices) is not { } choice)
                return;
            bool it = Italian;
            string path = choice.File.Path;
            if (!IsLocalChatAssignmentPath(path) || (!CorporateMode.IsActive && CorporateModelImportPolicy.IsFallbackOnlyModelPath(path)))
            {
                _status.Text = it ? "Il modello scelto non è disponibile per Chat." : "The selected model is not available for Chat.";
                return;
            }

            // Hold the observed single GGUF open through the existing owner request.
            // Windows sharing denies ordinary writes/deletes while this lease is held.
            using FileStream? lease = choice.File.TryOpen();
            if (lease is null)
            {
                _status.Text = it ? "Il file è cambiato o non è disponibile. Riapri la scelta del modello locale."
                                  : "The file changed or is unavailable. Reopen the local model picker.";
                return;
            }

            int generation = _generation;
            _busy = true;
            apply.IsEnabled = false;
            combo.IsEnabled = false;
            _status.Text = it ? "Salvataggio della scelta per Chat…" : "Saving your Chat choice…";
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                ModelRoleStatus response = await ModelRolesClient.Current.SetRoleAsync("standard", path, timeout.Token);
                if (!RoleProfilePresenter.ConfirmsChatAssignment(response, path))
                    throw new InvalidDataException("Core did not confirm the selected Chat model.");
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                if (IsLoaded && generation == _generation)
                    _status.Text = it ? "Impossibile confermare il salvataggio della scelta per Chat." : "Could not confirm your Chat choice was saved.";
                return;
            }
            finally
            {
                _busy = false;
                if (IsLoaded && generation == _generation)
                {
                    combo.IsEnabled = true;
                    apply.IsEnabled = SelectedChatChoice(combo, choices) != null;
                }
            }

            if (!IsLoaded || generation != _generation) return;
            _status.Text = it ? "Scelta salvata. Verifica la Chat locale separatamente."
                              : "Choice saved. Verify local Chat separately.";
            ChatAssignmentApplied?.Invoke(this, EventArgs.Empty);
        }

        public RoleProfilePanel(bool startAdvanced = false)
        {
            bool it = Italian;
            AutomationProperties.SetAutomationId(this, RoleProfileBoard.PanelAutomationId);
            AutomationProperties.SetAutomationId(_summary, RoleProfileBoard.SummaryAutomationId);
            AutomationProperties.SetAutomationId(_status, "RoleProfile_Status");
            AutomationProperties.SetAutomationId(_applyAll, RoleProfileBoard.ApplyAllAutomationId);
            AutomationProperties.SetName(_applyAll, RoleProfilePresenter.ApplyAllLabel(it));
            AutomationProperties.SetAutomationId(_advanced, RoleProfileBoard.AdvancedToggleAutomationId);
            AutomationProperties.SetName(_advanced, RoleProfilePresenter.AdvancedLabel(it));
            _applyAll.Content = RoleProfilePresenter.ApplyAllLabel(it);
            _applyAll.Click += async (_, _) => await ApplyAllAsync();
            _suppress = true;
            _advanced.IsOn = startAdvanced || CorporateMode.IsActive;
            _suppress = false;
            _advanced.Toggled += (_, _) => { if (!_suppress) Render(); };

            var root = new StackPanel { Spacing = 10 };
            var heading = new TextBlock { Text = RoleProfilePresenter.Heading(it), FontSize = 18, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold };
            AutomationProperties.SetHeadingLevel(heading, AutomationHeadingLevel.Level3);
            root.Children.Add(heading);
            root.Children.Add(new TextBlock
            {
                Text = CorporateMode.IsActive
                    ? (it ? "Il motore CPU è già incluso. Seleziona il modello GGUF da usare per Chat; Documenti utilizza automaticamente lo stesso modello."
                          : "The CPU engine is already included. Choose a GGUF model for Chat; Documents automatically uses the same model.")
                    : RoleProfilePresenter.Intro(it),
                TextWrapping = TextWrapping.Wrap, Opacity = 0.82
            });
            root.Children.Add(_summary);
            if (!CorporateMode.IsActive)
            {
                // Place the disclosure before the choices it opens so Tab moves
                // into the role rows instead of leaving the panel.
                _advanced.Header = new TextBlock { Text = RoleProfilePresenter.AdvancedLabel(it), TextWrapping = TextWrapping.Wrap };
                root.Children.Add(_advanced);
            }
            root.Children.Add(_rows);
            if (!CorporateMode.IsActive) root.Children.Add(_applyAll);
            root.Children.Add(_status);
            Content = root;

            Loaded += async (_, _) => await RefreshAsync();
        }

        internal bool TryFocusManualChoice()
        {
            if (_chatAssignmentOnly || CorporateMode.IsActive || !IsLoaded || Visibility != Visibility.Visible
                || XamlRoot is not { } root || !_advanced.IsLoaded || !_advanced.IsEnabled
                || _advanced.Visibility != Visibility.Visible || !ReferenceEquals(_advanced.XamlRoot, root))
                return false;
            if (!_advanced.Focus(FocusState.Programmatic)) return false;
            _advanced.StartBringIntoView();
            return true;
        }

        internal bool CanRevealTaskProfile(DiscoverTaskProfileTarget target, WorkflowQueueIdentity peer, bool recheckPeer = true) =>
            FindTaskProfileCard(target, peer, recheckPeer) is not null;

        internal bool RevealTaskProfile(DiscoverTaskProfileTarget target, WorkflowQueueIdentity peer)
        {
            if (Visibility != Visibility.Visible || FindTaskProfileCard(target, peer, recheckPeer: true) is not { } card) return false;
            if (card.Child is StackPanel content && content.Children.OfType<ComboBox>().SingleOrDefault() is { } choice
                && choice.IsEnabled && choice.IsLoaded && ReferenceEquals(choice.XamlRoot, XamlRoot))
                _ = choice.Focus(FocusState.Programmatic); // Focus only: changing selection would write the existing role.
            else if (_advanced.IsLoaded && _advanced.IsEnabled && ReferenceEquals(_advanced.XamlRoot, XamlRoot))
                _ = _advanced.Focus(FocusState.Programmatic);
            card.StartBringIntoView();
            return true;
        }

        private Border? FindTaskProfileCard(DiscoverTaskProfileTarget target, WorkflowQueueIdentity peer, bool recheckPeer)
        {
            if (_chatAssignmentOnly || CorporateMode.IsActive || _busy || !IsLoaded || XamlRoot is not { } root
                || _taskNavigationInventory is not { } inventory || inventory.Peer != peer
                || (recheckPeer && PaRuXServerController.TryReadReviewedCoreIdentity() != peer)
                || !ModelDiscoverPolicy.MatchesTaskProfileInventory(target, inventory.Models)) return null;
            string id = "RoleProfile_" + RoleProfilePolicy.Id(target.Profile) + "_Row";
            Border[] rows = _rows.Children.OfType<Border>().Where(row =>
                AutomationProperties.GetAutomationId(row) == id && row.IsLoaded && ReferenceEquals(row.XamlRoot, root))
                .Take(2).ToArray();
            return rows.Length == 1 ? rows[0] : null;
        }

        /// <summary>Re-reads installed models, hardware and role assignments, then redraws. Safe to call repeatedly.</summary>
        public async Task RefreshAsync()
        {
            if (_chatAssignmentOnly) return;
            int generation = Interlocked.Increment(ref _generation);
            _taskNavigationInventory = null;
            WorkflowQueueIdentity? observedPeer = CorporateMode.IsActive
                ? null : PaRuXServerController.TryReadReviewedCoreIdentity();
            try
            {
                Task<List<ManagedModelInfo>> modelsTask = ModelDownloadClient.Current.ListManagedModelsAsync(CancellationToken.None);
                Task<List<ModelRoleStatus>> rolesTask = ModelRolesClient.Current.GetRolesAsync(CancellationToken.None);
                Task<RuntimeManagerHardwareStatus?> hardwareTask = CorporateMode.IsActive
                    ? Task.FromResult<RuntimeManagerHardwareStatus?>(null)
                    : TryHardwareAsync();
                await Task.WhenAll(modelsTask, rolesTask, hardwareTask);
                if (generation != _generation) return;

                // Corporate's bundled CPU llama.cpp accepts text GGUFs, not vision
                // projectors or unrelated managed checkpoint files. Such files must
                // never be offered by the manual Chat model selector.
                _installed = modelsTask.Result
                    .Where(m => !CorporateMode.IsActive
                        || (CorporateModelImportPolicy.IsAcceptableModel(m.FileName, m.SizeBytes)
                            && CorporateModelImportPolicy.HasGgufHeader(m.FilePath)))
                    .Select(ToCandidate).ToList();
                _hardware = hardwareTask.Result;
                _current = rolesTask.Result
                    .Where(r => string.Equals(r.Kind, "text", StringComparison.OrdinalIgnoreCase))
                    .Select(r => new RoleCurrentAssignment(
                        r.Role, r.IsOverridden ? r.ModelPath : null,
                        r.IsOverridden && !string.Equals(r.OverrideOrigin, "auto-assigned", StringComparison.OrdinalIgnoreCase)))
                    .ToList();
                Render();
                if (observedPeer is not null && observedPeer == PaRuXServerController.TryReadReviewedCoreIdentity())
                    _taskNavigationInventory = (observedPeer, modelsTask.Result);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Log.Write("Role profiles refresh failed: " + ex.GetType().Name + ": " + ex.Message);
                _status.Text = Italian ? "Non riesco a leggere i modelli ora. Riprova tra poco." : "Could not read the models right now. Try again shortly.";
            }
        }

        private static async Task<RuntimeManagerHardwareStatus?> TryHardwareAsync()
        {
            try { return await RuntimeManagerClient.Current.GetStatusAsync(CancellationToken.None); }
            catch (Exception ex) when (ex is not OperationCanceledException) { return null; }
        }

        private static RoleModelCandidate ToCandidate(ManagedModelInfo m)
        {
            string name = ModelHubRowPresentation.CompactManualLabel(m.Alias, m.FileName);
            IReadOnlyList<string> caps = ModelCategoryClassifier.CapabilitiesOf(m.FileName, m.Alias, m.RepoId);
            string lower = (m.FileName + " " + m.Alias).ToLowerInvariant();
            bool uncensored = lower.Contains("uncensored") || lower.Contains("abliterated") || lower.Contains("unfiltered");
            return new RoleModelCandidate(
                m.FilePath, name, m.SizeBytes,
                caps.Contains(ModelCategoryClassifier.Coding), caps.Contains(ModelCategoryClassifier.Reasoning),
                caps.Contains(ModelCategoryClassifier.Vision), !string.IsNullOrWhiteSpace(m.ProjectorFileName), uncensored,
                File.Exists(m.FilePath));
        }

        private void Render()
        {
            bool it = Italian;
            IReadOnlyList<RoleRecommendation> recs = RoleProfilePolicy.Recommend(_installed, _hardware, it);
            _board = RoleProfilePresenter.Build(recs, _current, _installed, _advanced.IsOn, it);
            if (CorporateMode.IsActive)
            {
                // Corporate runs one CPU text model. Vision/Coding/Reasoning slots
                // do not correspond to separate engines, so do not clutter the UI
                // or accidentally apply recommendations to unavailable roles.
                var relevant = _board.Rows
                    .Where(r => r.Profile is RoleProfile.Chat or RoleProfile.Documents)
                    .ToList();
                _board = new RoleProfileBoard(relevant,
                    it ? "La Chat utilizza un modello locale; i documenti usano la stessa Chat."
                       : "Chat uses one local model; documents use the same Chat model.",
                    relevant.Any(r => r.State == RoleRowState.CanApply), true);
            }
            _summary.Text = _board.Summary;
            _applyAll.IsEnabled = _board.CanApplyAll && !_busy;
            _rows.Children.Clear();
            foreach (RoleProfileRow row in _board.Rows) _rows.Children.Add(BuildRow(row, it));
        }

        private UIElement BuildRow(RoleProfileRow row, bool it)
        {
            var card = new Border
            {
                Padding = new Thickness(12, 8, 12, 8),
                CornerRadius = new CornerRadius(8),
                BorderThickness = new Thickness(1),
                BorderBrush = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["CardStrokeColorDefaultBrush"],
                Child = null
            };
            AutomationProperties.SetAutomationId(card, row.AutomationPrefix + "_Row");
            AutomationProperties.SetName(card, row.Title + ": " + row.RecommendedText + ". " + row.StateText);

            var stack = new StackPanel { Spacing = 4 };
            var top = new Grid { ColumnSpacing = 12 };
            top.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var titles = new StackPanel { Spacing = 2 };
            titles.Children.Add(new TextBlock { Text = row.Title, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
            var model = new TextBlock
            {
                Text = (it ? "Consigliato: " : "Recommended: ") + row.RecommendedText
                    + (row.State == RoleRowState.Unavailable ? string.Empty : " · " + (it ? "ora: " : "now: ") + row.CurrentText),
                TextWrapping = TextWrapping.Wrap
            };
            AutomationProperties.SetAutomationId(model, row.AutomationPrefix + "_Model");
            titles.Children.Add(model);
            Grid.SetColumn(titles, 0);
            top.Children.Add(titles);

            if (row.CanApply && PlanApplyRowOp(row) is RoleApplyOperation op)
            {
                var apply = new Button { Content = RoleProfilePresenter.ApplyLabel(it), IsEnabled = !_busy, VerticalAlignment = VerticalAlignment.Center };
                AutomationProperties.SetAutomationId(apply, row.AutomationPrefix + "_Apply");
                AutomationProperties.SetName(apply, RoleProfilePresenter.ApplyLabel(it) + ": " + row.Title);
                apply.Click += async (_, _) => await ApplyAsync(new[] { op });
                Grid.SetColumn(apply, 1);
                top.Children.Add(apply);
            }
            stack.Children.Add(top);

            var explain = new TextBlock { Text = row.StateText + ". " + row.Explanation, TextWrapping = TextWrapping.Wrap, Opacity = 0.78, FontSize = 12 };
            AutomationProperties.SetAutomationId(explain, row.AutomationPrefix + "_Explain");
            stack.Children.Add(explain);

            if (row.AdvancedChoices.Count > 0)
            {
                var combo = new ComboBox
                {
                    MinWidth = 0, MaxWidth = 720, MinHeight = 44,
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    PlaceholderText = it ? "Scegli un modello…" : "Choose a model…"
                };
                AutomationProperties.SetAutomationId(combo, row.AutomationPrefix + "_Override");
                AutomationProperties.SetName(combo, (it ? "Modello per " : "Model for ") + row.Title);
                foreach (RoleOverrideChoice choice in row.AdvancedChoices)
                {
                    var option = new ComboBoxItem { Content = choice.Name, Tag = choice.Path };
                    ToolTipService.SetToolTip(option, choice.Path);
                    // Stable id from the file name (not the localized label): RoleProfile_Coding_Override_<file>_Item.
                    string fileId = new string(Path.GetFileName(choice.Path).Select(c => char.IsLetterOrDigit(c) ? c : '_').ToArray());
                    AutomationProperties.SetAutomationId(option, row.AutomationPrefix + "_Override_" + fileId + "_Item");
                    combo.Items.Add(option);
                }
                combo.SelectionChanged += async (_, _) =>
                {
                    if (combo.SelectedItem is not ComboBoxItem item) return;
                    RoleApplyOperation? chosen = RoleProfilePresenter.PlanOverride(row, item.Tag as string);
                    if (chosen != null) await ApplyAsync(new[] { chosen });
                };
                stack.Children.Add(combo);
            }

            card.Child = stack;
            return card;
        }

        private static RoleApplyOperation? PlanApplyRowOp(RoleProfileRow row) => RoleProfilePresenter.PlanApplyRow(row);

        private async Task ApplyAllAsync()
        {
            if (_chatAssignmentOnly || _board == null) return;
            await ApplyAsync(RoleProfilePresenter.PlanApplyAll(_board));
        }

        private async Task ApplyAsync(IReadOnlyList<RoleApplyOperation> operations)
        {
            if (_chatAssignmentOnly || _busy || operations.Count == 0) return;
            _busy = true;
            _applyAll.IsEnabled = false;
            bool it = Italian;
            int done = 0;
            string? failure = null;
            foreach (RoleApplyOperation op in operations)
            {
                try
                {
                    await ModelRolesClient.Current.SetRoleAsync(op.RoleKey, op.ModelPath, CancellationToken.None);
                    done++;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    failure = ex.Message;
                    Log.Write("Role profile apply failed for " + op.RoleKey + ": " + ex.GetType().Name);
                    break;
                }
            }
            _busy = false;
            _status.Text = failure == null
                ? (it ? $"Fatto: {done} impostazione/i aggiornate. Nulla è stato scaricato o cancellato." : $"Done: {done} setting(s) updated. Nothing was downloaded or deleted.")
                : (it ? $"Applicate {done}; si è fermato su un errore: " : $"Applied {done}; stopped on an error: ") + failure;
            await RefreshAsync();
        }
    }
}
