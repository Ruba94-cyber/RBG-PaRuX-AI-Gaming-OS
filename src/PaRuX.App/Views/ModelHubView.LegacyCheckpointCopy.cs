using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using PaRuX.Services;

namespace PaRuX.Views;

public sealed partial class ModelHubView
{
    private readonly LegacyCheckpointCopyFlow _legacyCheckpointCopy = new();
    private StackPanel? _legacyCheckpointPanel;
    private ComboBox? _legacyCheckpointChoices;
    private Button? _legacyCheckpointList;
    private Button? _legacyCheckpointReview;
    private TextBlock? _legacyCheckpointFeedback;
    private CancellationTokenSource? _legacyCheckpointScope;
    private ContentDialog? _legacyCheckpointDialog;
    private bool _legacyCheckpointReviewActive;
    private bool _legacyCheckpointDispatchStarted;

    private void RenderLegacyCheckpointCopy()
    {
        InvalidateLegacyCheckpointCopy();
        if (_legacyCheckpointPanel is null)
        {
            _legacyCheckpointPanel = new StackPanel { Spacing = 6, Margin = new Thickness(0, 12, 0, 0) };
            AutomationProperties.SetAutomationId(_legacyCheckpointPanel, "ModelHub_LegacyCheckpointCopy");
            _legacyCheckpointPanel.Children.Add(new TextBlock
            {
                Text = T("Copy a local media checkpoint", "Copia un checkpoint multimediale locale"),
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
            });
            _legacyCheckpointPanel.Children.Add(new TextBlock
            {
                Text = T("Check the text-model library for a compatible file. Copying keeps the original and does not activate the model.",
                    "Cerca un file compatibile nella libreria dei modelli di testo. La copia conserva l’originale e non attiva il modello."),
                TextWrapping = TextWrapping.Wrap, Opacity = 0.75
            });
            _legacyCheckpointList = new Button { Content = T("List local files", "Elenca file locali") };
            AutomationProperties.SetAutomationId(_legacyCheckpointList, "ModelHub_LegacyCheckpointList");
            _legacyCheckpointList.Click += async (_, _) => await ListLegacyCheckpointChoicesAsync();
            _legacyCheckpointPanel.Children.Add(_legacyCheckpointList);
            _legacyCheckpointChoices = new ComboBox
            {
                Header = T("File to copy", "File da copiare"),
                DisplayMemberPath = nameof(LegacyCheckpointInventoryItem.FileName),
                MinWidth = 240
            };
            AutomationProperties.SetAutomationId(_legacyCheckpointChoices, "ModelHub_LegacyCheckpointChoice");
            _legacyCheckpointChoices.SelectionChanged += (_, _) => UpdateLegacyCheckpointControls();
            _legacyCheckpointPanel.Children.Add(_legacyCheckpointChoices);
            _legacyCheckpointReview = new Button { Content = T("Review selected file", "Verifica file selezionato") };
            AutomationProperties.SetAutomationId(_legacyCheckpointReview, "ModelHub_LegacyCheckpointReview");
            _legacyCheckpointReview.Click += async (_, _) => await ReviewLegacyCheckpointAsync();
            _legacyCheckpointPanel.Children.Add(_legacyCheckpointReview);
            _legacyCheckpointFeedback = new TextBlock { TextWrapping = TextWrapping.Wrap, Opacity = 0.8 };
            AutomationProperties.SetAutomationId(_legacyCheckpointFeedback, "ModelHub_LegacyCheckpointStatus");
            _legacyCheckpointPanel.Children.Add(_legacyCheckpointFeedback);
            UpdateLegacyCheckpointControls();
        }
        _media.Children.Add(_legacyCheckpointPanel);
    }

    private bool LegacyPanelVisible() => IsLoaded && Visibility == Visibility.Visible
        && _activeTab == ModelHubTab.Media && XamlRoot is not null;

    private CancellationTokenSource? BeginLegacyCheckpointScope(bool reviewing = false)
    {
        if (!LegacyPanelVisible() || _legacyCheckpointScope is not null) return null;
        _legacyCheckpointScope = new CancellationTokenSource();
        _legacyCheckpointReviewActive = reviewing;
        _legacyCheckpointDispatchStarted = false;
        UpdateLegacyCheckpointControls();
        return _legacyCheckpointScope;
    }

    private bool OwnsLegacyCheckpointScope(CancellationTokenSource scope) => LegacyPanelVisible()
        && ReferenceEquals(_legacyCheckpointScope, scope) && !scope.IsCancellationRequested;

    private void InvalidateLegacyCheckpointCopy()
    {
        if (_legacyCheckpointScope is not { } retiring) return;
        // Update the retiring scope before detaching it. No completed task from that scope
        // may later overwrite a new panel's feedback or report that a dispatched copy was undone.
        if (_legacyCheckpointFeedback is { } feedback)
            feedback.Text = _legacyCheckpointDispatchStarted
                ? T("Review closed locally. A requested copy may still finish. Check the ComfyUI destination before retrying.",
                    "Verifica chiusa solo in locale. Una copia già richiesta potrebbe terminare. Controlla la destinazione in ComfyUI prima di riprovare.")
                : _legacyCheckpointReviewActive
                    ? T("Review closed before requesting a copy.", "Verifica chiusa prima di richiedere una copia.")
                    : T("Local file listing closed.", "Elenco dei file locali chiuso.");
        _legacyCheckpointScope = null;
        retiring.Cancel();
        UpdateLegacyCheckpointControls();
        try { _legacyCheckpointDialog?.Hide(); }
        catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException) { }
    }

    private void EndLegacyCheckpointScope(CancellationTokenSource scope)
    {
        bool current = ReferenceEquals(_legacyCheckpointScope, scope);
        if (current) _legacyCheckpointScope = null;
        scope.Dispose();
        if (current) UpdateLegacyCheckpointControls();
    }

    private void UpdateLegacyCheckpointControls()
    {
        bool idle = _legacyCheckpointScope is null;
        if (_legacyCheckpointList is { } list) list.IsEnabled = idle;
        if (_legacyCheckpointChoices is { } choice)
        {
            choice.IsEnabled = idle;
            if (_legacyCheckpointReview is { } review)
                review.IsEnabled = idle && choice.SelectedItem is LegacyCheckpointInventoryItem;
        }
    }

    private async Task ListLegacyCheckpointChoicesAsync()
    {
        if (_legacyCheckpointChoices is not { } choice || _legacyCheckpointFeedback is not { } feedback
            || BeginLegacyCheckpointScope() is not { } scope) return;
        try
        {
            choice.ItemsSource = null;
            feedback.Text = T("Checking the local library…", "Controllo della libreria locale…");
            var files = await MediaCheckpointsClient.Current.ListLegacyCheckpointsAsync(scope.Token);
            if (!OwnsLegacyCheckpointScope(scope)) return;
            var rows = files.Where(LegacyCheckpointCopyFlow.IsReviewable)
                .GroupBy(file => file.FileName, StringComparer.OrdinalIgnoreCase)
                .Where(group => group.Count() == 1).Select(group => group.Single())
                .OrderBy(file => file.FileName, StringComparer.OrdinalIgnoreCase).ToArray();
            choice.ItemsSource = rows;
            choice.SelectedIndex = -1;
            feedback.Text = rows.Length == 0 ? T("No compatible files to review.", "Nessun file compatibile da verificare.")
                : T("Select one file to review. Nothing has been copied.", "Seleziona un file da verificare. Non è stato copiato nulla.");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (OwnsLegacyCheckpointScope(scope))
                feedback.Text = T("PaRuX Core could not list the local files.", "PaRuX Core non ha potuto elencare i file locali.");
        }
        finally { EndLegacyCheckpointScope(scope); }
    }

    private async Task ReviewLegacyCheckpointAsync()
    {
        if (_legacyCheckpointChoices?.SelectedItem is not LegacyCheckpointInventoryItem selected
            || _legacyCheckpointFeedback is not { } feedback || BeginLegacyCheckpointScope(reviewing: true) is not { } scope) return;
        XamlRoot? originalRoot = XamlRoot;

        bool Current() => OwnsLegacyCheckpointScope(scope) && ReferenceEquals(XamlRoot, originalRoot)
            && ReferenceEquals(_legacyCheckpointChoices?.SelectedItem, selected);

        async Task<bool> ApproveAsync(LegacyCheckpointReview review)
        {
            if (!Current()) return false;
            var dialog = new ContentDialog
            {
                XamlRoot = originalRoot,
                Title = T("Copy this checkpoint?", "Copiare questo checkpoint?"),
                Content = new TextBlock
                {
                    Text = review.FileName + " · " + review.SizeBytes.ToString("N0") + T(" bytes", " byte") + Environment.NewLine
                        + T("Model family: ", "Famiglia modello: ") + review.Family + Environment.NewLine
                        + T("Destination: ComfyUI / ", "Destinazione: ComfyUI / ") + review.DestinationFolder + Environment.NewLine
                        + T("The original stays in the text-model library. An existing file is never replaced, and this will not activate the model.",
                            "L’originale resta nella libreria dei modelli di testo. I file esistenti non vengono sostituiti e il modello non verrà attivato."),
                    TextWrapping = TextWrapping.Wrap
                },
                PrimaryButtonText = T("Copy this file", "Copia questo file"),
                CloseButtonText = T("Cancel", "Annulla"),
                DefaultButton = ContentDialogButton.Close
            };
            _legacyCheckpointDialog = dialog;
            try { return await dialog.ShowAsync() == ContentDialogResult.Primary; }
            finally
            {
                if (ReferenceEquals(_legacyCheckpointDialog, dialog)) _legacyCheckpointDialog = null;
            }
        }

        try
        {
            feedback.Text = T("Verifying the selected file…", "Verifica del file selezionato…");
            var client = MediaCheckpointsClient.Current;
            WorkflowQueueIdentity? reviewedCore = null;
            LegacyCheckpointCopyResult result = await _legacyCheckpointCopy.RunAsync(selected,
                async (file, ct) =>
                {
                    var prepared = await client.PrepareLegacyCheckpointCopyAsync(file, ct);
                    reviewedCore = prepared.Identity;
                    return prepared.Review;
                }, ApproveAsync, id =>
                {
                    if (!Current() || reviewedCore is null)
                        return Task.FromResult(new LegacyCheckpointCopyReply("refused", "review_core_changed"));
                    _legacyCheckpointDispatchStarted = true;
                    feedback.Text = T("Copying the verified file…", "Copia del file verificato…");
                    return client.CopyReviewedLegacyCheckpointAsync(id, reviewedCore);
                }, Current, scope.Token);
            if (!Current()) return;
            feedback.Text = result switch
            {
                LegacyCheckpointCopyResult.Copied => T("Copied. The original was kept.", "Copia completata. L’originale è stato conservato."),
                LegacyCheckpointCopyResult.AlreadyInstalled => T("The same file is already installed. No copy was needed.", "Il file identico è già installato. Nessuna copia necessaria."),
                LegacyCheckpointCopyResult.Unconfirmed => T("Copy not confirmed. Check the ComfyUI destination before reviewing again.",
                    "Copia non confermata. Controlla la destinazione in ComfyUI prima di riprovare."),
                LegacyCheckpointCopyResult.Refused => T("Core refused this copy. No new request was sent. Review the file again if needed.",
                    "Core ha rifiutato la copia. Non è stata inviata un’altra richiesta. Verifica di nuovo il file, se necessario."),
                LegacyCheckpointCopyResult.Declined or LegacyCheckpointCopyResult.Superseded =>
                    T("Review closed. No copy was requested.", "Verifica chiusa. Nessuna copia richiesta."),
                LegacyCheckpointCopyResult.Busy => T("Another copy request is still in progress.",
                    "Un’altra richiesta di copia è ancora in corso."),
                _ => T("This file could not be reviewed. Refresh the list and check that ComfyUI is available.",
                    "Impossibile verificare il file. Aggiorna l’elenco e controlla che ComfyUI sia disponibile.")
            };
        }
        finally { EndLegacyCheckpointScope(scope); }
    }
}
