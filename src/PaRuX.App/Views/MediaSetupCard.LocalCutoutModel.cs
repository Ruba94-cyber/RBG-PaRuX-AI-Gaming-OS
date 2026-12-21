using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using PaRuX.Contracts;
using PaRuX.Services;
using Windows.Storage.Pickers;

namespace PaRuX.Views;

public sealed partial class MediaSetupCard
{
    private async Task LocateLocalCutoutModelAsync()
    {
        if (App.MainWin is not { } mainWindow) return;
        await ReviewLocalCutoutModelAsync(async () =>
        {
            var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.ComputerFolder };
            picker.FileTypeFilter.Add(".onnx");
            WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(mainWindow));
            return (await picker.PickSingleFileAsync())?.Path;
        }, LocalCutoutModelStorage.ImportAsync);
    }

    private async Task ReviewLocalCutoutModelAsync(Func<Task<string?>> pick, Func<string, CancellationToken, Task> import)
    {
        var gaming = GamingManager.Current;
        if (gaming.IsActive || !IsLoaded || !_locateDepthPack.IsEnabled
            || XamlRoot is not { } root || _pollCts is not { IsCancellationRequested: false } lifetime
            || _status is not { } shown || _checkpointApproval is not null || _discoveryCts is not null
            || _locateDepthPackCts is not null || ChangingSetup || !MediaSetupPresenter.CanLocateLocalCutoutModel(_type, shown)) return;

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        cts.CancelAfter(TimeSpan.FromMinutes(3));
        _locateDepthPackCts = cts;
        long version = Interlocked.Increment(ref _presentationVersion);
        _button.IsEnabled = _refresh.IsEnabled = _locateDepthPack.IsEnabled = _verifyMusicCheckpoint.IsEnabled = false;
        _discoveryFeedback.Text = string.Empty;
        bool attempted = false;
        EventHandler stopForGaming = (_, _) =>
        {
            if (gaming.IsActive)
                try { cts.Cancel(); } catch (ObjectDisposedException) { }
        };
        gaming.StateChanged += stopForGaming;
        try
        {
            if (!IsCurrent()) return;
            string? selected = await pick();
            if (string.IsNullOrWhiteSpace(selected) || !IsCurrent()) return;
            var confirm = new ContentDialog
            {
                Title = T("Verify and copy the local background removal model?", "Verificare e copiare il modello locale per rimuovere lo sfondo?"),
                Content = new TextBlock
                {
                    Text = MediaSetupPresenter.LocalCutoutModelInstructions(UiText.IsItalian)
                        + " " + T("The selected original stays unchanged.", "Il file originale selezionato rimane invariato."),
                    TextWrapping = TextWrapping.Wrap
                },
                XamlRoot = root,
                PrimaryButtonText = T("Verify and copy", "Verifica e copia"),
                CloseButtonText = T("Cancel", "Annulla"),
                DefaultButton = ContentDialogButton.Close
            };
            AutomationProperties.SetAutomationId(confirm, "Create_Setup_ConfirmLocalCutoutModel");
            bool accepted = false;
            confirm.PrimaryButtonClick += (_, args) =>
            {
                accepted = IsCurrent();
                if (!accepted) args.Cancel = true;
            };
            using (cts.Token.Register(() => _dispatcher.TryEnqueue(() =>
            {
                try { confirm.Hide(); }
                catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException) { }
            })))
            {
                if (!IsCurrent() || await confirm.ShowAsync() != ContentDialogResult.Primary || !accepted || !IsCurrent()) return;
            }

            // This local-only action never reads a new Core status or issues a setup/probe request.
            // The held destination check inside import is authoritative, not the older card snapshot.
            attempted = true;
            _discoveryFeedback.Text = T("Verifying and copying the exact local file…", "Verifica e copia del file locale esatto…");
            await import(selected, cts.Token);
            if (IsCurrent())
                _discoveryFeedback.Text = T("The exact local model was copied and verified. No engine was started.",
                    "Il modello locale esatto è stato copiato e verificato. Nessun motore è stato avviato.");
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            if (IsSameView())
                _discoveryFeedback.Text = T("The local import was interrupted. Check the refreshed setup before retrying.",
                    "L’importazione locale è stata interrotta. Controlla la configurazione aggiornata prima di riprovare.");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (IsCurrent())
                _discoveryFeedback.Text = T("The local copy could not be confirmed. Check the exact file and the current setup; no existing model was replaced.",
                    "La copia locale non è confermata. Controlla il file esatto e la configurazione attuale; nessun modello esistente è stato sostituito.");
        }
        finally
        {
            gaming.StateChanged -= stopForGaming;
            if (IsSameView())
            {
                _locateDepthPackCts = null;
                Interlocked.Increment(ref _presentationVersion);
                if (attempted || cts.IsCancellationRequested || gaming.IsActive) _status = null;
                else Apply(shown);
            }
        }

        bool IsSameView() => IsLoaded && ReferenceEquals(XamlRoot, root)
            && ReferenceEquals(_locateDepthPackCts, cts) && !lifetime.IsCancellationRequested
            && ReferenceEquals(lifetime, _pollCts) && ReferenceEquals(_status, shown)
            && version == Interlocked.Read(ref _presentationVersion);
        bool IsCurrent() => IsSameView() && !cts.IsCancellationRequested && !gaming.IsActive
            && MediaSetupPresenter.CanLocateLocalCutoutModel(_type, shown);
    }
}
