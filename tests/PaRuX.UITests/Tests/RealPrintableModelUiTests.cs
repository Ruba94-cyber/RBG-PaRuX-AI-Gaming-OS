using FlaUI.Core.AutomationElements;
using FlaUI.Core.Definitions;
using PaRuX.UITests.Infrastructure;
using Xunit;

namespace PaRuX.UITests.Tests;

/// <summary>
/// Opt-in acceptance probe: a printable object is requested in the REAL Chat and designed by a real large local GGUF. Asserts
/// that the captured STL is a bounded closed solid by the emitted-mesh topology checks. Shape, dimensions and printer
/// fitness still require independent review of the screenshot and STL; they are never auto-passed. Skipped unless PARUX_REAL_CODING_APP/ENV/ARTIFACTS are set.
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
        string artifacts = Path.Combine(RealCodingProduct.RequireVariable(RealCodingProduct.ArtifactsVariable),
            "printable-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss"));
        string workspace = Path.Combine(artifacts, "workspace");
        Directory.CreateDirectory(workspace);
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
            string[] files = Directory.GetFiles(product.DataRoot, "*.stl", SearchOption.AllDirectories)
                .Where(f => File.GetLastWriteTimeUtc(f) >= started).ToArray();
            string stl = Assert.Single(files);
            byte[] bytes;
            using (var stream = File.OpenRead(stl))
            {
                long length = stream.Length;
                Assert.InRange(length, 84L, PrintableStlAcceptance.MaximumBytes);
                bytes = new byte[(int)length];
                stream.ReadExactly(bytes);
                Assert.Equal(-1, stream.ReadByte());
            }
            string? topologyError = PrintableStlAcceptance.CheckClosedSolid(bytes);
            Assert.True(topologyError is null, topologyError);
            using (var evidence = new FileStream(Path.Combine(artifacts, Path.GetFileName(stl)), FileMode.CreateNew,
                FileAccess.Write, FileShare.None))
                evidence.Write(bytes);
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
