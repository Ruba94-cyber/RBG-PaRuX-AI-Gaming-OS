using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using PaRuX.Contracts;
using PaRuX.Services;

namespace PaRuX.Views;

public sealed partial class LifecycleLabView
{
    private Button BuildPdfPagesRecipeAction()
    {
        var button = new Button
        {
            Content = T("Preview a dataset from selected PDF pages…", "Anteprima dataset da pagine PDF selezionate…"),
            MinHeight = 40
        };
        Id(button, "LifecycleLab_PdfPagesRecipe_Button");
        button.Click += async (_, _) => await PreviewPdfPagesRecipeAsync(button);
        _trainingPath.TextChanged += (_, _) => ++_pdfRecipeTrainingRevision;
        _trainingMethod.SelectionChanged += (_, _) => ++_pdfRecipeTrainingRevision;
        _textField.TextChanged += (_, _) => ++_pdfRecipeTrainingRevision;
        RegisterPropertyChangedCallback(VisibilityProperty, (_, _) =>
        {
            if (Visibility != Visibility.Visible) _pdfPagesVisit?.Cancel();
        });
        return button;
    }

    private CancellationTokenSource? _pdfPagesVisit;
    private long _pdfRecipeTrainingRevision;

    private async Task PreviewPdfPagesRecipeAsync(Button button)
    {
        if (_recipeInProgress || !IsLoaded || Visibility != Visibility.Visible || App.MainWin is not { } window
            || XamlRoot is not { } root) return;
        if (PaRuXServerController.TryReadReviewedCoreIdentity() is not { } core)
        {
            _recipeSummary.Text = T("Selected PDF pages need a currently running local PaRuX Core.",
                "Per selezionare pagine PDF è necessario che il Core locale PaRuX sia già in esecuzione.");
            return;
        }
        _recipeInProgress = true;
        button.IsEnabled = _createTrainingRecipeButton.IsEnabled = _documentRecipeButton.IsEnabled = false;
        using var visit = new CancellationTokenSource();
        _recipeCts = _pdfPagesVisit = visit;
        bool saveAttempted = false;
        long trainingRevision = _pdfRecipeTrainingRevision;
        bool UiCurrent() => ReferenceEquals(_pdfPagesVisit, visit) && !visit.IsCancellationRequested && IsLoaded
            && Visibility == Visibility.Visible && ReferenceEquals(root, XamlRoot);
        bool Owns() => UiCurrent() && trainingRevision == _pdfRecipeTrainingRevision
            && PaRuXServerController.TryReadReviewedCoreIdentity() == core;
        try
        {
            var picker = new Windows.Storage.Pickers.FileOpenPicker
            {
                SuggestedStartLocation = Windows.Storage.Pickers.PickerLocationId.DocumentsLibrary
            };
            picker.FileTypeFilter.Add(".pdf");
            WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(window));
            var selected = await picker.PickSingleFileAsync();
            if (selected is null || !Owns()) return;
            string source = selected.Path;
            if (string.IsNullOrEmpty(source)) return;
            if (await ChoosePdfPageRangeAsync(root, Owns) is not { } range || !Owns()) return;

            SetBusy(true, T("Preparing the selected PDF pages…", "Preparazione delle pagine PDF selezionate…"));
            var request = new TrainingPdfPagesRecipeRequest { SourcePath = source, FirstPage = range.First, LastPage = range.Last };
            var review = await TrainingPdfPagesClient.SendAsync(core, request, visit.Token);
            if (!UiCurrent()) return;
            if (!Owns() || review?.Recipe is not { } rows) { Refused(); return; }
            string summary = T($"PDF pages {review.FirstPage}–{review.LastPage} of {review.DocumentPageCount}, including both ends: {rows.Rows} text rows. Only the text layer is used; no OCR, answers or labels are generated.",
                $"Pagine PDF {review.FirstPage}–{review.LastPage} di {review.DocumentPageCount}, estremi inclusi: {rows.Rows} righe di testo. Si usa solo il testo incorporato; niente OCR, risposte o etichette.");
            if (!await ReviewTrainingRecipeAsync(summary, rows.Preview, Owns) || !UiCurrent()) return;
            if (!Owns()) { Refused(); return; }
            var save = new TrainingPdfPagesRecipeRequest
            {
                SourcePath = source, FirstPage = range.First, LastPage = range.Last, PreviewOnly = false,
                ExpectedPreviewSha256 = rows.PreviewSha256, ExpectedSelectionSha256 = review.SelectionSha256
            };
            saveAttempted = true;
            var saved = await TrainingPdfPagesClient.SendAsync(core, save, visit.Token);
            if (!UiCurrent()) return;
            if (!Owns() || saved?.Recipe?.TrainJsonlPath is not { } path) { Refused(); return; }
            _textField.Text = "text";
            SelectPreparedTrainingDataset(path, TrainingMethod.ContinuedPretraining);
            _recipeSummary.Text = T("Verified dataset for the selected PDF pages saved locally. No training started.",
                "Dataset verificato delle pagine PDF selezionate salvato in locale. Nessun training avviato.");
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException or UnauthorizedAccessException
            or ArgumentException or InvalidOperationException or System.Text.Json.JsonException
            or OperationCanceledException or System.Runtime.InteropServices.COMException)
        {
            if (UiCurrent()) Refused();
        }
        finally
        {
            if (ReferenceEquals(_pdfPagesVisit, visit)) _pdfPagesVisit = null;
            if (ReferenceEquals(_recipeCts, visit)) _recipeCts = null;
            _recipeInProgress = false;
            button.IsEnabled = _createTrainingRecipeButton.IsEnabled = _documentRecipeButton.IsEnabled = true;
            SetBusy(false);
        }

        void Refused() => _recipeSummary.Text = saveAttempted
            ? T("The save could not be confirmed. Check Dataset Hub before trying again. No training started.",
                "Il salvataggio non è stato confermato. Controlla Dataset Hub prima di riprovare. Nessun training avviato.")
            : T("The selected PDF pages could not be reviewed. Use a valid local PDF and a smaller range, or update your local Core. No recipe was saved.",
                "Impossibile verificare le pagine PDF selezionate. Usa un PDF locale valido e un intervallo più piccolo, oppure aggiorna il Core locale. Nessuna ricetta salvata.");
    }

    private static async Task<(int First, int Last)?> ChoosePdfPageRangeAsync(XamlRoot root, Func<bool> owns)
    {
        var first = new TextBox { Header = T("First physical page", "Prima pagina fisica"), MaxLength = 10 };
        var last = new TextBox { Header = T("Last physical page (inclusive)", "Ultima pagina fisica (inclusa)"), MaxLength = 10 };
        var content = new StackPanel { Spacing = 8 };
        content.Children.Add(first);
        content.Children.Add(last);
        var note = new TextBlock { TextWrapping = TextWrapping.Wrap, Text = T("Use physical page positions starting at 1, not printed page labels. Select up to 400 pages.",
            "Usa la posizione fisica a partire da 1, non il numero stampato. Seleziona fino a 400 pagine.") };
        content.Children.Add(note);
        var dialog = new ContentDialog
        {
            XamlRoot = root, Title = T("Select physical PDF pages", "Seleziona le pagine fisiche del PDF"),
            Content = content, PrimaryButtonText = T("Preview these pages", "Anteprima di queste pagine"),
            CloseButtonText = T("Cancel", "Annulla"), DefaultButton = ContentDialogButton.Close
        };
        (int First, int Last)? selection = null;
        dialog.PrimaryButtonClick += (_, args) =>
        {
            if (!owns() || !TryPage(first.Text, out int start) || !TryPage(last.Text, out int end)
                || end < start || (long)end - start + 1 > 400)
            {
                args.Cancel = true;
                note.Text = T("Enter a valid range of 1 to 400 physical pages.", "Inserisci un intervallo valido da 1 a 400 pagine fisiche.");
                return;
            }
            selection = (start, end);
        };
        return owns() && await dialog.ShowAsync() == ContentDialogResult.Primary && owns() ? selection : null;
    }

    private static bool TryPage(string text, out int page)
    {
        page = 0;
        return text.Length is >= 1 and <= 10 && text.All(char.IsAsciiDigit)
            && int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out page) && page > 0;
    }
}
