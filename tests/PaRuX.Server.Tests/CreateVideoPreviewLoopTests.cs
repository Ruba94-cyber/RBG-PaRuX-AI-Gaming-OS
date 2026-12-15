using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CreateVideoPreviewLoopTests
{
    [Fact]
    public void Loop_is_a_contextual_preview_control_and_never_starts_playback()
    {
        string result = Source(".Result.cs");
        Assert.Contains("Create_Result_LoopVideo_Button", result);
        Assert.Contains("_resultVideoLoopButton.Click += (_, _) => ToggleInlineVideoLoop()", result);
        string toggle = Between(result, "private void ToggleInlineVideoLoop()", "private void ReleaseInlineVideoPreview()");
        Assert.Contains("OwnsVideoPreviewVisit(visit, resultVersion)", toggle);
        Assert.Contains("ReferenceEquals(_resultVideo.Source, source)", toggle);
        Assert.Contains("ReferenceEquals(_resultVideo.MediaPlayer, player)", toggle);
        Assert.Contains("player.IsLoopingEnabled = next", toggle);
        Assert.DoesNotContain(".Play(", toggle);
        Assert.DoesNotContain("MediaSource.Create", toggle);
    }

    [Fact]
    public void A_replacement_or_retired_preview_does_not_inherit_the_loop()
    {
        string result = Source(".Result.cs");
        string open = Between(result, "private void OpenInlineVideoPreview()", "private bool OwnsVideoPreviewVisit");
        string release = Between(result, "private void ReleaseInlineVideoPreview()", "private void OnCreateGamingStateChanged");
        Assert.Contains("unchecked(_resultVideoVisit + 1)", open);
        Assert.Contains("player.IsLoopingEnabled = false;", open);
        Assert.Contains("long retiringVisit = ++_resultVideoVisit;", release);
        Assert.Contains("player.IsLoopingEnabled = false;", release);
        Assert.Contains("source?.Dispose();", release);
        Assert.Contains("_resultVideoLoopButton.Visibility = Visibility.Collapsed;", release);
        Assert.Contains("ReleaseInlineVideoPreview();", Between(Source(".cs"), "private void OnCreateWorkspaceVisibilityChanged()", "private void ObserveModelInventory()"));
        Assert.Contains("ReleaseInlineVideoPreview();", Between(result, "private void OnCreateGamingStateChanged", "private void LaunchResult"));
    }

    [Fact]
    public void The_new_preview_path_refuses_nonlocal_and_deferred_files_before_source_creation()
    {
        string result = Source(".Result.cs");
        string admit = Between(result, "private static bool TryAdmitLocalMediaResult", "private void ReleaseInlineAudioPreview");
        Assert.Contains("!fileUri.IsFile || fileUri.IsUnc", admit);
        Assert.Contains("new DriveInfo(drive).DriveType", admit);
        Assert.Contains("InspectDirectoryChain(parent)", admit);
        Assert.Contains("CorporatePackagePathObservation.UnavailableLocalPath", admit);
        Assert.Contains("new FileInfo(full).Length <= 0", admit);
        string open = Between(result, "private void OpenInlineVideoPreview()", "private bool OwnsVideoPreviewVisit");
        Assert.True(open.IndexOf("!TryAdmitLocalMediaResult(path, IsVideoFile", StringComparison.Ordinal) >= 0);
        Assert.True(open.IndexOf("!TryAdmitLocalMediaResult(path, IsVideoFile", StringComparison.Ordinal)
            < open.IndexOf("MediaSource.CreateFromUri(uri!)", StringComparison.Ordinal));
    }

    private static string Between(string file, string left, string right)
    {
        int start = file.IndexOf(left, StringComparison.Ordinal);
        Assert.True(start >= 0, $"Expected source anchor: {left}");
        int end = file.IndexOf(right, start, StringComparison.Ordinal);
        Assert.True(end > start, $"Expected source anchor after {left}: {right}");
        return file[start..end];
    }

    private static string Source(string suffix)
    {
        string relative = Path.Combine("src", "PaRuX.App", "Views", "CreateWorkspaceView" + suffix);
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        return File.ReadAllText(Path.Combine(root.FullName, relative));
    }
}
