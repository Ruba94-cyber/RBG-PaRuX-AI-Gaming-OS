"""Portable source contract for the Windows Model Hub hardware details."""

from pathlib import Path
import unittest


VIEW = Path(__file__).resolve().parents[2] / "src/PaRuX.App/Views/ModelHubView.cs"


class ModelHubHardwareDetailLocalizationTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.view = VIEW.read_text(encoding="utf-8-sig")
        cls.summary = cls.view.split("private void RenderHardwareSummary()", 1)[1].split(
            "private async Task SearchAsync", 1
        )[0]

    def test_details_handle_missing_inventory_in_english_and_italian(self):
        self.assertIn('if (_hardware == null)', self.summary)
        self.assertIn("Hardware inventory is unavailable; PaRuX cannot confirm a VRAM fit.", self.summary)
        self.assertIn("PaRuX non può confermare che la VRAM sia sufficiente.", self.summary)

    def test_details_keep_the_reported_source_and_hardware_facts(self):
        self.assertIn("_hardware.GpuInventoryAvailable ? _hardware.GpuInventorySource", self.summary)
        self.assertIn('T("runtime fallback", "stima di ripiego dal runtime")', self.summary)
        self.assertIn('accelerator.AdapterName ?? T("Integrated GPU", "GPU integrata")', self.summary)
        self.assertIn('accelerator.AdapterName ?? T("Physical GPU", "GPU fisica")', self.summary)
        self.assertIn('accelerator.Backend', self.summary)
        self.assertIn("Hardware fit source: {source} · {gpu} · system RAM {systemRam}", self.summary)
        self.assertIn("Fonte della stima hardware: {source} · {gpu} · RAM di sistema {systemRam}", self.summary)
        self.assertIn("La VRAM di GPU distinte non viene sommata automaticamente", self.summary)

    def test_details_button_exposes_same_help_to_tooltip_and_assistive_technology(self):
        self.assertIn('SetAutomationId(_hardwareDetailsButton, "ModelHub_HardwareDetails_Button")', self.view)
        self.assertIn("ToolTipService.SetToolTip(_hardwareDetailsButton, hardwareDetailsHelp);", self.view)
        self.assertIn("AutomationProperties.SetHelpText(_hardwareDetailsButton, hardwareDetailsHelp);", self.view)
        self.assertIn("Show the hardware PaRuX detected", self.view)
        self.assertIn("Mostra l'hardware rilevato da PaRuX", self.view)


if __name__ == "__main__":
    unittest.main()
