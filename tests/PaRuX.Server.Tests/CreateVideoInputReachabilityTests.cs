using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CreateVideoInputReachabilityTests
{
    [Fact]
    public void Only_video_input_groups_use_the_existing_order_preserving_wrap_panel()
    {
        string page = ReadPage();
        string video = Between(page, "private UIElement BuildVideoPanel()", "private static Button VideoStartImageAction");
        foreach (string name in new[] { "row", "videoAdvanced", "startRow" })
            Assert.Contains($"var {name} = new WrapRowPanel {{ ColumnSpacing = 8, RowSpacing = 8 }}", video);
        InOrder(video, "row.Children.Add(Labeled(\"Width\", _videoWidth",
            "row.Children.Add(Labeled(\"Height\", _videoHeight", "row.Children.Add(Labeled(\"Seconds\", _videoDuration");
        InOrder(video, "videoAdvanced.Children.Add(Labeled(\"FPS\", _videoFps",
            "videoAdvanced.Children.Add(Labeled(\"Steps\", _videoSteps");
        InOrder(video, "startRow.Children.Add(chooseStart);", "startRow.Children.Add(clearStart);");
        Assert.Contains("Create_Video_Width_Box", video);
        Assert.Contains("Create_Video_Height_Box", video);
        Assert.Contains("await SetVideoStartImageAsync(picked);", video);
        Assert.Contains("await SetVideoStartImageAsync(null);", video);
        Assert.Contains("++_videoStartPickerRequest;", video);
        string image = Between(page, "private UIElement BuildImagePanel()", "private UIElement BuildVideoPanel()");
        Assert.Contains("var dimensions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 }", image);
    }

    [Fact]
    public void Localized_start_image_actions_wrap_without_losing_their_accessible_names()
    {
        string page = ReadPage();
        Assert.Contains("VideoStartImageAction(T(\"Choose start image…\", \"Scegli l'immagine iniziale…\"))", page);
        Assert.Contains("VideoStartImageAction(T(\"Clear start image\", \"Cancella l'immagine iniziale\"))", page);
        int start = page.IndexOf("private static Button VideoStartImageAction", StringComparison.Ordinal);
        Assert.True(start >= 0);
        string factory = page[start..page.IndexOf("return action;", start, StringComparison.Ordinal)];
        Assert.Contains("Text = caption, TextWrapping = TextWrapping.Wrap", factory);
        Assert.Contains("AutomationProperties.SetName(action, caption)", factory);
    }

    private static string ReadPage()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        const string path = "src/PaRuX.App/Views/CreateWorkspaceView.cs";
        while (root is not null && !File.Exists(Path.Combine(root.FullName, path))) root = root.Parent;
        Assert.NotNull(root);
        return File.ReadAllText(Path.Combine(root.FullName, path));
    }

    private static string Between(string source, string start, string end)
    {
        int begin = source.IndexOf(start, StringComparison.Ordinal);
        Assert.True(begin >= 0);
        int stop = source.IndexOf(end, begin + start.Length, StringComparison.Ordinal);
        Assert.True(stop > begin);
        return source[begin..stop];
    }

    private static void InOrder(string content, params string[] expected)
    {
        int offset = 0;
        foreach (string text in expected)
        {
            int found = content.IndexOf(text, offset, StringComparison.Ordinal);
            Assert.True(found >= offset, text);
            offset = found + text.Length;
        }
    }
}
