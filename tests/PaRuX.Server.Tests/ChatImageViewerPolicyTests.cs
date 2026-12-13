using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ChatImageViewerPolicyTests
{
    private sealed record ImageEntry(string Id, string Path);

    [Fact]
    public void Initial_image_is_exact_or_never_replaced_by_the_first_other_image()
    {
        ImageEntry first = new("first", "first.png");
        ImageEntry wanted = new("wanted", "wanted.png");
        int Find(ImageEntry[] images) => ChatImageViewerPolicy.FindInitial(images, wanted, x => x.Id, x => x.Path);
        Assert.Equal(1, Find([first, wanted]));
        Assert.Equal(-1, Find([first]));
        Assert.Equal(-1, Find([first, wanted with { Path = "different.png" }]));
        Assert.Equal(-1, Find([first, wanted, wanted with { }]));
    }

    [Theory]
    [InlineData(420, 480, 2, 2, 370, 200)]
    [InlineData(800, 720, 4, 3, 610, 440)]
    [InlineData(1400, 900, 4, 3, 680, 510)]
    public void Layout_prefers_fewer_columns_and_bounds_the_visible_picture_on_small_windows(
        double width, double height, int navigationColumns, int fileColumns, double panelHeight, double viewportHeight)
    {
        Assert.Equal((navigationColumns, fileColumns, panelHeight, viewportHeight),
            ChatImageViewerPolicy.Measure(width, height));
    }

    [Fact]
    public void Viewer_file_actions_are_tied_to_the_displayed_attachment_and_retire_with_the_view()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, "src", "PaRuX.App", "Views", "ChatView.xaml.cs"));
        int begin = view.IndexOf("private async Task ShowImageViewerAsync(", StringComparison.Ordinal);
        int end = view.IndexOf("private static Grid ArrangeImageViewerCommands(", begin, StringComparison.Ordinal);
        Assert.True(begin >= 0 && end > begin);
        string viewer = view[begin..end];
        Assert.Contains("fileSelection = new ChatImageViewerPolicy.FileSelection(cropOwner, current)", viewer);
        Assert.Contains("ReferenceEquals(fileSelection, selected) && selected.IsOwnedBy(ChatSession.Current.Conversation)", viewer);
        Assert.Contains("!viewerClosed && !viewerRetired && IsLoaded && ReferenceEquals(XamlRoot, root)", viewer);
        Assert.Contains("RetireViewerFileActions() => viewerRetired = true", viewer);
        Assert.Contains("ConversationChanged += RetireViewerFileActions", viewer);
        Assert.Contains("ConversationChanged -= RetireViewerFileActions", viewer);
        Assert.Contains("dialog.Closing += (_, _) => viewerClosed = true", viewer);
        Assert.Contains("Unloaded += RetireViewerOnUnload", viewer);
        Assert.Contains("RunViewerFileActionAsync(SaveMediaAsAsync)", viewer);
        Assert.Contains("RunViewerFileActionAsync(OpenMediaExternallyAsync)", viewer);
        Assert.Contains("RunViewerFileActionAsync(OpenMediaFolderAsync)", viewer);
    }
}
