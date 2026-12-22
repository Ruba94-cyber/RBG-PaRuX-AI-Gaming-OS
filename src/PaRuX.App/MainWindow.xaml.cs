using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using H.NotifyIcon.Core;
using PaRuX.Contracts;
using PaRuX.Models;
using PaRuX.Services;
using Windows.Graphics;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace PaRuX
{
    public sealed partial class MainWindow : Window
    {
        private static string T(string en, string it) => PaRuX.Services.UiText.Pick(en, it);
        private const int MaxVisibleRecentConversations = 50;

        private sealed class ActionCommand : ICommand
        {
            private readonly Action _execute;

            public ActionCommand(Action execute) { _execute = execute; }
            public bool CanExecute(object? parameter) { return true; }
            public void Execute(object? parameter) { _execute(); }
            public event EventHandler? CanExecuteChanged { add { } remove { } }
        }

        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern uint GetDpiForWindow(IntPtr hWnd);

        private readonly DispatcherQueue _dispatcher;
        private List<Conversation> _allConversations = new List<Conversation>();
        private readonly HashSet<string> _runningCodeTaskIds = new(StringComparer.OrdinalIgnoreCase);
        // Set by the poll while a download/install is in flight; read by the same timer to pick its next interval (UiPollCadence).
        private volatile bool _backgroundWorkInFlight;
        private DispatcherTimer? _activeIndicatorTimer;
        private string _searchFilter = string.Empty;
        private bool _trayDisposed;
        private readonly BackgroundWorkTracker _backgroundWorkTracker = new();
        private Action? _pendingNotificationOpenAction;

        // Tracks IsBusy transitions so a real Windows notification (tray balloon, visible
        // even while another app has focus or the bubble is hidden/collapsed) can be raised
        // exactly once per finished media job - see OnSessionStateChangedForTrayNotification.
        private bool _wasBusyForTrayNotification;

        public MainWindow()
        {
            InitializeComponent();
            InitializeAccessibilityKeyboardHandling();
            InitializeModeTabs();
            InitializeCommandPalette();
            TrayIcon.LeftClickCommand = new ActionCommand(ExecuteNotificationOrOpenMainWindow);
            TrayIcon.DoubleClickCommand = new ActionCommand(ExecuteNotificationOrOpenMainWindow);
            // H.NotifyIcon turns a WinUI ContextFlyout into a native Win32 menu by
            // default. Native menu activation invokes MenuFlyoutItem.Command; XAML
            // Click handlers are not raised in that mode, so wire every tray action
            // through ICommand explicitly.
            TrayOpenItem.Command = new ActionCommand(ExecuteNotificationOrOpenMainWindow);
            TrayQuickChatItem.Command = new ActionCommand(TrayQuickChat);
            TrayHideBubbleItem.Command = new ActionCommand(TrayHideBubble);
            TrayAiAutoItem.Command = new ActionCommand(() => RunAiAction("Auto"));
            TrayAiOnItem.Command = new ActionCommand(() => RunAiAction("On"));
            TrayAiOffItem.Command = new ActionCommand(() => RunAiAction("Off"));
            TraySettingsItem.Command = new ActionCommand(TraySettings);
            TrayPlayniteItem.Command = new ActionCommand(() => ShowPlayniteLauncher(PlayniteLauncherAction.Open));
            if (CorporateMode.IsActive) TrayPlayniteItem.Visibility = Visibility.Collapsed;
            TrayExitItem.Command = new ActionCommand(App.ExitApplication);

            _dispatcher = DispatcherQueue.GetForCurrentThread();

            Title = "RBG – PaRuX AI & Gaming OS";
            SetWindowIcon();

            try
            {
                // Sized/centered first as a sane fallback geometry (used if maximize below
                // cannot run, e.g. an unexpected presenter type), then maximized - the user
                // asked for PaRuX to always come up full screen on launch, not just restore
                // whatever size it happened to be at when last closed. This runs on every
                // launch regardless of how the window was left, unlike BubbleWindow's position,
                // which IS deliberately persisted across sessions (RestorePosition/PersistPosition).
                ResizeForCurrentDisplay();
                MaximizeOnLaunch();
            }
            catch (Exception ex)
            {
                Log.Write("Initial resize failed: " + ex.Message);
            }

            // Closing the window parks PaRuX in the tray; only the tray Exit really quits.
            AppWindow.Closing += OnAppWindowClosing;
            // The native caption bar follows the app theme, not the Windows theme.
            RootGrid.ActualThemeChanged += (_, _) => ApplyTitleBarTheme();
            RootGrid.Loaded += (_, _) => ApplyTitleBarTheme();
            ApplyTitleBarTheme();
            // A fullscreen game may leave the PaRuX window deactivated. Refresh
            // the Gaming return state only when the user/OS foregrounds PaRuX.
            // Never focus-steal or run an idle status poll during gameplay.
            Activated += OnWindowActivatedForIndicators;
            UiPollCadence.WindowHiddenProbe = IsMainWindowHidden;
            // (The Games tools page is created on first open; its game-guide handoff is wired in EnsurePage.)

            ChatSession.Current.ConversationChanged += OnConversationChanged;
            HistoryStore.RecoveryCopyKept += OnRecoveryCopyKept;
            ChatSession.Current.MessageAdded += _ => OnConversationTouched();
            ChatSession.Current.DictationRowAdded += _ => OnConversationTouched();
            ChatSession.Current.WholeSceneEditRowAdded += _ => OnConversationTouched();
            ChatSession.Current.OpenInMainRequested += OnOpenInMainRequested;
            ChatSession.Current.StateChanged += OnSessionStateChangedForTrayNotification;
            ChatSession.Current.StateChanged += OnSessionStateChangedForGuidedTour;
            ChatSession.Current.StateChanged += () => _dispatcher.TryEnqueue(RefreshActiveIndicators);

            RefreshHistory();

            // First run only (SettingsStore.Current.Data.OnboardingCompleted defaults to
            // false - see AppSettings.cs): show the guided welcome/folder-confirmation
            // screen instead of jumping straight to chat. OnOnboardingCompleted flips
            // this over to ShowChat() once the user presses "Get Started", and it never
            // fires again automatically after that.
            if (SettingsStore.Current.Data.OnboardingCompleted)
            {
#if DEBUG
                string? uiTestPage = Environment.GetEnvironmentVariable("PARUX_UI_TEST_INITIAL_PAGE");
                if (string.Equals(Environment.GetEnvironmentVariable("PARUX_UI_TESTS"), "1", StringComparison.Ordinal)
                    && string.Equals(uiTestPage, "firstmodel", StringComparison.Ordinal))
                {
                    ShowOnboarding(returningFromModelHub: false);
                }
                else if (string.Equals(Environment.GetEnvironmentVariable("PARUX_UI_TESTS"), "1", StringComparison.Ordinal)
                    && string.Equals(uiTestPage, "modelhub", StringComparison.Ordinal))
                {
                    ShowStudioWorkspace(StudioWorkspace.ModelHub);
                    ModelHubPage.OnShown();
                    // The hub itself opens on its Start board; the fixture tests drive the text-model sections that live on Chat models.
                    ModelHubPage.ShowChatModelsTab();
                }
                else
#endif
                {
                    ShowChat();
                }
            }
            else ShowOnboarding(returningFromModelHub: false);
        }

        private bool _deferredWindowSetupDone;

        /// <summary>
        /// Non-first-frame window setup (global hotkeys, system dictation, indicator polling,
        /// achievement toasts, game extension theme restore, and server conversation sync).
        /// Called once after <c>Activate()</c> from <see cref="App.FinishDeferredStartup"/>.
        /// </summary>
        internal void FinishDeferredWindowSetup()
        {
            if (_deferredWindowSetupDone || App.IsShuttingDown) return;
            _deferredWindowSetupDone = true;

            IntPtr hwnd = WindowNative.GetWindowHandle(this);
            App.Hotkey.Attach(hwnd);
            App.Hotkey.Pressed += OnHotkeyPressed;
            App.Hotkey.Register(SettingsStore.Current.Data.Hotkey);
            // Opt-in system dictation: registers its own single shortcut only when the person switched it on.
            SystemDictationService.Current.Attach(hwnd, DispatcherQueue);

            _activeIndicatorTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
            _activeIndicatorTimer.Tick += OnActiveIndicatorTimerTick;
            // Reuse the existing Gaming marker watcher. No agent API polling
            // while the game owns CPU/GPU/VRAM, even if Core is unreachable.
            GamingManager.Current.StateChanged += OnGamingModeChangedForIndicatorTimer;
            if (!GamingManager.Current.IsActive) _activeIndicatorTimer.Start();

            // One best-effort pull from PaRuX Server at startup, off the UI thread, so a
            // conversation started on a paired Android device shows up here too. Never
            // blocks startup and never throws if the server is unavailable.
            _ = SyncHistoryFromServerAsync();
            StartTunnelPairingWatch();
        }

        /// <summary>Game guides reuse the existing Chat composer and its exact selected-source document scope. No parallel
        /// chat implementation, no implicit send, and no AI launch while Gaming owns resources.</summary>
        private bool OnGameGuideChatRequested(string question, IReadOnlyList<string> sources)
        {
            if (GamingManager.Current.IsActive || LocalAiController.Current.IsGameActive() ||
                sources is null || sources.Count is < 1 or > 64 ||
                sources.Any(id => string.IsNullOrWhiteSpace(id) ||
                    id.Length > 200 || id.Any(char.IsControl)))
                return false;
            // Refuse a busy Chat or unsent draft *before* navigation,
            // so a failed handoff leaves the Games view and its notice.
            if (!ChatPage.CanAcceptGameGuideDraft()) return false;
            ShowChat();
            if (!ChatPage.TryPrefillGameGuideDraft(question, sources)) return false;
            ChatPage.RefreshGuideDocumentScopeVisual();
            return true;
        }

        private async Task SyncHistoryFromServerAsync()
        {
            int pulled = await ConversationSyncClient.Current.PullNewerAsync(CancellationToken.None).ConfigureAwait(false);
            if (pulled > 0) _dispatcher.TryEnqueue(RefreshHistory);
        }

        private void ResizeForCurrentDisplay()
        {
            IntPtr hwnd = WindowNative.GetWindowHandle(this);
            double scale = Math.Max(1.0, GetDpiForWindow(hwnd) / 96.0);
            var area = Microsoft.UI.Windowing.DisplayArea.GetFromWindowId(
                AppWindow.Id, Microsoft.UI.Windowing.DisplayAreaFallback.Primary);
            RectInt32 work = area.WorkArea;

            int width = Math.Min((int)Math.Round(1180 * scale), (int)(work.Width * 0.92));
            int height = Math.Min((int)Math.Round(820 * scale), (int)(work.Height * 0.92));
            int x = work.X + Math.Max(0, (work.Width - width) / 2);
            int y = work.Y + Math.Max(0, (work.Height - height) / 2);
            AppWindow.MoveAndResize(new RectInt32(x, y, width, height));
        }

        /// <summary>Always launch maximized. Mirrors the OverlappedPresenter pattern
        /// BubbleWindow uses (see BubbleWindow.xaml.cs), but the opposite treatment: that
        /// window is deliberately fixed-size/non-resizable, while MainWindow keeps its normal
        /// resizable/maximizable/minimizable presenter and simply starts in the Maximized
        /// state every time.</summary>
        private void MaximizeOnLaunch()
        {
            var presenter = AppWindow.Presenter as OverlappedPresenter;
            if (presenter != null) presenter.Maximize();
        }

        private void ApplyTitleBarTheme()
        {
            try
            {
                var bar = AppWindow.TitleBar;
                var bg = (RootGrid.Background as Microsoft.UI.Xaml.Media.SolidColorBrush)?.Color
                    ?? Windows.UI.Color.FromArgb(255, 7, 9, 12);
                bool dark = RootGrid.ActualTheme == ElementTheme.Dark;
                var fg = dark ? Windows.UI.Color.FromArgb(255, 230, 234, 238) : Windows.UI.Color.FromArgb(255, 26, 31, 38);
                var hover = dark ? Windows.UI.Color.FromArgb(255, 32, 41, 52) : Windows.UI.Color.FromArgb(255, 226, 230, 235);
                bar.BackgroundColor = bg; bar.ForegroundColor = fg;
                bar.InactiveBackgroundColor = bg; bar.InactiveForegroundColor = Windows.UI.Color.FromArgb(255, 128, 138, 150);
                bar.ButtonBackgroundColor = bg; bar.ButtonForegroundColor = fg;
                bar.ButtonInactiveBackgroundColor = bg; bar.ButtonInactiveForegroundColor = Windows.UI.Color.FromArgb(255, 128, 138, 150);
                bar.ButtonHoverBackgroundColor = hover; bar.ButtonHoverForegroundColor = fg;
                bar.ButtonPressedBackgroundColor = hover; bar.ButtonPressedForegroundColor = fg;
            }
            catch (Exception ex)
            {
                Log.Write("ApplyTitleBarTheme failed: " + ex.Message);
            }
        }

        private void SetWindowIcon()
        {
            try
            {
                string icon = Path.Combine(AppContext.BaseDirectory, "Assets", "parux.ico");
                if (File.Exists(icon)) AppWindow.SetIcon(icon);
            }
            catch (Exception ex)
            {
                Log.Write("SetWindowIcon failed: " + ex.Message);
            }
        }

        public void BringToFront()
        {
            try
            {
                SetForegroundWindow(WindowNative.GetWindowHandle(this));
            }
            catch (Exception ex)
            {
                Log.Write("BringToFront failed: " + ex.Message);
            }
        }

        private void OnAppWindowClosing(Microsoft.UI.Windowing.AppWindow sender,
                                        Microsoft.UI.Windowing.AppWindowClosingEventArgs args)
        {
            if (App.IsShuttingDown) return;
            args.Cancel = true;
            ChatSession.Current.Persist();
            GameLibraryPageIfCreated?.CancelExpensiveWork();
            sender.Hide();
        }

        private void OnHotkeyPressed()
        {
            _dispatcher.TryEnqueue(() =>
            {
                if (App.BubbleWin != null) App.BubbleWin.ToggleFromHotkey();
            });
        }

        private void OnOpenInMainRequested()
        {
            _dispatcher.TryEnqueue(() =>
            {
                App.ShowMainWindow();
                ShowChat();
            });
        }

        private void OnConversationChanged()
        {
            _dispatcher.TryEnqueue(RefreshHistory);
        }

        // The text went to another chat: say which one, and list it.
        private void OnRecoveryCopyKept(string title)
        {
            _dispatcher.TryEnqueue(() =>
            {
                RefreshHistory();
                ChatPageIfCreated?.ShowTransientStatus(T(
                    $"This chat changed elsewhere. Your text was saved in \"{title}\" in the chat list.",
                    $"Questa chat è cambiata altrove. Il testo è stato salvato in \"{title}\" nell'elenco delle chat."));
            });
        }

        /// <summary>A message landed, so the sidebar title/order may have moved.</summary>
        private void OnConversationTouched()
        {
            _dispatcher.TryEnqueue(RefreshHistory);
        }

        // ------------------------------------------------------------------
        // Sidebar history
        // ------------------------------------------------------------------

        public void RefreshHistory()
        {
            try
            {
                _allConversations = HistoryStore.LoadAllUsingPreload()
                    .OrderByDescending(c => c.IsFavorite)
                    .ThenByDescending(c => c.UpdatedUtc)
                    .ToList();

                // The live conversation may not be on disk yet (no messages); show it anyway.
                Conversation live = ChatSession.Current.Conversation;
                bool livePresent = false;
                foreach (Conversation c in _allConversations)
                {
                    if (c.Id == live.Id) { livePresent = true; break; }
                }
                if (!livePresent && !live.IsIncognito && live.Messages.Count > 0) _allConversations.Insert(0, live);

                string? selectedTag = (NavView.SelectedItem as NavigationViewItem)?.Tag as string;
                List<Conversation> matchingConversations = _allConversations.Where(MatchesFilter).ToList();
                List<Conversation> visibleConversations = matchingConversations
                    .Take(MaxVisibleRecentConversations)
                    .ToList();
                Conversation? previouslySelectedConversation = selectedTag == null
                    ? null
                    : matchingConversations.FirstOrDefault(c => string.Equals(c.Id, selectedTag, StringComparison.Ordinal));
                if (previouslySelectedConversation != null
                    && !visibleConversations.Any(c => string.Equals(c.Id, previouslySelectedConversation.Id, StringComparison.Ordinal)))
                {
                    // Keep the currently open older conversation selected when rebuilding the
                    // bounded recent list; the Search box remains the way to find other old chats.
                    visibleConversations.Add(previouslySelectedConversation);
                }

                NavView.MenuItems.Clear();

                NavView.MenuItems.Add(WorkspaceSectionHeader);
                // Settings and Help live in NavView.FooterMenuItems (pinned below the scrolling list).
                foreach (NavigationViewItem workspaceItem in WorkspaceNavigationItems())
                    if (!ReferenceEquals(workspaceItem, SettingsNavItem) && !ReferenceEquals(workspaceItem, HelpNavItem))
                        NavView.MenuItems.Add(workspaceItem);

                var header = new NavigationViewItemHeader { Content = T("Recent", "Recenti") };
                NavView.MenuItems.Add(header);

                int shown = 0;
                NavigationViewItem? liveConversationItem = null;
                foreach (Conversation c in visibleConversations)
                {
                    string title = string.IsNullOrWhiteSpace(c.Title) || c.Title == "New chat"
                        ? HistoryStore.DeriveTitle(c)
                        : c.Title;

                    var item = new NavigationViewItem
                    {
                        Tag = c.Id,
                        SelectsOnInvoked = true
                    };
                    item.Icon = new FontIcon { Glyph = c.IsFavorite ? "\uE734" : "\uE8BD", FontSize = 14 };
                    ToolTipService.SetToolTip(item, title);
                    item.ContextFlyout = BuildItemFlyout(c);

                    var contentGrid = new Grid
                    {
                        ColumnSpacing = 8,
                        HorizontalAlignment = HorizontalAlignment.Stretch,
                        VerticalAlignment = VerticalAlignment.Center
                    };
                    contentGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                    contentGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                    var titleBlock = new TextBlock
                    {
                        Text = title,
                        TextTrimming = TextTrimming.CharacterEllipsis,
                        VerticalAlignment = VerticalAlignment.Center
                    };
                    Grid.SetColumn(titleBlock, 0);
                    contentGrid.Children.Add(titleBlock);

                    bool isWorking = IsConversationWorking(c);
                    FrameworkElement workingBadge = BuildWorkingBadge();
                    workingBadge.Visibility = isWorking ? Visibility.Visible : Visibility.Collapsed;
                    Grid.SetColumn(workingBadge, 1);
                    contentGrid.Children.Add(workingBadge);

                    item.Content = contentGrid;
                    // The content is a Grid, so without an explicit name screen readers (and UI
                    // automation) only announce "NavigationViewItem" for every conversation.
                    AutomationProperties.SetName(item, HistoryItemAccessibleName(title, c.IsFavorite, isWorking));
                    AutomationProperties.SetAutomationId(item, "History_Conversation_Item");

                    NavView.MenuItems.Add(item);
                    if (c.Id == live.Id) liveConversationItem = item;
                    shown++;
                }

                if (shown == 0)
                {
                    // Visual only: an empty sidebar gets a real (if quiet) state
                    // rather than a blank gap under the "Recent" header.
                    var empty = new NavigationViewItem
                    {
                        Content = _searchFilter.Length > 0 ? T("No matching chats", "Nessuna chat corrispondente") : T("No chats yet", "Ancora nessuna chat"),
                        IsEnabled = false,
                        SelectsOnInvoked = false
                    };
                    empty.Icon = new FontIcon
                    {
                        Glyph = _searchFilter.Length > 0 ? "\uE721" : "\uE8BD",
                        FontSize = 14
                    };
                    NavView.MenuItems.Add(empty);
                }

                if (matchingConversations.Count > shown)
                {
                    var limitNotice = new NavigationViewItem
                    {
                        Content = T($"Showing {shown} of {matchingConversations.Count} chats. Search above to find older chats.", $"Mostrate {shown} di {matchingConversations.Count} chat. Cerca qui sopra per trovare chat più vecchie."),
                        IsEnabled = false,
                        SelectsOnInvoked = false
                    };
                    AutomationProperties.SetAutomationId(limitNotice, "History_RecentLimit_Status");
                    NavView.MenuItems.Add(limitNotice);
                }

                NavigationViewItem? previousSelection = selectedTag == null
                    ? null
                    : NavView.MenuItems.OfType<NavigationViewItem>()
                        .FirstOrDefault(item => string.Equals(item.Tag as string, selectedTag, StringComparison.Ordinal));
                NavView.SelectedItem = previousSelection ?? (liveConversationItem ?? ChatNavItem);
                ApplyModeTabVisibility();

                if (ChatNavItem != null)
                {
                    string activeTitle = live != null ? (string.IsNullOrWhiteSpace(live.Title) ? "New chat" : live.Title) : "New chat";
                    bool hasDraft = ChatDraftCoordinator.Current.HasDraft(live?.Id);
                    AutomationProperties.SetName(ChatNavItem, ChatHomeNavigationPolicy.FormatChatNavItemAccessibleName(activeTitle, hasDraft));
                }
            }
            catch (Exception ex)
            {
                Log.Write("RefreshHistory failed: " + ex.Message);
            }
        }

        private static string HistoryItemAccessibleName(string title, bool favourite, bool working) =>
            title
            + (favourite ? T(", favourite", ", preferita") : string.Empty)
            + (working ? T(", working", ", in elaborazione") : string.Empty);

        private bool IsConversationWorking(Conversation c)
        {
            if (ChatSession.Current.IsBusy && ChatSession.Current.Conversation != null && ChatSession.Current.Conversation.Id == c.Id)
                return true;

            if (c.Messages != null)
            {
                foreach (ChatMessage m in c.Messages)
                {
                    if (!string.IsNullOrWhiteSpace(m.CodeTaskId) && _runningCodeTaskIds.Contains(m.CodeTaskId))
                        return true;
                }
            }

            return false;
        }

        private static FrameworkElement BuildWorkingBadge()
        {
            var badgeBorder = new Border
            {
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(6, 2, 6, 2),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(4, 0, 0, 0)
            };

            if (Application.Current.Resources.TryGetValue("AccentFillColorDefaultBrush", out object? accentBrush) && accentBrush is Brush ab)
            {
                badgeBorder.Background = ab;
            }

            var stack = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 4,
                VerticalAlignment = VerticalAlignment.Center
            };

            var ring = new ProgressRing
            {
                Width = 10,
                Height = 10,
                IsActive = true,
                VerticalAlignment = VerticalAlignment.Center
            };
            if (Application.Current.Resources.TryGetValue("TextOnAccentFillColorPrimaryBrush", out object? onAccent) && onAccent is Brush oab)
            {
                ring.Foreground = oab;
            }
            stack.Children.Add(ring);

            var label = new TextBlock
            {
                Text = T("Active", "Attiva"),
                FontSize = 10,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center
            };
            if (Application.Current.Resources.TryGetValue("TextOnAccentFillColorPrimaryBrush", out object? textBrush) && textBrush is Brush tb)
            {
                label.Foreground = tb;
            }
            stack.Children.Add(label);

            badgeBorder.Child = stack;
            ToolTipService.SetToolTip(badgeBorder, T("This conversation is actively processing...", "Questa conversazione è in elaborazione..."));
            return badgeBorder;
        }

        private void RefreshActiveIndicators()
        {
            try
            {
                foreach (object menuItem in NavView.MenuItems)
                {
                    if (menuItem is NavigationViewItem nvi && nvi.Tag is string convId)
                    {
                        Conversation? conv = _allConversations.FirstOrDefault(c => c.Id == convId);
                        if (conv != null && nvi.Content is Grid grid && grid.Children.Count > 1)
                        {
                            bool isWorking = IsConversationWorking(conv);
                            grid.Children[1].Visibility = isWorking ? Visibility.Visible : Visibility.Collapsed;
                            // The accessible name carries the same state as the badge; without this a screen reader kept
                            // announcing "working" after the answer had arrived (seen live on 2026-12-07).
                            if (grid.Children[0] is TextBlock titleBlock)
                                AutomationProperties.SetName(nvi, HistoryItemAccessibleName(titleBlock.Text, conv.IsFavorite, isWorking));
                        }
                    }
                }
            }
            catch { }
        }

        private void OnGamingModeChangedForIndicatorTimer(object? sender, EventArgs e)
        {
            // GamingManager marshals StateChanged onto the WinUI thread.
            if (GamingManager.Current.IsActive)
                _activeIndicatorTimer?.Stop();
            else
            {
                if (_activeIndicatorTimer is { IsEnabled: false })
                    _activeIndicatorTimer.Start();
                _dispatcher.TryEnqueue(RefreshActiveIndicators);
            }
        }

        private async void OnActiveIndicatorTimerTick(object? sender, object e)
        {
            if (GamingManager.Current.IsActive) return;
            _ = CheckBackgroundWorkNotificationsAsync();
            bool anyRunning = false;
            bool hiddenAtTick = IsMainWindowHidden();   // read on the UI thread, before the first await
            try
            {
                AgentTaskListResponse list = await AgentOrchestratorClient.Current.ListAsync(CancellationToken.None).ConfigureAwait(false);
                if (GamingManager.Current.IsActive) return; // do not update UI mid-game
                var running = list.Tasks
                    .Where(t => string.Equals(t.Status, AgentTaskStatus.Running, StringComparison.OrdinalIgnoreCase)
                             || string.Equals(t.Status, "running", StringComparison.OrdinalIgnoreCase))
                    .Select(t => t.Id)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                anyRunning = running.Count > 0;

                bool changed = !_runningCodeTaskIds.SetEquals(running);
                if (changed)
                {
                    _runningCodeTaskIds.Clear();
                    foreach (string id in running) _runningCodeTaskIds.Add(id);
                    // A hidden or minimized window has nothing to repaint; it refreshes once when it is shown again.
                    if (UiPollCadence.ShouldRefreshUi(hiddenAtTick)) _dispatcher.TryEnqueue(RefreshActiveIndicators);
                }
            }
            catch { }
            finally
            {
                // Adaptive tick (UiPollCadence): the original 2 s while anything is in flight, slower when nothing is.
                bool activity = anyRunning || ChatSession.Current.IsBusy || _backgroundWorkInFlight;
                _dispatcher.TryEnqueue(() => ApplyIndicatorInterval(activity));
            }
        }

        private void ApplyIndicatorInterval(bool anyActivity)
        {
            if (_activeIndicatorTimer is null) return;
            TimeSpan next = UiPollCadence.Next(IsMainWindowHidden(), anyActivity);
            if (_activeIndicatorTimer.Interval != next) _activeIndicatorTimer.Interval = next;
        }

        private void OnWindowActivatedForIndicators(object sender, WindowActivatedEventArgs args)
        {
            if (args.WindowActivationState == WindowActivationState.Deactivated) return;
            // Shown again: repaint the badges once and go back to a prompt tick; the next tick re-evaluates the interval.
            RefreshActiveIndicators();
            if (_activeIndicatorTimer is { } t && t.Interval > UiPollCadence.Active) t.Interval = UiPollCadence.Active;
        }

        private bool MatchesFilter(Conversation c)
        {
            if (_searchFilter.Length == 0) return true;

            string title = c.Title ?? string.Empty;
            if (title.IndexOf(_searchFilter, StringComparison.OrdinalIgnoreCase) >= 0) return true;

            foreach (ChatMessage m in c.Messages)
            {
                if (m.Content != null && m.Content.IndexOf(_searchFilter, StringComparison.OrdinalIgnoreCase) >= 0)
                    return true;
            }
            return false;
        }

        private MenuFlyout BuildItemFlyout(Conversation conversation)
        {
            var flyout = new MenuFlyout();

            var rename = new MenuFlyoutItem { Text = T("Rename", "Rinomina") };
            rename.Click += async (s, e) => await RenameConversationAsync(conversation);
            flyout.Items.Add(rename);

            var favorite = new MenuFlyoutItem { Text = conversation.IsFavorite ? T("Remove from favorites", "Rimuovi dai preferiti") : T("Add to favorites", "Aggiungi ai preferiti") };
            favorite.Click += (s, e) =>
            {
                bool value = !conversation.IsFavorite;
                SaveSidebarChange(conversation.Id, saved => saved.IsFavorite = value);
                RefreshHistory();
            };
            flyout.Items.Add(favorite);

            var duplicate = new MenuFlyoutItem { Text = T("Duplicate", "Duplica") };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(duplicate, "Chat_History_Duplicate_Item");
            duplicate.Click += (s, e) => { ChatSession.Current.DuplicateConversation(conversation.Id); RefreshHistory(); };
            flyout.Items.Add(duplicate);

            var exportMarkdown = new MenuFlyoutItem { Text = T("Export as Markdown", "Esporta come Markdown") };
            exportMarkdown.Click += async (s, e) => await ExportConversationAsync(conversation, false);
            flyout.Items.Add(exportMarkdown);

            var exportJson = new MenuFlyoutItem { Text = T("Export as JSON", "Esporta come JSON") };
            exportJson.Click += async (s, e) => await ExportConversationAsync(conversation, true);
            flyout.Items.Add(exportJson);

            var delete = new MenuFlyoutItem { Text = T("Delete", "Elimina") };
            delete.Click += async (s, e) => await DeleteConversationAsync(conversation);
            flyout.Items.Add(delete);

            return flyout;
        }

        private async Task ExportConversationAsync(Conversation conversation, bool json)
        {
            try
            {
                var picker = new FileSavePicker
                {
                    SuggestedFileName = SafeFileName(conversation.Title),
                    SuggestedStartLocation = PickerLocationId.DocumentsLibrary
                };
                picker.FileTypeChoices.Add(json ? "JSON" : "Markdown", new List<string> { json ? ".json" : ".md" });
                InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));
                Windows.Storage.StorageFile file = await picker.PickSaveFileAsync();
                if (file == null) return;
                string content = json
                    ? JsonSerializer.Serialize(conversation, new JsonSerializerOptions { WriteIndented = true })
                    : ToMarkdown(conversation);
                await File.WriteAllTextAsync(file.Path, content, new UTF8Encoding(false));
            }
            catch (Exception ex)
            {
                Log.Write("Conversation export failed: " + ex.Message);
            }
        }

        private static string ToMarkdown(Conversation conversation) => ConversationMarkdown.ToMarkdown(conversation);

        private static string SafeFileName(string value) => ConversationMarkdown.SafeFileName(value);

        private async Task RenameConversationAsync(Conversation conversation)
        {
            var input = new TextBox
            {
                Text = conversation.Title ?? string.Empty,
                SelectionStart = 0,
                PlaceholderText = T("Conversation name", "Nome della conversazione")
            };

            var dialog = new ContentDialog
            {
                Title = T("Rename chat", "Rinomina la chat"),
                Content = input,
                PrimaryButtonText = T("Rename", "Rinomina"),
                CloseButtonText = T("Cancel", "Annulla"),
                DefaultButton = ContentDialogButton.Primary,
                XamlRoot = Content.XamlRoot
            };

            ContentDialogResult result = await dialog.ShowAsync();
            if (result != ContentDialogResult.Primary) return;

            string newTitle = (input.Text ?? string.Empty).Trim();
            if (newTitle.Length == 0) return;

            SaveSidebarChange(conversation.Id, saved => saved.Title = newTitle);
            RefreshHistory();
        }

        // The listed object is only a snapshot. Change the open chat when it is still current,
        // otherwise a fresh copy of the saved one, so a rename or favorite never writes old messages.
        private static void SaveSidebarChange(string id, Action<Conversation> change)
        {
            Conversation live = ChatSession.Current.Conversation;
            Conversation? target = live.Id == id && HistoryStore.IsCurrentForWrite(live) ? live : HistoryStore.Load(id);
            if (target is null) return;
            change(target);
            HistoryStore.Save(target);
        }

        private async Task DeleteConversationAsync(Conversation conversation)
        {
            var dialog = new ContentDialog
            {
                Title = T("Delete chat?", "Eliminare la chat?"),
                Content = "\"" + (conversation.Title ?? T("This chat", "Questa chat")) + T("\" will be permanently deleted. This cannot be undone.", "\" verrà eliminata definitivamente. L'operazione non può essere annullata."),
                PrimaryButtonText = T("Delete", "Elimina"),
                CloseButtonText = T("Cancel", "Annulla"),
                DefaultButton = ContentDialogButton.Close,
                XamlRoot = Content.XamlRoot
            };

            ContentDialogResult result = await dialog.ShowAsync();
            if (result != ContentDialogResult.Primary) return;

            // Leave the open conversation first: NewConversation persists the one being replaced,
            // so deleting before leaving would write the deleted chat straight back to history.
            if (ChatSession.Current.Conversation.Id == conversation.Id)
            {
                ChatSession.Current.NewConversation();
            }
            HistoryStore.Delete(conversation.Id);
            RefreshHistory();
        }

        // ------------------------------------------------------------------
        // Navigation
        // ------------------------------------------------------------------

        private void NavView_ItemInvoked(NavigationView sender, NavigationViewItemInvokedEventArgs args)
        {
            NavigationViewItemBase container = args.InvokedItemContainer;
            if (container == null) return;

            string? tag = container.Tag as string;
            if (tag == null) return;

            if (TryNavigateWorkspace(tag))
            {
                return;
            }

            if (ChatSession.Current.OpenConversation(tag))
            {
                ShowChat();
            }
        }

        /// <summary>
        /// True while the first-run welcome/setup screen is on screen. Tray actions, keyboard shortcuts and the command
        /// palette must not open other workspaces over it: the guided setup is the only door until it is completed.
        /// (The Model Hub hand-off hides the setup screen first, so its own navigation is unaffected.)
        /// </summary>
        internal bool FirstRunSetupScreenOpen =>
            !SettingsStore.Current.Data.OnboardingCompleted
            && OnboardingPageIfCreated is { Visibility: Visibility.Visible };

        public void ShowChat()
        {
            if (FirstRunSetupScreenOpen) return;
            // Gaming-only setup must not expose Chat through tray/deep links even
            // though Chat is the ordinary startup page for the full product.
            if (SettingsStore.Current.Data.OnboardingCompleted
                && !IsWorkspaceAllowedForSetup(ChatHomeNavigationPolicy.ChatWorkspaceTag))
            {
                ShowGamesHome();
                return;
            }
            SyncModeTabToWorkspace(gaming: false);
            SetNavPaneVisible(true);
            if (NavView.SelectedItem is NavigationViewItem selectedItem
                && selectedItem.Tag is string selectedTag
                && selectedTag.StartsWith("__", StringComparison.Ordinal)
                && !string.Equals(selectedTag, ChatHomeNavigationPolicy.ChatWorkspaceTag, StringComparison.Ordinal))
            {
                NavView.SelectedItem = ChatNavItem;
            }
            else if (NavView.SelectedItem == null)
            {
                NavView.SelectedItem = ChatNavItem;
            }
            HideAllWorkspacePages();
            ChatPage.Visibility = Visibility.Visible;
            if (SettingsPageIfCreated is { } settingsPage) settingsPage.Visibility = Visibility.Collapsed;
            if (OnboardingPageIfCreated is { } onboardingPage) onboardingPage.Visibility = Visibility.Collapsed;
            // Quick Chat is a separate always-on-top window. It is useful over other apps,
            // but must not sit over the main shell when returning from Settings.
            App.BubbleWin?.ApplyVisibilityMode();
            ChatPage.OnWorkspaceActivated();
            PlayPageEntrance(ChatPage);
        }

        private InfoBar? _settingsErrorBanner;

        public void ShowSettings()
        {
            if (FirstRunSetupScreenOpen) return;
            PaRuX.Views.SettingsView settingsPage;
            try
            {
                settingsPage = SettingsPage;
            }
            catch (Exception ex)
            {
                Log.Write("Settings page could not be created: " + ex.GetType().Name + ": " + ex.Message + "\n" + ex);
                ShowSettingsErrorBanner(ex);
                return;
            }
            if (_settingsErrorBanner != null) _settingsErrorBanner.IsOpen = false;
            SetNavPaneVisible(true);
            SelectWorkspaceNavigationItem(SettingsNavItem);
            // Workspace pages are siblings in the shell Grid, not a Frame. Hide the previous
            // workspace before the Settings entrance animation starts; otherwise both visual
            // trees paint during the animation and Model Hub text/cards bleed through Settings.
            HideAllWorkspacePages();
            if (ChatPageIfCreated is { } chatPage) chatPage.Visibility = Visibility.Collapsed;
            settingsPage.Visibility = Visibility.Visible;
            if (OnboardingPageIfCreated is { } onboardingPage) onboardingPage.Visibility = Visibility.Collapsed;
            // Settings is part of the main shell; hiding the always-on-top bubble prevents
            // its separate HWND from being composited over the category rail/content area.
            App.BubbleWin?.HideBubble();
            try
            {
                settingsPage.OnShown();
            }
            catch (Exception ex)
            {
                Log.Write("Settings page failed while opening: " + ex.GetType().Name + ": " + ex.Message + "\n" + ex);
                ShowSettingsErrorBanner(ex);
            }
            PlayPageEntrance(settingsPage);
        }

        private void ShowSettingsErrorBanner(Exception ex)
        {
            if (OnboardingReturnBanner?.Parent is not Panel bannerHost) return;
            if (_settingsErrorBanner == null)
            {
                _settingsErrorBanner = new InfoBar
                {
                    Severity = InfoBarSeverity.Error,
                    IsClosable = true,
                    Title = T("Settings could not be opened", "Impossibile aprire le impostazioni"),
                };
                AutomationProperties.SetAutomationId(_settingsErrorBanner, "MainWindow_SettingsError_Banner");
                bannerHost.Children.Add(_settingsErrorBanner);
            }
            _settingsErrorBanner.Message = T(
                "Details were written to the PaRuX log: ",
                "I dettagli sono stati scritti nel log di PaRuX: ") + ex.Message;
            _settingsErrorBanner.IsOpen = true;
        }

        /// <summary>First run only - see the OnboardingPage.Completed wiring in
        /// CreateOnboardingPage. Hides the nav pane too, so Settings/history aren't reachable as a
        /// side door around the guided folder-confirmation step.</summary>
        public void ShowOnboarding(bool returningFromModelHub = true)
        {
            if (OnboardingReturnBanner != null) OnboardingReturnBanner.IsOpen = false;
            NavView.IsBackButtonVisible = NavigationViewBackButtonVisible.Collapsed;
            SetNavPaneVisible(false);
            if (ChatPageIfCreated is { } chatPage) chatPage.Visibility = Visibility.Collapsed;
            if (SettingsPageIfCreated is { } settingsPage) settingsPage.Visibility = Visibility.Collapsed;
            HideAllWorkspacePages();
            OnboardingPage.Visibility = Visibility.Visible;
            OnboardingPage.OnReturnedFromModelHub(expandManualSetup: returningFromModelHub);
            PlayPageEntrance(OnboardingPage);
        }

        private void OnOnboardingCompleted()
        {
            _onboardingHandoffActive = false;
            if (OnboardingReturnBanner != null) OnboardingReturnBanner.IsOpen = false;
            NavView.IsBackButtonVisible = NavigationViewBackButtonVisible.Collapsed;
            SetNavPaneVisible(true);
            ShowChat();
            // The setup profile now determines the actual workspace inventory and landing page.
            ApplySetupProfile();
            // The onboarding page is collapsed only inside ShowChat, after the pane became visible: re-evaluate now.
            UpdateContentStudioModeControlsVisibility(NavView.IsPaneOpen);
            // Queued rather than called inline: the tour points at sidebar controls, and they need
            // to be laid out on screen before a TeachingTip can position itself against them.
            GuidedTourDecision decision = GuidedTourTriggerPolicy.EvaluateGetStarted(
                SettingsStore.Current.Data.GuidedTourCompleted);
            // The tour is about the AI workspaces; it is not shown to a Gaming-only setup.
            if (decision.ShouldStart && CurrentSetupPlan.ShowAiWorkspaces)
            {
                _dispatcher.TryEnqueue(MaybeStartGuidedTour);
            }
        }

        /// <summary>
        /// Visual only. A 180 ms fade plus a 6 px rise when the content area swaps
        /// pages, because NavigationView's content host is not a Frame and so has
        /// no built-in transition. Always ends with the page fully opaque, even if
        /// the Storyboard cannot run.
        /// </summary>
        private static void PlayPageEntrance(FrameworkElement page)
        {
            if (page == null) return;

            // Before the shell is loaded there is nothing to transition into.
            if (!page.IsLoaded)
            {
                page.Opacity = 1;
                return;
            }

            try
            {
                var translate = new TranslateTransform { Y = 6 };
                page.RenderTransform = translate;
                page.Opacity = 0;

                var board = new Storyboard();

                var fade = new DoubleAnimation
                {
                    From = 0,
                    To = 1,
                    Duration = new Duration(TimeSpan.FromMilliseconds(180)),
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
                };
                Storyboard.SetTarget(fade, page);
                Storyboard.SetTargetProperty(fade, "Opacity");
                board.Children.Add(fade);

                var rise = new DoubleAnimation
                {
                    From = 6,
                    To = 0,
                    Duration = new Duration(TimeSpan.FromMilliseconds(200)),
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
                };
                Storyboard.SetTarget(rise, translate);
                Storyboard.SetTargetProperty(rise, "Y");
                board.Children.Add(rise);

                board.Completed += (s, e) =>
                {
                    page.Opacity = 1;
                    page.RenderTransform = null;
                };

                board.Begin();
            }
            catch (Exception ex)
            {
                Log.Write("Page transition failed: " + ex.Message);
                page.Opacity = 1;
                page.RenderTransform = null;
            }
        }

        private void NewChat_Click(object sender, RoutedEventArgs e)
        {
            if (!CurrentSetupPlan.ShowAiWorkspaces) return;
            ChatSession.Current.NewConversation();
            // A brand-new empty chat has no history item to select. Select the Chat home item.
            NavView.SelectedItem = ChatNavItem;
            ShowChat();
        }

        private void NewIncognitoChat_Click(object sender, RoutedEventArgs e)
        {
            if (!CurrentSetupPlan.ShowAiWorkspaces) return;
            // This button doubles as a toggle: pressed once it opens a fresh incognito
            // conversation; pressed again while already inside one it should leave incognito
            // mode rather than just replace it with yet another incognito conversation.
            if (ChatSession.Current.Conversation != null && ChatSession.Current.Conversation.IsIncognito)
                ChatSession.Current.NewConversation();
            else
                ChatSession.Current.NewIncognitoConversation();
            NavView.SelectedItem = null;
            ShowChat();
        }

        private void SearchBox_TextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
        {
            if (args.Reason != AutoSuggestionBoxTextChangeReason.UserInput) return;
            _searchFilter = (sender.Text ?? string.Empty).Trim();
            RefreshHistory();
        }

        // ------------------------------------------------------------------
        // Tray
        // ------------------------------------------------------------------

        private static void TrayQuickChat()
        {
            if (App.BubbleWin != null) App.BubbleWin.ShowExpanded();
        }

        /// <summary>The collapsed pill itself has no close affordance (by design - it has no
        /// title bar or system buttons), so this tray item is the one guaranteed way to dismiss
        /// it without changing the Settings > Bubble mode or quitting the whole app.</summary>
        private static void TrayHideBubble()
        {
            App.BubbleWin?.HideBubble();
        }

        private void TraySettings()
        {
            App.ShowMainWindow();
            ShowSettings();
        }

        /// <summary>
        /// Real gap this closes: the bubble's own "Job done" pill text (see
        /// BubbleWindow.OnSessionStateChanged) only helps if the bubble happens to be visible
        /// and collapsed on screen right when a long image/video job finishes - useless the
        /// moment the user has alt-tabbed to another app, or set Bubble mode to Disabled/HotkeyOnly
        /// so the bubble is not shown at all. A tray balloon (H.NotifyIcon.WinUI, already wired up
        /// for the context menu above) is a real OS-level notification: it shows and lands in
        /// Action Center regardless of which app has focus or whether the bubble/main window are
        /// even visible. Fires off ChatSession's existing IsBusy/StateChanged pattern - the same
        /// signal BubbleWindow already watches - so no new plumbing is needed in ChatSession or
        /// MediaJobClient. RaiseState() can run its continuation off the UI thread (the media job
        /// awaits use ConfigureAwait(false)), so this only decides here and marshals the actual
        /// notification/UI touch via _dispatcher.
        /// </summary>
        private bool _wasBusyForGuidedTour;
        private bool _hasObservedSuccessfulAnswer;

        /// <summary>
        /// Starts the guided tour after the first successful chat answer if not already seen or skipped.
        /// </summary>
        private void OnSessionStateChangedForGuidedTour()
        {
            bool busy = ChatSession.Current.IsBusy;
            bool justFinished = _wasBusyForGuidedTour && !busy;
            _wasBusyForGuidedTour = busy;
            if (!justFinished) return;

            ChatMessage? last = ChatSession.Current.Conversation?.Messages
                .LastOrDefault(m => m.Role == "assistant");

            if (last == null) return;

            GuidedTourDecision decision = GuidedTourTriggerPolicy.EvaluateFirstAnswer(
                SettingsStore.Current.Data.GuidedTourCompleted,
                _hasObservedSuccessfulAnswer,
                last.Role,
                last.Content,
                last.IsError,
                last.IsStreaming);

            if (decision.ShouldStart)
            {
                _hasObservedSuccessfulAnswer = true;
                _dispatcher.TryEnqueue(MaybeStartGuidedTour);
            }
            else if (!last.IsError && !string.IsNullOrWhiteSpace(last.Content))
            {
                _hasObservedSuccessfulAnswer = true;
            }
        }

        private bool IsMainWindowHidden()
        {
            try
            {
                if (AppWindow == null) return true;
                if (!AppWindow.IsVisible) return true;
                if (AppWindow.Presenter is OverlappedPresenter overlapped
                    && overlapped.State == OverlappedPresenterState.Minimized)
                {
                    return true;
                }
                return false;
            }
            catch
            {
                return false;
            }
        }

        private BackgroundNotificationPreferences GetNotificationPreferences()
        {
            AppSettings s = SettingsStore.Current.Data;
            return new BackgroundNotificationPreferences(
                NotifyOnGeneration: s.NotifyOnGeneration,
                NotifyOnDownloads: s.NotifyOnDownloads,
                NotifyOnInstalls: s.NotifyOnInstalls);
        }

        private void RaiseBackgroundNotification(BackgroundWorkItem item)
        {
            if (_trayDisposed) return;

            _pendingNotificationOpenAction = item.OpenTarget switch
            {
                BackgroundWorkOpenTarget.Chat => () =>
                {
                    App.ShowMainWindow();
                    ShowChat();
                },
                BackgroundWorkOpenTarget.ModelHub => () =>
                {
                    App.ShowMainWindow();
                    ShowStudioWorkspace(StudioWorkspace.ModelHub);
                    ModelHubPage.OnShown();
                },
                BackgroundWorkOpenTarget.RuntimeManager => () =>
                {
                    App.ShowMainWindow();
                    ShowStudioWorkspace(StudioWorkspace.Runtime);
                    NotifyLazyPageShown(StudioWorkspace.Runtime);
                },
                _ => () => App.ShowMainWindow()
            };

            NotificationIcon icon = item.Outcome == BackgroundWorkOutcome.Failed
                ? NotificationIcon.Error
                : NotificationIcon.Info;

            try
            {
                TrayIcon.ShowNotification(item.Title, item.Message, icon);
            }
            catch (Exception ex)
            {
                Log.Write("Background work notification failed: " + ex.Message);
            }
        }

        private void ExecuteNotificationOrOpenMainWindow()
        {
            Action? action = _pendingNotificationOpenAction;
            _pendingNotificationOpenAction = null;
            if (action != null)
            {
                action();
            }
            else
            {
                App.ShowMainWindow();
            }
        }

        private async Task CheckBackgroundWorkNotificationsAsync()
        {
            if (_trayDisposed) return;
            bool downloadsInFlight = false, installsInFlight = false;
            try
            {
                bool isHidden = IsMainWindowHidden();
                BackgroundNotificationPreferences prefs = GetNotificationPreferences();

                if (prefs.NotifyOnDownloads)
                {
                    List<ModelDownloadStatus> downloads = await ModelDownloadClient.Current
                        .ListDownloadsAsync(CancellationToken.None).ConfigureAwait(false);
                    downloadsInFlight = downloads.Any(d => UiPollCadence.DownloadInFlight(d.Status));
                    IReadOnlyList<BackgroundNotificationDecision> downloadDecisions =
                        _backgroundWorkTracker.EvaluateDownloads(downloads, isHidden, prefs);

                    foreach (BackgroundNotificationDecision d in downloadDecisions)
                    {
                        if (d.ShouldNotify && d.Item != null)
                        {
                            _dispatcher.TryEnqueue(() => RaiseBackgroundNotification(d.Item));
                        }
                    }
                }

                if (prefs.NotifyOnInstalls)
                {
                    List<RuntimeInstallStatus> installs = await RuntimeManagerClient.Current
                        .ListInstallsAsync(CancellationToken.None).ConfigureAwait(false);
                    installsInFlight = installs.Any(i => UiPollCadence.InstallInFlight(i.Stage));
                    IReadOnlyList<BackgroundNotificationDecision> installDecisions =
                        _backgroundWorkTracker.EvaluateInstalls(installs, isHidden, prefs);

                    foreach (BackgroundNotificationDecision d in installDecisions)
                    {
                        if (d.ShouldNotify && d.Item != null)
                        {
                            _dispatcher.TryEnqueue(() => RaiseBackgroundNotification(d.Item));
                        }
                    }
                }
            }
            catch
            {
                // Core offline, starting up or quiescence: ignore poll errors
            }
            _backgroundWorkInFlight = downloadsInFlight || installsInFlight;
        }

        private void OnSessionStateChangedForTrayNotification()
        {
            bool busy = ChatSession.Current.IsBusy;
            bool justFinished = _wasBusyForTrayNotification && !busy;
            _wasBusyForTrayNotification = busy;
            if (!justFinished) return;

            RouteKind route = ChatSession.Current.LastRoute;
            if (route != RouteKind.Image && route != RouteKind.ImageEdit && route != RouteKind.Video) return;

            ChatMessage? last = ChatSession.Current.Conversation?.Messages
                .LastOrDefault(m => m.Role == "assistant");
            if (last == null) return;

            bool isHidden = IsMainWindowHidden();
            BackgroundNotificationPreferences prefs = GetNotificationPreferences();
            BackgroundNotificationDecision decision = _backgroundWorkTracker.EvaluateGeneration(
                route, last, isHidden, prefs);

            if (decision.ShouldNotify && decision.Item != null)
            {
                _dispatcher.TryEnqueue(() => RaiseBackgroundNotification(decision.Item));
            }
        }


        private void RunAiAction(string action)
        {
            _ = Task.Run(async () =>
            {
                LocalAiController.ActionResult result =
                    await LocalAiController.Current.RunActionAsync(action, CancellationToken.None);

                _dispatcher.TryEnqueue(() =>
                {
                    ChatPage.ShowTransientStatus(result.Success
                        ? "AI " + action + ": " + result.Message.Trim()
                        : LocalAiController.FriendlyScriptError(result));
                });
            });
        }

        public void DisposeTray()
        {
            if (_trayDisposed) return;
            _trayDisposed = true;
            GamingManager.Current.StateChanged -= OnGamingModeChangedForIndicatorTimer;
            _activeIndicatorTimer?.Stop();
            try
            {
                TrayIcon.Dispose();
            }
            catch (Exception ex)
            {
                Log.Write("Tray dispose failed: " + ex.Message);
            }
        }
    }
}
