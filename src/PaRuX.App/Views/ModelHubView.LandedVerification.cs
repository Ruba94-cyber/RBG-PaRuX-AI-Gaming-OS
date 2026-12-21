using System;
using System.Threading;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using PaRuX.Contracts;
using PaRuX.Services;

namespace PaRuX.Views;

public sealed partial class ModelHubView
{
    private long _landedVerificationVisit;

    private void AddExactLandedVerificationButton(ModelDownloadStatus job, Grid row)
    {
        long visit = _landedVerificationVisit;
        var client = ModelDownloadClient.Current;
        var intent = LandedSplitVerificationRequest.Observe(job);
        var peer = client.ReadLandedVerificationPeer(job);
        var verify = new Button
        {
            Content = T("Verify existing files", "Verifica i file esistenti"),
            IsEnabled = intent is not null && peer is not null
        };
        AutomationProperties.SetAutomationId(verify,
            ModelDownloadPresentationPolicy.GetActionAutomationId("ModelHub", job.Id, "VerifyExisting"));
        Grid.SetColumn(verify, 1);
        row.Children.Add(verify);
        if (intent is null || peer is null)
        {
            AutomationProperties.SetHelpText(verify, T("A current exact Core review is required. Refresh Model Hub.",
                "Serve una verifica esatta del Core attuale. Aggiorna Model Hub."));
            return;
        }
        bool inFlight = false;
        bool attempted = false;
        verify.Click += async (_, _) =>
        {
            var root = XamlRoot;
            bool Owns() => visit == _landedVerificationVisit && IsLoaded && Visibility == Visibility.Visible && _activeTab == ModelHubTab.Downloads
                && root is not null && verify.IsLoaded && ReferenceEquals(root, XamlRoot)
                && ReferenceEquals(root, verify.XamlRoot) && _downloads.Children.Contains(row)
                && LandedSplitVerificationRequest.Observe(job) == intent && client.ReadLandedVerificationPeer(job) == peer;
            if (inFlight || attempted || !Owns()) return;
            attempted = inFlight = true;
            verify.IsEnabled = false;
            using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            RoutedEventHandler unloaded = (_, _) => cancellation.Cancel();
            verify.Unloaded += unloaded;
            try
            {
                await client.RequestLandedVerificationAsync(job, intent, peer, cancellation.Token);
                if (!Owns()) return;
                _status.Text = T("Local verification requested. Completion has not been confirmed.",
                    "Verifica locale richiesta. Il completamento non è ancora confermato.");
                EnsureDownloadPolling();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                if (Owns()) _status.Text = T("Local verification was not confirmed. Refresh the queue before trying again.",
                    "La verifica locale non è stata confermata. Aggiorna la coda prima di riprovare.");
            }
            finally
            {
                verify.Unloaded -= unloaded;
                inFlight = false;
            }
        };
    }
}
