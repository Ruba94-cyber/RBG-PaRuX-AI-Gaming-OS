using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CommandPaletteFilterTests
{
    private static readonly (string Title, string Keywords)[] Items =
    {
        ("Go to Chat", "conversation talk"),
        ("Go to Model Hub", "models download"),
        ("Go to Settings", "preferences language theme"),
        ("New chat", "start conversation"),
        ("Open Playnite Console (Fullscreen)", "console tv controller"),
    };

    private static string[] Run(string query) =>
        CommandPaletteFilter.Filter(Items, query, i => i.Title, i => i.Keywords).Select(i => i.Title).ToArray();

    [Fact]
    public void An_empty_query_lists_everything_in_the_given_order() => Assert.Equal(5, Run("").Length);

    [Fact]
    public void Every_typed_word_must_start_a_word_and_title_hits_come_before_keyword_hits()
    {
        Assert.Equal(new[] { "Go to Model Hub" }, Run("mod hub"));
        string[] conversation = Run("conv");
        Assert.Equal(2, conversation.Length); // both match only through a keyword
        Assert.Equal(new[] { "Go to Settings" }, Run("lang"));
        Assert.Empty(Run("zzz"));
    }

    [Fact]
    public void A_title_word_outranks_a_keyword_only_match()
    {
        string[] chat = Run("chat");
        Assert.Equal("Go to Chat", chat[0]);
        Assert.Equal("New chat", chat[1]);
    }

    [Fact]
    public void Matching_is_case_insensitive_and_ignores_punctuation_in_titles() =>
        Assert.Contains("Open Playnite Console (Fullscreen)", Run("FULLSCREEN"));

    [Fact]
    public void Search_arrow_navigation_reveals_its_selection_without_moving_focus_or_invoking_it()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, "src", "PaRuX.App", "MainWindow.CommandPalette.cs"));
        int start = view.IndexOf("search.KeyDown +=", StringComparison.Ordinal);
        Assert.True(start >= 0);
        int enter = view.IndexOf("else if (e.Key == VirtualKey.Enter", start, StringComparison.Ordinal);
        Assert.True(enter > start);
        string arrows = view[start..enter];
        int select = arrows.IndexOf("list.SelectedIndex = next;", StringComparison.Ordinal);
        Assert.True(select >= 0);
        Assert.True(arrows.IndexOf("list.ScrollIntoView(item);", StringComparison.Ordinal) > select);
        Assert.Contains("if (next != previous)", arrows, StringComparison.Ordinal);
        Assert.DoesNotContain(".Focus(", arrows, StringComparison.Ordinal);
        Assert.DoesNotContain("Run(", arrows, StringComparison.Ordinal);
    }

    [Fact]
    public void Search_leaves_modified_or_unavailable_keys_to_the_text_box()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, "src", "PaRuX.App", "MainWindow.CommandPalette.cs"));
        int begin = view.IndexOf("search.KeyDown +=", StringComparison.Ordinal);
        int click = view.IndexOf("list.ItemClick +=", begin, StringComparison.Ordinal);
        Assert.True(click > begin && begin >= 0);
        string handler = view[begin..click];
        int arrows = handler.IndexOf("list.SelectedIndex = next;", StringComparison.Ordinal);
        foreach (string key in new[] { "Control", "Shift", "Menu", "LeftWindows", "RightWindows" })
            Assert.InRange(handler.IndexOf("IsDown(VirtualKey." + key + ")", StringComparison.Ordinal), 0, arrows - 1);
        Assert.InRange(handler.IndexOf("e.Handled ||", StringComparison.Ordinal), 0, arrows - 1);
        // 9fa07260f: keys only choose; the action runs once, after the dialog, if the shell scope is still current.
        Assert.DoesNotContain("Run(", handler, StringComparison.Ordinal);
        Assert.Contains("if (command is null || chosen is not null || !IsCurrent()) return false;", view[..begin], StringComparison.Ordinal);
        Assert.Matches(@"if \(chosen is not null && IsCurrent\(\) && IsPaletteShellAvailable\(root\)\)\s*chosen\.Run\(\);", view[click..]);
        int run = handler.IndexOf("Select(command)", StringComparison.Ordinal);
        Assert.True(run > arrows);
        Assert.InRange(handler.IndexOf("!e.KeyStatus.WasKeyDown", StringComparison.Ordinal), arrows, run - 1);
        Assert.InRange(handler.IndexOf("list.SelectedItem is ListViewItem { Tag: PaletteCommand command }",
            StringComparison.Ordinal), arrows, run - 1);
        Assert.Matches(@"list\.ItemClick \+= \(_, e\) =>\s*\{\s*if \(e\.ClickedItem is ListViewItem item && list\.Items\.Contains\(item\)\)\s*Select\(item\.Tag as PaletteCommand\);", view);
    }
}
