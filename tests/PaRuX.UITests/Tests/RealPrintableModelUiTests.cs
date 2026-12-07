using FlaUI.Core.AutomationElements;
using FlaUI.Core.Definitions;
using PaRuX.UITests.Infrastructure;
using Xunit;

namespace PaRuX.UITests.Tests;

/// <summary>
/// Opt-in acceptance probe: a printable object is requested in the REAL Chat and designed by a real large local GGUF. Asserts
/// only that a closed STL file appears; whether the shape is right is judged from the saved screenshot and STL, never
/// auto-passed. Skipped unless PARUX_REAL_CODING_APP/ENV/ARTIFACTS are set.
/// </summary>
[Collection(UiTestCollection.Name)]
public sealed class RealPrintableModelUiTests
{
    private static string Text(AutomationElement e) { try { return e.Name ?? string.Empty; } catch { return string.Empty; } }

    private static string AllTexts(RealCodingProduct p) =>
        string.Join("\n", p.MainWindow.FindAllDescendants(cf => cf.ByControlType(ControlType.Text)).Select(Text).Where(t => t.Length > 0));

    [RealCodingFact, Trait("Category", "HardwareE2E"), Trait("Category", "PrintableModel"), Trait("Category", "FlaUI")]
    public void Chat_creates_a_printable_stl_with_a_large_local_model()
    {
        string root = Path.GetFullPath(RealCodingProduct.RequireVariable(RealCodingProduct.EnvRootVariable));
        string artifacts = Path.Combine(RealCodingProduct.RequireVariable(RealCodingProduct.ArtifactsVariable),
            "printable-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss"));
        string workspace = Path.Combine(artifacts, "workspace");
        Directory.CreateDirectory(workspace);
        foreach (string entry in Directory.EnumerateFileSystemEntries(Path.Combine(root, "data")))
        {
            if (string.Equals(Path.GetFileName(entry), "localai-paths.json", StringComparison.OrdinalIgnoreCase)) continue;
            if (Directory.Exists(entry)) Directory.Delete(entry, recursive: true); else File.Delete(entry);
        }
        DateTime started = DateTime.UtcNow;
        using var product = new RealCodingProduct(artifacts, workspace, studioMode: true);
        string obs = Path.Combine(artifacts, "observations.txt");
        try
        {
            new PageObjects.ChatPage(product.MainWindow).SendPrompt(
                "Crea un file STL di una scatola 100x60x40 mm con quattro scomparti per gli ugelli della stampante 3D");
            UiWait.For(() =>
            {
                string screen = AllTexts(product);
                return screen.Contains("File STL:", StringComparison.Ordinal) || screen.Contains("STL file:", StringComparison.Ordinal)
                    || screen.Contains("modello locale", StringComparison.Ordinal) || screen.Contains("local model", StringComparison.Ordinal);
            }, "the design reply in Chat", TimeSpan.FromMinutes(12));
            File.AppendAllText(obs, "== Screen ==\n" + AllTexts(product) + "\n");
            Thread.Sleep(3000); // the preview picture decodes after the reply
            product.Capture("01-printable");
            string[] files = Directory.GetFiles(root, "*.stl", SearchOption.AllDirectories)
                .Where(f => File.GetLastWriteTimeUtc(f) >= started).ToArray();
            string stl = Assert.Single(files);
            byte[] bytes = File.ReadAllBytes(stl);
            Assert.Equal(84 + BitConverter.ToInt32(bytes, 80) * 50, bytes.Length);
            File.Copy(stl, Path.Combine(artifacts, Path.GetFileName(stl)));
            File.Copy(Path.ChangeExtension(stl, ".png"), Path.Combine(artifacts, "preview.png"));
        }
        catch (Exception ex)
        {
            product.Capture("failure");
            try { File.AppendAllText(obs, "== Texts on screen at failure ==\n" + AllTexts(product) + "\n"); } catch (Exception) { }
            File.AppendAllText(obs, "== FAILURE ==\n" + ex + "\n");
            throw;
        }
    }
}
