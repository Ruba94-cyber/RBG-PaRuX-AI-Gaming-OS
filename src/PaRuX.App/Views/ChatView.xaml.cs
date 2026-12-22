using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;
using PaRuX.Contracts;
using PaRuX.Models;
using PaRuX.Services;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.System;
using Windows.UI.Core;
using Windows.Media.Core;
using DispatcherQueue = Microsoft.UI.Dispatching.DispatcherQueue;
using DispatcherQueueTimer = Microsoft.UI.Dispatching.DispatcherQueueTimer;
using Microsoft.UI.Xaml.Automation.Peers;

namespace PaRuX.Views
{
    public sealed partial class ChatView : UserControl
    {
        /// <summary>
        /// The per-message chrome the UI owns: avatar row, streaming caret,
        /// action buttons and any running animation. Kept beside _contentPanels
        /// so the streaming path stays exactly as fast as it was.
        /// </summary>
        private sealed class MessageVisuals
        {
            public bool RenderAsIncognito { get; init; }
            public Border? Bubble;
            public Border? Caret;
            public Storyboard? CaretAnimation;
            public FrameworkElement? Actions;
            /// <summary>Hidden for a Grill Me turn once SkillUsed is known - see SyncStreamingChrome.
            /// Built unconditionally in BuildAssistantActions because SkillUsed is not populated yet
            /// at message-construction time (it arrives later via the skill_selected SSE event), so
            /// the decision has to be re-checked on every render flush, not made once up front.</summary>
            public Button? EditButton;
            public FrameworkElement? SwitchBadge;
            public TextBlock? Sources;
            public Button? CopyRetrievedSources;
            public string? DisplayedSourceCopy;
            /// <summary>Model, locality and any fallback that produced this reply. Collapsed until Core reports them.</summary>
            public TextBlock? Provenance;
            /// <summary>Server-reported token usage of this reply (Advanced only). Collapsed when the server reported none.</summary>
            public TextBlock? Usage;
            public TextBlock? LocalComputerUseReceipt;
            public StackPanel? LocalComputerUseReviewColumn;
            public Button? CheckLocalComputerUseActions;
            public TextBlock? LocalComputerUseActions;
            public ChatComputerUseReceipt.DispatchReview? LocalComputerUseReview;
            public long LocalComputerUseReviewRevision;
            public ChatComputerUseReceipt.PresentationScope? DisplayedComputerUseScope;
            public Storyboard? ThinkingAnimation;
            public bool ErrorStyleApplied;
            public FrameworkElement? MediaPanel;
            public TextBlock? MediaProgress;
            public TextBlock? MediaCancelled;
            public Button? MediaCancel;
            public Button? MediaRetry;
            /// <summary>Set once the caret Storyboard has failed, so a broken
            /// animation is not retried on every 80 ms render flush.</summary>
            public bool CaretAnimationFailed;
            /// <summary>User's manual expand/collapse choice for the Thinking panel, remembered
            /// across render ticks (RenderInto rebuilds the Expander from scratch every flush
            /// while streaming, which would otherwise fight the user's own toggle). Null until
            /// they actually click it, at which point it overrides the streaming-phase default.</summary>
            public bool? ReasoningExpandedOverride;
        }

        private readonly DispatcherQueue _dispatcher;
        // A slow Core health/status read cannot overwrite a newer runtime header.
        // Conversation privacy is local and is refreshed separately.
        private int _headerRefreshGeneration;
        private readonly Dictionary<ChatMessage, Panel> _contentPanels = new Dictionary<ChatMessage, Panel>();
        private readonly Dictionary<ChatMessage, MessageVisuals> _visuals = new Dictionary<ChatMessage, MessageVisuals>();
        private readonly HashSet<ChatMessage> _dirty = new HashSet<ChatMessage>();
        /// <summary>Messages whose content panel currently shows the inline edit surface instead of
        /// rendered markdown. RenderInto must leave these alone until edit/continue is confirmed or
        /// cancelled, or the streaming re-render pipeline would wipe out the user's in-progress edit.</summary>
        private readonly HashSet<ChatMessage> _editingMessages = new HashSet<ChatMessage>();
        private readonly object _dirtyGate = new object();
        // True once a render-timer start has been queued for the current streaming burst; guarded by _dirtyGate.
        private bool _flushScheduled;
        private Conversation? _composerOwner;
        // Kept until the old editor value and its Undo stack have both been replaced.
        private bool _composerDraftWasPrivate;
        private sealed record ComposerInputSettings(bool SpellCheck, bool Prediction);
        private ComposerInputSettings? _ordinaryComposerInputSettings;
        private sealed record ComposerAttachmentVisit(Conversation Owner);
        // Observed immediately when Chat changes, not when the Dispatcher later
        // catches up. Returning to the same Conversation object starts a new visit.
        private ComposerAttachmentVisit? _observedAttachmentVisit;
        private ComposerAttachmentVisit? _boundAttachmentVisit;
        private readonly List<ChatAttachment> _pendingAttachments = new List<ChatAttachment>();

        private DispatcherQueueTimer _renderTimer;
        private DispatcherQueueTimer _statusTimer;
        private DispatcherQueueTimer _headerPollTimer;
        private DispatcherQueueTimer _gameMarkerTimer;
        private void OnChatUnloadedStopGameMarkerTimer(object sender, RoutedEventArgs e) => _gameMarkerTimer?.Stop();
        private bool _shownGameActive;
        private bool _isSwitchingProfile;
        private bool _suppressToggleEvents;
        private List<PaRuX.Contracts.SkillManifest> _skills = new List<PaRuX.Contracts.SkillManifest>();
        private bool _suppressSkillSelectorEvents;

        public ChatView()
        {
            InitializeComponent();
            _composerOwner = ChatSession.Current.Conversation;
            _composerDraftWasPrivate = _composerOwner.IsIncognito;
            if (_composerDraftWasPrivate)
                RestrictComposerInputAssistance();
            _observedAttachmentVisit = _boundAttachmentVisit = new ComposerAttachmentVisit(_composerOwner);
            RefreshConversationPrivacyBadge(_composerOwner, _boundAttachmentVisit);
            RefreshLocalMediaTools(_composerOwner);
            InitDocumentsButton();
            InitCodingTemplates();
            InitFileDrop();
            HookCanvasPreview();
            // Non-modal "Tuning for your PC" line: visible only while a model is queued or being tuned.
            TuningStatusHost.Children.Add(new ModelTuningStatusControl(ModelTuningStatusControl.Mode.Line, "text"));

            _dispatcher = DispatcherQueue.GetForCurrentThread();
            ChatSession.Current.ComputerUseConsentPrompt = ShowComputerUseConsentAsync;

            _renderTimer = _dispatcher.CreateTimer();
            _renderTimer.Interval = TimeSpan.FromMilliseconds(RenderMinIntervalMs);
            _renderTimer.Tick += OnRenderTick;

            _statusTimer = _dispatcher.CreateTimer();
            _statusTimer.Interval = TimeSpan.FromSeconds(7);
            _statusTimer.IsRepeating = false;
            _statusTimer.Tick += (s, e) => HideStatus();

            _headerPollTimer = _dispatcher.CreateTimer();
            _headerPollTimer.Interval = TimeSpan.FromSeconds(1);
            _headerPollTimer.IsRepeating = true;
            _headerPollTimer.Tick += (s, e) => { _ = RefreshHeaderAsync(); };

            // The state-file watcher can miss a Gaming marker change (directory created later, or a
            // dropped event). A File.Exists check every 2 s keeps the "Return to AI" affordance
            // truthful without paying for a full health probe: it refreshes only on a change.
            _gameMarkerTimer = _dispatcher.CreateTimer();
            _gameMarkerTimer.Interval = TimeSpan.FromSeconds(2);
            _gameMarkerTimer.IsRepeating = true;
            _gameMarkerTimer.Tick += (s, e) =>
            {
                bool gameActive = LocalAiController.Current.IsGameActive();
                ObserveVoiceGaming(gameActive || GamingManager.Current.IsActive);
                if (gameActive != _shownGameActive) _ = RefreshHeaderAsync();
            };

            ChatSession.Current.ConversationChanged += OnConversationChanged;
            ChatSession.Current.MessageAdded += OnMessageAdded;
            ChatSession.Current.DictationRowAdded += OnDictationRowAdded;
            ChatSession.Current.WholeSceneEditRowAdded += OnWholeSceneEditRowAdded;
            ChatSession.Current.MessageUpdated += OnMessageUpdated;
            ChatSession.Current.StateChanged += OnSessionStateChanged;

            LocalAiController.Current.StateChanged += OnLocalAiStateChanged;

            Loaded += OnLoaded;
            Unloaded += (_, _) => StopReadAloud();
            Unloaded += (_, _) => StopChatAttachmentAudio();
            Unloaded += (_, _) => _storyClipKeptMarks.Retire();
            Unloaded += (_, _) => ChatSession.Current.NumberedMotionEditRefused -= OnNumberedMotionEditRefused;
            Unloaded += (_, _) => ChatSession.Current.ComicRestoreRefused -= OnComicRestoreRefused;
            RegisterPropertyChangedCallback(VisibilityProperty, (_, _) =>
            {
                if (Visibility != Visibility.Visible) StopChatAttachmentAudio();
                if (Visibility != Visibility.Visible) StopHiddenStoryNarration();
                if (Visibility != Visibility.Visible) _storyClipKeptMarks.Retire();
            });
            SizeChanged += OnChatViewSizeChanged;
        }

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            ChatSession.Current.NumberedMotionEditRefused -= OnNumberedMotionEditRefused;
            ChatSession.Current.NumberedMotionEditRefused += OnNumberedMotionEditRefused;
            ChatSession.Current.ComicRestoreRefused -= OnComicRestoreRefused;
            ChatSession.Current.ComicRestoreRefused += OnComicRestoreRefused;
            _ = ChatPortrait.RefreshAsync();
            // UserControl.OnApplyTemplate() is not reliably invoked for a plain UserControl that has
            // no Style/ControlTemplate of its own (ChatView has none) - confirmed live via a temporary
            // diagnostic log: at the point right after InitializeComponent() runs in the constructor,
            // SkillSelector is already assigned but SkillSelector.Parent is still null, so calling
            // these initializers from the constructor is too early too. Loaded is the first point in
            // the lifecycle where the element is actually attached to the live visual tree and
            // SkillSelector.Parent is populated. Without this, the conversation branch
            // Previous/Next/Versions navigator (InitializeConversationBranchHistory) never appeared
            // despite correct, persisted branch data, and the bounded chat-rendering windowing
            // (InitializeBoundedChatRendering) was silently inactive too - the app fell back to the
            // original unbounded RebuildMessages() call below for every conversation change.
            // InitializeNativeCodingHandoffUpgrade already had to grow a second, redundant call site
            // from ModelSelector_Loaded for the same reason. All three are idempotent (guarded by
            // their own instance flags), so calling them again here is safe.
            InitializeBoundedChatRendering();
            InitializeNativeCodingHandoffUpgrade();
            InitializeConversationBranchHistory();

            SyncProfileToggles(SettingsStore.Current.Data.DefaultProfile);
#if DEBUG
            SeedCompletedCodingTaskUiTestFixture();
#endif
            RefreshComicDiscussionMode();
            RebuildMessages();
            Unloaded -= OnChatUnloadedStopGameMarkerTimer;
            Unloaded += OnChatUnloadedStopGameMarkerTimer;
            Unloaded -= OnChatUnloadedStopVoice;
            Unloaded += OnChatUnloadedStopVoice;
            GamingManager.Current.StateChanged -= OnVoiceGamingStateChanged;
            GamingManager.Current.StateChanged += OnVoiceGamingStateChanged;
            GamingManager.Current.StateChanged -= OnStoryClipMarksGamingChanged;
            GamingManager.Current.StateChanged += OnStoryClipMarksGamingChanged;
            PreviewKeyDown -= OnChatPreviewKeyDownVoice;
            PreviewKeyDown += OnChatPreviewKeyDownVoice;
            LostFocus -= OnChatLostFocusPushToTalk;
            LostFocus += OnChatLostFocusPushToTalk;
            if (App.MainWin is { } mainWin)
            {
                mainWin.Activated -= OnWindowActivatedPushToTalk;
                mainWin.Activated += OnWindowActivatedPushToTalk;
            }
            PreviewKeyUp -= OnChatPreviewKeyUpPushToTalk;
            PreviewKeyUp += OnChatPreviewKeyUpPushToTalk;
            MicButton.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(MicButton_PttPressed), true);
            MicButton.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler(MicButton_PttReleased), true);
            MicButton.AddHandler(UIElement.PointerCaptureLostEvent, new PointerEventHandler(MicButton_PttReleased), true);

            // Non-first-frame background/network refreshes run at Low priority so the first frame paints immediately.
            _dispatcher.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            {
                if (!IsLoaded) return;
                ChatSession.Current.ReconcileMediaJobs();
                _ = RefreshWorkbookEditAsync();
                EnsureModelRoutingSubscribed();
                RefreshSimpleModeAnsweringModel();
                RefreshSimpleModeRuntimeHealth();
                _ = RefreshHeaderAsync();
                _gameMarkerTimer.Start();
                ObserveVoiceGaming(LocalVoiceEnvironment.IsGamingActive());
                _ = LoadSkillsAsync();
            });
        }

        // ------------------------------------------------------------------
        // Skill selector (force AUTO routing to a specific server skill) + slash commands
        // ------------------------------------------------------------------

        private async Task LoadSkillsAsync()
        {
            try
            {
                List<PaRuX.Contracts.SkillManifest> skills = await SkillsClient.Current.ListAsync(CancellationToken.None).ConfigureAwait(false);
                _dispatcher.TryEnqueue(() =>
                {
                    _skills = skills.Where(s => s.Enabled && s.Platforms.Contains("Windows"))
                        .OrderBy(s => s.Category).ThenBy(s => s.DisplayName).ToList();

                    _suppressSkillSelectorEvents = true;
                    SkillSelector.Items.Clear();
                    SkillSelector.Items.Add(new ComboBoxItem { Content = T("Skill: Auto", "Skill: Auto"), Tag = null });
                    foreach (PaRuX.Contracts.SkillManifest skill in _skills)
                        SkillSelector.Items.Add(new ComboBoxItem { Content = skill.DisplayName, Tag = skill.Id });
                    SkillSelector.SelectedIndex = 0;
                    _suppressSkillSelectorEvents = false;
                });
            }
            catch (Exception ex)
            {
                Log.Write("LoadSkillsAsync failed: " + ex.Message);
            }
        }

        private void SkillSelector_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_suppressSkillSelectorEvents) return;
            var item = SkillSelector.SelectedItem as ComboBoxItem;
            ChatSession.Current.ForcedSkillId = item?.Tag as string;
        }

        /// <summary>
        /// Recognizes a leading "/slashcommand" against the loaded skill list. Returns the
        /// matched skill id and the text with the command prefix stripped, or (null, text)
        /// unchanged when nothing matches (so an unrecognized "/" is sent as plain text).
        /// </summary>
        private (string? skillId, string text) ParseSlashCommand(string text)
        {
            if (string.IsNullOrEmpty(text) || text[0] != '/') return (null, text);

            int end = 1;
            while (end < text.Length && !char.IsWhiteSpace(text[end])) end++;
            string command = text.Substring(0, end);

            PaRuX.Contracts.SkillManifest? match = _skills.FirstOrDefault(s =>
                !string.IsNullOrEmpty(s.SlashCommand) && string.Equals(s.SlashCommand, command, StringComparison.OrdinalIgnoreCase));
            if (match == null) return (null, text);

            string rest = end < text.Length ? text.Substring(end).TrimStart() : string.Empty;
            return (match.Id, rest);
        }

        // ------------------------------------------------------------------
        // Resource helpers
        //
        // Styles used by code-built elements live in this control's OWN
        // ResourceDictionary, so these lookups never traverse a merged
        // dictionary. Every one degrades to null rather than throwing.
        // ------------------------------------------------------------------

        private Style? LocalStyle(string key)
        {
            try
            {
                object value;
                if (Resources.TryGetValue(key, out value) && value is Style) return (Style)value;
            }
            catch (Exception ex)
            {
                Log.Write("Style lookup failed for " + key + ": " + ex.Message);
            }
            return null;
        }

        private Brush? LocalBrush(string key)
        {
            try
            {
                object value;
                if (Resources.TryGetValue(key, out value) && value is Brush) return (Brush)value;
            }
            catch (Exception ex)
            {
                Log.Write("Brush lookup failed for " + key + ": " + ex.Message);
            }
            return null;
        }

        private static Style? AppStyle(string key)
        {
            try
            {
                object value;
                if (Application.Current.Resources.TryGetValue(key, out value) && value is Style) return (Style)value;
            }
            catch (Exception ex)
            {
                Log.Write("App style lookup failed for " + key + ": " + ex.Message);
            }
            return null;
        }

        // ------------------------------------------------------------------
        // Motion. Short, eased, and always optional: if a Storyboard fails the
        // element is simply left in its final state.
        // ------------------------------------------------------------------

        private static void PlayEntrance(FrameworkElement element)
        {
            if (element == null) return;
            try
            {
                var translate = new TranslateTransform { Y = 8 };
                element.RenderTransform = translate;
                element.Opacity = 0;

                var board = new Storyboard();

                var fade = new DoubleAnimation
                {
                    From = 0,
                    To = 1,
                    Duration = new Duration(TimeSpan.FromMilliseconds(180)),
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
                };
                Storyboard.SetTarget(fade, element);
                Storyboard.SetTargetProperty(fade, "Opacity");
                board.Children.Add(fade);

                var slide = new DoubleAnimation
                {
                    From = 8,
                    To = 0,
                    Duration = new Duration(TimeSpan.FromMilliseconds(220)),
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
                };
                Storyboard.SetTarget(slide, translate);
                Storyboard.SetTargetProperty(slide, "Y");
                board.Children.Add(slide);

                // Whatever happens, the message must not be left half-faded.
                board.Completed += (s, e) =>
                {
                    element.Opacity = 1;
                    element.RenderTransform = null;
                };

                board.Begin();
            }
            catch (Exception ex)
            {
                Log.Write("Entrance animation failed: " + ex.Message);
                element.Opacity = 1;
                element.RenderTransform = null;
            }
        }

        private static Storyboard? PulseForever(DependencyObject target, double from, double to,
                                               int milliseconds, int delayMilliseconds)
        {
            try
            {
                var board = new Storyboard();
                var pulse = new DoubleAnimation
                {
                    From = from,
                    To = to,
                    Duration = new Duration(TimeSpan.FromMilliseconds(milliseconds)),
                    BeginTime = TimeSpan.FromMilliseconds(delayMilliseconds),
                    AutoReverse = true,
                    RepeatBehavior = RepeatBehavior.Forever,
                    EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
                };
                Storyboard.SetTarget(pulse, target);
                Storyboard.SetTargetProperty(pulse, "Opacity");
                board.Children.Add(pulse);
                board.Begin();
                return board;
            }
            catch (Exception ex)
            {
                Log.Write("Pulse animation failed: " + ex.Message);
                return null;
            }
        }

        private static void StopBoard(Storyboard? board)
        {
            if (board == null) return;
            try { board.Stop(); } catch { }
        }

        // ------------------------------------------------------------------
        // Session events (may arrive on background threads)
        // ------------------------------------------------------------------

        private void RefreshComicDiscussionMode()
        {
            ComicDiscussionPanel.Visibility = ChatSession.Current.IsComicDiscussionActive
                ? Visibility.Visible : Visibility.Collapsed;
            ComicDiscussionExit.IsEnabled = !ChatSession.Current.IsBusy;
        }

        private void ComicDiscussionExit_Click(object sender, RoutedEventArgs args) =>
            ChatSession.Current.EndComicDiscussion();

        private ComposerAttachmentVisit ObserveComposerVisit(Conversation owner)
        {
            while (true)
            {
                ComposerAttachmentVisit? previous = Volatile.Read(ref _observedAttachmentVisit);
                if (previous is not null && ReferenceEquals(previous.Owner, owner)) return previous;
                var next = new ComposerAttachmentVisit(owner);
                if (ReferenceEquals(Interlocked.CompareExchange(ref _observedAttachmentVisit, next, previous), previous))
                    return next;
            }
        }

        private long _dictationVisualRevision;

        private void OnConversationChanged()
        {
            _storyClipKeptMarks.Retire();
            Interlocked.Increment(ref _dictationVisualRevision);
            ComposerAttachmentVisit visit = ObserveComposerVisit(ChatSession.Current.Conversation);
            RetireDictationForHistoryChange();
            // Revoke the request immediately, including when a chat changes on
            // another thread. Only that retired attempt may own the queued UI stop.
            RetireReadAloudForUi(Volatile.Read(ref _readAloudAttempt));
            RetireChatAttachmentAudioForUi();
            _dispatcher.TryEnqueue(() =>
            {
                Conversation current = ChatSession.Current.Conversation;
                if (!ReferenceEquals(visit, Volatile.Read(ref _observedAttachmentVisit))
                    || !ReferenceEquals(visit.Owner, current)) return;
                RefreshComicDiscussionMode();
                _lastChatModelRoute = null;
                RefreshSimpleModeAnsweringModel();
                ToolTipService.SetToolTip(
                    ModelSelector,
                    T("AUTO chooses by task intelligence; Manual locks the exact model until you change it", "AUTO sceglie in base all'intelligenza richiesta dall'attività; Manuale blocca il modello esatto finché non lo cambi"));
                bool changedVisit = !ReferenceEquals(_boundAttachmentVisit, visit);
                if (changedVisit)
                {
                    _pendingAttachments.Clear();
                    _audioDurations.Clear();
                    RefreshAttachmentPanel();
                }
                if (!ReferenceEquals(_composerOwner, current)
                    && (_composerOwner?.IsIncognito == true || current.IsIncognito))
                {
                    _voiceConversation?.Stop();
                }
                if (changedVisit && !TryBindComposerEditor(current, visit)) return;
                RefreshConversationPrivacyBadge(current, visit);
                RefreshLocalMediaTools(current);
                RefreshDocumentScopeForConversation(current.Id);
                if (changedVisit) UpdateRouteLabel();
                if (_boundedChatRenderingInitialized)
                    RebuildMessagesWindowed(resetBudget: true, preserveViewport: false, owner: current);
                else
                    RebuildMessages();
                if (!_boundedChatRenderingInitialized)
                {
                    _ = RefreshWorkbookEditAsync();
                    ChatSession.Current.ReconcileMediaJobs();
                }
            });
            _dispatcher.TryEnqueue(() => { _ = RefreshHeaderAsync(); });
        }

        private void OnMessageAdded(ChatMessage message) => QueueMessagePaint(message, windowed: false);

        private void QueueMessagePaint(ChatMessage message, bool windowed)
        {
            var session = ChatSession.Current;
            ComposerAttachmentVisit? visit = Volatile.Read(ref _observedAttachmentVisit);
            if (visit is null || !ReferenceEquals(visit.Owner, session.Conversation)) return;
            Conversation owner = visit.Owner;
            bool incognito = owner.IsIncognito;
            long revision = session.ConversationRevision;
            long visualRevision = Interlocked.Read(ref _dictationVisualRevision);
            _dispatcher.TryEnqueue(() =>
            {
                bool OwnsPaint() => session.ConversationRevision == revision
                    && visualRevision == Interlocked.Read(ref _dictationVisualRevision)
                    && owner.IsIncognito == incognito && OwnsComposerVisit(owner, visit)
                    && owner.Messages.Contains(message);
                if (!OwnsPaint()) return;
                if (windowed) PaintMessageAddedWindowed(message, owner);
                else PaintMessageAdded(message, OwnsPaint);
            });
        }

        private void OnDictationRowAdded(ChatSession.DictationRow row)
        {
            var session = ChatSession.Current;
            long visualRevision = Interlocked.Read(ref _dictationVisualRevision);
            ComposerAttachmentVisit? visit = Volatile.Read(ref _observedAttachmentVisit);
            if (visit is null || !ReferenceEquals(visit.Owner, row.Owner) || !session.OwnsDictationRow(row)) return;
            _dispatcher.TryEnqueue(() =>
            {
                bool OwnsPaint() => IsLoaded && visualRevision == Interlocked.Read(ref _dictationVisualRevision)
                    && OwnsComposerVisit(row.Owner, visit) && session.OwnsDictationRow(row);
                if (!OwnsPaint()) return;
                if (_boundedChatRenderingInitialized)
                    PaintMessageAddedWindowed(row.Message, row.Owner);
                else
                    PaintMessageAdded(row.Message, OwnsPaint);
            });
        }

        private void PaintMessageAdded(ChatMessage message, Func<bool>? ownsPaint = null)
        {
            // Regenerate raises ConversationChanged and immediately adds its replacement.
            // If the queued rebuild already observed that replacement, appending it again
            // creates a second orphaned thinking row. Keep one visual per message instance.
            StopStaleStoryNarration();
            Conversation owner = ChatSession.Current.Conversation;
            ComposerAttachmentVisit? visit = _boundAttachmentVisit;
            if (ownsPaint?.Invoke() == false || !OwnsComposerVisit(owner, visit)
                || !owner.Messages.Contains(message) || _contentPanels.ContainsKey(message)) return;
            EmptyState.Visibility = Visibility.Collapsed;
            AppendMessageElement(message, true, owner, visit);
            // Literal comic edits can append without entering the busy/inference
            // lifecycle that ordinarily refreshes the answering-model footer.
            if (message.Role == "assistant" && ChatCharacterReferencePolicy.IsComicTurn(message))
                RefreshSimpleModeAnsweringModel();
            ScrollToBottom(true);
        }

        private void OnMessageUpdated(ChatMessage message)
        {
            var reading = Volatile.Read(ref _readAloudAttempt);
            if (reading?.IsChangedReply(message) == true) RetireReadAloudForUi(reading);
            // Token-rate producer: mark dirty and let the render timer flush. Only the first update of a burst
            // posts a dispatcher item, instead of one per token.
            lock (_dirtyGate)
            {
                _dirty.Add(message);
                if (_flushScheduled) return;
                _flushScheduled = true;
            }

            _dispatcher.TryEnqueue(() =>
            {
                if (!_renderTimer.IsRunning) _renderTimer.Start();
            });
        }

        private void OnSessionStateChanged()
        {
            _dispatcher.TryEnqueue(() =>
            {
                bool busy = ChatSession.Current.IsBusy;
                RefreshComicDiscussionMode();
                UpdateWorkbookTurnState(busy);
                UpdateSettingProposalTurnState(busy);
                SendButton.Visibility = busy ? Visibility.Collapsed : Visibility.Visible;
                StopButton.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
                InputBox.IsEnabled = !_isSwitchingProfile;

                string? status = ChatSession.Current.Status;
                if (!string.IsNullOrEmpty(status)) ShowStatus(status, true);
                else if (StatusRing.IsActive) HideStatus();

                if (!busy)
                {
                    // Final flush so the last tokens always land.
                    FlushDirty();
                    StopRenderTimerIfIdle();
                    SyncAllStreamingChrome();
                    RefreshSimpleModeAnsweringModel();
                }
            });
        }

        private void OnLocalAiStateChanged(object? sender, EventArgs e)
        {
            _dispatcher.TryEnqueue(() => { _ = RefreshHeaderAsync(); });
        }

        // ------------------------------------------------------------------
        // Rendering
        // ------------------------------------------------------------------

        private void OnRenderTick(DispatcherQueueTimer sender, object args)
        {
            long started = System.Diagnostics.Stopwatch.GetTimestamp();
            FlushDirty();
            double renderMs = System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            // Adaptive cadence: ~33 ms while a flush is cheap, backing off so rendering never exceeds ~1/3 of the UI thread.
            int interval = (int)Math.Clamp(renderMs * 3, RenderMinIntervalMs, RenderMaxIntervalMs);
            _renderTimer.Interval = TimeSpan.FromMilliseconds(interval);
            if (!ChatSession.Current.IsBusy) StopRenderTimerIfIdle();
        }

        private const int RenderMinIntervalMs = 33;
        private const int RenderMaxIntervalMs = 100;

        private void StopRenderTimerIfIdle()
        {
            lock (_dirtyGate)
            {
                if (_dirty.Count > 0) return;   // a late update arrived; the next tick flushes it, then stops
                _flushScheduled = false;
            }
            _renderTimer.Stop();
        }

        private void FlushDirty()
        {
            List<ChatMessage> pending;
            lock (_dirtyGate)
            {
                if (_dirty.Count == 0) return;
                pending = new List<ChatMessage>(_dirty);
                _dirty.Clear();
            }

            foreach (ChatMessage m in pending)
            {
                Panel? panel;
                if (!_contentPanels.TryGetValue(m, out panel)) continue;
                RenderInto(panel, m);
                SyncStreamingChrome(m);
            }
            ScrollToBottom(false);
        }

        private void RebuildMessages()
        {
            Conversation owner = ChatSession.Current.Conversation;
            ComposerAttachmentVisit? visit = _boundAttachmentVisit;
            if (!OwnsComposerVisit(owner, visit)) return;

            foreach (KeyValuePair<ChatMessage, MessageVisuals> pair in _visuals)
            {
                StopBoard(pair.Value.CaretAnimation);
                StopBoard(pair.Value.ThinkingAnimation);
            }
            ResetMessageVisuals();

            StopStoryNarrationBeforeMessageVisualReset();
            MessagesPanel.Children.Clear();
            _contentPanels.Clear();
            _editingMessages.Clear();
            lock (_dirtyGate) _dirty.Clear();

            List<ChatMessage> messages = owner.Messages;
            foreach (ChatMessage m in messages) AppendMessageElement(m, false, owner, visit);

            EmptyState.Visibility = messages.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            UpdateRouteLabel();
            ApplyChatAppearance();
            ScrollToBottom(true);
        }

        /// <summary>
        /// LM Studio-style edit surface: swaps a finished assistant reply's rendered markdown for an
        /// editable TextBox pre-filled with its text. "Continue from here" asks the model to resume
        /// generating from exactly the edited text (ChatSession.ContinueAsync); "Cancel" discards the
        /// edit and restores the normal rendered view. Only reachable while the reply isn't streaming
        /// - BuildAssistantActions is hidden during streaming by SyncStreamingChrome already.
        /// </summary>
        private void BeginEditingMessage(ChatMessage message)
        {
            var session = ChatSession.Current;
            Conversation owner = session.Conversation;
            ComposerAttachmentVisit? visit = _boundAttachmentVisit;
            long revision = session.ConversationRevision;
            bool incognito = owner.IsIncognito;
            if (!OwnsMessageEdit(owner, visit, message, revision, incognito)) return;
            if (ChatSession.Current.IsBusy || ChatCharacterReferencePolicy.IsComicTurn(message)) return;
            Panel? panel;
            if (!_contentPanels.TryGetValue(message, out panel)) return;
            if (!_editingMessages.Add(message)) return;

            panel.Children.Clear();

            var box = new TextBox
            {
                AcceptsReturn = true,
                TextWrapping = TextWrapping.Wrap,
                MinHeight = 80
            };
            ProtectPrivateMessageEditor(box, incognito);
            box.Text = message.Content ?? string.Empty;
            panel.Children.Add(box);

            void RestoreRenderedView()
            {
                _editingMessages.Remove(message);
                Panel? target;
                if (_contentPanels.TryGetValue(message, out target)) RenderInto(target, message);
            }

            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(0, 8, 0, 0) };

            var continueBtn = new Button { Content = T("Continue from here", "Continua da qui") };
            continueBtn.Click += (s, e) =>
            {
                if (!OwnsMessageEdit(owner, visit, message, revision, incognito)) return;
                string edited = box.Text ?? string.Empty;
                _editingMessages.Remove(message);
                _ = ChatSession.Current.ContinueAsync(message, edited);
            };
            row.Children.Add(continueBtn);

            var cancelBtn = new Button { Content = T("Cancel", "Annulla") };
            cancelBtn.Click += (s, e) => RestoreRenderedView();
            row.Children.Add(cancelBtn);

            panel.Children.Add(row);
            box.Focus(FocusState.Programmatic);
        }

        /// <summary>True while the server-reported skill for this turn is Grill Me. The reliable
        /// signal for "this turn's content is/was the forced quiz JSON shape, not prose" - SkillUsed
        /// is set from the skill_selected SSE event, which always arrives before any content
        /// streams, so it is available even while message.Content is still incomplete JSON.</summary>
        private static bool IsGrillMeTurn(ChatMessage message) =>
            !string.IsNullOrEmpty(message.SkillUsed)
            && message.SkillUsed.StartsWith("Grill Me", StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// Renders a parsed Grill Me turn as feedback + question text plus selectable answer
        /// buttons, like Claude Code's AskUserQuestion, instead of requiring the user to type an
        /// answer. Clicking an option sends its exact text through the normal SendAsync pipeline -
        /// no new backend path - which also keeps the sticky ForcedSkillId behavior intact for the
        /// next question. "Other" is offered only when the server said a free-text answer is
        /// genuinely appropriate; the composer itself is never disabled, so a user can always type
        /// instead regardless of interactive/AllowOther.
        /// </summary>
        private FrameworkElement BuildGrillMeTurn(GrillMeTurn quiz, bool interactive)
        {
            var root = new StackPanel();

            if (!string.IsNullOrWhiteSpace(quiz.Feedback))
            {
                var feedback = new TextBlock
                {
                    Text = quiz.Feedback,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 0, 0, 8)
                };
                Style? feedbackStyle = LocalStyle("PaRuXMessageRouteTextStyle");
                if (feedbackStyle != null) feedback.Style = feedbackStyle;
                root.Children.Add(feedback);
            }

            var questionPanel = new StackPanel();
            MarkdownRenderer.Render(quiz.Question, questionPanel);
            root.Children.Add(questionPanel);

            var options = new StackPanel { Margin = new Thickness(0, 8, 0, 0), Spacing = 6 };
            root.Children.Add(options);

            if (!interactive)
            {
                // History: show what was offered without inviting another answer.
                var summary = new TextBlock
                {
                    Text = T("Options: ", "Opzioni: ") + string.Join(" · ", quiz.Options) + (quiz.AllowOther ? T(" · Other", " · Altro") : string.Empty),
                    TextWrapping = TextWrapping.Wrap,
                    Opacity = 0.7
                };
                options.Children.Add(summary);
                return root;
            }

            void Answer(string text)
            {
                foreach (object child in options.Children)
                {
                    if (child is Button b) b.IsEnabled = false;
                }
                if (ChatSession.Current.IsBusy) return;
                _ = ChatSession.Current.SendAsync(text, null);
            }

            foreach (string option in quiz.Options)
            {
                var button = new Button
                {
                    Content = option,
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Left,
                    Padding = new Thickness(12, 8, 12, 8)
                };
                string captured = option;
                button.Click += (s, e) => Answer(captured);
                options.Children.Add(button);
            }

            if (quiz.AllowOther)
            {
                var other = new Button
                {
                    Content = T("Other…", "Altro…"),
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Left,
                    Padding = new Thickness(12, 8, 12, 8)
                };
                other.Click += (s, e) => InputBox.Focus(FocusState.Programmatic);
                options.Children.Add(other);
            }

            return root;
        }

        private void RenderInto(Panel panel, ChatMessage message)
        {
            // The inline edit surface owns this panel until the user confirms (Continue) or
            // cancels; a streaming re-render arriving mid-edit must not clobber unsaved text.
            if (_editingMessages.Contains(message)) return;

            MessageVisuals? visuals;
            if (_visuals.TryGetValue(message, out visuals) && visuals.ThinkingAnimation != null)
            {
                StopBoard(visuals.ThinkingAnimation);
                visuals.ThinkingAnimation = null;
            }

            // Keep the row's original privacy even while stale rendering callbacks are draining.
            bool incognito = visuals?.RenderAsIncognito != false || ComposerClipboardMustStayLocal();
            if (message.Role == "user")
            {
                panel.Children.Clear();
                AppendAttachmentPreviews(panel, message, HorizontalAlignment.Right);
                var text = new TextBlock
                {
                    Text = message.Content,
                    TextWrapping = TextWrapping.Wrap,
                    IsTextSelectionEnabled = !incognito
                };
                Style? userText = LocalStyle("PaRuXUserTextStyle");
                if (userText != null) text.Style = userText;
                panel.Children.Add(text);
                ApplyUserTextAppearance(panel);
                return;
            }

            if (message.IsStreaming && string.IsNullOrEmpty(message.Content))
            {
                if (string.IsNullOrEmpty(message.Reasoning))
                {
                    // Nothing has arrived yet: three pulsing dots rather than a bare spinner.
                    panel.Children.Clear();
                    Storyboard board;
                    panel.Children.Add(BuildThinkingIndicator(out board));
                    if (visuals != null) visuals.ThinkingAnimation = board;
                    return;
                }

                // Reasoning tokens are arriving before the real answer does - show them live,
                // expanded by default (this is the "watch it think" phase).
                panel.Children.Clear();
                panel.Children.Add(BuildReasoningPanel(message.Reasoning, visuals, defaultExpanded: true, incognito));
                return;
            }

            // Grill Me's structured turn streams as raw JSON while still in flight - not valid to
            // parse yet and unreadable as markdown. Show the same "preparing" indicator used before
            // any content has arrived, rather than a broken partial object.
            if (!incognito && message.IsStreaming && IsGrillMeTurn(message))
            {
                panel.Children.Clear();
                Storyboard grillBoard;
                panel.Children.Add(BuildThinkingIndicator(out grillBoard));
                if (visuals != null) visuals.ThinkingAnimation = grillBoard;
                return;
            }

            // A finished Grill Me turn: render feedback + question + selectable answers instead of
            // raw JSON, like Claude Code's AskUserQuestion. Only the newest message stays
            // interactive - an older, already-answered question should read as history, not offer
            // buttons for a question the user already responded to.
            if (!incognito && !message.IsStreaming && message.TextInterruption == null && IsGrillMeTurn(message)
                && GrillMeTurnParser.TryParse(message.Content, out GrillMeTurn? quiz))
            {
                panel.Children.Clear();
                bool interactive = ReferenceEquals(message, ChatSession.Current.Conversation.Messages.LastOrDefault());
                panel.Children.Add(BuildGrillMeTurn(quiz, interactive));
                AppendAttachmentPreviews(panel, message, HorizontalAlignment.Left);
                return;
            }

            // MarkdownRenderer.Render clears the panel itself before rendering, so the
            // reasoning panel has to be inserted AFTER it, not before - adding it first would
            // just get wiped out by Render's own Children.Clear().
            // While streaming (and no attachment previews to keep stable) only the open tail block is rebuilt;
            // the final non-streaming pass below is a full render, so the finished reply is always exact.
            if (message.IsStreaming && (message.Attachments == null || message.Attachments.Count == 0))
            {
                bool owned = MarkdownRenderer.HasStreamingState(panel);
                if (!owned) panel.Children.Clear();
                int lead = 0;
                if (!string.IsNullOrEmpty(message.Reasoning))
                {
                    string reasoning = message.Reasoning;
                    FrameworkElement? existing = owned && panel.Children.Count > 0 ? panel.Children[0] as FrameworkElement : null;
                    if (existing?.Tag is ReasoningTag tag && tag.Incognito == incognito
                        && string.Equals(tag.Text, reasoning, StringComparison.Ordinal))
                    {
                        lead = 1;
                    }
                    else
                    {
                        if (existing?.Tag is ReasoningTag) panel.Children.RemoveAt(0);
                        FrameworkElement header = BuildReasoningPanel(reasoning, visuals, defaultExpanded: false, incognito);
                        header.Tag = new ReasoningTag(reasoning, incognito);
                        panel.Children.Insert(0, header);
                        lead = 1;
                    }
                }
                else if (owned && panel.Children.Count > 0 && panel.Children[0] is FrameworkElement { Tag: ReasoningTag })
                {
                    panel.Children.RemoveAt(0);
                }
                MarkdownRenderer.RenderStreaming(message.Content, panel, lead, incognito);
                return;
            }

            MarkdownRenderer.Render(message.Content, panel, incognito);
            if (!string.IsNullOrEmpty(message.Reasoning))
                panel.Children.Insert(0, BuildReasoningPanel(message.Reasoning, visuals, defaultExpanded: false, incognito));
            AppendAttachmentPreviews(panel, message, HorizontalAlignment.Left);
            if (!message.IsStreaming && message.TextInterruption != null)
            {
                var status = new TextBlock
                {
                    Text = message.TextInterruption switch
                    {
                        "restart" => T("Interrupted response recovered from local history.", "Risposta interrotta recuperata dalla cronologia locale."),
                        "cancelled" => T("Generation stopped; partial response retained.", "Generazione fermata; risposta parziale conservata."),
                        _ => T("Generation interrupted; partial response retained.", "Generazione interrotta; risposta parziale conservata.")
                    },
                    TextWrapping = TextWrapping.Wrap, Opacity = 0.8, FontSize = 12
                };
                AutomationProperties.SetAutomationId(status, "Chat_TextInterruption_Status");
                panel.Children.Add(status);
                if (ChatSession.Current.CanResumeInterrupted(message))
                {
                    var resume = new Button { Content = T("Continue partial response", "Continua risposta parziale") };
                    AutomationProperties.SetAutomationId(resume, "Chat_TextInterruption_Resume");
                    resume.Click += async (_, _) => await ChatSession.Current.ResumeInterruptedAsync(message);
                    panel.Children.Add(resume);
                }
            }
        }

        /// <summary>Collapsible "Thinking" block for a reasoning model's chain-of-thought
        /// (ChatMessage.Reasoning). Plain text, not markdown - reasoning_content is prose, not
        /// formatted output meant to be rendered.</summary>
        private FrameworkElement BuildReasoningPanel(string? reasoning, MessageVisuals? visuals, bool defaultExpanded, bool incognito)
        {
            var header = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            header.Children.Add(new TextBlock { Text = "💭", FontSize = 13 });
            var headerText = new TextBlock { Text = T("Thinking", "Ragionamento"), FontSize = 12, Opacity = 0.75 };
            header.Children.Add(headerText);

            var body = new TextBlock
            {
                Text = reasoning,
                TextWrapping = TextWrapping.Wrap,
                Opacity = 0.7,
                FontSize = 13,
                IsTextSelectionEnabled = !incognito
            };

            var expander = new Expander
            {
                Header = header,
                Content = body,
                IsExpanded = visuals?.ReasoningExpandedOverride ?? defaultExpanded,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Margin = new Thickness(0, 0, 0, 8)
            };
            if (visuals != null)
            {
                expander.Expanding += (s, e) => visuals.ReasoningExpandedOverride = true;
                expander.Collapsed += (s, e) => visuals.ReasoningExpandedOverride = false;
            }
            return expander;
        }

        private sealed record ReasoningTag(string Text, bool Incognito);

        private void AppendAttachmentPreviews(
            Panel panel, ChatMessage message, HorizontalAlignment alignment)
        {
            if (message.Attachments == null) return;
            foreach (ChatAttachment attachment in message.Attachments)
            {
                if (!File.Exists(attachment.LocalPath)) continue;
                try
                {
                    if (attachment.MediaType != null
                        && attachment.MediaType.StartsWith("video/", StringComparison.OrdinalIgnoreCase))
                    {
                        panel.Children.Add(new MediaPlayerElement
                        {
                            Source = MediaSource.CreateFromUri(new Uri(attachment.LocalPath)),
                            AreTransportControlsEnabled = true,
                            AutoPlay = false,
                            Width = 520,
                            Height = 320,
                            HorizontalAlignment = alignment,
                            Margin = new Thickness(0, 8, 0, 4)
                        });
                        continue;
                    }
                    if (attachment.MediaType != null
                        && attachment.MediaType.StartsWith("audio/", StringComparison.OrdinalIgnoreCase))
                    {
                        panel.Children.Add(BuildChatAttachmentAudio(message, attachment, alignment));
                        continue;
                    }
                    if (attachment.MediaType == null
                        || !attachment.MediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
                    {
                        var documentContent = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
                        documentContent.Children.Add(new FontIcon { Glyph = "\uE8A5", FontSize = 14 });
                        documentContent.Children.Add(new TextBlock { Text = attachment.FileName, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 340 });
                        var documentButton = new Button
                        {
                            Content = documentContent,
                            MaxWidth = 420,
                            HorizontalAlignment = alignment,
                            Margin = new Thickness(0, 8, 0, 4)
                        };
                        ToolTipService.SetToolTip(documentButton, T("Open attached document", "Apri il documento allegato"));
                        documentButton.Click += (s, e) => { _ = OpenMediaExternallyAsync(attachment); };
                        panel.Children.Add(documentButton);
                        continue;
                    }
                    var preview = new Image
                    {
                        // Reserve the preview's layout immediately. BitmapImage decodes
                        // asynchronously; with only MaxWidth/MaxHeight a restored conversation
                        // initially measured this button at zero height, leaving an invisible
                        // image hit target over the action row until another layout pass.
                        Width = 420,
                        Height = 360,
                        Stretch = Stretch.Uniform,
                        HorizontalAlignment = alignment,
                        Margin = new Thickness(0, 8, 0, 4)
                    };
                    _ = LoadImagePreviewAsync(preview, attachment.LocalPath);
                    var open = new Button
                    {
                        Content = preview,
                        Background = null,
                        BorderThickness = new Thickness(0),
                        Padding = new Thickness(0),
                        HorizontalAlignment = alignment
                    };
                    ToolTipService.SetToolTip(open, T("Open image viewer", "Apri il visualizzatore di immagini"));
                    open.Click += (s, e) => { _ = ShowImageViewerAsync(attachment); };
                    panel.Children.Add(open);
                }
                catch (Exception ex)
                {
                    Log.Write("Image preview failed: " + ex.Message);
                }
            }
        }

        private static async Task LoadImagePreviewAsync(Image target, string path)
        {
            try
            {
                StorageFile file = await StorageFile.GetFileFromPathAsync(path);
                using Windows.Storage.Streams.IRandomAccessStream stream = await file.OpenReadAsync();
                var bitmap = new BitmapImage();
                await bitmap.SetSourceAsync(stream);
                target.Source = bitmap;
            }
            catch (Exception ex)
            {
                Log.Write("Image preview failed: " + ex.Message);
            }
        }

        private FrameworkElement BuildThinkingIndicator(out Storyboard board)
        {
            var panel = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 5,
                Margin = new Thickness(0, 6, 0, 6),
                HorizontalAlignment = HorizontalAlignment.Left
            };

            var combined = new Storyboard();
            Style? dotStyle = LocalStyle("PaRuXThinkingDotStyle");

            for (int i = 0; i < 3; i++)
            {
                var dot = new Border { Opacity = 0.25 };
                if (dotStyle != null)
                {
                    dot.Style = dotStyle;
                }
                else
                {
                    dot.Width = 7;
                    dot.Height = 7;
                    dot.CornerRadius = new CornerRadius(4);
                }
                panel.Children.Add(dot);

                try
                {
                    var pulse = new DoubleAnimation
                    {
                        From = 0.25,
                        To = 1.0,
                        Duration = new Duration(TimeSpan.FromMilliseconds(480)),
                        BeginTime = TimeSpan.FromMilliseconds(i * 160),
                        AutoReverse = true,
                        RepeatBehavior = RepeatBehavior.Forever,
                        EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
                    };
                    Storyboard.SetTarget(pulse, dot);
                    Storyboard.SetTargetProperty(pulse, "Opacity");
                    combined.Children.Add(pulse);
                }
                catch (Exception ex)
                {
                    Log.Write("Thinking dot animation failed: " + ex.Message);
                }
            }

            try { combined.Begin(); }
            catch (Exception ex) { Log.Write("Thinking indicator failed: " + ex.Message); }

            board = combined;
            return panel;
        }

        private static void RetireLocalComputerUseReview(
            MessageVisuals visuals, ChatComputerUseReceipt.DispatchReview? review)
        {
            if (ReferenceEquals(visuals.LocalComputerUseReview, review)) return;
            visuals.LocalComputerUseReview = review;
            visuals.LocalComputerUseReviewRevision++;
            if (visuals.CheckLocalComputerUseActions is { } button)
            {
                button.IsEnabled = review != null;
                button.Visibility = review == null ? Visibility.Collapsed : Visibility.Visible;
            }
            if (visuals.LocalComputerUseActions is { } details)
            {
                details.Text = string.Empty;
                details.Visibility = Visibility.Collapsed;
            }
        }

        private void AddLocalComputerUseReview(StackPanel column, ChatMessage message, MessageVisuals visuals, Style? style)
        {
            var check = new Button
            {
                Content = T("Verify action signatures", "Verifica le firme delle azioni"),
                Visibility = Visibility.Collapsed
            };
            var details = new TextBlock { TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
            if (style != null) details.Style = style;
            AutomationProperties.SetAutomationId(check, "Chat_Message_VerifyLocalComputerUseActions");
            AutomationProperties.SetAutomationId(details, "Chat_Message_LocalComputerUseActionVerification");
            AutomationProperties.SetLiveSetting(details, AutomationLiveSetting.Polite);
            visuals.CheckLocalComputerUseActions = check;
            visuals.LocalComputerUseActions = details;
            column.Children.Add(check);
            column.Children.Add(details);
            check.Unloaded += (_, _) =>
            {
                visuals.LocalComputerUseReviewRevision++;
                details.Text = string.Empty;
                details.Visibility = Visibility.Collapsed;
                check.IsEnabled = visuals.LocalComputerUseReview != null;
            };
            check.Click += async (_, _) =>
            {
                ChatComputerUseReceipt.DispatchReview? review = visuals.LocalComputerUseReview;
                long revision = visuals.LocalComputerUseReviewRevision;
                bool IsCurrent() => review != null && IsLoaded && check.IsLoaded
                    && check.Visibility == Visibility.Visible
                    && _visuals.TryGetValue(message, out MessageVisuals? live) && ReferenceEquals(visuals, live)
                    && ReferenceEquals(visuals.LocalComputerUseReview, review)
                    && visuals.LocalComputerUseReviewRevision == revision
                    && review.Matches(ChatSession.Current.Conversation, message)
                    && ChatComputerUseReceipt.OwnsDisplayedReceipt(ChatSession.Current.Conversation, message);
                if (!IsCurrent() || !check.IsEnabled || review is null) return;
                check.IsEnabled = false;
                details.Text = T("Checking action signatures…", "Verifica delle firme delle azioni…");
                details.Visibility = Visibility.Visible;
                ComputerUseRunAttestation.VerifiedActionDispatches? verified;
                try { verified = await Task.Run(() => review.Verify()); }
                catch (Exception) { verified = null; }
                if (!IsCurrent()) return;
                details.Text = ComputerUseGuiReceiptPresenter.BuildVerifiedDispatchReview(verified, ChatItalian);
                details.Visibility = Visibility.Visible;
                check.IsEnabled = true;
            };
        }

        /// <summary>
        /// Shows or hides the streaming caret and the Copy/Regenerate row for one
        /// message, and upgrades the bubble to the error style if the turn failed.
        /// </summary>
        private void SyncStreamingChrome(ChatMessage message)
        {
            MessageVisuals? visuals;
            if (!_visuals.TryGetValue(message, out visuals)) return;

            SyncMediaPanel(message, visuals);
            bool streaming = message.IsStreaming;
            bool hasContent = !string.IsNullOrEmpty(message.Content);

            if (visuals.LocalComputerUseReceipt is { } receiptLine)
            {
                Conversation owner = ChatSession.Current.Conversation;
                if (!ChatComputerUseReceipt.OwnsDisplayedReceipt(owner, message)
                    || message.LocalComputerUseReceipt is not { } outcome)
                {
                    receiptLine.Text = string.Empty;
                    receiptLine.Visibility = Visibility.Collapsed;
                    visuals.DisplayedComputerUseScope = null;
                    RetireLocalComputerUseReview(visuals, null);
                }
                else if (visuals.DisplayedComputerUseScope?.Matches(owner, message) != true)
                {
                    visuals.DisplayedComputerUseScope = new(owner, message, outcome);
                    // Retire an existing detail result before checking the new scope.
                    RetireLocalComputerUseReview(visuals, null);
                    receiptLine.Text = ChatComputerUseReceipt.BuildLine(owner,
                        message, outcome) ?? string.Empty;
                    receiptLine.Visibility = receiptLine.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
                    var review = ChatComputerUseReceipt.CaptureDispatchReview(owner, message);
                    if (review != null && visuals.CheckLocalComputerUseActions is null &&
                        visuals.LocalComputerUseReviewColumn is { } reviewColumn)
                        AddLocalComputerUseReview(reviewColumn, message, visuals, receiptLine.Style);
                    RetireLocalComputerUseReview(visuals, review);
                }
            }

            if (visuals.Caret != null)
            {
                bool showCaret = streaming && hasContent;
                visuals.Caret.Visibility = showCaret ? Visibility.Visible : Visibility.Collapsed;

                if (showCaret && visuals.CaretAnimation == null && !visuals.CaretAnimationFailed)
                {
                    visuals.CaretAnimation = PulseForever(visuals.Caret, 1.0, 0.15, 620, 0);
                    if (visuals.CaretAnimation == null) visuals.CaretAnimationFailed = true;
                }
                else if (!showCaret && visuals.CaretAnimation != null)
                {
                    StopBoard(visuals.CaretAnimation);
                    visuals.CaretAnimation = null;
                    visuals.Caret.Opacity = 1;
                }
            }

            if (visuals.Actions != null)
            {
                visuals.Actions.Visibility = streaming ? Visibility.Collapsed : Visibility.Visible;
            }

            // Re-checked on every flush, not decided once at message construction: SkillUsed isn't
            // known until the skill_selected SSE event arrives, which is after the button was built.
            if (visuals.EditButton != null)
            {
                visuals.EditButton.Visibility = IsGrillMeTurn(message) ? Visibility.Collapsed : Visibility.Visible;
            }

            if (visuals.SwitchBadge != null)
            {
                visuals.SwitchBadge.Visibility = message.SwitchedToUncensored
                    ? Visibility.Visible : Visibility.Collapsed;
            }

            if (visuals.Sources != null)
            {
                List<string>? sources = message.RagSources;
                bool hasSources = sources is { Count: > 0 };
                bool hasSkill = !string.IsNullOrEmpty(message.SkillUsed);
                if (hasSources && hasSkill)
                    visuals.Sources.Text = T("Skill: ", "Skill: ") + message.SkillUsed + T("  ·  Retrieved context: ", "  ·  Contesto recuperato: ") + string.Join(", ", sources!);
                else if (hasSkill)
                    visuals.Sources.Text = T("Skill: ", "Skill: ") + message.SkillUsed;
                else if (hasSources)
                    visuals.Sources.Text = T("Retrieved context: ", "Contesto recuperato: ") + string.Join(", ", sources!);
                visuals.Sources.Visibility = (hasSources || hasSkill) ? Visibility.Visible : Visibility.Collapsed;
                if (visuals.CopyRetrievedSources is { } copySources)
                {
                    visuals.DisplayedSourceCopy = !streaming && !message.IsError
                        ? ChatRetrievedSourceCopy.Read(sources) : null;
                    copySources.Visibility = visuals.DisplayedSourceCopy is null ? Visibility.Collapsed : Visibility.Visible;
                }
            }

            if (visuals.Provenance != null)
            {
                string? label = _isSimpleMode
                    ? T(AnsweringModelLabelFormatter.Format(message.ModelId, message.ManualLock), AnsweringModelLabelFormatter.FormatItalian(message.ModelId, message.ManualLock))
                    : ChatProvenance.FormatLabel(
                    message.ModelId, message.Provider, message.Locality, message.FallbackReason);
                visuals.Provenance.Visibility = label == null ? Visibility.Collapsed : Visibility.Visible;
                if (label != null)
                {
                    string detail = string.IsNullOrWhiteSpace(message.FallbackReason)
                        ? label
                        : label + ". " + message.FallbackReason;
                    visuals.Provenance.Text = label;
                    AutomationProperties.SetName(visuals.Provenance, detail);
                    ToolTipService.SetToolTip(visuals.Provenance, detail);
                }
            }

            if (visuals.Usage != null)
            {
                // Advanced shows the server-reported token usage under each reply; Normal stays quiet (use /usage on demand).
                string? usageLine = _isSimpleMode ? null
                    : PaRuX.Intelligence.ChatTokenUsageFormatter.FormatLine(message.Usage, ChatItalian);
                visuals.Usage.Visibility = usageLine == null ? Visibility.Collapsed : Visibility.Visible;
                if (usageLine != null)
                {
                    visuals.Usage.Text = usageLine;
                    string detail = T("Token usage reported by the model server for this reply.", "Uso dei token riportato dal server del modello per questa risposta.");
                    AutomationProperties.SetName(visuals.Usage, usageLine + ". " + detail);
                    ToolTipService.SetToolTip(visuals.Usage, detail);
                }
            }

            // IsError is only set once the turn has failed, i.e. after the bubble
            // was built, so the style has to be swapped in here rather than there.
            if (message.IsError && visuals.Bubble != null && !visuals.ErrorStyleApplied)
            {
                Style? error = AppStyle("PaRuXErrorBubbleStyle");
                if (error != null) visuals.Bubble.Style = error;
                visuals.ErrorStyleApplied = true;
            }
        }

        private void SyncAllStreamingChrome()
        {
            foreach (ChatMessage m in ChatSession.Current.Conversation.Messages) SyncStreamingChrome(m);
        }

        // The caller supplies membership from its admitted paint event or its exact
        // owner's rebuild enumeration. Never infer the row's owner from the active view.
        private void AppendMessageElement(ChatMessage message, bool animate,
            Conversation owner, ComposerAttachmentVisit? visit)
        {
            if (!OwnsComposerVisit(owner, visit)) return;
            var content = new StackPanel();
            _contentPanels[message] = content;

            var visuals = new MessageVisuals { RenderAsIncognito = owner.IsIncognito };
            SetMessageVisual(message, visuals);

            string styleKey = message.Role == "user"
                ? "PaRuXUserBubbleStyle"
                : (message.IsError ? "PaRuXErrorBubbleStyle" : "PaRuXAssistantBubbleStyle");

            var bubble = new Border { Child = content, ContextFlyout = BuildMessageBranchFlyout(message) };
            Style? bubbleStyle = AppStyle(styleKey);
            if (bubbleStyle != null) bubble.Style = bubbleStyle;
            visuals.Bubble = bubble;
            visuals.ErrorStyleApplied = message.IsError;

            FrameworkElement row;

            if (message.Role == "user")
            {
                var stack = new StackPanel { HorizontalAlignment = HorizontalAlignment.Right };
                stack.Children.Add(bubble);

                if (!string.IsNullOrEmpty(message.Route))
                {
                    stack.Children.Add(BuildRouteBadge(message.Route));
                }
                stack.Children.Add(BuildTimestampCaption(message.TimestampUtc, HorizontalAlignment.Right));
                stack.Children.Add(BuildUserMessageActions(message));
                row = stack;
            }
            else
            {
                // Avatar column + a borderless reply that blends into the page.
                var grid = new Grid { HorizontalAlignment = HorizontalAlignment.Stretch };
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

                Border avatar = BuildAvatar();
                Grid.SetColumn(avatar, 0);
                grid.Children.Add(avatar);

                var column = new StackPanel();
                Grid.SetColumn(column, 1);

                FrameworkElement switchBadge = BuildSwitchedToUncensoredBadge();
                switchBadge.Visibility = message.SwitchedToUncensored ? Visibility.Visible : Visibility.Collapsed;
                visuals.SwitchBadge = switchBadge;
                column.Children.Add(switchBadge);

                column.Children.Add(bubble);

                var sources = new TextBlock { Margin = new Thickness(0, 4, 0, 0), TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
                Style? sourcesStyle = LocalStyle("PaRuXMessageRouteTextStyle");
                if (sourcesStyle != null) sources.Style = sourcesStyle;
                visuals.Sources = sources;
                AutomationProperties.SetAutomationId(sources, "Chat_Message_Sources_Text");
                column.Children.Add(sources);
                if (!owner.IsIncognito && message.Role == "assistant")
                {
                    var copySources = new Button
                    {
                        Content = T("Copy retrieved source labels", "Copia le fonti recuperate"),
                        Visibility = Visibility.Collapsed
                    };
                    AutomationProperties.SetAutomationId(copySources, "Chat_Message_CopyRetrievedSources_Button");
                    ToolTipService.SetToolTip(copySources, T(
                        "Copies only the displayed labels, without Windows clipboard history or roaming. Other apps can read the clipboard.",
                        "Copia solo le etichette mostrate, senza cronologia o sincronizzazione degli appunti Windows. Le altre app possono leggere gli appunti."));
                    visuals.CopyRetrievedSources = copySources;
                    ConfigureRetrievedSourceCopy(copySources, message, visuals, owner, visit);
                    column.Children.Add(copySources);
                }


                var provenance = new TextBlock { Margin = new Thickness(0, 2, 0, 0), TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
                Style? provenanceStyle = LocalStyle("PaRuXMessageRouteTextStyle");
                if (provenanceStyle != null) provenance.Style = provenanceStyle;
                AutomationProperties.SetAutomationId(provenance, "parux-message-provenance");
                visuals.Provenance = provenance;
                column.Children.Add(provenance);

                var usage = new TextBlock { Margin = new Thickness(0, 2, 0, 0), TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
                Style? usageStyle = LocalStyle("PaRuXMessageRouteTextStyle");
                if (usageStyle != null) usage.Style = usageStyle;
                AutomationProperties.SetAutomationId(usage, "Chat_Message_TokenUsage_Text");
                visuals.Usage = usage;
                column.Children.Add(usage);

                var receipt = new TextBlock { Margin = new Thickness(0, 2, 0, 0), TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
                if (usageStyle != null) receipt.Style = usageStyle;
                AutomationProperties.SetAutomationId(receipt, "Chat_Message_LocalComputerUseReceipt_Text");
                visuals.LocalComputerUseReceipt = receipt;
                column.Children.Add(receipt);
                visuals.LocalComputerUseReviewColumn = column;

                var caret = new Border { Visibility = Visibility.Collapsed };
                Style? caretStyle = LocalStyle("PaRuXStreamCaretStyle");
                if (caretStyle != null)
                {
                    caret.Style = caretStyle;
                }
                else
                {
                    caret.Width = 7;
                    caret.Height = 16;
                    caret.CornerRadius = new CornerRadius(4);
                }
                visuals.Caret = caret;
                column.Children.Add(caret);

                FrameworkElement actions = BuildAssistantActions(message, visuals);
                visuals.Actions = actions;
                column.Children.Add(actions);
                column.Children.Add(BuildMediaPanel(message, visuals));
                column.Children.Add(BuildTimestampCaption(message.TimestampUtc, HorizontalAlignment.Left));

                grid.Children.Add(column);
                row = grid;
            }

            RenderInto(content, message);
            MessagesPanel.Children.Add(row);
            SyncStreamingChrome(message);
            ApplyBubbleAppearance(message, visuals);

            if (animate) PlayEntrance(row);
        }

        private Border BuildAvatar()
        {
            var avatar = new Border();
            Style? avatarStyle = LocalStyle("PaRuXAvatarStyle");
            if (avatarStyle != null)
            {
                avatar.Style = avatarStyle;
            }
            else
            {
                avatar.Width = 26;
                avatar.Height = 26;
                avatar.CornerRadius = new CornerRadius(13);
                avatar.Margin = new Thickness(0, 2, 12, 0);
                avatar.VerticalAlignment = VerticalAlignment.Top;
            }

            var glyph = new TextBlock { Text = "N" };
            Style? glyphStyle = LocalStyle("PaRuXAvatarGlyphStyle");
            if (glyphStyle != null) glyph.Style = glyphStyle;
            avatar.Child = glyph;

            // A persona attached to a Character Studio character shows that character's portrait instead of the initial.
            if (ChatPortrait.Source is { } portrait)
            {
                avatar.Background = new Microsoft.UI.Xaml.Media.ImageBrush { ImageSource = portrait, Stretch = Microsoft.UI.Xaml.Media.Stretch.UniformToFill };
                avatar.Child = null;
            }

            return avatar;
        }

        /// <summary>
        /// Small local-time caption shown under each message bubble. The chat had no way to tell
        /// when a turn actually happened - real value for a long-running native coding task, where
        /// distinguishing "posted a minute ago" from "posted an hour ago" matters and the transcript
        /// otherwise reads as an undated wall of text.
        /// </summary>
        private FrameworkElement BuildTimestampCaption(DateTime timestampUtc, HorizontalAlignment alignment)
        {
            DateTime local = timestampUtc.ToLocalTime();
            var text = new TextBlock
            {
                Text = local.ToString("HH:mm"),
                Margin = new Thickness(0, 2, 2, 0),
                HorizontalAlignment = alignment
            };
            Style? textStyle = LocalStyle("PaRuXMessageRouteTextStyle");
            if (textStyle != null) text.Style = textStyle;
            ToolTipService.SetToolTip(text, local.ToString("dddd d MMMM yyyy, HH:mm:ss"));
            return text;
        }

        private FrameworkElement BuildRouteBadge(string route)
        {
            var badge = new Border();
            Style? badgeStyle = LocalStyle("PaRuXMessageRoutePillStyle");
            if (badgeStyle != null)
            {
                badge.Style = badgeStyle;
            }
            else
            {
                badge.CornerRadius = new CornerRadius(999);
                badge.Padding = new Thickness(8, 1, 8, 1);
                badge.HorizontalAlignment = HorizontalAlignment.Right;
                badge.Margin = new Thickness(0, 4, 2, 0);
            }

            var text = new TextBlock { Text = T(route, RouterService.LabelToItalian(route)) };
            Style? textStyle = LocalStyle("PaRuXMessageRouteTextStyle");
            if (textStyle != null) text.Style = textStyle;
            badge.Child = text;

            ToolTipService.SetToolTip(badge, T("PaRuX routed this turn to: ", "PaRuX ha instradato questo turno a: ") + route);
            return badge;
        }

        private FrameworkElement BuildSwitchedToUncensoredBadge()
        {
            var badge = new Border { Margin = new Thickness(0, 0, 0, 4), HorizontalAlignment = HorizontalAlignment.Left };
            Style? badgeStyle = LocalStyle("PaRuXMessageRoutePillStyle");
            if (badgeStyle != null)
            {
                badge.Style = badgeStyle;
            }
            else
            {
                badge.CornerRadius = new CornerRadius(999);
                badge.Padding = new Thickness(8, 1, 8, 1);
            }

            var text = new TextBlock { Text = T("Switched to Uncensored", "Passato a Senza censura") };
            Style? textStyle = LocalStyle("PaRuXMessageRouteTextStyle");
            if (textStyle != null) text.Style = textStyle;
            badge.Child = text;

            ToolTipService.SetToolTip(badge,
                T("Standard declined or fell short here, so PaRuX automatically retried on the local Uncensored model.", "Standard ha rifiutato o non è bastato qui, quindi PaRuX ha riprovato automaticamente sul modello locale Senza censura."));
            return badge;
        }

        private FrameworkElement BuildAssistantActions(ChatMessage message, MessageVisuals visuals)
        {
            if (message.CharacterReferenceAction == ChatCharacterReferencePolicy.StoryNarration)
                return BuildStoryNarrationActions(message);
            var actions = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 4,
                Margin = new Thickness(0, 4, 0, 0)
            };

            Button copy = BuildActionButton("\uE8C8", T("Copy", "Copia"));
            ConfigureMessageCopy(copy, message, assistant: true);
            actions.Children.Add(copy);

            Button readAloud = BuildActionButton("", "Read aloud");
            ConfigureReadAloudButton(readAloud, message);
            actions.Children.Add(readAloud);

            if (message.CharacterReferenceAction == ChatCharacterReferencePolicy.StoryComicDraft && message.ComicStory is not null)
            {
                Button discuss = BuildActionButton("\uE8BD", T("Discuss this story", "Parla di questa storia"));
                AutomationProperties.SetAutomationId(discuss, "Chat_DiscussComicDraft");
                discuss.Click += (_, _) =>
                {
                    if (ChatSession.Current.TryBeginComicDiscussion(message))
                        InputBox.Focus(FocusState.Programmatic);
                    else
                        ShowTransientStatus(T("Choose the current story in this chat when PaRuX is idle and not in Gaming Mode.",
                            "Scegli la storia corrente di questa chat quando PaRuX non è occupato né in modalità Gaming."));
                };
                actions.Children.Add(discuss);

                Button revise = BuildActionButton("\uE70F", T("Revise story text", "Rielabora il racconto"));
                AutomationProperties.SetAutomationId(revise, "Chat_ReviseComicNarrative");
                revise.Click += (_, _) =>
                {
                    if (ChatSession.Current.PrepareComicNarrativeRevision(message, InputBox.Text) is { } seed
                        && string.IsNullOrEmpty(InputBox.Text))
                    {
                        InputBox.Text = seed;
                        InputBox.Focus(FocusState.Programmatic);
                        InputBox.SelectionStart = InputBox.Text.Length;
                    }
                    else
                        ShowTransientStatus(T("Open the current story with an empty composer to prepare a text revision.",
                            "Apri la storia corrente con il campo di scrittura vuoto per preparare una revisione del testo."));
                };
                actions.Children.Add(revise);

                Button editStory = BuildActionButton("\uE70F", T("Edit story text directly", "Modifica direttamente il testo"));
                AutomationProperties.SetAutomationId(editStory, "Chat_EditComicStoryText");
                editStory.Click += async (_, _) => await ShowComicStoryTextEditorAsync(message, editStory);
                actions.Children.Add(editStory);

                Button editPanel = BuildActionButton("\uE8EC", T("Edit comic panels", "Modifica vignette del fumetto"));
                AutomationProperties.SetAutomationId(editPanel, "Chat_EditComicPanelText");
                editPanel.Click += async (_, _) => await ShowComicPanelEditorAsync(message, editPanel);
                actions.Children.Add(editPanel);

                Button copyBrief = BuildActionButton("\uE8C8", T("Preview or copy comic brief", "Anteprima o copia del riepilogo"));
                AutomationProperties.SetAutomationId(copyBrief, "Chat_CopyComicTextBrief");
                copyBrief.Click += async (_, _) => await ShowComicBriefAsync(message);
                actions.Children.Add(copyBrief);

                Button copyToScene = BuildActionButton("\uE8C8", T("Use a panel description in the storyboard", "Usa la descrizione di una vignetta nello storyboard"));
                AutomationProperties.SetAutomationId(copyToScene, "Chat_Comic_CopyDescriptionToScene");
                copyToScene.Click += async (_, _) => await ShowComicStoryboardCopyAsync(message);
                actions.Children.Add(copyToScene);

                if (ChatSession.Current.CanOfferComicTextRestore(message))
                {
                    Button restore = BuildActionButton("\uE7A7", T("Restore previous draft text", "Ripristina il testo della bozza precedente"));
                    AutomationProperties.SetAutomationId(restore, "Chat_RestorePreviousComicDraft");
                    var restoreSession = ChatSession.Current;
                    var restoreOwner = restoreSession.Conversation;
                    var restoreVisit = _boundAttachmentVisit;
                    long restoreRevision = restoreSession.ConversationRevision;
                    long restoreVisual = Interlocked.Read(ref _dictationVisualRevision);
                    bool OwnsRestoreCard() => IsLoaded && restore.IsLoaded && restore.IsEnabled
                        && XamlRoot is not null && restore.XamlRoot == XamlRoot && actions.Children.Contains(restore)
                        && Visibility == Visibility.Visible && actions.Visibility == Visibility.Visible
                        && restore.Visibility == Visibility.Visible && restoreSession.ConversationRevision == restoreRevision
                        && restoreVisual == Interlocked.Read(ref _dictationVisualRevision)
                        && OwnsComposerVisit(restoreOwner, restoreVisit);
                    restore.Click += (_, _) =>
                    {
                        if (OwnsRestoreCard() && !restoreSession.TryRestorePreviousComicDraft(message, OwnsRestoreCard))
                            ShowTransientStatus(T("Open the current comic revision and confirm its original reference. No draft was changed.",
                                "Apri la revisione corrente del fumetto con il suo riferimento originale. Nessuna bozza è stata modificata."), OwnsRestoreCard);
                    };
                    actions.Children.Add(restore);
                }
            }
            else if (!ChatCharacterReferencePolicy.IsComicTurn(message)
                && !ChatCharacterReferencePolicy.HasPinnedImageEditBinding(ChatSession.Current.Conversation, message))
            {
                Button regenerate = BuildActionButton("\uE72C", T("Regenerate", "Rigenera"));
                // Use the selected reply, not the latest assistant turn in the conversation.
                regenerate.Click += (s, e) => { _ = ChatSession.Current.RegenerateAsync(message); };
                actions.Children.Add(regenerate);
            }
            actions.Children.Add(BuildBranchActionButton(message));

            // Not offered for a Grill Me turn: its Content is the forced quiz JSON, not prose a
            // user would hand-edit, and continuing a truncated JSON prefix isn't guaranteed to
            // still satisfy the schema the way a fresh generation call does. Built unconditionally
            // and hidden via SyncStreamingChrome rather than skipped here: at this point (message
            // construction) SkillUsed has not been set yet - it arrives later via the
            // skill_selected SSE event - so IsGrillMeTurn(message) would always read false here and
            // the button would show for every turn regardless of skill.
            if (!ChatCharacterReferencePolicy.IsComicTurn(message))
            {
                Button edit = BuildActionButton("\uE70F", T("Edit and continue", "Modifica e continua"));
                edit.Click += (s, e) => BeginEditingMessage(message);
                actions.Children.Add(edit);
                visuals.EditButton = edit;
            }

            Brush? ratingActiveBrush = LocalBrush("PaRuXBrandTextBrush");
            Brush? ratingQuietBrush = LocalBrush("PaRuXDotOffBrush");

            // E8E1 is "Like" and E8E0 is "Dislike" in Segoe Fluent Icons; E8E2 (used before) is "Align right".
            Button thumbsUp = BuildActionButton("\uE8E1", T("Good reply", "Risposta utile"));
            Button thumbsDown = BuildActionButton("\uE8E0", T("Not useful", "Non utile"));
            void SyncRatingButtons()
            {
                thumbsUp.Foreground = message.FeedbackRating == "up" ? ratingActiveBrush : ratingQuietBrush;
                thumbsDown.Foreground = message.FeedbackRating == "down" ? ratingActiveBrush : ratingQuietBrush;
            }
            thumbsUp.Click += (s, e) =>
            {
                message.FeedbackRating = message.FeedbackRating == "up" ? null : "up";
                SyncRatingButtons();
                ChatSession.Current.Persist();
            };
            thumbsDown.Click += (s, e) =>
            {
                message.FeedbackRating = message.FeedbackRating == "down" ? null : "down";
                SyncRatingButtons();
                ChatSession.Current.Persist();
            };
            SyncRatingButtons();
            actions.Children.Add(thumbsUp);
            actions.Children.Add(thumbsDown);

            Button trainingCandidate = BuildActionButton("\uE734", message.TrainingCandidate
                ? T("Marked as a training candidate", "Contrassegnato come candidato al training")
                : T("Save as a training candidate", "Salva come candidato al training"));
            trainingCandidate.Foreground = message.TrainingCandidate ? ratingActiveBrush : ratingQuietBrush;
            trainingCandidate.Click += (s, e) =>
            {
                message.TrainingCandidate = !message.TrainingCandidate;
                trainingCandidate.Foreground = message.TrainingCandidate ? ratingActiveBrush : ratingQuietBrush;
                ToolTipService.SetToolTip(trainingCandidate, message.TrainingCandidate ? T("Marked as a training candidate", "Contrassegnato come candidato al training") : T("Save as a training candidate", "Salva come candidato al training"));
                ChatSession.Current.Persist();
                ShowTransientStatus(message.TrainingCandidate ? T("Saved as a training candidate.", "Salvato come candidato al training.") : T("Removed from training candidates.", "Rimosso dai candidati al training."));
            };
            actions.Children.Add(trainingCandidate);

            if (BuildReplyCodingTaskAction(message, visuals) is { } codingTask)
                actions.Children.Add(codingTask);
            actions.Children.Add(BuildMoreMessageActionsButton(message));

            if (message.ActionKind == "computer-launch" && !string.IsNullOrWhiteSpace(message.ActionPayload))
            {
                Conversation approvalConversation = ChatSession.Current.Conversation;
                // "Allow once": the card authorizes exactly one execution, consumed by its first click.
                bool spent = new ComputerUseApprovalState(message.ActionConsumed).Consumed;
                var runComputerAction = new Button
                {
                    Content = spent ? ComputerUseApprovalState.UsedLabel
                        : string.IsNullOrWhiteSpace(message.ActionLabel) ? T("Run action", "Esegui l'azione") : message.ActionLabel,
                    IsEnabled = !spent,
                    Margin = new Thickness(8, 0, 0, 0),
                    Padding = new Thickness(12, 4, 12, 4)
                };
                runComputerAction.Click += async (s, e) =>
                {
                    if (!ReferenceEquals(approvalConversation, ChatSession.Current.Conversation)
                        || !approvalConversation.Messages.Contains(message)) return;
                    // Gaming Mode refuses before the approval is spent, so a refused click leaves the card usable.
                    string? gamingRefusal = ComputerUseAuthorizationPolicy.GamingRefusal(GamingManager.Current.IsActive);
                    if (gamingRefusal != null)
                    {
                        ShowTransientStatus(gamingRefusal);
                        return;
                    }

                    (ComputerUseApprovalState next, bool mayExecute) =
                        new ComputerUseApprovalState(message.ActionConsumed).TryExecute(message.ActionPayload);
                    if (!mayExecute)
                    {
                        runComputerAction.IsEnabled = false;
                        runComputerAction.Content = ComputerUseApprovalState.UsedLabel;
                        return;
                    }

                    // Consume and persist before the first await, so a second click or a restart cannot replay it.
                    message.ActionConsumed = next.Consumed;
                    runComputerAction.IsEnabled = false;
                    ChatSession.Current.Persist();
                    ShowTransientStatus(T("Running the approved local action…", "Esecuzione dell'azione locale approvata…"));
                    ComputerActionResult result = await ComputerUseService.ExecuteAsync(message.ActionPayload);
                    ShowTransientStatus(result.Message);
                    runComputerAction.Content = result.Message;
                    if (result.ShellCallAttempted && !approvalConversation.IsIncognito
                        && ReferenceEquals(approvalConversation, ChatSession.Current.Conversation)
                        && approvalConversation.Messages.Contains(message))
                    {
                        ChatMessage observed = ChatSession.Current.AppendLiveAssistantMessage();
                        ConversationBranching.EnsureMessageId(observed);
                        // The former status message remains transient. The
                        // new stored evidence never copies paths or shell diagnostics.
                        observed.Content = result.ShellReturnedProcessHandle
                            ? T("A local launch returned a process handle.", "L'avvio locale ha restituito un handle di processo.")
                            : T("A local launch was attempted.", "È stato tentato un avvio locale.");
                        observed.IsError = !result.Success;
                        observed.IsStreaming = false;
                        observed.LocalComputerUseReceipt = ChatComputerUseReceipt.CaptureDirectLaunch(approvalConversation,
                            observed, result.ShellReturnedProcessHandle);
                        ChatSession.Current.NotifyMessageUpdated(observed);
                        ChatSession.Current.Persist();
                        HistoryStore.TrySaveLocalComputerUseReceipt(approvalConversation, observed);
                    }
                };
                actions.Children.Add(runComputerAction);
            }

            if (message.ActionKind == "computer-agent" && !string.IsNullOrWhiteSpace(message.ActionPayload))
            {
                // "Allow once": the card authorizes one run. Its first click consumes the approval, and the button stays
                // disabled afterwards, so the same goal cannot be run again from this card.
                Conversation approvalConversation = ChatSession.Current.Conversation;
                bool spent = new ComputerUseApprovalState(message.ActionConsumed).Consumed;
                var runAgent = new Button
                {
                    Content = spent ? ComputerUseApprovalState.UsedLabel
                        : string.IsNullOrWhiteSpace(message.ActionLabel) ? T("Let PaRuX control the screen", "Lascia che PaRuX controlli lo schermo") : message.ActionLabel,
                    IsEnabled = !spent,
                    Margin = new Thickness(8, 0, 0, 0),
                    Padding = new Thickness(12, 4, 12, 4)
                };
                CancellationTokenSource? agentCts = null;
                runAgent.Click += async (s, e) =>
                {
                    if (agentCts != null)
                    {
                        // A run is already in progress, so this click stops it. It is not a new approval.
                        agentCts.Cancel();
                        return;
                    }

                    if (!ReferenceEquals(approvalConversation, ChatSession.Current.Conversation)
                        || !approvalConversation.Messages.Contains(message)) return;

                    // The approval is spent only once the run holds the shared mouse and keyboard and Gaming Mode is off. A refused
                    // attempt leaves the card usable and runs nothing. The spend is persisted before the run starts, so neither a
                    // second click nor a restart can replay it.
                    ComputerUseApprovalAdmission.Refusal refusal = await ComputerUseApprovalAdmission.RunOnceAsync(
                        message.ActionConsumed,
                        message.ActionPayload,
                        () => ComputerUseRunGate.Shared.TryEnter(),
                        () => GamingManager.Current.IsActive,
                        () =>
                        {
                            message.ActionConsumed = true;
                            ChatSession.Current.Persist();
                        },
                        async gateLease =>
                        {
                            agentCts = new CancellationTokenSource();
                            CancellationToken agentToken = agentCts.Token;
                            Guid computerUseRegistrationId = LocalAgentCancellationRegistry.Register(agentCts);
                            runAgent.Content = T("Stop", "Stop");
                            ChatMessage live = ChatSession.Current.AppendLiveAssistantMessage();
                            ConversationBranching.EnsureMessageId(live);
                            var trace = new ComputerUseGuiRunTrace();
                            var stepLog = new System.Text.StringBuilder();
                            ScrollToBottom(true);
                            try
                            {
                                ComputerUseAgentResult result = await ComputerUseAgentService.RunAsync(
                                    message.ActionPayload,
                                    line =>
                                    {
                                        _dispatcher.TryEnqueue(() =>
                                        {
                                            if (!live.IsStreaming || !ReferenceEquals(approvalConversation, ChatSession.Current.Conversation))
                                                return;
                                            if (stepLog.Length > 0) stepLog.Append('\n');
                                            stepLog.Append("- ").Append(line);
                                            live.Content = stepLog.ToString();
                                            ChatSession.Current.NotifyMessageUpdated(live);
                                        });
                                    },
                                    agentToken,
                                    heldLease: gateLease, originalGoal: message.ActionPayload, trace: trace);

                                stepLog.Append("\n\n**").Append(result.Cancelled ? "Stopped" : result.GoalReported ? "Done" : "Stopped")
                                    .Append(":** ").Append(result.Summary);
                                live.Content = stepLog.ToString();
                                if (!result.NotStarted && ReferenceEquals(approvalConversation, ChatSession.Current.Conversation))
                                    live.LocalComputerUseReceipt = ChatComputerUseReceipt.Capture(approvalConversation, live,
                                        stopped => trace.Build(ComputerUseGuiTestEvidenceGate.IsGuiTestGoal(message.ActionPayload),
                                            false, result.GoalReported, stopped, result.GuiTestProofSatisfied,
                                            result.GuiFinalReadbackVerified, result.VerifiedUiAssertions, result.StepsTaken),
                                        () => result.Cancelled || agentToken.IsCancellationRequested);
                            }
                            catch (Exception ex)
                            {
                                Log.Write("Computer Use agent failed: " + ex);
                                live.Content = (stepLog.Length > 0 ? stepLog.ToString() + "\n\n" : string.Empty)
                                    + T("**Failed:** ", "**Non riuscito:** ") + ex.Message;
                                live.IsError = stepLog.Length == 0;
                            }
                            finally
                            {
                                live.IsStreaming = false;
                                if (ReferenceEquals(approvalConversation, ChatSession.Current.Conversation))
                                {
                                    ChatSession.Current.NotifyMessageUpdated(live);
                                    ChatSession.Current.Persist();
                                    HistoryStore.TrySaveLocalComputerUseReceipt(approvalConversation, live);
                                }
                                LocalAgentCancellationRegistry.Unregister(computerUseRegistrationId);
                                agentCts.Dispose();
                                agentCts = null;
                                runAgent.Content = ComputerUseApprovalState.UsedLabel;
                                runAgent.IsEnabled = false;
                            }
                        });

                    if (refusal == ComputerUseApprovalAdmission.Refusal.GateBusy)
                    {
                        ShowTransientStatus(T("Another Computer Use task is controlling the mouse and keyboard. This approval was not used, so try again when it finishes.", "Un'altra attività di Uso del computer sta controllando mouse e tastiera. Questa approvazione non è stata usata: riprova quando termina."));
                    }
                    else if (refusal == ComputerUseApprovalAdmission.Refusal.GamingActive)
                    {
                        ShowTransientStatus(T("Gaming Mode is active, so Computer Use did not start. This approval was not used.", "La Modalità Gaming è attiva, quindi l'Uso del computer non è partito. Questa approvazione non è stata usata."));
                    }
                    else if (refusal == ComputerUseApprovalAdmission.Refusal.Unavailable)
                    {
                        runAgent.IsEnabled = false;
                        runAgent.Content = ComputerUseApprovalState.UsedLabel;
                    }
                };
                actions.Children.Add(runAgent);
            }

            ChatAttachment? image = message.Attachments == null
                ? null
                : message.Attachments.FirstOrDefault(a =>
                    a.MediaType != null && a.MediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase)
                    && File.Exists(a.LocalPath));
            if (image != null)
            {
                Button view = BuildActionButton("\uE890", "Open image viewer");
                view.Click += (s, e) => { _ = ShowImageViewerAsync(image); };
                actions.Children.Add(view);

                Button save = BuildActionButton("\uE74E", "Save image as");
                save.Click += (s, e) => { _ = SaveMediaAsAsync(image); };
                actions.Children.Add(save);

                Button folder = BuildActionButton("\uE8B7", "Open containing folder");
                folder.Click += (s, e) => { _ = OpenMediaFolderAsync(image); };
                actions.Children.Add(folder);
            }

            ChatAttachment? video = message.Attachments == null
                ? null
                : message.Attachments.FirstOrDefault(a =>
                    a.MediaType != null && a.MediaType.StartsWith("video/", StringComparison.OrdinalIgnoreCase)
                    && File.Exists(a.LocalPath));
            if (video != null)
            {
                if (IsChatVideoRangeSource(video))
                {
                    var range = new Button { Content = T("Video range", "Intervallo video") };
                    AutomationProperties.SetAutomationId(range, "Chat_VideoRange_Button");
                    range.Click += async (_, _) => await ShowChatVideoRangeAsync(video);
                    actions.Children.Add(range);
                }
                Button saveVideo = BuildActionButton("\uE74E", "Save video as");
                saveVideo.Click += (s, e) => { _ = SaveMediaAsAsync(video); };
                actions.Children.Add(saveVideo);
                Button openVideo = BuildActionButton("\uE768", "Open video externally");
                openVideo.Click += (s, e) => { _ = OpenMediaExternallyAsync(video); };
                actions.Children.Add(openVideo);
                Button videoFolder = BuildActionButton("\uE8B7", "Open containing folder");
                videoFolder.Click += (s, e) => { _ = OpenMediaFolderAsync(video); };
                actions.Children.Add(videoFolder);
            }

            ChatAttachment? localGlb = message.Attachments?.FirstOrDefault(a => a.MediaType == "model/gltf-binary");
            if (localGlb != null)
            {
                var inspect = new Button { Content = T("Inspect or orient GLB", "Esamina o orienta GLB") };
                AutomationProperties.SetAutomationId(inspect, "Chat_GLB_Copy_Preview");
                inspect.Click += async (_, _) => await PreviewSavedLocalGlbAsync(localGlb);
                actions.Children.Add(inspect);
                var folder = BuildActionButton("\uE8B7", "Open containing folder");
                folder.Click += (_, _) => _ = OpenMediaFolderAsync(localGlb);
                actions.Children.Add(folder);
            }

            if (ChatPrintableRevisionPolicy.IsSelectable(ChatSession.Current.Conversation, message))
            {
                var previewStl = new Button { Content = T("Inspect 3D", "Anteprima 3D") };
                AutomationProperties.SetAutomationId(previewStl, "Chat_Printable_Viewport_Button");
                previewStl.Click += async (_, _) => await ShowPrintableViewportAsync(message);
                actions.Children.Add(previewStl);
            }

            return actions;
        }

        private Button? BuildReplyCodingTaskAction(ChatMessage message, MessageVisuals visuals)
        {
            Conversation owner = ChatSession.Current.Conversation;
            ComposerAttachmentVisit? visit = _boundAttachmentVisit;
            if (owner.IsIncognito || !OwnsComposerVisit(owner, visit)) return null;
            string ownerId = owner.Id;

            Button button = BuildActionButton("\uE943", T("Apply this as a coding task", "Applica come attività di programmazione"));
            AutomationProperties.SetAutomationId(button, "Chat_ReplyCodingTask_Button");
            bool pending = false;
            button.Click += async (_, _) =>
            {
                if (pending || XamlRoot is not { } root) return;
                bool OwnsReply() => !owner.IsIncognito && IsLoaded && Visibility == Visibility.Visible
                    && ReferenceEquals(XamlRoot, root) && owner.Id == ownerId && OwnsComposerVisit(owner, visit)
                    && _visuals.TryGetValue(message, out MessageVisuals? displayed)
                    && ReferenceEquals(displayed, visuals) && message.Role == "assistant"
                    && !message.IsStreaming && owner.Messages.Contains(message);

                // Never read a proposal, a prompt, or task settings from a retired or private view.
                if (!OwnsReply()) return;
                string workspace = (SettingsStore.Current.Data.AgentCodingWorkspaceRoot ?? string.Empty).Trim();
                if (workspace.Length == 0)
                {
                    ShowTransientStatus(T("Set the Coding agent workspace in Settings › Agents first: ", "Imposta prima l'area di lavoro dell'agente di programmazione in Impostazioni › Agenti: ")
                        + T("a coding task runs in its own worktree of a repository you name.", "un'attività di programmazione viene eseguita nel proprio worktree di un repository che indichi tu."), OwnsReply);
                    return;
                }

                string? replyId = message.MessageId;
                string? proposalSource = message.Content;
                string proposal = proposalSource?.Trim() ?? string.Empty;
                if (proposal.Length == 0)
                {
                    ShowTransientStatus(T("There is nothing in this reply to apply.", "In questa risposta non c'è nulla da applicare."), OwnsReply);
                    return;
                }

                int replyPosition = owner.Messages.IndexOf(message);
                if (replyPosition < 0) return;
                ChatMessage? requestMessage = PreviousUser();
                string? requestSource = requestMessage?.Content;
                string request = requestSource?.Trim() ?? string.Empty;
                ChatMessage? PreviousUser() => owner.Messages.Take(replyPosition).LastOrDefault(item => item.Role == "user");
                bool OwnsReview() => OwnsReply() && message.MessageId == replyId
                    && owner.Messages.IndexOf(message) == replyPosition
                    && ReferenceEquals(requestMessage, PreviousUser())
                    && string.Equals(requestSource, requestMessage?.Content, StringComparison.Ordinal)
                    && string.Equals(proposalSource, message.Content, StringComparison.Ordinal);
                string permissionProfile = SettingsStore.Current.Data.CodingPermissionProfile ?? "offline";
                string permissionMode = CodingRunPermissionModes.NormalizeStored(owner.CodingRunPermissionMode);
                if (!OwnsReview()) return;

                static string Bound(string value, int max) =>
                    value.Length <= max ? value : value.Substring(0, max) + "\n… (truncated)";

                string goal = "Apply the following change in this repository."
                    + (request.Length > 0 ? "\n\nWhat was asked:\n" + Bound(request, 2_000) : string.Empty)
                    + "\n\nWhat PaRuX proposed:\n" + Bound(proposal, 6_000);

                pending = true;
                button.IsEnabled = false;
                try
                {
                    if (!OwnsReview()) return;
                    PaRuX.Contracts.AgentTaskDto task = await AgentOrchestratorClient.Current.CreateCodingTaskAsync(
                        goal, workspace, permissionProfile, 2, CancellationToken.None,
                        codingRunPermissionMode: permissionMode);
                    if (!OwnsReview()) return;
                    ShowTransientStatus(T("Coding task ", "Attività di programmazione ") + task.Id[..8] + T(" created on ", "  creata su ") + workspace
                        + T(". Follow it in Settings › Agents.", ". Seguila in Impostazioni › Agenti."), OwnsReview);
                }
                catch (Exception ex)
                {
                    if (!OwnsReview()) return;
                    Log.Write("Apply-as-coding-task failed: " + ex.GetType().Name);
                    ShowTransientStatus(UserFailureRecoveryMapper.MapCodingTaskLaunch(ex).FormatStatusLine(), OwnsReview);
                }
                finally
                {
                    pending = false;
                    button.IsEnabled = true;
                }
            };
            return button;
        }

        private async Task ShowImageViewerAsync(ChatAttachment initial)
        {
            if (XamlRoot is not { } root) return;
            if (initial == null || !File.Exists(initial.LocalPath))
            {
                ShowTransientStatus(T("The image file is no longer available.", "Il file immagine non è più disponibile."));
                return;
            }

            Conversation cropOwner = ChatSession.Current.Conversation;
            ChatAttachment? cropSource = null;
            ChatAttachment? coverSource = null;
            ChatAttachment? canvasSource = null;
            ChatAttachment? resizeSource = null;
            ChatAttachment? rotationSource = null;
            List<ChatAttachment> images = cropOwner.Messages
                .Where(m => m.Attachments != null)
                .SelectMany(m => m.Attachments)
                .Where(a => a.MediaType != null
                    && a.MediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase)
                    && File.Exists(a.LocalPath))
                .ToList();
            int index = ChatImageViewerPolicy.FindInitial(images, initial, a => a.Id, a => a.LocalPath);
            if (index < 0)
            {
                ShowTransientStatus(T("This exact image is no longer in the active chat.",
                    "Questa immagine non è più disponibile nella chat attiva."));
                return;
            }
            var layout = ChatImageViewerPolicy.Measure(root.Size.Width, root.Size.Height);

            var viewerImage = new Image
            {
                Stretch = Stretch.Uniform,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            var scroll = new ScrollViewer
            {
                Content = viewerImage,
                ZoomMode = ZoomMode.Enabled,
                MinZoomFactor = 0.25f,
                MaxZoomFactor = 8.0f,
                HorizontalScrollMode = ScrollMode.Auto,
                VerticalScrollMode = ScrollMode.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Height = layout.ViewportHeight
            };
            var caption = new TextBlock
            {
                HorizontalAlignment = HorizontalAlignment.Center,
                Opacity = 0.72,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 8, 0, 0)
            };
            var toolbar = new StackPanel
            {
                Orientation = Orientation.Vertical,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Spacing = 6,
                Margin = new Thickness(0, 0, 0, 8)
            };
            Button previous = new Button { Content = T("Previous", "Precedente") };
            Button next = new Button { Content = T("Next", "Successivo") };
            Button fit = new Button { Content = T("Fit", "Adatta") };
            Button actual = new Button { Content = "100%" };
            Button save = new Button { Content = T("Save as…", "Salva con nome…") };
            Button external = new Button { Content = T("Open", "Apri") };
            Button folder = new Button { Content = T("Folder", "Cartella") };
            Button stageVideo = new Button { Content = T("Review as video start…", "Rivedi come inizio del video…") };
            AutomationProperties.SetAutomationId(stageVideo, "Chat_ImageViewer_ReviewVideoStart");
            Button pinCharacter = new Button { Content = T("Use as character", "Usa come personaggio") };
            AutomationProperties.SetAutomationId(pinCharacter, "Chat_ImageViewer_PinCharacter");
            ToolTipService.SetToolTip(pinCharacter, T("Use this image as the reference only in this chat",
                "Usa questa immagine come riferimento solo in questa chat"));
            Button appendCharacter = new Button { Content = T("Add second reference", "Aggiungi secondo riferimento") };
            AutomationProperties.SetAutomationId(appendCharacter, "Chat_ImageViewer_AppendCharacter");
            ToolTipService.SetToolTip(appendCharacter, T("Keep the first reference active and add this image only to this chat",
                "Mantieni attivo il primo riferimento e aggiungi questa immagine solo a questa chat"));
            var crop = new Button { Content = T("Crop copy…", "Ritaglia copia…") };
            AutomationProperties.SetAutomationId(crop, "Chat_ImageViewer_CropCopy");
            toolbar.Children.Add(ArrangeImageViewerCommands(layout.NavigationColumns, previous, next, fit, actual));
            var rotate = new Button { Content = T("Edit image copy…", "Modifica copia dell’immagine…") };
            AutomationProperties.SetAutomationId(rotate, "Chat_ImageViewer_RotateCopy");
            var cover = new Button { Content = T("Cover area in copy…", "Oscura area nella copia…") };
            AutomationProperties.SetAutomationId(cover, "Chat_ImageViewer_CoverCopy");
            var canvas = new Button { Content = T("Fit canvas…", "Adatta tela…") };
            AutomationProperties.SetAutomationId(canvas, "Chat_ImageViewer_FitCanvasCopy");
            var resize = new Button { Content = T("Resize copy…", "Ridimensiona copia…") };
            AutomationProperties.SetAutomationId(resize, "Chat_ImageViewer_ResizeCopy");
            toolbar.Children.Add(ArrangeImageViewerCommands(layout.FileColumns, save, external, folder, stageVideo, pinCharacter, appendCharacter, crop, rotate, cover, canvas, resize));

            var content = new StackPanel { MaxWidth = 500, HorizontalAlignment = HorizontalAlignment.Stretch };
            content.Children.Add(toolbar);
            content.Children.Add(scroll);
            content.Children.Add(caption);

            var dialog = new ContentDialog
            {
                Title = T("Image viewer", "Visualizzatore di immagini"),
                Content = new ScrollViewer
                {
                    Content = content,
                    MaxHeight = layout.PanelHeight,
                    HorizontalScrollMode = ScrollMode.Disabled,
                    HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto
                },
                CloseButtonText = T("Close", "Chiudi"),
                XamlRoot = root
            };

            long viewerSelection = 0;
            bool viewerClosed = false;
            bool viewerRetired = false;
            ChatImageViewerPolicy.FileSelection? fileSelection = null;
            (ChatSession.PreparedChatVideoStart Source, ChatImageViewerPolicy.FileSelection Visible, BitmapImage Preview)? reviewedStart = null;
            (ChatSession.PreparedChatVideoStart Source, ChatImageViewerPolicy.FileSelection Visible, BitmapImage Preview)? confirmedStart = null;
            CancellationTokenSource? startReview = null;

            void StopStartReview()
            {
                if (startReview is { } pending)
                {
                    startReview = null;
                    try { pending.Cancel(); } catch (ObjectDisposedException) { }
                }
            }
            void Refresh(Button? activated = null)
            {
                viewerSelection++;
                ChatAttachment current = images[index];
                fileSelection = null;
                reviewedStart = null;
                StopStartReview();
                viewerImage.Source = new BitmapImage(new Uri(current.LocalPath));
                fileSelection = new ChatImageViewerPolicy.FileSelection(cropOwner, current);
                stageVideo.Content = T("Review as video start…", "Rivedi come inizio del video…");
                bool qualifiesForVideo = ChatVideoStartHandoff.Capture(cropOwner, current) is not null
                    && !GamingManager.Current.IsActive && !CorporateMode.IsActive;
                bool canStageVideo = qualifiesForVideo && App.MainWin?.CanStageReviewedChatVideoStart() == true;
                stageVideo.Visibility = canStageVideo ? Visibility.Visible : Visibility.Collapsed;
                stageVideo.IsEnabled = canStageVideo;
                if (qualifiesForVideo && !canStageVideo)
                    caption.Text += "\n" + T("For a video start, open Create Video first and use an empty start-image slot.",
                        "Per usare l’immagine come inizio del video, apri prima Crea video e lascia vuota l’immagine iniziale.");
                viewerImage.Stretch = Stretch.Uniform;
                scroll.ChangeView(null, null, 1.0f, true);
                caption.Text = current.FileName + "   ·   " + (index + 1) + " / " + images.Count;
                appendCharacter.Visibility = ChatCharacterReferencePolicy.CaptureViewerAppend(cropOwner, current,
                    ChatCharacterReferencePolicy.MaximumBytes) is not null ? Visibility.Visible : Visibility.Collapsed;
                crop.IsEnabled = IsChatCropSource(current) && ChatSession.Current.CanEditChatMedia(cropOwner, current);
                rotate.IsEnabled = cover.IsEnabled = canvas.IsEnabled = resize.IsEnabled = crop.IsEnabled && !GamingManager.Current.IsActive;
                bool previousEnabled = index > 0;
                bool nextEnabled = index < images.Count - 1;
                bool OwnsNavigationFocus() => activated is { IsLoaded: true, FocusState: FocusState.Keyboard }
                    && !viewerClosed && !viewerRetired && IsLoaded && dialog.IsLoaded
                    && ReferenceEquals(XamlRoot, root) && ReferenceEquals(dialog.XamlRoot, root)
                    && ReferenceEquals(activated.XamlRoot, root)
                    && ReferenceEquals(cropOwner, ChatSession.Current.Conversation)
                    && ReferenceEquals(FocusManager.GetFocusedElement(root), activated);
                if (OwnsNavigationFocus())
                {
                    Button? target = ChatImageViewerPolicy.NavigationFocusTarget(activated,
                        FocusManager.GetFocusedElement(root) as Button, previous, next, fit, previousEnabled, nextEnabled);
                    if (target is { IsLoaded: true, Visibility: Visibility.Visible }
                        && ReferenceEquals(target.XamlRoot, root))
                    {
                        // Keep the disabled boundary button from ejecting keyboard focus.
                        target.IsEnabled = true;
                        if (OwnsNavigationFocus() && target.IsLoaded && target.Visibility == Visibility.Visible
                            && ReferenceEquals(target.XamlRoot, root))
                            target.Focus(FocusState.Keyboard);
                    }
                }
                previous.IsEnabled = previousEnabled;
                next.IsEnabled = nextEnabled;
            }
            previous.Click += (s, e) => { if (index > 0) { index--; Refresh(previous); } };
            next.Click += (s, e) => { if (index < images.Count - 1) { index++; Refresh(next); } };
            fit.Click += (s, e) =>
            {
                viewerImage.Stretch = Stretch.Uniform;
                scroll.ChangeView(0, 0, 1.0f, false);
            };
            actual.Click += (s, e) =>
            {
                viewerImage.Stretch = Stretch.None;
                scroll.ChangeView(0, 0, 1.0f, false);
            };
            Task RunViewerFileActionAsync(Func<ChatAttachment, Func<bool>?, Task> action)
            {
                if (fileSelection is not { } selected) return Task.CompletedTask;
                bool IsCurrent() => !viewerClosed && !viewerRetired && IsLoaded && ReferenceEquals(XamlRoot, root)
                    && ReferenceEquals(fileSelection, selected) && selected.IsOwnedBy(ChatSession.Current.Conversation);
                return IsCurrent() ? action(selected.Image, IsCurrent) : Task.CompletedTask;
            }
            save.Click += async (_, _) => await RunViewerFileActionAsync(SaveMediaAsAsync);
            external.Click += async (_, _) => await RunViewerFileActionAsync(OpenMediaExternallyAsync);
            folder.Click += async (_, _) => await RunViewerFileActionAsync(OpenMediaFolderAsync);
            Refresh();

            dialog.Closing += (_, _) => { viewerClosed = true; StopStartReview(); };
            void RetireViewerOnUnload(object sender, RoutedEventArgs args)
            {
                viewerClosed = true;
                viewerRetired = true;
                StopStartReview();
            }
            stageVideo.Click += async (_, _) =>
            {
                if (fileSelection is not { } exact) return;
                bool SameVisible() => !viewerRetired && IsLoaded && ReferenceEquals(XamlRoot, root)
                    && ReferenceEquals(fileSelection, exact) && exact.IsOwnedBy(ChatSession.Current.Conversation)
                    && !GamingManager.Current.IsActive && !CorporateMode.IsActive;
                if (viewerClosed || !SameVisible()) return;
                if (App.MainWin?.CanStageReviewedChatVideoStart() != true)
                {
                    ShowTransientStatus(T("Open Create Video first and leave its start-image slot empty.",
                        "Apri prima Crea video e lascia vuota l’immagine iniziale."));
                    return;
                }
                if (reviewedStart is { } reviewed && ReferenceEquals(reviewed.Visible, exact)
                    && ReferenceEquals(viewerImage.Source, reviewed.Preview))
                {
                    if (ChatSession.Current.OwnsChatVideoStart(reviewed.Source))
                    {
                        confirmedStart = reviewed; // Only the explicit second click may close and hand off.
                        dialog.Hide();
                    }
                    else ShowTransientStatus(T("The saved Chat image changed. Select it again before handing it off.",
                        "L’immagine salvata della chat è cambiata. Selezionala di nuovo prima del passaggio."));
                    return;
                }
                if (startReview is not null) return;
                using var lifetime = new CancellationTokenSource();
                startReview = lifetime;
                bool Current() => !viewerClosed && ReferenceEquals(startReview, lifetime)
                    && !lifetime.IsCancellationRequested && SameVisible();
                stageVideo.IsEnabled = false;
                try
                {
                    var prepared = await ChatSession.Current.PrepareChatVideoStartAsync(cropOwner, exact.Image, Current, lifetime.Token);
                    if (!Current()) return;
                    if (prepared is null)
                    {
                        ShowTransientStatus(T("The exact saved image could not be verified as a local video start.",
                            "Non è stato possibile verificare l’immagine salvata come inizio di un video locale."));
                        return;
                    }
                    using var bytes = prepared.Reviewed.OpenPreview();
                    using var stream = bytes.AsRandomAccessStream();
                    var preview = new BitmapImage { DecodePixelWidth = Math.Min(960, prepared.Reviewed.Header.Width) };
                    await preview.SetSourceAsync(stream);
                    if (!Current() || !ChatSession.Current.OwnsChatVideoStart(prepared)) return;
                    viewerImage.Source = preview;
                    reviewedStart = (prepared, exact, preview);
                    stageVideo.Content = T("Use reviewed image for video", "Usa l’immagine verificata per il video");
                }
                catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
                catch (Exception ex) when (ex is IOException or InvalidOperationException or System.Runtime.InteropServices.COMException)
                {
                    if (Current()) ShowTransientStatus(T("The video start review is unavailable.", "La verifica dell’immagine iniziale non è disponibile."));
                }
                finally
                {
                    if (ReferenceEquals(startReview, lifetime))
                    {
                        if (Current()) stageVideo.IsEnabled = true;
                        startReview = null;
                    }
                }
            };
            pinCharacter.Click += async (_, _) => await PinViewerCharacterAsync(append: false);
            appendCharacter.Click += async (_, _) => await PinViewerCharacterAsync(append: true);
            async Task PinViewerCharacterAsync(bool append)
            {
                ChatAttachment selected = images[index];
                long selectedVersion = viewerSelection;
                bool OwnsSelection() => !viewerClosed && !viewerRetired && IsLoaded && ReferenceEquals(XamlRoot, root)
                    && selectedVersion == viewerSelection && ReferenceEquals(images[index], selected)
                    && ReferenceEquals(cropOwner, ChatSession.Current.Conversation);
                if (!OwnsSelection()) return;
                pinCharacter.IsEnabled = appendCharacter.IsEnabled = false;
                try
                {
                    if (await ChatSession.Current.TryPinCharacterImageAsync(cropOwner, selected, OwnsSelection, append))
                    {
                        if (OwnsSelection()) dialog.Hide();
                    }
                    else if (OwnsSelection())
                        ShowTransientStatus(append
                            ? T("The second reference could not be added. The first was kept.",
                                "Impossibile aggiungere il secondo riferimento. Il primo è rimasto invariato.")
                            : T("This image could not be verified and pinned in this chat. The previous reference was kept.",
                                "Impossibile verificare e fissare questa immagine nella chat. Il riferimento precedente non è cambiato."));
                }
                finally { pinCharacter.IsEnabled = appendCharacter.IsEnabled = true; }
            }
            crop.Click += (_, _) =>
            {
                ChatAttachment current = images[index];
                if (!ChatSession.Current.CanEditChatMedia(cropOwner, current) || !IsChatCropSource(current)) return;
                cropSource = current;
                dialog.Hide();
            };
            canvas.Click += (_, _) =>
            {
                ChatAttachment current = images[index];
                if (GamingManager.Current.IsActive || !ChatSession.Current.CanEditChatMedia(cropOwner, current)
                    || !IsChatCropSource(current)) return;
                canvasSource = current;
                dialog.Hide();
            };
            resize.Click += (_, _) =>
            {
                ChatAttachment current = images[index];
                if (GamingManager.Current.IsActive || !ChatSession.Current.CanEditChatMedia(cropOwner, current)
                    || !IsChatCropSource(current)) return;
                resizeSource = current;
                dialog.Hide();
            };
            cover.Click += (_, _) =>
            {
                ChatAttachment current = images[index];
                if (GamingManager.Current.IsActive || !ChatSession.Current.CanEditChatMedia(cropOwner, current)
                    || !IsChatCropSource(current)) return;
                coverSource = current;
                dialog.Hide();
            };
            rotate.Click += (_, _) =>
            {
                ChatAttachment current = images[index];
                if (GamingManager.Current.IsActive || !ChatSession.Current.CanEditChatMedia(cropOwner, current)
                    || !IsChatCropSource(current)) return;
                rotationSource = current;
                dialog.Hide();
            };
            void RetireViewerFileActions()
            {
                viewerRetired = true;
                StopStartReview();
            }
            ChatSession.Current.ConversationChanged += RetireViewerFileActions;
            Unloaded += RetireViewerOnUnload;
            try
            {
                await dialog.ShowAsync();
                if (confirmedStart is { } transfer)
                {
                    bool OwnsTransfer() => !viewerRetired && IsLoaded && ReferenceEquals(XamlRoot, root)
                        && ReferenceEquals(fileSelection, transfer.Visible) && ReferenceEquals(viewerImage.Source, transfer.Preview)
                        && transfer.Visible.IsOwnedBy(ChatSession.Current.Conversation);
                    if (OwnsTransfer())
                    {
                        bool staged = App.MainWin?.TryStageReviewedChatVideoStart(transfer.Source, OwnsTransfer) == true;
                        if (OwnsTransfer()) ShowTransientStatus(staged
                            ? T("The reviewed start image is staged. Open Create and choose Video when you are ready.",
                                "L’immagine iniziale verificata è pronta. Apri Crea e scegli Video quando vuoi.")
                            : T("The image was not staged. Open Create Video once and clear any current start image before reviewing again.",
                                "L’immagine non è stata preparata. Apri Crea video e cancella l’eventuale immagine iniziale prima di riprovare."));
                    }
                }
                else if (resizeSource != null) await ShowChatImageDownsizeAsync(cropOwner, resizeSource);
                else if (canvasSource != null) await ShowChatImageCanvasFitAsync(cropOwner, canvasSource);
                else if (coverSource != null) await ShowChatImageCropAsync(cropOwner, coverSource, opaqueCover: true);
                else if (cropSource != null) await ShowChatImageCropAsync(cropOwner, cropSource);
                else if (rotationSource != null) await ShowChatImageRotationAsync(cropOwner, rotationSource);
            }
            catch (Exception ex)
            {
                Log.Write("Image viewer failed: " + ex.Message);
                ShowTransientStatus(T("Couldn't open the image viewer.", "Impossibile aprire il visualizzatore di immagini."));
            }
            finally
            {
                viewerClosed = true;
                StopStartReview();
                Unloaded -= RetireViewerOnUnload;
                ChatSession.Current.ConversationChanged -= RetireViewerFileActions;
            }
        }

        private static Grid ArrangeImageViewerCommands(int columns, params Button[] buttons)
        {
            var grid = new Grid { ColumnSpacing = 6, RowSpacing = 6 };
            for (int column = 0; column < columns; column++)
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            for (int row = 0; row < (buttons.Length + columns - 1) / columns; row++)
                grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            for (int i = 0; i < buttons.Length; i++)
            {
                Button button = buttons[i];
                button.HorizontalAlignment = HorizontalAlignment.Stretch;
                button.MinWidth = 0;
                if (button.Content is string label)
                {
                    AutomationProperties.SetName(button, label);
                    button.Content = new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap,
                        TextAlignment = TextAlignment.Center };
                }
                Grid.SetColumn(button, i % columns);
                Grid.SetRow(button, i / columns);
                grid.Children.Add(button);
            }
            return grid;
        }

        private async Task SaveMediaAsAsync(ChatAttachment image, Func<bool>? isCurrent = null)
        {
            if (isCurrent?.Invoke() == false) return;
            try
            {
                StorageFile source = await StorageFile.GetFileFromPathAsync(image.LocalPath);
                if (isCurrent?.Invoke() == false) return;
                var picker = new FileSavePicker
                {
                    SuggestedFileName = Path.GetFileNameWithoutExtension(image.FileName)
                };
                string extension = Path.GetExtension(image.FileName);
                if (string.IsNullOrWhiteSpace(extension)) extension = ".png";
                picker.FileTypeChoices.Add(image.MediaType != null && image.MediaType.StartsWith("video/")
                    ? "Video" : "Image", new List<string> { extension });
                WinRT.Interop.InitializeWithWindow.Initialize(
                    picker, WinRT.Interop.WindowNative.GetWindowHandle(App.MainWin));
                StorageFile destination = await picker.PickSaveFileAsync();
                if (destination == null || isCurrent?.Invoke() == false) return;
                await source.CopyAndReplaceAsync(destination);
                if (isCurrent?.Invoke() != false) ShowTransientStatus(T("Media saved.", "File multimediale salvato."));
            }
            catch (Exception ex)
            {
                Log.Write("Save media failed: " + ex.Message);
                if (isCurrent?.Invoke() != false) ShowTransientStatus(T("Couldn't save the media file.", "Impossibile salvare il file multimediale."));
            }
        }

        private async Task OpenMediaExternallyAsync(ChatAttachment image, Func<bool>? isCurrent = null)
        {
            if (isCurrent?.Invoke() == false) return;
            try
            {
                StorageFile file = await StorageFile.GetFileFromPathAsync(image.LocalPath);
                if (isCurrent?.Invoke() == false) return;
                if (!await Launcher.LaunchFileAsync(file) && isCurrent?.Invoke() != false)
                    ShowTransientStatus(T("No app is available to open this file.", "Nessuna app disponibile per aprire questo file."));
            }
            catch (Exception ex)
            {
                Log.Write("Open image failed: " + ex.Message);
                if (isCurrent?.Invoke() != false) ShowTransientStatus(T("Couldn't open the file.", "Impossibile aprire il file."));
            }
        }

        private async Task OpenMediaFolderAsync(ChatAttachment image, Func<bool>? isCurrent = null)
        {
            if (isCurrent?.Invoke() == false) return;
            try
            {
                string? folder = Path.GetDirectoryName(image.LocalPath);
                if ((string.IsNullOrWhiteSpace(folder) || !await Launcher.LaunchFolderPathAsync(folder))
                    && isCurrent?.Invoke() != false)
                    ShowTransientStatus(T("Couldn't open the image folder.", "Impossibile aprire la cartella dell'immagine."));
            }
            catch (Exception ex)
            {
                Log.Write("Open image folder failed: " + ex.Message);
                if (isCurrent?.Invoke() != false) ShowTransientStatus(T("Couldn't open the image folder.", "Impossibile aprire la cartella dell'immagine."));
            }
        }

        /// <summary>
        /// A quiet 32x28 icon button. Properties are set inline rather than through
        /// a Style, so the control keeps its stock WinUI template and therefore its
        /// hover / pressed / focus visuals.
        /// </summary>
        /// <summary>Copy and "Edit and resend" under the owner's own message, like the assistant reply row.</summary>
        private StackPanel BuildUserMessageActions(ChatMessage message)
        {
            var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 2 };
            Button copy = BuildActionButton("", T("Copy message", "Copia messaggio"));
            AutomationProperties.SetAutomationId(copy, "Chat_UserMessage_Copy_Button");
            ConfigureMessageCopy(copy, message, assistant: false);
            Button edit = BuildActionButton("", T("Edit and resend", "Modifica e rinvia"));
            AutomationProperties.SetAutomationId(edit, "Chat_UserMessage_Edit_Button");
            edit.Click += async (_, _) => await EditAndResendAsync(message);
            actions.Children.Add(copy);
            if (message.PrintableRevisionTargetId == null && !ChatCharacterReferencePolicy.IsPinnedImageEditRequest(message))
                actions.Children.Add(edit);
            if (BuildCharacterReferenceFileReviewAction(message) is { } checkReferenceFiles)
                actions.Children.Add(checkReferenceFiles);
            if (BuildCharacterReferenceFileReviewAction(message, videoInput: true) is { } checkVideoInput)
                actions.Children.Add(checkVideoInput);
            actions.Children.Add(BuildMoreMessageActionsButton(message));
            return actions;
        }

        private void ConfigureRetrievedSourceCopy(Button button, ChatMessage message, MessageVisuals visuals,
            Conversation owner, ComposerAttachmentVisit? visit)
        {
            long revision = ChatSession.Current.ConversationRevision;
            button.Click += (_, _) =>
            {
                if (XamlRoot is not { } root) return;
                bool OwnsSourceReceipt() => IsLoaded && button.IsLoaded && Visibility == Visibility.Visible
                    && button.Visibility == Visibility.Visible && ReferenceEquals(XamlRoot, root)
                    && ReferenceEquals(button.XamlRoot, root) && !owner.IsIncognito
                    && ChatSession.Current.ConversationRevision == revision && OwnsComposerVisit(owner, visit)
                    && _visuals.TryGetValue(message, out MessageVisuals? displayed) && ReferenceEquals(displayed, visuals)
                    && ReferenceEquals(visuals.CopyRetrievedSources, button)
                    && message.Role == "assistant" && !message.IsStreaming && !message.IsError
                    && owner.Messages.Contains(message);
                if (!OwnsSourceReceipt() || visuals.DisplayedSourceCopy is not { } text
                    || ChatRetrievedSourceCopy.Read(message.RagSources) != text) return;
                try
                {
                    var package = new DataPackage();
                    package.SetText(text);
                    if (!OwnsSourceReceipt() || visuals.DisplayedSourceCopy != text
                        || ChatRetrievedSourceCopy.Read(message.RagSources) != text) return;
                    bool copied = Clipboard.SetContentWithOptions(package, new ClipboardContentOptions
                    {
                        IsAllowedInHistory = false,
                        IsRoamable = false
                    });
                    ShowTransientStatus(copied
                        ? T("Retrieved source labels copied.", "Fonti recuperate copiate.")
                        : T("Couldn't copy the source labels.", "Impossibile copiare le fonti."), OwnsSourceReceipt);
                }
                catch (Exception ex)
                {
                    Log.Write("Retrieved source copy failed: " + ex.GetType().Name);
                    ShowTransientStatus(T("Couldn't copy the source labels.", "Impossibile copiare le fonti."), OwnsSourceReceipt);
                }
            };
        }

        private void ConfigureMessageCopy(Button button, ChatMessage message, bool assistant)
        {
            Conversation owner = ChatSession.Current.Conversation;
            ComposerAttachmentVisit? visit = _boundAttachmentVisit;
            if (!_visuals.TryGetValue(message, out MessageVisuals? originalVisuals) || !OwnsComposerVisit(owner, visit))
            {
                button.IsEnabled = false;
                return;
            }
            bool incognito = owner.IsIncognito;
            string ownerId = owner.Id;
            if (incognito)
                ToolTipService.SetToolTip(button, T(
                    "Copies to the Windows clipboard with history and roaming disabled for this copy. Other apps can still read it.",
                    "Copia negli appunti di Windows con cronologia e sincronizzazione disattivate per questa copia. Le altre app possono comunque leggerla."));

            button.Click += (_, _) =>
            {
                if (XamlRoot is not { } root) return;
                bool OwnsMessage() => IsLoaded && Visibility == Visibility.Visible && ReferenceEquals(XamlRoot, root)
                    && owner.Id == ownerId && owner.IsIncognito == incognito && OwnsComposerVisit(owner, visit)
                    && _visuals.TryGetValue(message, out MessageVisuals? displayed) && ReferenceEquals(displayed, originalVisuals)
                    && message.Role == (assistant ? "assistant" : "user") && !message.IsStreaming && owner.Messages.Contains(message);

                if (!OwnsMessage()) return;
                try
                {
                    string? originalText = message.Content;
                    string toCopy = originalText ?? string.Empty;
                    // Preserve the normal readable copy of a structured quiz reply.
                    if (assistant && IsGrillMeTurn(message) && GrillMeTurnParser.TryParse(toCopy, out GrillMeTurn? quiz))
                    {
                        toCopy = string.IsNullOrWhiteSpace(quiz.Feedback)
                            ? quiz.Question
                            : quiz.Feedback + "\n\n" + quiz.Question;
                    }

                    var package = new DataPackage();
                    package.SetText(toCopy);
                    if (!OwnsMessage() || !string.Equals(originalText, message.Content, StringComparison.Ordinal)) return;

                    if (incognito)
                    {
                        bool copied = Clipboard.SetContentWithOptions(package, new ClipboardContentOptions
                        {
                            IsAllowedInHistory = false,
                            IsRoamable = false
                        });
                        ShowTransientStatus(copied
                            ? T("Copied to the Windows clipboard with history and roaming disabled for this copy.", "Copiato negli appunti di Windows con cronologia e sincronizzazione disattivate per questa copia.")
                            : T("Couldn't copy to the clipboard.", "Impossibile copiare negli appunti."), OwnsMessage);
                        return; // A refusal must never fall back to ordinary clipboard publication.
                    }

                    Clipboard.SetContent(package);
                    ShowTransientStatus(T("Copied to clipboard.", "Copiato negli appunti."), OwnsMessage);
                }
                catch (Exception ex)
                {
                    Log.Write("Copy failed: " + ex.GetType().Name);
                    ShowTransientStatus(T("Couldn't copy to the clipboard.", "Impossibile copiare negli appunti."), OwnsMessage);
                }
            };
        }

        private async Task EditAndResendAsync(ChatMessage message)
        {
            var session = ChatSession.Current;
            Conversation owner = session.Conversation;
            ComposerAttachmentVisit? visit = _boundAttachmentVisit;
            long revision = session.ConversationRevision;
            bool incognito = owner.IsIncognito;
            if (!OwnsMessageEdit(owner, visit, message, revision, incognito)) return;
            if (ChatSession.Current.IsBusy)
            {
                ShowTransientStatus(T("Stop the current generation before editing a message.", "Interrompi la generazione in corso prima di modificare un messaggio."));
                return;
            }
            var box = new TextBox { AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 120, MinWidth = 420 };
            ProtectPrivateMessageEditor(box, incognito);
            box.Text = message.Content ?? string.Empty;
            AutomationProperties.SetAutomationId(box, "Chat_UserMessage_Edit_TextBox");
            var dialog = new ContentDialog
            {
                Title = T("Edit and resend", "Modifica e rinvia"),
                Content = new StackPanel
                {
                    Spacing = 8,
                    Children =
                    {
                        box,
                        new TextBlock { Opacity = 0.7, TextWrapping = TextWrapping.Wrap,
                            Text = T("The replies after this message are replaced by a new answer. The earlier version stays in Versions.",
                                     "Le risposte dopo questo messaggio vengono sostituite da una nuova risposta. La versione precedente resta in Versioni.") },
                    },
                },
                PrimaryButtonText = T("Resend", "Rinvia"),
                CloseButtonText = T("Cancel", "Annulla"),
                DefaultButton = ContentDialogButton.Primary,
                XamlRoot = XamlRoot,
            };
            AutomationProperties.SetAutomationId(dialog, "Chat_UserMessage_Edit_Dialog");
            if (incognito)
            {
                bool OwnsEdit() => OwnsMessageEdit(owner, visit, message, revision, incognito);
                string? privateText = await ReadPrivateMessageEditAsync(session, dialog, box, OwnsEdit);
                if (privateText is not null && OwnsEdit())
                    await session.ResendEditedUserMessageAsync(message, privateText);
                return;
            }
            if (!ChatCharacterReferencePolicy.IsLocalTurn(message))
            {
                await ReadOrdinaryMessageEditAsync(session, owner, message, dialog, box,
                    () => OwnsMessageEdit(owner, visit, message, revision, incognito));
                return;
            }

            if (await dialog.ShowAsync() != ContentDialogResult.Primary || !OwnsMessageEdit(owner, visit, message, revision, incognito)) return;
            await ChatSession.Current.ResendEditedUserMessageAsync(message, box.Text);
        }

        private async Task ReadOrdinaryMessageEditAsync(ChatSession session, Conversation owner, ChatMessage message,
            ContentDialog dialog, TextBox box, Func<bool> ownsEdit)
        {
            var drafts = ChatDraftCoordinator.Current;
            if (!ownsEdit() || drafts.OpenMessageEdit(owner, message) is not { } lease) return;
            XamlRoot? root = dialog.XamlRoot;
            var queue = DispatcherQueue;
            int retired = 0;
            bool Current() => Volatile.Read(ref retired) == 0 && IsLoaded && Visibility == Visibility.Visible
                && root is not null && ReferenceEquals(XamlRoot, root) && ownsEdit() && drafts.CanEditMessage(lease);

            void Remember(object sender, TextChangedEventArgs args)
            {
                if (Current()) drafts.SaveMessageEdit(lease, box.Text);
            }

            void Retire()
            {
                if (Interlocked.Exchange(ref retired, 1) != 0) return;
                void Hide()
                {
                    try { dialog.Hide(); }
                    catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException) { }
                }
                if (queue.HasThreadAccess) Hide();
                else queue.TryEnqueue(Hide);
            }

            void OnUnloaded(object sender, RoutedEventArgs args) => Retire();

            box.Text = lease.InitialText;
            dialog.SecondaryButtonText = T("Discard draft", "Scarta bozza");
            dialog.CloseButtonText = T("Keep draft", "Conserva bozza");
            box.TextChanged += Remember;
            session.ConversationChanged += Retire;
            Unloaded += OnUnloaded;
            long? visibility = null;
            try
            {
                visibility = RegisterPropertyChangedCallback(VisibilityProperty, (_, _) =>
                {
                    if (Visibility != Visibility.Visible) Retire();
                });
                if (!Current()) return;
                ContentDialogResult result = await dialog.ShowAsync();
                if (!Current()) return;
                if (result == ContentDialogResult.Secondary)
                {
                    drafts.DiscardMessageEdit(lease);
                    return;
                }
                if (result != ContentDialogResult.Primary) return;
                string edited = box.Text;
                drafts.SaveMessageEdit(lease, edited);
                int index = owner.Messages.IndexOf(message);
                if (index < 0 || !Current()) return;
                // The ordinary text path admits its edited user turn synchronously.
                // Keep the draft if no replacement was admitted; do not mistake
                // the disappearance of its old editor for a successful resend.
                Task work = session.ResendEditedUserMessageAsync(message, edited);
                if (index < owner.Messages.Count && !ReferenceEquals(owner.Messages[index], message)
                    && owner.Messages[index] is { Role: "user" } replacement
                    && string.Equals(replacement.Content, edited.Trim(), StringComparison.Ordinal))
                    drafts.CompleteMessageEdit(lease, edited);
                await work;
            }
            finally
            {
                box.TextChanged -= Remember;
                session.ConversationChanged -= Retire;
                Unloaded -= OnUnloaded;
                if (visibility is long token) UnregisterPropertyChangedCallback(VisibilityProperty, token);
                drafts.CloseMessageEdit(lease);
            }
        }

        private async Task<string?> ReadPrivateMessageEditAsync(ChatSession session, ContentDialog dialog, TextBox box,
            Func<bool> ownsEdit)
        {
            int retired = 0;
            var queue = DispatcherQueue;
            XamlRoot? root = dialog.XamlRoot;
            bool Current() => Volatile.Read(ref retired) == 0 && IsLoaded && Visibility == Visibility.Visible
                && root is not null && ReferenceEquals(XamlRoot, root) && ownsEdit();

            void ClearEditor()
            {
                box.Text = string.Empty;
                box.ClearUndoRedoHistory();
                dialog.Content = null;
            }

            void Retire()
            {
                if (Interlocked.Exchange(ref retired, 1) != 0) return;
                void ClearAndClose()
                {
                    ClearEditor();
                    try { dialog.Hide(); }
                    catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException) { }
                }
                if (queue.HasThreadAccess) ClearAndClose();
                else queue.TryEnqueue(ClearAndClose);
            }
            void OnUnloaded(object sender, RoutedEventArgs args) => Retire();

            session.ConversationChanged += Retire;
            Unloaded += OnUnloaded;
            try
            {
                if (!Current() || await dialog.ShowAsync() != ContentDialogResult.Primary || !Current()) return null;
                return box.Text;
            }
            finally
            {
                session.ConversationChanged -= Retire;
                Unloaded -= OnUnloaded;
                ClearEditor();
            }
        }

        private bool OwnsMessageEdit(Conversation owner, ComposerAttachmentVisit? visit, ChatMessage message,
            long revision, bool incognito) =>
            ChatSession.Current.ConversationRevision == revision && owner.IsIncognito == incognito
            && OwnsComposerVisit(owner, visit) && owner.Messages.Contains(message);

        private static void ProtectPrivateMessageEditor(TextBox box, bool incognito)
        {
            if (!incognito) return;
            SetPrivateEditorInputHints(box);
            // Keep selection, editing and paste, but never offer native Windows Copy/Cut.
            box.CopyingToClipboard += (_, args) => args.Handled = true;
            box.CuttingToClipboard += (_, args) => args.Handled = true;
        }

        private Button BuildActionButton(string glyph, string tooltip)
        {
            var button = new Button
            {
                Content = new FontIcon { Glyph = glyph, FontSize = 13 },
                Background = null,
                BorderThickness = new Thickness(0),
                Padding = new Thickness(0),
                CornerRadius = new CornerRadius(6),
                Width = 32,
                Height = 28
            };

            Brush? quiet = LocalBrush("PaRuXDotOffBrush");
            if (quiet != null) button.Foreground = quiet;

            ToolTipService.SetToolTip(button, tooltip);
            AutomationProperties.SetName(button, tooltip);
            return button;
        }

        private void ScrollToBottom(bool force)
        {
            try
            {
                if (!force)
                {
                    double distance = MessagesScroll.ScrollableHeight - MessagesScroll.VerticalOffset;
                    // Leave the user alone if they've scrolled up to read.
                    if (distance > 140) return;
                }
                MessagesScroll.UpdateLayout();
                MessagesScroll.ChangeView(null, MessagesScroll.ScrollableHeight, null, true);
            }
            catch (Exception ex)
            {
                Log.Write("ScrollToBottom failed: " + ex.Message);
            }
        }

        // ------------------------------------------------------------------
        // Composer
        // ------------------------------------------------------------------

        private bool TryBindComposerEditor(Conversation current, ComposerAttachmentVisit visit)
        {
            if (InputBox is null || !StillObserved()) return false;
            bool replacePrivateEditorState = _composerDraftWasPrivate || _composerOwner?.IsIncognito == true || current.IsIncognito;
            _composerDraftWasPrivate = replacePrivateEditorState;
            if (current.IsIncognito)
                RestrictComposerInputAssistance();
            if (!StillObserved()) return false;
            string draft = current.IsIncognito ? string.Empty : ChatDraftCoordinator.Current.GetDraft(current.Id);

            // The previous view retains editor ownership until the text and any
            // private undo history have been replaced. Reentrant text/send events
            // see an unbound visit, never the old text under the new owner.
            if (InputBox.Text != draft)
            {
                InputBox.Text = draft;
                if (!StillObserved()) return false;
                InputBox.SelectionStart = draft.Length;
            }
            if (!StillObserved()) return false;
            if (replacePrivateEditorState)
                InputBox.ClearUndoRedoHistory();
            if (!StillObserved()) return false;
            _composerDraftWasPrivate = current.IsIncognito;
            _composerOwner = current;
            _boundAttachmentVisit = visit;
            if (!current.IsIncognito && _ordinaryComposerInputSettings is { } ordinary)
            {
                // No private value or undo history remains in this exact bound visit.
                InputBox.IsSpellCheckEnabled = ordinary.SpellCheck;
                if (!StillObserved()) return false;
                InputBox.IsTextPredictionEnabled = ordinary.Prediction;
                if (!StillObserved()) return false;
                _ordinaryComposerInputSettings = null;
            }
            return true;

            bool StillObserved() => ReferenceEquals(visit.Owner, current)
                && ReferenceEquals(Volatile.Read(ref _observedAttachmentVisit), visit)
                && ReferenceEquals(ChatSession.Current.Conversation, current);
        }

        private void RestrictComposerInputAssistance()
        {
            _ordinaryComposerInputSettings ??= new(InputBox.IsSpellCheckEnabled, InputBox.IsTextPredictionEnabled);
            SetPrivateEditorInputHints(InputBox);
        }

        private static void SetPrivateEditorInputHints(TextBox box)
        {
            // These are WinUI editor features, not a guarantee about external IMEs.
            box.IsSpellCheckEnabled = false;
            box.IsTextPredictionEnabled = false;
        }

        private bool OwnsComposerVisit(Conversation owner, ComposerAttachmentVisit? visit) =>
            visit is not null && ReferenceEquals(visit.Owner, owner)
            && ReferenceEquals(_boundAttachmentVisit, visit)
            && ReferenceEquals(Volatile.Read(ref _observedAttachmentVisit), visit)
            && ReferenceEquals(ChatSession.Current.Conversation, owner);

        private void RefreshConversationPrivacyBadge(Conversation owner, ComposerAttachmentVisit? visit)
        {
            if (!OwnsComposerVisit(owner, visit)) return;

            // This describes local conversation ownership, not whether Core is online.
            IncognitoBadge.Visibility = owner.IsIncognito ? Visibility.Visible : Visibility.Collapsed;
        }

        private void RefreshLocalMediaTools(Conversation owner)
        {
            Visibility visibility = owner.IsIncognito ? Visibility.Collapsed : Visibility.Visible;
            InspectLocalGlbButton.Visibility = visibility;
            ReviewLocalMp4Button.Visibility = visibility;
        }

        private bool CanAttachToComposer(Conversation owner, ComposerAttachmentVisit? visit) =>
            !owner.IsIncognito && OwnsComposerVisit(owner, visit) && !ChatSession.Current.IsBusy;

        private async void Attach_Click(object sender, RoutedEventArgs e)
        {
            Conversation owner = ChatSession.Current.Conversation;
            ComposerAttachmentVisit? visit = _boundAttachmentVisit;
            if (!CanAttachToComposer(owner, visit)) return;
            try
            {
                var picker = new FileOpenPicker
                {
                    SuggestedStartLocation = PickerLocationId.DocumentsLibrary,
                    ViewMode = PickerViewMode.List
                };
                picker.FileTypeFilter.Add(".png");
                picker.FileTypeFilter.Add(".jpg");
                picker.FileTypeFilter.Add(".jpeg");
                picker.FileTypeFilter.Add(".webp");
                picker.FileTypeFilter.Add(".bmp");
                picker.FileTypeFilter.Add(".mp4");
                picker.FileTypeFilter.Add(".webm");
                picker.FileTypeFilter.Add(".mov");
                picker.FileTypeFilter.Add(".m4v");
                foreach (string extension in new[] { ".pdf", ".docx", ".pptx", ".xls", ".xlsx", ".xlsb", ".csv", ".tsv", ".txt", ".md", ".json", ".xml", ".yaml", ".yml", ".log", ".cs", ".js", ".ts", ".tsx", ".jsx", ".py", ".ps1", ".sql", ".html", ".css" })
                    picker.FileTypeFilter.Add(extension);
                WinRT.Interop.InitializeWithWindow.Initialize(
                    picker, WinRT.Interop.WindowNative.GetWindowHandle(App.MainWin));

                IReadOnlyList<StorageFile> files = await picker.PickMultipleFilesAsync();
                if (!CanAttachToComposer(owner, visit) || files == null || files.Count == 0) return;

                int maximumImages = Math.Max(1, SettingsStore.Current.Data.MaxImagesPerMessage);
                int imageCount = _pendingAttachments.Count(a => a.MediaType?.StartsWith("image/", StringComparison.OrdinalIgnoreCase) == true);
                int videoCount = _pendingAttachments.Count(a => a.MediaType?.StartsWith("video/", StringComparison.OrdinalIgnoreCase) == true);
                int documentCount = _pendingAttachments.Count(a => a.MediaType?.StartsWith("image/", StringComparison.OrdinalIgnoreCase) != true
                    && a.MediaType?.StartsWith("video/", StringComparison.OrdinalIgnoreCase) != true
                    && !ChatAudioAttachmentPolicy.IsAudioMediaType(a.MediaType));
                long imageMaximumBytes = Math.Max(1, SettingsStore.Current.Data.MaxImageMegabytes) * 1024L * 1024L;
                long videoMaximumBytes = Math.Max(1, SettingsStore.Current.Data.MaxVideoMegabytes) * 1024L * 1024L;
                long documentMaximumBytes = Math.Max(1, SettingsStore.Current.Data.MaxDocumentMegabytes) * 1024L * 1024L;
                StorageFolder destination = await StorageFolder.GetFolderFromPathAsync(AppPaths.AttachmentsDir);

                foreach (StorageFile file in files)
                {
                    if (!CanAttachToComposer(owner, visit)) return;
                    Windows.Storage.FileProperties.BasicProperties properties = await file.GetBasicPropertiesAsync();
                    if (!CanAttachToComposer(owner, visit)) return;
                    string extension = Path.GetExtension(file.Name).ToLowerInvariant();
                    bool isVideo = extension == ".mp4" || extension == ".webm" || extension == ".mov" || extension == ".m4v";
                    bool isDocument = extension == ".pdf" || DocumentTextExtractor.CanExtract(file.Path);
                    long maximumBytes = isVideo ? videoMaximumBytes : (isDocument ? documentMaximumBytes : imageMaximumBytes);
                    if (isVideo && videoCount >= 1)
                    {
                        ShowTransientStatus(T("Attach one video per message.", "Allega un solo video per messaggio."));
                        continue;
                    }
                    if (!isVideo && !isDocument && imageCount >= maximumImages)
                    {
                        ShowTransientStatus(T("The configured image count limit has been reached.", "È stato raggiunto il limite configurato di immagini."));
                        continue;
                    }
                    if (isDocument && documentCount >= Math.Max(1, SettingsStore.Current.Data.MaxDocumentsPerMessage))
                    {
                        ShowTransientStatus(T("The configured document count limit has been reached.", "È stato raggiunto il limite configurato di documenti."));
                        continue;
                    }
                    if ((long)properties.Size > maximumBytes)
                    {
                        ShowTransientStatus(file.Name + T(" is larger than the configured media limit.", " supera il limite multimediale configurato."));
                        continue;
                    }

                    try { StorageQuotaService.EnsureCapacity((long)properties.Size); }
                    catch (IOException ex) { ShowTransientStatus(ex.Message); continue; }

                    if (!CanAttachToComposer(owner, visit)) return;
                    var attachment = new ChatAttachment
                    {
                        FileName = file.Name,
                        MediaType = MediaTypeFor(extension),
                        SizeBytes = (long)properties.Size
                    };
                    if (!await CopyToExactComposerAsync(owner, visit, destination, extension, attachment,
                        async (stage, name) => (await file.CopyAsync(stage, name, NameCollisionOption.FailIfExists)).Path)) return;
                    if (isVideo) videoCount++; else if (isDocument) documentCount++; else imageCount++;
                }

                RefreshAttachmentPanel();
                UpdateRouteLabel();
            }
            catch (Exception ex)
            {
                Log.Write("Attach media failed: " + ex);
                if (OwnsComposerVisit(owner, visit))
                    ShowTransientStatus(T("Couldn't attach that media: ", "Impossibile allegare quel file multimediale: ") + ex.Message);
            }
        }

        private async void AttachAudio_Click(object sender, RoutedEventArgs e)
        {
            Conversation owner = ChatSession.Current.Conversation;
            ComposerAttachmentVisit? visit = _boundAttachmentVisit;
            if (!CanAttachToComposer(owner, visit)) return;
            try
            {
                var picker = new FileOpenPicker
                {
                    SuggestedStartLocation = PickerLocationId.MusicLibrary,
                    ViewMode = PickerViewMode.List
                };
                foreach (string extension in ChatAudioAttachmentPolicy.Extensions) picker.FileTypeFilter.Add(extension);
                WinRT.Interop.InitializeWithWindow.Initialize(
                    picker, WinRT.Interop.WindowNative.GetWindowHandle(App.MainWin));

                StorageFile? file = await picker.PickSingleFileAsync();
                if (!CanAttachToComposer(owner, visit) || file == null) return;

                Windows.Storage.FileProperties.BasicProperties properties = await file.GetBasicPropertiesAsync();
                if (!CanAttachToComposer(owner, visit)) return;
                int attachedAudio = _pendingAttachments.Count(a => ChatAudioAttachmentPolicy.IsAudioMediaType(a.MediaType));
                string? problem = ChatAudioAttachmentPolicy.Validate(file.Name, (long)properties.Size, attachedAudio);
                if (problem != null) { ShowTransientStatus(problem); return; }

                try { StorageQuotaService.EnsureCapacity((long)properties.Size); }
                catch (IOException ex) { ShowTransientStatus(ex.Message); return; }

                string extensionName = Path.GetExtension(file.Name).ToLowerInvariant();
                StorageFolder destination = await StorageFolder.GetFolderFromPathAsync(AppPaths.AttachmentsDir);
                if (!CanAttachToComposer(owner, visit)) return;
                var attachment = new ChatAttachment
                {
                    FileName = file.Name,
                    MediaType = ChatAudioAttachmentPolicy.MediaTypeFor(extensionName)!,
                    SizeBytes = (long)properties.Size
                };
                if (!await CopyToExactComposerAsync(owner, visit, destination, extensionName, attachment,
                    async (stage, name) => (await file.CopyAsync(stage, name, NameCollisionOption.FailIfExists)).Path)) return;
                RefreshAttachmentPanel();
                UpdateRouteLabel();
            }
            catch (Exception ex)
            {
                Log.Write("Attach audio failed: " + ex);
                if (OwnsComposerVisit(owner, visit))
                    ShowTransientStatus(T("Couldn't attach that audio: ", "Impossibile allegare quell'audio: ") + ex.Message);
            }
        }

        // ------------------------------------------------------------------
        // Voice input (microphone) and Read aloud. Policy lives in VoiceRecordingSession,
        // WavSilenceDetector, SpeechTextPreparer and VoiceMessages; this is only UI wiring.
        // ------------------------------------------------------------------
        private readonly VoiceRecordingSession _voice = new VoiceRecordingSession();
        private MicrophoneRecorder? _recorder;
        private DispatcherQueueTimer? _voiceTimer;
        private bool _voiceStarting;
        private DictationAttempt? _dictationAttempt;
        private long _dictationSequence;

        private sealed class DictationAttempt(Conversation owner, long ownerRevision, ComposerAttachmentVisit visit, XamlRoot root, long sequence) : IDisposable
        {
            private readonly CancellationTokenSource _stop = new();
            internal Conversation Owner { get; } = owner;
            internal string OwnerId { get; } = owner.Id;
            internal long OwnerRevision { get; } = ownerRevision;
            internal ComposerAttachmentVisit Visit { get; } = visit;
            internal XamlRoot Root { get; } = root;
            internal long Sequence { get; } = sequence;
            internal CancellationToken Token => _stop.Token;
            private int _retired;
            internal bool Retired => Volatile.Read(ref _retired) != 0;

            internal void Retire()
            {
                if (Interlocked.Exchange(ref _retired, 1) != 0) return;
                try { _stop.Cancel(); }
                catch (ObjectDisposedException) { }
                catch (AggregateException) { }
            }

            public void Dispose() => _stop.Dispose();
        }

        private bool IsSameDictationView(DictationAttempt attempt) => Volatile.Read(ref _dictationSequence) == attempt.Sequence
            && !attempt.Owner.IsIncognito && attempt.Owner.Id == attempt.OwnerId
            && ChatSession.Current.ConversationRevision == attempt.OwnerRevision
            && IsLoaded && Visibility == Visibility.Visible
            && ReferenceEquals(XamlRoot, attempt.Root) && OwnsComposerVisit(attempt.Owner, attempt.Visit)
            && !GamingManager.Current.IsActive;

        private bool OwnsDictation(DictationAttempt attempt) => !attempt.Retired
            && ReferenceEquals(Volatile.Read(ref _dictationAttempt), attempt) && IsSameDictationView(attempt);

        private void ReportDictation(DictationAttempt attempt, string text, bool persistent = false)
        {
            bool Current() => !attempt.Retired && IsSameDictationView(attempt);
            if (persistent) ShowPersistentVoiceStatus(text, Current);
            else ShowTransientStatus(text, Current);
        }

        private void RetireDictationForHistoryChange()
        {
            if (Volatile.Read(ref _dictationAttempt) is not { } attempt) return;
            attempt.Retire(); // Runs before queued UI refresh; an A → B → A round trip cannot revive it.
            _dispatcher.TryEnqueue(() =>
            {
                if (Volatile.Read(ref _dictationSequence) == attempt.Sequence)
                {
                    _pttKeyDown = false;
                    _pttStopWhenStarted = false;
                    _ptt.OnStartFailed();
                }
                _ = CancelDictationAttemptAsync(attempt, showNotice: false);
            });
        }

        private readonly WavPlayer _wavPlayer = new WavPlayer();
        // Keep the exact attempt as the completion identity even after intake disposes its token source.
        private ChatReadAloudAttempt? _readAloudAttempt;
        private Button? _readAloudButton;

        // Push-to-talk: press-and-hold on the microphone (or Ctrl+Space in the chat) records while held and transcribes on release;
        // a quick tap keeps the click-to-start / click-to-stop behaviour. The policy is PushToTalkGesture (unit-tested).
        private readonly PushToTalkGesture _ptt = new PushToTalkGesture();
        private bool _pttStopWhenStarted;
        private bool _pttKeyDown;

        private async void Mic_Click(object sender, RoutedEventArgs e)
        {
            if (_ptt.ConsumeClick()) return;
            await ToggleVoiceAsync();
        }

        private async void MicButton_PttPressed(object sender, PointerRoutedEventArgs e)
        {
            if (!e.GetCurrentPoint(MicButton).Properties.IsLeftButtonPressed) return;
            await BeginPushToTalkAsync(fromClickableControl: true, () => MicButton.CapturePointer(e.Pointer));
        }

        private void MicButton_PttReleased(object sender, PointerRoutedEventArgs e)
        {
            try { MicButton.ReleasePointerCaptures(); } catch (Exception) { }
            EndPushToTalk();
            // The Click that follows a release is consumed by Mic_Click; anything left over (released elsewhere) is dropped.
            _dispatcher.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, _ptt.ClearClickSuppression);
        }

        private async Task BeginPushToTalkAsync(bool fromClickableControl, Action? capture)
        {
            bool idle = _voice.Phase == VoiceRecordingPhase.Idle && !_voiceStarting
                && _dictationAttempt is null && _voiceConversation == null;
            if (!_ptt.OnPress(idle, DateTime.UtcNow, fromClickableControl)) return;
            _pttStopWhenStarted = false;
            try { capture?.Invoke(); } catch (Exception) { }
            Task opening = ToggleVoiceAsync();
            DictationAttempt? attempt = _dictationAttempt;
            await opening;
            if (attempt is null) { _ptt.OnStartFailed(); _pttStopWhenStarted = false; return; }
            if (Volatile.Read(ref _dictationSequence) != attempt.Sequence) return;
            if (!OwnsDictation(attempt) || _voice.Phase != VoiceRecordingPhase.Recording)
            { _ptt.OnStartFailed(); _pttStopWhenStarted = false; return; }
            // Released while the microphone was still opening: finish the gesture now.
            if (_pttStopWhenStarted) { _pttStopWhenStarted = false; await StopVoiceAndTranscribeAsync(limitReached: false); }
        }

        /// <summary>Focus left the chat, the window was deactivated or Gaming began while a hold was active: stop listening, never keep the microphone open.</summary>
        private void AbortPushToTalk()
        {
            _pttKeyDown = false;
            _pttStopWhenStarted = false;
            if (!_ptt.IsHeld && _voice.Phase != VoiceRecordingPhase.Recording) return;
            bool held = _ptt.IsHeld;
            _ptt.Abort();
            // A hold that was cut short is cancelled (no half-sentence is transcribed); a toggle-mode recording is left to the owner.
            if (held) CancelVoiceRecording();
        }

        private void EndPushToTalk()
        {
            PushToTalkRelease release = _ptt.OnRelease(DateTime.UtcNow);
            if (release != PushToTalkRelease.StopAndTranscribe) return;
            if (_voice.Phase == VoiceRecordingPhase.Recording) _ = StopVoiceAndTranscribeAsync(limitReached: false);
            else _pttStopWhenStarted = true;
        }

        private void OnChatLostFocusPushToTalk(object sender, RoutedEventArgs e)
        {
            // Focus moving between controls inside the chat still bubbles LostFocus: only abort when it really left the chat.
            if (_ptt.IsHeld && !_pttKeyDown) return;   // a pointer hold keeps pointer capture on the mic button
            if (_pttKeyDown && XamlRoot?.Content is UIElement && Microsoft.UI.Xaml.Input.FocusManager.GetFocusedElement(XamlRoot) is DependencyObject focused
                && IsInsideChat(focused)) return;
            AbortPushToTalk();
        }

        private bool IsInsideChat(DependencyObject node)
        {
            for (DependencyObject? n = node; n != null; n = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(n))
                if (ReferenceEquals(n, this)) return true;
            return false;
        }

        private void OnWindowActivatedPushToTalk(object sender, Microsoft.UI.Xaml.WindowActivatedEventArgs e)
        {
            if (e.WindowActivationState == Microsoft.UI.Xaml.WindowActivationState.Deactivated) AbortPushToTalk();
        }

        private void OnChatPreviewKeyUpPushToTalk(object sender, KeyRoutedEventArgs e)
        {
            if (!_pttKeyDown) return;
            if (e.Key != VirtualKey.Space && e.Key != VirtualKey.Control && e.Key != VirtualKey.LeftControl && e.Key != VirtualKey.RightControl) return;
            _pttKeyDown = false;
            e.Handled = true;
            EndPushToTalk();
        }

        /// <summary>Controller button "Dictation": the same start/stop toggle as the microphone button. Refuses itself while Gaming is
        /// active (see ToggleVoiceAsync), so a pad button can never start the AI next to a game.</summary>
        public void ToggleDictationFromPad() => _ = ToggleVoiceAsync();

        private async Task ToggleVoiceAsync()
        {
            Conversation owner = ChatSession.Current.Conversation;
            if (owner.IsIncognito || _boundAttachmentVisit is not { } visit || !OwnsComposerVisit(owner, visit)
                || !IsLoaded || Visibility != Visibility.Visible || XamlRoot is not { } root) return;
            if (_voiceStarting) return;
            if (_voiceConversation != null) { ShowTransientStatus(T("Voice mode is on. Turn it off (Esc) to dictate a single message.", "La modalità vocale è attiva. Disattivala (Esc) per dettare un singolo messaggio.")); return; }
            switch (_voice.Phase)
            {
                case VoiceRecordingPhase.Recording:
                    await StopVoiceAndTranscribeAsync(limitReached: false);
                    return;
                case VoiceRecordingPhase.Transcribing:
                    if (_dictationAttempt is { } transcribing && OwnsDictation(transcribing))
                        ReportDictation(transcribing, T("Still transcribing the previous recording.", "Sto ancora trascrivendo la registrazione precedente."));
                    return;
            }

            if (_dictationAttempt is not null) return;
            if (GamingManager.Current.IsActive) { ShowTransientStatus(VoiceMessages.GamingMode(T("voice input", "input vocale"))); return; }

            var attempt = new DictationAttempt(owner, ChatSession.Current.ConversationRevision,
                visit, root, Interlocked.Increment(ref _dictationSequence));
            Volatile.Write(ref _dictationAttempt, attempt);
            _voiceStarting = true;
            bool adopted = false;
            MicrophoneRecorder? pendingRecorder = null;
            try
            {
                if (!OwnsDictation(attempt)) return;
                SpeechEngineStatus engine = await SpeechClient.Current.GetStatusAsync(attempt.Token).WaitAsync(attempt.Token);
                if (!OwnsDictation(attempt)) return;
                if (!engine.SttInstalled) { ReportDictation(attempt, VoiceMessages.SttNotInstalled()); return; }

                pendingRecorder = new MicrophoneRecorder();
                await pendingRecorder.StartAsync();
                // Native startup is not cancellable. Never adopt a recorder that
                // finished opening for a retired visit, and always release it.
                if (!OwnsDictation(attempt) || !_voice.TryStart()) return;
                _recorder = pendingRecorder;
                pendingRecorder = null;
                if (!OwnsDictation(attempt)) return;
                SetVoiceUi(recording: true);
                _voiceTimer ??= CreateVoiceTimer();
                _voiceTimer.Start();
                adopted = true;
                if (OwnsDictation(attempt)) WarmSpeechEngineOnce();
            }
            catch (OperationCanceledException) when (attempt.Retired) { }
            catch (VoiceCaptureException ex) { ReportDictation(attempt, ex.Message); }
            catch (Exception ex)
            {
                Log.Write("Voice input startup failed: " + ex.GetType().Name);
                ReportDictation(attempt, T("Couldn't start local dictation.", "Impossibile avviare la dettatura locale."));
            }
            finally
            {
                try
                {
                    if (pendingRecorder != null) await pendingRecorder.CancelAsync();
                    if (!adopted && _recorder is not null)
                        await CancelDictationAttemptAsync(attempt, showNotice: false);
                }
                finally
                {
                    _voiceStarting = false;
                    if (!adopted) FinishDictationAttempt(attempt);
                }
            }
        }

        private static readonly SpeechWarmupCoordinator _speechWarmup = new();

        /// <summary>Loads the speech model while the user is still talking.</summary>
        private static void WarmSpeechEngineOnce()
        {
            _speechWarmup.Start(async ct =>
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                try
                {
                    await SpeechClient.Current.TranscribeAsync(
                        Convert.ToBase64String(WavSilenceDetector.BuildSilence(500)), "warmup.wav", ct);
                    Log.Write("Voice: speech engine warmed in " + sw.ElapsedMilliseconds + " ms");
                }
                catch (Exception ex)
                {
                    Log.Write("Voice: warm-up skipped: " + ex.Message);
                    throw;
                }
            }, TimeSpan.FromMinutes(4));
        }

        private DispatcherQueueTimer CreateVoiceTimer()
        {
            DispatcherQueueTimer timer = _dispatcher.CreateTimer();
            timer.Interval = TimeSpan.FromMilliseconds(250);
            timer.Tick += async (s, e) =>
            {
                if (_voice.Phase != VoiceRecordingPhase.Recording) { timer.Stop(); return; }
                VoiceIndicator.Text = "● " + VoiceRecordingSession.FormatElapsed(_voice.Elapsed());
                if (_voice.IsLimitReached())
                {
                    timer.Stop();
                    await StopVoiceAndTranscribeAsync(limitReached: true);
                }
            };
            return timer;
        }

        private void SetVoiceUi(bool recording)
        {
            VoiceIndicator.Visibility = recording ? Visibility.Visible : Visibility.Collapsed;
            if (recording) VoiceIndicator.Text = "● " + VoiceRecordingSession.FormatElapsed(TimeSpan.Zero);
            MicIcon.Glyph = recording ? "" : "";
            MicButton.Foreground = recording
                ? (Brush)Application.Current.Resources["SystemFillColorCriticalBrush"]
                : LocalBrush("PaRuXTextTertiaryBrush");
            ToolTipService.SetToolTip(MicButton, recording
                ? T("Stop recording and transcribe (Esc cancels)", "Ferma la registrazione e trascrivi (Esc annulla)")
                : T("Dictate: hold to talk and release to transcribe (or Ctrl+Space), or click to start and click again to stop (Esc cancels, 2 min max)", "Dettatura: tieni premuto per parlare e rilascia per trascrivere (o Ctrl+Spazio), oppure clicca per iniziare e clicca di nuovo per fermare (Esc annulla, massimo 2 min)"));
            AutomationProperties.SetName(MicButton, recording ? T("Stop recording", "Ferma la registrazione") : T("Record voice message", "Registra un messaggio vocale"));
        }

        private async Task StopVoiceAndTranscribeAsync(bool limitReached)
        {
            if (_dictationAttempt is not { } attempt || _voice.Phase != VoiceRecordingPhase.Recording) return;
            if (!OwnsDictation(attempt))
            {
                await CancelDictationAttemptAsync(attempt, showNotice: false);
                return;
            }
            VoiceStopOutcome outcome = _voice.Stop();
            _voiceTimer?.Stop();
            MicrophoneRecorder? recorder = _recorder;
            _recorder = null;
            SetVoiceUi(recording: false);
            try
            {
                if (recorder == null) return;
                if (outcome != VoiceStopOutcome.Accepted)
                {
                    await recorder.CancelAsync();
                    if (outcome == VoiceStopOutcome.TooShort) ReportDictation(attempt, VoiceMessages.TooShort());
                    return;
                }
                if (limitReached) ReportDictation(attempt, VoiceMessages.LimitReached());
                byte[] wav = await recorder.StopAsync();
                if (!OwnsDictation(attempt)) return;
                WavAnalysis analysis = WavSilenceDetector.Analyze(wav);
                if (!analysis.Valid) { ReportDictation(attempt, VoiceMessages.InvalidAudio(analysis.Problem)); return; }
                if (analysis.IsSilent) { ReportDictation(attempt, VoiceMessages.Silent()); return; }

                ReportDictation(attempt, T("Transcribing locally… (the first use loads the speech model and can take about a minute)", "Trascrizione in locale… (il primo uso carica il modello vocale e può richiedere circa un minuto)"), persistent: true);
                Task? warming = _speechWarmup.CurrentTask;
                if (warming != null && !warming.IsCompleted)
                {
                    ReportDictation(attempt, T("Loading the local speech model…", "Caricamento del modello vocale locale…"), persistent: true);
                    await Task.WhenAny(warming, Task.Delay(VoiceMessages.ModelLoadWait, attempt.Token));
                    if (!OwnsDictation(attempt)) return;
                    ReportDictation(attempt, T("Transcribing locally…", "Trascrizione in locale…"), persistent: true);
                }

                if (!OwnsDictation(attempt)) return;
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(attempt.Token);
                timeout.CancelAfter(VoiceMessages.TranscribeTimeout);
                TranscribeResponse result = await SpeechClient.Current.TranscribeAsync(
                    Convert.ToBase64String(wav), "voice-message.wav", timeout.Token).WaitAsync(timeout.Token);
                timeout.Token.ThrowIfCancellationRequested();
                if (!OwnsDictation(attempt)) return;
                string text = DictationText.Prepare(result.Text, SettingsStore.Current.Data.DictationRemoveFillers);
                bool autoSend = SettingsStore.Current.Data.SendVoiceMessagesAutomatically;
                if (!OwnsDictation(attempt)) return;
                if (text.Length == 0) { ReportDictation(attempt, VoiceMessages.NoSpeechRecognized(analysis.LooksLikeSteadyNoise), persistent: true); return; }

                string existing = InputBox.Text ?? string.Empty;
                string composed = existing.Length == 0 || char.IsWhiteSpace(existing[existing.Length - 1])
                    ? existing + text
                    : existing + " " + text;
                if (!OwnsDictation(attempt)) return;
                InputBox.Text = composed;
                if (!OwnsDictation(attempt)) return;
                InputBox.SelectionStart = InputBox.Text.Length;
                InputBox.Focus(FocusState.Programmatic);

                if (!autoSend || !TryAutoSendDictation(attempt, composed))
                    ReportDictation(attempt, T("Voice transcribed. Review the text and press Enter to send.", "Voce trascritta. Controlla il testo e premi Invio per inviare."));
            }
            catch (OperationCanceledException)
            {
                if (OwnsDictation(attempt)) ReportDictation(attempt, VoiceMessages.TranscribeTimedOut(), persistent: true);
            }
            catch (Exception ex)
            {
                Log.Write("Voice transcription failed: " + ex.GetType().Name);
                if (ex is LocalSttFilesUnavailableException || ex.Message.IndexOf("not installed", StringComparison.OrdinalIgnoreCase) >= 0)
                    ReportDictation(attempt, VoiceMessages.SttNotInstalled(), persistent: true);
                else
                    ReportDictation(attempt, T("Local transcription failed. Nothing was added.", "Trascrizione locale non riuscita. Non è stato aggiunto nulla."), persistent: true);
            }
            finally { FinishDictationAttempt(attempt); }
        }

        private bool TryAutoSendDictation(DictationAttempt attempt, string composed)
        {
            bool OwnsExactDraft() => OwnsDictation(attempt) && !_isSwitchingProfile && _pendingAttachments.Count == 0
                && string.Equals(InputBox.Text, composed, StringComparison.Ordinal);
            if (!OwnsExactDraft() || !ChatSession.Current.TryAdmitDictation(attempt.Owner, attempt.OwnerId, attempt.OwnerRevision,
                    composed, OwnsExactDraft, attempt.Token))
                return false;

            // Nothing is removed on refusal. A reentrant view change or a new
            // draft after admission must not be interpreted as the sent draft.
            if (OwnsExactDraft())
            {
                ChatDraftCoordinator.Current.ClearDraftIfMatches(attempt.OwnerId, composed);
                if (!OwnsExactDraft()) return true;
                InputBox.Text = string.Empty;
                if (OwnsDictation(attempt)) SetRoutePreview(null);
            }
            return true;
        }

        /// <summary>Voice outcomes stay visible longer than the usual transient status so a failure is never missed.</summary>
        private void ShowPersistentVoiceStatus(string text, Func<bool>? stillCurrent = null)
        {
            ShowTransientStatus(text, stillCurrent);
            _dispatcher.TryEnqueue(() =>
            {
                if (stillCurrent?.Invoke() == false) return;
                _statusTimer.Stop();
                _statusTimer.Interval = TimeSpan.FromSeconds(20);
                _statusTimer.Start();
            });
        }

        private async void CancelVoiceRecording()
        {
            if (_dictationAttempt is { } attempt)
                await CancelDictationAttemptAsync(attempt, showNotice: true);
        }

        private async Task CancelDictationAttemptAsync(DictationAttempt attempt, bool showNotice)
        {
            if (!ReferenceEquals(_dictationAttempt, attempt)) return;
            bool notify = showNotice && OwnsDictation(attempt);
            attempt.Retire();
            if (notify)
                ShowTransientStatus(T("Dictation cancelled.", "Dettatura annullata."), () => IsSameDictationView(attempt));
            // Startup and transcription own their in-flight work and finalizers.
            // Only a published recording can be cancelled and disposed here.
            if (_voice.Phase != VoiceRecordingPhase.Recording || _recorder is not { } recorder) return;
            _recorder = null;
            _voiceTimer?.Stop();
            SetVoiceUi(recording: false);
            try { await recorder.CancelAsync(); }
            finally { FinishDictationAttempt(attempt); }
        }

        private void FinishDictationAttempt(DictationAttempt attempt)
        {
            if (!ReferenceEquals(_dictationAttempt, attempt)) return;
            _voice.Cancel();
            _voice.Finish();
            Volatile.Write(ref _dictationAttempt, null);
            attempt.Dispose();
        }

        private void OnChatPreviewKeyDownVoice(object sender, KeyRoutedEventArgs e)
        {
            if (e.Key == VirtualKey.Escape && _voiceConversation != null)
            {
                e.Handled = true;
                _voiceConversation.Stop();
                return;
            }
            if (e.Key == VirtualKey.Escape && _dictationAttempt is not null)
            {
                e.Handled = true;
                _ptt.OnStartFailed();
                CancelVoiceRecording();
                return;
            }
            // Hold Ctrl+Space to talk, release to transcribe (key repeats are ignored).
            if (e.Key == VirtualKey.Space && !e.KeyStatus.WasKeyDown && !_pttKeyDown
                && Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down))
            {
                e.Handled = true;
                _pttKeyDown = true;
                _ = BeginPushToTalkAsync(fromClickableControl: false, null);
            }
        }

        private void OnChatUnloadedStopVoice(object sender, RoutedEventArgs e)
        {
            GamingManager.Current.StateChanged -= OnVoiceGamingStateChanged;
            GamingManager.Current.StateChanged -= OnStoryClipMarksGamingChanged;
            if (App.MainWin is { } mw) mw.Activated -= OnWindowActivatedPushToTalk;
            Volatile.Read(ref _dictationAttempt)?.Retire();
            AbortPushToTalk();
            _voiceGamingTransitionInstance = null;
            StopVoiceUiResources();
        }

        // ------------------------------------------------------------------
        // Voice mode (hands-free conversation). All policy lives in VoiceConversationController.
        // ------------------------------------------------------------------
        private VoiceConversationController? _voiceConversation;
        private VoiceGamingTransition? _voiceGamingTransitionInstance;
        private VoiceGamingTransition _voiceGamingTransition =>
            _voiceGamingTransitionInstance ??= new VoiceGamingTransition(StopVoiceUiResources);

        private void StopVoiceUiResources()
        {
            _pttKeyDown = false;
            _pttStopWhenStarted = false;
            _ptt.OnStartFailed();
            DictationAttempt? attempt = Volatile.Read(ref _dictationAttempt);
            attempt?.Retire();
            // Cancel client-side warmup admission as well as the visible UI.
            // Server-side owned process teardown is tracked separately.
            _speechWarmup.Cancel();
            try
            {
                _voiceConversation?.Stop();
                if (attempt is not null) _ = CancelDictationAttemptAsync(attempt, showNotice: false);
                StopReadAloud();
            }
            catch (Exception ex) { Log.Write("Voice UI cleanup failed: " + ex.Message); }
        }

        private static string VoiceConversationGamingNotice() =>
            VoiceMessages.GamingMode(T("voice conversation", "conversazione vocale"));

        private static string VoiceConversationGamingRetiredNotice() =>
            T("Voice conversation stopped because Gaming Mode started. Start Voice mode again when ready.",
                "La conversazione vocale si è interrotta all’avvio della modalità Gaming. Riavvia la modalità vocale quando vuoi.");

        private void ObserveVoiceGaming(bool gaming)
        {
            if (gaming) Volatile.Read(ref _voiceConversation)?.RetireForGaming(VoiceConversationGamingRetiredNotice());
            _voiceGamingTransition.Observe(gaming);
            if (gaming) StopChatAttachmentAudio();
            // No polling, model admission or microphone capture is started here.
            // Keep the existing voice UI unavailable while Gaming has priority.
            MicButton.IsEnabled = !gaming;
            VoiceModeButton.IsEnabled = !gaming;
            bool it = System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "it";
            string notice = it
                ? "Comandi vocali disattivati durante il gaming per preservare le risorse."
                : "Voice controls are disabled during Gaming to prioritize game resources.";
            AutomationProperties.SetHelpText(MicButton, gaming ? notice : string.Empty);
            AutomationProperties.SetHelpText(VoiceModeButton, gaming ? notice : string.Empty);
        }

        private void OnVoiceGamingStateChanged(object? sender, EventArgs e)
        {
            bool gaming = LocalVoiceEnvironment.IsGamingActive();
            if (gaming)
            {
                // Capture and retire this exact conversation before queued
                // UI reconciliation can miss a Gaming enter/return edge.
                var voiceAtEntry = Volatile.Read(ref _voiceConversation);
                voiceAtEntry?.RetireForGaming(VoiceConversationGamingRetiredNotice());
                RetireChatAttachmentAudioForUi();
            }
            DictationAttempt? attempt = gaming ? Volatile.Read(ref _dictationAttempt) : null;
            attempt?.Retire();
            _dispatcher.TryEnqueue(() =>
            {
                if (attempt is not null) _ = CancelDictationAttemptAsync(attempt, showNotice: false);
                ObserveVoiceGaming(LocalVoiceEnvironment.IsGamingActive());
            });
        }

        private async void VoiceMode_Click(object sender, RoutedEventArgs e)
        {
            if (ChatSession.Current.Conversation.IsIncognito) return;
            VoiceConversationController? active = _voiceConversation;
            if (active != null)
            {
                // Press while the reply is read aloud (or while paused) = barge-in / resume; otherwise leave the mode.
                if (!active.BargeIn()) active.Stop();
                return;
            }
            if (_voiceStarting || _dictationAttempt is not null || _voice.Phase != VoiceRecordingPhase.Idle) { ShowTransientStatus(T("Finish the current voice recording first.", "Termina prima la registrazione vocale in corso.")); return; }
            if (LocalVoiceEnvironment.IsGamingActive()) { ShowTransientStatus(VoiceConversationGamingNotice()); return; }
            if (ChatSession.Current.IsBusy) { ShowTransientStatus(T("Wait for the current reply to finish, then turn Voice mode on.", "Attendi la fine della risposta in corso, poi attiva la modalità vocale.")); return; }

            StopReadAloud();
            var controller = new VoiceConversationController(
                new SystemVoiceClock(), new WinRtVoiceMicrophone(), new LocalVoiceTranscriber(),
                new ChatSessionVoiceChat(), new KokoroVoiceSpeaker(), new LocalVoiceEnvironment());
            controller.Changed += (state, text) => _dispatcher.TryEnqueue(() =>
            {
                if (IsLoaded && ReferenceEquals(Volatile.Read(ref _voiceConversation), controller))
                    ApplyVoiceModeUi(state, text);
            });
            Volatile.Write(ref _voiceConversation, controller);
            ApplyVoiceModeUi(VoiceConversationState.Starting, "Starting voice conversation…");
            VoiceConversationEnd end;
            try { end = await controller.RunAsync(); }
            catch (Exception ex)
            {
                Log.Write("Voice conversation crashed: " + ex);
                end = new VoiceConversationEnd(VoiceConversationEndReason.Error, VoiceConversationMessages.Unexpected(ex.Message));
            }
            if (!ReferenceEquals(Interlocked.CompareExchange(ref _voiceConversation, null, controller), controller)) return;
            ApplyVoiceModeUi(VoiceConversationState.Off, string.Empty);
            Log.Write("Voice conversation ended: " + end.Reason + " - " + end.Message);
            if (end.Reason != VoiceConversationEndReason.UserStopped) ShowPersistentVoiceStatus(end.Message);
            else ShowTransientStatus(end.Message);
        }

        private void ApplyVoiceModeUi(VoiceConversationState state, string text)
        {
            bool on = state != VoiceConversationState.Off;
            VoiceModeStatus.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
            string label = VoiceConversationController.StateLabel(state);
            VoiceModeStatus.Text = on ? label + (text.StartsWith(label, StringComparison.OrdinalIgnoreCase) ? text.Substring(label.Length) : " — " + text) : string.Empty;
            ToolTipService.SetToolTip(VoiceModeStatus, on ? text : null);
            VoiceModeIcon.Glyph = on ? "" : "";
            VoiceModeButton.Foreground = on
                ? (Brush)Application.Current.Resources["SystemFillColorCriticalBrush"]
                : LocalBrush("PaRuXTextTertiaryBrush");
            string tip = !on ? "Voice mode: hands-free conversation. PaRuX listens, answers aloud, then listens again (Esc leaves)"
                : state == VoiceConversationState.Speaking ? "Interrupt the reply and speak (Esc leaves Voice mode)"
                : state == VoiceConversationState.Paused ? "Resume listening (Esc leaves Voice mode)"
                : "Turn Voice mode off (Esc)";
            ToolTipService.SetToolTip(VoiceModeButton, tip);
            AutomationProperties.SetName(VoiceModeButton, !on ? T("Start voice conversation", "Avvia la conversazione vocale")
                : state == VoiceConversationState.Speaking ? T("Interrupt and speak", "Interrompi e parla")
                : state == VoiceConversationState.Paused ? T("Resume listening", "Riprendi l'ascolto") : T("Stop voice conversation", "Ferma la conversazione vocale"));
            AutomationProperties.SetHelpText(VoiceModeStatus, VoiceModeStatus.Text);
        }

        private void ConfigureReadAloudButton(Button button, ChatMessage message)
        {
            Conversation owner = ChatSession.Current.Conversation;
            // Ordinary speech synthesis stages text and WAV data on disk.
            if (owner.IsIncognito)
            {
                button.Visibility = Visibility.Collapsed;
                button.IsEnabled = false;
                return;
            }
            AutomationProperties.SetAutomationId(button, "Chat_ReadAloud_Button");
            SetReadAloudButtonState(button, active: false);
            button.Click += async (s, e) => await ToggleReadAloudAsync(button, owner, message);
        }

        private static void SetReadAloudButtonState(Button button, bool active)
        {
            if (button.Content is FontIcon icon) icon.Glyph = active ? "" : "";
            string label = active ? UiText.Pick("Stop reading", "Interrompi la lettura") : UiText.Pick("Read aloud", "Leggi ad alta voce");
            ToolTipService.SetToolTip(button, label);
            AutomationProperties.SetName(button, label);
        }

        private void StopReadAloud()
        {
            _readAloudReviewGeneration++;
            Interlocked.Exchange(ref _readAloudAttempt, null)?.Dispose();
            if (_activeStoryNarrationCard is { } card)
            {
                _activeStoryNarrationCard = null;
                card.Button.Unloaded -= card.Unloaded;
            }
            _wavPlayer.Stop();
            if (_readAloudButton != null)
            {
                if (_activeNarrationPlayback != null) SetStoryNarrationButtonState(_readAloudButton, active: false,
                    range: _activeNarrationRange is not null);
                else SetReadAloudButtonState(_readAloudButton, active: false);
            }
            _activeNarrationPlayback = null;
            _activeNarrationRange = null;
            _readAloudButton = null;
        }

        private async Task ToggleReadAloudAsync(Button button, Conversation owner, ChatMessage message)
        {
            if (owner.IsIncognito || !ReferenceEquals(owner, ChatSession.Current.Conversation)) return;
            if (ReferenceEquals(_readAloudButton, button)) { StopReadAloud(); return; }
            if (!IsLoaded || XamlRoot is not { } root) return;
            if (GamingManager.Current.IsActive) { ShowTransientStatus(VoiceMessages.GamingMode(T("Read aloud", "Leggi ad alta voce"))); return; }
            var attempt = new ChatReadAloudAttempt(owner, message);
            if (!attempt.Matches(ChatSession.Current.Conversation)) { attempt.Dispose(); return; }
            var prepared = SpeechTextPreparer.PrepareForPlayback(attempt.Text);
            if (prepared.Text.Length == 0) { attempt.Dispose(); ShowTransientStatus(VoiceMessages.NothingToRead()); return; }
            if (!attempt.Matches(ChatSession.Current.Conversation)) { attempt.Dispose(); return; }

            StopReadAloud();
            Volatile.Write(ref _readAloudAttempt, attempt);
            _readAloudButton = button;
            SetReadAloudButtonState(button, active: true);
            bool Owns() => OwnsReadAloud(attempt, root);

            try
            {
                var outcome = await attempt.RunReplyAsync(prepared.Text, Owns,
                    async ct => (await SpeechClient.Current.GetStatusAsync(ct)).TtsInstalled,
                    (value, ct) => SpeechClient.Current.SynthesizeBytesAsync(value, null, ct),
                    (wave, ct) => _wavPlayer.PlayVerifiedAsync(wave, ct, ReadAloudCompletionFor(attempt)),
                    () => ShowTransientStatus(prepared.Truncated
                        ? T("This message is long. Only the beginning will be read aloud.",
                            "Il messaggio è lungo. Verrà letto ad alta voce solo l’inizio.")
                        : T("Preparing speech locally…", "Preparazione della voce in locale…"), Owns));
                if (outcome == ChatReadAloudOutcome.PlaybackStarted) return;
                if (Owns())
                {
                    if (outcome == ChatReadAloudOutcome.EngineUnavailable) ShowTransientStatus(VoiceMessages.TtsNotInstalled());
                    else if (outcome == ChatReadAloudOutcome.NoWave)
                        ShowTransientStatus(T("The local speech engine returned no audio.", "Il motore vocale locale non ha restituito audio."));
                }
                StopReadAloudIf(attempt);
            }
            catch (OperationCanceledException) { StopReadAloudIf(attempt); }
            catch (Exception ex)
            {
                if (Owns())
                {
                    Log.Write("Read aloud failed: " + ex.GetType().Name);
                    if (ex is LocalTtsFilesUnavailableException || ex.Message.IndexOf("not installed", StringComparison.OrdinalIgnoreCase) >= 0)
                        ShowTransientStatus(VoiceMessages.TtsNotInstalled());
                    else ShowTransientStatus(T("Couldn't read this message aloud.", "Impossibile leggere questo messaggio ad alta voce."));
                }
                StopReadAloudIf(attempt);
            }
        }

        private bool OwnsReadAloud(ChatReadAloudAttempt attempt, XamlRoot root) =>
            ReferenceEquals(Volatile.Read(ref _readAloudAttempt), attempt) && IsLoaded
            && ReferenceEquals(XamlRoot, root) && !GamingManager.Current.IsActive
            && attempt.Matches(ChatSession.Current.Conversation);

        private Action ReadAloudCompletionFor(ChatReadAloudAttempt attempt) =>
            ChatReadAloudCompletion.ForAttempt(attempt, () => Volatile.Read(ref _readAloudAttempt),
                work => _dispatcher.TryEnqueue(() => work()), StopReadAloud);

        private void RetireReadAloudForUi(ChatReadAloudAttempt? attempt)
        {
            if (attempt is not null && attempt.RetireForUi()) ReadAloudCompletionFor(attempt)();
        }

        private void StopReadAloudIf(ChatReadAloudAttempt attempt)
        {
            if (ReferenceEquals(Volatile.Read(ref _readAloudAttempt), attempt)) StopReadAloud();
        }

        private readonly Dictionary<string, TimeSpan?> _audioDurations = new Dictionary<string, TimeSpan?>();

        /// <summary>Shows the Computer Use consent dialog. Cancel is the default button; only an explicit Allow once returns true.</summary>
        private Task<bool> ShowComputerUseConsentAsync(string task, Conversation owner, Func<bool> ownsTurn)
        {
            var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!_dispatcher.TryEnqueue(async () =>
            {
                try
                {
                    if (XamlRoot is not { } root)
                    {
                        completion.TrySetResult(false);
                        return;
                    }
                    var visit = _boundAttachmentVisit;
                    bool OwnsReview() => IsLoaded && XamlRoot == root && Visibility == Visibility.Visible
                        && OwnsComposerVisit(owner, visit) && !GamingManager.Current.IsActive && ownsTurn();
                    if (!OwnsReview())
                    {
                        completion.TrySetResult(false);
                        return;
                    }
                    if (ComputerUseConsentText.BodyText(task) is not { } exactBody)
                    {
                        ShowTransientStatus(T("Computer Use was not approved. Shorten the task or remove unsupported text characters.",
                            "Uso del computer non autorizzato. Accorcia l’attività o rimuovi i caratteri non supportati."));
                        completion.TrySetResult(false);
                        return;
                    }
                    var body = new TextBlock { Text = exactBody, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = false };
                    var dialog = new ContentDialog
                    {
                        XamlRoot = root,
                        Title = ComputerUseConsentText.TitleText,
                        Content = CreateComicTextReviewScroll(body, T("Exact Computer Use task", "Attività esatta di Uso del computer"),
                            "Chat_ComputerUse_Consent_Task_Scroll"),
                        PrimaryButtonText = ComputerUseConsentText.ConfirmText,
                        CloseButtonText = ComputerUseConsentText.CancelText,
                        DefaultButton = ContentDialogButton.Close
                    };
                    AutomationProperties.SetAutomationId(dialog, "Chat_ComputerUse_Consent_Dialog");
                    // Template parts are not reachable via FindName; walk the realized visual tree once the dialog is open.
                    dialog.Opened += (s, e) =>
                    {
                        Button? primary = FindDialogButton(dialog, ComputerUseConsentText.ConfirmText);
                        if (primary != null)
                            AutomationProperties.SetAutomationId(primary, "Chat_ComputerUse_Consent_Confirm_Button");
                    };
                    if (!OwnsReview())
                    {
                        completion.TrySetResult(false);
                        return;
                    }
                    ContentDialogResult result = await dialog.ShowAsync();
                    completion.TrySetResult(result == ContentDialogResult.Primary && OwnsReview() && body.Text == exactBody);
                }
                catch (Exception ex)
                {
                    Log.Write("Computer Use consent dialog failed: " + ex.GetType().Name);
                    completion.TrySetResult(false);
                }
            }))
            {
                completion.TrySetResult(false);
            }
            return completion.Task;
        }

        private static Button? FindDialogButton(DependencyObject root, string label)
        {
            int count = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(root);
            for (int i = 0; i < count; i++)
            {
                DependencyObject child = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChild(root, i);
                if (child is Button b && string.Equals(b.Content as string, label, StringComparison.Ordinal))
                    return b;
                Button? nested = FindDialogButton(child, label);
                if (nested != null) return nested;
            }
            return null;
        }

        private static string MediaTypeFor(string extension)
        {
            switch (extension)
            {
                case ".jpg":
                case ".jpeg": return "image/jpeg";
                case ".webp": return "image/webp";
                case ".bmp": return "image/bmp";
                case ".mp4": return "video/mp4";
                case ".webm": return "video/webm";
                case ".mov": return "video/quicktime";
                case ".m4v": return "video/x-m4v";
                case ".pdf": return "application/pdf";
                case ".docx": return "application/vnd.openxmlformats-officedocument.wordprocessingml.document";
                case ".pptx": return "application/vnd.openxmlformats-officedocument.presentationml.presentation";
                case ".xls": return "application/vnd.ms-excel";
                case ".xlsx": return "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";
                case ".xlsb": return "application/vnd.ms-excel.sheet.binary.macroenabled.12";
                case ".csv": return "text/csv";
                case ".tsv": return "text/tab-separated-values";
                case ".json": return "application/json";
                case ".xml": return "application/xml";
                case ".md": return "text/markdown";
                case ".txt": return "text/plain";
                case ".yaml":
                case ".yml": return "application/yaml";
                case ".log":
                case ".cs":
                case ".js":
                case ".ts":
                case ".tsx":
                case ".jsx":
                case ".py":
                case ".ps1":
                case ".sql":
                case ".html":
                case ".css": return "text/plain";
                default: return "application/octet-stream";
            }
        }

        private void RefreshAttachmentPanel()
        {
            AttachmentList.Children.Clear();
            foreach (ChatAttachment attachment in _pendingAttachments)
            {
                var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
                bool isAudio = ChatAudioAttachmentPolicy.IsAudioMediaType(attachment.MediaType);
                TimeSpan? audioDuration = null;
                if (isAudio) _audioDurations.TryGetValue(attachment.Id, out audioDuration);
                row.Children.Add(new FontIcon { Glyph = isAudio ? "\uE720" : "\uEB9F", FontSize = 13 });
                row.Children.Add(new TextBlock
                {
                    Text = isAudio ? ChatAudioAttachmentPolicy.ChipText(attachment.FileName, audioDuration) : attachment.FileName,
                    MaxWidth = 220,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    VerticalAlignment = VerticalAlignment.Center
                });
                var remove = new Button
                {
                    Content = new FontIcon { Glyph = "\uE711", FontSize = 10 },
                    Tag = attachment,
                    Padding = new Thickness(6, 2, 6, 2),
                    Background = null,
                    BorderThickness = new Thickness(0)
                };
                remove.Click += (s, e) =>
                {
                    var button = s as Button;
                    var selected = button == null ? null : button.Tag as ChatAttachment;
                    if (selected != null) _pendingAttachments.Remove(selected);
                    RefreshAttachmentPanel();
                    UpdateRouteLabel();
                };
                row.Children.Add(remove);

                var pill = new Border { Child = row };
                if (isAudio)
                {
                    AutomationProperties.SetAutomationId(pill, "Chat_Audio_Chip");
                    AutomationProperties.SetName(pill, T("Audio: ", "Audio: ") + ChatAudioAttachmentPolicy.ChipText(attachment.FileName, audioDuration));
                }
                Style? style = LocalStyle("PaRuXQuietPillStyle");
                if (style != null) pill.Style = style;
                AttachmentList.Children.Add(pill);
            }
            AttachmentPanel.Visibility = _pendingAttachments.Count == 0
                ? Visibility.Collapsed
                : Visibility.Visible;
        }

        private void InputBox_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
        {
            if (e.Key != VirtualKey.Enter) return;

            CoreVirtualKeyStates shift = Microsoft.UI.Input.InputKeyboardSource
                .GetKeyStateForCurrentThread(VirtualKey.Shift);
            bool shiftDown = (shift & CoreVirtualKeyStates.Down) == CoreVirtualKeyStates.Down;

            if (shiftDown) return;   // Shift+Enter inserts a newline

            e.Handled = true;
            Send();
        }

        private void InputBox_CopyingToClipboard(TextBox sender, TextControlCopyingToClipboardEventArgs e)
        {
            if (ReferenceEquals(sender, InputBox) && ComposerClipboardMustStayLocal())
                e.Handled = true;
        }

        private void InputBox_CuttingToClipboard(TextBox sender, TextControlCuttingToClipboardEventArgs e)
        {
            if (ReferenceEquals(sender, InputBox) && ComposerClipboardMustStayLocal())
                e.Handled = true;
        }

        // Handle the control's pre-operation events rather than specific keys:
        // the native clipboard commands also run from the selection/context menu.
        private bool ComposerClipboardMustStayLocal() =>
            _composerDraftWasPrivate || _composerOwner?.IsIncognito == true || ChatSession.Current.Conversation.IsIncognito;

        private void InputBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            Conversation current = ChatSession.Current.Conversation;
            if (!ReferenceEquals(sender, InputBox) || !ReferenceEquals(_composerOwner, current)
                || !OwnsComposerVisit(current, _boundAttachmentVisit)) return;
            if (!current.IsIncognito && !_composerDraftWasPrivate)
                ChatDraftCoordinator.Current.SaveDraft(current.Id, InputBox.Text);
            UpdateRouteLabel();
        }

        /// <summary>Brand-coloured focus ring on the composer card.</summary>
        private void InputBox_GotFocus(object sender, RoutedEventArgs e)
        {
            try
            {
                Brush? focus = null;
                object value;
                if (Application.Current.Resources.TryGetValue("PaRuXFocusBrush", out value)) focus = value as Brush;
                if (focus != null) ComposerBorder.BorderBrush = focus;
                ComposerBorder.BorderThickness = new Thickness(2);
                ComposerBorder.Padding = new Thickness(7);
            }
            catch (Exception ex)
            {
                Log.Write("Composer focus visual failed: " + ex.Message);
            }
        }

        private void InputBox_LostFocus(object sender, RoutedEventArgs e)
        {
            try
            {
                Brush? stroke = null;
                object value;
                if (Application.Current.Resources.TryGetValue("PaRuXStrokeStrongBrush", out value)) stroke = value as Brush;
                if (stroke != null) ComposerBorder.BorderBrush = stroke;
                ComposerBorder.BorderThickness = new Thickness(1);
                ComposerBorder.Padding = new Thickness(8);
            }
            catch (Exception ex)
            {
                Log.Write("Composer focus visual failed: " + ex.Message);
            }
        }

        /// <summary>
        /// Explicit Gaming guide handoff to the EXISTING Chat composer. A user
        /// must still inspect/edit and press Send; never overwrite a draft or
        /// silently start inference.
        /// </summary>
        public bool CanAcceptGameGuideDraft() =>
            string.IsNullOrWhiteSpace(InputBox.Text) &&
            !ChatSession.Current.IsBusy && !_isSwitchingProfile;

        public bool TryPrefillGameGuideDraft(string? preparedQuestion, IReadOnlyCollection<string>? approvedSources)
        {
            if (string.IsNullOrWhiteSpace(preparedQuestion) ||
                preparedQuestion.Length > 3400 || preparedQuestion.Contains('\0') ||
                !CanAcceptGameGuideDraft())
                return false;
            // Publish the exact scope before TextChanged can observe the new draft.
            if (!ChatDocumentScopeState.TryUseExplicitSources(approvedSources)) return false;
            InputBox.Text = preparedQuestion;
            UpdateRouteLabel();
            InputBox.Focus(FocusState.Programmatic);
            InputBox.SelectionStart = InputBox.Text.Length;
            return true;
        }

        /// <summary>Empty-state starter: prefills the composer, never sends.</summary>
        private void Suggestion_Click(object sender, RoutedEventArgs e)
        {
            var button = sender as Button;
            if (button == null) return;

            string? seed = button.Tag as string;
            if (string.IsNullOrEmpty(seed)) return;

            InputBox.Text = seed + " ";
            UpdateRouteLabel();

            try
            {
                InputBox.Focus(FocusState.Programmatic);
                InputBox.SelectionStart = InputBox.Text.Length;
            }
            catch (Exception ex)
            {
                Log.Write("Suggestion focus failed: " + ex.Message);
            }
        }

        private void UpdateRouteLabel()
        {
            string text = InputBox.Text ?? string.Empty;
            if (ComicStoryboardBridge.AppendPanelsFromComposer(text) is not null)
            {
                SetRoutePreview(T("Storyboard scene batch review · this chat", "Revisione di più scene · questa chat"));
                ToolTipService.SetToolTip(RoutePill, T("Reviews the selected comic panels locally. Nothing is saved or rendered on send.",
                    "Rivede in locale le vignette selezionate. L’invio non salva né genera nulla."));
                return;
            }
            if (ComicStoryboardBridge.AppendPanelFromComposer(text) is not null)
            {
                SetRoutePreview(T("Storyboard review · this chat", "Revisione storyboard · questa chat"));
                ToolTipService.SetToolTip(RoutePill, T("Opens a local review of the selected comic panel. Nothing is saved or rendered on send.",
                    "Apre una revisione locale della vignetta selezionata. L’invio non salva né genera nulla."));
                return;
            }
            if (StoryboardStillComparison.Parse(text) is { AdoptInto: not null } adoption)
            {
                bool local = adoption.Second > 0 && !ChatSession.Current.Conversation.IsIncognito && _pendingAttachments.Count == 0;
                SetRoutePreview(local ? T("Review reuse of a scene image · local", "Verifica riuso immagine scena · locale")
                    : T("Scene image reuse unavailable", "Riuso immagine scena non disponibile"));
                ToolTipService.SetToolTip(RoutePill, T("Verify and explicitly reuse a saved scene image. No generation starts.",
                    "Verifica e riusa esplicitamente un’immagine salvata della scena. Non avvia generazioni."));
                return;
            }
            if (StoryboardStillComparison.Parse(text) is { PreviewAdoptedStart: true } adoptedPreview)
            {
                bool local = adoptedPreview.Second > 0 && !ChatSession.Current.Conversation.IsIncognito
                    && _pendingAttachments.Count == 0;
                SetRoutePreview(local ? T("Preview saved video start · local", "Anteprima inizio video salvato · locale")
                    : T("Video start preview unavailable", "Anteprima inizio video non disponibile"));
                ToolTipService.SetToolTip(RoutePill, T("Only displays the exact saved image linked to the scene. Nothing is generated.",
                    "Mostra soltanto l’immagine salvata e collegata alla scena. Non genera nulla."));
                return;
            }
            if (StoryboardStillComparison.Parse(text) is { PreviewReference: true } referencePreview)
            {
                bool local = referencePreview.Second > 0 && !ChatSession.Current.Conversation.IsIncognito
                    && _pendingAttachments.Count == 0;
                SetRoutePreview(local ? T("Pinned reference preview · local", "Anteprima riferimento fissato · locale")
                    : T("Reference preview unavailable", "Anteprima riferimento non disponibile"));
                ToolTipService.SetToolTip(RoutePill, T("Reviews one saved image without changing the active reference.",
                    "Mostra un’immagine salvata senza cambiare il riferimento attivo."));
                return;
            }
            if (StoryboardStillComparison.Parse(text) is { ReferenceSlot: not null } referencePair)
            {
                bool local = referencePair.ReferenceSlot > 0 && !ChatSession.Current.Conversation.IsIncognito
                    && _pendingAttachments.Count == 0;
                SetRoutePreview(local ? T("Compare saved images · local", "Confronta immagini salvate · locale")
                    : T("Image comparison unavailable", "Confronto delle immagini non disponibile"));
                ToolTipService.SetToolTip(RoutePill, T("Displays the chosen saved reference and scene. It does not change the active reference.",
                    "Mostra il riferimento e la scena salvati che hai scelto. Non cambia il riferimento attivo."));
                return;
            }
            if (StoryboardStillComparison.Parse(text) is { PreviousRevision: true } versions)
            {
                bool local = versions.Second > 0 && !ChatSession.Current.Conversation.IsIncognito
                    && _pendingAttachments.Count == 0;
                SetRoutePreview(local ? T("Compare scene images · local", "Confronta immagini della scena · locale")
                    : T("Scene image comparison unavailable", "Confronto delle immagini non disponibile"));
                ToolTipService.SetToolTip(RoutePill, T("Reviews only the previous and current saved image of one scene. No generation starts.",
                    "Confronta solo l’immagine precedente e quella attuale salvate per una scena. Non avvia generazioni."));
                return;
            }
            if (ChatCharacterReferencePolicy.StoryPreviousClipPreviewNumber(text) is { } previousScene)
            {
                bool local = previousScene is >= 1 and <= 12 && !ChatSession.Current.Conversation.IsIncognito
                    && _pendingAttachments.Count == 0;
                SetRoutePreview(local ? T("Previous scene clip · local", "Clip precedente della scena · locale")
                    : T("Clip preview unavailable", "Anteprima clip non disponibile"));
                ToolTipService.SetToolTip(RoutePill, T("Reviews only the saved clip from before the last scene edit. No model or render starts.",
                    "Apre solo la clip salvata prima dell’ultima modifica alla scena. Non avvia modelli o generazioni."));
                return;
            }
            if (ChatCharacterReferencePolicy.StoryClipPreviewTitle(text) is { } title)
            {
                bool local = title.Length > 0 && !ChatSession.Current.Conversation.IsIncognito
                    && _pendingAttachments.Count == 0;
                SetRoutePreview(local ? T("Storyboard clip preview · local", "Anteprima clip storyboard · locale")
                    : T("Clip preview unavailable", "Anteprima clip non disponibile"));
                ToolTipService.SetToolTip(RoutePill, local
                    ? T("Reviews a recorded local clip. No model or render starts.",
                        "Apre una clip locale registrata. Non avvia modelli o generazioni.")
                    : T("Use a quoted title in the saved storyboard chat without new attachments.",
                        "Usa un titolo tra virgolette nella chat dello storyboard salvato, senza nuovi allegati."));
                return;
            }
            if (ComicStoryChat.IsDraftRouteReview(text))
            {
                bool local = !ChatSession.Current.Conversation.IsIncognito && _pendingAttachments.Count == 0;
                SetRoutePreview(local ? T("Comic routing review · local", "Percorso del modello del fumetto · locale")
                    : T("Comic routing review unavailable", "Revisione del percorso non disponibile"));
                ToolTipService.SetToolTip(RoutePill, T("Reviews existing local text receipts. No model or render starts.",
                    "Mostra le ricevute testuali locali esistenti. Non avvia modelli o generazioni."));
                return;
            }
            if (ComicStoryChat.IsSavedStoryComparison(text))
            {
                bool local = !ChatSession.Current.Conversation.IsIncognito && _pendingAttachments.Count == 0;
                SetRoutePreview(local ? T("Compare saved story revisions · local", "Confronto revisioni salvate · locale")
                    : T("Comic story comparison unavailable", "Confronto del fumetto non disponibile"));
                ToolTipService.SetToolTip(RoutePill, T("Compares changed story text with the exact preceding saved revision.",
                    "Confronta il testo modificato con la revisione salvata immediatamente precedente."));
                return;
            }
            if (ComicStoryChat.IsSavedStoryReading(text))
            {
                bool local = !ChatSession.Current.Conversation.IsIncognito && _pendingAttachments.Count == 0;
                SetRoutePreview(local ? T("Saved comic story · local", "Storia salvata del fumetto · locale")
                    : T("Comic story unavailable", "Storia del fumetto non disponibile"));
                ToolTipService.SetToolTip(RoutePill, T("Reads the saved story and captions without generating media.",
                    "Legge la storia e le didascalie salvate senza generare contenuti multimediali."));
                return;
            }
            if (ComicStoryChat.CurrentPanelNumber(text) is { } currentPanel)
            {
                bool local = currentPanel > 0 && !ChatSession.Current.Conversation.IsIncognito && _pendingAttachments.Count == 0;
                SetRoutePreview(local
                    ? T("Saved panel text · local", "Testo salvato della vignetta · locale")
                    : T("Panel review unavailable", "Revisione vignetta non disponibile"));
                ToolTipService.SetToolTip(RoutePill, T("Read the current panel's saved caption and image description without opening any media.",
                    "Leggi la didascalia e la descrizione dell’immagine della vignetta salvata, senza aprire contenuti multimediali."));
                return;
            }
            if (ComicStoryChat.ComparePreviousPanelNumber(text) is { } comicPanel)
            {
                bool canOpenLocalReview = comicPanel > 0 && !ChatSession.Current.Conversation.IsIncognito
                    && _pendingAttachments.Count == 0;
                SetRoutePreview(canOpenLocalReview
                    ? T("Panel text review · local", "Confronto vignetta · locale")
                    : T("Panel review unavailable", "Confronto vignetta non disponibile"));
                ToolTipService.SetToolTip(RoutePill, canOpenLocalReview
                    ? T("Compares saved text in this chat. No model or image generation is used.",
                        "Confronta il testo salvato in questa chat. Non usa modelli né genera immagini.")
                    : T("Use one supported panel number in the saved comic’s chat, without new attachments.",
                        "Indica un numero di vignetta valido nella chat del fumetto salvato, senza nuovi allegati."));
                return;
            }
            if (ComicStoryChat.CurrentPanelPair(text) is { } pair)
            {
                bool local = pair.First > 0 && !ChatSession.Current.Conversation.IsIncognito && _pendingAttachments.Count == 0;
                SetRoutePreview(local ? T("Saved panel comparison · local", "Confronto vignette salvate · locale")
                    : T("Panel comparison unavailable", "Confronto vignette non disponibile"));
                ToolTipService.SetToolTip(RoutePill, T("Compare two saved captions and image descriptions without generating media.",
                    "Confronta due didascalie e descrizioni salvate senza generare contenuti multimediali."));
                return;
            }
            var chat = ChatSession.Current.Conversation;
            bool hasTextStoryboard = ChatCharacterReferencePolicy.ReadTextStoryboard(chat).Active is not null;
            var character = ChatCharacterReferencePolicy.Parse(text, RouterService.Classify(text),
                ChatCharacterReferencePolicy.HasPin(chat), hasTextStoryboard);
            if (character.Action == ChatCharacterReferencePolicy.Story
                && (hasTextStoryboard || ChatCharacterReferencePolicy.IsTextStoryboardPrompt(character.Prompt)))
            {
                SetRoutePreview(T("Text-only storyboard · this chat", "Storyboard testuale · questa chat"));
                ToolTipService.SetToolTip(RoutePill, T("Use this saved chat to plan scenes. No pinned reference or media job is involved.",
                    "Usa questa chat salvata per pianificare le scene. Non servono riferimenti fissati e non parte alcun lavoro multimediale."));
                return;
            }
            if (character.Action != null)
            {
                SetRoutePreview(character.Action == ChatCharacterReferencePolicy.Video
                    ? T("Character video · this chat", "Video del personaggio · questa chat")
                    : character.Action == ChatCharacterReferencePolicy.Story
                        ? T("Storyboard · this chat", "Storyboard · questa chat")
                        : T("Character · this chat", "Personaggio · questa chat"));
                ToolTipService.SetToolTip(RoutePill, T("Attach one image and say ‘Use this image as the character reference’, or attach two and say ‘Use attachments 1 and 2 as the character references’. Before starting a storyboard, choose the active image with ‘Use character reference 2’. To replace a pin explicitly, use /character pin.",
                    "Allega un’immagine e scrivi «Usa questa immagine come riferimento del personaggio», oppure allegane due e scrivi «Usa gli allegati 1 e 2 come riferimenti del personaggio». Prima di avviare uno storyboard, scegli l’immagine attiva con «Usa il riferimento 2 del personaggio». Per sostituire esplicitamente il riferimento, usa /character pin."));
                return;
            }
            bool hasAudio = _pendingAttachments.Any(a => ChatAudioAttachmentPolicy.IsAudioMediaType(a.MediaType));
            string? modalityLabel = RouterService.ModalityLabel(text, hasAudio);
            ToolTipService.SetToolTip(RoutePill,
                ModalityIntent.ExpectedRouteText(RouterService.ModalityRole(text), hasAudio));
            if (modalityLabel != null && (hasAudio || RouterService.Classify(text) != RouteKind.ComputerUse))
            {
                SetRoutePreview(modalityLabel);
                return;
            }
            if (_pendingAttachments.Count > 0)
            {
                SetRoutePreview(RouterService.Label(RouterService.ClassifyWithAttachment(text)));
                return;
            }
            if (text.Trim().Length == 0)
            {
                SetRoutePreview(null);
                return;
            }
            RouteKind route = RouterService.Classify(text);
            SetRoutePreview(RouterService.Label(route));
        }

        /// <summary>Drives the route pill, so an empty label never leaves an empty chip.</summary>
        private void SetRoutePreview(string? label)
        {
            if (string.IsNullOrEmpty(label))
            {
                RouteLabel.Text = string.Empty;
                RoutePill.Visibility = Visibility.Collapsed;
                return;
            }
            RouteLabel.Text = label;
            RoutePill.Visibility = Visibility.Visible;
        }

        private void Send_Click(object sender, RoutedEventArgs e)
        {
            Send();
        }

        private void Send()
        {
            Conversation owner = ChatSession.Current.Conversation;
            if (!ReferenceEquals(_composerOwner, owner)) return;
            if (!OwnsComposerVisit(owner, _boundAttachmentVisit)) return;
            string text = InputBox.Text ?? string.Empty;
            if (text.Trim().Length == 0 && _pendingAttachments.Count == 0) return;
            // Local command: never sent to the model, answered from the usage the server already reported.
            if (_pendingAttachments.Count == 0 && string.Equals(text.Trim(), "/usage", StringComparison.OrdinalIgnoreCase))
            {
                InputBox.Text = string.Empty;
                _ = ShowUsageReportAsync();
                return;
            }
            if (ChatSession.Current.IsBusy || _isSwitchingProfile) return;
            (string? skillId, string stripped) slash = ParseSlashCommand(text.TrimStart());
            if (ComicStoryChat.IsDraftRouteReview(slash.stripped))
            {
                if (owner.IsIncognito || _pendingAttachments.Count != 0 || !string.IsNullOrEmpty(slash.skillId))
                    ShowTransientStatus(T("Review model routing in the saved comic chat without attachments or a one-time skill.",
                        "Mostra il percorso del modello nella chat salvata del fumetto, senza allegati o skill per il singolo invio."));
                else
                    _ = ShowComicDraftRoutingAsync(owner, text);
                return;
            }
            if (ComicStoryChat.IsSavedStoryComparison(slash.stripped))
            {
                if (owner.IsIncognito || _pendingAttachments.Count != 0 || !string.IsNullOrEmpty(slash.skillId))
                    ShowTransientStatus(T("Compare revisions in the saved comic chat, without attachments or a one-time skill.",
                        "Confronta le revisioni nella chat del fumetto salvato, senza allegati o skill per il singolo invio."));
                else
                    _ = ShowCurrentComicPanelTextAsync(owner, null, text, compareStory: true);
                return;
            }
            if (ComicStoryChat.IsSavedStoryReading(slash.stripped))
            {
                if (owner.IsIncognito || _pendingAttachments.Count != 0 || !string.IsNullOrEmpty(slash.skillId))
                    ShowTransientStatus(T("Read the story in its saved comic chat, without attachments or a one-time skill.",
                        "Leggi la storia nella chat del fumetto salvato, senza allegati o skill per il singolo invio."));
                else
                    _ = ShowCurrentComicPanelTextAsync(owner, null, text);
                return;
            }
            if (ComicStoryChat.CurrentPanelNumber(slash.stripped) is { } currentComicPanel)
            {
                if (owner.IsIncognito || _pendingAttachments.Count != 0 || !string.IsNullOrEmpty(slash.skillId))
                    ShowTransientStatus(T("Read the panel in its saved comic chat, without attachments or a one-time skill.",
                        "Leggi la vignetta nella chat del fumetto salvato, senza allegati o skill per il singolo invio."));
                else if (currentComicPanel == 0)
                    ShowTransientStatus(T("Use a comic panel number from 1 to 12.", "Indica un numero di vignetta da 1 a 12."));
                else
                    _ = ShowCurrentComicPanelTextAsync(owner, currentComicPanel, text);
                return;
            }
            if (ComicStoryChat.ComparePreviousPanelNumber(slash.stripped) is { } comicPanelNumber)
            {
                if (owner.IsIncognito || _pendingAttachments.Count != 0 || !string.IsNullOrEmpty(slash.skillId))
                    ShowTransientStatus(T("Compare a panel in its saved comic chat, without new attachments or a one-time skill.",
                        "Confronta una vignetta nella chat in cui hai salvato il fumetto, senza nuovi allegati o skill per il singolo invio."));
                else if (comicPanelNumber == 0)
                    ShowTransientStatus(T("Use a comic panel number from 1 to 12.", "Indica un numero di vignetta da 1 a 12."));
                else
                    _ = ShowPreviousComicPanelComparisonAsync(owner, comicPanelNumber, text);
                return;
            }
            if (ComicStoryChat.CurrentPanelPair(slash.stripped) is { } currentComicPair)
            {
                if (owner.IsIncognito || _pendingAttachments.Count != 0 || !string.IsNullOrEmpty(slash.skillId))
                    ShowTransientStatus(T("Compare panels in their saved comic chat, without new attachments or a one-time skill.",
                        "Confronta le vignette nella chat del fumetto salvato, senza nuovi allegati o skill per il singolo invio."));
                else if (currentComicPair.First == 0)
                    ShowTransientStatus(T("Use two distinct comic panel numbers from 1 to 12.", "Indica due numeri distinti da 1 a 12."));
                else
                    _ = ShowCurrentComicPanelTextAsync(owner, currentComicPair.First, text, currentComicPair.Second);
                return;
            }
            if (CharacterReferenceFileReview.CheckReferenceNumber(text) is { } referenceNumber)
            {
                if (owner.IsIncognito || _pendingAttachments.Count != 0)
                {
                    ShowTransientStatus(T("Check the reference in its saved chat without new attachments.",
                        "Controlla il riferimento nella chat in cui è salvato, senza nuovi allegati."));
                    return;
                }
                ChatDraftCoordinator.Current.ClearDraft(owner.Id);
                InputBox.Text = string.Empty;
                SetRoutePreview(null);
                _ = CheckCharacterReferenceFromComposerAsync(owner, referenceNumber);
                return;
            }
            if (TextStoryboardCharacterHandoff.Parse(slash.stripped) is
                TextStoryboardCharacterHandoff.Intent.Create or TextStoryboardCharacterHandoff.Intent.Invalid)
            {
                if (owner.IsIncognito || _pendingAttachments.Count != 0 || !string.IsNullOrEmpty(slash.skillId))
                    ShowTransientStatus(T("Review in the original saved chat without new attachments or a one-time skill.",
                        "Rivedi il piano nella chat originale salvata, senza nuovi allegati o skill per questo invio."));
                else if (TextStoryboardCharacterHandoff.Parse(slash.stripped) == TextStoryboardCharacterHandoff.Intent.Create)
                    _ = ReviewTextCharacterHandoffAsync(owner, text);
                else
                    ShowTransientStatus(T("Use the exact storyboard command without additional instructions.",
                        "Usa il comando esatto dello storyboard, senza istruzioni aggiuntive."));
                return;
            }
            if (ComicStoryboardBridge.AppendPanelsFromComposer(slash.stripped) is { } batch)
            {
                if (owner.IsIncognito || _pendingAttachments.Count != 0 || slash.skillId is not null)
                    ShowTransientStatus(T("Use this command in the saved comic’s chat without attachments or a one-time skill.",
                        "Usa questo comando nella chat in cui hai salvato il fumetto, senza allegati o skill per questo invio."));
                else if (batch.First != 0 && ChatSession.Current.PrepareCurrentComicStoryboardAppend(owner, batch.First) is { } selection
                    && batch.Fits(selection.Draft, selection.Board))
                    _ = ShowComicStoryboardBatchAppendAsync(selection, batch, text);
                else if (batch.First != 0 && ChatSession.Current.PrepareTextComicStoryboardBatchAppend(owner, batch) is { } textSelection)
                    _ = ShowTextComicStoryboardBatchAppendAsync(textSelection, text);
                else
                    ShowTransientStatus(T("Choose distinct panel numbers in order, or an increasing range, with room in the active storyboard. The same character reference must match, or both the comic and storyboard must be text-only without a reference.",
                        "Scegli numeri di vignette distinti nell’ordine desiderato oppure un intervallo crescente che entri nello storyboard attivo. Deve coincidere il riferimento del personaggio, oppure fumetto e storyboard devono essere testuali e senza riferimento."));
                return;
            }
            if (ComicStoryboardBridge.AppendPanelFromComposer(text) is { } panelNumber)
            {
                if (owner.IsIncognito || _pendingAttachments.Count != 0)
                    ShowTransientStatus(T("Use this command in the saved comic’s chat without new attachments.",
                        "Usa questo comando nella chat in cui hai salvato il fumetto, senza nuovi allegati."));
                else if (panelNumber == 0)
                    ShowTransientStatus(T("Use one comic panel number from 1 to 12.",
                        "Indica un solo numero di vignetta da 1 a 12."));
                else if (ChatSession.Current.PrepareCurrentComicStoryboardAppend(owner, panelNumber) is { } selection)
                    _ = ShowComicStoryboardCopyAsync(selection.DraftMessage, selection, panelNumber, text);
                else
                    ShowTransientStatus(T("That panel needs the current saved comic and a storyboard with room on the same pinned character.",
                        "Per usare quella vignetta servono il fumetto salvato corrente e uno storyboard con spazio per lo stesso personaggio fissato."));
                return;
            }
            if (StoryboardStillComparison.Parse(slash.stripped) is { PreviewReference: true } referencePreview)
            {
                if (owner.IsIncognito || _pendingAttachments.Count != 0 || slash.skillId is not null)
                    ShowTransientStatus(T("Preview the reference in its saved chat, without attachments or a one-time skill.",
                        "Apri il riferimento nella sua chat salvata, senza allegati o competenze temporanee."));
                else if (referencePreview.Second == 0)
                    ShowTransientStatus(T("Say Preview pinned character reference, followed by its number.",
                        "Scrivi Mostra l’anteprima del riferimento fissato, poi il numero e del personaggio."));
                else
                    _ = CompareRecordedStoryboardStillsAsync(owner, referencePreview, text);
                return;
            }
            if (StoryboardStillComparison.Parse(slash.stripped) is { } stillPair)
            {
                if (owner.IsIncognito || _pendingAttachments.Count != 0 || slash.skillId is not null)
                    ShowTransientStatus(stillPair.PreviewOnly
                        ? T("Preview the still in its saved storyboard chat without attachments or a one-time skill.",
                            "Apri l’anteprima nella chat salvata dello storyboard, senza allegati o competenze temporanee.")
                        : T("Compare the stills in their saved storyboard chat without attachments or a one-time skill.",
                            "Confronta le immagini nella chat salvata dello storyboard, senza allegati o skill per questo invio."));
                else if (stillPair.Second == 0)
                    ShowTransientStatus(stillPair.AdoptTargets is not null
                        ? T("Choose one source and distinct scene numbers separated by commas, for example: Reuse the saved image from storyboard scene 1 in scenes 2, 4, 5.",
                            "Scegli una scena di origine e scene distinte separate da virgole, ad esempio: Riusa l’immagine salvata della scena 1 nelle scene 2, 4, 5 dello storyboard.")
                        : stillPair.AdoptInto is not null
                        ? T("Choose two different storyboard scene numbers from 1 to 12.", "Scegli due numeri di scena diversi, da 1 a 12.")
                        : stillPair.ReferenceSlot is not null
                        ? T("Choose a saved reference number from 1 to 3 and a scene number from 1 to 12.",
                            "Indica un riferimento salvato da 1 a 3 e una scena da 1 a 12.")
                        : stillPair.WithPinnedReference || stillPair.PreviewOnly || stillPair.PreviousRevision
                        ? T("Use one storyboard scene number from 1 to 12.", "Indica un numero di scena da 1 a 12.")
                        : T("Use two different storyboard scene numbers from 1 to 12.",
                            "Indica due numeri di scena diversi, da 1 a 12."));
                else
                    _ = CompareRecordedStoryboardStillsAsync(owner, stillPair, text);
                return;
            }
            if (ChatCharacterReferencePolicy.StoryPreviousClipPreviewNumber(slash.stripped) is { } previousScene)
            {
                if (owner.IsIncognito || _pendingAttachments.Count != 0 || slash.skillId is not null)
                    ShowTransientStatus(T("Preview the previous clip in its saved storyboard chat without attachments or a one-time skill.",
                        "Apri la clip precedente nella chat salvata dello storyboard, senza allegati o competenze temporanee."));
                else if (previousScene is < 1 or > 12)
                    ShowTransientStatus(T("Use a storyboard scene number from 1 to 12.", "Indica un numero di scena dello storyboard da 1 a 12."));
                else
                {
                    ChatDraftCoordinator.Current.ClearDraft(owner.Id);
                    InputBox.Text = string.Empty;
                    SetRoutePreview(null);
                    _ = PreviewRecordedStoryboardClipAsync(owner, previousScene, previous: true);
                }
                return;
            }
            if (ChatCharacterReferencePolicy.StoryClipPreviewTitle(slash.stripped) is { } previewTitle)
            {
                if (owner.IsIncognito || _pendingAttachments.Count != 0 || slash.skillId is not null)
                    ShowTransientStatus(T("Preview the clip in its saved storyboard chat without new attachments or a one-time skill.",
                        "Apri l’anteprima nella chat dello storyboard salvato, senza nuovi allegati o competenze temporanee."));
                else if (previewTitle.Length == 0)
                    ShowTransientStatus(T("Use the full storyboard scene title in quotes.",
                        "Scrivi tra virgolette il titolo completo della scena dello storyboard."));
                else
                {
                    ChatDraftCoordinator.Current.ClearDraft(owner.Id);
                    InputBox.Text = string.Empty;
                    SetRoutePreview(null);
                    _ = PreviewRecordedStoryboardClipAsync(owner, 0, previewTitle);
                }
                return;
            }
            if (ChatSavedShotJoin.IsExplicitCommand(slash.stripped))
            {
                if (owner.IsIncognito || _pendingAttachments.Count != 0 || !string.IsNullOrEmpty(slash.skillId))
                    ShowTransientStatus(T("Join clips from their saved chat without new attachments or a one-time skill.",
                        "Unisci le clip dalla chat in cui sono salvate, senza nuovi allegati o skill per il singolo invio."));
                else _ = ReviewSavedShotJoinAsync(owner, text);
                return;
            }
            if (ChatCharacterReferencePolicy.MissingStoryboardStillNumber(slash.stripped) is { } missingStill)
            {
                if (owner.IsIncognito || _pendingAttachments.Count != 0 || !string.IsNullOrEmpty(slash.skillId))
                    ShowTransientStatus(T("Restore this image from its saved storyboard chat without attachments or a one-time skill.",
                        "Ripristina l’immagine dalla chat dello storyboard salvato, senza allegati o skill per il singolo invio."));
                else if (missingStill == 0)
                    ShowTransientStatus(T("Use a storyboard scene number from 1 to 12.", "Indica un numero di scena dello storyboard da 1 a 12."));
                else
                    _ = ReviewMissingStoryboardStillAsync(owner, missingStill, text);
                return;
            }
            if (!owner.IsIncognito && TryStartStoryNarrationPicker(text)) return;
            if (!owner.IsIncognito && _pendingAttachments.Count == 0
                && ChatCharacterReferencePolicy.StoryClipPreviewNumber(text) is { } previewScene)
            {
                ChatDraftCoordinator.Current.ClearDraft(owner.Id);
                InputBox.Text = string.Empty;
                SetRoutePreview(null);
                _ = PreviewRecordedStoryboardClipAsync(owner, previewScene);
                return;
            }
            if (!owner.IsIncognito && _pendingAttachments.Count == 0
                && ChatCharacterReferencePolicy.Parse(text, RouteKind.ChatNormal) is { Action: ChatCharacterReferencePolicy.Story } story
                && ChatCharacterReferencePolicy.ParseStoryCommand(story.Prompt).Operation == "runtime")
            {
                ChatDraftCoordinator.Current.ClearDraft(owner.Id);
                InputBox.Text = string.Empty;
                SetRoutePreview(null);
                _ = ChooseStoryRuntimeAsync(owner);
                return;
            }

            var attachments = new List<ChatAttachment>(_pendingAttachments);
            _pendingAttachments.Clear();
            ChatDraftCoordinator.Current.ClearDraft(ChatSession.Current.Conversation?.Id);
            InputBox.Text = string.Empty;
            RefreshAttachmentPanel();
            SetRoutePreview(null);
            DismissOpenFlyouts();

            if (slash.skillId != null)
                _ = ChatSession.Current.SendAsync(slash.stripped, attachments, slash.skillId);
            else
                _ = ChatSession.Current.SendAsync(text, attachments);
        }

        private async Task ChooseStoryRuntimeAsync(Conversation owner)
        {
            try
            {
                var picker = new FileOpenPicker
                {
                    SuggestedStartLocation = PickerLocationId.DocumentsLibrary,
                    ViewMode = PickerViewMode.List
                };
                picker.FileTypeFilter.Add(".whl");
                WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(App.MainWin));
                StorageFile? wheel = await picker.PickSingleFileAsync();
                if (wheel != null && ReferenceEquals(owner, ChatSession.Current.Conversation))
                    await ChatSession.Current.ProvisionStoryRuntimeFromPickerAsync(owner, wheel.Path);
            }
            catch (Exception)
            {
                ShowTransientStatus(T("Couldn't open the offline runtime picker.", "Impossibile aprire il selettore del runtime offline."));
            }
        }

        /// <summary>
        /// Explicit user action: leaves Gaming Mode. Nothing is loaded here; the local model
        /// starts on the user's next message, so this is the only "resume" a user ever needs.
        /// </summary>
        private async void ReturnToAi_Click(object sender, RoutedEventArgs e)
        {
            ReturnToAiButton.IsEnabled = false;
            Log.Write("Return to AI requested by the user (GamingManager.ExitAsync)");
            try
            {
                // The result carries the server's reason for a refusal, so the message can say why Gaming Mode did not end.
                LocalAiController.ActionResult exit = await GamingManager.Current.ExitAsync(CancellationToken.None);
                if (!exit.Success)
                    ShowTransientStatus(T("Couldn't leave Gaming Mode: ", "Impossibile uscire dalla Modalità Gaming: ")
                        + (string.IsNullOrWhiteSpace(exit.Message) ? T("PaRuX Core did not confirm.", "PaRuX Core non ha confermato.") : exit.Message)
                        + T(" Try again from Settings > Gaming.", " Riprova da Impostazioni > Gaming."));
            }
            catch (Exception ex) { Log.Write("Return to AI failed: " + ex.GetType().Name + ": " + ex.Message); }
            finally { ReturnToAiButton.IsEnabled = true; }
            await RefreshHeaderAsync();
        }

        private void ChatHelpButton_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button helpButton && App.MainWin is { } window)
                _ = window.ShowInAppHelpDialogAsync(helpButton);
        }

        private void Stop_Click(object sender, RoutedEventArgs e)
        {
            ChatSession.Current.Cancel(forgetStoryResume: true);
        }

        // ------------------------------------------------------------------
        // Status strip
        // ------------------------------------------------------------------

        private void ShowStatus(string text, bool spinning)
        {
            StatusText.Text = text;
            StatusRing.IsActive = spinning;
            StatusRing.Visibility = spinning ? Visibility.Visible : Visibility.Collapsed;
            StatusPanel.Visibility = Visibility.Visible;
        }

        private void HideStatus()
        {
            StatusPanel.Visibility = Visibility.Collapsed;
            StatusRing.IsActive = false;
        }

        private bool CanRestoreWorkspaceComposerDraft(Conversation current) =>
            !current.IsIncognito && !_composerDraftWasPrivate && ReferenceEquals(_composerOwner, current)
            && OwnsComposerVisit(current, _boundAttachmentVisit) && ChatDraftCoordinator.Current.HasDraft(current.Id)
            && InputBox != null && string.IsNullOrEmpty(InputBox.Text);

        /// <summary>Restores the current composer on workspace activation.</summary>
        public void OnWorkspaceActivated()
        {
            try
            {
                Conversation current = ChatSession.Current.Conversation;
                if (CanRestoreWorkspaceComposerDraft(current))
                {
                    InputBox.Text = ChatDraftCoordinator.Current.GetDraft(current.Id);
                }
                InputBox?.Focus(FocusState.Programmatic);
                if (InputBox != null && !string.IsNullOrEmpty(InputBox.Text))
                {
                    InputBox.SelectionStart = InputBox.Text.Length;
                }
                RefreshSimpleModeRuntimeHealth();
            }
            catch (Exception ex)
            {
                Log.Write("ChatView.OnWorkspaceActivated failed: " + ex.Message);
            }
        }

        private void OnComicRestoreRefused(Conversation owner, long revision)
        {
            var restoreSession = ChatSession.Current;
            long visual = Interlocked.Read(ref _dictationVisualRevision);
            var visit = Volatile.Read(ref _observedAttachmentVisit);
            bool OwnsFeedback() => IsLoaded && Visibility == Visibility.Visible
                && restoreSession.ConversationRevision == revision
                && visual == Interlocked.Read(ref _dictationVisualRevision) && OwnsComposerVisit(owner, visit);
            if (OwnsFeedback())
                ShowTransientStatus(T("The saved previous draft could not be restored. No draft was changed.",
                    "Non è stato possibile ripristinare la bozza precedente salvata. Nessuna bozza è stata modificata."), OwnsFeedback);
        }

        public void ShowTransientStatus(string text) => ShowTransientStatus(text, null);

        private void ShowTransientStatus(string text, Func<bool>? stillCurrent)
        {
            if (string.IsNullOrWhiteSpace(text)) return;
            _dispatcher.TryEnqueue(() =>
            {
                if (stillCurrent?.Invoke() == false) return;
                ShowStatus(text, false);
                _statusTimer.Stop();
                _statusTimer.Interval = TimeSpan.FromSeconds(7);
                _statusTimer.Start();
            });
        }

        // ------------------------------------------------------------------
        // Profile toggle (AUTO / STANDARD / UNCENSORED)
        // ------------------------------------------------------------------

        private void SyncProfileToggles(string selected)
        {
            _suppressToggleEvents = true;
            AutoToggle.IsChecked = selected == "AUTO";
            StandardToggle.IsChecked = selected == "STANDARD";
            UncensoredToggle.IsChecked = selected == "UNCENSORED";
            _suppressToggleEvents = false;
        }

        private void ProfileToggle_Click(object sender, RoutedEventArgs e)
        {
            if (_suppressToggleEvents) return;

            var button = sender as ToggleButton;
            if (button == null) return;
            string? choice = button.Tag as string;
            if (choice == null) return;

            SyncProfileToggles(choice);

            if (choice == "AUTO")
            {
                // Phase 1 AUTO means "don't force a profile" - deliberately no runtime action call,
                // because the "Auto" action would stop the model rather than leave it be.
                SettingsStore.Current.Data.DefaultProfile = choice;
                SettingsStore.Current.Save();
                ShowTransientStatus(T("Auto: PaRuX will use whichever profile is already loaded.", "Auto: PaRuX userà il profilo già caricato."));
                return;
            }

            _ = SwitchProfileAsync(choice);
        }

        private async Task SwitchProfileAsync(string choice)
        {
            _isSwitchingProfile = true;
            InputBox.IsEnabled = false;
            SendButton.IsEnabled = false;
            ShowStatus(choice == "UNCENSORED"
                ? "Switching to the Uncensored profile — the model is reloading, this takes a moment…"
                : "Switching to the Standard profile — the model is reloading, this takes a moment…", true);

            AutoToggle.IsEnabled = false;
            StandardToggle.IsEnabled = false;
            UncensoredToggle.IsEnabled = false;

            try
            {
                LocalAiState current = await LocalAiController.Current
                    .GetStateAsync(CancellationToken.None);
                if (current.Healthy && string.Equals(current.TextProfile, choice, StringComparison.Ordinal))
                {
                    SettingsStore.Current.Data.DefaultProfile = choice;
                    SettingsStore.Current.Save();
                    HideStatus();
                    ShowTransientStatus((choice == "UNCENSORED" ? T("Uncensored", "Senza censura") : "Standard")
                        + T(" is already loaded and ready.", " è già caricato e pronto."));
                    return;
                }

                string action = choice == "UNCENSORED" ? "Uncensored" : "Standard";
                LocalAiController.ActionResult result =
                    await Task.Run(() => LocalAiController.Current.RunActionAsync(action, CancellationToken.None));

                if (result.Success)
                {
                    // A requested profile becomes the persisted default only after Core proves it
                    // actually loaded. Previously a failed Uncensored switch left the toggle and
                    // future vision/Computer Use requests pinned to a model that never started.
                    SettingsStore.Current.Data.DefaultProfile = choice;
                    SettingsStore.Current.Save();
                    HideStatus();
                    ShowTransientStatus(T("Now running the ", "Ora in esecuzione: profilo ") + (choice == "UNCENSORED" ? T("Uncensored", "Senza censura") : "Standard") + T(" profile.", "."));
                }
                else
                {
                    HideStatus();
                    ShowTransientStatus(LocalAiController.FriendlyScriptError(result));
                    // The switch failed, so reflect what is actually loaded.
                    SyncProfileToggles(LocalAiController.Current.GetTextProfile());
                }
            }
            catch (Exception ex)
            {
                Log.Write("SwitchProfile failed: " + ex.Message);
                HideStatus();
                ShowTransientStatus(T("Couldn't switch profile: ", "Impossibile cambiare profilo: ") + ex.Message);
                SyncProfileToggles(LocalAiController.Current.GetTextProfile());
            }
            finally
            {
                _isSwitchingProfile = false;
                InputBox.IsEnabled = true;
                SendButton.IsEnabled = true;
                AutoToggle.IsEnabled = true;
                StandardToggle.IsEnabled = true;
                UncensoredToggle.IsEnabled = true;
                await RefreshHeaderAsync();
            }
        }

        /// <summary>Stage of the running native coding task, or null when none runs. Lets the header
        /// say what is happening before any model has been asked for anything (repository indexing).</summary>
        private static async Task<string?> RunningCodingTaskStageAsync()
        {
            try
            {
                AgentTaskListResponse tasks = await AgentOrchestratorClient.Current.ListAsync(CancellationToken.None).ConfigureAwait(false);
                AgentTaskDto? running = tasks.Tasks.FirstOrDefault(task =>
                    string.Equals(task.Role, "coding", StringComparison.Ordinal)
                    && string.Equals(task.Status, AgentTaskStatus.Running, StringComparison.Ordinal));
                return running == null ? null : (running.Stage ?? string.Empty);
            }
            catch { return null; }
        }

        private async Task RefreshHeaderAsync()
        {
            int generation = ++_headerRefreshGeneration;
            try
            {
                LocalAiState state = await Task.Run(() =>
                    LocalAiController.Current.GetStateAsync(CancellationToken.None));

                // A newer refresh already started (and, quite possibly, already finished and
                // written the header) while this one was awaiting its health check - applying
                // this now-stale result would silently overwrite the correct, more recent state.
                if (generation != _headerRefreshGeneration) return;

                string? codingStage = await RunningCodingTaskStageAsync().ConfigureAwait(true);
                if (generation != _headerRefreshGeneration) return;
                ChatHeaderStatusPresenter.Header header = ChatHeaderStatusPresenter.Describe(state, codingStage);
                ProfileText.Text = T(header.Text, ChatHeaderStatusPresenter.ToItalian(header.Text));
                bool mediaAssistant = state.ActiveProfile?.Contains("media assistant", StringComparison.OrdinalIgnoreCase) == true;
                ToolTipService.SetToolTip(ProfileText, mediaAssistant
                    ? T("Temporary 4B prompt assistant. Image and video pixels are generated by the selected diffusion checkpoint; your chat model restores after the media burst.", "Assistente temporaneo di prompt 4B. I pixel di immagini e video sono generati dal checkpoint di diffusione selezionato; il modello della chat viene ripristinato al termine della raffica multimediale.")
                    : T("The model currently serving this chat profile.", "Il modello che serve attualmente questo profilo di chat."));

                GameBadge.Visibility = state.GameActive ? Visibility.Visible : Visibility.Collapsed;
                ReturnToAiButton.Visibility = state.GameActive ? Visibility.Visible : Visibility.Collapsed;
                _shownGameActive = state.GameActive;

                // Colour the header dot to match: green loaded, amber gaming, grey idle.
                string dotKey = header.Dot switch
                {
                    ChatHeaderDot.Ok => "PaRuXDotOkBrush",
                    ChatHeaderDot.Warn => "PaRuXDotWarnBrush",
                    _ => "PaRuXDotOffBrush"
                };
                Brush? dot = LocalBrush(dotKey);
                if (dot != null) ProfileDot.Background = dot;

                // A state-file notification happens when the process starts, before llama.cpp's
                // /health endpoint is ready. Poll only during that short transition, then stop;
                // otherwise the header can remain on "Loading model…" indefinitely.
                if ((!state.Healthy && state.ServerProcessPresent && !state.GameActive) || codingStage != null)
                    _headerPollTimer.Start();
                else
                    _headerPollTimer.Stop();

                if (SimpleModeRuntimeHealthPanel != null && SimpleModeRuntimeHealthPanel.Visibility == Visibility.Visible)
                {
                    RefreshSimpleModeRuntimeHealth();
                }
            }
            catch (Exception ex)
            {
                Log.Write("RefreshHeader failed: " + ex.Message);
            }
        }
    }
}
