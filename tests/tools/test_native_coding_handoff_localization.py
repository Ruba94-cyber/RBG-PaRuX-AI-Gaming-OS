"""Portable source contract for WinUI coding-task strings and accessible help."""

from pathlib import Path
import re
import unittest


VIEW = (
    Path(__file__).resolve().parents[2]
    / "src/PaRuX.App/Views/ChatView.NativeCodingHandoff.cs"
)


APPLY_DISPATCH_GATES = {
    "MultiRepositoryApplyService": r"!IsCurrent\(\)",
    "CodeWorktreeApplyService": r"!IsCurrent\(\) \|\| !DestinationStillCurrent\(\)",
}


class NativeCodingHandoffLocalizationTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.source = VIEW.read_text(encoding="utf-8-sig")

    def test_completed_badge_keeps_core_evidence_gate_and_routes_it_to_localized_copy(self):
        self.assertIn("verification.IsVerified && CodingTaskApplyAdmissionPolicy.CanApply", self.source)
        self.assertIn("badgeText.Text = verification.IsVerified && !isAccepted", self.source)
        self.assertIn('"Completed · evidence not approved", "Completato · prove non approvate"', self.source)
        for key, italian in {
            "VerifiedBadge": "Completato e verificato",
            "UnverifiedBadge": "Completato, non verificato",
            "FailedBadge": "Verifica non riuscita",
        }.items():
            self.assertIn(f'{key} => T(verification.Badge, "{italian}")', self.source)
        self.assertIn('T(verification.Badge, "Completato, verifica non confermata")', self.source)
        self.assertIn(": LocalizeCodingVerificationBadge(verification);", self.source)

    def test_live_review_counts_and_known_fallback_statuses_use_bilingual_text(self):
        self.assertIn("Text = LocalizeCodingReviewStatus(reviewModel)", self.source)
        self.assertIn("statusText.Text = LocalizeCodingReviewStatus(reviewModel)", self.source)
        self.assertIn("File accettati: {review.AcceptedCount} di {review.TotalFiles}", self.source)
        self.assertIn("Seleziona almeno un file per applicare le modifiche.", self.source)
        # When available, leave actual Core stage evidence as-is; translate only known fallback labels.
        self.assertIn("? task.Stage : LocalizeCodingStageFallback(statusStr)", self.source)
        self.assertIn('"queued" => T("Queued", "In coda")', self.source)
        self.assertIn('"blocked" => T("Blocked", "Bloccato")', self.source)
        self.assertIn('_ => T("Unknown status", "Stato sconosciuto")', self.source)

    def test_full_file_apply_uses_the_same_ownership_at_dispatch_and_recovery(self):
        apply = self.source.split("private async Task ApplyReviewedChangesAsync", 1)[1]
        apply = apply.split("private async Task UndoAppliedChangesAsync", 1)[0]
        self.assertIn("session.ConversationChanged += ownership.Invalidate;", apply)
        self.assertIn("session.ConversationChanged -= ownership.Invalidate;", apply)
        self.assertIn("await confirmation.ShowAsync();\n                if (!IsCurrent()) return;", apply)
        for service, gate in APPLY_DISPATCH_GATES.items():
            self.assertRegex(
                apply,
                rf"if \({gate}\) return;\s+\w+ result = await {service}\.ApplyAsync\(",
            )
        self.assertEqual(apply.count("applied = result.Success;\n                    if (!IsCurrent()) return;"), 2)
        self.assertEqual(
            len(re.findall(r"session\.AppendAssistantNotice\([\s\S]*?\);\s+if \(!IsCurrent\(\)\) return;", apply)),
            2,
        )
        self.assertRegex(
            apply,
            r"await ResolveUnresolvedShadowRecoveryAsync\(anchor, originalRoot,\s+result\.UnresolvedRecoveryDirectory, IsCurrent\);",
        )
        self.assertRegex(apply, r"if \(tookApplyLatch\)\s+\{\s+applyButton.IsEnabled = !applied;")

    def test_full_confirmation_and_dispatch_share_selection_without_promising_partial_multi_apply(self):
        apply = self.source.split("private async Task ApplyReviewedChangesAsync", 1)[1]
        apply = apply.split("private async Task UndoAppliedChangesAsync", 1)[0]
        self.assertIn("if (multiMode && !selection.AllowsWholeSetApply)", apply.split("new ContentDialog", 1)[0])
        self.assertIn("ApplyReviewedChangesAsync(message, reviewModel, applyButton, undoButton)", self.source)
        self.assertRegex(
            apply,
            r"TryGetValue\(message, out CodingTaskReviewModel\? current\)\s+&& ReferenceEquals\(reviewModel, current\);",
        )
        self.assertRegex(
            apply,
            r"if \(!ReviewModelStillCurrent\(\)\)\s+\{\s+ShowReviewChanged\(\);\s+return;\s+\}"
            r"\s+CodingReviewSelection selection = reviewModel\.CaptureSelection\(\);",
        )
        self.assertIn("ReviewModelStillCurrent() && selection.Matches(reviewModel.CaptureSelection())", apply)
        self.assertIn("all reviewed changes across all repositories", apply)
        self.assertIn("selection.FormatSingleRepositoryConfirmation(targetName, isShadow)", apply)
        self.assertIn("selection.HasFiles ? selection.AcceptedPaths : null, taskId: taskId", apply)
        for service, gate in APPLY_DISPATCH_GATES.items():
            self.assertRegex(
                apply,
                rf"if \(!SelectionStillCurrent\(\)\) return;\s+if \({gate}\) return;\s+\w+ result = await {service}\.ApplyAsync\(",
            )

    def test_single_repository_apply_passes_the_original_reviewed_destination(self):
        apply = self.source.split("private async Task ApplyReviewedChangesAsync", 1)[1]
        apply = apply.split("private async Task UndoAppliedChangesAsync", 1)[0]
        self.assertIn("AgentRepositoryApplyAuthority.MatchesReviewedDestination(reviewedCardWorkspace,", apply)
        self.assertIn("message.CodeWorkspacePath, reviewedOriginal, currentOriginal)", apply)
        self.assertRegex(
            apply,
            r"if \(!IsCurrent\(\) \|\| !DestinationStillCurrent\(\)\) return;\s+"
            r"CodeApplyResult result = await CodeWorktreeApplyService\.ApplyAsync\("
            r"[^;]*?reviewedOriginalPath: reviewedOriginal\);",
        )

    def test_existing_full_file_undo_is_bound_to_exact_typed_offer_and_chat(self):
        undo = self.source.split("private async Task UndoAppliedChangesAsync", 1)[1]
        undo = undo.split("private async Task ResolveUnresolvedShadowRecoveryAsync", 1)[0]
        self.assertIn("new CodingUndoOffer(message, taskId, result.UndoId)", self.source)
        self.assertIn("UndoAppliedChangesAsync(message, applyButton, undoButton)", self.source)
        self.assertIn("ReferenceEquals(offer.Message, message)", undo)
        self.assertIn("ReferenceEquals(undoButton.Tag, offer)", undo)
        self.assertIn("session.ConversationChanged += ownership.Invalidate;", undo)
        self.assertIn("session.ConversationChanged -= ownership.Invalidate;", undo)
        self.assertRegex(
            undo,
            r"if \(!IsCurrent\(\)\) return;\s+// [^\n]+\n\s+CodeApplyResult result = await "
            r"CodeWorktreeApplyService\.UndoAsync\(offer\.UndoId, CancellationToken.None\);",
        )
        self.assertIn("undone = result.Success;\n                if (!IsCurrent()) return;", undo)
        self.assertRegex(undo, r"session\.AppendAssistantNotice\([^\n]+\);\s+if \(!IsCurrent\(\)\) return;")
        self.assertIn("if (tookUndoLatch && IsCurrent())", undo)

    def test_accessible_help_matches_visible_tooltip_on_all_three_actions(self):
        self.assertIn("ToolTipService.SetToolTip(element, help);", self.source)
        self.assertIn("AutomationProperties.SetHelpText(element, help);", self.source)
        for button in ("applyButton", "undoButton", "revertButton"):
            self.assertIn(f"SetCodingActionHelp({button}, T(", self.source)
        self.assertIn("PaRuX non esegue commit o push.", self.source)
        self.assertIn("se nel frattempo i file interessati non sono cambiati.", self.source)
        self.assertIn("le tue modifiche non vengono toccate.", self.source)


if __name__ == "__main__":
    unittest.main()
