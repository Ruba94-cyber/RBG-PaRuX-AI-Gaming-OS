using Xunit;

namespace PaRuX.Server.Tests;

public sealed class PadPassThroughSelectionContractTests
{
    [Fact]
    public void Rejected_raw_pad_selection_restores_last_confirmed_value_without_another_save()
    {
        string code = ReadView();
        string selector = Between(code, "private ComboBox PbConfirmedCombo(", "private static IEnumerable");
        Assert.Contains("if (_pbSyncing || restoring || combo.SelectedIndex == index) return;", selector);
        Assert.Contains("&& tryChange(key)", selector);
        Assert.Contains("index = proposed;", selector);
        Assert.Contains("restoring = true;", selector);
        Assert.Contains("try { combo.SelectedIndex = index; }", selector);

        string row = Between(code, "ComboBox pass = PbConfirmedCombo(", "Grid.SetColumn(pass");
        Assert.Contains("bool saved = store!.Save(pad.DeviceId, updated, out string? error);", row);
        Assert.Contains("if (saved) mapping = updated;", row);
        Assert.Contains("return saved;", row);
    }

    [Fact]
    public void A_rebuilt_or_hidden_raw_pad_table_cannot_persist_an_old_selection()
    {
        string code = ReadView();
        string rebuild = Between(code, "private void PbRebuildTable()", "PadButtonsTable.Children.Clear();");
        Assert.Contains("_pbTableIdentity = tableIdentity;", rebuild);

        string admission = Between(code, "ComboBox pass = PbConfirmedCombo(", "PadMapping updated");
        Assert.Contains("!ReferenceEquals(tableIdentity, _pbTableIdentity)", admission);
        Assert.Contains("!IsLoaded || Visibility != Visibility.Visible", admission);
        Assert.Contains("_selectedSettingsCategory != \"Gaming & AI Sharing\") return false;", admission);
    }

    private static string ReadView()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root != null)
        {
            string path = Path.Combine(root.FullName, "src", "PaRuX.App", "Views", "SettingsView.PadButtons.cs");
            if (File.Exists(path)) return File.ReadAllText(path);
            root = root.Parent;
        }
        throw new FileNotFoundException("Controller buttons view source not found.");
    }

    private static string Between(string text, string start, string end)
    {
        int begin = text.IndexOf(start, StringComparison.Ordinal);
        Assert.True(begin >= 0, start);
        int limit = text.IndexOf(end, begin + start.Length, StringComparison.Ordinal);
        Assert.True(limit >= 0, end);
        return text[begin..limit];
    }
}
