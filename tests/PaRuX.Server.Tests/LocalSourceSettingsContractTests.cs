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
