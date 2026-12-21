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

    [RealCodingFact, Trait("Category", "HardwareE2E"), Trait("Category", "PrintableModel"), Trait("Category", "FlaUI")]
    public void Normal_chat_refits_the_exact_reference_cable_clip_without_overwriting_it() =>
        CheckReferenceFollowUp(cableClip: true);

    [RealCodingFact, Trait("Category", "HardwareE2E"), Trait("Category", "PrintableModel"), Trait("Category", "FlaUI")]
    public void Normal_chat_bores_the_exact_reference_phone_stand_without_overwriting_it() =>
        CheckReferenceFollowUp(cableClip: false);

    private static void CheckReferenceFollowUp(bool cableClip)
    {
        string artifacts = Path.Combine(RealCodingProduct.RequireVariable(RealCodingProduct.ArtifactsVariable),
            (cableClip ? "reference-clip-" : "reference-stand-") + Guid.NewGuid().ToString("N"));
        string workspace = Path.Combine(artifacts, "workspace");
        Directory.CreateDirectory(workspace);
        using var product = new RealCodingProduct(artifacts, workspace, studioMode: true);
        var page = new PageObjects.ChatPage(product.MainWindow);
        string generated = Path.Combine(product.DataRoot, "generated", "3d");
        Assert.Empty(CurrentFiles());
        try
        {
            Send(cableClip ? "Create a cable clip for a 5 mm cable" :
                "Create a tilted phone stand for a phone 72 mm wide and 8 mm thick");
            string original = WaitForNewStl(null,
                "Built from a parametric reference shape.", "Creato da una forma parametrica di riferimento.");
            byte[] originalBytes = ReadExact(original);
            Assert.Null(PrintableStlAcceptance.CheckClosedSolid(originalBytes));

            // Keep the same Chat and ordinary composer; do not attach, reopen,
            // reroute or start a new design to make the revision pass.
            Send(cableClip ? "Fit this clip to a 8 mm cable" :
                "Add a 5 mm through hole at X=0 Y=-25 mm");
            string revised = cableClip
                ? WaitForNewStl(original, "The channel and opening in this copy were checked", "Ho verificato il canale e l’apertura di questa copia")
                : WaitForNewStl(original, "The 5 mm through hole was checked at the requested position.",
                    "Foro passante da 5 mm verificato nella posizione richiesta.");
            byte[] revisedBytes = ReadExact(revised);
            Assert.Equal(originalBytes, ReadExact(original));
            Assert.Null(PrintableStlAcceptance.CheckReferenceRevision(originalBytes, revisedBytes, cableClip));
            Retain("original.stl", originalBytes);
            Retain("revision.stl", revisedBytes);
            product.Capture("reference-and-follow-up");
        }
        catch
        {
            product.Capture("reference-failure");
            throw;
        }

        void Send(string prompt)
        {
            page.EnterPrompt(prompt);
            var send = page.Send;
            UiWait.AssertEnabled(send);
            if (send.Patterns.Invoke.PatternOrDefault != null)
                send.Patterns.Invoke.Pattern.Invoke();
            else
                send.Click(moveMouse: false);
        }

        string[] CurrentFiles() => Directory.Exists(generated) ?
            Directory.EnumerateFiles(generated, "*.stl", SearchOption.TopDirectoryOnly).Take(3).ToArray() : [];

        string WaitForNewStl(string? before, string english, string italian)
        {
            string? observed = null;
            UiWait.For(() =>
            {
                string[] files = CurrentFiles();
                if (files.Length != (before is null ? 1 : 2)
                    || (before is not null && !files.Contains(before, StringComparer.OrdinalIgnoreCase))) return false;
                string path = files.Single(f => !string.Equals(f, before, StringComparison.OrdinalIgnoreCase));
                string screen = AllTexts(product);
                if (!(screen.Contains(english, StringComparison.Ordinal) || screen.Contains(italian, StringComparison.Ordinal))
                    || !(screen.Contains("STL file: " + path, StringComparison.OrdinalIgnoreCase)
                        || screen.Contains("File STL: " + path, StringComparison.OrdinalIgnoreCase))) return false;
                observed = path;
                return true;
            }, "the exact STL and matching ordinary Chat receipt", TimeSpan.FromMinutes(2));
            return Assert.IsType<string>(observed);
        }

        static byte[] ReadExact(string path)
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            long length = stream.Length;
            Assert.InRange(length, 84L, PrintableStlAcceptance.MaximumBytes);
            byte[] bytes = new byte[(int)length];
            stream.ReadExactly(bytes);
            Assert.Equal(-1, stream.ReadByte());
            return bytes;
        }

        void Retain(string leaf, byte[] bytes)
        {
            using var evidence = new FileStream(Path.Combine(artifacts, leaf), FileMode.CreateNew,
                FileAccess.Write, FileShare.None);
            evidence.Write(bytes);
        }
    }
}
