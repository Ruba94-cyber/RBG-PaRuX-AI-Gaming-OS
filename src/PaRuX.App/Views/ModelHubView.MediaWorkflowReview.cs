using System;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using PaRuX.Services;

namespace PaRuX.Views;

public sealed partial class ModelHubView
{
    private void AddBundledWorkflowRequirementsReview(StackPanel panel, MediaHubCard card, Func<bool> ownsListing)
    {
        bool italian = StartItalian;
        if (MediaBundledWorkflowReview.Describe(card.Entry, italian) is not { } exact) return;
        var pin = card.Entry.WorkflowRequirements;
        long epoch = _mediaSelectionEpoch;
        var review = new Button
        {
            Content = T("Review bundled workflow requirements…", "Esamina i requisiti del grafo integrato…"),
            MinHeight = 40
        };
        AutomationProperties.SetAutomationId(review, "ModelHub_MediaWorkflowRequirements");
        AutomationProperties.SetHelpText(review, T("Shows task inputs and declared components without starting anything.",
            "Mostra ingressi e componenti dichiarati senza avviare nulla."));
        ContentDialog? open = null;
        panel.Unloaded += (_, _) =>
        {
            try { open?.Hide(); }
            catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException) { }
        };
        review.Click += async (_, _) =>
        {
            if (open is not null || !ownsListing() || epoch != _mediaSelectionEpoch || !review.IsLoaded
                || XamlRoot is not { } root || !ReferenceEquals(review.XamlRoot, root)
                || !ReferenceEquals(pin, card.Entry.WorkflowRequirements)
                || MediaBundledWorkflowReview.Describe(card.Entry, italian) != exact) return;
            var dialog = new ContentDialog
            {
                XamlRoot = root, Title = T("Bundled workflow requirements", "Requisiti del grafo integrato"),
                CloseButtonText = T("Close", "Chiudi"), DefaultButton = ContentDialogButton.Close,
                Content = new ScrollViewer
                {
                    MaxHeight = 400,
                    Content = new TextBlock { Text = exact, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true }
                }
            };
            AutomationProperties.SetAutomationId(dialog, "ModelHub_MediaWorkflowRequirementsDialog");
            open = dialog;
            try { await dialog.ShowAsync(); }
            catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException) { }
            finally { if (ReferenceEquals(open, dialog)) open = null; }
        };
        panel.Children.Add(review);
    }
}
