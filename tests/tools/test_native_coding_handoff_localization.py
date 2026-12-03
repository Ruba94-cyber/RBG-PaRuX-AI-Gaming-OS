"""Portable source contract for WinUI coding-task strings and accessible help."""

from pathlib import Path
import unittest


VIEW = (
    Path(__file__).resolve().parents[2]
    / "src/PaRuX.App/Views/ChatView.NativeCodingHandoff.cs"
)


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
