"""Portable contracts for the preview-only Dataset Hub WinUI action."""

import pathlib
import unittest


ROOT = pathlib.Path(__file__).resolve().parents[2]
APP = ROOT / "src" / "PaRuX.App"
VIEW = (APP / "Views" / "LifecycleLabView.GroupedSplit.cs").read_text(encoding="utf-8")
MAIN = (APP / "Views" / "LifecycleLabView.cs").read_text(encoding="utf-8")
CLIENT = (APP / "Services" / "DatasetHubClient.cs").read_text(encoding="utf-8")


class GroupedSplitPreviewUiTests(unittest.TestCase):
    def test_preview_separate_from_existing_row_split(self):
        self.assertIn("content.Children.Add(BuildGroupedSplitPreview());", MAIN)
        self.assertIn("await SplitDatasetAsync()", MAIN)
        self.assertIn("await PreviewGroupedSplitAsync()", VIEW)
        self.assertNotIn("SplitAsync(", VIEW.replace("PreviewGroupedSplitAsync(", ""))
        self.assertNotIn("Save", VIEW)
        self.assertNotIn("_sourcePath", VIEW)
        self.assertIn('"/api/v1/datasets/grouped-split/preview", request, ct', CLIENT)

    def test_only_picked_local_jsonl_uses_exact_column(self):
        self.assertIn('FileTypeFilter.Add(".jsonl")', VIEW)
        self.assertIn('FileTypeFilter.Add(".ndjson")', VIEW)
        self.assertIn("char.IsAsciiLetter(path[0])", VIEW)
        self.assertIn("SourcePath = path", VIEW)
        self.assertIn("GroupColumn = column", VIEW)
        self.assertNotIn(".Trim()", VIEW)
        self.assertIn("TrainBasisPoints = 8000", VIEW)
        self.assertIn("ValidationBasisPoints = 1000", VIEW)
        self.assertIn("Seed = 42", VIEW)

    def test_stale_picker_and_transport_are_fenced(self):
        self.assertIn("TextChanged += (_, _) => InvalidateGroupedSplitPreview()", VIEW)
        self.assertIn("Unloaded += (_, _) => InvalidateGroupedSplitPreview()", VIEW)
        self.assertIn("RegisterPropertyChangedCallback(VisibilityProperty", VIEW)
        self.assertIn("_groupedSplitPreviewCts?.Cancel()", VIEW)
        self.assertIn("ReferenceEquals(XamlRoot, root)", VIEW)
        self.assertIn("ReferenceEquals(App.MainWin, window)", VIEW)
        self.assertIn("await picker.PickSingleFileAsync();\n                if (!StillCurrent()", VIEW)
        self.assertIn("}, cts.Token);\n                if (!StillCurrent()) return;", VIEW)
        self.assertIn("if (StillCurrent()) _groupedSplitSummary.Text = summary;", VIEW)

    def test_output_is_aggregate_and_requires_exact_response(self):
        self.assertIn('"whole-group-deficit-sha256-v1", StringComparison.Ordinal', VIEW)
        self.assertIn("train.Rows + validation.Rows + test.Rows != preview.SourceRows", VIEW)
        self.assertIn("train.Groups + validation.Groups + test.Groups != preview.TotalGroups", VIEW)
        self.assertIn('ToString("P1", CultureInfo.CurrentCulture)', VIEW)
        self.assertNotIn("ex.Message", VIEW)
        self.assertNotIn("+ path", VIEW)
        self.assertNotIn("+ column", VIEW)
        self.assertIn("No split files were created and no training was started.", VIEW)


if __name__ == "__main__":
    unittest.main()
