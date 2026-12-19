using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using PaRuX.Contracts;
using PaRuX.Services;

namespace PaRuX.Views;

/// <summary>
/// "Bring your Playnite library": finds the Playnite library of this PC, shows what PaRuX can take over (programs and
/// emulator games) and what it leaves to its own store discovery, then imports only after a separate click. Playnite's
/// files are only read (a private copy is opened by the Core); covers are copied by the same validated cover store the
/// rest of the library uses.
/// </summary>
internal sealed class PlayniteImportPanel : StackPanel
{
    private static string T(string en, string it) => GameUi.T(en, it);

    private readonly Func<Task> _refreshLibrary;
    private readonly Button _look = new() { MinHeight = 44 };
    private readonly Button _import = new() { MinHeight = 44, Visibility = Visibility.Collapsed };
    private readonly TextBlock _summary = new() { TextWrapping = TextWrapping.Wrap };
    private readonly StackPanel _list = new() { Spacing = 2 };
    private readonly TextBox _search = new() { Visibility = Visibility.Collapsed, MaxLength = PlaynitePreviewSearch.MaximumQueryLength };
    private const int PageSize = 60;
    private readonly StackPanel _pager = new() { Visibility = Visibility.Collapsed, Spacing = 4 };
    private readonly Button _previous = new() { MinHeight = 44 };
    private readonly Button _next = new() { MinHeight = 44 };
    private readonly TextBlock _range = new() { TextWrapping = TextWrapping.Wrap };
    private PlayniteGamePreviewDto[] _previewRows = [];
    private PlayniteGamePreviewDto[] _shownRows = [];
    private int _page;
    private bool _busy;
    private int _visit;
    private string? _reviewedReceipt;

    internal PlayniteImportPanel(Func<Task> refreshLibrary)
    {
        _refreshLibrary = refreshLibrary;
        Spacing = 10;
        AutomationProperties.SetAutomationId(this, "GameImport_Playnite_Panel");
        var heading = new TextBlock
        {
            Text = T("Bring your Playnite library", "Porta qui la tua libreria Playnite"),
            FontSize = 18,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
        };
        AutomationProperties.SetHeadingLevel(heading, AutomationHeadingLevel.Level3);
        var intro = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Opacity = 0.85,
            Text = T(
                "PaRuX reads your Playnite library without changing it, then adds your programs and emulator games with their covers, favourites and play time. Games from Steam, Epic or GOG are found by PaRuX itself.",
                "PaRuX legge la tua libreria Playnite senza modificarla e aggiunge i tuoi programmi e giochi per emulatore con copertine, preferiti e tempo di gioco. I giochi di Steam, Epic o GOG li trova PaRuX da solo."),
        };
        _look.Content = T("Look for my Playnite library", "Cerca la mia libreria Playnite");
        AutomationProperties.SetAutomationId(_look, "GameImport_Playnite_Look_Button");
        _look.Click += async (_, _) => await LookAsync();
        _import.Style = GameUi.AccentButtonStyle;
        AutomationProperties.SetAutomationId(_import, "GameImport_Playnite_Import_Button");
        Unloaded += (_, _) =>
        {
            _visit++;
            ClearPreview();
            _summary.Text = string.Empty;
        };
        _import.Click += async (_, _) => await ImportAsync();
        AutomationProperties.SetAutomationId(_summary, "GameImport_Playnite_Summary");
        AutomationProperties.SetLiveSetting(_summary, AutomationLiveSetting.Polite);
        Children.Add(heading);
        Children.Add(intro);
        Children.Add(_look);
        Children.Add(_summary);
        _search.Header = T("Search the reviewed preview by name or platform", "Cerca per nome o piattaforma nell’anteprima verificata");
        AutomationProperties.SetAutomationId(_search, "GameImport_Playnite_Search");
        _search.TextChanged += (_, _) => ApplySearch();
        Children.Add(_search);
        _previous.Content = T("Previous games", "Giochi precedenti");
        _next.Content = T("Next games", "Giochi successivi");
        AutomationProperties.SetAutomationId(_previous, "GameImport_Playnite_PreviousPage");
        AutomationProperties.SetAutomationId(_next, "GameImport_Playnite_NextPage");
        AutomationProperties.SetAutomationId(_range, "GameImport_Playnite_PageRange");
        AutomationProperties.SetLiveSetting(_range, AutomationLiveSetting.Polite);
        _previous.Click += (_, _) => MovePage(-1);
        _next.Click += (_, _) => MovePage(1);
        var pageButtons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        pageButtons.Children.Add(_previous);
        pageButtons.Children.Add(_next);
        _pager.Children.Add(_range);
        _pager.Children.Add(pageButtons);
        Children.Add(_pager);
        Children.Add(_list);
        Children.Add(_import);
    }

    private void ClearPreview()
    {
        _reviewedReceipt = null;
        _previewRows = [];
        _shownRows = [];
        _search.Visibility = Visibility.Collapsed;
        _search.Text = string.Empty;
        _page = 0;
        _import.Visibility = Visibility.Collapsed;
        _list.Children.Clear();
        _pager.Visibility = Visibility.Collapsed;
        _range.Text = string.Empty;
        _previous.IsEnabled = false;
        _next.IsEnabled = false;
    }

    private void MovePage(int delta)
    {
        if (!IsLoaded || _shownRows.Length == 0) return;
        int target = _page + delta;
        if (target < 0 || target > (_shownRows.Length - 1) / PageSize) return;
        _page = target;
        RenderPage();
    }

    private void ApplySearch()
    {
        if (!IsLoaded || _previewRows.Length == 0) return;
        _shownRows = PlaynitePreviewSearch.Filter(_previewRows, _search.Text);
        _page = 0;
        RenderPage();
        // Search is review-only. A visible subset must never look like the import scope.
        _import.Visibility = _reviewedReceipt is not null && !PlaynitePreviewSearch.IsActive(_search.Text)
            ? Visibility.Visible : Visibility.Collapsed;
    }

    private void RenderPage()
    {
        _list.Children.Clear();
        bool filtered = PlaynitePreviewSearch.IsActive(_search.Text);
        int start = _page * PageSize;
        int end = Math.Min(start + PageSize, _shownRows.Length);
        for (int i = start; i < end; i++)
        {
            PlayniteGamePreviewDto game = _shownRows[i];
            string state = game.Importable ? T("will be imported", "sarà importato") : game.SkipReason;
            string platform = string.IsNullOrWhiteSpace(game.Platform) ? string.Empty : " · " + game.Platform;
            _list.Children.Add(new TextBlock
            {
                Text = game.Name + platform + " · " + state,
                TextWrapping = TextWrapping.Wrap,
                Opacity = game.Importable ? 1 : 0.65,
            });
        }
        _range.Text = filtered
            ? (end == 0
                ? T("No matching games.", "Nessun gioco corrispondente.")
                : T($"Showing matches {start + 1}–{end} of {_shownRows.Length}.", $"Risultati mostrati: {start + 1}–{end} di {_shownRows.Length}."))
                + (_reviewedReceipt is null ? string.Empty : T(" Clear the search to review the full import batch.",
                    " Svuota la ricerca per rivedere il gruppo completo da importare."))
            : T($"Showing games {start + 1}–{end} of {_previewRows.Length}.",
                $"Giochi mostrati: {start + 1}–{end} di {_previewRows.Length}.");
        _pager.Visibility = _previewRows.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        _previous.IsEnabled = _page > 0;
        _next.IsEnabled = end < _shownRows.Length;
    }

    private async Task LookAsync()
    {
        if (_busy || !IsLoaded) return;
        int visit = _visit;
        ClearPreview();
        _busy = true;
        _look.IsEnabled = false;
        _summary.Text = T("Looking…", "Ricerca in corso…");
        try
        {
            var response = await GamingLibraryClient.Current.PreviewReviewedPlayniteLibraryAsync();
            if (!IsLoaded || visit != _visit) return;
            if (!response.Succeeded || response.Value is not { Games: { } games })
            {
                _summary.Text = T("A reviewable Playnite library could not be read. Use a matching PaRuX Desktop and Core and look again. Nothing was changed.",
                    "Non è stato possibile leggere una libreria Playnite verificabile. Usa Desktop e Core PaRuX della stessa versione e cerca di nuovo. Non è stato modificato nulla.");
                return;
            }
            if (games.Count > PlayniteReviewedLibraryPreview.MaximumGames
                || games.Any(game => game is null || string.IsNullOrWhiteSpace(game.Name)))
            {
                _summary.Text = T("The complete Playnite preview could not be displayed; no games can be imported from this result.",
                    "Non è stato possibile mostrare l’anteprima Playnite completa; non si possono importare giochi da questo risultato.");
                return;
            }

            _previewRows = games.OrderByDescending(g => g.Importable)
                .ThenBy(g => g.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
            int importable = _previewRows.Count(g => g.Importable);
            int stores = _previewRows.Count(g => !g.Importable && g.Kind == "store");
            int other = _previewRows.Length - importable - stores;
            _summary.Text = T(
                $"Found {_previewRows.Length} games: {importable} can be imported, {stores} come from store libraries that PaRuX finds itself, {other} cannot be started from PaRuX.",
                $"Trovati {_previewRows.Length} giochi: {importable} importabili, {stores} provengono da store che PaRuX trova da solo, {other} non avviabili da PaRuX.");
            if (importable > 0 && PlayniteReviewedImportRequest.IsCanonicalReceipt(response.Value.Receipt))
            {
                _reviewedReceipt = response.Value.Receipt;
                _import.Content = T($"Import all {importable} importable games into PaRuX", $"Importa tutti i {importable} giochi importabili in PaRuX");
            }
            else if (importable > 0)
            {
                _summary.Text += "\n" + T("The import batch could not be verified. Look again before importing.",
                    "Non è stato possibile verificare il gruppo da importare. Cerca di nuovo prima di importare.");
            }
            _search.Visibility = _previewRows.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            ApplySearch();
        }
        finally { _busy = false; _look.IsEnabled = true; }
    }

    private async Task ImportAsync()
    {
        if (_busy || !IsLoaded || PlaynitePreviewSearch.IsActive(_search.Text)
            || _reviewedReceipt is not { } receipt) return;
        int visit = _visit;
        int reviewedEligible = _previewRows.Count(game => game.Importable);
        _busy = true;
        _reviewedReceipt = null;
        _import.IsEnabled = false;
        _import.Visibility = Visibility.Collapsed;
        try
        {
            var response = await GamingLibraryClient.Current.ImportReviewedPlayniteLibraryAsync(receipt);
            if (!IsLoaded || visit != _visit) return;
            if (!response.Succeeded || response.Value is not { } result
                || PlayniteImportOutcome.From(result, reviewedEligible) is not { } outcome)
            {
                _summary.Text = T("The import could not be confirmed. Check your PaRuX library and look for the Playnite library again before retrying.",
                    "Non è stato possibile confermare l'importazione. Controlla la libreria PaRuX e cerca di nuovo la libreria Playnite prima di riprovare.");
                await _refreshLibrary();
                return;
            }
            int covers = 0;
            foreach (PlayniteImportedGameDto game in result.Games)
                if (!string.IsNullOrEmpty(game.CoverPath) && GameCoverStore.Set(game.TitleKey, game.CoverPath) == GameCoverResult.Saved) covers++;
            _summary.Text = T(
                $"Imported {result.Imported} games with {covers} covers ({result.AlreadyInLibrary} were already in PaRuX, {result.Skipped} skipped). Playnite was not changed and nothing was started.",
                $"Importati {result.Imported} giochi con {covers} copertine ({result.AlreadyInLibrary} erano già in PaRuX, {result.Skipped} saltati). Playnite non è stato modificato e nulla è stato avviato.");
            int coverFailures = outcome.CoverOffers - covers;
            if (outcome.CoreIssues > 0 || coverFailures > 0)
                _summary.Text += "\n" + T(
                    $"Some items need attention: {outcome.CoreIssues} issues importing games or their details, {coverFailures} covers not copied. Check your PaRuX library.",
                    $"Alcuni elementi richiedono attenzione: {outcome.CoreIssues} problemi con giochi o relativi dettagli, {coverFailures} copertine non copiate. Controlla la libreria PaRuX.");
            ClearPreview();
            await _refreshLibrary();
        }
        finally { _busy = false; _import.IsEnabled = true; }
    }
}
