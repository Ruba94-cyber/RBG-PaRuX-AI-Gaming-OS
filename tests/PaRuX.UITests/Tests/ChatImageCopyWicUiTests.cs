using System.Drawing;
using System.Security.Cryptography;
using System.Text.Json;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Definitions;
using Microsoft.Data.Sqlite;
using PaRuX.UITests.Infrastructure;
using Xunit;

namespace PaRuX.UITests.Tests;

[Collection(UiTestCollection.Name)]
public sealed class ChatImageCopyWicUiTests
{
    private const string DialogId = "Chat_ImageRotation_Dialog";

    [Fact, Trait("Category", "Regression"), Trait("Category", "Chat"), Trait("Category", "FlaUI")]
    public void Reviewed_quarter_turn_round_trips_exact_WIC_pixels_to_one_separate_copy()
    {
        const string name = nameof(Reviewed_quarter_turn_round_trips_exact_WIC_pixels_to_one_separate_copy);
        using var app = new UiTestApplication(name, enableRuntimeActionRefusalFixture: true,
            uiLanguage: "en", seedChatImageHistory: true);
        try
        {
            UiWait.For(() => app.BootstrapIdentityRequestCount > 0, "the isolated refusing Core fixture");
            Assert.Equal(Environment.ProcessId, app.InitialBootstrapProcessId);
            string source = SyntheticChatImageHistory.SourcePath(app.DataRoot);
            byte[] fingerprint = SHA256.HashData(File.ReadAllBytes(source));
            var original = Assert.Single(ReadAttachmentPaths(app.DataRoot));
            Assert.Equal(source, original);

            AutomationElement history = Find(app.MainWindow, "a synthetic saved chat",
                root => root.FindFirstDescendant(cf => cf.ByAutomationId("History_Conversation_Item")
                    .And(cf.ByName(SyntheticChatImageHistory.Title))));
            Activate(history);
            var open = Find(app.MainWindow, "the ordinary image viewer action",
                root => root.FindFirstDescendant(cf => cf.ByControlType(ControlType.Button).And(cf.ByName("Open image viewer"))));
            Activate(open);
            Activate(UiWait.ById(app.MainWindow, "Chat_ImageViewer_RotateCopy", ControlType.Button));
            AutomationElement dialog = UiWait.ById(app.MainWindow, DialogId);
            AutomationElement save = Find(dialog, "save copy button",
                root => root.FindFirstDescendant(cf => cf.ByControlType(ControlType.Button).And(cf.ByName("Save image copy"))));
            UiWait.ForStable(() => !save.IsEnabled, "initial unedited preview with save disabled");

            Activate(UiWait.ById(dialog, "Chat_ImageRotation_Right", ControlType.Button));
            UiWait.ForStable(() => save.IsEnabled, "reviewed 90 degree turn");
            var originalToggle = UiWait.ById(dialog, "Chat_ImageRotation_ShowOriginal");
            originalToggle.Patterns.Toggle.Pattern.Toggle();
            UiWait.ForStable(() => !save.IsEnabled, "original comparison with save disabled");
            Assert.Single(ReadAttachmentPaths(app.DataRoot));
            Assert.Empty(GeneratedImages(app.DataRoot));
            originalToggle.Patterns.Toggle.Pattern.Toggle();
            UiWait.ForStable(() => save.IsEnabled, "same edited preview after comparison");

            Activate(save);
            UiWait.ForStable(() => ReadAttachmentPaths(app.DataRoot).Length == 2 && GeneratedImages(app.DataRoot).Length == 1,
                "one committed local image copy and its same-chat attachment");
            string copy = Assert.Single(GeneratedImages(app.DataRoot));
            Assert.StartsWith("rotate-", Path.GetFileName(copy), StringComparison.Ordinal);
            Assert.Equal(new[] { source, copy }, ReadAttachmentPaths(app.DataRoot));
            Assert.Equal(fingerprint, SHA256.HashData(File.ReadAllBytes(source)));
            Assert.Equal(0, app.BootstrapGenerationRequestCount);

            // Independent decoder checks the saved PNG, not a screenshot or WinUI label.
            using var png = new Bitmap(copy);
            Assert.Equal((2, 3), (png.Width, png.Height));
            uint[] expected = [0x00000000u, 0xffff0000u, 0x80ffffffu, 0xff00ff00u, 0xffffff00u, 0xff0000ffu];
            for (int y = 0; y < png.Height; y++)
            for (int x = 0; x < png.Width; x++)
                Assert.Equal(expected[y * png.Width + x], unchecked((uint)png.GetPixel(x, y).ToArgb()));
        }
        catch (Exception ex) { app.CaptureFailure(name, ex); throw; }
    }

    private static AutomationElement Find(AutomationElement root, string description, Func<AutomationElement, AutomationElement?> find)
    {
        AutomationElement? result = null;
        UiWait.For(() => (result = find(root)) is not null, description);
        return result!;
    }

    private static void Activate(AutomationElement element)
    {
        if (element.Patterns.Invoke.PatternOrDefault is { } invoke) invoke.Invoke();
        else if (element.Patterns.SelectionItem.PatternOrDefault is { } selection) selection.Select();
        else element.Click(moveMouse: false);
    }

    private static string[] GeneratedImages(string dataRoot)
    {
        string generated = Path.Combine(dataRoot, "generated", "images");
        return Directory.Exists(generated) ? Directory.GetFiles(generated, "*.png") : [];
    }

    private static string[] ReadAttachmentPaths(string dataRoot)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(dataRoot, "parux.db"), Mode = SqliteOpenMode.ReadOnly
        }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT document_json FROM conversations WHERE id = $id";
        command.Parameters.AddWithValue("$id", SyntheticChatImageHistory.Id);
        using var document = JsonDocument.Parse(Assert.IsType<string>(command.ExecuteScalar()));
        return document.RootElement.GetProperty("Messages").EnumerateArray()
            .SelectMany(message => message.GetProperty("Attachments").EnumerateArray())
            .Select(attachment => attachment.GetProperty("LocalPath").GetString()!).ToArray();
    }
}
