using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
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
using Windows.ApplicationModel.DataTransfer;

namespace PaRuX.Views
{
    public sealed partial class ChatView
    {
        /// <summary>
        /// Narrow, user-owned per-hunk review for ONE already tracked and modified
        /// text file. Nothing is applied until the second explicit confirmation.
        /// The full task must already be independently verified by Core, and the
        /// verified worktree receipt is rechecked immediately before application.
        /// A selected subset has not itself passed the full task's test suite.
        /// </summary>
        private async Task ReviewSingleFileHunksAsync(ChatMessage message, Button trigger,
            CodingPublishedFindingTarget? finding = null, string? observedReview = null)
        {
            ChatSession session = ChatSession.Current;
            if (message.CodeTaskId is not string taskId || string.IsNullOrWhiteSpace(taskId)
                || CurrentAnchor() is not XamlRoot anchor)
                return;
            var ownership = new CodingSelectiveHunkReviewOwnership(session.Conversation, message, taskId, anchor);
            XamlRoot? CurrentAnchor() => IsLoaded && trigger.IsLoaded && ReferenceEquals(XamlRoot, trigger.XamlRoot)
                ? trigger.XamlRoot : null;
            bool IsCurrent() => ownership.Matches(session.Conversation, CurrentAnchor());
            void OnAnchorUnloaded(object sender, RoutedEventArgs args) => ownership.Invalidate();

            // Even returning to the same conversation object cannot revive an earlier review.
            session.ConversationChanged += ownership.Invalidate;
            trigger.Unloaded += OnAnchorUnloaded;
            Unloaded += OnAnchorUnloaded;
            bool succeeded = false;
            try
            {
                if (!IsCurrent()) return;
                trigger.IsEnabled = false;
                (bool admitted, string? verified) =
                    await GetFreshCodingTaskApplyApprovalAsync(taskId);
                if (!IsCurrent()) return;
                if (!admitted || string.IsNullOrWhiteSpace(verified))
                {
                    ShowTransientStatus(GameUi.T(
                        "Selective review requires a fresh verified Core task receipt.",
                        "La revisione selettiva richiede una verifica aggiornata del task da Core."));
                    return;
                }

                string? worktree = await ResolveTaskWorktreeAsync(taskId);
                if (!IsCurrent()) return;
                if (string.IsNullOrWhiteSpace(worktree) || !Directory.Exists(worktree))
                {
                    ShowTransientStatus(GameUi.T("Task worktree is unavailable.",
                        "La cartella di lavoro del task non è disponibile."));
                    return;
                }
                AgentRepositorySetDto authority = await AgentOrchestratorClient.Current
                    .GetRepositorySetAsync(taskId, CancellationToken.None);
                if (!IsCurrent()) return;
                if (authority.Repositories is null || authority.Repositories.Count != 1)
                {
                    ShowTransientStatus(GameUi.T(
                        "Selective hunks require exactly one Core-owned repository.",
                        "La revisione per blocchi richiede un solo repository autorizzato da Core."));
                    return;
                }
                string repositoryRoot = AgentRepositoryApplyAuthority.RequireSinglePrimaryRoot(authority, taskId);
                if (!Directory.Exists(repositoryRoot))
                {
                    ShowTransientStatus(GameUi.T("Original repository is unavailable.",
                        "Il repository originale non è disponibile."));
                    return;
                }
                bool shadow = ShadowWorkspaceService.IsShadowRepository(repositoryRoot);
                string? targetRoot = shadow
                    ? ShadowWorkspaceService.TryGetOriginalPath(repositoryRoot)
                    : repositoryRoot;
                if (string.IsNullOrWhiteSpace(targetRoot) || !Directory.Exists(targetRoot))
                {
                    ShowTransientStatus(GameUi.T("Original project folder is unavailable.",
                        "La cartella del progetto originale non è disponibile."));
                    return;
                }

                string? initialFingerprint = await FingerprintReviewedTaskDiffAsync(
                    authority, worktree, false, CancellationToken.None);
                if (!IsCurrent()) return;
                if (string.IsNullOrWhiteSpace(initialFingerprint) ||
                    !string.Equals(initialFingerprint, verified, StringComparison.Ordinal))
                {
                    ShowTransientStatus(GameUi.T("Task verification is stale. Re-run verification.",
                        "La verifica del task non è più valida. Ripeti i test."));
                    return;
                }
                var changedReview = await CodingHunkReviewDiffReader
                    .InspectChangedPathsAsync(worktree, CancellationToken.None);
                if (!IsCurrent()) return;
                if (changedReview is null || (finding is null && changedReview.Paths.Count == 0))
                {
                    ShowTransientStatus(changedReview is { FullFileOnlyCount: > 0 }
                        ? GameUi.T("These tracked filenames require full-file review. No file is available for selective review.",
                            "Questi nomi di file tracciati richiedono la revisione completa. Nessun file è disponibile per la revisione selettiva.")
                        : GameUi.T("No bounded tracked changes are available for selective review.",
                            "Nessuna modifica tracciata disponibile per la revisione selettiva."));
                    return;
                }
                IReadOnlyList<string> changed = changedReview.Paths;

                if (finding is not null)
                {
                    IReadOnlyList<string> findingPaths = CodingHunkReviewDiffReader.IsOrdinarySpacedPath(finding.RelativePath)
                        ? changedReview.OrdinarySpacedPaths : changed;
                    if (observedReview is null || finding.ExactChangedPath(findingPaths) is not { } findingPath)
                    {
                        ShowTransientStatus(GameUi.T(
                            "The finding does not match an exact current tracked change. No other file was opened.",
                            "Il risultato non corrisponde a una modifica tracciata attuale. Non è stato aperto un altro file."));
                        return;
                    }

                    await ViewPublishedFindingFileDiffAsync(taskId, finding, findingPath, observedReview, verified,
                        worktree, authority, anchor, IsCurrent);
                    return; // A published finding never enters the selective apply flow.
                }

                var filePicker = new ComboBox
                {
                    Header = GameUi.T("Modified tracked file", "File modificato e tracciato"),
                    MinWidth = 300, MaxWidth = 530
                };
                AutomationProperties.SetAutomationId(filePicker, "Chat_CodingTask_HunkFile");
                foreach (string file in changed)
                {
                    string? display = CodingHunkReviewPlanner.FormatPickerPath(file);
                    if (display is null)
                    {
                        ShowTransientStatus(GameUi.T(
                            "A file path cannot be shown safely in this dialog. Nothing was applied.",
                            "Non è possibile mostrare in sicurezza il percorso di un file qui. Nessuna modifica applicata."));
                        return;
                    }
                    filePicker.Items.Add(new ComboBoxItem { Content = display, Tag = file });
                }
                filePicker.SelectedIndex = 0;
                var chooseFile = new ContentDialog
                {
                    XamlRoot = anchor,
                    Title = GameUi.T("Review individual changes", "Rivedi singole modifiche"),
                    Content = new StackPanel
                    {
                        Spacing = 12,
                        Children =
                        {
                            new TextBlock
                            {
                                Text = GameUi.T(
                                    "Only existing tracked UTF-8 files with ordinary Git text hunks are supported. New, deleted, binary or renamed files need whole-file review. Non-ASCII path characters are shown as Unicode escapes.",
                                    "Sono supportati solo file UTF-8 esistenti e tracciati con normali blocchi Git. File nuovi, eliminati, binari o rinominati richiedono la revisione completa. I caratteri non ASCII dei percorsi sono mostrati come escape Unicode."),
                                TextWrapping = TextWrapping.Wrap
                            },
                            new TextBlock
                            {
                                Text = GameUi.T(
                                    $"Some tracked files are not offered here ({changedReview.FullFileOnlyCount}). Use full-file review for names with spaces.",
                                    $"Alcuni file tracciati non sono disponibili qui ({changedReview.FullFileOnlyCount}). Per i nomi con spazi usa la revisione completa."),
                                Visibility = changedReview.FullFileOnlyCount > 0 ? Visibility.Visible : Visibility.Collapsed,
                                TextWrapping = TextWrapping.Wrap
                            },
                            filePicker
                        }
                    },
                    PrimaryButtonText = GameUi.T("Review hunks", "Rivedi i blocchi"),
                    CloseButtonText = GameUi.T("Cancel", "Annulla"),
                    DefaultButton = ContentDialogButton.Close
                };
                AutomationProperties.SetAutomationId(chooseFile, "Chat_CodingTask_HunkChooseDialog");
                if (await chooseFile.ShowAsync() != ContentDialogResult.Primary || !IsCurrent()) return;
                if (filePicker.SelectedItem is not ComboBoxItem { Tag: string relativePath, Content: string displayPath })
                    return;

                CodingHunkDiffRead fetched = await CodingHunkReviewDiffReader.ReadAsync(
                    worktree, relativePath, CancellationToken.None);
                if (!IsCurrent()) return;
                if (!fetched.Ready || fetched.Diff is null
                    || fetched.Hunks.Count is < 1 or > 40)
                {
                    ShowTransientStatus(fetched.Ready
                        ? GameUi.T("Too many hunks for this dialog; use full-file review.",
                            "Troppi blocchi per questa finestra; usa la revisione completa.")
                        : fetched.Explanation);
                    return;
                }

                var pickerText = CodingHunkReviewPlanner.FormatPickerHunks(fetched.Hunks);
                if (pickerText is null)
                {
                    ShowTransientStatus(GameUi.T(
                        "The blocks cannot all be shown in full here. Use full-file review. Nothing was applied.",
                        "Non è possibile mostrare tutti i blocchi per intero qui. Usa la revisione completa. Nessuna modifica applicata."));
                    return;
                }

                CodingReviewChoice[]? retainedDecisions = null;
                CodingReviewChoice[] decisions;
                CodingHunkPreviewResult candidate;
                while (true)
                {
                    bool currentSnapshot = await CodingHunkReviewDiffReader.ConfirmVerifiedDisplayAsync(
                        fetched, relativePath, verified, IsCurrent,
                        () => GetFreshCodingTaskApplyApprovalAsync(taskId),
                        () => FingerprintReviewedTaskDiffAsync(authority, worktree, false, CancellationToken.None),
                        () => CodingHunkReviewDiffReader.ReadAsync(worktree, relativePath, CancellationToken.None));
                    if (!IsCurrent()) return;
                    if (!currentSnapshot)
                    {
                        ShowTransientStatus(GameUi.T(
                            "The verified task snapshot changed. Reopen the review before selecting blocks.",
                            "L’istantanea verificata del task è cambiata. Riapri la revisione prima di selezionare i blocchi."));
                        return;
                    }
                    var retainedIds = new HashSet<string>(StringComparer.Ordinal);
                    if (retainedDecisions is not null)
                    {
                        CodingHunkApplyPlan retained = CodingHunkReviewPlanner.Plan(fetched.Hunks, retainedDecisions);
                        if (!retained.Ready) return;
                        retainedIds.UnionWith(retained.Accepted.Select(h => h.Id));
                    }

                    var hunkBoxes = new List<CheckBox>();
                    var hunkStack = new StackPanel { Spacing = 14, MaxWidth = 740 };
                    hunkStack.Children.Add(new TextBlock
                    {
                        Text = GameUi.T(
                            "Check each block you want to apply. Returning from the preview keeps your choices. The partial result must be tested separately after applying.",
                            "Seleziona ogni blocco da applicare. Tornando dall’anteprima ritrovi le tue scelte. Il risultato parziale va testato separatamente dopo l’applicazione."),
                        TextWrapping = TextWrapping.Wrap
                    });
                    hunkStack.Children.Add(new TextBlock
                    {
                        Text = GameUi.T(
                            @"Tabs: \t. Trailing spaces: \s. Escaped Unicode characters: \uXXXX / \UXXXXXXXX. Literal backslashes: \\. This notation is for display only.",
                            @"Tabulazioni: \t. Spazi a fine riga: \s. Caratteri Unicode con escape: \uXXXX / \UXXXXXXXX. Barre inverse letterali: \\. Questa notazione vale solo per la visualizzazione."),
                        TextWrapping = TextWrapping.Wrap
                    });
                    for (int index = 0; index < fetched.Hunks.Count; index++)
                    {
                        var hunk = pickerText[index];
                        var checkbox = new CheckBox
                        {
                            IsChecked = retainedIds.Contains(fetched.Hunks[index].Id),
                            Content = GameUi.T("Apply block ", "Applica blocco ") + (index + 1)
                                + " · " + hunk.Header
                        };
                        AutomationProperties.SetAutomationId(checkbox, "Chat_CodingTask_Hunk_" + index);
                        hunkBoxes.Add(checkbox);
                        hunkStack.Children.Add(checkbox);
                        var body = new TextBlock
                        {
                            Text = hunk.Body,
                            FontFamily = new FontFamily("Consolas"),
                            FontSize = 11,
                            IsTextSelectionEnabled = true,
                            TextWrapping = TextWrapping.NoWrap
                        };
                        hunkStack.Children.Add(new ScrollViewer
                        {
                            Content = body, MaxHeight = 190,
                            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                            VerticalScrollBarVisibility = ScrollBarVisibility.Auto
                        });
                    }
                    var reviewDialog = new ContentDialog
                    {
                        XamlRoot = anchor,
                        Title = GameUi.T("Choose exact code blocks", "Scegli i blocchi di codice"),
                        Content = new ScrollViewer
                        {
                            Content = hunkStack, MaxHeight = 460,
                            VerticalScrollBarVisibility = ScrollBarVisibility.Auto
                        },
                        PrimaryButtonText = GameUi.T("Preview selected result", "Anteprima risultato"),
                        CloseButtonText = GameUi.T("Cancel", "Annulla"),
                        DefaultButton = ContentDialogButton.Close
                    };
                    AutomationProperties.SetAutomationId(reviewDialog, "Chat_CodingTask_HunkReviewDialog");
                    if (await reviewDialog.ShowAsync() != ContentDialogResult.Primary || !IsCurrent()) return;

                    decisions = fetched.Hunks.Select((h, i) =>
                        new CodingReviewChoice(h.Id,
                            hunkBoxes[i].IsChecked == true
                                ? CodingHunkDecision.Accept : CodingHunkDecision.Reject)).ToArray();
                    if (decisions.All(c => c.Decision != CodingHunkDecision.Accept))
                    {
                        ShowTransientStatus(GameUi.T("No code blocks were accepted.",
                            "Nessun blocco di codice è stato accettato."));
                        return;
                    }
                    string? selectedChanges = CodingHunkReviewPlanner.FormatAcceptedChanges(fetched.Hunks, decisions);
                    if (selectedChanges is null)
                    {
                        ShowTransientStatus(GameUi.T(
                            "The selected changes cannot be displayed in full. Try selecting fewer blocks. Nothing was applied.",
                            "Non è possibile mostrare tutte le modifiche selezionate. Prova a selezionare meno blocchi. Nessuna modifica applicata."));
                        return;
                    }
                    candidate = await Task.Run(() =>
                        CodingSelectiveHunkApplyService.PreparePreview(
                            targetRoot, relativePath, fetched.Diff, decisions));
                    if (!IsCurrent()) return;
                    if (!candidate.Ready || candidate.CandidateSha256 is null)
                    {
                        ShowTransientStatus(GameUi.T("Selective preview was refused: ",
                            "Anteprima selettiva rifiutata: ") + candidate.Explanation);
                        return;
                    }

                    var confirmation = new ContentDialog
                    {
                        XamlRoot = anchor,
                        Title = GameUi.T("Apply only these approved blocks?",
                            "Applicare solo i blocchi approvati?"),
                        Content = new ScrollViewer
                        {
                            MaxHeight = 420,
                            Content = new TextBlock
                            {
                                TextWrapping = TextWrapping.Wrap,
                                FontFamily = new FontFamily("Consolas"),
                                IsTextSelectionEnabled = true,
                                Text = GameUi.T(
                                    "One file: ", "Un solo file: ") + displayPath
                                    + "\n" + GameUi.T("Accepted blocks: ", "Blocchi accettati: ")
                                    + decisions.Count(c => c.Decision == CodingHunkDecision.Accept)
                                    + "/" + decisions.Length
                                    + "\nSHA-256 before: " + candidate.PreimageSha256
                                    + "\nSHA-256 after:  " + candidate.CandidateSha256
                                    + "\n\n" + GameUi.T("All selected added (+) and removed (-) lines (unchanged context not shown):",
                                        "Tutte le righe aggiunte (+) e rimosse (-) nei blocchi selezionati (contesto invariato non mostrato):")
                                    + "\n" + GameUi.T("The + ranges show positions in the selected result, not the full task.",
                                        "Gli intervalli con + indicano le posizioni nel risultato selezionato, non nel task completo.")
                                    + "\n" + GameUi.T(
                                        @"Preview marks tabs as \t, trailing spaces as \s, escaped Unicode characters as \uXXXX / \UXXXXXXXX, and literal backslashes as \\. The file is not escaped.",
                                        @"L'anteprima mostra le tabulazioni come \t, gli spazi a fine riga come \s, i caratteri Unicode resi visibili come \uXXXX / \UXXXXXXXX e le barre inverse letterali come \\. Il file non viene alterato da questa notazione.")
                                    + "\n" + selectedChanges
                                    + "\n\n" + GameUi.T(
                                        "This subset is different from the fully tested task. PaRuX will apply it as uncommitted local changes using a recovery journal. Re-run your tests afterward. No commit or push will happen.",
                                        "Questa selezione differisce dal task verificato nel suo insieme. PaRuX applicherà le modifiche locali senza commit, usando un journal di recupero. Riesegui i test dopo l'applicazione. Non verranno eseguiti commit o push.")
                            }
                        },
                        PrimaryButtonText = GameUi.T("Approve and apply", "Approva e applica"),
                        SecondaryButtonText = GameUi.T("Change selected blocks", "Modifica la selezione"),
                        CloseButtonText = GameUi.T("Cancel", "Annulla"),
                        DefaultButton = ContentDialogButton.Close
                    };
                    AutomationProperties.SetAutomationId(confirmation, "Chat_CodingTask_HunkConfirmDialog");
                    ContentDialogResult action = await confirmation.ShowAsync();
                    if (!IsCurrent()) return;
                    if (action == ContentDialogResult.Secondary)
                    {
                        // Preserve only check states bound to this fetched diff. The next
                        // iteration always creates a new candidate and confirmation.
                        retainedDecisions = decisions;
                        await Task.Yield(); // Let the previous WinUI dialog finish closing.
                        continue;
                    }
                    if (action != ContentDialogResult.Primary) return;
                    break;
                }

                // No GUI-stored receipt or stale card may authorize a write.
                (bool nowApproved, string? nowVerified) =
                    await GetFreshCodingTaskApplyApprovalAsync(taskId);
                if (!IsCurrent()) return;
                AgentRepositorySetDto currentAuthority = await AgentOrchestratorClient.Current
                    .GetRepositorySetAsync(taskId, CancellationToken.None);
                if (!IsCurrent()) return;
                string currentRoot = AgentRepositoryApplyAuthority.RequireSinglePrimaryRoot(
                    currentAuthority, taskId);
                string? freshOriginal = ShadowWorkspaceService.IsShadowRepository(currentRoot)
                    ? ShadowWorkspaceService.TryGetOriginalPath(currentRoot)
                    : currentRoot;
                string? newFingerprint = await FingerprintReviewedTaskDiffAsync(
                    currentAuthority, worktree, false, CancellationToken.None);
                if (!IsCurrent()) return;
                CodingHunkDiffRead freshDiff = await CodingHunkReviewDiffReader.ReadAsync(
                    worktree, relativePath, CancellationToken.None);
                if (!IsCurrent()) return;
                if (!freshDiff.Ready || !CodingSelectiveHunkAdmissionPolicy.Allows(
                    nowApproved, verified, nowVerified,
                    initialFingerprint, newFingerprint,
                    repositoryRoot, currentRoot,
                    targetRoot, freshOriginal,
                    fetched.Diff, freshDiff.Diff))
                {
                    ShowTransientStatus(GameUi.T(
                        "Core approval, the verified worktree, the selected diff or the destination changed. Nothing was applied.",
                        "L'approvazione di Core, il task verificato, il diff scelto o la destinazione sono cambiati. Nessuna modifica applicata."));
                    return;
                }
                CodingHunkPreviewResult freshCandidate = await Task.Run(() =>
                    CodingSelectiveHunkApplyService.PreparePreview(
                        targetRoot, relativePath, fetched.Diff, decisions));
                if (!IsCurrent()) return;
                if (!freshCandidate.Ready
                    || !string.Equals(freshCandidate.PreimageSha256,
                        candidate.PreimageSha256, StringComparison.Ordinal)
                    || !string.Equals(freshCandidate.CandidateSha256,
                        candidate.CandidateSha256, StringComparison.Ordinal))
                {
                    ShowTransientStatus(GameUi.T(
                        "The target file changed after confirmation. Nothing was applied.",
                        "Il file originale è cambiato dopo la conferma. Nessuna modifica applicata."));
                    return;
                }

                // Navigation after dispatch cannot cancel an already-authorized transaction.
                if (!IsCurrent()) return;
                CodingSelectiveHunkApplyResult result = await Task.Run(() =>
                    CodingSelectiveHunkApplyService.Apply(
                        targetRoot, relativePath, fetched.Diff, decisions,
                        candidate.PreimageSha256, candidate.CandidateSha256,
                        explicitOneShotApproval: true));
                succeeded = result.Applied;
                if (!IsCurrent()) return;
                session.AppendAssistantNotice(
                    "**PaRuX selective code review** — " + result.Explanation
                    + "\n\n" + displayPath
                    + "\n\n" + GameUi.T("Selected subset must be tested after apply.",
                        "La selezione parziale deve essere testata dopo l'applicazione."));
                if (!IsCurrent()) return;
                ShowTransientStatus(result.Applied
                    ? GameUi.T("Selected blocks applied. Re-run tests before continuing.",
                        "Blocchi selezionati applicati. Riesegui i test prima di continuare.")
                    : result.Explanation);
                if (IsCurrent() && !result.Applied && !string.IsNullOrWhiteSpace(result.UnresolvedRecoveryPath))
                    await ResolveUnresolvedShadowRecoveryAsync(
                        anchor, targetRoot, result.UnresolvedRecoveryPath, IsCurrent);
            }
            catch (Exception ex)
            {
                Log.Write("Selective hunk review refused: " + ex.GetType().Name);
                if (!IsCurrent()) return;
                ShowTransientStatus(GameUi.T("Selective review was not completed. No success is claimed.",
                    "Revisione selettiva non completata. Nessuna riuscita confermata."));
            }
            finally
            {
                session.ConversationChanged -= ownership.Invalidate;
                trigger.Unloaded -= OnAnchorUnloaded;
                Unloaded -= OnAnchorUnloaded;
                // This is the operation's original button, not the current chat.
                trigger.IsEnabled = !succeeded;
                if (succeeded)
                    trigger.Content = GameUi.T("Selected hunks applied — run tests",
                        "Blocchi applicati — esegui i test");
            }
        }

        private async Task ViewPublishedFindingFileDiffAsync(string taskId, CodingPublishedFindingTarget finding,
            string path, string observedReview, string verified, string worktree, AgentRepositorySetDto authority,
            XamlRoot anchor, Func<bool> isCurrent)
        {
            void ShowStale() => ShowTransientStatus(GameUi.T(
                "The finding or verified diff changed. Reopen the current review before previewing it.",
                "Il risultato o il diff verificato è cambiato. Riapri la revisione attuale prima di visualizzarlo."));

            CodingHunkDiffRead first = await CodingHunkReviewDiffReader.ReadPublishedFindingAsync(worktree, path, CancellationToken.None);
            if (!isCurrent()) return;
            if (!first.Ready)
            {
                ShowTransientStatus(first.Explanation);
                return;
            }

            AgentTaskDto current = await AgentOrchestratorClient.Current.GetAsync(taskId, CancellationToken.None);
            if (!isCurrent()) return;
            if (!CodingPublishedFindingTarget.MatchesPublishedReview(current, taskId, verified, observedReview))
            {
                ShowStale();
                return;
            }

            CodingHunkDiffRead repeated = await CodingHunkReviewDiffReader.ReadPublishedFindingAsync(worktree, path, CancellationToken.None);
            if (!isCurrent()) return;
            string? finalFingerprint = await FingerprintReviewedTaskDiffAsync(
                authority, worktree, false, CancellationToken.None);
            if (!isCurrent()) return;
            if (finding.ReadOnlyPreview(first, repeated, verified, finalFingerprint) is not { } hunks)
            {
                ShowStale();
                return;
            }

            var text = new StackPanel { Spacing = 8, MaxWidth = 740 };
            text.Children.Add(new TextBlock
            {
                Text = finding.DisplayPath + "\n" + GameUi.T(
                    $"Published finding lines {finding.StartLine}–{finding.EndLine} (may be out of date). Read only.",
                    $"Righe segnalate {finding.StartLine}–{finding.EndLine} (potrebbero non essere aggiornate). Sola lettura."),
                TextWrapping = TextWrapping.Wrap,
                IsTextSelectionEnabled = true
            });
            var (addedLines, removedLines) = CodingHunkReviewPlanner.CountSnapshotChanges(hunks);
            var snapshotSummary = new TextBlock
            {
                Text = GameUi.T(
                    $"Full snapshot: {hunks.Count} blocks · +{addedLines} added · −{removedLines} removed",
                    $"Istantanea completa: {hunks.Count} blocchi · +{addedLines} aggiunte · −{removedLines} rimosse"),
                TextWrapping = TextWrapping.Wrap
            };
            AutomationProperties.SetAutomationId(snapshotSummary, "Chat_CodingTask_FindingDiffSnapshotSummary");
            text.Children.Add(snapshotSummary);
            var filter = new TextBox
            {
                Header = GameUi.T("Filter hunks by changed text", "Filtra blocchi per testo modificato"),
                MaxLength = CodingHunkReviewPlanner.MaximumChangedTextFilterLength
            };
            AutomationProperties.SetAutomationId(filter, "Chat_CodingTask_FindingDiffFilter");
            AutomationProperties.SetHelpText(filter, GameUi.T(
                "Search added or removed lines in this verified snapshot. Spaces can match indentation. Matching blocks keep their context.",
                "Cerca nelle righe aggiunte o rimosse di questa istantanea verificata. Gli spazi possono corrispondere al rientro. I blocchi corrispondenti mantengono il contesto."));
            var literalFilter = new CheckBox
            {
                Content = new TextBlock
                {
                    Text = GameUi.T("Match literal source text", "Cerca il testo originale esatto"),
                    TextWrapping = TextWrapping.Wrap
                }
            };
            AutomationProperties.SetAutomationId(literalFilter, "Chat_CodingTask_FindingDiffLiteral");
            AutomationProperties.SetHelpText(literalFilter, GameUi.T(
                "Match the exact case, spaces and backslashes in a changed line. The diff still displays its normal escape notation.",
                "Distingue maiuscole, spazi e barre inverse nel testo modificato. La visualizzazione del diff mantiene la notazione con escape."));
            var sideFilter = new ComboBox
            {
                Header = GameUi.T("Changed lines to match", "Righe modificate da cercare")
            };
            sideFilter.Items.Add(GameUi.T("Added or removed", "Aggiunte o rimosse"));
            sideFilter.Items.Add(GameUi.T("Added only", "Solo aggiunte"));
            sideFilter.Items.Add(GameUi.T("Removed only", "Solo rimosse"));
            sideFilter.SelectedIndex = 0;
            AutomationProperties.SetAutomationId(sideFilter, "Chat_CodingTask_FindingDiffSide");
            AutomationProperties.SetHelpText(sideFilter, GameUi.T(
                "Filters whole blocks without hiding their other lines or changing the review.",
                "Filtra blocchi interi senza nascondere le altre righe o modificare la revisione."));
            var compositionFilter = new ComboBox
            {
                Header = GameUi.T("Changes in each diff block", "Modifiche in ogni blocco del diff")
            };
            compositionFilter.Items.Add(GameUi.T("Any block", "Qualsiasi blocco"));
            compositionFilter.Items.Add(GameUi.T("Additions without removals", "Aggiunte senza rimozioni"));
            compositionFilter.Items.Add(GameUi.T("Removals without additions", "Rimozioni senza aggiunte"));
            compositionFilter.Items.Add(GameUi.T("Both added and removed lines", "Righe aggiunte e rimosse"));
            compositionFilter.SelectedIndex = 0;
            AutomationProperties.SetAutomationId(compositionFilter, "Chat_CodingTask_FindingDiffComposition");
            AutomationProperties.SetHelpText(compositionFilter, GameUi.T(
                "Filters complete snapshot blocks by their changes, independently of text matches. Other lines remain in the block.",
                "Filtra i blocchi completi dell’istantanea in base alle modifiche, indipendentemente dal testo cercato. Le altre righe restano nel blocco."));
            var lineFilter = new CheckBox
            {
                Content = new TextBlock
                {
                    Text = GameUi.T("Only blocks covering reported lines", "Solo blocchi che includono le righe segnalate"),
                    TextWrapping = TextWrapping.Wrap
                }
            };
            AutomationProperties.SetAutomationId(lineFilter, "Chat_CodingTask_FindingDiffReportedLines");
            AutomationProperties.SetHelpText(lineFilter, GameUi.T(
                "Uses the new-side range in this snapshot, including context lines. It does not locate the finding in the current file.",
                "Usa l’intervallo dopo le modifiche in questa istantanea, comprese le righe di contesto. Non localizza il risultato nel file corrente."));
            var compactView = new CheckBox
            {
                Content = new TextBlock
                {
                    Text = GameUi.T("Hide unchanged context", "Nascondi contesto invariato"),
                    TextWrapping = TextWrapping.Wrap
                }
            };
            AutomationProperties.SetAutomationId(compactView, "Chat_CodingTask_FindingDiffCompact");
            AutomationProperties.SetHelpText(compactView, GameUi.T(
                "Shows all changed lines in visible blocks. Unchanged lines are hidden, so the compact text is not a patch.",
                "Mostra tutte le modifiche nei blocchi visibili. Le righe invariate sono nascoste: il testo compatto non è una patch."));
            var compactNotice = new TextBlock
            {
                Text = GameUi.T("Unchanged lines hidden. This preview is not a patch.",
                    "Righe invariate nascoste. Questa anteprima non è una patch."),
                TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed
            };
            var numbered = CodingHunkReviewPlanner.NumberPickerHunks(hunks, repeated.Hunks);
            var showNumbers = new CheckBox
            {
                Content = new TextBlock
                {
                    Text = GameUi.T("Show old and new line numbers", "Mostra i numeri di riga prima e dopo"),
                    TextWrapping = TextWrapping.Wrap
                },
                IsEnabled = numbered is not null
            };
            AutomationProperties.SetAutomationId(showNumbers, "Chat_CodingTask_FindingDiffLineNumbers");
            AutomationProperties.SetHelpText(showNumbers, numbered is not null
                ? GameUi.T("Line numbers are from the verified snapshot, not the current file. A blank column means the line is absent on that side.",
                    "I numeri di riga vengono dall’istantanea verificata, non dal file corrente. Una colonna vuota indica che la riga manca da quel lato.")
                : GameUi.T("Line numbers cannot be shown within the preview limits. The original preview is still available.",
                    "I numeri di riga non possono essere mostrati entro i limiti dell’anteprima. L’anteprima originale è ancora disponibile."));
            var numberLegend = new TextBlock
            {
                Text = GameUi.T("Old line · New line · Diff text (snapshot only)",
                    "Riga prima · Riga dopo · Testo diff (solo istantanea)"),
                TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed
            };
            var clearFilter = new Button
            {
                Content = GameUi.T("Clear diff filters", "Azzera filtri diff"),
                IsEnabled = false
            };
            AutomationProperties.SetAutomationId(clearFilter, "Chat_CodingTask_FindingDiffClearFilter");
            var filterStatus = new TextBlock { TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
            AutomationProperties.SetLiveSetting(filterStatus, AutomationLiveSetting.Polite);
            AutomationProperties.SetAutomationId(filterStatus, "Chat_CodingTask_FindingDiffFilterStatus");
            text.Children.Add(filter);
            text.Children.Add(literalFilter);
            text.Children.Add(sideFilter);
            text.Children.Add(compositionFilter);
            text.Children.Add(lineFilter);
            text.Children.Add(compactView);
            text.Children.Add(compactNotice);
            text.Children.Add(showNumbers);
            text.Children.Add(numberLegend);
            text.Children.Add(clearFilter);
            text.Children.Add(filterStatus);
            var oneBlock = new CheckBox
            {
                Content = new TextBlock { Text = GameUi.T("Review one matching block at a time", "Rivedi un blocco corrispondente alla volta"),
                    TextWrapping = TextWrapping.Wrap }
            };
            var previousBlock = new Button { Content = GameUi.T("Previous block", "Blocco precedente") };
            var nextBlock = new Button { Content = GameUi.T("Next block", "Blocco successivo") };
            var blockPosition = new TextBlock { TextWrapping = TextWrapping.Wrap };
            var blockNavigation = new StackPanel { Spacing = 6, Visibility = Visibility.Collapsed };
            blockNavigation.Children.Add(blockPosition);
            blockNavigation.Children.Add(previousBlock);
            blockNavigation.Children.Add(nextBlock);
            var copyBlock = new Button { Content = GameUi.T("Copy full snapshot block", "Copia il blocco completo dell’istantanea") };
            AutomationProperties.SetAutomationId(copyBlock, "Chat_CodingTask_FindingDiffCopyBlock");
            AutomationProperties.SetHelpText(copyBlock, GameUi.T(
                "Copies the escaped snapshot block including context, regardless of display options. Other apps can read the clipboard.",
                "Copia il blocco con i caratteri speciali rappresentati e il contesto, indipendentemente dalla vista. Altre app possono leggere gli appunti."));
            var copyStatus = new TextBlock { TextWrapping = TextWrapping.Wrap };
            AutomationProperties.SetLiveSetting(copyStatus, AutomationLiveSetting.Polite);
            blockNavigation.Children.Add(copyBlock);
            blockNavigation.Children.Add(copyStatus);
            var snapshotBlockNumber = new TextBox
            {
                Header = GameUi.T("Original snapshot block number", "Numero originale del blocco nell’istantanea"),
                MaxLength = 16
            };
            var jumpToBlock = new Button { Content = GameUi.T("Go to matching block", "Vai al blocco corrispondente") };
            var jumpStatus = new TextBlock { TextWrapping = TextWrapping.Wrap };
            AutomationProperties.SetAutomationId(snapshotBlockNumber, "Chat_CodingTask_FindingDiffBlockNumber");
            AutomationProperties.SetAutomationId(jumpToBlock, "Chat_CodingTask_FindingDiffJumpBlock");
            AutomationProperties.SetHelpText(jumpToBlock, GameUi.T(
                "Uses the snapshot block number, not its position among matches. Only a block matching the current filters can be shown.",
                "Usa il numero del blocco nell’istantanea, non la posizione tra le corrispondenze. Si può mostrare solo un blocco compatibile con i filtri correnti."));
            AutomationProperties.SetLiveSetting(jumpStatus, AutomationLiveSetting.Polite);
            blockNavigation.Children.Add(snapshotBlockNumber);
            blockNavigation.Children.Add(jumpToBlock);
            blockNavigation.Children.Add(jumpStatus);
            AutomationProperties.SetAutomationId(oneBlock, "Chat_CodingTask_FindingDiffOneBlock");
            AutomationProperties.SetAutomationId(previousBlock, "Chat_CodingTask_FindingDiffPreviousBlock");
            AutomationProperties.SetAutomationId(nextBlock, "Chat_CodingTask_FindingDiffNextBlock");
            AutomationProperties.SetAutomationId(blockPosition, "Chat_CodingTask_FindingDiffBlockPosition");
            AutomationProperties.SetLiveSetting(blockPosition, AutomationLiveSetting.Polite);
            text.Children.Add(oneBlock);
            text.Children.Add(blockNavigation);
            var locateSide = new ComboBox { Header = GameUi.T("Snapshot side", "Lato dell’istantanea") };
            locateSide.Items.Add(GameUi.T("After the changes", "Dopo le modifiche"));
            locateSide.Items.Add(GameUi.T("Before the changes", "Prima delle modifiche"));
            locateSide.SelectedIndex = 0;
            var locateLine = new TextBox
            {
                Header = GameUi.T("Line number in the snapshot", "Numero di riga nell’istantanea"),
                Text = finding.StartLine.ToString(System.Globalization.CultureInfo.InvariantCulture), MaxLength = 16
            };
            var locateBlock = new Button { Content = GameUi.T("Show matching block", "Mostra il blocco corrispondente") };
            var locateStatus = new TextBlock { TextWrapping = TextWrapping.Wrap };
            var focusedLine = new TextBlock
            {
                FontFamily = new FontFamily("Consolas"), TextWrapping = TextWrapping.Wrap,
                Visibility = Visibility.Collapsed
            };
            AutomationProperties.SetName(focusedLine, GameUi.T("Old line, new line, exact snapshot row",
                "Riga prima, riga dopo, riga esatta dell’istantanea"));
            AutomationProperties.SetAutomationId(focusedLine, "Chat_CodingTask_FindingDiffFocusLine");
            AutomationProperties.SetAutomationId(locateSide, "Chat_CodingTask_FindingDiffLocateSide");
            AutomationProperties.SetAutomationId(locateLine, "Chat_CodingTask_FindingDiffLocateLine");
            AutomationProperties.SetAutomationId(locateBlock, "Chat_CodingTask_FindingDiffLocateBlock");
            AutomationProperties.SetAutomationId(locateStatus, "Chat_CodingTask_FindingDiffLocateStatus");
            AutomationProperties.SetLiveSetting(locateStatus, AutomationLiveSetting.Polite);
            AutomationProperties.SetHelpText(locateBlock, GameUi.T(
                "Finds a block among the current filters, including its unchanged lines. It does not open the current file.",
                "Trova un blocco tra i filtri correnti, comprese le righe invariate. Non apre il file corrente."));
            text.Children.Add(new Expander
            {
                Header = GameUi.T("Find a snapshot line", "Trova una riga nell’istantanea"),
                Content = new StackPanel { Spacing = 6, Children = { locateSide, locateLine, locateBlock, locateStatus, focusedLine } }
            });
            var diffBlocks = new StackPanel { Spacing = 8 };
            var filterScroll = new ScrollViewer
            {
                Content = text,
                HorizontalScrollMode = ScrollMode.Disabled,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                IsTabStop = true
            };
            AutomationProperties.SetAutomationId(filterScroll, "Chat_CodingTask_FindingDiffControlsScroll");
            AutomationProperties.SetName(filterScroll, GameUi.T("Diff summary and filters", "Riepilogo e filtri del diff"));
            var diffScroll = new ScrollViewer
            {
                Content = diffBlocks,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                IsTabStop = true
            };
            AutomationProperties.SetAutomationId(diffScroll, "Chat_CodingTask_FindingDiffSnapshotScroll");
            AutomationProperties.SetName(diffScroll, GameUi.T("Verified file diff snapshot", "Istantanea verificata del diff del file"));

            // Give the scroll viewers finite, independent viewports. An Auto
            // controls row could consume the entire dialog before the diff was measured.
            var reviewedContent = new Grid { Height = CodingFindingDiffViewport.HeightFor(anchor.Size.Height), RowSpacing = 8 };
            reviewedContent.RowDefinitions.Add(new RowDefinition
                { Height = new GridLength(CodingFindingDiffViewport.ControlsWeight, GridUnitType.Star) });
            reviewedContent.RowDefinitions.Add(new RowDefinition
                { Height = new GridLength(CodingFindingDiffViewport.SnapshotWeight, GridUnitType.Star) });
            reviewedContent.Children.Add(filterScroll);
            Grid.SetRow(diffScroll, 1);
            reviewedContent.Children.Add(diffScroll);
            var rows = new List<(CodingHunkReviewPlanner.PickerHunkText Hunk, TextBlock Block, bool CoversReportedLines)>();
            for (int i = 0; i < hunks.Count; i++)
            {
                var hunk = hunks[i];
                var block = new TextBlock
                {
                    Text = hunk.Header + "\n" + hunk.Body,
                    FontFamily = new FontFamily("Consolas"),
                    FontSize = 11,
                    IsTextSelectionEnabled = true,
                    TextWrapping = TextWrapping.NoWrap
                };
                diffBlocks.Children.Add(block);
                // The admitted snapshot formats each hunk in the same order.
                rows.Add((hunk, block, finding.CoversReportedLines(repeated.Hunks[i])));
            }
            var compositions = rows.Select(row => CodingHunkReviewPlanner.ClassifySnapshotBlock(row.Hunk)).ToArray();
            var matchingRows = Enumerable.Range(0, rows.Count).ToList();
            int? selectedBlock = null;
            void ClearLocatedLine()
            {
                locateStatus.Text = string.Empty;
                focusedLine.Text = string.Empty;
                focusedLine.Visibility = Visibility.Collapsed;
            }
            void RenderFindingDiffSelection(int direction)
            {
                if (!isCurrent()) return;
                bool oneAtATime = oneBlock.IsChecked == true;
                jumpStatus.Text = string.Empty;
                jumpToBlock.IsEnabled = oneAtATime && matchingRows.Count > 0;
                if (!oneAtATime || direction != 0) ClearLocatedLine();
                var selection = oneAtATime
                    ? CodingHunkReviewPlanner.SelectSnapshotBlock(matchingRows, selectedBlock, direction) : null;
                selectedBlock = selection?.OriginalIndex;
                copyBlock.IsEnabled = selection is not null;
                copyStatus.Text = string.Empty;
                blockNavigation.Visibility = oneAtATime ? Visibility.Visible : Visibility.Collapsed;
                previousBlock.IsEnabled = selection is { MatchPosition: > 1 };
                nextBlock.IsEnabled = selection is { } current && current.MatchPosition < current.MatchCount;
                blockPosition.Text = selection is { } chosen
                    ? GameUi.T($"Match {chosen.MatchPosition} of {chosen.MatchCount} · snapshot block {chosen.OriginalIndex + 1} of {rows.Count}",
                        $"Corrispondenza {chosen.MatchPosition} di {chosen.MatchCount} · blocco {chosen.OriginalIndex + 1} di {rows.Count} nell’istantanea")
                    : oneAtATime ? GameUi.T("No matching block in this snapshot.", "Nessun blocco corrispondente nell’istantanea.") : string.Empty;
                int match = 0;
                for (int i = 0; i < rows.Count; i++)
                {
                    bool matches = match < matchingRows.Count && matchingRows[match] == i;
                    if (matches) match++;
                    rows[i].Block.Visibility = matches && (!oneAtATime || selectedBlock == i) ? Visibility.Visible : Visibility.Collapsed;
                }
                diffScroll.ChangeView(null, 0, null, true);
            }
            copyBlock.Click += (_, _) =>
            {
                if (!isCurrent() || oneBlock.IsChecked != true || !copyBlock.IsEnabled
                    || CodingHunkReviewPlanner.ReadSnapshotBlockForCopy(hunks, matchingRows, selectedBlock) is not { } exact)
                    return;
                bool copied;
                try
                {
                    var package = new DataPackage();
                    package.SetText(exact);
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
                copyStatus.Text = copied
                    ? GameUi.T("Copied the full escaped snapshot block.", "Blocco completo dell’istantanea copiato.")
                    : GameUi.T("Could not copy the snapshot block.", "Impossibile copiare il blocco dell’istantanea.");
            };
            oneBlock.Checked += (_, _) => RenderFindingDiffSelection(0);
            oneBlock.Unchecked += (_, _) => RenderFindingDiffSelection(0);
            previousBlock.Click += (_, _) => RenderFindingDiffSelection(-1);
            nextBlock.Click += (_, _) => RenderFindingDiffSelection(1);
            snapshotBlockNumber.TextChanged += (_, _) => jumpStatus.Text = string.Empty;
            jumpToBlock.Click += (_, _) =>
            {
                if (!isCurrent() || oneBlock.IsChecked != true || !jumpToBlock.IsEnabled) return;
                if (CodingHunkReviewPlanner.LocateSnapshotBlockNumber(matchingRows, rows.Count,
                    snapshotBlockNumber.Text) is not { } found)
                {
                    jumpStatus.Text = GameUi.T("Enter a snapshot block number that matches the current filters.",
                        "Inserisci il numero di un blocco dell’istantanea che corrisponda ai filtri correnti.");
                    return;
                }
                ClearLocatedLine();
                selectedBlock = found.OriginalIndex;
                RenderFindingDiffSelection(0);
            };
            locateLine.TextChanged += (_, _) => ClearLocatedLine();
            locateSide.SelectionChanged += (_, _) => ClearLocatedLine();
            locateBlock.Click += (_, _) =>
            {
                if (!isCurrent()) return;
                ClearLocatedLine();
                if (!CodingHunkReviewPlanner.TryParseSnapshotLine(locateLine.Text, out int line)
                    || locateSide.SelectedIndex is not (0 or 1))
                {
                    locateStatus.Text = GameUi.T("Choose a side and enter a positive whole line number.",
                        "Scegli un lato e inserisci un numero di riga intero positivo.");
                    return;
                }
                if (CodingHunkReviewPlanner.LocateSnapshotLine(repeated.Hunks, matchingRows, line,
                        oldSide: locateSide.SelectedIndex == 1) is not { } found)
                {
                    locateStatus.Text = GameUi.T("No unique matching block contains that line on this side.",
                        "Nessun blocco univoco corrispondente contiene quella riga su questo lato.");
                    return;
                }
                selectedBlock = found.OriginalIndex;
                if (oneBlock.IsChecked == true) RenderFindingDiffSelection(0);
                else oneBlock.IsChecked = true;
                locateStatus.Text = GameUi.T($"Line {line} is in snapshot block {found.OriginalIndex + 1}.",
                    $"La riga {line} è nel blocco {found.OriginalIndex + 1} dell’istantanea.");
                bool oldSide = locateSide.SelectedIndex == 1;
                string? exactRow = numbered is not null
                    ? CodingHunkReviewPlanner.FocusNumberedSnapshotLine(numbered[found.OriginalIndex], line, oldSide)
                    : CodingHunkReviewPlanner.FocusNumberedSnapshotLine(hunks[found.OriginalIndex],
                        repeated.Hunks[found.OriginalIndex], line, oldSide);
                if (exactRow is { } focus)
                {
                    locateStatus.Text += "\n" + GameUi.T("Old line · New line · Exact row",
                        "Riga prima · Riga dopo · Riga esatta");
                    focusedLine.Text = focus;
                    focusedLine.Visibility = Visibility.Visible;
                }
                else
                    locateStatus.Text += GameUi.T(" The exact row is unavailable within the preview limits.",
                        " La riga esatta non è disponibile entro i limiti dell’anteprima.");
            };
            bool clearingFindingDiffFilters = false;
            void ApplyFindingDiffFilters()
            {
                if (!isCurrent() || clearingFindingDiffFilters) return;
                ClearLocatedLine();
                matchingRows.Clear();
                bool onlyReportedLines = lineFilter.IsChecked == true;
                var side = sideFilter.SelectedIndex switch
                {
                    1 => CodingHunkReviewPlanner.ChangedSide.Additions,
                    2 => CodingHunkReviewPlanner.ChangedSide.Removals,
                    _ => CodingHunkReviewPlanner.ChangedSide.Both
                };
                CodingHunkReviewPlanner.SnapshotBlockComposition? composition = compositionFilter.SelectedIndex switch
                {
                    1 => CodingHunkReviewPlanner.SnapshotBlockComposition.AdditionsOnly,
                    2 => CodingHunkReviewPlanner.SnapshotBlockComposition.RemovalsOnly,
                    3 => CodingHunkReviewPlanner.SnapshotBlockComposition.Mixed,
                    _ => null
                };
                bool literal = literalFilter.IsChecked == true;
                string query = filter.Text;
                for (int i = 0; i < rows.Count; i++)
                {
                    var (hunk, _, coversReportedLines) = rows[i];
                    bool visible = (composition is null || compositions[i] == composition)
                        && (!onlyReportedLines || coversReportedLines)
                        && (literal ? CodingHunkReviewPlanner.MatchesLiteralChangedText(repeated.Hunks[i], query, side)
                            : CodingHunkReviewPlanner.MatchesChangedText(hunk, filter.Text, side));
                    if (visible) matchingRows.Add(i);
                }
                RenderFindingDiffSelection(0);
                clearFilter.IsEnabled = composition is not null || onlyReportedLines || literal || query.Length != 0
                    || side != CodingHunkReviewPlanner.ChangedSide.Both;
                filterStatus.Visibility = clearFilter.IsEnabled ? Visibility.Visible : Visibility.Collapsed;
                filterStatus.Text = matchingRows.Count == 0
                    ? GameUi.T("No blocks in this snapshot match the selected filters. Clear the filters to see all blocks.",
                        "Nessun blocco nell’istantanea corrisponde ai filtri selezionati. Azzera i filtri per vedere tutti i blocchi.")
                    : GameUi.T($"{matchingRows.Count} of {rows.Count} blocks in the verified snapshot match the filters.",
                        $"{matchingRows.Count} blocchi su {rows.Count} nell’istantanea verificata corrispondono ai filtri.");
            }
            void ToggleContext()
            {
                if (!isCurrent()) return;
                bool compact = compactView.IsChecked == true;
                bool numbers = showNumbers.IsChecked == true && numbered is not null;
                compactNotice.Visibility = compact ? Visibility.Visible : Visibility.Collapsed;
                numberLegend.Visibility = numbers ? Visibility.Visible : Visibility.Collapsed;
                for (int i = 0; i < rows.Count; i++)
                {
                    var (hunk, block, _) = rows[i];
                    block.Text = hunk.Header + "\n" + (numbers && numbered is not null
                        ? (compact ? numbered[i].ChangesOnly : numbered[i].WithContext)
                        : (compact ? CodingHunkReviewPlanner.WithoutContext(hunk) : hunk.Body));
                }
            }
            compactView.Checked += (_, _) => ToggleContext();
            compactView.Unchecked += (_, _) => ToggleContext();
            showNumbers.Checked += (_, _) => ToggleContext();
            showNumbers.Unchecked += (_, _) => ToggleContext();
            filter.TextChanged += (_, _) => ApplyFindingDiffFilters();
            literalFilter.Checked += (_, _) => ApplyFindingDiffFilters();
            literalFilter.Unchecked += (_, _) => ApplyFindingDiffFilters();
            sideFilter.SelectionChanged += (_, _) => ApplyFindingDiffFilters();
            compositionFilter.SelectionChanged += (_, _) => ApplyFindingDiffFilters();
            lineFilter.Checked += (_, _) => ApplyFindingDiffFilters();
            lineFilter.Unchecked += (_, _) => ApplyFindingDiffFilters();
            clearFilter.Click += (_, _) =>
            {
                if (!isCurrent() || clearingFindingDiffFilters) return;
                // The controls raise change events synchronously. An intermediate filter
                // could discard the selected block even though the final reset shows it.
                clearingFindingDiffFilters = true;
                try
                {
                    lineFilter.IsChecked = false;
                    literalFilter.IsChecked = false;
                    sideFilter.SelectedIndex = 0;
                    compositionFilter.SelectedIndex = 0;
                    filter.Text = string.Empty;
                }
                finally
                {
                    clearingFindingDiffFilters = false;
                }
                ApplyFindingDiffFilters();
                filter.Focus(FocusState.Programmatic);
            };
            var preview = new ContentDialog
            {
                XamlRoot = anchor,
                Title = GameUi.T("Published finding file diff", "Diff del file segnalato"),
                Content = reviewedContent,
                CloseButtonText = GameUi.T("Close", "Chiudi"),
                DefaultButton = ContentDialogButton.Close
            };
            AutomationProperties.SetAutomationId(preview, "Chat_CodingTask_FindingDiffDialog");
            if (isCurrent()) await preview.ShowAsync();
        }
    }
}
