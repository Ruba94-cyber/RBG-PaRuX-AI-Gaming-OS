using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using PaRuX.Contracts;
using PaRuX.Services;

namespace PaRuX.Views
{
    public sealed partial class LifecycleLabView
    {
        private readonly TextBox _groupedSplitColumn = new()
        {
            Header = T("Group column (exact name)", "Colonna di raggruppamento (nome esatto)"),
            PlaceholderText = T("For example, conversation_id", "Per esempio, conversation_id"),
            MaxLength = 256
        };
        private readonly Button _groupedSplitPreviewButton = new()
        {
            Content = T("Choose JSONL and preview grouped split…", "Scegli un JSONL e visualizza la divisione per gruppi…"),
            MinHeight = 40
        };
        private readonly TextBlock _groupedSplitSummary = new() { TextWrapping = TextWrapping.Wrap };
        private CancellationTokenSource? _groupedSplitPreviewCts;

        private void InitializeGroupedSplitPreview()
        {
            _groupedSplitColumn.TextChanged += (_, _) => InvalidateGroupedSplitPreview();
            Unloaded += (_, _) => InvalidateGroupedSplitPreview();
            RegisterPropertyChangedCallback(VisibilityProperty, (_, _) =>
            {
                if (Visibility != Visibility.Visible) InvalidateGroupedSplitPreview();
            });
        }

        private StackPanel BuildGroupedSplitPreview()
        {
            Id(_groupedSplitColumn, "LifecycleLab_GroupedSplitColumn_TextBox");
            Id(_groupedSplitPreviewButton, "LifecycleLab_GroupedSplitPreview_Button");
            Id(_groupedSplitSummary, "LifecycleLab_GroupedSplitSummary_Text");
            _groupedSplitPreviewButton.Click += async (_, _) => await PreviewGroupedSplitAsync();
            var content = new StackPanel { Spacing = 6 };
            content.Children.Add(new TextBlock
            {
                TextWrapping = TextWrapping.Wrap,
                Text = T("Grouped preview: keep rows with the same group value together. Target: 80% training, 10% validation, 10% test (seed 42). Whole groups may change the actual proportions. No split files are created and no training starts.",
                    "Anteprima per gruppi: le righe con lo stesso valore restano insieme. Obiettivo: 80% training, 10% validazione, 10% test (seed 42). Mantenere interi i gruppi può cambiare le percentuali effettive. Non vengono creati file di suddivisione e non viene avviato alcun training.")
            });
            content.Children.Add(_groupedSplitColumn);
            content.Children.Add(_groupedSplitPreviewButton);
            content.Children.Add(_groupedSplitSummary);
            return content;
        }

        private void InvalidateGroupedSplitPreview()
        {
            _groupedSplitPreviewCts?.Cancel();
            _groupedSplitSummary.Text = string.Empty;
        }

        private async Task PreviewGroupedSplitAsync()
        {
            if (_groupedSplitPreviewCts != null || !IsLoaded || Visibility != Visibility.Visible
                || XamlRoot is not XamlRoot root || App.MainWin is not Window window)
                return;
            string column = _groupedSplitColumn.Text ?? string.Empty;
            if (string.IsNullOrWhiteSpace(column) || column.Any(char.IsControl))
            {
                _groupedSplitSummary.Text = T("Enter the exact, case-sensitive name of a string group column.",
                    "Inserisci il nome esatto di una colonna di raggruppamento testuale, rispettando maiuscole e minuscole.");
                return;
            }

            using var cts = new CancellationTokenSource();
            _groupedSplitPreviewCts = cts;
            _groupedSplitSummary.Text = string.Empty;
            _groupedSplitPreviewButton.IsEnabled = false;
            bool StillCurrent() => ReferenceEquals(_groupedSplitPreviewCts, cts)
                && !cts.IsCancellationRequested && IsLoaded && Visibility == Visibility.Visible
                && ReferenceEquals(XamlRoot, root) && ReferenceEquals(App.MainWin, window)
                && string.Equals(_groupedSplitColumn.Text, column, StringComparison.Ordinal);
            try
            {
                var picker = new Windows.Storage.Pickers.FileOpenPicker
                {
                    SuggestedStartLocation = Windows.Storage.Pickers.PickerLocationId.DocumentsLibrary
                };
                picker.FileTypeFilter.Add(".jsonl");
                picker.FileTypeFilter.Add(".ndjson");
                WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(window));
                if (!StillCurrent()) return;
                Windows.Storage.StorageFile? selected = await picker.PickSingleFileAsync();
                if (!StillCurrent() || selected == null) return;

                string path = selected.Path;
                string extension = Path.GetExtension(path);
                if (path.Length < 3 || !char.IsAsciiLetter(path[0]) || path[1] != ':'
                    || path[2] != '\\'
                    || (!string.Equals(extension, ".jsonl", StringComparison.OrdinalIgnoreCase)
                        && !string.Equals(extension, ".ndjson", StringComparison.OrdinalIgnoreCase)))
                {
                    _groupedSplitSummary.Text = T("Choose a local JSONL or NDJSON file.", "Scegli un file JSONL o NDJSON locale.");
                    return;
                }
                _groupedSplitSummary.Text = T("Checking the local grouped split…", "Verifica della divisione locale per gruppi…");
                if (!StillCurrent()) return;
                var preview = await DatasetHubClient.Current.PreviewGroupedSplitAsync(new GroupedDatasetSplitRequest
                {
                    SourcePath = path,
                    GroupColumn = column,
                    TrainBasisPoints = 8000,
                    ValidationBasisPoints = 1000,
                    Seed = 42
                }, cts.Token);
                if (!StillCurrent()) return;

                if (!string.Equals(preview.Algorithm, "whole-group-deficit-sha256-v1", StringComparison.Ordinal)
                    || !IsGroupedSplitHash(preview.SourceSha256) || !IsGroupedSplitHash(preview.PreviewSha256)
                    || preview.SourceRows <= 0 || preview.TotalGroups <= 0
                    || preview.Train is not { } train || preview.Validation is not { } validation || preview.Test is not { } test
                    || !ValidPart(train.Rows, train.Groups, train.Bytes, train.Sha256)
                    || !ValidPart(validation.Rows, validation.Groups, validation.Bytes, validation.Sha256)
                    || !ValidPart(test.Rows, test.Groups, test.Bytes, test.Sha256)
                    || (decimal)train.Rows + validation.Rows + test.Rows != preview.SourceRows
                    || (decimal)train.Groups + validation.Groups + test.Groups != preview.TotalGroups)
                {
                    _groupedSplitSummary.Text = GroupedSplitUnavailable();
                    return;
                }

                string describe(string label, long rows, long groups) =>
                    label + ": " + rows.ToString("N0", CultureInfo.CurrentCulture)
                    + T(" rows, ", " righe, ") + groups.ToString("N0", CultureInfo.CurrentCulture)
                    + T(" groups (", " gruppi (")
                    + ((decimal)rows / preview.SourceRows).ToString("P1", CultureInfo.CurrentCulture) + ")";
                string summary = T("Actual row proportions", "Percentuali effettive delle righe") + "\n"
                    + describe(T("Training", "Training"), train.Rows, train.Groups) + "\n"
                    + describe(T("Validation", "Validazione"), validation.Rows, validation.Groups) + "\n"
                    + describe(T("Test", "Test"), test.Rows, test.Groups) + "\n"
                    + T("Preview only. No split files were created and no training was started.",
                        "Solo anteprima. Non è stato creato alcun file di suddivisione e non è stato avviato alcun training.");
                if (StillCurrent()) _groupedSplitSummary.Text = summary;
            }
            catch (Exception)
            {
                // Do not display Core's raw error details, which may contain local paths.
                if (StillCurrent()) _groupedSplitSummary.Text = GroupedSplitUnavailable();
            }
            finally
            {
                if (ReferenceEquals(_groupedSplitPreviewCts, cts))
                {
                    _groupedSplitPreviewCts = null;
                    _groupedSplitPreviewButton.IsEnabled = true;
                }
            }
        }

        private static bool IsGroupedSplitHash(string? value) =>
            value is { Length: 64 } && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

        private static bool ValidPart(long rows, long groups, long bytes, string? hash) =>
            rows > 0 && groups > 0 && groups <= rows && bytes > 0 && IsGroupedSplitHash(hash);

        private static string GroupedSplitUnavailable() =>
            T("Grouped preview unavailable. Check that PaRuX Core supports it, and that the selected JSONL contains the exact string group column.",
                "Anteprima per gruppi non disponibile. Verifica che PaRuX Core la supporti e che il JSONL selezionato contenga la colonna testuale indicata.");
    }
}
