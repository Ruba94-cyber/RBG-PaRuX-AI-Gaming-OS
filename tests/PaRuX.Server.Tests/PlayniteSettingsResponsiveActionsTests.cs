using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class PlayniteSettingsResponsiveActionsTests
{
    [Theory]
    [InlineData(240, false)]
    [InlineData(360, false)]
    [InlineData(1000, true)]
    public void The_streaming_action_labels_share_a_row_only_when_both_fit(int width, bool inline)
    {
        Assert.Equal(inline, MediaGalleryActionLayout.FitsSingleRow(width, [387, 467]));
    }

    [Fact]
    public void Playnite_locate_and_streaming_recovery_keep_existing_ids_order_and_actions()
    {
        const string relative = "src/PaRuX.App/Views/SettingsView.Playnite.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        string locate = Between("_plPath = new TextBox", "_plInstallConfirm = new Button");
        Assert.DoesNotContain("MinWidth", locate);
        Assert.DoesNotContain("Orientation.Horizontal", locate);
        Ordered(locate, "PlayniteIdPrefix + \"_LocatePath_TextBox\"", "AutomationProperties.SetName(_plPath,",
            "PlayniteIdPrefix + \"_Locate_Button\"", "await LocatePlayniteAsync();", "locateRow.Children.Add(_plPath);",
            "locateRow.Children.Add(locate);");
        string streaming = Between("var streamStart = PlayniteSettingsAction", "StackPanel? reviewedRows = _plRows;");
        Ordered(streaming, "PlayniteIdPrefix + \"_StreamingStart_Button\"", "await StreamingActionAsync(start: true);",
            "PlayniteIdPrefix + \"_StreamingStop_Button\"", "await StreamingActionAsync(start: false);",
            "var extras = new MediaOutputActionPanel();", "extras.Children.Add(streamStart);", "extras.Children.Add(streamStop);",
            "AddStreamingChoiceControls(card);");
        string label = Between("private static Button PlayniteSettingsAction", "private StackPanel BuildPlayniteSection");
        Assert.Contains("TextWrapping = TextWrapping.Wrap", label);
        Assert.Contains("AutomationProperties.SetName(button, label);", label);
        Assert.DoesNotContain(".Focus(", locate + streaming + label);

        string Between(string first, string last)
        {
            int begin = view.IndexOf(first, StringComparison.Ordinal);
            Assert.True(begin >= 0, first);
            int end = view.IndexOf(last, begin, StringComparison.Ordinal);
            Assert.True(end > begin, last);
            return view[begin..end];
        }
    }

    private static void Ordered(string text, params string[] markers)
    {
        int position = 0;
        foreach (string marker in markers)
        {
            int index = text.IndexOf(marker, position, StringComparison.Ordinal);
            Assert.True(index >= position, marker);
            position = index + marker.Length;
        }
    }
}
