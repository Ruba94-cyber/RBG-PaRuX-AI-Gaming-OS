using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ChatVideoReviewVisitTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_delayed_picker_or_source_observation_belongs_only_to_its_original_visit(bool retired)
    {
        object first = new(), current = first;
        using var visit = new ChatVideoReviewLifetime(() => ReferenceEquals(first, current));
        var pending = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
        object selected = new();
        int reads = 0;
        var result = visit.ReadIfCurrentAsync(() => { reads++; return pending.Task; });
        if (retired)
        {
            current = new(); visit.Retire(); current = first;
        }
        pending.SetResult(selected);
        Assert.Same(retired ? null : selected, await result);
        Assert.Equal(1, reads);
        if (retired)
            Assert.Null(await visit.ReadIfCurrentAsync<object>(() => { reads++; return Task.FromResult<object?>(selected); }));
        Assert.Equal(1, reads);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Retiring_before_or_after_player_adoption_releases_only_that_review_once(bool retireFirst)
    {
        bool visible = true;
        using var visit = new ChatVideoReviewLifetime(() => visible);
        int ownedReleases = 0, followingReleases = 0, detached = 0;
        visit.Detach = () => detached++;
        if (retireFirst) { visible = false; visit.Retire(); }
        visit.ReleaseOnRetire(() => ownedReleases++);
        if (!retireFirst) { visible = false; visit.Retire(); }
        visible = true; visit.Retire();
        using var following = new ChatVideoReviewLifetime(() => visible);
        following.ReleaseOnRetire(() => followingReleases++);
        Assert.False(visit.IsCurrent);
        Assert.True(following.IsCurrent);
        Assert.Equal(1, ownedReleases);
        Assert.Equal(0, followingReleases);
        visit.Dispose();
        Assert.Equal(1, detached);
    }

    [Fact]
    public void Real_picker_and_preview_share_the_same_scoped_lifetime_and_retire_the_player_without_a_position_tick()
    {
        const string relative = "src/PaRuX.App/Views/ChatView.VideoRange.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        InOrder(view, "session.ConversationRevision == revision && OwnsComposerVisit(owner, visit)",
            "RegisterPropertyChangedCallback(VisibilityProperty", "scope.Retire();",
            "session.ConversationChanged += scope.Retire;", "Unloaded += RetireOnUnload;",
            "gaming.StateChanged += RetireOnGaming;", "UnregisterPropertyChangedCallback(VisibilityProperty, visibility)");
        InOrder(view, "private async void PreviewLocalMp4_Click", "using var visit = CaptureVideoReviewVisit(owner);",
            "await visit.ReadIfCurrentAsync<StorageFile>", "await ShowChatVideoRangeAsync(owner, selected.Path, null, visit)");
        string open = view[view.IndexOf("private async Task ShowChatVideoRangeAsync(Conversation owner", StringComparison.Ordinal)..];
        InOrder(open, "using var checkedSource = new FileStream", "MatchesOpenStoryClipAsync(checkedSource,",
            "checkedSource.Position = 0;", "StorageFile? file = null;", "if (story is null)",
            "file = await visit.ReadIfCurrentAsync<StorageFile>", "if (file is null || !StillInChat()) return;",
            "using var storyStream = story is null ? null : checkedSource.AsRandomAccessStream();",
            "if (!OriginallySelected()) return;", "using var source = storyStream is null ? MediaSource.CreateFromStorageFile(file!)",
            "MediaSource.CreateFromStream(storyStream, \"video/mp4\")", "using var player = new MediaPlayer",
            "void RetirePreview()", "Release();", "dialog.Hide();", "visit.ReleaseOnRetire(RetirePreview);",
            "if (!OriginallySelected()) return;", "player.Source = source;", "if (!OriginallySelected()) return;",
            "choice = await dialog.ShowAsync();");
        Assert.Equal(1, open.Split("StorageFile.GetFileFromPathAsync(path)", StringSplitOptions.None).Length - 1);
        Assert.Contains("bool canExportSource = story is null", open);
        Assert.Contains("canExportSource && choice == ContentDialogResult.Primary && file is not null", open);
        Assert.Contains("canExportSource && choice == ContentDialogResult.Secondary && file is not null", open);
    }

    private static void InOrder(string view, params string[] pieces)
    {
        int position = 0;
        foreach (string piece in pieces)
        {
            int found = view.IndexOf(piece, position, StringComparison.Ordinal);
            Assert.True(found >= 0, $"Expected after offset {position}: {piece}");
            position = found + piece.Length;
        }
    }
}
