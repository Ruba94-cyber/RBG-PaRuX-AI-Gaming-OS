using System;
using System.IO;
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
        private readonly Button _removeBackgroundButton = new Button { Content = T("Remove background", "Rimuovi lo sfondo") };

        private UIElement BuildCutoutControls()
        {
            var panel = new StackPanel { Spacing = 8 };
            panel.Children.Add(NewSetupCard("cutout", "background removal"));
            AutomationProperties.SetAutomationId(_removeBackgroundButton, "Create_Edit_RemoveBackground_Button");
            ToolTipService.SetToolTip(_removeBackgroundButton, T("Cuts the subject out of the source image and saves a transparent PNG. Runs on this PC.", "Ritaglia il soggetto dall'immagine di origine e salva un PNG trasparente. Funziona su questo PC."));
            _removeBackgroundButton.Click += async (_, _) => await RemoveBackgroundAsync(_editSourcePath);
            _runButtons.Add(_removeBackgroundButton);
            panel.Children.Add(_removeBackgroundButton);
            return panel;
        }

        private async Task RemoveBackgroundAsync(string? sourcePath)
        {
            if (string.IsNullOrEmpty(sourcePath) || !File.Exists(sourcePath) || !IsImageFile(sourcePath))
            {
                _status.Text = T("Choose a source image first (PNG, JPEG or WebP).", "Scegli prima un'immagine di origine (PNG, JPEG o WebP).");
                return;
            }
            CreateOperationTicket? ticket = BeginOperation(T("Removing the background locally… (a few seconds to a minute on the CPU)", "Rimozione dello sfondo in locale… (da pochi secondi a un minuto sulla CPU)"));
            if (ticket == null) return;
            try
            {
                MediaAsset asset = await CutoutClient.Current.RemoveAsync(sourcePath, ticket.Token);
                string path = await CutoutClient.SaveAsync(asset, null, ticket.Token);
                bool registered = false;
                try
                {
                    registered = await ArtifactCaptureService.Current.CaptureFileAsync(
                        path, "image", string.IsNullOrWhiteSpace(asset.FileName) ? Path.GetFileName(path) : asset.FileName, "create-workspace",
                        new { operation = "cutout", source = Path.GetFileName(sourcePath), mediaType = asset.MediaType, width = asset.Width, height = asset.Height, seconds = asset.DurationSeconds },
                        markFinal: true, CancellationToken.None) is not null;
                }
                catch (Exception ex)
                {
                    // A failed index write must not hide a successfully saved result.
                    Log.Write("Cutout Artifact Workspace registration failed: " + ex.GetType().Name);
                }
                _lastOutput.Text = T("Output: ", "Output: ") + path;
                ShowResult(path, isCutout: true);
                SetProvenance(new MediaProvenanceRecord { EngineFamily = "Local Cutout Engine", Model = "BiRefNet-lite (ONNX, MIT)", IsLocal = true });
                FinishOperation(ticket, registered
                    ? T("Background removed locally; the transparent PNG is registered in Artifact Workspace.",
                        "Sfondo rimosso in locale; il PNG trasparente è registrato nell'area di lavoro degli artefatti.")
                    : T("Background removed and PNG saved locally; Artifact Workspace registration could not be confirmed.",
                        "Sfondo rimosso e PNG salvato in locale; registrazione nell'area di lavoro degli artefatti non confermata."));
            }
            catch (OperationCanceledException) { FinishOperation(ticket, T("Background removal cancelled.", "Rimozione dello sfondo annullata.")); }
            catch (Exception ex) { FinishOperation(ticket, T("Background removal failed: ", "Rimozione dello sfondo non riuscita: ") + ex.Message); }
        }
    }
}
