using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using PaRuX.Contracts;
using PaRuX.Services;

namespace PaRuX.Views
{
    /// <summary>Desktop configuration and optional prompt-free provider check. Chat remains local.</summary>
    public sealed partial class SettingsView
    {
        private bool _cloudFallbackLoading;
        private bool _cloudFallbackSetupPending;
        private bool _cloudFallbackFormDirty;
        private CloudFallbackStatus? _cloudFallbackSavedStatus;
        private long _cloudFallbackUserActionVersion;
        private int _cloudFallbackSaveOperations;
        private int _cloudFallbackTestOperations;
        private readonly CloudFallbackMutationQueue _cloudFallbackMutations = new();

        private async Task RefreshCloudFallbackAsync()
        {
            if (CloudFallbackStatusText == null || _cloudFallbackSetupPending || _cloudFallbackFormDirty
                || _cloudFallbackTestOperations != 0 || _cloudFallbackSaveOperations != 0) return;
            long requestVersion = _cloudFallbackUserActionVersion;
            try
            {
                CloudFallbackStatus status = await CloudFallbackClient.Current.GetStatusAsync(CancellationToken.None);
                // A status read that began before a user action must not undo the unsaved form or a newer toggle.
                if (requestVersion != _cloudFallbackUserActionVersion || _cloudFallbackSetupPending) return;
                ApplyCloudFallbackStatus(status);
            }
            catch (Exception)
            {
                if (requestVersion != _cloudFallbackUserActionVersion || _cloudFallbackSetupPending) return;
                CloudFallbackStatusText.Text = T("Couldn't load the saved provider settings.", "Impossibile leggere le impostazioni salvate del provider.");
            }
        }

        private void ApplyCloudFallbackStatus(CloudFallbackStatus status)
        {
            _cloudFallbackLoading = true;
            try
            {
                if (CloudFallbackProviderCombo != null && CloudFallbackProviderCombo.Items.Count == 0)
                {
                    foreach (CloudFallbackProviderOption option in status.AvailableProviders)
                    {
                        CloudFallbackProviderCombo.Items.Add(new ComboBoxItem
                        {
                            Content = option.DisplayName,
                            Tag = option
                        });
                    }
                }

                if (CloudFallbackProviderCombo != null)
                {
                    ComboBoxItem? match = CloudFallbackProviderCombo.Items
                        .OfType<ComboBoxItem>()
                        .FirstOrDefault(item => item.Tag is CloudFallbackProviderOption option
                            && string.Equals(option.Id, status.ProviderId, StringComparison.OrdinalIgnoreCase));
                    CloudFallbackProviderCombo.SelectedItem = match ?? CloudFallbackProviderCombo.Items.FirstOrDefault();
                }

                if (CloudFallbackToggle != null) CloudFallbackToggle.IsOn = status.Enabled;
                if (CloudFallbackDetailPanel != null)
                    CloudFallbackDetailPanel.Visibility = status.Enabled ? Visibility.Visible : Visibility.Collapsed;
                if (CloudFallbackBaseUrlBox != null) CloudFallbackBaseUrlBox.Text = status.BaseUrl ?? string.Empty;
                if (CloudFallbackModelBox != null) CloudFallbackModelBox.Text = status.Model ?? string.Empty;
                if (CloudFallbackApiKeyBox != null)
                {
                    // Never round-trip the credential to the UI. An empty box with this placeholder
                    // means "a key is stored, leave it alone"; typing replaces it.
                    CloudFallbackApiKeyBox.Password = string.Empty;
                    CloudFallbackApiKeyBox.PlaceholderText = status.HasApiKey
                        ? T("A key is saved - type to replace it", "Una chiave è salvata: digita per sostituirla")
                        : T("Paste the provider API key", "Incolla la chiave API del provider");
                }

                ApplyCloudFallbackProviderDefaults(fillEmptyFieldsOnly: true);

                CloudFallbackStatus? previousStatus = _cloudFallbackSavedStatus;
                if (previousStatus != null && (previousStatus.ProviderId != status.ProviderId
                    || previousStatus.BaseUrl != status.BaseUrl || previousStatus.Model != status.Model
                    || previousStatus.Enabled != status.Enabled || previousStatus.HasApiKey != status.HasApiKey))
                    ClearCloudFallbackTestStatus();

                _cloudFallbackSavedStatus = status;
                _cloudFallbackFormDirty = false;
                _cloudFallbackAppliedForm = CaptureCloudFallbackForm();
                CloudFallbackStatusText.Text = !status.Enabled
                    ? T("Provider check is off. Chat remains local.", "Verifica del provider disattivata. La chat resta in locale.")
                    : status.HasApiKey
                        ? T("Provider settings and key saved. This does not enable cloud chat.", "Impostazioni e chiave del provider salvate. La chat nel cloud resta disattivata.")
                        : T("No provider key is saved. Add a key before checking.", "Nessuna chiave del provider salvata. Aggiungi una chiave prima della verifica.");

                if (CloudFallbackLastUsedText != null)
                {
                    CloudFallbackLastUsedText.Visibility = status.LastUsedUtc.HasValue
                        ? Visibility.Visible : Visibility.Collapsed;
                    if (status.LastUsedUtc is DateTime lastUsed)
                        CloudFallbackLastUsedText.Text = T("Historical cloud use: ", "Uso storico del cloud: ")
                            + lastUsed.ToLocalTime().ToString("g");
                }
            }
            finally
            {
                _cloudFallbackLoading = false;
                UpdateCloudFallbackButtons();
            }
        }

        private CloudFallbackProviderOption? SelectedCloudFallbackProvider() =>
            (CloudFallbackProviderCombo?.SelectedItem as ComboBoxItem)?.Tag as CloudFallbackProviderOption;

        /// <summary>
        /// A preset knows its own endpoint, so the URL box is read-only for one and editable only
        /// for "custom". <paramref name="fillEmptyFieldsOnly"/> keeps a value the user already saved
        /// from being overwritten when the section is merely re-read.
        /// </summary>
        private void ApplyCloudFallbackProviderDefaults(bool fillEmptyFieldsOnly)
        {
            CloudFallbackProviderOption? option = SelectedCloudFallbackProvider();
            if (option == null) return;

            bool custom = string.Equals(option.Id, "custom", StringComparison.OrdinalIgnoreCase);
            if (CloudFallbackBaseUrlBox != null)
            {
                CloudFallbackBaseUrlBox.IsReadOnly = !custom;
                if (!custom && (!fillEmptyFieldsOnly || string.IsNullOrWhiteSpace(CloudFallbackBaseUrlBox.Text)))
                    CloudFallbackBaseUrlBox.Text = option.BaseUrl;
                else if (custom && !fillEmptyFieldsOnly)
                    CloudFallbackBaseUrlBox.Text = string.Empty;
            }

            if (CloudFallbackModelBox != null
                && !string.IsNullOrWhiteSpace(option.SuggestedModel)
                && (!fillEmptyFieldsOnly || string.IsNullOrWhiteSpace(CloudFallbackModelBox.Text)))
            {
                CloudFallbackModelBox.Text = option.SuggestedModel;
            }
        }

        private void CloudFallbackProvider_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_cloudFallbackLoading) return;
            MarkCloudFallbackFormDirty();
            ApplyCloudFallbackProviderDefaults(fillEmptyFieldsOnly: false);
        }

        private void CloudFallbackField_TextChanged(object sender, TextChangedEventArgs e) =>
            MarkCloudFallbackFormDirty();

        private void CloudFallbackField_PasswordChanged(object sender, RoutedEventArgs e) =>
            MarkCloudFallbackFormDirty();

        private (string? ProviderId, string BaseUrl, string Model)? _cloudFallbackAppliedForm;

        private (string? ProviderId, string BaseUrl, string Model) CaptureCloudFallbackForm() =>
            (SelectedCloudFallbackProvider()?.Id, CloudFallbackBaseUrlBox?.Text ?? string.Empty, CloudFallbackModelBox?.Text ?? string.Empty);

        private void MarkCloudFallbackFormDirty()
        {
            if (_cloudFallbackLoading || CloudFallbackStatusText == null) return;
            // WinUI raises TextChanged/SelectionChanged for programmatic loads after the loading flag is cleared.
            // Only a value that differs from what was applied (or a typed key) is an owner edit.
            if (_cloudFallbackAppliedForm is { } applied && applied == CaptureCloudFallbackForm()
                && string.IsNullOrEmpty(CloudFallbackApiKeyBox?.Password)) return;
            ++_cloudFallbackUserActionVersion;
            _cloudFallbackFormDirty = true;
            ClearCloudFallbackTestStatus();
            CloudFallbackStatusText.Text = T("Save your changes before checking.", "Salva le modifiche prima di eseguire la verifica.");
            UpdateCloudFallbackButtons();
        }

        private void ClearCloudFallbackTestStatus()
        {
            if (CloudFallbackTestStatusText != null) CloudFallbackTestStatusText.Text = string.Empty;
        }

        private void UpdateCloudFallbackButtons()
        {
            bool idle = CloudFallbackToggle?.IsOn == true
                && _cloudFallbackSaveOperations == 0 && _cloudFallbackTestOperations == 0;
            if (SaveCloudFallbackButton != null) SaveCloudFallbackButton.IsEnabled = idle;
            if (TestCloudFallbackButton != null)
                TestCloudFallbackButton.IsEnabled = idle && !_cloudFallbackSetupPending && !_cloudFallbackFormDirty
                    && _cloudFallbackSavedStatus is { Enabled: true, HasApiKey: true };
        }

        private async void CloudFallbackToggle_Toggled(object sender, RoutedEventArgs e)
        {
            if (_cloudFallbackLoading || CloudFallbackToggle == null) return;
            long actionVersion = ++_cloudFallbackUserActionVersion;
            ClearCloudFallbackTestStatus();
            UpdateCloudFallbackButtons();

            if (!CloudFallbackToggle.IsOn)
            {
                // Turning it off drops the stored credential server-side as well - the capability and
                // the key it needs go away together.
                try
                {
                    CloudFallbackStatus status = await _cloudFallbackMutations.EnqueueAsync(
                        () => CloudFallbackClient.Current.DisableAsync(CancellationToken.None));
                    if (actionVersion != _cloudFallbackUserActionVersion) return;
                    _cloudFallbackSetupPending = false;
                    ApplyCloudFallbackStatus(status);
                }
                catch (Exception)
                {
                    if (actionVersion != _cloudFallbackUserActionVersion) return;
                    // The server decides what the switch shows, not the click. If the check is still configured the
                    // switch stays On, and the status line says that the state could not be confirmed.
                    CloudFallbackStatus? observed = null;
                    ToggleRecovery recovered = await ToggleFailureRecovery.RecoverAsync(
                        lastKnownServerState: true,
                        readServerState: async ct =>
                        {
                            observed = await CloudFallbackClient.Current.GetStatusAsync(ct);
                            return observed.Enabled;
                        },
                        CancellationToken.None);
                    if (actionVersion != _cloudFallbackUserActionVersion) return;
                    string failure = T("Couldn't turn off the provider check.", "Impossibile disattivare la verifica del provider.");
                    if (observed != null)
                    {
                        // Applies the full status the server just reported (switch, detail panel and state line).
                        _cloudFallbackSetupPending = false;
                        ApplyCloudFallbackStatus(observed);
                        CloudFallbackStatusText.Text = failure + "\n" + CloudFallbackStatusText.Text;
                    }
                    else
                    {
                        _cloudFallbackSavedStatus = null;
                        _cloudFallbackLoading = true;
                        try
                        {
                            CloudFallbackToggle.IsOn = recovered.Displayed;
                        }
                        finally
                        {
                            _cloudFallbackLoading = false;
                        }
                        if (CloudFallbackDetailPanel != null)
                            CloudFallbackDetailPanel.Visibility = recovered.Displayed ? Visibility.Visible : Visibility.Collapsed;
                        UpdateCloudFallbackButtons();
                        CloudFallbackStatusText.Text = failure
                            + T(" The server could not confirm whether the provider check is still configured; the switch keeps its last known state.", " Il server non ha potuto confermare se la verifica del provider è ancora configurata; l'interruttore mantiene l'ultimo stato noto.");
                    }
                }
                return;
            }

            // Turning it on only opens the form; it never sends a request to a provider.
            _cloudFallbackSetupPending = true;
            UpdateCloudFallbackButtons();
            if (CloudFallbackDetailPanel != null) CloudFallbackDetailPanel.Visibility = Visibility.Visible;
            CloudFallbackStatusText.Text = T("Choose a provider, paste an API key and a model id, then Save.", "Scegli un provider, incolla una chiave API e un ID modello, poi premi Salva.");
        }

        private async void SaveCloudFallback_Click(object sender, RoutedEventArgs e)
        {
            if (CloudFallbackToggle?.IsOn != true || _cloudFallbackSaveOperations != 0
                || _cloudFallbackTestOperations != 0) return;
            CloudFallbackProviderOption? option = SelectedCloudFallbackProvider();
            if (option == null)
            {
                CloudFallbackStatusText.Text = T("Choose a provider first.", "Scegli prima un provider.");
                return;
            }

            long actionVersion = ++_cloudFallbackUserActionVersion;
            ClearCloudFallbackTestStatus();

            string apiKey = CloudFallbackApiKeyBox?.Password ?? string.Empty;
            var request = new SetCloudFallbackRequest
            {
                Enabled = true,
                ProviderId = option.Id,
                BaseUrl = CloudFallbackBaseUrlBox?.Text?.Trim(),
                Model = CloudFallbackModelBox?.Text?.Trim() ?? string.Empty,
                // Null, not empty: an untouched box must keep the saved key rather than clear it.
                ApiKey = string.IsNullOrEmpty(apiKey) ? null : apiKey
            };

            try
            {
                _cloudFallbackSaveOperations++;
                UpdateCloudFallbackButtons();
                CloudFallbackStatus status = await _cloudFallbackMutations.EnqueueAsync(
                    () => CloudFallbackClient.Current.SaveAsync(request, CancellationToken.None));
                if (actionVersion != _cloudFallbackUserActionVersion) return;
                _cloudFallbackSetupPending = false;
                ApplyCloudFallbackStatus(status);
            }
            catch (Exception)
            {
                if (actionVersion != _cloudFallbackUserActionVersion) return;
                CloudFallbackStatusText.Text = T("Couldn't save the provider settings. Check the HTTPS URL, model and key.", "Impossibile salvare le impostazioni del provider. Controlla URL HTTPS, modello e chiave.");
            }
            finally
            {
                _cloudFallbackSaveOperations--;
                UpdateCloudFallbackButtons();
            }
        }

        private async void TestCloudFallback_Click(object sender, RoutedEventArgs e)
        {
            if (CloudFallbackToggle?.IsOn != true || _cloudFallbackSetupPending || _cloudFallbackFormDirty
                || _cloudFallbackSavedStatus is not { Enabled: true, HasApiKey: true }
                || _cloudFallbackSaveOperations != 0 || _cloudFallbackTestOperations != 0) return;
            long actionVersion = ++_cloudFallbackUserActionVersion;
            try
            {
                _cloudFallbackTestOperations++;
                UpdateCloudFallbackButtons();
                CloudFallbackTestStatusText.Text = T("Checking the saved key and model list…", "Verifica della chiave salvata e dell’elenco dei modelli…");
                CloudFallbackTestResult result = await CloudFallbackClient.Current.TestAsync(CancellationToken.None);
                if (actionVersion != _cloudFallbackUserActionVersion) return;
                CloudFallbackTestStatusText.Text = result.Success
                    ? result.ModelAvailable
                        ? T("Model found in the provider catalogue. Chat remains local.", "Modello trovato nel catalogo del provider. La chat resta in locale.")
                        : T("The provider answered, but the configured model could not be confirmed. Chat remains local.", "Il provider ha risposto, ma non è stato possibile confermare il modello configurato. La chat resta in locale.")
                    : T("Credential check failed. Verify connectivity, the saved URL and key.", "Verifica delle credenziali non riuscita. Controlla la connessione, l’URL salvato e la chiave.");
            }
            catch (Exception)
            {
                if (actionVersion != _cloudFallbackUserActionVersion) return;
                CloudFallbackTestStatusText.Text = T("Couldn’t complete the credential check.", "Impossibile completare la verifica delle credenziali.");
            }
            finally
            {
                _cloudFallbackTestOperations--;
                UpdateCloudFallbackButtons();
            }
        }
    }
}
