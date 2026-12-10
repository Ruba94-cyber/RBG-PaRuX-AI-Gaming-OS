using System.Xml.Linq;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class LocalSourceSettingsContractTests
{
    [Fact]
    public void Local_source_settings_do_not_describe_selection_as_provider_link_or_revoke()
    {
        XDocument settings = XDocument.Load(View("SettingsView.xaml"));
        XElement card = Assert.Single(settings.Descendants()
            .Where(node => (string?)node.Attribute("Tag") == "Your PC apps"));
        XElement description = Assert.Single(card.Descendants()
            .Where(node => ((string?)node.Attribute("Text"))?.StartsWith("Choose a local folder or file", StringComparison.Ordinal) == true));
        Assert.Contains("does not mean the files are available or have been read", (string)description.Attribute("Text")!);
        Assert.Contains("does not link an online account or revoke its permissions", (string)description.Attribute("Text")!);
        Assert.Contains("non collega un account online né ne revoca i permessi",
            Assert.Single(description.Attributes().Where(attribute => attribute.Name.LocalName == "Loc.ItText")).Value);

        string source = File.ReadAllText(View("SettingsView.DesktopIntegrations.cs"));
        Assert.Contains("status.Connected ? T(\"Local source selected\", \"Fonte locale selezionata\")", source);
        Assert.Contains("T(\"Selected path: \", \"Percorso selezionato: \") + status.ConnectedPath", source);
        Assert.Contains("T(\"  ·  Last read: \", \"  ·  Ultima lettura: \") + status.LastItemCount", source);
        Assert.Contains("T(\"Remove local selection\", \"Rimuovi selezione locale\")", source);
        Assert.DoesNotContain("T(\"Connected\", \"Collegata\")", source);
        Assert.DoesNotContain("T(\"Disconnect\", \"Disconnetti\")", source);
    }

    [Fact]
    public void Local_source_errors_use_fixed_operation_messages_without_disclosing_paths()
    {
        string source = File.ReadAllText(View("SettingsView.DesktopIntegrations.cs"));
        int end = source.IndexOf("private async Task RefreshDocumentOutputAsync()", StringComparison.Ordinal);
        Assert.True(end > 0);
        string localSources = source[..end];
        Assert.Contains("ShowLocalSourceFailure(\"Could not read the local source list.", localSources);
        Assert.Contains("ShowLocalSourceFailure(\"Could not confirm the local source selection.", localSources);
        Assert.Contains("ShowLocalSourceFailure(\"Could not confirm removal of the local source selection.", localSources);
        Assert.Contains("ShowLocalSourceFailure(\"Could not open the local file or folder picker.", localSources);
        Assert.Contains("ShowLocalSourceFailure(\"Could not preview the local source.", localSources);
        Assert.Contains("Log.Write(english);", localSources);
        Assert.Contains("DesktopIntegrationsStatusText.Text = T(english, italian);", localSources);
        Assert.Contains("!string.IsNullOrWhiteSpace(status.LastError)", localSources);
        Assert.Contains("The last read of this source failed.", localSources);
        Assert.DoesNotContain("+ status.LastError", localSources);
        Assert.DoesNotContain("ex.Message", localSources);
        Assert.Contains("+ status.ConnectedPath", localSources);
        Assert.Contains("item.Excerpt", localSources);
    }

    private static string View(string file)
    {
        for (DirectoryInfo? directory = new(AppContext.BaseDirectory); directory != null; directory = directory.Parent)
        {
            string path = Path.Combine(directory.FullName, "src", "PaRuX.App", "Views", file);
            if (File.Exists(Path.Combine(directory.FullName, "PaRuX.sln")) && File.Exists(path)) return path;
        }
        throw new DirectoryNotFoundException("PaRuX checkout not found.");
    }
}
