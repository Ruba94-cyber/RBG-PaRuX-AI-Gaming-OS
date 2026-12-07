using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using PaRuX.Contracts;
using PaRuX.Services;

namespace PaRuX.Controls
{
    /// <summary>
    /// Setup of the local search engine that research and goal automations depend on: shows whether it is there, installs
    /// it only when the owner presses Install, and removes what PaRuX installed. Used in Settings and where the search is
    /// asked for. An address the owner typed in Settings (their own SearXNG) is never touched from here.
    /// </summary>
    public sealed class SearchEngineSetupPanel : StackPanel
    {
        private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap };
        private readonly Button _install = new();
        private readonly Button _remove = new();
        private bool _polling;

        private static string T(string en, string it) => UiText.Pick(en, it);

        public SearchEngineSetupPanel()
        {
            Spacing = 8;
            _install.Content = T("Install the search engine", "Installa il motore di ricerca");
            _remove.Content = T("Remove it", "Rimuovilo");
            AutomationProperties.SetAutomationId(_status, "SearchEngine_Status_Text");
            AutomationProperties.SetAutomationId(_install, "SearchEngine_Install_Button");
            AutomationProperties.SetAutomationId(_remove, "SearchEngine_Remove_Button");
            _install.Visibility = _remove.Visibility = Visibility.Collapsed;
            _install.Click += async (_, _) => await ChangeAsync(InternetClient.Current.InstallSearchEngineAsync);
            _remove.Click += async (_, _) => await ChangeAsync(InternetClient.Current.RemoveSearchEngineAsync);
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            buttons.Children.Add(_install);
            buttons.Children.Add(_remove);
            Children.Add(_status);
            Children.Add(buttons);
            Loaded += async (_, _) => await ChangeAsync(InternetClient.Current.GetSearchProvidersAsync);
        }

        private async Task ChangeAsync(Func<CancellationToken, Task<WebSearchProvidersStatus>> call)
        {
            _install.IsEnabled = _remove.IsEnabled = false;
            try
            {
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                Show(await call(deadline.Token));
                await PollWhileInstallingAsync();
            }
            catch (Exception ex)
            {
                _status.Text = T("Search engine: PaRuX could not complete the request. ",
                    "Motore di ricerca: PaRuX non ha completato la richiesta. ") + ex.Message;
                _install.IsEnabled = _remove.IsEnabled = true;
            }
        }

        private async Task PollWhileInstallingAsync()
        {
            if (_polling) return;
            _polling = true;
            try
            {
                while (IsLoaded && _install.Tag as string == "installing")
                {
                    await Task.Delay(1500);
                    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                    Show(await InternetClient.Current.GetSearchProvidersAsync(deadline.Token));
                }
            }
            finally { _polling = false; }
        }

        private void Show(WebSearchProvidersStatus providers)
        {
            ManagedSearxngStatus engine = providers.ManagedEngine ?? new ManagedSearxngStatus();
            _install.Tag = engine.State;
            if (providers.SearxngUrl.Length > 0)
            {
                _status.Text = T("Search engine: using your own SearXNG at ", "Motore di ricerca: usa il tuo SearXNG su ")
                    + providers.SearxngUrl.TrimEnd('/');
            }
            else
            {
                _status.Text = engine.State switch
                {
                    "installed" or "running" => T("Search engine: SearXNG is installed on this PC and starts when you search.",
                        "Motore di ricerca: SearXNG è installato su questo PC e si avvia quando cerchi."),
                    "installing" => T("Search engine: installing… ", "Motore di ricerca: installazione in corso… ") + Step(engine.Step),
                    "failed" => T("Search engine: the installation failed. ", "Motore di ricerca: installazione non riuscita. ") + engine.Error,
                    _ => T("Search engine: not installed. Without it, PaRuX asks public search pages that often refuse automated requests. Installing downloads SearXNG (open source, AGPL-3.0) from GitHub and its Python packages, about 150 MB. It runs only on this PC, and the search terms still go to the public search sites it asks.",
                        "Motore di ricerca: non installato. Senza, PaRuX interroga pagine di ricerca pubbliche che spesso rifiutano le richieste automatiche. L’installazione scarica SearXNG (open source, AGPL-3.0) da GitHub e i suoi pacchetti Python, circa 150 MB. Funziona solo su questo PC; le parole cercate arrivano comunque ai siti di ricerca che interroga.")
                };
            }
            _install.Visibility = engine.CanInstall && providers.SearxngUrl.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            _remove.Visibility = engine.CanRemove ? Visibility.Visible : Visibility.Collapsed;
            _install.IsEnabled = _remove.IsEnabled = true;
        }

        private static string Step(string step) => step switch
        {
            "download" => T("downloading", "scaricamento"),
            "extract" => T("unpacking", "estrazione"),
            "python" => T("preparing Python", "preparazione di Python"),
            "packages" => T("installing packages", "installazione dei pacchetti"),
            "verify" => T("checking that it starts", "verifica dell’avvio"),
            _ => string.Empty
        };
    }
}
