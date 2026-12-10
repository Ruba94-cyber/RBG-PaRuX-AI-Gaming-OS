"""Portable integration contracts for the native Settings source, not a WinUI test."""

from pathlib import Path
import unittest
import xml.etree.ElementTree as ET


ROOT = Path(__file__).resolve().parents[2]
APP = ROOT / "src/PaRuX.App"
XAML_NAME = "{http://schemas.microsoft.com/winfx/2006/xaml}Name"
IT = "{using:PaRuX.Views}"


class WebBrowserSessionSettingsTests(unittest.TestCase):
    def setUp(self):
        self.view = (APP / "Views/SettingsView.BrowserSessions.cs").read_text(encoding="utf-8")
        self.client = (APP / "Services/RemoteAccessClient.BrowserSessions.cs").read_text(encoding="utf-8")

    def test_selective_and_all_controls_remain_separate_and_localized(self):
        settings = ET.parse(APP / "Views/SettingsView.xaml").getroot()
        section = next(item for item in settings.iter() if item.get(XAML_NAME) == "BrowserAccessSection")
        controls = {item.get(XAML_NAME): item for item in section.iter()}
        self.assertEqual("ManageWebSessions_Click", controls["ManageWebSessionsButton"].get("Click"))
        self.assertEqual("SignOutWebSessions_Click", controls["SignOutWebSessionsButton"].get("Click"))
        self.assertEqual("Gestisci i browser connessi", controls["ManageWebSessionsButton"].get(IT + "Loc.ItContent"))
        self.assertIn("AutomationProperties.LiveSetting", controls["WebSessionManagementStatusText"].attrib)

    def test_departure_is_sticky_and_dialog_dispatch_requires_exact_choice(self):
        self.assertIn("Unloaded += OnUnloaded", self.view)
        self.assertIn("anchor.Unloaded += OnUnloaded", self.view)
        self.assertIn("RegisterPropertyChangedCallback(UIElement.VisibilityProperty", self.view)
        self.assertIn("lifetime.Cancel()", self.view)
        self.assertIn("lifetime.IsCancellationRequested", self.view)
        self.assertIn("ReferenceEquals(modal.XamlRoot, root)", self.view)
        self.assertIn("IsPrimaryButtonEnabled = false", self.view)
        self.assertIn("DefaultButton = ContentDialogButton.Close", self.view)
        confirmation = self.view.index("await modal.ShowAsync() != ContentDialogResult.Primary")
        identity = self.view.index("ReferenceEquals(confirmed, currentRow)", confirmation)
        dispatch = self.view.index("await service.SignOutBrowserSessionAsync(offer, confirmed", identity)
        refresh = self.view.index("await RefreshWebAccessAsync(offer, IsCurrent, lifetime.Token)", dispatch)
        self.assertGreater(refresh, dispatch)
        self.assertNotIn(".Handle", self.view)
        self.assertNotIn("SignOutAllBrowsersAsync", self.view)

    def test_client_pins_admitted_core_and_only_accepts_exact_204(self):
        self.assertIn("LoadIntoBufferAsync(MaximumBrowserSessionResponseBytes", self.client)
        self.assertIn("TryGetAuthenticatedRunningAsync(readToken)", self.client)
        self.assertIn("Array.AsReadOnly((BrowserSessionRow[])rows.Clone())", self.client)
        self.assertIn("ReferenceEquals(offered, row)", self.client)
        self.assertIn("Interlocked.CompareExchange(ref _claimed, 1, 0)", self.client)
        mutation = self.client.split("SignOutBrowserSessionAsync", 1)[1].split("ParseBrowserSessionRows", 1)[0]
        self.assertNotIn("EnsureRunningAsync", mutation)
        self.assertIn("!offer.Matches(current)", mutation)
        self.assertNotIn("ReadAsStringAsync", mutation)
        self.assertNotIn("IsSuccessStatusCode", mutation)
        self.assertIn('offer.Endpoint.TrimEnd(\'/\') + BrowserSessionsPath + "/revoke"', mutation)
        self.assertIn("JsonContent.Create(new WebBrowserSessionRevocationRequest { ManagementHandle = row.Handle })",
                      mutation)
        self.assertIn("HttpStatusCode.NoContent => BrowserSessionSignOutOutcome.SignedOut", mutation)
        self.assertIn("HttpStatusCode.NotFound => BrowserSessionSignOutOutcome.Stale", mutation)


if __name__ == "__main__":
    unittest.main()
