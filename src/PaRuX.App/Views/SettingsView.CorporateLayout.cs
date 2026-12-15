using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using PaRuX.Contracts;

namespace PaRuX.Views
{
    /// <summary>Corporate settings presents the actually supported CPU Chat controls,
    /// not the standard product's CUDA/Vulkan, cloud, media and benchmark settings.
    /// Existing XAML controls remain intact for the standard editions.</summary>
    public sealed partial class SettingsView
    {
        private readonly HashSet<FrameworkElement> _corporateHiddenSettingsSections = new();

        private void InitializeCorporateSettingsLayout()
        {
            if (!CorporateMode.IsActive || SettingsContentPanel == null) return;

            foreach (UIElement child in SettingsContentPanel.Children)
            {
                if (child is FrameworkElement section && section.Tag is string tag
                    && (tag == "Models" || tag == "Privacy & Network"))
                    _corporateHiddenSettingsSections.Add(section);
            }

            bool it = SetupProfileItalian;
            if (KnowledgeWebSectionTitle != null)
                KnowledgeWebSectionTitle.Text = it ? "CONOSCENZA: CARTELLE MONITORATE, RICERCA" : "KNOWLEDGE: WATCHED FOLDERS, SEARCH";
            var panel = new StackPanel { Tag = "Models", Spacing = 14, MaxWidth = 720 };
            AutomationProperties.SetAutomationId(panel, "Settings_CorporateModels_Panel");
            var heading = new TextBlock
            {
                Text = it ? "Modelli Chat" : "Chat models",
                FontSize = 22, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
            };
            panel.Children.Add(heading);
            panel.Children.Add(new TextBlock
            {
                Text = it
                    ? "Corporate include un motore CPU nel pacchetto. Controlla i file offline prima di usarlo. Puoi importare modelli GGUF locali e scegliere il modello per Chat."
                    : "Corporate includes a CPU engine in the package. Check the offline files before relying on it. You can import local GGUFs and choose the model for Chat.",
                TextWrapping = TextWrapping.Wrap
            });
            panel.Children.Add(new TextBlock
            {
                Text = CorporateMode.ModelDownloadsAllowed
                    ? (it ? "Download modelli disponibili per questa sessione (solo dopo autorizzazione IT)."
                          : "Model downloads enabled for this session (IT approval required).")
                    : (it ? "Offline: puoi comunque importare e utilizzare modelli già presenti sul PC."
                          : "Offline: you can still import and use models already on this PC."),
                TextWrapping = TextWrapping.Wrap, Opacity = 0.8
            });
            string notChecked = it ? "File offline non ancora controllati in questa schermata."
                : "Offline files have not been checked in this view.";
            var checkStatus = new TextBlock { Text = notChecked, TextWrapping = TextWrapping.Wrap, Opacity = 0.9 };
            AutomationProperties.SetAutomationId(checkStatus, "Settings_Corporate_OfflineCheck_Status");
            AutomationProperties.SetLiveSetting(checkStatus, AutomationLiveSetting.Polite);
            var check = new Button
            {
                Content = it ? "Controlla i file offline" : "Check offline files",
                MinHeight = 44, HorizontalAlignment = HorizontalAlignment.Left
            };
            AutomationProperties.SetAutomationId(check, "Settings_Corporate_OfflineCheck_Button");
            // Serialize metadata-only scans even if the owner leaves and reopens
            // Models while Windows is still completing a filesystem observation.
            bool checking = false;
            int visit = 0;
            XamlRoot? VisibleRoot() =>
                CorporateMode.IsActive && IsLoaded && Visibility == Visibility.Visible
                && panel.IsLoaded && panel.Visibility == Visibility.Visible && _selectedSettingsCategory == "Models"
                && XamlRoot is { } root && ReferenceEquals(root, panel.XamlRoot) ? root : null;

            void RetireCheck()
            {
                visit++;
                checkStatus.Text = notChecked;
            }

            check.Click += async (_, _) =>
            {
                if (checking || VisibleRoot() is not { } root) return;
                int openedVisit = visit;
                checking = true;
                check.IsEnabled = false;
                checkStatus.Text = it ? "Controllo dei file offline in corso…" : "Checking offline files…";
                try
                {
                    string result = await Task.Run(() => ReadCorporateOfflineFileStatus(
                        () => CorporateOfflineReadiness.Inspect(PaRuXDataRoot.Path), it));
                    if (openedVisit == visit)
                    {
                        if (ReferenceEquals(root, VisibleRoot())) checkStatus.Text = result;
                        else RetireCheck();
                    }
                }
                finally
                {
                    checking = false;
                    check.IsEnabled = true;
                }
            };
            panel.Unloaded += (_, _) => RetireCheck();
            panel.RegisterPropertyChangedCallback(UIElement.VisibilityProperty, (_, _) =>
            {
                if (panel.Visibility != Visibility.Visible) RetireCheck();
            });
            Unloaded += (_, _) => RetireCheck();
            RegisterPropertyChangedCallback(UIElement.VisibilityProperty, (_, _) =>
            {
                if (Visibility != Visibility.Visible) RetireCheck();
            });
            panel.Children.Add(check);
            panel.Children.Add(checkStatus);

            var manage = new Button
            {
                Content = it ? "Apri libreria modelli" : "Open model library",
                MinHeight = 44, HorizontalAlignment = HorizontalAlignment.Left
            };
            AutomationProperties.SetAutomationId(manage, "Settings_Corporate_OpenModelHub_Button");
            manage.Click += (_, _) =>
            {
                if (CorporateMode.IsActive && panel.IsLoaded) App.MainWin?.ShowCorporateLocalModels();
            };
            panel.Children.Add(manage);
            SettingsContentPanel.Children.Add(panel);

            var privacy = new StackPanel { Tag = "Privacy & Network", Spacing = 12, MaxWidth = 720 };
            AutomationProperties.SetAutomationId(privacy, "Settings_CorporatePrivacy_Panel");
            privacy.Children.Add(new TextBlock
            {
                Text = it ? "Privacy aziendale" : "Corporate privacy",
                FontSize = 22, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
            });
            privacy.Children.Add(new TextBlock
            {
                Text = it
                    ? "Le risposte e l'analisi dei documenti vengono eseguite in locale. L'accesso al Web e ai servizi cloud resta disattivato; non vengono installati nuovi runtime dal PC aziendale."
                    : "Chat answers and document analysis run locally. General web and cloud services stay disabled; the company PC never installs a new runtime online.",
                TextWrapping = TextWrapping.Wrap
            });
            privacy.Children.Add(new TextBlock
            {
                Text = CorporateMode.ModelDownloadsAllowed
                    ? (it ? "Questa sessione consente soltanto il download di modelli GGUF da fonti approvate, nel rispetto delle regole IT."
                          : "This session only allows approved GGUF model downloads under IT network policy.")
                    : (it ? "Questa sessione è offline. Puoi usare e importare modelli senza rete."
                          : "This session is offline. You can use and import models without a network."),
                TextWrapping = TextWrapping.Wrap, Opacity = 0.8
            });
            SettingsContentPanel.Children.Add(privacy);
        }
        private static string ReadCorporateOfflineFileStatus(Func<CorporateOfflineReadiness> observe, bool italian)
        {
            try { return observe().ToStatusText(italian); }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // Storage lookup can fail before the offline preflight receives
                // a root. Do not invent missing files or show raw local paths.
                return italian ? "Controllo dei file offline non disponibile. La prontezza non è confermata."
                    : "The offline file check is unavailable. Readiness is not confirmed.";
            }
        }
    }
}
