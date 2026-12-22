using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using PaRuX.Contracts;
using PaRuX.Models;
using PaRuX.Services;

namespace PaRuX.Views
{
    /// <summary>
    /// Native durable PaRuX coding task surface. Review and integration are separate trust decisions:
    /// autonomous work stays in isolated single- or multi-repository worktrees; applying reviewed
    /// changes to original repositories requires an explicit button plus confirmation dialog and
    /// never commits/pushes automatically. Durable user questions use the same task checkpoint and
    /// may be answered here without turning the chat transcript into an execution-state database.
    /// </summary>
    public sealed partial class ChatView
    {
        private bool _nativeCodingHandoffUpgradeInitialized;
#if DEBUG
        private bool _completedCodingTaskUiTestFixtureSeeded;
#endif
        /// <summary>Stable UI-automation identity for the coding-task card (localized text is not a test API).</summary>
        private static T AutoId<T>(T element, string id) where T : FrameworkElement
        {
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(element, id);
            return element;
        }

        private static string T(string en, string it) =>
            System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "it" ? it : en;

        private static string LocalizeCodingVerificationBadge(CodingVerificationPresentation verification) =>
            verification.Badge switch
            {
                CodingVerificationPresentation.VerifiedBadge => T(verification.Badge, "Completato e verificato"),
                CodingVerificationPresentation.UnverifiedBadge => T(verification.Badge, "Completato, non verificato"),
                CodingVerificationPresentation.FailedBadge => T(verification.Badge, "Verifica non riuscita"),
                _ => T(verification.Badge, "Completato, verifica non confermata")
            };

        private static string LocalizeCodingReviewChangeKind(string kind) => kind switch
        {
            "Lines inserted" => T(kind, "Righe aggiunte"),
            "Lines removed" => T(kind, "Righe rimosse"),
            "Modified" => T(kind, "Modificato"),
            "Added" => T(kind, "Aggiunto"),
            "Deleted" => T(kind, "Eliminato"),
            "Renamed" => T(kind, "Rinominato"),
            "Binary" => T(kind, "Binario"),
            _ => T("Changed", "Variato")
        };

        private static string LocalizeCodingReviewStatus(CodingTaskReviewModel review) =>
            T(review.FormatReviewStatus(),
                review.TotalFiles == 0 ? "Nessuna modifica da rivedere."
                : review.AllAccepted ? $"File accettati: tutti ({review.TotalFiles})."
                : review.NoneAccepted ? $"File rifiutati: tutti ({review.TotalFiles}). Seleziona almeno un file per applicare le modifiche."
                : $"File accettati: {review.AcceptedCount} di {review.TotalFiles} (rifiutati: {review.RejectedCount}).");

        private static string LocalizeCodingStageFallback(string status) =>
            status.ToLowerInvariant() switch
            {
                "queued" => T("Queued", "In coda"),
                "completed" => T("Completed", "Completato"),
                "failed" => T("Failed", "Non riuscito"),
                "blocked" => T("Blocked", "Bloccato"),
                "cancelled" => T("Cancelled", "Annullato"),
                "running" => T("Running", "In esecuzione"),
                _ => T("Unknown status", "Stato sconosciuto")
            };

        private static void SetCodingActionHelp(FrameworkElement element, string help)
        {
            ToolTipService.SetToolTip(element, help);
            AutomationProperties.SetHelpText(element, help);
        }

        private readonly Dictionary<ChatMessage, Border> _codingTaskCards = new();
        private readonly Dictionary<string, CancellationTokenSource> _activeCodingMonitors = new(StringComparer.Ordinal);
        private readonly HashSet<ChatMessage> _autoLaunchingCodingTasks = new();
        private readonly Dictionary<ChatMessage, CodingTaskReviewModel> _codingTaskReviewModels = new();

#if DEBUG
        private void SeedCompletedCodingTaskUiTestFixture()
        {
            string? fixture = Environment.GetEnvironmentVariable("PARUX_UI_TEST_CODING_TASK_CARD");
            if (_completedCodingTaskUiTestFixtureSeeded
                || !string.Equals(Environment.GetEnvironmentVariable("PARUX_UI_TESTS"), "1", StringComparison.Ordinal)
                || (fixture != "completed" && fixture != "completed-apply"))
                return;

            _completedCodingTaskUiTestFixtureSeeded = true;
            ChatSession.Current.Conversation.Messages.Add(new ChatMessage
            {
                Role = "assistant",
                Content = "Completed coding task UI fixture",
                ActionKind = "code-handoff",
                CodeTaskId = "ui-test-completed-coding-task"
            });
        }

        private static AgentTaskDto? GetCompletedCodingTaskUiTestFixture(ChatMessage message)
        {
            string? fixture = Environment.GetEnvironmentVariable("PARUX_UI_TEST_CODING_TASK_CARD");
            if (!string.Equals(Environment.GetEnvironmentVariable("PARUX_UI_TESTS"), "1", StringComparison.Ordinal)
                || (fixture != "completed" && fixture != "completed-apply")
                || !string.Equals(message.CodeTaskId, "ui-test-completed-coding-task", StringComparison.Ordinal))
                return null;

            DateTime now = DateTime.UtcNow;
            return new AgentTaskDto
            {
                Id = message.CodeTaskId!,
                Goal = "Isolated FlaUI coding-task card fixture",
                Role = "coding",
                Status = AgentTaskStatus.Completed,
                Stage = "verified",
                ProgressPercent = 100,
                VerificationStatus = Environment.GetEnvironmentVariable("PARUX_UI_TEST_CODING_VERIFICATION") is { Length: > 0 } overrideStatus ? overrideStatus : "pass",
                ResultJson = "{\"goalReported\":true,\"verifiedByCommand\":true,\"verificationPending\":false,\"browserPostconditionPending\":false,\"checkpointSessionId\":\"ui-test-completed-coding-task\",\"verifiedWorkspaceFingerprint\":\"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa\"}",
                CreatedUtc = now,
                UpdatedUtc = now
            };
        }
#endif
        // RebuildMessages() (main renderer, ChatView.xaml.cs OnConversationChanged) and
        // UpgradeAllNativeCodingHandoffs() are both enqueued off the same ConversationChanged/
        // MessageAdded events, but the main renderer's own dispatcher work can still be mid-flight
        // (or not yet queued) when ours runs, so _visuals has no entry yet for a brand-new or
        // just-switched-to conversation. Confirmed live: a real /code message reproducibly got
        // "hasVisuals=false" on first attempt and, with no retry, the coding-task card (and the
        // whole autonomous run) never appeared - the chat was left showing only the static intro
        // line forever. Bounded retry closes that race without guessing at the renderer's internal
        // batching; it self-cancels once a message's card is built or after a generous cap.
        private const int MaxVisualsWaitAttempts = 40;
        private readonly Dictionary<ChatMessage, int> _pendingVisualsWaitAttempts = new();

        private void InitializeNativeCodingHandoffUpgrade()
        {
            if (_nativeCodingHandoffUpgradeInitialized) return;
            _nativeCodingHandoffUpgradeInitialized = true;
            ChatSession.Current.MessageAdded += OnNativeCodingMessageAdded;
            ChatSession.Current.ConversationChanged += OnNativeCodingConversationChanged;
            _dispatcher.TryEnqueue(UpgradeAllNativeCodingHandoffs);
        }

        private void OnNativeCodingMessageAdded(ChatMessage message) =>
            _dispatcher.TryEnqueue(() => UpgradeNativeCodingHandoff(message));

        private void OnNativeCodingConversationChanged() =>
            _dispatcher.TryEnqueue(UpgradeAllNativeCodingHandoffs);

        private void UpgradeAllNativeCodingHandoffs()
        {
            foreach (ChatMessage message in ChatSession.Current.Conversation.Messages)
                UpgradeNativeCodingHandoff(message);
        }

        private void UpgradeNativeCodingHandoff(ChatMessage message)
        {
            if (!string.Equals(message.ActionKind, "code-handoff", StringComparison.Ordinal)) return;
            if (!_visuals.TryGetValue(message, out MessageVisuals? visuals)
                || visuals.Actions is not StackPanel actions
                || actions.Parent is not StackPanel column)
            {
                // Visuals for this message aren't built yet - wait for the main renderer instead of
                // giving up permanently. Each retry is a fresh dispatcher hop, so it costs nothing
                // while idle and naturally yields to whatever render work is still queued ahead of it.
                int attempts = _pendingVisualsWaitAttempts.TryGetValue(message, out int n) ? n : 0;
                if (attempts >= MaxVisualsWaitAttempts)
                {
                    Log.Write("Coding handoff card gave up waiting for message visuals after "
                        + MaxVisualsWaitAttempts + " attempts; the message stayed a plain bubble.");
                    _pendingVisualsWaitAttempts.Remove(message);
                    return;
                }
                _pendingVisualsWaitAttempts[message] = attempts + 1;
                _dispatcher.TryEnqueue(() => UpgradeNativeCodingHandoff(message));
                return;
            }
            _pendingVisualsWaitAttempts.Remove(message);

            actions.Visibility = Visibility.Collapsed;

            if (!_codingTaskCards.TryGetValue(message, out Border? card) || card.Parent == null)
            {
                card = BuildCodingTaskCard(message);
                _codingTaskCards[message] = card;
                int actionIndex = column.Children.IndexOf(actions);
                if (actionIndex >= 0)
                    column.Children.Insert(actionIndex, card);
                else
                    column.Children.Add(card);
            }

#if DEBUG
            AgentTaskDto? uiTestTask = GetCompletedCodingTaskUiTestFixture(message);
            RefreshCodingTaskCardUi(message, card, uiTestTask,
                diffStat: uiTestTask == null ? null : "3 files changed");

            // The UI fixture is compiled only into Debug builds. Release always uses Core task state.
            if (uiTestTask != null) return;
#else
            RefreshCodingTaskCardUi(message, card);
#endif

            if (string.IsNullOrWhiteSpace(message.CodeTaskId))
            {
                string? existingRoot = ResolvePreferredCodingRoot();

                if (!string.IsNullOrWhiteSpace(existingRoot) && Directory.Exists(existingRoot))
                {
                    if (_autoLaunchingCodingTasks.Add(message))
                    {
                        _ = AutoLaunchCodingTaskAsync(message, card);
                    }
                }
            }
            else
            {
                StartCodingTaskMonitoring(message, card);
            }
        }

        private Border BuildCodingTaskCard(ChatMessage message)
        {
            var card = new Border
            {
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(14),
                Margin = new Thickness(0, 8, 0, 8),
                BorderThickness = new Thickness(1),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                MaxWidth = 720
            };

            if (Application.Current.Resources.TryGetValue("CardBackgroundFillColorDefaultBrush", out object? bgBrush) && bgBrush is Brush bg)
                card.Background = bg;
            if (Application.Current.Resources.TryGetValue("CardStrokeColorDefaultBrush", out object? strokeBrush) && strokeBrush is Brush stroke)
                card.BorderBrush = stroke;

            var panel = new StackPanel { Spacing = 10 };
            card.Child = panel;

            return card;
        }

        private void RefreshCodingTaskCardUi(
            ChatMessage message,
            Border card,
            AgentTaskDto? task = null,
            AgentTaskLogListResponse? logs = null,
            AgentUserQuestionStateDto? userQuestion = null,
            string? diffStat = null,
            string? observedDiffWorkspace = null, WorkflowQueueIdentity? reviewedTaskPeer = null)
        {
            if (card.Child is not StackPanel panel) return;
            panel.Children.Clear();

            string currentRoot = !string.IsNullOrWhiteSpace(message.CodeWorkspacePath)
                ? message.CodeWorkspacePath
                : ResolvePreferredCodingRoot() ?? string.Empty;

            bool isSandbox = CodingTaskSandboxWorkspacePolicy.IsDefaultSandboxWorkspace(currentRoot);
            string folderName = CodingTaskSandboxWorkspacePolicy.GetWorkspaceDisplayName(currentRoot);



            bool hasTask = !string.IsNullOrWhiteSpace(message.CodeTaskId);
            string statusStr = task?.Status ?? (hasTask ? "running" : "not-started");

            // 1. Header row
            var headerGrid = new Grid { HorizontalAlignment = HorizontalAlignment.Stretch };
            headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var titlePanel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
            titlePanel.Children.Add(new FontIcon { Glyph = "\uE943", FontSize = 18 });
            var titleStack = new StackPanel { Spacing = 1 };
            titleStack.Children.Add(new TextBlock
            {
                Text = folderName,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                FontSize = 14
            });
            string taskDisplay = !string.IsNullOrWhiteSpace(message.CodeTaskId)
                ? (T("Task ", "Attività ") + message.CodeTaskId[..Math.Min(8, message.CodeTaskId.Length)])
                : "PaRuX Coding Agent";
            titleStack.Children.Add(AutoId(new TextBlock
            {
                Text = taskDisplay,
                FontSize = 11,
                Opacity = 0.65
            }, "Chat_CodingTask_Id_Text"));
            if (isSandbox)
            {
                var bindButton = AutoId(new HyperlinkButton
                {
                    Content = T("Bind repository…", "Collega repository…"),
                    FontSize = 11,
                    Padding = new Thickness(0, 2, 0, 0)
                }, "Chat_CodingTask_BindRepository_Button");
                bindButton.Click += async (_, _) => await PickCodeFolderAndBindAsync(message, card);
                titleStack.Children.Add(bindButton);
            }
            titlePanel.Children.Add(titleStack);
            Grid.SetColumn(titlePanel, 0);
            headerGrid.Children.Add(titlePanel);

            var badge = new Border
            {
                CornerRadius = new CornerRadius(12),
                Padding = new Thickness(10, 3, 10, 3),
                VerticalAlignment = VerticalAlignment.Center
            };
            var badgeText = AutoId(new TextBlock { FontSize = 12, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold },
                "Chat_CodingTask_Status_Text");
            badge.Child = badgeText;

            if (!hasTask)
            {
                badgeText.Text = string.IsNullOrWhiteSpace(currentRoot) ? T("Waiting for folder", "In attesa della cartella") : T("Starting...", "Avvio in corso...");
                if (Application.Current.Resources.TryGetValue("SubtleFillColorSecondaryBrush", out object? b) && b is Brush bb)
                    badge.Background = bb;
            }
            else if (string.Equals(statusStr, AgentTaskStatus.Completed, StringComparison.OrdinalIgnoreCase))
            {
                // "Verified" is claimed only when Core recorded a pass backed by executed checks AND the
                // task result carries the complete, admissible verification receipt. Anything less is
                // shown as unverified/unapproved, never as verified.
                CodingVerificationPresentation verification = CodingVerificationPresentation.For(task?.VerificationStatus);
                bool isAccepted = verification.IsVerified && CodingTaskApplyAdmissionPolicy.CanApply(task, message.CodeTaskId);
                badgeText.Text = verification.IsVerified && !isAccepted
                    ? T("Completed · evidence not approved", "Completato · prove non approvate")
                    : LocalizeCodingVerificationBadge(verification);
                string brush = isAccepted ? "SystemFillColorSuccessBackgroundBrush" : "SystemFillColorCautionBackgroundBrush";
                if (Application.Current.Resources.TryGetValue(brush, out object? b) && b is Brush bb)
                    badge.Background = bb;
            }
            else if (AgentRunWaitPolicy.IsPausedForUserAnswer(statusStr, task?.Stage))
            {
                badgeText.Text = T("Waiting for answer", "In attesa di risposta");
                if (Application.Current.Resources.TryGetValue("SystemFillColorCautionBackgroundBrush", out object? b) && b is Brush bb)
                    badge.Background = bb;
            }
            else if (string.Equals(statusStr, AgentTaskStatus.Failed, StringComparison.OrdinalIgnoreCase)
                || string.Equals(statusStr, AgentTaskStatus.Blocked, StringComparison.OrdinalIgnoreCase))
            {
                badgeText.Text = T("Failed", "Non riuscito");
                if (Application.Current.Resources.TryGetValue("SystemFillColorCriticalBackgroundBrush", out object? b) && b is Brush bb)
                    badge.Background = bb;
            }
            else if (string.Equals(statusStr, AgentTaskStatus.Cancelled, StringComparison.OrdinalIgnoreCase))
            {
                badgeText.Text = T("Cancelled", "Annullato");
                if (Application.Current.Resources.TryGetValue("SubtleFillColorSecondaryBrush", out object? b) && b is Brush bb)
                    badge.Background = bb;
            }
            else
            {
                badgeText.Text = T("Running", "In esecuzione");
                if (Application.Current.Resources.TryGetValue("SystemFillColorAttentionBackgroundBrush", out object? b) && b is Brush bb)
                    badge.Background = bb;
            }

            Grid.SetColumn(badge, 1);
            headerGrid.Children.Add(badge);
            panel.Children.Add(headerGrid);

            // 2. Body / Progress section
            if (!hasTask)
            {
                if (string.IsNullOrWhiteSpace(currentRoot))
                {
                    panel.Children.Add(new TextBlock
                    {
                        Text = T("Choose the code folder or repository PaRuX should work in so it can start the autonomous task.", "Scegli la cartella di codice o il repository in cui PaRuX deve operare per avviare l'attività autonoma."),
                        TextWrapping = TextWrapping.Wrap,
                        Opacity = 0.8
                    });

                    var pickButton = new Button
                    {
                        Content = T("Choose code folder…", "Scegli cartella di codice…"),
                        Padding = new Thickness(14, 6, 14, 6)
                    };
                    if (Application.Current.Resources.TryGetValue("AccentButtonStyle", out object? ab) && ab is Style as_)
                        pickButton.Style = as_;
                    pickButton.Click += async (_, _) => await PickCodeFolderAndLaunchAsync(message, card);
                    panel.Children.Add(pickButton);
                }
                else
                {
                    panel.Children.Add(new ProgressBar { IsIndeterminate = true, HorizontalAlignment = HorizontalAlignment.Stretch });
                    panel.Children.Add(new TextBlock
                    {
                        Text = T("Preparing the isolated workspace and starting the task…", "Preparazione dell'area di lavoro isolata e avvio dell'attività in corso…"),
                        FontSize = 12,
                        Opacity = 0.75
                    });
                }
                return;
            }

            string stage = !string.IsNullOrWhiteSpace(task?.Stage) ? task.Stage : LocalizeCodingStageFallback(statusStr);
            panel.Children.Add(AutoId(new TextBlock
            {
                Text = stage,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                FontSize = 13,
                TextWrapping = TextWrapping.Wrap
            }, "Chat_CodingTask_Stage_Text"));

            if (string.Equals(statusStr, AgentTaskStatus.Running, StringComparison.OrdinalIgnoreCase)
                || string.Equals(statusStr, "queued", StringComparison.OrdinalIgnoreCase))
            {
                panel.Children.Add(new ProgressBar
                {
                    IsIndeterminate = (task?.ProgressPercent ?? 0) <= 0,
                    Value = task?.ProgressPercent ?? 0,
                    HorizontalAlignment = HorizontalAlignment.Stretch
                });
            }
            else if (string.Equals(statusStr, AgentTaskStatus.Completed, StringComparison.OrdinalIgnoreCase))
            {
                panel.Children.Add(new ProgressBar
                {
                    IsIndeterminate = false,
                    Value = 100,
                    HorizontalAlignment = HorizontalAlignment.Stretch
                });
            }

            // 3. Live Logs / Execution Evidence Tail
            if (logs != null && logs.Logs.Count > 0)
            {
                panel.Children.Add(new TextBlock
                {
                    Text = T("Live activity · plan, actions and evidence", "Attività in tempo reale · piano, azioni e prove"),
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                    FontSize = 12
                });
                var logBox = new Border
                {
                    Padding = new Thickness(10),
                    CornerRadius = new CornerRadius(6),
                    Margin = new Thickness(0, 4, 0, 4)
                };
                if (Application.Current.Resources.TryGetValue("LayerFillColorAltBrush", out object? logBg) && logBg is Brush lbg)
                    logBox.Background = lbg;

                var logStack = new StackPanel { Spacing = 4 };
                foreach (AgentTaskLogEntryDto entry in logs.Logs.TakeLast(16))
                {
                    logStack.Children.Add(AutoId(new TextBlock
                    {
                        Text = entry.TimestampUtc.ToLocalTime().ToString("HH:mm:ss") + "  " + entry.Message,
                        FontFamily = new FontFamily("Consolas, Cascadia Code, Courier New"),
                        FontSize = 11,
                        Opacity = 0.85,
                        TextWrapping = TextWrapping.Wrap
                    }, "Chat_CodingTask_Activity_Item"));
                }
                var logScroll = new ScrollViewer
                {
                    Content = logStack,
                    MaxHeight = 280,
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                    HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
                };
                // The card is rebuilt whenever fresh task evidence arrives. A newly-created
                // ScrollViewer starts at offset zero, which made every update jump back to the
                // oldest visible line. Defer until layout has measured the content, then pin the
                // compact activity view to the newest line at the bottom.
                logScroll.Loaded += (_, _) => _dispatcher.TryEnqueue(() =>
                    logScroll.ChangeView(null, logScroll.ScrollableHeight, null, disableAnimation: true));
                logBox.Child = logScroll;
                panel.Children.Add(logBox);
                panel.Children.Add(new TextBlock
                {
                    Text = T("Shows the operating plan, commands and verifiable results. The model's private internal reasoning is not exposed.", "Mostra il piano operativo, i comandi e i risultati verificabili. Il ragionamento interno del modello non è esposto."),
                    FontSize = 10,
                    Opacity = 0.6,
                    TextWrapping = TextWrapping.Wrap
                });
            }

            // 4. Pending user question (if waiting for user input)
            if (userQuestion?.PendingQuestion != null)
            {
                AgentUserQuestionDto q = userQuestion.PendingQuestion;
                var questionCard = new Border
                {
                    Padding = new Thickness(12),
                    CornerRadius = new CornerRadius(8),
                    BorderThickness = new Thickness(1),
                    Margin = new Thickness(0, 4, 0, 4)
                };
                if (Application.Current.Resources.TryGetValue("SystemFillColorCautionBackgroundBrush", out object? qb) && qb is Brush qbg)
                    questionCard.Background = qbg;

                var qStack = new StackPanel { Spacing = 8 };
                qStack.Children.Add(new TextBlock
                {
                    Text = T("The agent needs your feedback:", "L'agente ha bisogno del tuo feedback:"),
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
                });
                qStack.Children.Add(new TextBlock { Text = q.Question, TextWrapping = TextWrapping.Wrap });

                ComboBox? optionsCombo = null;
                if (q.Options.Count > 0)
                {
                    optionsCombo = new ComboBox
                    {
                        Header = T("Select an option", "Seleziona un'opzione"),
                        HorizontalAlignment = HorizontalAlignment.Stretch
                    };
                    foreach (string opt in q.Options) optionsCombo.Items.Add(new ComboBoxItem { Content = opt, Tag = opt });
                    optionsCombo.SelectedIndex = 0;
                    qStack.Children.Add(optionsCombo);
                }

                TextBox? otherText = null;
                if (q.AllowOther)
                {
                    otherText = new TextBox
                    {
                        Header = q.Options.Count > 0 ? T("Or type another answer", "O inserisci un'altra risposta") : T("Your answer", "La tua risposta"),
                        PlaceholderText = T("Type your answer here…", "Scrivi la tua risposta qui…"),
                        AcceptsReturn = true,
                        MinHeight = 54
                    };
                    qStack.Children.Add(otherText);
                }

                var sendAnswerButton = new Button
                {
                    Content = T("Send answer", "Invia risposta"),
                    Padding = new Thickness(12, 4, 12, 4)
                };
                if (Application.Current.Resources.TryGetValue("AccentButtonStyle", out object? ab) && ab is Style as_)
                    sendAnswerButton.Style = as_;
                sendAnswerButton.Click += async (_, _) =>
                {
                    string typed = (otherText?.Text ?? string.Empty).Trim();
                    string selected = optionsCombo?.SelectedItem is ComboBoxItem selItem ? (selItem.Tag?.ToString() ?? string.Empty) : string.Empty;
                    string finalAnswer = typed.Length > 0 ? typed : selected;
                    if (string.IsNullOrWhiteSpace(finalAnswer))
                    {
                        ShowTransientStatus(T("Enter an answer before sending.", "Inserisci una risposta prima di inviare."));
                        return;
                    }

                    sendAnswerButton.IsEnabled = false;
                    try
                    {
                        await AgentOrchestratorClient.Current.AnswerUserQuestionAsync(
                            message.CodeTaskId!,
                            new AnswerAgentUserQuestionRequest { QuestionId = q.Id, Answer = finalAnswer },
                            CancellationToken.None);
                        ShowTransientStatus(T("Answer sent; the agent has resumed work.", "Risposta inviata; l'agente ha ripreso il lavoro."));
                    }
                    catch (Exception ex)
                    {
                        Log.Write("Send answer to coding task question failed: " + ex);
                        ShowTransientStatus(UserFailureRecoveryMapper.Map(ex, T("Sending the answer failed", "Invio della risposta non riuscito")).FormatStatusLine());
                        sendAnswerButton.IsEnabled = true;
                    }
                };
                AutomationProperties.SetAutomationId(sendAnswerButton, "parux-coding-answer-user");
                qStack.Children.Add(sendAnswerButton);

                questionCard.Child = qStack;
                panel.Children.Add(questionCard);
            }

            // 4b. Steer a task that is running right now: the instruction is delivered at its next step boundary.
            if ((string.Equals(statusStr, AgentTaskStatus.Running, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(statusStr, AgentTaskStatus.Verifying, StringComparison.OrdinalIgnoreCase))
                && CodingAgentSteering.IsActive(message.CodeTaskId))
            {
                string steerTaskId = message.CodeTaskId!;
                var steerBox = new TextBox
                {
                    Header = T("Add an instruction while it works", "Aggiungi un'istruzione mentre lavora"),
                    PlaceholderText = T("It is delivered at the agent's next step…", "Viene consegnata al prossimo passo dell'agente…"),
                    AcceptsReturn = true,
                    MinHeight = 54,
                    MaxLength = CodingAgentSteering.MaxCharacters
                };
                AutomationProperties.SetAutomationId(steerBox, "Chat_CodingTask_Steer_Input");
                AutomationProperties.SetName(steerBox, T("Add an instruction while it works", "Aggiungi un'istruzione mentre lavora"));

                var steerStatus = new TextBlock
                {
                    FontSize = 11,
                    Opacity = 0.85,
                    TextWrapping = TextWrapping.Wrap,
                    Visibility = Visibility.Collapsed
                };
                AutomationProperties.SetAutomationId(steerStatus, "Chat_CodingTask_Steer_Status");

                var steerButton = new Button { Content = T("Send instruction", "Invia istruzione"), Padding = new Thickness(12, 4, 12, 4) };
                AutomationProperties.SetAutomationId(steerButton, "Chat_CodingTask_Steer_Button");
                AutomationProperties.SetName(steerButton, T("Send instruction", "Invia istruzione"));

                var cancelSteerButton = new Button
                {
                    Content = T("Cancel queued", "Annulla in coda"),
                    Padding = new Thickness(10, 4, 10, 4),
                    Visibility = Visibility.Collapsed
                };
                AutomationProperties.SetAutomationId(cancelSteerButton, "Chat_CodingTask_Steer_Cancel_Button");
                AutomationProperties.SetName(cancelSteerButton, T("Cancel queued steering instructions", "Annulla le istruzioni di guida in coda"));

                void RefreshSteerState()
                {
                    IReadOnlyList<string> pending = CodingAgentSteering.PeekPending(steerTaskId);
                    if (pending.Count == 0)
                    {
                        steerStatus.Visibility = Visibility.Collapsed;
                        steerStatus.Text = string.Empty;
                        cancelSteerButton.Visibility = Visibility.Collapsed;
                    }
                    else
                    {
                        string last = pending[^1];
                        string preview = last.Length <= 80 ? last : last[..80] + "…";
                        steerStatus.Text = T(
                            $"Queued for next step ({pending.Count}): {preview}",
                            $"In coda per il prossimo passo ({pending.Count}): {preview}");
                        steerStatus.Visibility = Visibility.Visible;
                        cancelSteerButton.Visibility = Visibility.Visible;
                    }
                }

                steerButton.Click += (_, _) =>
                {
                    CodingSteeringOutcome outcome = CodingAgentSteering.Submit(steerTaskId, steerBox.Text);
                    ShowTransientStatus(outcome switch
                    {
                        CodingSteeringOutcome.Accepted => T("Instruction queued; the agent reads it at its next step.", "Istruzione in coda; l'agente la legge al prossimo passo."),
                        CodingSteeringOutcome.Empty => T("Type an instruction first.", "Scrivi prima un'istruzione."),
                        CodingSteeringOutcome.TooLong => T("That instruction is too long.", "Questa istruzione è troppo lunga."),
                        CodingSteeringOutcome.QueueFull => T("Too many instructions are waiting; wait for the agent's next step.", "Ci sono troppe istruzioni in attesa; attendi il prossimo passo dell'agente."),
                        _ => T("This task is no longer running, so the instruction was not sent.", "Questa attività non è più in esecuzione: istruzione non inviata.")
                    });
                    if (outcome == CodingSteeringOutcome.Accepted) steerBox.Text = string.Empty;
                    RefreshSteerState();
                };

                cancelSteerButton.Click += (_, _) =>
                {
                    int cleared = CodingAgentSteering.ClearPending(steerTaskId);
                    RefreshSteerState();
                    ShowTransientStatus(cleared > 0
                        ? T($"Cancelled {cleared} queued steering instruction(s).", $"Annullate {cleared} istruzioni di guida in coda.")
                        : T("No queued steering instructions to cancel.", "Nessuna istruzione di guida in coda da annullare."));
                };

                RefreshSteerState();
                var steerActions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
                steerActions.Children.Add(steerButton);
                steerActions.Children.Add(cancelSteerButton);
                panel.Children.Add(steerBox);
                panel.Children.Add(steerStatus);
                panel.Children.Add(steerActions);
            }

            // The saved proof can be inspected without running Git or opening the editor.
            if (task?.ResultJson is { } observedResult
                && CodingTaskApplyAdmissionPolicy.TryGetSavedInlineDiff(task, message.CodeTaskId) is { } savedDiff)
            {
                var savedReview = AutoId(new Button
                {
                    Content = T("View saved verified diff", "Mostra il diff verificato salvato")
                }, "Chat_CodingTask_SavedDiff_Button");
                savedReview.Click += async (_, _) => await ViewSavedCodingDiffAsync(message, savedReview, observedResult, savedDiff);
                panel.Children.Add(savedReview);
            }

            // 5. Completed Review & Apply Section
            bool canReviewForApply = CodingTaskApplyAdmissionPolicy.CanApply(task, message.CodeTaskId);
            // A known retirement breaks retention. A temporary loading card
            // without a Core observation is not a new task or a usable receipt.
            if (task is not null && !canReviewForApply) _codingTaskReviewModels.Remove(message);
            if (string.Equals(statusStr, AgentTaskStatus.Completed, StringComparison.OrdinalIgnoreCase)
                && !canReviewForApply)
            {
                panel.Children.Add(new TextBlock
                {
                    Text = T("Apply is disabled: there is not enough evidence from independent verification or tests. Review the worktree before deciding how to proceed.", "L'applicazione è disabilitata: le prove di test o verifica indipendente non sono sufficienti. Rivedi il worktree prima di decidere come procedere."),
                    TextWrapping = TextWrapping.Wrap,
                    Opacity = 0.8
                });
                var reviewUnverified = new Button
                {
                    Content = T("Review unverified changes in VS Code", "Rivedi le modifiche non verificate in VS Code"),
                    Padding = new Thickness(12, 6, 12, 6)
                };
                AutomationProperties.SetAutomationId(
                    reviewUnverified, "parux-coding-review-unverified");
                reviewUnverified.Click += async (_, _) => await OpenCodingReviewInEditorAsync(message, reviewUnverified);
                panel.Children.Add(reviewUnverified);
            }
            if (string.Equals(statusStr, AgentTaskStatus.Completed, StringComparison.OrdinalIgnoreCase)
                && canReviewForApply)
            {
                var reviewPanel = new StackPanel { Spacing = 8, Margin = new Thickness(0, 4, 0, 4) };

                if (!string.IsNullOrWhiteSpace(diffStat))
                {
                    var diffBox = new Border
                    {
                        Padding = new Thickness(10),
                        CornerRadius = new CornerRadius(6)
                    };
                    if (Application.Current.Resources.TryGetValue("LayerFillColorAltBrush", out object? dbg) && dbg is Brush dbgBrush)
                        diffBox.Background = dbgBrush;

                    diffBox.Child = AutoId(new TextBlock
                    {
                        Text = diffStat,
                        FontFamily = new FontFamily("Consolas, Cascadia Code, Courier New"),
                        FontSize = 11,
                        TextWrapping = TextWrapping.Wrap
                    }, "Chat_CodingTask_DiffStat_Text");
                    reviewPanel.Children.Add(diffBox);
                }

                CodingTaskReviewModel reviewModel = CodingTaskReviewModel.Parse(diffStat, observedDiffWorkspace);
                // The displayed preferred folder is not proof of the apply
                // destination; sandbox/shadow and unresolved paths can change underneath it.
                string? explicitDestination = message.CodeWorkspacePath;
                string? directDestination = !string.IsNullOrWhiteSpace(explicitDestination)
                    && Directory.Exists(explicitDestination)
                    && !CodingTaskSandboxWorkspacePolicy.IsDefaultSandboxWorkspace(explicitDestination)
                    && !ShadowWorkspaceService.IsShadowRepository(explicitDestination)
                    ? explicitDestination : null;
                _codingTaskReviewModels.TryGetValue(message, out CodingTaskReviewModel? priorReview);
                reviewModel.RestoreExactExclusions(priorReview, message.CodeTaskId, directDestination,
                    CodingTaskApplyAdmissionPolicy.TryGetVerifiedWorkspaceFingerprint(task, message.CodeTaskId));
                _codingTaskReviewModels[message] = reviewModel;

                Button? applyButtonRef = null;
                if (reviewModel.TotalFiles > 0)
                {
                    var filesReviewStack = new StackPanel { Spacing = 6, Margin = new Thickness(0, 4, 0, 4) };
                    var headerRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, VerticalAlignment = VerticalAlignment.Center };
                    var statusText = AutoId(new TextBlock
                    {
                        Text = LocalizeCodingReviewStatus(reviewModel),
                        FontSize = 12,
                        FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
                    }, "Chat_CodingTask_ReviewStatus_Text");
                    headerRow.Children.Add(statusText);

                    var selectAllLink = AutoId(new HyperlinkButton
                    {
                        Content = T("Accept all", "Accetta tutti"),
                        FontSize = 11,
                        Padding = new Thickness(2, 0, 2, 0)
                    }, "Chat_CodingTask_AcceptAll_Button");

                    var deselectAllLink = AutoId(new HyperlinkButton
                    {
                        Content = T("Reject all", "Rifiuta tutti"),
                        FontSize = 11,
                        Padding = new Thickness(2, 0, 2, 0)
                    }, "Chat_CodingTask_RejectAll_Button");

                    headerRow.Children.Add(selectAllLink);
                    headerRow.Children.Add(deselectAllLink);
                    filesReviewStack.Children.Add(headerRow);

                    var checkBoxes = new List<CheckBox>();

                    void UpdateApplyEnabled()
                    {
                        statusText.Text = LocalizeCodingReviewStatus(reviewModel);
                        if (applyButtonRef != null)
                            applyButtonRef.IsEnabled = reviewModel.HasAcceptedFiles;
                    }

                    selectAllLink.Click += (_, _) =>
                    {
                        reviewModel.AcceptAll();
                        foreach (var cb in checkBoxes) cb.IsChecked = true;
                        UpdateApplyEnabled();
                    };

                    deselectAllLink.Click += (_, _) =>
                    {
                        reviewModel.RejectAll();
                        foreach (var cb in checkBoxes) cb.IsChecked = false;
                        UpdateApplyEnabled();
                    };

                    foreach (var fileItem in reviewModel.Files)
                    {
                        var fileRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
                        var cb = AutoId(new CheckBox
                        {
                            IsChecked = fileItem.IsAccepted,
                            Content = $"{fileItem.RelativePath} ({LocalizeCodingReviewChangeKind(fileItem.ChangeKind)})",
                            FontSize = 12
                        }, "Chat_CodingTask_ReviewFile_" + fileItem.AutomationIdSafePath);
                        cb.Checked += (_, _) =>
                        {
                            fileItem.IsAccepted = true;
                            UpdateApplyEnabled();
                        };
                        cb.Unchecked += (_, _) =>
                        {
                            fileItem.IsAccepted = false;
                            UpdateApplyEnabled();
                        };
                        checkBoxes.Add(cb);
                        fileRow.Children.Add(cb);
                        filesReviewStack.Children.Add(fileRow);
                    }

                    reviewPanel.Children.Add(filesReviewStack);
                }

                var buttonRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };

                var applyButton = AutoId(new Button
                {
                    Content = T("Apply changes to project", "Applica modifiche al progetto"),
                    Padding = new Thickness(16, 6, 16, 6),
                    IsEnabled = reviewModel.TotalFiles == 0 || reviewModel.HasAcceptedFiles
                }, "Chat_CodingTask_Apply_Button");
                if (Application.Current.Resources.TryGetValue("AccentButtonStyle", out object? ab) && ab is Style as_)
                    applyButton.Style = as_;
                var undoButton = AutoId(new Button
                {
                    Content = T("Undo applied changes", "Annulla modifiche applicate"),
                    Padding = new Thickness(16, 6, 16, 6),
                    Visibility = Visibility.Collapsed
                }, "Chat_CodingTask_Undo_Button");
                SetCodingActionHelp(applyButton, T(
                    "Review the selected changes and confirm before applying. PaRuX will not commit or push.",
                    "Rivedi le modifiche selezionate e conferma prima di applicarle. PaRuX non esegue commit o push."));
                SetCodingActionHelp(undoButton, T(
                    "Undo the changes PaRuX applied if the affected files have not since changed.",
                    "Annulla le modifiche applicate da PaRuX se nel frattempo i file interessati non sono cambiati."));
                applyButton.Click += async (_, _) => await ApplyReviewedChangesAsync(message, reviewModel, applyButton, undoButton);
                undoButton.Click += async (_, _) => await UndoAppliedChangesAsync(message, applyButton, undoButton);
                AutomationProperties.SetAutomationId(applyButton, "parux-coding-apply");
                buttonRow.Children.Add(applyButton);
                buttonRow.Children.Add(undoButton);
                applyButtonRef = applyButton;

                var hunkButton = AutoId(new Button
                {
                    Content = GameUi.T("Review individual hunks", "Rivedi singoli blocchi"),
                    Padding = new Thickness(12, 6, 12, 6),
                    IsEnabled = reviewModel.TotalFiles > 0
                }, "Chat_CodingTask_ReviewHunks_Button");
                hunkButton.Click += async (_, _) =>
                    await ReviewSingleFileHunksAsync(message, hunkButton);
                buttonRow.Children.Add(hunkButton);

                var vsCodeButton = AutoId(new Button
                {
                    Content = T("Review in VS Code", "Rivedi in VS Code"),
                    Padding = new Thickness(12, 6, 12, 6)
                }, "Chat_CodingTask_ReviewInVsCode_Button");
                vsCodeButton.Click += async (_, _) => await OpenCodingReviewInEditorAsync(message, vsCodeButton);
                AutomationProperties.SetAutomationId(vsCodeButton, "parux-coding-review-vscode");
                buttonRow.Children.Add(vsCodeButton);

                reviewPanel.Children.Add(buttonRow);
                panel.Children.Add(reviewPanel);
            }
            else if (string.Equals(statusStr, AgentTaskStatus.Running, StringComparison.OrdinalIgnoreCase)
                || string.Equals(statusStr, "queued", StringComparison.OrdinalIgnoreCase))
            {
                var runButtons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };

                var stopButton = AutoId(new Button
                {
                    Content = T("Stop now", "Interrompi ora"),
                    Padding = new Thickness(12, 4, 12, 4)
                }, "Chat_CodingTask_Stop_Button");
                stopButton.Click += async (_, _) => await StopCodingTaskAsync(message, stopButton);
                AutomationProperties.SetAutomationId(stopButton, "parux-coding-stop");
                runButtons.Children.Add(stopButton);

                var vsCodeLive = new Button
                {
                    Content = T("Open in VS Code", "Apri in VS Code"),
                    Padding = new Thickness(12, 4, 12, 4)
                };
                vsCodeLive.Click += async (_, _) => await OpenCodingReviewInEditorAsync(message, vsCodeLive);
                AutomationProperties.SetAutomationId(vsCodeLive, "parux-coding-live-vscode");
                runButtons.Children.Add(vsCodeLive);

                panel.Children.Add(runButtons);
            }

            if (task is null) return;
            var reviewState = new CodingPublishedReviewRegion(task.Id);
            var reviewRegion = new StackPanel { Spacing = 8, Tag = reviewState };
            UpdateCodingPublishedReviewRegion(reviewRegion, reviewState, message, task, reviewedTaskPeer);
            panel.Children.Add(reviewRegion);
        }

        private static Expander BuildSavedDiffChangedSearch(CodingHunkReviewPlanner.SavedDiffSnapshot snapshot,
            ComboBox fileScope, Func<bool> current, Action retire,
            Action<CodingHunkReviewPlanner.SavedDiffHunkReviewPage> openHunk)
        {
            var query = AutoId(new TextBox
            {
                Header = T("Literal source text", "Testo sorgente letterale"),
                MaxLength = CodingHunkReviewPlanner.MaximumChangedTextFilterLength
            }, "Chat_CodingTask_SavedDiff_SearchInput");
            AutomationProperties.SetHelpText(query, T(
                "Searches case-sensitive text in saved records only: changed lines or unchanged context. It never opens a source file.",
                "Cerca distinguendo maiuscole e minuscole solo nelle righe salvate: modifiche o contesto invariato. Non apre i file sorgente."));
            var side = AutoId(new ComboBox { Header = T("Saved records to search", "Righe salvate da cercare") },
                "Chat_CodingTask_SavedDiff_SearchSide");
            side.Items.Add(T("Added and removed", "Aggiunte e rimozioni"));
            side.Items.Add(T("Added only", "Solo aggiunte"));
            side.Items.Add(T("Removed only", "Solo rimozioni"));
            side.Items.Add(T("Saved context only", "Solo contesto salvato"));
            side.Items.Add(T("All saved lines", "Tutte le righe salvate"));
            side.SelectedIndex = 0;
            var ignoreCase = AutoId(new CheckBox { Content = T("Ignore case", "Ignora maiuscole e minuscole") },
                "Chat_CodingTask_SavedDiff_IgnoreCase");
            var find = AutoId(new Button { Content = T("Find saved lines", "Trova righe salvate"), IsEnabled = false },
                "Chat_CodingTask_SavedDiff_FindChanges");
            var previous = AutoId(new Button { Content = T("Previous match", "Risultato precedente"), IsEnabled = false },
                "Chat_CodingTask_SavedDiff_PreviousChange");
            var next = AutoId(new Button { Content = T("Next match", "Risultato successivo"), IsEnabled = false },
                "Chat_CodingTask_SavedDiff_NextChange");
            var matchNumber = AutoId(new TextBox
            {
                Header = T("Match number", "Numero risultato"), MaxLength = 10
            }, "Chat_CodingTask_SavedDiff_MatchNumber");
            var jump = AutoId(new Button
            {
                Content = T("Go to match", "Vai al risultato"), IsEnabled = false
            }, "Chat_CodingTask_SavedDiff_GoToMatch");
            var jumpControls = new StackPanel
            {
                Spacing = 6, Visibility = Visibility.Collapsed, Children = { matchNumber, jump }
            };
            var matchingFiles = AutoId(new ComboBox
            {
                Header = T("Files with saved matches", "File con risultati salvati"),
                HorizontalAlignment = HorizontalAlignment.Stretch, Visibility = Visibility.Collapsed
            }, "Chat_CodingTask_SavedDiff_MatchingFiles");
            var narrow = AutoId(new Button
            {
                Content = T("Show matches in selected file", "Mostra risultati nel file selezionato"),
                IsEnabled = false, Visibility = Visibility.Collapsed
            }, "Chat_CodingTask_SavedDiff_NarrowToMatchingFile");
            var widen = AutoId(new Button
            {
                Content = T("Search all saved files", "Cerca in tutti i file salvati"),
                IsEnabled = false, Visibility = Visibility.Collapsed
            }, "Chat_CodingTask_SavedDiff_WidenToAllFiles");
            var status = AutoId(new TextBlock { TextWrapping = TextWrapping.Wrap }, "Chat_CodingTask_SavedDiff_SearchStatus");
            AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
            var row = AutoId(new TextBlock
            {
                IsTextSelectionEnabled = false, TextWrapping = TextWrapping.Wrap,
                FontFamily = new FontFamily("Consolas, Cascadia Code, Courier New")
            }, "Chat_CodingTask_SavedDiff_SearchRecord");
            var contextButton = AutoId(new Button
            {
                Content = T("Show surrounding saved lines", "Mostra le righe salvate circostanti"), IsEnabled = false
            }, "Chat_CodingTask_SavedDiff_ShowMatchContext");
            var reviewHunk = AutoId(new Button
            {
                Content = new TextBlock
                {
                    Text = T("Open containing saved hunk", "Apri il blocco salvato che contiene la riga"),
                    TextWrapping = TextWrapping.Wrap
                },
                IsEnabled = false, Visibility = Visibility.Collapsed
            }, "Chat_CodingTask_SavedDiff_OpenMatchHunk");
            AutomationProperties.SetName(reviewHunk, T("Open containing saved hunk", "Apri il blocco salvato che contiene la riga"));
            AutomationProperties.SetHelpText(reviewHunk, T(
                "Opens the selected match in the saved hunk review without changing the search.",
                "Apre il risultato selezionato nel blocco salvato senza cambiare la ricerca."));
            var contextRows = AutoId(new TextBlock
            {
                IsTextSelectionEnabled = false, TextWrapping = TextWrapping.Wrap, FontFamily = row.FontFamily
            }, "Chat_CodingTask_SavedDiff_MatchContext");
            AutomationProperties.SetLiveSetting(contextRows, AutomationLiveSetting.Polite);
            var contextView = new ScrollViewer
            {
                Content = contextRows, MaxHeight = 160, Visibility = Visibility.Collapsed
            };
            var navigation = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { previous, next } };
            var panel = AutoId(new Expander
            {
                Header = T("Find lines in the saved diff", "Trova righe nel diff salvato"),
                Content = new StackPanel
                {
                    Spacing = 6, Children =
                        { query, side, ignoreCase, find, matchingFiles, narrow, widen, navigation, jumpControls, status, row, reviewHunk, contextButton, contextView }
                }
            }, "Chat_CodingTask_SavedDiff_Search");
            CodingHunkReviewPlanner.SavedDiffSearchResult? found = null;
            int selected = 0;

            bool OwnsPanel()
            {
                if (current()) return true;
                retire();
                return false;
            }
            void ClearMatchContext()
            {
                contextRows.Text = string.Empty;
                contextView.Visibility = Visibility.Collapsed;
                contextButton.Content = T("Show surrounding saved lines", "Mostra le righe salvate circostanti");
            }
            void ClearResults()
            {
                found = null;
                selected = 0;
                jumpControls.Visibility = Visibility.Collapsed;
                matchNumber.Text = string.Empty;
                jump.IsEnabled = false;
                status.Text = row.Text = string.Empty;
                ClearMatchContext();
                contextButton.IsEnabled = reviewHunk.IsEnabled = false;
                reviewHunk.Visibility = Visibility.Collapsed;
                previous.IsEnabled = next.IsEnabled = false;
                matchingFiles.Items.Clear();
                matchingFiles.Visibility = narrow.Visibility = Visibility.Collapsed;
                narrow.IsEnabled = widen.IsEnabled = false;
                narrow.Content = T("Show matches in selected file", "Mostra risultati nel file selezionato");
                widen.Visibility = Visibility.Collapsed;
                find.IsEnabled = query.Text.Length > 0;
            }
            void RenderMatch()
            {
                if (found is null || found.Results.Count == 0) return;
                var match = found.Results[selected];
                reviewHunk.IsEnabled = snapshot.CanOpenContainingSearchHunk(match, fileScope.SelectedIndex);
                reviewHunk.Visibility = reviewHunk.IsEnabled ? Visibility.Visible : Visibility.Collapsed;
                contextButton.IsEnabled = true;
                if (contextView.Visibility == Visibility.Visible) RenderMatchContext(match);
                string location = match.OldContextLine is int oldContext
                    ? T($"unchanged saved context · old line {oldContext}, new line {match.Line}",
                        $"contesto salvato invariato · vecchia riga {oldContext}, nuova riga {match.Line}")
                    : (match.IsAddition ? T("new line", "nuova riga") : T("old line", "vecchia riga")) + " " + match.Line;
                int ordinal = found.FirstOffset + selected + 1;
                status.Text = T($"Match {ordinal} of {found.Total}", $"Risultato {ordinal} di {found.Total}")
                    + " · " + match.FileLabel + " · " + location;
                row.Text = match.EscapedRecord ?? T("This record cannot be displayed in full.", "Questa riga non può essere mostrata per intero.");
                if (match.HasNoFinalNewline)
                    row.Text += "\n" + T("No final newline in the saved record.", "Nessun fine riga finale nel record salvato.");
                previous.IsEnabled = selected > 0 || found.HasEarlierPage;
                next.IsEnabled = selected + 1 < found.Results.Count || found.HasLaterPage;
            }
            query.TextChanged += (_, _) => { if (OwnsPanel()) ClearResults(); };
            side.SelectionChanged += (_, _) => { if (OwnsPanel()) ClearResults(); };
            ignoreCase.Checked += (_, _) => { if (OwnsPanel()) ClearResults(); };
            ignoreCase.Unchecked += (_, _) => { if (OwnsPanel()) ClearResults(); };
            fileScope.SelectionChanged += (_, _) => { if (OwnsPanel()) ClearResults(); };
            panel.Collapsed += (_, _) => { if (OwnsPanel()) ClearResults(); };
            void FindMatches(CodingHunkReviewPlanner.SavedDiffSearchResult? origin = null,
                int originIndex = 0, int originScope = 0, bool showContext = false)
            {
                if (!OwnsPanel() || !panel.IsExpanded || !find.IsEnabled) return;
                ClearResults();
                var selectedSide = side.SelectedIndex switch
                {
                    0 => CodingHunkReviewPlanner.SavedDiffSearchSide.Both,
                    1 => CodingHunkReviewPlanner.SavedDiffSearchSide.Added,
                    2 => CodingHunkReviewPlanner.SavedDiffSearchSide.Removed,
                    _ => (CodingHunkReviewPlanner.SavedDiffSearchSide?)null
                };
                bool contextOnly = side.SelectedIndex == 3;
                bool allLines = side.SelectedIndex == 4;
                if (contextOnly) found = snapshot.SearchContextLines(query.Text, fileScope.SelectedIndex, ignoreCase.IsChecked == true);
                else if (allLines) found = snapshot.SearchAllLines(query.Text, fileScope.SelectedIndex, ignoreCase.IsChecked == true);
                else if (selectedSide is not null)
                    found = snapshot.SearchChangedLines(query.Text, selectedSide.Value, fileScope.SelectedIndex, ignoreCase.IsChecked == true);
                else return;
                if (found is not null && fileScope.SelectedIndex > 0 && fileScope.Items.Count > 2)
                {
                    widen.IsEnabled = true;
                    widen.Visibility = Visibility.Visible;
                }
                if (found is null)
                    status.Text = T("Enter valid literal text from one source line.", "Inserisci testo letterale valido di una sola riga sorgente.");
                else if (found.Total == 0)
                    status.Text = allLines
                        ? T("No saved line matches this text.", "Nessuna riga salvata corrisponde al testo.")
                        : contextOnly
                            ? T("No saved context line matches this text.", "Nessuna riga di contesto salvata corrisponde al testo.")
                            : T("No added or removed line matches this text.", "Nessuna riga aggiunta o rimossa corrisponde al testo.");
                else
                {
                    if (found.MatchingFileScope(-1, fileScope.SelectedIndex, fileScope.Items.Count) is not null)
                    {
                        narrow.Content = T("Show the matching file", "Mostra il file corrispondente");
                        narrow.Visibility = Visibility.Visible;
                        narrow.IsEnabled = true;
                    }
                    else if (fileScope.SelectedIndex == 0 && found.MatchingFiles.Count > 1)
                    {
                        foreach (var file in found.MatchingFiles)
                            matchingFiles.Items.Add($"{file.FileLabel} ({file.Total})");
                        matchingFiles.Visibility = narrow.Visibility = Visibility.Visible;
                    }
                    jumpControls.Visibility = found.Total > 1 ? Visibility.Visible : Visibility.Collapsed;
                    if (origin is not null)
                    {
                        var rebound = originScope == 0
                            ? snapshot.LocateNarrowedMatch(found, origin, originIndex, fileScope.SelectedIndex)
                            : snapshot.LocateWidenedMatch(found, origin, originIndex, originScope);
                        if (rebound is { } target)
                        {
                            found = target.Page;
                            selected = target.Index;
                            if (showContext) contextView.Visibility = Visibility.Visible;
                        }
                    }
                    RenderMatch();
                }
            }
            find.Click += (_, _) => FindMatches();
            matchingFiles.SelectionChanged += (_, _) =>
            {
                if (!OwnsPanel()) return;
                narrow.IsEnabled = panel.IsExpanded
                    && found?.MatchingFileScope(matchingFiles.SelectedIndex, fileScope.SelectedIndex, fileScope.Items.Count) is not null;
            };
            narrow.Click += (_, _) =>
            {
                if (!OwnsPanel() || !panel.IsExpanded || fileScope.SelectedIndex != 0 || !narrow.IsEnabled
                    || found is not { } origin
                    || origin.MatchingFileScope(matchingFiles.SelectedIndex, fileScope.SelectedIndex, fileScope.Items.Count)
                        is not int exactScope) return;
                // The picker clears its retired state; rebind only this
                // snapshot's exact match if it belongs to the chosen file.
                int originIndex = selected;
                bool showContext = contextView.Visibility == Visibility.Visible;
                fileScope.SelectedIndex = exactScope;
                if (fileScope.SelectedIndex == exactScope) FindMatches(origin, originIndex, originScope: 0, showContext);
            };
            widen.Click += (_, _) =>
            {
                if (!OwnsPanel() || !panel.IsExpanded || !widen.IsEnabled
                    || found is null || fileScope.SelectedIndex <= 0 || fileScope.Items.Count <= 2) return;
                // Changing scope retires the rendered rows. Keep only the exact
                // old match witness for rebasing this one local search.
                var origin = found;
                int originIndex = selected;
                int originScope = fileScope.SelectedIndex;
                bool showContext = contextView.Visibility == Visibility.Visible;
                fileScope.SelectedIndex = 0;
                if (fileScope.SelectedIndex == 0) FindMatches(origin, originIndex, originScope, showContext);
            };
            void MoveMatch(bool forward)
            {
                if (!OwnsPanel() || !panel.IsExpanded || found is null || found.Results.Count == 0) return;
                int nextIndex = selected + (forward ? 1 : -1);
                if (nextIndex >= 0 && nextIndex < found.Results.Count) selected = nextIndex;
                else
                {
                    if (found.AdjacentPage(forward) is not { Results.Count: > 0 } page) return;
                    found = page;
                    selected = forward ? 0 : page.Results.Count - 1;
                }
                RenderMatch();
            }
            previous.Click += (_, _) => MoveMatch(forward: false);
            next.Click += (_, _) => MoveMatch(forward: true);
            contextButton.Click += (_, _) =>
            {
                if (!OwnsPanel() || !panel.IsExpanded || found is null || selected >= found.Results.Count) return;
                if (contextView.Visibility == Visibility.Visible) { ClearMatchContext(); return; }
                RenderMatchContext(found.Results[selected]);
            };
            matchNumber.TextChanged += (_, _) =>
            {
                if (!OwnsPanel()) return;
                jump.IsEnabled = panel.IsExpanded && found?.CanGoToMatch(matchNumber.Text) == true;
            };
            jump.Click += (_, _) =>
            {
                if (!OwnsPanel() || !panel.IsExpanded || !jump.IsEnabled
                    || found?.GoToMatch(matchNumber.Text) is not { } target) return;
                found = target.Page;
                selected = target.Index;
                RenderMatch();
            };
            reviewHunk.Click += (_, _) =>
            {
                if (!OwnsPanel() || !panel.IsLoaded || !panel.IsExpanded || !reviewHunk.IsLoaded
                    || !reviewHunk.IsEnabled || reviewHunk.Visibility != Visibility.Visible
                    || found is not { } page || selected < 0 || selected >= page.Results.Count) return;
                int scope = fileScope.SelectedIndex;
                var match = page.Results[selected];
                if (snapshot.OpenContainingSearchHunk(match, scope) is not { } hunk)
                {
                    status.Text = T("The complete containing hunk could not be verified in this saved diff.",
                        "Non è stato possibile verificare l’intero blocco nel diff salvato.");
                    return;
                }
                if (!OwnsPanel() || !ReferenceEquals(found, page) || selected < 0 || selected >= page.Results.Count
                    || !ReferenceEquals(match, page.Results[selected]) || fileScope.SelectedIndex != scope) return;
                openHunk(hunk);
            };
            void RenderMatchContext(CodingHunkReviewPlanner.SavedDiffChangedLine match)
            {
                var entries = snapshot.ReadMatchContext(match);
                contextRows.Text = entries is null
                    ? T("The surrounding saved lines could not be verified.", "Non è stato possibile verificare le righe salvate circostanti.")
                    : FormatSavedDiffContext(entries);
                contextView.Visibility = Visibility.Visible;
                contextButton.Content = T("Hide surrounding saved lines", "Nascondi le righe salvate circostanti");
            }
            return panel;
        }

        private static Expander BuildSavedDiffSourceLineLocator(CodingHunkReviewPlanner.SavedDiffSnapshot snapshot,
            ComboBox fileScope, Func<bool> ownsVisit, Action retire,
            Action<CodingHunkReviewPlanner.SavedDiffHunkReviewPage> openHunk)
        {
            var side = AutoId(new ComboBox { Header = T("Snapshot side", "Lato dello snapshot") },
                "Chat_CodingTask_SavedDiff_SourceLineSide");
            side.Items.Add(T("New line", "Riga nuova"));
            side.Items.Add(T("Old line", "Riga precedente"));
            side.SelectedIndex = 0;
            var line = AutoId(new TextBox
            {
                Header = T("Source line number", "Numero di riga"), MaxLength = 10
            }, "Chat_CodingTask_SavedDiff_SourceLineNumber");
            var locate = AutoId(new Button
            {
                Content = T("Show saved line in context", "Mostra la riga salvata nel contesto"), IsEnabled = false
            }, "Chat_CodingTask_SavedDiff_SourceLineGo");
            var jump = AutoId(new Button
            {
                Content = T("Open containing saved hunk", "Apri il blocco salvato che contiene la riga"),
                IsEnabled = false
            }, "Chat_CodingTask_SavedDiff_OpenSourceHunk");
            (string Line, int Scope, int Side, CodingHunkReviewPlanner.SavedDiffHunkReviewPage Page)? located = null;
            var result = AutoId(new TextBlock
            {
                TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true
            }, "Chat_CodingTask_SavedDiff_SourceLineResult");
            var panel = AutoId(new Expander
            {
                Header = T("Go to a saved source line", "Vai a una riga sorgente salvata"),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Content = new StackPanel { Spacing = 6, Children = { side, line, locate, result, jump } }
            }, "Chat_CodingTask_SavedDiff_SourceLine");

            bool OwnsPanel()
            {
                if (ownsVisit()) return true;
                retire();
                return false;
            }
            AutomationProperties.SetLiveSetting(result, AutomationLiveSetting.Polite);
            void ClearJump()
            {
                located = null;
                jump.IsEnabled = false;
            }
            void Reset(bool expanded)
            {
                ClearJump();
                if (!OwnsPanel()) return;
                result.Text = string.Empty;
                bool selectedFile = snapshot.NavigationFiles is null
                    || (fileScope.SelectedIndex > 0 && fileScope.SelectedIndex <= snapshot.NavigationFiles.Count);
                if (expanded && !selectedFile)
                    result.Text = T("Choose one file from the saved snapshot.",
                        "Scegli un file dello snapshot salvato.");
                locate.IsEnabled = expanded && selectedFile && side.SelectedIndex is 0 or 1
                    && CodingHunkReviewPlanner.TryParseSnapshotLine(line.Text, out _);
            }

            line.TextChanged += (_, _) => Reset(panel.IsExpanded);
            side.SelectionChanged += (_, _) => Reset(panel.IsExpanded);
            fileScope.SelectionChanged += (_, _) => Reset(panel.IsExpanded);
            panel.Expanding += (_, _) => Reset(expanded: true);
            panel.Collapsed += (_, _) => Reset(expanded: false);
            panel.Unloaded += (_, _) => ClearJump();
            locate.Click += (_, _) =>
            {
                if (!OwnsPanel() || !panel.IsExpanded || !locate.IsEnabled || side.SelectedIndex is not (0 or 1)) return;
                ClearJump();
                string coordinate = line.Text;
                int scope = fileScope.SelectedIndex, direction = side.SelectedIndex;
                if (snapshot.LocateSourceLine(coordinate, scope, oldSide: direction == 1) is not { } found)
                {
                    result.Text = T("No unique saved row exists for this line on the chosen side.",
                        "Non c’è una riga salvata univoca per questo numero sul lato scelto.");
                    return;
                }
                result.Text = found.FileLabel + "\n" + FormatSavedDiffContext(found.Context);
                if (snapshot.OpenContainingSourceHunk(coordinate, scope, oldSide: direction == 1) is { } exact)
                {
                    located = (coordinate, scope, direction, exact);
                    jump.IsEnabled = true;
                }
            };
            jump.Click += (_, _) =>
            {
                if (!OwnsPanel() || !panel.IsLoaded || !panel.IsExpanded || !jump.IsLoaded || !jump.IsEnabled
                    || located is not { } exact || exact.Scope != fileScope.SelectedIndex || exact.Side != side.SelectedIndex
                    || !string.Equals(exact.Line, line.Text, StringComparison.Ordinal)) return;
                openHunk(exact.Page);
            };
            return panel;
        }

        private static Expander BuildSavedDiffHunkReview(CodingHunkReviewPlanner.SavedDiffSnapshot snapshot,
            ComboBox fileScope, Func<bool> ownsVisit, Action retire,
            out Action<CodingHunkReviewPlanner.SavedDiffHunkReviewPage, bool> openHunk)
        {
            var previousHunk = AutoId(new Button { Content = T("Previous hunk", "Blocco precedente") },
                "Chat_CodingTask_SavedDiff_PreviousHunk");
            var nextHunk = AutoId(new Button { Content = T("Next hunk", "Blocco successivo") },
                "Chat_CodingTask_SavedDiff_NextHunk");
            var previousRows = AutoId(new Button { Content = T("Previous rows", "Righe precedenti") },
                "Chat_CodingTask_SavedDiff_PreviousHunkRows");
            var nextRows = AutoId(new Button { Content = T("Next rows", "Righe successive") },
                "Chat_CodingTask_SavedDiff_NextHunkRows");

            var summary = AutoId(new TextBlock { TextWrapping = TextWrapping.Wrap },
                "Chat_CodingTask_SavedDiff_HunkSummary");
            AutomationProperties.SetLiveSetting(summary, AutomationLiveSetting.Polite);
            var records = AutoId(new TextBlock { TextWrapping = TextWrapping.Wrap,
                FontFamily = new FontFamily("Consolas, Cascadia Code, Courier New") },
                "Chat_CodingTask_SavedDiff_HunkRows");
            var hunkButtons = new StackPanel
            {
                Orientation = Orientation.Horizontal, Spacing = 6, Children = { previousHunk, nextHunk }
            };
            var rowButtons = new StackPanel
            {
                Orientation = Orientation.Horizontal, Spacing = 6, Children = { previousRows, nextRows }
            };
            var rowsView = new ScrollViewer { MaxHeight = 250, Content = records };
            var rowsLabel = new TextBlock { TextWrapping = TextWrapping.Wrap };
            var compare = AutoId(new ToggleSwitch
            {
                Header = T("Compare saved before and after", "Confronta prima e dopo salvati")
            }, "Chat_CodingTask_SavedDiff_CompareHunk");
            TextBlock Side(string id) => AutoId(new TextBlock
            {
                IsTextSelectionEnabled = false, TextWrapping = TextWrapping.Wrap, FontFamily = records.FontFamily
            }, id);
            var beforeText = Side("Chat_CodingTask_SavedDiff_BeforeHunk");
            var afterText = Side("Chat_CodingTask_SavedDiff_AfterHunk");
            var comparisonCaption = AutoId(new TextBlock { TextWrapping = TextWrapping.Wrap },
                "Chat_CodingTask_SavedDiff_CompareStatus");
            AutomationProperties.SetLiveSetting(comparisonCaption, AutomationLiveSetting.Polite);
            var focusedComparisonRow = AutoId(new TextBlock
            {
                TextWrapping = TextWrapping.Wrap, FontFamily = records.FontFamily,
                Visibility = Visibility.Collapsed
            }, "Chat_CodingTask_SavedDiff_CompareFocusedRow");
            AutomationProperties.SetLiveSetting(focusedComparisonRow, AutomationLiveSetting.Polite);
            var sides = new StackPanel
            {
                Spacing = 6,
                Children =
                {
                    new TextBlock { Text = T("Before (old side)", "Prima (lato precedente)") },
                    beforeText,
                    new TextBlock { Text = T("After (new side)", "Dopo (lato successivo)") },
                    afterText
                }
            };
            var comparisonView = new ScrollViewer { MaxHeight = 220, Content = sides };
            var panel = AutoId(new Expander
            {
                Header = T("Review saved hunks", "Esamina i blocchi salvati"),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Content = new StackPanel
                {
                    Spacing = 6,
                    Children =
                    {
                        summary, hunkButtons, compare, comparisonCaption, focusedComparisonRow, comparisonView,
                        rowsLabel, rowButtons, rowsView
                    }
                }
            }, "Chat_CodingTask_SavedDiff_HunkReview");

            CodingHunkReviewPlanner.SavedDiffHunkReviewPage? current = null, pendingJump = null;
            bool OwnsPanel()
            {
                if (ownsVisit()) return true;
                pendingJump = null;
                Render(null, false);
                retire();
                return false;
            }

            void RenderComparison()
            {
                // A failed or retired selection must clear both sides rather than retain one old side.
                beforeText.Text = afterText.Text = comparisonCaption.Text = string.Empty;
                focusedComparisonRow.Text = string.Empty;
                focusedComparisonRow.Visibility = Visibility.Collapsed;
                comparisonView.Visibility = comparisonCaption.Visibility = Visibility.Collapsed;
                compare.Visibility = current is null ? Visibility.Collapsed : Visibility.Visible;
                rowsView.Visibility = rowsLabel.Visibility = current is null ? Visibility.Collapsed : Visibility.Visible;
                previousRows.IsEnabled = current?.HasEarlierRecords == true;
                nextRows.IsEnabled = current?.HasLaterRecords == true;
                rowButtons.Visibility = previousRows.IsEnabled || nextRows.IsEnabled ? Visibility.Visible : Visibility.Collapsed;
                if (!compare.IsOn || current is not { } exact) return;

                comparisonCaption.Visibility = Visibility.Visible;
                if (snapshot.CompareHunk(exact, fileScope.SelectedIndex) is not { } result)
                {
                    comparisonCaption.Text = T("This complete hunk cannot be compared here. The original saved records are still available below.",
                        "Non è possibile confrontare qui tutto il blocco. Le righe salvate originali restano disponibili sotto.");
                    return;
                }
                beforeText.Text = FormatSavedHunkSide(result.Before);
                afterText.Text = FormatSavedHunkSide(result.After);
                var focused = exact.Rows.Where(row => row.IsMatch).Take(2).ToArray();
                if (focused is [{ EscapedRecord: not null }])
                {
                    focusedComparisonRow.Text = T("Focused saved row", "Riga salvata selezionata")
                        + "\n" + FormatSavedDiffContext(focused);
                    focusedComparisonRow.Visibility = Visibility.Visible;
                }
                comparisonCaption.Text = T("Complete saved hunk, not live files. Each side has its own line numbers and saved line endings.",
                    "Blocco salvato completo, non file attuali. Ogni lato mantiene i propri numeri e fine riga salvati.");
                comparisonView.ChangeView(null, 0, null);
                comparisonView.Visibility = Visibility.Visible;
                rowsView.Visibility = rowsLabel.Visibility = rowButtons.Visibility = Visibility.Collapsed;
                previousRows.IsEnabled = nextRows.IsEnabled = false;
            }

            void Render(CodingHunkReviewPlanner.SavedDiffHunkReviewPage? page, bool visible)
            {
                current = page;
                rowsView.ChangeView(null, 0, null);
                previousHunk.IsEnabled = page?.HasEarlierHunk == true;
                nextHunk.IsEnabled = page?.HasLaterHunk == true;
                hunkButtons.Visibility = page is { HunkCount: > 1 } ? Visibility.Visible : Visibility.Collapsed;
                if (page is null)
                {
                    records.Text = rowsLabel.Text = string.Empty;
                    RenderComparison();
                    summary.Text = !visible ? string.Empty
                        : snapshot.NavigationFiles is not null && fileScope.SelectedIndex <= 0
                            ? T("Choose one file from the saved snapshot.", "Scegli un file dello snapshot salvato.")
                            : T("The complete saved hunks cannot be inspected here. Use the saved diff below.",
                                "Non è possibile esaminare qui tutti i blocchi. Usa il diff salvato qui sotto.");
                    return;
                }
                summary.Text = page.FileLabel + "\n" + T(
                    $"Hunk {page.HunkNumber}/{page.HunkCount} · +{page.Additions} / −{page.Removals} changes",
                    $"Blocco {page.HunkNumber}/{page.HunkCount} · +{page.Additions} / −{page.Removals} modifiche")
                    + "\n" + T(
                        $"Saved ranges: −{page.OldStart},{page.OldCount} +{page.NewStart},{page.NewCount}",
                        $"Intervalli salvati: −{page.OldStart},{page.OldCount} +{page.NewStart},{page.NewCount}");
                rowsLabel.Text = T(
                        $"Records {page.FirstRecord}–{page.FirstRecord + page.Rows.Count - 1} of {page.RecordCount}",
                        $"Righe {page.FirstRecord}–{page.FirstRecord + page.Rows.Count - 1} di {page.RecordCount}");
                records.Text = FormatSavedDiffContext(page.Rows);
                RenderComparison();
            }

            void Reset(bool expanded)
            {
                if (!OwnsPanel()) return;
                Render(expanded ? snapshot.BeginHunkReview(fileScope.SelectedIndex) : null, expanded);
            }

            void Move(Button invoked, bool hunk, bool forward)
            {
                if (!OwnsPanel() || !panel.IsExpanded || !invoked.IsEnabled || current is not { } before) return;
                Render(snapshot.MoveHunkReview(before, fileScope.SelectedIndex, changeHunk: hunk, forward: forward), true);
            }

            panel.Expanding += (_, _) =>
            {
                if (!OwnsPanel()) return;
                var exact = pendingJump;
                pendingJump = null;
                if (exact is not null && snapshot.OwnsHunkReviewPage(exact, fileScope.SelectedIndex))
                    Render(exact, true);
                else Reset(expanded: true);
            };
            panel.Collapsed += (_, _) =>
            {
                pendingJump = null;
                Reset(expanded: false);
            };
            panel.Unloaded += (_, _) =>
            {
                pendingJump = null;
                Render(null, false);
            };
            fileScope.SelectionChanged += (_, _) =>
            {
                pendingJump = null;
                Reset(panel.IsExpanded);
            };
            compare.Toggled += (_, _) =>
            {
                if (!OwnsPanel() || !panel.IsExpanded) return;
                RenderComparison();
            };
            previousHunk.Click += (_, _) => Move(previousHunk, hunk: true, forward: false);
            nextHunk.Click += (_, _) => Move(nextHunk, hunk: true, forward: true);
            previousRows.Click += (_, _) => Move(previousRows, hunk: false, forward: false);
            nextRows.Click += (_, _) => Move(nextRows, hunk: false, forward: true);
            openHunk = (exact, keepComparison) =>
            {
                if (!OwnsPanel() || !panel.IsLoaded || !snapshot.OwnsHunkReviewPage(exact, fileScope.SelectedIndex))
                    return;
                // Coordinate jumps keep their original highlighted-record
                // behavior. Search jumps retain the current comparison mode.
                if (!keepComparison) compare.IsOn = false;
                if (!panel.IsExpanded)
                {
                    pendingJump = exact;
                    panel.IsExpanded = true;
                }
                if (!OwnsPanel() || !panel.IsLoaded || !panel.IsExpanded
                    || !snapshot.OwnsHunkReviewPage(exact, fileScope.SelectedIndex)) return;
                Render(exact, true);
                if (keepComparison && OwnsPanel()) panel.StartBringIntoView();
            };
            Render(null, false);
            return panel;
        }

        private static Expander BuildSavedDiffFileOverview(CodingHunkReviewPlanner.SavedDiffSnapshot snapshot,
            ComboBox fileScope, Func<bool> ownsVisit, Action retire)
        {
            var summary = AutoId(new TextBlock { TextWrapping = TextWrapping.Wrap },
                "Chat_CodingTask_SavedDiff_FileOverviewSummary");
            AutomationProperties.SetLiveSetting(summary, AutomationLiveSetting.Polite);
            var chooser = AutoId(new ComboBox { Header = T("File and saved changes", "File e modifiche salvate"),
                HorizontalAlignment = HorizontalAlignment.Stretch, Visibility = Visibility.Collapsed },
                "Chat_CodingTask_SavedDiff_FileOverviewChoice");
            var show = AutoId(new Button { Content = T("Show this saved file", "Mostra questo file salvato"),
                IsEnabled = false, Visibility = Visibility.Collapsed }, "Chat_CodingTask_SavedDiff_FileOverviewSelect");
            var panel = AutoId(new Expander
            {
                Header = T("File change overview", "Riepilogo modifiche per file"),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Content = new StackPanel { Spacing = 6, Children = { summary, chooser, show } }
            }, "Chat_CodingTask_SavedDiff_FileOverview");
            CodingHunkReviewPlanner.SavedDiffFileOverview? observed = null;
            bool settingChoice = false;
            bool Owns()
            {
                if (ownsVisit()) return true;
                retire();
                return false;
            }
            void UpdateChoice()
            {
                if (settingChoice) return;
                int index = chooser.SelectedIndex;
                show.IsEnabled = observed is { } exact && exact.Files.Count > 1
                    && (uint)index < (uint)exact.Files.Count && fileScope.SelectedIndex != index + 1;
            }
            panel.Expanding += (_, _) =>
            {
                if (!Owns()) return;
                var exact = snapshot.ReadFileOverview();
                if (!Owns()) return;
                settingChoice = true;
                try
                {
                    observed = exact;
                    chooser.Items.Clear();
                    chooser.Visibility = show.Visibility = exact is { Files.Count: > 1 }
                        ? Visibility.Visible : Visibility.Collapsed;
                    if (exact is null)
                    {
                        summary.Text = T("Complete file totals are unavailable. The original saved diff is still available below.",
                            "I totali completi per file non sono disponibili. Il diff salvato originale è ancora disponibile qui sotto.");
                        return;
                    }
                    summary.Text = T(
                        $"Saved diff only: {exact.Files.Count} files, {exact.Hunks} hunks, +{exact.Additions} / −{exact.Removals} lines.",
                        $"Solo diff salvato: {exact.Files.Count} file, {exact.Hunks} blocchi, +{exact.Additions} / −{exact.Removals} righe.");
                    if (exact.Files.Count == 1) summary.Text += "\n" + exact.Files[0].Label + SavedModeNote(exact.Files[0]);
                    foreach (var file in exact.Files)
                        chooser.Items.Add(T($"{file.Label}  ·  +{file.Additions} / −{file.Removals}  ·  {file.Hunks} hunks",
                            $"{file.Label}  ·  +{file.Additions} / −{file.Removals}  ·  {file.Hunks} blocchi") + SavedModeNote(file));
                    chooser.SelectedIndex = fileScope.SelectedIndex > 0 ? fileScope.SelectedIndex - 1 : -1;
                }
                finally
                {
                    settingChoice = false;
                    UpdateChoice();
                }
            };
            static string SavedModeNote(CodingHunkReviewPlanner.SavedDiffFileChange file) =>
                file.SavedExecutableAfterChange switch
                {
                    true => T("  ·  Saved mode 100644 → 100755 (executable bit added)",
                        "  ·  Modalità salvata 100644 → 100755 (bit eseguibile aggiunto)"),
                    false => T("  ·  Saved mode 100755 → 100644 (executable bit removed)",
                        "  ·  Modalità salvata 100755 → 100644 (bit eseguibile rimosso)"),
                    null => string.Empty
                };
            void Clear()
            {
                observed = null;
                show.IsEnabled = false;
            }
            panel.Collapsed += (_, _) => Clear();
            panel.Unloaded += (_, _) => Clear();
            chooser.SelectionChanged += (_, _) =>
            {
                if (!settingChoice && Owns()) UpdateChoice();
            };
            fileScope.SelectionChanged += (_, _) =>
            {
                if (panel.IsExpanded && Owns()) UpdateChoice();
            };
            show.Click += (_, _) =>
            {
                if (!Owns() || !panel.IsExpanded || !show.IsEnabled || observed is not { } exact
                    || snapshot.NavigationFiles is not { } files || files.Count != exact.Files.Count
                    || fileScope.Items.Count != files.Count + 1
                    || (uint)chooser.SelectedIndex >= (uint)files.Count) return;
                int index = chooser.SelectedIndex;
                if (!string.Equals(files[index].Label, exact.Files[index].Label, StringComparison.Ordinal)
                    || !string.Equals(fileScope.Items[index + 1] as string, files[index].Label, StringComparison.Ordinal)
                    || !Owns()) return;
                // The overview and existing picker use the same immutable
                // ordered projection; no path lookup or new IO is needed.
                fileScope.SelectedIndex = index + 1;
            };
            return panel;
        }

        private static string FormatSavedHunkSide(IReadOnlyList<CodingHunkReviewPlanner.SavedDiffSideLine> rows) =>
            rows.Count == 0 ? T("No lines on this side of the hunk.", "Nessuna riga su questo lato del blocco.")
            : string.Join("\n", rows.Select(line =>
                FormatSavedDiffLineNumber(line.Line) + " | " + line.EscapedSource + "  " + (line.Ending switch
                {
                    CodingHunkReviewPlanner.SavedDiffLineEnding.CrLf => @"\r\n",
                    CodingHunkReviewPlanner.SavedDiffLineEnding.Lf => @"\n",
                    _ => T("[no final newline]", "[senza fine riga finale]")
                })));

        private static string FormatSavedDiffContext(IReadOnlyList<CodingHunkReviewPlanner.SavedDiffContextLine> entries, bool reportedLines = false) =>
            T("Old line | New line | Saved record", "Vecchia riga | Nuova riga | Riga salvata") + "\n"
            + string.Join("\n", entries.Select(entry =>
                (entry.IsMatch ? reportedLines ? T("Reported line: ", "Riga segnalata: ") : T("Match: ", "Risultato: ") : string.Empty)
                + FormatSavedDiffLineNumber(entry.OldLine) + " | " + FormatSavedDiffLineNumber(entry.NewLine) + " | "
                + (entry.EscapedRecord ?? T("[record too long to show in full]", "[riga troppo lunga da mostrare per intero]"))
                + (entry.HasNoFinalNewline ? T(" [no final newline]", " [senza fine riga finale]") : string.Empty)));

        private static string FormatSavedDiffLineNumber(int? value) =>
            value?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "–";

        private async Task ViewSavedCodingDiffAsync(ChatMessage message, Button trigger, string expectedResult, string expectedDiff,
            CodingSavedFindingOffer? finding = null, Func<bool>? ownsFindingOffer = null, WorkflowQueueIdentity? renderedFindingPeer = null)
        {
            ChatSession session = ChatSession.Current;
            if (session.Conversation.IsIncognito || message.CodeTaskId is not string taskId
                || CurrentAnchor() is not XamlRoot anchor) return;
            var ownership = new CodingSelectiveHunkReviewOwnership(session.Conversation, message, taskId, anchor);
            XamlRoot? CurrentAnchor() => IsLoaded && trigger.IsLoaded && ReferenceEquals(XamlRoot, trigger.XamlRoot)
                && IsVisibleSavedDiffTrigger(trigger) ? trigger.XamlRoot : null;
            bool Current() => ownership.Matches(session.Conversation, CurrentAnchor()) && !session.Conversation.IsIncognito
                && (finding is null || ownsFindingOffer?.Invoke() == true);
            // Receipt acquisition has a deadline; an admitted immutable review
            // lasts as long as its exact dialog and owner do.
            using var lifetime = new CancellationTokenSource();
            using var admission = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            admission.CancelAfter(TimeSpan.FromSeconds(5));
            ContentDialog? dialog = null;
            bool reviewClosed = false;
            void Retire()
            {
                ownership.Invalidate();
                try { lifetime.Cancel(); }
                catch (Exception error) when (error is ObjectDisposedException or AggregateException) { }
                void Hide()
                {
                    try { dialog?.Hide(); }
                    catch (InvalidOperationException) { }
                }
                if (DispatcherQueue.HasThreadAccess) Hide();
                else DispatcherQueue.TryEnqueue(Hide);
            }
            void Unload(object sender, RoutedEventArgs args) => Retire();
            session.ConversationChanged += Retire;
            trigger.Unloaded += Unload;
            Unloaded += Unload;
            try
            {
                if (!Current()) return;
                trigger.IsEnabled = false;
                if ((finding is null ? PaRuXServerController.TryReadReviewedCoreIdentity() : renderedFindingPeer) is not { } peer
                    || (finding is not null && PaRuXServerController.TryReadReviewedCoreIdentity() != peer))
                    throw new LocalAiException("The saved diff's local Core is not available.");
                bool OwnsReview() => !reviewClosed && !lifetime.IsCancellationRequested && Current()
                    && PaRuXServerController.TryReadReviewedCoreIdentity() == peer;
                bool OwnsAdmission() => !admission.IsCancellationRequested && OwnsReview();
                // Once the receipt passes admission below, parsing and opening
                // its immutable contents observe only the active review owner.
                void RetireReview() { if (!reviewClosed) Retire(); }

                if (finding is not null)
                {
                    var exactFinding = await finding.ReadOwnedAsync(taskId, expectedResult, expectedDiff, OwnsAdmission,
                        token => AgentOrchestratorClient.ReadReviewedDispatchTaskAsync(peer, taskId, token), admission.Token);
                    if (!OwnsAdmission()) return;
                    if (exactFinding is null)
                    {
                        ShowTransientStatus(T("The exact finding or its file is unavailable in this saved diff. No other file was opened.",
                            "Il risultato esatto o il suo file non è disponibile nel diff salvato. Non è stato aperto un altro file."));
                        return;
                    }
                    dialog = BuildSavedFindingDiffDialog(anchor, exactFinding, finding.Target);
                    if (OwnsReview()) await dialog.ShowAsync();
                    return; // A saved finding never opens the all-file browser or the live worktree.
                }

                AgentTaskDto fresh = await AgentOrchestratorClient.ReadReviewedDispatchTaskAsync(peer, taskId, admission.Token);
                if (!Current()) return;
                if (!OwnsAdmission() || !string.Equals(expectedResult, fresh.ResultJson, StringComparison.Ordinal)
                    || CodingTaskApplyAdmissionPolicy.TryGetSavedInlineDiff(fresh, taskId) is not { } exact
                    || !string.Equals(expectedDiff, exact, StringComparison.Ordinal))
                {
                    ShowTransientStatus(T("The saved diff is no longer confirmed for this task.",
                        "Il diff salvato non è più confermato per questo task."));
                    return;
                }
                var readOnly = AutoId(new TextBox
                {
                    Text = exact, IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap,
                    MaxHeight = 380, FontFamily = new FontFamily("Consolas, Cascadia Code, Courier New")
                }, "Chat_CodingTask_SavedDiff_Text");
                AutomationProperties.SetName(readOnly, T("Saved verification diff", "Diff salvato della verifica"));
                var snapshot = CodingHunkReviewPlanner.ReadSavedDiffSnapshot(exact);
                var files = snapshot?.NavigationFiles;
                var fileScope = AutoId(new ComboBox
                {
                    Header = T("Snapshot file", "File nello snapshot"),
                    Visibility = files is null ? Visibility.Collapsed : Visibility.Visible,
                    HorizontalAlignment = HorizontalAlignment.Stretch
                }, "Chat_CodingTask_SavedDiff_FileScope");
                fileScope.Items.Add(T("All files in the snapshot", "Tutti i file dello snapshot"));
                if (files != null)
                    foreach (var file in files) fileScope.Items.Add(file.Label);
                fileScope.SelectedIndex = 0;

                string? whitespace = CodingHunkReviewPlanner.FormatSavedDiffWhitespace(exact);
                var showWhitespace = new ToggleSwitch
                {
                    Header = T("Show whitespace and line endings", "Mostra spazi invisibili e fine riga")
                };
                AutomationProperties.SetAutomationId(showWhitespace, "Chat_CodingTask_SavedDiff_Whitespace");
                var whitespaceLegend = new TextBlock { TextWrapping = TextWrapping.Wrap };
                var whitespaceText = new TextBlock
                {
                    IsTextSelectionEnabled = false, TextWrapping = TextWrapping.Wrap, FontFamily = readOnly.FontFamily
                };
                var whitespaceView = new ScrollViewer { Content = whitespaceText, MaxHeight = 380 };

                void RenderSavedSnapshotView()
                {
                    bool show = showWhitespace.IsOn && whitespace is not null;
                    showWhitespace.IsEnabled = whitespace is not null;
                    whitespaceText.Text = show ? whitespace! : string.Empty;
                    whitespaceView.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
                    whitespaceLegend.Visibility = show || whitespace is null ? Visibility.Visible : Visibility.Collapsed;
                    whitespaceLegend.Text = whitespace is null
                        ? T("This selection cannot be shown completely in whitespace view.", "Non si può mostrare per intero questa selezione con gli spazi visibili.")
                        : T("Display only, not a patch. Markers describe saved diff records, not live source files. Turn off to select or copy the original records.",
                            "Solo visualizzazione, non è una patch. I marcatori descrivono le righe del diff salvato, non i file attuali. Disattiva per selezionare o copiare le righe originali.");
                    readOnly.Visibility = show ? Visibility.Collapsed : Visibility.Visible;
                }
                showWhitespace.Toggled += (_, _) =>
                {
                    if (!OwnsReview()) { RetireReview(); return; }
                    RenderSavedSnapshotView();
                };
                fileScope.SelectionChanged += (_, _) =>
                {
                    if (!OwnsReview()) { RetireReview(); return; }
                    string selected;
                    if (fileScope.SelectedIndex == 0) selected = exact;
                    else if (files is not null && fileScope.SelectedIndex > 0 && fileScope.SelectedIndex <= files.Count)
                    {
                        var file = files[fileScope.SelectedIndex - 1];
                        selected = exact.Substring(file.Offset, file.Length);
                    }
                    else return;
                    readOnly.Text = selected;
                    readOnly.Select(0, 0);
                    whitespace = CodingHunkReviewPlanner.FormatSavedDiffWhitespace(selected);
                    if (whitespace is null) showWhitespace.IsOn = false;
                    RenderSavedSnapshotView();
                };
                RenderSavedSnapshotView();
                dialog = new ContentDialog
                {
                    XamlRoot = anchor, Title = T("Saved verified diff", "Diff verificato salvato"),
                    CloseButtonText = T("Close", "Chiudi"), DefaultButton = ContentDialogButton.Close,
                    Content = new StackPanel
                    {
                        Spacing = 8,
                        Children =
                        {
                            new TextBlock
                            {
                                Text = T("This is the saved snapshot used for the task verification, not the current working tree. Nothing will be applied.",
                                    "Questo è il diff salvato con la verifica del task, non la copia di lavoro attuale. Non verrà applicato nulla."),
                                TextWrapping = TextWrapping.Wrap
                            },
                            fileScope,
                            new TextBlock
                            {
                                Visibility = snapshot is null ? Visibility.Visible : Visibility.Collapsed,
                                TextWrapping = TextWrapping.Wrap,
                                Text = T("File totals are unavailable for unsupported or incomplete saved diff records.",
                                    "I totali per file non sono disponibili per record del diff salvato non supportati o incompleti.")
                            },
                            showWhitespace,
                            whitespaceLegend,
                            readOnly,
                            whitespaceView
                        }
                    }
                };
                dialog.Closed += (_, _) => reviewClosed = true;
                if (snapshot is not null && dialog.Content is StackPanel snapshotContent)
                {
                    var hunkReview = BuildSavedDiffHunkReview(snapshot, fileScope, OwnsReview, RetireReview, out var openHunk);
                    var searchPanel = BuildSavedDiffChangedSearch(snapshot, fileScope, OwnsReview, RetireReview,
                        exact => openHunk(exact, true));
                    snapshotContent.Children.Insert(1, searchPanel);
                    snapshotContent.Children.Insert(2, BuildSavedDiffSourceLineLocator(snapshot, fileScope,
                        OwnsReview, RetireReview, exact => openHunk(exact, false)));
                    snapshotContent.Children.Insert(3, hunkReview);
                    snapshotContent.Children.Insert(4, BuildSavedDiffFileOverview(snapshot, fileScope, OwnsReview, RetireReview));
                }
                if (OwnsReview()) await dialog.ShowAsync();
            }
            catch (Exception error) when (error is OperationCanceledException or System.Net.Http.HttpRequestException
                or LocalAiException or InvalidOperationException or System.Text.Json.JsonException)
            {
                if (Current()) ShowTransientStatus(T("The saved diff could not be reviewed.",
                    "Non è stato possibile rivedere il diff salvato."));
            }
            finally
            {
                reviewClosed = true;
                session.ConversationChanged -= Retire;
                trigger.Unloaded -= Unload;
                Unloaded -= Unload;
                if (Current()) trigger.IsEnabled = true;
            }
        }

        private bool IsVisibleSavedDiffTrigger(DependencyObject trigger)
        {
            for (DependencyObject? node = trigger; node is not null; node = VisualTreeHelper.GetParent(node))
            {
                if (node is UIElement { Visibility: not Visibility.Visible }) return false;
                if (ReferenceEquals(node, this)) return true;
            }
            return false;
        }

        private bool IsVisibleSavedFindingOwner(DependencyObject origin, StackPanel panel, Border card)
        {
            bool foundPanel = false, foundCard = false;
            for (DependencyObject? node = origin; node is not null; node = VisualTreeHelper.GetParent(node))
            {
                if (node is UIElement { Visibility: not Visibility.Visible }) return false;
                foundPanel |= ReferenceEquals(node, panel);
                foundCard |= foundPanel && ReferenceEquals(node, card);
                if (ReferenceEquals(node, this)) return foundCard;
            }
            return false;
        }

        private static ContentDialog BuildSavedFindingDiffDialog(XamlRoot anchor,
            CodingHunkReviewPlanner.SavedFindingDiff finding, CodingPublishedFindingTarget target)
        {
            var diff = AutoId(new TextBox
            {
                Text = finding.ExactFileDiff, IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap,
                MaxHeight = CodingFindingDiffViewport.HeightFor(anchor.Size.Height), FontFamily = new FontFamily("Consolas, Cascadia Code, Courier New")
            }, "Chat_CodingTask_SavedFinding_ExactFile");
            AutomationProperties.SetName(diff, T("Exact saved finding file diff", "Diff salvato del file esatto segnalato"));
            var context = AutoId(new TextBlock
            {
                TextWrapping = TextWrapping.Wrap,
                Text = finding.ReportedLineContext is { } rows
                    ? FormatSavedDiffContext(rows, reportedLines: true)
                    : T("The complete reported range cannot be located uniquely on the new side of this saved file. The file diff is shown below.",
                        "L’intervallo segnalato non è localizzabile per intero e in modo univoco sul lato nuovo di questo file salvato. Il diff del file è qui sotto.")
            }, "Chat_CodingTask_SavedFinding_Context");
            string range = target.StartLine == target.EndLine ? FormatSavedDiffLineNumber(target.StartLine)
                : FormatSavedDiffLineNumber(target.StartLine) + "–" + FormatSavedDiffLineNumber(target.EndLine);
            return new ContentDialog
            {
                XamlRoot = anchor, Title = T("Finding in saved diff", "Risultato nel diff salvato"),
                CloseButtonText = T("Close", "Chiudi"), DefaultButton = ContentDialogButton.Close,
                Content = new StackPanel
                {
                    Spacing = 8,
                    Children =
                    {
                        new TextBlock { Text = finding.FileLabel, TextWrapping = TextWrapping.Wrap },
                        new TextBlock
                        {
                            Text = T("Reported lines: ", "Righe segnalate: ") + range + ". "
                                + T("These numbers are historical hints, not a match against current source. Nothing will be applied.",
                                    "I numeri si riferiscono alla segnalazione storica, non sono verificati sul codice corrente. Non verrà applicato nulla."),
                            TextWrapping = TextWrapping.Wrap
                        },
                        context,
                        diff
                    }
                }
            };
        }

        private sealed class CodingPublishedReviewRegion(string taskId)
        {
            internal string TaskId { get; } = taskId;
            internal int FindingsPage { get; set; }
            internal bool FindingsOpenOnly { get; set; }
            internal string FindingsFileFilter { get; set; } = string.Empty;
            internal string? FindingsExactFileGroup { get; set; }
            internal TextBox? FindingsFileFilterControl { get; set; }
            internal Button? FindingsClearExactPathControl { get; set; }
        }

        private void UpdateCodingPublishedReviewRegion(StackPanel panel, CodingPublishedReviewRegion region,
            ChatMessage message, AgentTaskDto task, WorkflowQueueIdentity? reviewedTaskPeer = null)
        {
            TextBox? priorFilter = region.FindingsFileFilterControl;
            bool restoreFilterFocus = priorFilter is not null && priorFilter.FocusState != FocusState.Unfocused;
            int selectionStart = restoreFilterFocus ? priorFilter!.SelectionStart : 0;
            int selectionLength = restoreFilterFocus ? priorFilter!.SelectionLength : 0;
            bool restoreExactClearFocus = region.FindingsClearExactPathControl is { } priorClear
                && priorClear.FocusState != FocusState.Unfocused;
            region.FindingsFileFilterControl = null;
            region.FindingsClearExactPathControl = null;
            panel.Children.Clear();
            AppendCodingReviewStatusUi(panel, region, message, task, reviewedTaskPeer);
            panel.Visibility = panel.Children.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
            if (restoreFilterFocus && region.FindingsFileFilterControl is { } filter && filter.Focus(FocusState.Programmatic))
            {
                int start = Math.Clamp(selectionStart, 0, filter.Text.Length);
                filter.Select(start, Math.Clamp(selectionLength, 0, filter.Text.Length - start));
            }
            else if (restoreExactClearFocus
                && region.FindingsClearExactPathControl is { Visibility: Visibility.Visible } clearExact)
                clearExact.Focus(FocusState.Programmatic);
        }

        /// <summary>
        /// Review findings with per-finding state, the parent/child timeline and the "Revert my changes"
        /// action. All three come from the task's additive review status document; nothing is shown when the
        /// task has published none of them. Revert is requested through the desktop-owner API and executed by
        /// the desktop worker on exactly the files the agent wrote.
        /// </summary>
        private void AppendCodingReviewStatusUi(StackPanel panel, CodingPublishedReviewRegion region, ChatMessage message, AgentTaskDto task, WorkflowQueueIdentity? reviewedTaskPeer)
        {
            if (string.IsNullOrWhiteSpace(task.ReviewStatusJson)) return;
            AgentTaskReviewStatusDto? status;
            try
            {
                status = System.Text.Json.JsonSerializer.Deserialize<AgentTaskReviewStatusDto>(
                    task.ReviewStatusJson, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
            }
            catch (System.Text.Json.JsonException) { return; }
            if (status == null) return;

            if (status.Findings is { Count: > 0 } || region.FindingsExactFileGroup is not null)
            {
                var findings = status.Findings ?? [];
                var allPages = new CodingReviewFindingPages(findings.Where(finding => finding != null));
                HashSet<string>? navigableFindingIds = CodingTaskApplyAdmissionPolicy.CanApply(task, message.CodeTaskId)
                    ? CodingPublishedFindingTarget.UniquePublishedIds(findings) : null;
                string? findingSavedDiff = navigableFindingIds is { Count: > 0 }
                    ? CodingTaskApplyAdmissionPolicy.TryGetSavedInlineDiff(task, message.CodeTaskId) : null;
                CodingReviewFindingPages? openPages = null;
                CodingReviewFindingPages CurrentPages() =>
                    (region.FindingsOpenOnly ? openPages ??= allPages.OnlyOpen() : allPages)
                        .FilterByFile(region.FindingsFileFilter)
                        .FilterByExactFileGroup(region.FindingsExactFileGroup);
                var pages = CurrentPages();
                var findingsStack = new StackPanel { Spacing = 2, Margin = new Thickness(0, 4, 0, 4) };
                findingsStack.Children.Add(new TextBlock
                {
                    Text = T("Review findings (", "Risultati revisione (") + allPages.OpenCount + T(" open of ", " aperti su ") + allPages.Total + ")",
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                    FontSize = 12
                });
                var filter = AutoId(new TextBox
                {
                    Header = T("Filter findings by file", "Filtra risultati per file"),
                    PlaceholderText = T("Type part of a file path", "Scrivi parte del percorso"),
                    Text = region.FindingsFileFilter,
                    MaxLength = CodingReviewFindingPages.MaximumFileFilterLength
                }, "CodingTask_Findings_FileFilter");
                region.FindingsFileFilterControl = filter;
                var reset = AutoId(new Button { Content = T("Clear file filter", "Azzera filtro file") },
                    "CodingTask_Findings_ClearFileFilter");
                var filters = new StackPanel { Spacing = 2 };
                filters.Children.Add(filter);
                filters.Children.Add(reset);
                var openOnly = AutoId(new CheckBox
                {
                    Content = T("Open findings only", "Solo risultati aperti"),
                    IsChecked = region.FindingsOpenOnly
                }, "CodingTask_Findings_OpenOnly");
                filters.Children.Add(openOnly);
                var exactFileLabel = AutoId(new TextBlock { TextWrapping = TextWrapping.Wrap },
                    "CodingTask_Findings_ExactFile");
                AutomationProperties.SetLiveSetting(exactFileLabel, AutomationLiveSetting.Polite);
                filters.Children.Add(exactFileLabel);
                var clearExactFile = AutoId(new Button
                {
                    Content = T("Clear exact path", "Azzera percorso esatto")
                }, "CodingTask_Findings_ClearExactFile");
                region.FindingsClearExactPathControl = clearExactFile;
                filters.Children.Add(clearExactFile);
                findingsStack.Children.Add(filters);

                int page = pages.ClampPage(region.FindingsPage);
                var range = AutoId(new TextBlock { FontSize = 11, TextWrapping = TextWrapping.Wrap },
                    "CodingTask_Findings_Range");
                AutomationProperties.SetLiveSetting(range, AutomationLiveSetting.Polite);
                findingsStack.Children.Add(range);
                var previous = AutoId(new Button { Content = T("Previous findings", "Risultati precedenti") },
                    "CodingTask_Findings_Previous");
                var next = AutoId(new Button { Content = T("Next findings", "Risultati successivi") },
                    "CodingTask_Findings_Next");
                var paging = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
                paging.Children.Add(previous);
                paging.Children.Add(next);
                findingsStack.Children.Add(paging);
                var rows = new StackPanel { Spacing = 2 };
                findingsStack.Children.Add(rows);

                void RenderFindingPage()
                {
                    region.FindingsPage = page;
                    IReadOnlyList<AgentReviewFindingStatusDto> visible = pages.GetPage(page);
                    rows.Children.Clear();
                    var filesOnPage = new HashSet<string>(StringComparer.Ordinal);
                    foreach (AgentReviewFindingStatusDto finding in visible)
                    {
                        string line = "[" + finding.State + "] " + finding.Severity + "  " + finding.File + ":" + finding.StartLine
                            + (finding.EndLine > finding.StartLine ? "-" + finding.EndLine : string.Empty) + "  " + finding.Message;
                        if (!string.IsNullOrWhiteSpace(finding.OutdatedReason)) line += "  (" + finding.OutdatedReason + ")";
                        rows.Children.Add(new TextBlock
                        {
                            Text = line,
                            FontSize = 11,
                            TextWrapping = TextWrapping.Wrap,
                            Opacity = finding.State == "fixed" ? 0.6 : 0.9
                        });
                        if (region.FindingsExactFileGroup is null && finding.File is { } publishedPath
                            && filesOnPage.Add(publishedPath)
                            && CodingReviewFindingPages.DisplayExactFileGroup(publishedPath) is { } displayPath)
                        {
                            var showFile = AutoId(new Button
                            {
                                Content = T("Show findings for this exact path", "Mostra i risultati per questo percorso esatto"),
                                Padding = new Thickness(10, 4, 10, 4)
                            }, "CodingTask_Findings_OnlyThisPath");
                            SetCodingActionHelp(showFile, displayPath);
                            showFile.Click += (_, _) =>
                            {
                                if (!showFile.IsLoaded || !ReferenceEquals(region.FindingsFileFilterControl, filter)
                                    || !rows.Children.Contains(showFile) || region.FindingsExactFileGroup is not null) return;
                                region.FindingsExactFileGroup = publishedPath;
                                ApplyFindingFilters();
                                clearExactFile.Focus(FocusState.Programmatic);
                            };
                            rows.Children.Add(showFile);
                        }
                        if (navigableFindingIds is not null && task.ReviewStatusJson is { } observedReview
                            && CodingPublishedFindingTarget.From(finding, navigableFindingIds) is { } target)
                        {
                            var preview = AutoId(new Button
                            {
                                Content = T("View finding file diff", "Vedi diff del file segnalato"),
                                Padding = new Thickness(10, 4, 10, 4)
                            }, "CodingTask_Findings_ViewDiff");
                            SetCodingActionHelp(preview, T(
                                "Read only. Opens the exact tracked file's verified changes. Published lines may be out of date.",
                                "Sola lettura. Mostra le modifiche verificate del file tracciato esatto. Le righe segnalate potrebbero non essere aggiornate."));
                            preview.Click += async (_, _) =>
                                await ReviewSingleFileHunksAsync(message, preview, target, observedReview);
                            rows.Children.Add(preview);
                            if (findingSavedDiff is { } savedDiff && task.ResultJson is { } observedResult
                                && reviewedTaskPeer is { } renderedPeer
                                && PaRuXServerController.TryReadReviewedCoreIdentity() == renderedPeer)
                            {
                                var savedFinding = AutoId(new Button
                                {
                                    Content = T("View finding in saved diff", "Vedi risultato nel diff salvato"),
                                    Padding = new Thickness(10, 4, 10, 4)
                                }, "CodingTask_Findings_ViewSavedDiff");
                                SetCodingActionHelp(savedFinding, T(
                                    "Read only. Opens the exact file in the task's saved verification diff without the worktree.",
                                    "Sola lettura. Mostra il file esatto nel diff salvato durante la verifica, senza aprire la copia di lavoro."));
                                var offer = new CodingSavedFindingOffer(finding.Id, target, observedReview);
                                bool OwnsSavedOffer() => savedFinding.IsLoaded
                                    && ReferenceEquals(region.FindingsFileFilterControl, filter)
                                    && rows.Children.Contains(savedFinding)
                                    && _codingTaskCards.TryGetValue(message, out Border? currentCard)
                                    && IsVisibleSavedFindingOwner(savedFinding, panel, currentCard);
                                savedFinding.Click += async (_, _) =>
                                    await ViewSavedCodingDiffAsync(message, savedFinding, observedResult, savedDiff, offer, OwnsSavedOffer, renderedPeer);
                                rows.Children.Add(savedFinding);
                            }
                        }
                    }

                    int offset = page * CodingReviewFindingPages.PageSize;
                    string? selectedPath = CodingReviewFindingPages.DisplayExactFileGroup(region.FindingsExactFileGroup);
                    exactFileLabel.Text = selectedPath is null ? string.Empty
                        : T("Exact reported path: ", "Percorso segnalato esatto: ") + selectedPath;
                    exactFileLabel.Visibility = clearExactFile.Visibility = region.FindingsExactFileGroup is null
                        ? Visibility.Collapsed : Visibility.Visible;
                    bool filtered = region.FindingsExactFileGroup is not null || region.FindingsOpenOnly
                        || !string.IsNullOrWhiteSpace(region.FindingsFileFilter);
                    range.Text = visible.Count == 0
                        ? filtered ? T("No findings match these filters.", "Nessun risultato corrisponde ai filtri.")
                            : T("No findings can be displayed.", "Nessun risultato visualizzabile.")
                        : T("Showing ", "Risultati ") + (offset + 1) + "–" + (offset + visible.Count)
                            + T(" of ", " di ") + pages.Total
                            + (filtered ? T(" matching findings (open first)", " corrispondenti (prima quelli aperti)")
                                : T(" (open first)", " (prima quelli aperti)"));
                    reset.IsEnabled = region.FindingsFileFilter.Length > 0;
                    paging.Visibility = pages.PageCount > 1 ? Visibility.Visible : Visibility.Collapsed;
                    previous.IsEnabled = page > 0;
                    next.IsEnabled = page + 1 < pages.PageCount;
                }

                previous.Click += (_, _) => { if (page > 0) { page--; RenderFindingPage(); } };
                next.Click += (_, _) => { if (page + 1 < pages.PageCount) { page++; RenderFindingPage(); } };
                filter.TextChanged += (_, _) =>
                {
                    region.FindingsFileFilter = filter.Text;
                    ApplyFindingFilters();
                };
                void ApplyFindingFilters()
                {
                    pages = CurrentPages();
                    page = 0;
                    RenderFindingPage();
                }
                openOnly.Checked += (_, _) => { region.FindingsOpenOnly = true; ApplyFindingFilters(); };
                openOnly.Unchecked += (_, _) => { region.FindingsOpenOnly = false; ApplyFindingFilters(); };
                clearExactFile.Click += (_, _) =>
                {
                    if (!clearExactFile.IsLoaded || !ReferenceEquals(region.FindingsFileFilterControl, filter)
                        || region.FindingsExactFileGroup is null) return;
                    region.FindingsExactFileGroup = null;
                    filter.Focus(FocusState.Programmatic);
                    ApplyFindingFilters();
                };
                reset.Click += (_, _) =>
                {
                    filter.Text = string.Empty;
                    filter.Focus(FocusState.Programmatic);
                };
                RenderFindingPage();
                panel.Children.Add(AutoId(findingsStack, "CodingTask_Findings_List"));
            }

            if (status.ChildTimeline.Count > 0)
            {
                var timelineStack = new StackPanel { Spacing = 2, Margin = new Thickness(0, 4, 0, 4) };
                timelineStack.Children.Add(new TextBlock
                {
                    Text = T("Delegated work timeline", "Cronologia attività delegate"),
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                    FontSize = 12
                });
                foreach (AgentChildTimelineLineDto entry in status.ChildTimeline.TakeLast(20))
                {
                    timelineStack.Children.Add(new TextBlock
                    {
                        Text = entry.AtUtc.ToLocalTime().ToString("HH:mm:ss") + "  " + entry.Kind + "  " + entry.Subject
                            + (string.IsNullOrWhiteSpace(entry.Detail) ? string.Empty : " - " + entry.Detail),
                        FontFamily = new FontFamily("Consolas, Cascadia Code, Courier New"),
                        FontSize = 11,
                        TextWrapping = TextWrapping.Wrap,
                        Opacity = 0.85
                    });
                }
                panel.Children.Add(AutoId(timelineStack, "CodingTask_Timeline"));
            }

            AgentOwnChangeRevertStateDto? revert = status.Revert;
            if (revert is { Offered: true } || revert is { Completed: true })
            {
                if (revert.Completed)
                {
                    panel.Children.Add(new TextBlock
                    {
                        Text = T("Agent changes reverted: ", "Modifiche dell'agente ripristinate: ") + string.Join(", ", revert.Items.Select(i => i.Path + " (" + i.Outcome + ")")),
                        FontSize = 11,
                        TextWrapping = TextWrapping.Wrap,
                        Opacity = 0.85
                    });
                }
                else
                {
                    var revertButton = AutoId(new Button
                    {
                        Content = revert.Requested ? T("Reverting...", "Ripristino in corso...") : T("Revert my changes", "Ripristina le mie modifiche"),
                        Padding = new Thickness(12, 4, 12, 4),
                        IsEnabled = !revert.Requested
                    }, "CodingTask_Revert_Button");
                    SetCodingActionHelp(revertButton, T(
                        $"Verification failed. Undo changes only in the {revert.OwnChangedFiles} file(s) the agent changed; your own edits are never touched.",
                        $"Verifica non riuscita. Annulla solo le modifiche dell'agente ({revert.OwnChangedFiles} file); le tue modifiche non vengono toccate."));
                    revertButton.Click += async (_, _) =>
                    {
                        revertButton.IsEnabled = false;
                        try
                        {
                            await AgentOrchestratorClient.Current.RequestRevertOwnChangesAsync(message.CodeTaskId!, CancellationToken.None);
                            revertButton.Content = T("Reverting...", "Ripristino in corso...");
                            ShowTransientStatus(T("Reverting the agent's changes.", "Ripristino delle modifiche dell'agente in corso."));
                        }
                        catch (Exception ex)
                        {
                            Log.Write("Revert agent changes request failed: " + ex);
                            ShowTransientStatus(UserFailureRecoveryMapper.Map(ex, T("Reverting the agent's changes failed", "Ripristino delle modifiche dell'agente non riuscito")).FormatStatusLine());
                            revertButton.IsEnabled = true;
                        }
                    };
                    panel.Children.Add(revertButton);
                }
            }
        }

        private async Task PickCodeFolderAndLaunchAsync(ChatMessage message, Border card)
        {
            try
            {
                string? root = await CodeHandoffService.ChooseRepositoryAsync(ProjectWorkspaceSession.Current.ProjectId);
                if (!string.IsNullOrWhiteSpace(root) && Directory.Exists(root))
                {
                    RefreshCodeFolderLabel();
                    RefreshCodingTaskCardUi(message, card);
                    await AutoLaunchCodingTaskAsync(message, card);
                }
            }
            catch (Exception ex)
            {
                Log.Write("Pick code folder failed: " + ex);
                ShowTransientStatus(UserFailureRecoveryMapper.MapFolderSelection(ex).FormatStatusLine());
            }
        }

        private async Task PickCodeFolderAndBindAsync(ChatMessage message, Border card)
        {
            try
            {
                string? chosen = await CodeHandoffService.ChooseRepositoryAsync(ProjectWorkspaceSession.Current.ProjectId);
                if (!string.IsNullOrWhiteSpace(chosen) && Directory.Exists(chosen))
                {
                    CodingWorkspaceBindingResult result = CodingTaskSandboxWorkspacePolicy.BindSandboxTaskToRepository(message, chosen);
                    if (result.Success)
                    {
                        ChatSession.Current.Persist();
                        RefreshCodeFolderLabel();
                        RefreshCodingTaskCardUi(message, card);
                        ShowTransientStatus(result.Message);
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Write("Bind code folder failed: " + ex);
                UserFailureGuidance guidance = UserFailureRecoveryMapper.MapFolderSelection(ex);
                ShowTransientStatus(guidance.FormatStatusLine());
            }
        }

        

        

        private static string? ResolvePreferredCodingRoot()
        {
            string? objective = ChatSession.Current.Conversation.Messages
                .LastOrDefault(candidate => string.Equals(candidate.Role, "user", StringComparison.OrdinalIgnoreCase))
                ?.Content;
            string? explicitPath = CodingTaskIntent.ExtractExplicitWindowsPath(objective);
            if (!string.IsNullOrWhiteSpace(explicitPath) && Directory.Exists(explicitPath))
                return explicitPath;

            string? projectRoot = !string.IsNullOrWhiteSpace(ProjectWorkspaceSession.Current.ProjectId)
                ? ProjectWorkspaceSession.Current.RepositoryRoot
                : null;
            string? configured = SettingsStore.Current.Data.AgentCodingWorkspaceRoot;

            return CodingTaskSandboxWorkspacePolicy.ResolveEffectiveCodingRoot(
                explicitPath,
                projectRoot,
                configured,
                fallbackToDefaultSandbox: true);


        }

        private async Task AutoLaunchCodingTaskAsync(ChatMessage message, Border card)
        {
            try
            {
                ShowTransientStatus(T("Starting PaRuX Coding Agent on the project…", "Avvio di PaRuX Coding Agent sul progetto in corso…"));
                Conversation conversation = ChatSession.Current.Conversation;
                string? permissionMode = await ChooseCodingRunPermissionModeAsync(conversation);
                if (permissionMode == null)
                {
                    ShowTransientStatus(T("Coding task cancelled.", "Attività di codice annullata."));
                    _autoLaunchingCodingTasks.Remove(message);
                    RefreshCodingTaskCardUi(message, card);
                    return;
                }
                CodeHandoffResult result = await CodeHandoffService
                    .PrepareAndLaunchAsync(conversation, permissionMode);
                if (result.Cancelled)
                {
                    ShowTransientStatus(T("Coding task cancelled.", "Attività di codice annullata."));
                    _autoLaunchingCodingTasks.Remove(message);
                    RefreshCodingTaskCardUi(message, card);
                    return;
                }

                message.CodeTaskId = result.TaskId;
                message.CodeWorkspacePath = result.WorkspacePath;
                ChatSession.Current.Persist();
                ShowTransientStatus(T("PaRuX Coding Agent started.", "PaRuX Coding Agent avviato."));

                StartCodingTaskMonitoring(message, card);
            }
            catch (Exception ex)
            {
                Log.Write("Auto-launch coding task failed: " + ex);
                UserFailureGuidance guidance = UserFailureRecoveryMapper.MapCodingTaskLaunch(ex);
                ShowTransientStatus(guidance.FormatStatusLine());
                _autoLaunchingCodingTasks.Remove(message);
                RefreshCodingTaskCardUi(message, card);
            }
        }

        private async Task<string?> ChooseCodingRunPermissionModeAsync(Conversation conversation)
        {
            var picker = new ComboBox { MinWidth = 260, HorizontalAlignment = HorizontalAlignment.Stretch };
            picker.Items.Add(new ComboBoxItem { Content = T("Ask (default) — approve commands and file changes", "Chiedi (predefinito) — approva comandi e modifiche ai file"), Tag = CodingAgentPermissionMode.Ask });
            picker.Items.Add(new ComboBoxItem { Content = T("Bypass — no approval prompts; the agent changes files and runs commands on its own", "Bypass — nessuna richiesta di approvazione; l'agente modifica i file ed esegue i comandi da solo"), Tag = CodingAgentPermissionMode.Bypass });
            picker.Items.Add(new ComboBoxItem { Content = T("Plan — read-only actions", "Pianifica — solo azioni di lettura"), Tag = CodingAgentPermissionMode.Plan });
            string current = CodingAgentPermissionMode.NormalizeStored(conversation.CodingRunPermissionMode);
            picker.SelectedIndex = current switch
            {
                CodingAgentPermissionMode.Bypass => 1,
                CodingAgentPermissionMode.Plan => 2,
                _ => 0
            };

            var content = new StackPanel { Spacing = 8 };
            content.Children.Add(new TextBlock
            {
                Text = T("Choose permissions for coding tasks in this conversation. This choice does not change other conversations or global settings.", "Scegli le autorizzazioni per le attività di codice in questa conversazione. Questa scelta non modifica le altre conversazioni né le impostazioni globali."),
                TextWrapping = TextWrapping.Wrap
            });
            content.Children.Add(picker);

            var dialog = new ContentDialog
            {
                XamlRoot = XamlRoot,
                Title = T("Coding run permissions", "Autorizzazioni esecuzione codice"),
                Content = content,
                PrimaryButtonText = T("Start coding", "Avvia codice"),
                CloseButtonText = T("Cancel", "Annulla"),
                DefaultButton = ContentDialogButton.Primary
            };
            AutomationProperties.SetAutomationId(dialog, "parux-coding-permission-mode-dialog");
            if (await dialog.ShowAsync() != ContentDialogResult.Primary
                || picker.SelectedItem is not ComboBoxItem item
                || item.Tag is not string selected)
                return null;

            string normalized = CodingAgentPermissionMode.NormalizeStored(selected);
            conversation.CodingRunPermissionMode = normalized;
            ChatSession.Current.Persist();
            return normalized;
        }

        private void StartCodingTaskMonitoring(ChatMessage message, Border card)
        {
            if (string.IsNullOrWhiteSpace(message.CodeTaskId)) return;
            string taskId = message.CodeTaskId;

            if (_activeCodingMonitors.ContainsKey(taskId)) return;
            var cts = new CancellationTokenSource();
            _activeCodingMonitors[taskId] = cts;

            _ = Task.Run(async () =>
            {
                string? cachedDiff = null;
                string? cachedDiffWorkspace = null;
                CodingReviewCardObservation? lastObservation = null;
                WorkflowQueueIdentity? lastReviewedTaskPeer = null;
                while (!cts.IsCancellationRequested)
                {
                    try
                    {
                        AgentTaskDto task = await AgentOrchestratorClient.Current.GetAsync(taskId, cts.Token).ConfigureAwait(false);
                        WorkflowQueueIdentity? reviewedTaskPeer = null;
                        if (CodingTaskApplyAdmissionPolicy.TryGetSavedInlineDiff(task, taskId) is not null
                            && !string.IsNullOrWhiteSpace(task.ReviewStatusJson)
                            && PaRuXServerController.TryReadReviewedCoreIdentity() is { } observedPeer)
                        {
                            try
                            {
                                AgentTaskDto reviewed = await AgentOrchestratorClient.ReadReviewedDispatchTaskAsync(
                                    observedPeer, taskId, cts.Token).ConfigureAwait(false);
                                if (PaRuXServerController.TryReadReviewedCoreIdentity() == observedPeer
                                    && CodingSavedFindingOffer.MatchesRenderedReview(task, reviewed, taskId))
                                {
                                    task = reviewed;
                                    reviewedTaskPeer = observedPeer;
                                }
                            }
                            catch (Exception ex) when (!cts.IsCancellationRequested &&
                                ex is LocalAiException or System.Net.Http.HttpRequestException or System.Text.Json.JsonException or OperationCanceledException)
                            {
                                // Keep ordinary review controls; do not attest a generic observation.
                            }
                        }
                        AgentTaskLogListResponse logs = await AgentOrchestratorClient.Current.GetLogsAsync(taskId, cts.Token).ConfigureAwait(false);
                        AgentUserQuestionStateDto? question = null;

                        if (AgentRunWaitPolicy.IsPausedForUserAnswer(task.Status, task.Stage))
                        {
                            question = await AgentOrchestratorClient.Current.GetUserQuestionStateAsync(taskId, cts.Token).ConfigureAwait(false);
                        }

                        if (string.Equals(task.Status, AgentTaskStatus.Completed, StringComparison.OrdinalIgnoreCase) && cachedDiff == null)
                        {
                            string? worktree = await ResolveTaskWorktreeAsync(taskId).ConfigureAwait(false);
                            if (!string.IsNullOrWhiteSpace(worktree) && Directory.Exists(worktree))
                            {
                                // Bind the presented file selection to the exact Core-verified
                                // state observed on both sides of the read-only summary.
                                string? verified = CodingTaskApplyAdmissionPolicy.TryGetVerifiedWorkspaceFingerprint(task, taskId);
                                string? before = verified is null ? null : await CodingWorkspaceVerificationFingerprint
                                    .CaptureAsync(worktree, cts.Token).ConfigureAwait(false);
                                CodeHandoffCheckResult check = await CodeHandoffService.CheckResultAsync(worktree).ConfigureAwait(false);
                                cachedDiff = check.DiffStat;
                                if (check.HasChanges && CodingTaskApplyAdmissionPolicy.MatchesVerifiedWorkspace(verified, before))
                                {
                                    string? after = await CodingWorkspaceVerificationFingerprint
                                        .CaptureAsync(worktree, cts.Token).ConfigureAwait(false);
                                    cachedDiffWorkspace = CodingTaskReviewModel.BindWorkspaceObservation(verified, before, after);
                                }
                            }
                        }

                        AgentTaskLogEntryDto? lastLog = logs.Logs.LastOrDefault();
                        string uiSignature = string.Join("|",
                            task.Status,
                            task.Stage,
                            task.ProgressPercent,
                            logs.Logs.Count,
                            lastLog?.TimestampUtc.Ticks ?? 0,
                            lastLog?.Message ?? string.Empty,
                            question?.PendingQuestion?.Id ?? string.Empty,
                            cachedDiff ?? string.Empty,
                            cachedDiffWorkspace ?? string.Empty);
                        var observation = CodingReviewCardObservation.Capture(uiSignature, task.ReviewStatusJson);
                        CodingReviewRefreshKind change = reviewedTaskPeer == lastReviewedTaskPeer
                            ? observation.ChangeFrom(lastObservation) : CodingReviewRefreshKind.WholeCard;
                        if (change != CodingReviewRefreshKind.Unchanged)
                        {
                            string? displayed = cachedDiff;
                            string? displayedWorkspace = cachedDiffWorkspace;
                            if (_dispatcher.TryEnqueue(() =>
                            {
                                if (cts.IsCancellationRequested || !string.Equals(task.Id, taskId, StringComparison.Ordinal)
                                    || !string.Equals(message.CodeTaskId, taskId, StringComparison.Ordinal)
                                    || !_codingTaskCards.TryGetValue(message, out Border? currentCard)
                                    || !ReferenceEquals(card, currentCard)
                                    || !ChatSession.Current.Conversation.Messages.Any(item => ReferenceEquals(item, message)))
                                    return;

                                if (change == CodingReviewRefreshKind.ReviewOnly && card.Child is StackPanel owner
                                    && owner.Children.LastOrDefault() is StackPanel review
                                    && review.Tag is CodingPublishedReviewRegion region
                                    && string.Equals(region.TaskId, taskId, StringComparison.Ordinal))
                                    UpdateCodingPublishedReviewRegion(review, region, message, task, reviewedTaskPeer);
                                else
                                    RefreshCodingTaskCardUi(message, card, task, logs, question, displayed, displayedWorkspace, reviewedTaskPeer);
                            }))
                            {
                                lastObservation = observation;
                                lastReviewedTaskPeer = reviewedTaskPeer;
                            }
                        }

                        if (AgentTaskStatus.Terminal.Contains(task.Status))
                        {
                            _activeCodingMonitors.Remove(taskId);
                            break;
                        }
                    }
                    catch (OperationCanceledException) { break; }
                    catch (Exception ex)
                    {
                        Log.Write("Coding task monitor error for " + taskId + ": " + ex.Message);
                    }

                    try { await Task.Delay(1500, cts.Token).ConfigureAwait(false); }
                    catch (OperationCanceledException) { break; }
                }
            });
        }

        private async Task StopCodingTaskAsync(ChatMessage message, Button stopButton)
        {
            if (string.IsNullOrWhiteSpace(message.CodeTaskId)) return;
            stopButton.IsEnabled = false;
            try
            {
                await AgentOrchestratorClient.Current.CancelAsync(message.CodeTaskId, CancellationToken.None);
                ShowTransientStatus(T("Cancellation requested for task ", "Richiesta di annullamento inviata per l'attività ") + message.CodeTaskId + ".");
            }
            catch (Exception ex)
            {
                Log.Write("Stop coding task failed: " + ex);
                UserFailureGuidance guidance = UserFailureRecoveryMapper.MapCodingTaskCancel(ex, message.CodeTaskId);
                ShowTransientStatus(guidance.FormatStatusLine());
            }
            finally
            {
                stopButton.IsEnabled = true;
            }
        }

        private static async Task<string?> FingerprintReviewedTaskDiffAsync(
            AgentRepositorySetDto authorities, string worktree, bool multiMode,
            CancellationToken cancellationToken)
        {
            if (authorities == null || string.IsNullOrWhiteSpace(worktree))
                return null;
            if (multiMode)
            {
                if (!CodingWorkspaceGitLayoutPolicy.TrySelect(worktree, 16,
                        out IReadOnlyList<(string Alias, string Root)> selected)
                    || selected.Count != authorities.Repositories.Count)
                    return null;
                var owned = new HashSet<string>(
                    authorities.Repositories.Select(item => item.Alias),
                    StringComparer.OrdinalIgnoreCase);
                if (owned.Count != authorities.Repositories.Count
                    || selected.Any(item => !owned.Contains(item.Alias)))
                    return null;
            }
            else if (authorities.Repositories.Count != 1)
                return null;

            // This is the exact state receipt used by the agent and Core
            // handoff, including each repository's HEAD and bounded untracked
            // content. Recompute again *inside* ApplyAsync, not only here.
            return await CodingWorkspaceVerificationFingerprint.CaptureAsync(
                worktree, cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// Core approval plus the Git-state fingerprint that Core verified for this task. The reviewed diff
        /// must reproduce that fingerprint before any user repository is written.
        /// </summary>
        private async Task<(bool Approved, string? VerifiedFingerprint)> GetFreshCodingTaskApplyApprovalAsync(string taskId)
        {
#if DEBUG
            if (IsCompletedCodingTaskApplyUiTestFixture(taskId))
                return (true, null); // Explicit, compiled-out Release-only UI fixture.
#endif
            AgentTaskDto current = await AgentOrchestratorClient.Current
                .GetAsync(taskId, CancellationToken.None).ConfigureAwait(false);
            return (CodingTaskApplyAdmissionPolicy.CanApply(current, taskId),
                CodingTaskApplyAdmissionPolicy.TryGetVerifiedWorkspaceFingerprint(current, taskId));
        }

        private async Task ApplyReviewedChangesAsync(ChatMessage message, CodingTaskReviewModel reviewModel, Button applyButton, Button? undoButton = null)
        {
            ChatSession session = ChatSession.Current;
            if (message.CodeTaskId is not string taskId || string.IsNullOrWhiteSpace(taskId)
                || CurrentAnchor() is not XamlRoot anchor)
                return;
            var ownership = new CodingSelectiveHunkReviewOwnership(session.Conversation, message, taskId, anchor);
            XamlRoot? CurrentAnchor() => IsLoaded && applyButton.IsLoaded && ReferenceEquals(XamlRoot, applyButton.XamlRoot)
                ? applyButton.XamlRoot : null;
            bool IsCurrent() => ownership.Matches(session.Conversation, CurrentAnchor());
            bool ReviewModelStillCurrent() =>
                _codingTaskReviewModels.TryGetValue(message, out CodingTaskReviewModel? current)
                && ReferenceEquals(reviewModel, current);
            void ShowReviewChanged() => ShowTransientStatus(T(
                "The file review changed or is no longer available. Open it again before applying.",
                "La revisione dei file è cambiata o non è più disponibile. Riaprila prima di applicare."));
            void OnAnchorUnloaded(object sender, RoutedEventArgs args) => ownership.Invalidate();

            // Navigation or an unloaded card invalidates this confirmation even if the user later returns.
            session.ConversationChanged += ownership.Invalidate;
            applyButton.Unloaded += OnAnchorUnloaded;
            Unloaded += OnAnchorUnloaded;
            bool tookApplyLatch = false;
            bool applied = false;
            try
            {
                if (!IsCurrent()) return;
                if (!ReviewModelStillCurrent())
                {
                    ShowReviewChanged();
                    return;
                }
                tookApplyLatch = true;
                applyButton.IsEnabled = false;
                (bool admitted, string? initialVerifiedFingerprint) = await GetFreshCodingTaskApplyApprovalAsync(taskId);
                if (!IsCurrent()) return;
                if (!admitted)
                {
                    ShowTransientStatus(T("Apply blocked: the task is not verified by Core with accepted tests.", "Applicazione bloccata: l'attività non è verificata da Core con test superati."));
                    return;
                }
#if DEBUG
                bool applyUiTestFixture = IsCompletedCodingTaskApplyUiTestFixture(taskId);
#endif
                string? worktree = await ResolveTaskWorktreeAsync(taskId);
                if (!IsCurrent()) return;
                if (string.IsNullOrWhiteSpace(worktree) || !Directory.Exists(worktree))
                {
                    ShowTransientStatus(T("No worktree available to apply for this task.", "Nessun worktree disponibile da applicare per questa attività."));
                    return;
                }

                AgentRepositorySetDto repositories;
#if DEBUG
                string? fixtureRepository = applyUiTestFixture
                    ? Environment.GetEnvironmentVariable("PARUX_UI_TEST_CODING_APPLY_REPOSITORY")
                    : null;
                if (applyUiTestFixture && !string.IsNullOrWhiteSpace(fixtureRepository))
                    repositories = new AgentRepositorySetDto
                    {
                        TaskId = taskId,
                        Repositories = new List<AgentRepositoryAuthorityDto>
                        {
                            new() { Alias = "primary", WorkspaceRoot = fixtureRepository, IsPrimary = true }
                        }
                    };
                else
#endif
                    repositories = await AgentOrchestratorClient.Current
                        .GetRepositorySetAsync(taskId, CancellationToken.None);
                if (!IsCurrent()) return;
                bool multiMode = repositories.Repositories.Count > 1;
                string reviewText;

                if (multiMode)
                {
                    // Do not display a review summary for a different state than
                    // the one Core verified. Re-check after collecting the summary.
                    string? beforeReview = await FingerprintReviewedTaskDiffAsync(
                        repositories, worktree, multiMode, CancellationToken.None);
                    if (!IsCurrent()) return;
                    if (!CodingTaskApplyAdmissionPolicy.MatchesVerifiedWorkspace(initialVerifiedFingerprint, beforeReview))
                    {
                        ShowTransientStatus(T("The multi-repository workspace no longer matches Core verification. Re-run verification.",
                            "L'area di lavoro multi-repository non corrisponde più alla verifica di Core. Ripeti la verifica."));
                        return;
                    }

                    MultiRepositoryReviewResult multiReview = await MultiRepositoryApplyService.ReviewAsync(
                        repositories, worktree, CancellationToken.None);
                    if (!IsCurrent()) return;
                    if (!multiReview.Success)
                    {
                        ShowTransientStatus(T("Multi-repository review incomplete: ", "Revisione multi-repository incompleta: ") + (multiReview.Error ?? multiReview.Summary));
                        return;
                    }
                    if (!multiReview.HasChanges)
                    {
                        ShowTransientStatus(T("No changes to apply.", "Nessuna modifica da applicare."));
                        return;
                    }
                    reviewText = multiReview.DiffStat;
                }
                else
                {
                    CodeHandoffCheckResult check = await CodeHandoffService.CheckResultAsync(worktree);
                    if (!IsCurrent()) return;
                    if (!check.HasChanges)
                    {
                        ShowTransientStatus(string.IsNullOrWhiteSpace(check.Error)
                            ? T("No changes to apply.", "Nessuna modifica da applicare.")
                            : T("Review incomplete: ", "Revisione incompleta: ") + check.Error);
                        return;
                    }
                    reviewText = check.DiffStat;
                }

                string? reviewedDiffFingerprint = await FingerprintReviewedTaskDiffAsync(
                    repositories, worktree, multiMode, CancellationToken.None);
                if (!IsCurrent()) return;
                if (string.IsNullOrWhiteSpace(reviewedDiffFingerprint)
                    || (multiMode && !CodingTaskApplyAdmissionPolicy.MatchesVerifiedWorkspace(
                        initialVerifiedFingerprint, reviewedDiffFingerprint)))
                {
                    ShowTransientStatus(T("The diff is no longer available for a verifiable review.", "Il diff non è più disponibile per una revisione verificabile."));
                    return;
                }

                bool isShadow = false;
                string targetName = T("original repository", "repository originale");
                string? repositoryRoot = null;
                string? reviewedOriginal = null;
                // The card's explicitly chosen destination is supported for sandbox
                // adoption, but the same card may be rebound while a dialog is open.
                string? reviewedCardWorkspace = message.CodeWorkspacePath;
                if (!multiMode)
                {
                    if (!string.IsNullOrWhiteSpace(reviewedCardWorkspace)
                        && Directory.Exists(reviewedCardWorkspace)
                        && !CodingTaskSandboxWorkspacePolicy.IsDefaultSandboxWorkspace(reviewedCardWorkspace))
                    {
                        repositoryRoot = reviewedCardWorkspace;
                    }
                    else
                    {
                        repositoryRoot = AgentRepositoryApplyAuthority.RequireSinglePrimaryRoot(repositories, taskId);
                    }

                    if (!Directory.Exists(repositoryRoot))
                    {
                        ShowTransientStatus(T("Repository authority is unavailable.", "Autorità del repository non disponibile."));
                        return;
                    }

                    isShadow = ShadowWorkspaceService.IsShadowRepository(repositoryRoot);
                    reviewedOriginal = isShadow ? ShadowWorkspaceService.TryGetOriginalPath(repositoryRoot) : repositoryRoot;
                    if (string.IsNullOrWhiteSpace(reviewedOriginal) || !Directory.Exists(reviewedOriginal))
                    {
                        ShowTransientStatus(T("The review destination is unavailable.", "La destinazione della revisione non è disponibile."));
                        return;
                    }
                    targetName = CodingTaskSandboxWorkspacePolicy.IsDefaultSandboxWorkspace(repositoryRoot) && !isShadow
                        ? T("sandbox workspace", "area di lavoro sandbox")
                        : System.IO.Path.GetFileName(System.IO.Path.TrimEndingDirectorySeparator(reviewedOriginal));
                }

                bool DestinationStillCurrent()
                {
                    if (multiMode) return true;
                    if (repositoryRoot != null && Directory.Exists(repositoryRoot))
                    {
                        string? currentOriginal = ShadowWorkspaceService.IsShadowRepository(repositoryRoot)
                            ? ShadowWorkspaceService.TryGetOriginalPath(repositoryRoot) : repositoryRoot;
                        if (AgentRepositoryApplyAuthority.MatchesReviewedDestination(reviewedCardWorkspace,
                            message.CodeWorkspacePath, reviewedOriginal, currentOriginal) && Directory.Exists(currentOriginal))
                            return true;
                    }
                    ShowTransientStatus(T("The review destination changed. Open the review again before applying.",
                        "La destinazione della revisione è cambiata. Riapri la revisione prima di applicare."));
                    return false;
                }

                string verificationWarning = string.Empty;
                try
                {
                    AgentTaskDto reviewed = await AgentOrchestratorClient.Current.GetAsync(taskId, CancellationToken.None);
                    verificationWarning = CodingVerificationPresentation.For(reviewed.VerificationStatus).ApplyWarning;
                }
                catch (Exception ex)
                {
                    Log.Write("Could not read verification status before apply confirmation: " + ex.Message);
                    verificationWarning = CodingVerificationPresentation.For(null).ApplyWarning;
                }

                if (!IsCurrent() || !DestinationStillCurrent()) return;
                if (!ReviewModelStillCurrent())
                {
                    ShowReviewChanged();
                    return;
                }
                CodingReviewSelection selection = reviewModel.CaptureSelection();
                if (!multiMode && selection.HasFiles
#if DEBUG
                    && !applyUiTestFixture
#endif
                    && (!reviewModel.MatchesWorkspaceObservation(reviewedDiffFingerprint)
                        || !CodingTaskApplyAdmissionPolicy.MatchesVerifiedWorkspace(initialVerifiedFingerprint, reviewedDiffFingerprint)))
                {
                    ShowTransientStatus(T(
                        "The displayed file review does not match the currently verified worktree. Reopen this task review; nothing was applied.",
                        "La lista di file mostrata non corrisponde al worktree verificato. Riapri la revisione del task; nessuna modifica applicata."));
                    return;
                }
                if (multiMode && !selection.AllowsWholeSetApply)
                {
                    ShowTransientStatus(T(
                        "Applying across repositories requires all files. Accept all files or cancel without applying.",
                        "Per applicare le modifiche a più repository devi accettare tutti i file. Accettali tutti oppure annulla senza applicare."));
                    return;
                }
                if (selection.HasFiles && selection.AcceptedPaths.Count == 0)
                {
                    ShowTransientStatus(T("No changes selected to apply.", "Nessuna modifica selezionata da applicare."));
                    return;
                }

                bool SelectionStillCurrent()
                {
                    if (ReviewModelStillCurrent() && selection.Matches(reviewModel.CaptureSelection()))
                        return true;
                    ShowReviewChanged();
                    return false;
                }

                string confirmationText = multiMode
                    ? T("PaRuX will apply all reviewed changes across all repositories as uncommitted local modifications. No git commit or push will be executed.\n\n",
                        "PaRuX applicherà tutte le modifiche revisionate in tutti i repository come modifiche locali non salvate su commit. Nessun git commit o push verrà eseguito.\n\n") + reviewText
                    : selection.HasFiles
                        ? selection.FormatSingleRepositoryConfirmation(targetName, isShadow)
                        : isShadow
                            ? T("Changes will be applied directly to folder '", "Le modifiche verranno applicate direttamente alla cartella '") + targetName + T("'. No git repository will be created in the folder.\n\n", "'. Nessun repository git verrà creato nella cartella.\n\n") + reviewText
                            : T("Changes will be applied to the repository as uncommitted local modifications. No git commit or push will be executed.\n\n", "Le modifiche verranno applicate al repository come modifiche locali non salvate su commit. Nessun git commit o push verrà eseguito.\n\n") + reviewText;

                var confirmation = new ContentDialog
                {
                    XamlRoot = anchor,
                    Title = multiMode ? T("Apply the changes to all repositories?", "Applicare le modifiche a tutti i repository?") : T("Apply the changes to the project?", "Applicare le modifiche al progetto?"),
                    Content = verificationWarning + confirmationText,
                    PrimaryButtonText = T("Apply changes", "Applica modifiche"),
                    CloseButtonText = T("Cancel", "Annulla"),
                    DefaultButton = ContentDialogButton.Primary
                };
                AutoId(confirmation, "Chat_CodingTask_ApplyConfirm_Dialog");
                ContentDialogResult decision = await confirmation.ShowAsync();
                if (!IsCurrent()) return;
                Log.Write("Reviewed coding-task apply confirmation " + taskId + ": " + decision);
                if (decision != ContentDialogResult.Primary) return;
                (bool approvedNow, string? verifiedFingerprint) =
                    await GetFreshCodingTaskApplyApprovalAsync(taskId);
                if (!IsCurrent()) return;
                if (!approvedNow)
                {
                    ShowTransientStatus(T("Apply blocked: task verification status changed.", "Applicazione bloccata: lo stato di verifica dell'attività è cambiato."));
                    return;
                }
                string? currentFingerprint = await FingerprintReviewedTaskDiffAsync(
                    repositories, worktree, multiMode, CancellationToken.None);
                if (!IsCurrent()) return;
                if (currentFingerprint == null
                    || !string.Equals(currentFingerprint, reviewedDiffFingerprint, StringComparison.Ordinal)
                    || (multiMode && !CodingTaskApplyAdmissionPolicy.MatchesVerifiedWorkspace(
                        verifiedFingerprint, currentFingerprint)))
                {
                    ShowTransientStatus(T("Diff changed after review. Please re-review before applying.", "Il diff è cambiato dopo la revisione. Rivedi prima di applicare."));
                    return;
                }

                if (multiMode)
                {
                    if (!SelectionStillCurrent()) return;
                    if (!IsCurrent()) return;
                    MultiRepositoryApplyResult result = await MultiRepositoryApplyService.ApplyAsync(
                        repositories, worktree, CancellationToken.None, reviewedDiffFingerprint);
                    applied = result.Success;
                    if (!IsCurrent()) return;
                    string stats = string.Join("\n\n", result.Repositories
                        .Where(item => item.HasChanges)
                        .Select(item => "[" + item.Alias + "]\n" + item.DiffStat));
                    session.AppendAssistantNotice(
                        "**PaRuX multi-repository apply** — " + result.Message
                        + (string.IsNullOrWhiteSpace(stats) ? string.Empty : "\n\n```\n" + stats + "\n```"));
                    if (!IsCurrent()) return;
                    // Derived from the typed counts, so a partial set is never reported as nothing having changed.
                    ShowTransientStatus(!result.Success
                        ? UserFailureRecoveryMapper.MapCodingApplyResult(result.Message).FormatStatusLine()
                        : result.AppliedCount == 0 && result.AlreadyPresentCount > 0
                            ? T("Changes were already present across repositories: nothing was modified.", "Le modifiche erano già presenti nei vari repository: non è stato modificato nulla.")
                            : result.AppliedCount > 0 && result.AlreadyPresentCount > 0
                                ? T("Changes applied to ", "Modifiche applicate a ") + result.AppliedCount + T(" repositories; ", " repository; ")
                                  + result.AlreadyPresentCount + T(" already present, not modified.", " già presenti, non modificati.")
                                : T("Changes applied successfully as uncommitted local modifications.", "Modifiche applicate con successo come modifiche locali non salvate su commit."));
                }
                else
                {
                    if (repositoryRoot == null || !Directory.Exists(repositoryRoot))
                    {
                        ShowTransientStatus(T("Repository authority is unavailable.", "Autorità del repository non disponibile."));
                        return;
                    }
                    if (!SelectionStillCurrent()) return;
                    if (!IsCurrent() || !DestinationStillCurrent()) return;
                    CodeApplyResult result = await CodeWorktreeApplyService.ApplyAsync(
                        repositoryRoot, worktree, CancellationToken.None, reviewedDiffFingerprint, verifiedFingerprint,
                        selection.HasFiles ? selection.AcceptedPaths : null, taskId: taskId, reviewedOriginalPath: reviewedOriginal);
                    applied = result.Success;
                    if (!IsCurrent()) return;
                    Log.Write("Reviewed coding-task apply " + taskId + ": success=" + result.Success
                        + "; " + result.Message);
                    session.AppendAssistantNotice(
                        "**PaRuX apply** — " + result.Message
                        + (!string.IsNullOrWhiteSpace(result.DiffStat) ? "\n\n```\n" + result.DiffStat + "\n```" : string.Empty));
                    if (!IsCurrent()) return;
                    bool alreadyPresent = result.Success
                        && result.Message.Contains("already present", StringComparison.OrdinalIgnoreCase);
                    ShowTransientStatus(!result.Success
                        ? UserFailureRecoveryMapper.MapCodingApplyResult(result.Message).FormatStatusLine()
                        : alreadyPresent
                            ? T("Changes were already present in the project: nothing was changed.", "Le modifiche erano già presenti nel progetto: non è stato modificato nulla.")
                            : T("Changes applied successfully to the project as uncommitted local changes.", "Modifiche applicate con successo al progetto come modifiche locali non salvate su commit."));
                    if (result.Success && result.UndoId != null && undoButton != null)
                    {
                        // The exact applied patch was kept: offer to reverse it (only works while those files are unchanged).
                        undoButton.Tag = new CodingUndoOffer(message, taskId, result.UndoId);
                        undoButton.IsEnabled = true;
                        undoButton.Visibility = Visibility.Visible;
                    }
                    if (!result.Success && !string.IsNullOrWhiteSpace(result.UnresolvedRecoveryDirectory))
                    {
                        string? originalRoot = ShadowWorkspaceService.TryGetOriginalPath(repositoryRoot);
                        if (string.IsNullOrWhiteSpace(originalRoot))
                            ShowTransientStatus(T("Recovery is unavailable: original folder cannot be verified.", "Ripristino non disponibile: la cartella originale non può essere verificata."));
                        else
                            await ResolveUnresolvedShadowRecoveryAsync(anchor, originalRoot,
                                result.UnresolvedRecoveryDirectory, IsCurrent);
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Write("Apply reviewed changes failed: " + ex);
                if (!IsCurrent()) return;
                UserFailureGuidance guidance = UserFailureRecoveryMapper.MapCodingTaskApply(ex);
                ShowTransientStatus(guidance.FormatStatusLine());
            }
            finally
            {
                session.ConversationChanged -= ownership.Invalidate;
                applyButton.Unloaded -= OnAnchorUnloaded;
                Unloaded -= OnAnchorUnloaded;
                // After a successful apply the card shows the final state instead of inviting a re-apply.
                if (tookApplyLatch)
                {
                    applyButton.IsEnabled = !applied;
                    if (applied) applyButton.Content = T("Changes applied to project", "Modifiche applicate al progetto");
                }
            }
        }

        private sealed record CodingUndoOffer(ChatMessage Message, string TaskId, string UndoId);

        /// <summary>Reverses the patch kept by the last successful apply. Refuses, changing nothing, when those files were edited since.</summary>
        private async Task UndoAppliedChangesAsync(ChatMessage message, Button applyButton, Button undoButton)
        {
            ChatSession session = ChatSession.Current;
            if (!undoButton.IsEnabled || undoButton.Tag is not CodingUndoOffer offer
                || !ReferenceEquals(offer.Message, message) || undoButton.Parent is not StackPanel card
                || CurrentAnchor(card) is not XamlRoot anchor)
                return;
            var ownership = new CodingSelectiveHunkReviewOwnership(session.Conversation, message, offer.TaskId, anchor);
            XamlRoot? CurrentAnchor(StackPanel originalCard) =>
                IsLoaded && applyButton.IsLoaded && undoButton.IsLoaded
                && ReferenceEquals(originalCard, applyButton.Parent) && ReferenceEquals(originalCard, undoButton.Parent)
                && ReferenceEquals(XamlRoot, applyButton.XamlRoot) && ReferenceEquals(XamlRoot, undoButton.XamlRoot)
                    ? XamlRoot : null;
            bool IsCurrent() => ReferenceEquals(undoButton.Tag, offer)
                && ownership.Matches(session.Conversation, CurrentAnchor(card));
            void OnAnchorUnloaded(object sender, RoutedEventArgs args) => ownership.Invalidate();

            session.ConversationChanged += ownership.Invalidate;
            applyButton.Unloaded += OnAnchorUnloaded;
            undoButton.Unloaded += OnAnchorUnloaded;
            Unloaded += OnAnchorUnloaded;
            bool tookUndoLatch = false;
            bool undone = false;
            try
            {
                if (!IsCurrent()) return;
                tookUndoLatch = true;
                undoButton.IsEnabled = false;
                applyButton.IsEnabled = false;   // no apply while the reverse runs
                if (!IsCurrent()) return;
                // The existing one-shot undo journal remains the only write authority.
                CodeApplyResult result = await CodeWorktreeApplyService.UndoAsync(offer.UndoId, CancellationToken.None);
                undone = result.Success;
                if (!IsCurrent()) return;
                Log.Write("Undo of applied coding-task changes: success=" + result.Success + "; " + result.Message);
                session.AppendAssistantNotice("**PaRuX undo** — " + result.Message);
                if (!IsCurrent()) return;
                ShowTransientStatus(result.Success
                    ? T("Applied changes were undone. Your other edits were not touched.", "Le modifiche applicate sono state annullate. Le tue altre modifiche non sono state toccate.")
                    : T("Could not undo safely. Nothing was changed; the reason is in the chat note.", "Impossibile annullare in sicurezza. Non è stato cambiato nulla; il motivo è nella nota in chat."));
            }
            catch (Exception ex)
            {
                Log.Write("Undo applied changes failed: " + ex);
                if (IsCurrent())
                    ShowTransientStatus(UserFailureRecoveryMapper.MapCodingTaskApply(ex).FormatStatusLine());
            }
            finally
            {
                if (tookUndoLatch && IsCurrent())
                {
                    if (undone)
                    {
                        undoButton.Tag = null;
                        undoButton.Visibility = Visibility.Collapsed;
                        applyButton.Content = T("Apply changes to project", "Applica modifiche al progetto");
                    }
                    else
                    {
                        undoButton.IsEnabled = true;
                    }
                    // After a real undo the changes can be applied again; otherwise the card stays in its "applied" state.
                    applyButton.IsEnabled = undone;
                }
                session.ConversationChanged -= ownership.Invalidate;
                applyButton.Unloaded -= OnAnchorUnloaded;
                undoButton.Unloaded -= OnAnchorUnloaded;
                Unloaded -= OnAnchorUnloaded;
            }
        }

        /// <summary>
        /// Explicit recovery for a non-Git apply refused because an earlier journal is unresolved. The dialog offers
        /// only the actions the recovery service can verify, and each one is re-checked under the project lease before
        /// anything is written or discarded. Closing the dialog changes nothing; the apply button stays available for
        /// a new attempt once the caller finishes.
        /// </summary>
        private async Task ResolveUnresolvedShadowRecoveryAsync(XamlRoot? xamlRoot, string originalRoot,
            string journalDirectory, Func<bool>? stillOwned = null)
        {
            IReadOnlyList<ShadowApplyRecoveryInspector.RecoveryAssessment> pending =
                await Task.Run(() => ShadowApplyRecoveryService.ListPendingJournals(originalRoot));
            if (stillOwned?.Invoke() == false) return;
            ShadowApplyRecoveryInspector.RecoveryAssessment? assessment = pending.FirstOrDefault(item =>
                string.Equals(item.RecoveryDirectory, journalDirectory, StringComparison.OrdinalIgnoreCase));
            if (assessment == null)
            {
                ShowTransientStatus(T("The recovery journal is no longer present. You can try applying the changes again.", "Il registro di ripristino non è più presente. Puoi provare ad applicare nuovamente le modifiche."));
                return;
            }

            ShadowRecoveryDialogModel.Plan plan = ShadowRecoveryDialogModel.Describe(assessment);
            string folder = assessment.RecoveryDirectory;
            ShadowRecoveryDialogModel.RecoveryChoice? choice = null;
            var content = new StackPanel { Spacing = 10 };
            var dialog = new ContentDialog
            {
                XamlRoot = xamlRoot,
                Title = plan.Title,
                Content = content,
                CloseButtonText = plan.OffersDecision
                    ? ShadowRecoveryDialogModel.CancelButtonText
                    : ShadowRecoveryDialogModel.CloseButtonText,
                DefaultButton = ContentDialogButton.Close
            };
            AutomationProperties.SetAutomationId(dialog, "parux-recovery-dialog");
            dialog.Resources["ContentDialogMaxWidth"] = 720d;

            content.Children.Add(new TextBlock { Text = plan.Explanation, TextWrapping = TextWrapping.Wrap });
            content.Children.Add(new TextBlock
            {
                Text = plan.FileSummary,
                TextWrapping = TextWrapping.Wrap,
                FontSize = 12,
                Opacity = 0.82
            });
            content.Children.Add(new TextBlock
            {
                Text = T("Recovery folder: ", "Cartella di ripristino: ") + folder,
                TextWrapping = TextWrapping.Wrap,
                FontSize = 12,
                Opacity = 0.72,
                IsTextSelectionEnabled = true
            });

            var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            if (plan.OffersDecision)
            {
                var restore = new Button
                {
                    Content = ShadowRecoveryDialogModel.RestoreButtonText,
                    IsEnabled = plan.RestoreEnabled
                };
                AutomationProperties.SetAutomationId(restore, "parux-recovery-restore");
                restore.Click += (_, _) =>
                {
                    choice = ShadowRecoveryDialogModel.RecoveryChoice.Restore;
                    dialog.Hide();
                };

                var keep = new Button
                {
                    Content = ShadowRecoveryDialogModel.KeepButtonText,
                    IsEnabled = plan.KeepEnabled
                };
                AutomationProperties.SetAutomationId(keep, "parux-recovery-keep");
                keep.Click += (_, _) =>
                {
                    choice = ShadowRecoveryDialogModel.RecoveryChoice.KeepCurrentFiles;
                    dialog.Hide();
                };
                actions.Children.Add(restore);
                actions.Children.Add(keep);
            }
            else
            {
                var openFolder = new Button { Content = ShadowRecoveryDialogModel.OpenFolderButtonText };
                AutomationProperties.SetAutomationId(openFolder, "parux-recovery-open-folder");
                openFolder.Click += async (_, _) =>
                {
                    if (stillOwned?.Invoke() != false)
                        await OpenShadowRecoveryFolderAsync(folder, stillOwned);
                };
                actions.Children.Add(openFolder);
            }
            content.Children.Add(actions);

            await dialog.ShowAsync();
            if (choice == null || stillOwned?.Invoke() == false) return;
            ShadowRecoveryDialogModel.RecoveryChoice selected = choice.Value;
            if (selected == ShadowRecoveryDialogModel.RecoveryChoice.KeepCurrentFiles
                && !await ConfirmKeepCurrentFilesAsync(xamlRoot))
            {
                if (stillOwned?.Invoke() != false)
                    ShowTransientStatus(ShadowRecoveryDialogModel.KeepDeclinedText);
                return;
            }

            if (stillOwned?.Invoke() == false) return;
            ShadowApplyRecoveryService.RestoreOutcome outcome = await Task.Run(() =>
                selected == ShadowRecoveryDialogModel.RecoveryChoice.Restore
                    ? ShadowApplyRecoveryService.Restore(folder, originalRoot, assessment)
                    : ShadowApplyRecoveryService.DiscardJournalKeepingCurrentFiles(folder, originalRoot, assessment));
            string text = ShadowRecoveryDialogModel.DescribeOutcome(outcome, selected);
            Log.Write("Shadow apply recovery " + selected + ": success=" + outcome.Success + "; " + outcome.Message);
            if (stillOwned?.Invoke() == false) return;
            ChatSession.Current.AppendAssistantNotice("**PaRuX recovery** — " + text);
            if (stillOwned?.Invoke() != false) ShowTransientStatus(text);
        }

        private async Task OpenShadowRecoveryFolderAsync(string folder, Func<bool>? stillOwned = null)
        {
            try
            {
                if (!await global::Windows.System.Launcher.LaunchFolderPathAsync(folder) && stillOwned?.Invoke() != false)
                    ShowTransientStatus(T("Could not open the recovery folder.", "Impossibile aprire la cartella di ripristino."));
            }
            catch (Exception ex)
            {
                Log.Write("Open shadow recovery folder failed: " + ex.Message);
                if (stillOwned?.Invoke() != false)
                    ShowTransientStatus(T("Could not open the recovery folder.", "Impossibile aprire la cartella di ripristino."));
            }
        }

        /// <summary>
        /// The second, explicit step before the backups are deleted for good. Cancel is the default button, so Enter
        /// or Escape keeps every backup. Returns true only when the user chooses the confirm button.
        /// </summary>
        private static async Task<bool> ConfirmKeepCurrentFilesAsync(XamlRoot? xamlRoot)
        {
            ShadowRecoveryDialogModel.KeepConfirmation confirmation = ShadowRecoveryDialogModel.DescribeKeepConfirmation();
            var dialog = new ContentDialog
            {
                XamlRoot = xamlRoot,
                Title = confirmation.Title,
                Content = new TextBlock { Text = confirmation.Message, TextWrapping = TextWrapping.Wrap },
                PrimaryButtonText = confirmation.ConfirmButtonText,
                CloseButtonText = confirmation.CancelButtonText,
                DefaultButton = confirmation.DefaultIsCancel ? ContentDialogButton.Close : ContentDialogButton.Primary
            };
            AutomationProperties.SetAutomationId(dialog, "parux-recovery-keep-confirm");
            return await dialog.ShowAsync() == ContentDialogResult.Primary;
        }

        private async Task OpenCodingReviewInEditorAsync(ChatMessage message, Button origin)
        {
            ChatSession session = ChatSession.Current;
            XamlRoot? CurrentAnchor() => IsLoaded && origin.IsLoaded
                && Visibility == Visibility.Visible && origin.Visibility == Visibility.Visible
                && ReferenceEquals(XamlRoot, origin.XamlRoot) ? origin.XamlRoot : null;
            if (!origin.IsEnabled || message.CodeTaskId is not { Length: > 0 } taskId
                || CurrentAnchor() is not XamlRoot anchor) return;
            var owner = new CodingSelectiveHunkReviewOwnership(session.Conversation, message, taskId, anchor);
            bool IsCurrent() => owner.Matches(session.Conversation, CurrentAnchor());
            void OnAnchorUnloaded(object sender, RoutedEventArgs args) => owner.Invalidate();
            void Unavailable() => ShowTransientStatus(T("Could not open the worktree for review.",
                "Impossibile aprire il worktree per la revisione."));

            session.ConversationChanged += owner.Invalidate;
            origin.Unloaded += OnAnchorUnloaded;
            Unloaded += OnAnchorUnloaded;
            origin.IsEnabled = false;
            try
            {
                var result = await CodingEditorReviewHandoff.OpenAsync(taskId, IsCurrent,
                    ResolveTaskWorktreeAsync, Directory.Exists, StartConfiguredVsCode);
                if (result == CodingEditorReviewHandoff.Outcome.Unavailable && IsCurrent()) Unavailable();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                if (IsCurrent()) Unavailable();
            }
            finally
            {
                session.ConversationChanged -= owner.Invalidate;
                origin.Unloaded -= OnAnchorUnloaded;
                Unloaded -= OnAnchorUnloaded;
                if (IsCurrent()) origin.IsEnabled = true;
            }
        }

        private static async Task<string?> ResolveTaskWorktreeAsync(string taskId)
        {
#if DEBUG
            if (IsCompletedCodingTaskApplyUiTestFixture(taskId))
                return Environment.GetEnvironmentVariable("PARUX_UI_TEST_CODING_APPLY_WORKTREE");
#endif

            AgentDesktopWorktreeDto desktop = await AgentOrchestratorClient.Current
                .GetDesktopWorktreeAsync(taskId, CancellationToken.None);
            return CodingEditorReviewHandoff.ExactWorktree(taskId, desktop);
        }

#if DEBUG
        private static bool IsCompletedCodingTaskApplyUiTestFixture(string taskId) =>
            string.Equals(Environment.GetEnvironmentVariable("PARUX_UI_TESTS"), "1", StringComparison.Ordinal)
            && string.Equals(Environment.GetEnvironmentVariable("PARUX_UI_TEST_CODING_TASK_CARD"),
                "completed-apply", StringComparison.Ordinal)
            && string.Equals(taskId, "ui-test-completed-coding-task", StringComparison.Ordinal);
#endif

        private static bool StartConfiguredVsCode(string worktree)
        {
            try
            {
                var start = new ProcessStartInfo
                {
                    FileName = SettingsStore.Current.Data.VsCodeCommand,
                    WorkingDirectory = worktree,
                    UseShellExecute = true // parux:shell-execute-reviewed: launches configured VS Code in target worktree
                };
                start.ArgumentList.Add("--new-window");
                start.ArgumentList.Add(worktree);
                return Process.Start(start) != null;
            }
            catch (Exception ex)
            {
                Log.Write("VS Code launch for PaRuX task failed: " + ex.Message);
                return false;
            }
        }
    }
}
