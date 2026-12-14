using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CreateAudioResultPreviewTests
{
    [Fact]
    public void The_result_keeps_separate_open_but_waits_for_explicit_inline_audio_preview()
    {
        const string relative = "src/PaRuX.App/Views/CreateWorkspaceView.Result.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string result = File.ReadAllText(Path.Combine(root.FullName, relative));
        string lifecycle = File.ReadAllText(Path.Combine(root.FullName, "src/PaRuX.App/Views/CreateWorkspaceView.cs"));
        string show = result.Split("private void ShowResult(string path)", StringSplitOptions.None)[1]
            .Split("private void OpenInlineAudioPreview()", StringSplitOptions.None)[0];
        string open = result.Split("private void OpenInlineAudioPreview()", StringSplitOptions.None)[1]
            .Split("private static bool TryAdmitLocalAudioResult", StringSplitOptions.None)[0];

        Assert.Contains("Create_Result_PreviewAudio_Button", result);
        Assert.Contains("_resultAudioPreviewButton.Click += (_, _) => OpenInlineAudioPreview();", result);
        Assert.Contains("LaunchResult(false)", result);
        Assert.Contains("LaunchResult(true)", result);
        Assert.DoesNotContain("MediaSource.CreateFromUri", show);
        Assert.Contains("ReleaseInlineAudioPreview();", show);
        Assert.Contains("visit == _resultAudioVisit", open);
        Assert.Contains("string.Equals(path, _resultPath, StringComparison.Ordinal)", open);
        Assert.Contains("if (!IsCurrent()) { source.Dispose(); return; }", open);
        Assert.Contains("if (!IsCurrent()) { RetireAttempt(); return; }", open);
        Assert.Contains("ReferenceEquals(attemptedSource, _ownedResultAudioSource)", open);
        Assert.Contains("CorporatePackagePathObservation.InspectDirectoryChain(parent)", result);
        Assert.Contains("FileAttributes.Directory | CorporatePackagePathObservation.UnavailableLocalPath", result);
        Assert.DoesNotContain(".Play()", open);
        Assert.Contains("source?.Dispose();", result);
        Assert.Contains("ReleaseInlineAudioPreview();", lifecycle.Split("Unloaded += ", StringSplitOptions.None)[1]
            .Split("public void OnShown()", StringSplitOptions.None)[0]);
        Assert.Contains("ReleaseInlineAudioPreview();", lifecycle.Split("private void OnCreateWorkspaceVisibilityChanged()", StringSplitOptions.None)[1]);
        Assert.Contains("ReleaseInlineAudioPreview();", result.Split("private void OnCreateGamingStateChanged", StringSplitOptions.None)[1]
            .Split("private void LaunchResult", StringSplitOptions.None)[0]);
    }
}
