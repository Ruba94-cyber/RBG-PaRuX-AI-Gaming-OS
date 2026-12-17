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

    [Fact]
    public void Private_chat_hides_local_media_tools_and_refuses_both_system_pickers_before_open()
    {
        const string main = "src/PaRuX.App/Views/ChatView.xaml.cs";
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, main))) directory = directory.Parent;
        Assert.NotNull(directory);
        string view = File.ReadAllText(Path.Combine(directory.FullName, main));
        string xaml = File.ReadAllText(Path.Combine(directory.FullName, "src/PaRuX.App/Views/ChatView.xaml"));
        string mp4 = File.ReadAllText(Path.Combine(directory.FullName, "src/PaRuX.App/Views/ChatView.VideoRange.cs"));
        string glb = File.ReadAllText(Path.Combine(directory.FullName, "src/PaRuX.App/Views/ChatView.Glb.cs"));

        InOrder(view, "InitializeComponent();", "_composerOwner = ChatSession.Current.Conversation;",
            "RefreshLocalMediaTools(_composerOwner);");
        int changeStart = view.IndexOf("private void OnConversationChanged()", StringComparison.Ordinal);
        Assert.True(changeStart >= 0);
        int bindStart = view.IndexOf("private bool TryBindComposerEditor", StringComparison.Ordinal);
        Assert.True(bindStart > changeStart);
        string change = view[changeStart..bindStart];
        InOrder(change, "!ReferenceEquals(visit, Volatile.Read(ref _observedAttachmentVisit))",
            "!ReferenceEquals(visit.Owner, current)) return;",
            "bool changedVisit = !ReferenceEquals(_boundAttachmentVisit, visit);",
            "if (changedVisit && !TryBindComposerEditor(current, visit)) return;",
            "RefreshLocalMediaTools(current);");
        int bindEnd = view.IndexOf("private bool OwnsComposerVisit", bindStart, StringComparison.Ordinal);
        Assert.True(bindEnd > bindStart);
        string binding = view[bindStart..bindEnd];
        InOrder(binding, "if (InputBox is null || !StillObserved()) return false;",
            "if (!StillObserved()) return false;", "InputBox.ClearUndoRedoHistory();",
            "if (!StillObserved()) return false;", "_composerOwner = current;",
            "_boundAttachmentVisit = visit;", "return true;",
            "bool StillObserved() => ReferenceEquals(visit.Owner, current)",
            "ReferenceEquals(Volatile.Read(ref _observedAttachmentVisit), visit)",
            "ReferenceEquals(ChatSession.Current.Conversation, current);");
        InOrder(view, "private void RefreshLocalMediaTools", "owner.IsIncognito ? Visibility.Collapsed : Visibility.Visible",
            "InspectLocalGlbButton.Visibility = visibility;", "ReviewLocalMp4Button.Visibility = visibility;");
        foreach (var (id, automation) in new[] { ("InspectLocalGlbButton", "Chat_InspectGlb_Button"),
            ("ReviewLocalMp4Button", "Chat_InspectMp4_Button") })
        {
            int afterName = xaml.IndexOf("x:Name=\"" + id + "\"", StringComparison.Ordinal);
            Assert.True(afterName >= 0);
            string declaration = xaml[afterName..xaml.IndexOf(">", afterName, StringComparison.Ordinal)];
            InOrder(declaration, "Visibility=\"Collapsed\"", "AutomationProperties.AutomationId=\"" + automation + "\"");
        }
        InOrder(mp4, "private ChatVideoReviewLifetime? CaptureVideoReviewVisit",
            "if (owner.IsIncognito || XamlRoot is not { } root) return null;", "bool OwnsView() => !owner.IsIncognito",
            "return scope;", "private async void PreviewLocalMp4_Click", "using var visit = CaptureVideoReviewVisit(owner);",
            "if (visit is null || !visit.IsCurrent) return;", "new Windows.Storage.Pickers.FileOpenPicker()");
        InOrder(glb, "Conversation owner = session.Conversation;", "if (owner.IsIncognito) return;",
            "bool StillHere() => IsLoaded", "!owner.IsIncognito", "!ct.IsCancellationRequested",
            "ReferenceEquals(owner, session.Conversation)", "session.ConversationChanged += Invalidate;",
            "if (!StillHere()) return;", "new Windows.Storage.Pickers.FileOpenPicker()",
            "await picker.PickSingleFileAsync();", "if (selected == null || !StillHere()) return;");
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
