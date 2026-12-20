using System;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using PaRuX.Contracts;
using PaRuX.Services;

namespace PaRuX.Views
{
    /// <summary>Create &gt; Edit &gt; Remove background: BiRefNet-lite cutout, locally, returning a transparent PNG.</summary>
    public sealed partial class CreateWorkspaceView
    {
        private readonly Image _cutoutSourcePreview = new()
        {
            Visibility = Visibility.Collapsed, MaxWidth = 280, MaxHeight = 180, HorizontalAlignment = HorizontalAlignment.Left,
            Stretch = Microsoft.UI.Xaml.Media.Stretch.Uniform
        };
        private readonly Button _removeBackgroundButton = new Button { Content = T("Remove background", "Rimuovi lo sfondo") };

        private UIElement BuildCutoutControls()
        {
            var panel = new StackPanel { Spacing = 8 };
            panel.Children.Add(NewSetupCard("cutout", "background removal"));
            AutomationProperties.SetAutomationId(_cutoutSourcePreview, "Create_Cutout_ReviewedSource_Preview");
            AutomationProperties.SetName(_cutoutSourcePreview, T("Reviewed background-removal source", "Immagine verificata per la rimozione dello sfondo"));
            panel.Children.Add(_cutoutSourcePreview);
            AutomationProperties.SetAutomationId(_removeBackgroundButton, "Create_Edit_RemoveBackground_Button");
            ToolTipService.SetToolTip(_removeBackgroundButton, T("Cuts the subject out of the source image and saves a transparent PNG. Runs on this PC.", "Ritaglia il soggetto dall'immagine di origine e salva un PNG trasparente. Funziona su questo PC."));
            _removeBackgroundButton.Click += async (_, _) => await RemoveReviewedBackgroundAsync();
            _runButtons.Add(_removeBackgroundButton);
            panel.Children.Add(_removeBackgroundButton);
            return panel;
        }

        private async Task RemoveReviewedBackgroundAsync()
        {
            long visit = _editVisit, resultVersion = _resultVersion;
            if (!OwnsEditVisit(visit) || _operations.IsBusy) return;
            if (_inpaintReviewedSource is not { } exact || exact.Path != _editSourcePath || exact.Selection != _editSelection)
            {
                FinishOperation(null, T("Choose or reselect a readable local image. Review it before removing its background.",
                    "Scegli o riseleziona un’immagine locale leggibile. Controllala prima di rimuovere lo sfondo."));
                return;
            }
            bool OwnsSource() => OwnsEditVisit(visit) && _resultVersion == resultVersion
                && ReferenceEquals(_inpaintReviewedSource, exact) && exact.Selection == _editSelection && exact.Path == _editSourcePath;
            if (PaRuXServerController.TryReadReviewedCoreIdentity() is not { } core)
            {
                FinishOperation(null, T("PaRuX Core is not confirmed. Wait until local setup reports ready, then try Remove background again.",
                    "PaRuX Core non è confermato. Attendi che la configurazione locale risulti pronta, poi riprova Rimuovi lo sfondo."));
                return;
            }
            var ticket = BeginOperation(T("Checking the reviewed image and removing the background locally…",
                "Controllo dell’immagine selezionata e rimozione locale dello sfondo…"));
            if (ticket is null) return;
            string Unconfirmed() => T("Background removal was not confirmed. No new local file was saved and nothing was retried.",
                "La rimozione dello sfondo non è stata confermata. Nessun nuovo file locale è stato salvato e il tentativo non è stato ripetuto.");
            try
            {
                string? path = await ReviewedCutoutClient.RemoveAndSaveAsync(exact, core, OwnsSource, ticket.Token);
                if (!OwnsSource()) { FinishOperation(ticket); return; }
                if (path is null) { FinishOperation(ticket, Unconfirmed()); return; }
                _lastOutput.Text = T("Output: ", "Output: ") + path;
                ShowResult(path, isCutout: true);
                SetProvenance(new MediaProvenanceRecord { EngineFamily = "Local Cutout Engine", Model = "BiRefNet-lite (ONNX, MIT)", IsLocal = true });
                FinishOperation(ticket, T("Cutout PNG saved locally. It was not added to a project or shared.",
                    "PNG del ritaglio salvato in locale. Non è stato aggiunto a un progetto né condiviso."));
            }
            catch (OperationCanceledException)
            {
                FinishOperation(ticket, OwnsSource() ? Unconfirmed() : null);
            }
            catch (InvalidDataException ex) when (ex.Message == ReviewedCutoutTransport.SourceChanged)
            {
                FinishOperation(ticket, OwnsSource() ? T("The image changed after review. Choose it again; nothing was sent.",
                    "L’immagine è cambiata dopo il controllo. Sceglila di nuovo: non è stato inviato nulla.") : null);
            }
            catch (Exception ex) when (ex is IOException or HttpRequestException or UnauthorizedAccessException
                or InvalidDataException or JsonException or InvalidOperationException or FormatException or NotSupportedException)
            {
                FinishOperation(ticket, OwnsSource() ? Unconfirmed() : null);
            }
        }
    }
}
