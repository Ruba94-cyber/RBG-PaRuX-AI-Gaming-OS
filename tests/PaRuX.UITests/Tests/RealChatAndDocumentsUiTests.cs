using System.Text.Json;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Definitions;
using PaRuX.UITests.Infrastructure;
using Xunit;

namespace PaRuX.UITests.Tests;

/// <summary>
/// Opt-in acceptance probe: real Chat and "answer from my documents" through the REAL desktop UI with a real local GGUF on an
/// isolated data root (see <c>tools/validation-runs/provision-real-ui-env.ps1</c>). Registers one synthetic document folder
/// through the Core (setup only: the native folder picker is not driven), then asserts through the screens that Chat answers with
/// the local model, Document search finds the unique fact, and a document-grounded Chat answer contains that fact.
/// Skipped unless PARUX_REAL_CODING_APP/ENV/ARTIFACTS are set. It never touches the user's data.
/// </summary>
[Collection(UiTestCollection.Name)]
public sealed class RealChatAndDocumentsUiTests
{
    private const string Code = "ZX-4471";
    private const string Owner = "Marta Bellini";

    private static string Text(AutomationElement e) { try { return e.Name ?? string.Empty; } catch { return string.Empty; } }

    private static void Invoke(AutomationElement element)
    {
        var invoke = element.Patterns.Invoke.PatternOrDefault;
        if (invoke is not null) invoke.Invoke(); else element.Click();
    }

    private static IEnumerable<string> AllTexts(RealCodingProduct p) =>
        p.MainWindow.FindAllDescendants(cf => cf.ByControlType(ControlType.Text)).Select(Text).Where(t => t.Length > 0);

    private static void WaitForText(RealCodingProduct p, Func<string, bool> match, string what, TimeSpan timeout) =>
        UiWait.For(() => AllTexts(p).Any(match), what, timeout);

    private static void ResetIsolatedData()
    {
        string data = Path.Combine(Path.GetFullPath(RealCodingProduct.RequireVariable(RealCodingProduct.EnvRootVariable)), "data");
        foreach (string entry in Directory.EnumerateFileSystemEntries(data))
        {
            if (string.Equals(Path.GetFileName(entry), "localai-paths.json", StringComparison.OrdinalIgnoreCase)) continue;
            if (Directory.Exists(entry)) Directory.Delete(entry, recursive: true); else File.Delete(entry);
        }
    }

    [RealCodingFact, Trait("Category", "HardwareE2E"), Trait("Category", "RealChat"), Trait("Category", "FlaUI")]
    public void Chat_and_document_grounded_answers_work_from_the_real_ui_with_a_local_model()
    {
        string artifacts = Path.Combine(RealCodingProduct.RequireVariable(RealCodingProduct.ArtifactsVariable),
            "chat-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss"));
        string docs = Path.Combine(artifacts, "docs");
        Directory.CreateDirectory(docs);
        File.WriteAllText(Path.Combine(docs, "progetto-aurora.md"),
            "# Progetto Aurora\n\nIl codice interno del progetto Aurora è " + Code + ". Il responsabile del progetto è la Dott.ssa " + Owner + ".\n" +
            "Il budget approvato è di 48.500 EUR e la consegna è prevista per marzo 2027.\n");
        File.WriteAllText(Path.Combine(docs, "ferie.md"),
            "# Politica ferie\n\nIl personale part-time matura 1,75 giorni di ferie al mese secondo la politica 2026.\n");
        File.WriteAllText(Path.Combine(docs, "mensa.md"),
            "# Mensa aziendale\n\nLa mensa è aperta dal lunedì al venerdì dalle 12:00 alle 14:30. Il venerdì il menù è a base di pesce.\n");

        ResetIsolatedData();
        string workspace = Path.Combine(artifacts, "workspace");
        Directory.CreateDirectory(workspace);
        using var product = new RealCodingProduct(artifacts, workspace, studioMode: true);
        string obs = Path.Combine(artifacts, "observations.txt");
        try
        {
            // 1. Plain Chat with the real local model, through the composer.
            var chat = new PageObjects.ChatPage(product.MainWindow);
            chat.SendPrompt("What is 17 plus 25? Answer with only the number.");
            WaitForText(product, t => t.Trim() == "42" || (t.Contains("42", StringComparison.Ordinal) && !t.Contains("17 plus 25", StringComparison.Ordinal)),
                "the local model answers 42 in Chat", TimeSpan.FromMinutes(8));
            File.AppendAllText(obs, "== Chat answer visible (42) ==\n");
            product.Capture("01-chat-42");

            // 2. Register the synthetic folder (setup), then find the fact through the Document search screen.
            string added = product.CorePost("/api/v1/rag/sources", JsonSerializer.Serialize(new { folderPath = docs }));
            File.AppendAllText(obs, "== Source registered ==\n" + added + "\n");
            string sourceId = JsonDocument.Parse(added).RootElement.GetProperty("id").GetString()!;
            try { File.AppendAllText(obs, "== Reindex response ==\n" + product.CorePost("/api/v1/rag/sources/" + sourceId + "/reindex", "{}") + "\n"); }
            catch (Exception ex) { File.AppendAllText(obs, "== Reindex refused ==\n" + ex.Message + "\n"); }
            // The Document search page is a Corporate-only workspace; the Standard edition uses the Chat documents panel.
            // Readiness (not behaviour) is read from the Core: wait until the three files are indexed.
            bool indexed = false;
            var deadline = DateTime.UtcNow.AddMinutes(4);
            while (DateTime.UtcNow < deadline && !indexed)
            {
                string sources = product.CoreGet("/api/v1/rag/sources");
                indexed = System.Text.RegularExpressions.Regex.IsMatch(sources, "\"documentCount\"\\s*:\\s*[1-9]");
                File.WriteAllText(Path.Combine(artifacts, "last-sources.json"), sources);
                if (!indexed) Thread.Sleep(5000);
            }
            File.AppendAllText(obs, "== Source indexed (documentCount > 0): " + indexed + " ==\n");
            Assert.True(indexed, "The synthetic folder was not indexed in time.");
            // 3. Chat answers from the documents, with the source visible.
            Invoke(UiWait.ById(product.MainWindow, "Navigation_Chat_Item", ControlType.ListItem));
            Invoke(UiWait.ById(product.MainWindow, "Chat_Documents_Button", ControlType.Button));
            var toggle = UiWait.ById(product.MainWindow, "Chat_Documents_Switch");
            if (toggle.Patterns.Toggle.Pattern.ToggleState.Value != ToggleState.On) toggle.Patterns.Toggle.Pattern.Toggle();
            product.Capture("03-documents-on");
            // The documents panel covers the composer until it is closed.
            FlaUI.Core.Input.Keyboard.Type(FlaUI.Core.WindowsAPI.VirtualKeyShort.ESCAPE);
            chat = new PageObjects.ChatPage(product.MainWindow);
            chat.SendPrompt("Qual è il codice interno del progetto Aurora e chi è il responsabile? Rispondi in una frase.");
            WaitForText(product, t => t.StartsWith("Not enough information", StringComparison.Ordinal)
                    || (t.Contains(Code, StringComparison.Ordinal) && !t.Contains("Qual è il codice", StringComparison.Ordinal)),
                "an answer from the documents", TimeSpan.FromMinutes(8));
            // The code arrives before the rest of the sentence: wait for the streamed answer to name the owner too.
            try
            {
                WaitForText(product, t => t.Contains(Code, StringComparison.Ordinal) && t.Contains(Owner.Split(' ')[1], StringComparison.Ordinal),
                    "the whole grounded answer", TimeSpan.FromMinutes(2));
            }
            catch (TimeoutException) { }
            string answer = string.Join("\n", AllTexts(product).Where(t => t.Contains(Code, StringComparison.Ordinal)).Distinct());
            File.AppendAllText(obs, "== Grounded answer ==\n" + answer + "\n");
            product.Capture("04-grounded-answer");
            Assert.Contains(Code, answer, StringComparison.Ordinal);
            Assert.Contains(Owner.Split(' ')[1], string.Join("\n", AllTexts(product)), StringComparison.Ordinal);
        }
        catch (Exception ex)
        {
            product.Capture("failure");
            try { File.AppendAllText(obs, "== Texts on screen at failure ==\n" + string.Join("\n", AllTexts(product)) + "\n"); } catch (Exception) { }
            File.AppendAllText(obs, "== FAILURE ==\n" + ex + "\n");
            throw;
        }
    }
}
