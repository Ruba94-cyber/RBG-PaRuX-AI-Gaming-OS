using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ComicPanelEditorVisitTests
{
    [Fact]
    public void Actual_panel_button_binds_its_visible_story_visit_to_the_modal()
    {
        string source = ReadView("ChatView.xaml.cs");
        string editor = ReadView("ChatView.ComicPanelEditor.cs");
        Assert.Contains("await ShowComicPanelEditorAsync(message, editPanel)", source);
        Assert.Contains("var visit = _boundAttachmentVisit;", editor);
        Assert.Contains("var gaming = GamingManager.Current;", editor);
        Assert.Contains("session.ConversationRevision == revision && OwnsComposerVisit(owner, visit)", editor);
        Assert.Contains("trigger.XamlRoot == root", editor);
    }

    [Fact]
    public void Panel_dialog_retires_on_hide_detachment_and_gaming_before_allowing_any_save()
    {
        string editor = ReadView("ChatView.ComicPanelEditor.cs");
        Assert.Contains("if (Visibility != Visibility.Visible) Retire();", editor);
        Assert.Contains("if (trigger.Visibility != Visibility.Visible) Retire();", editor);
        Assert.Contains("trigger.Unloaded += OnUnloaded;", editor);
        Assert.Contains("gaming.StateChanged += RetireOnGaming;", editor);
        Assert.Contains("dialog.Content = null;", editor);
        Assert.Contains("dialog.Hide();", editor);
        Assert.Contains("if (!OwnsEditor() || (confirmedAsSwap && confirmedSwap is null)) args.Cancel = true;", editor);
        int owned = editor.IndexOf("result == ContentDialogResult.Primary && OwnsEditor()", StringComparison.Ordinal);
        int swap = editor.IndexOf("session.SavePreparedComicPanelImageSwap", StringComparison.Ordinal);
        int edit = editor.IndexOf("session.SavePreparedComicPanelAppend", StringComparison.Ordinal);
        Assert.True(owned >= 0 && swap > owned && edit > swap);
        Assert.Contains("trigger.UnregisterPropertyChangedCallback(VisibilityProperty, triggerCallback);", editor);
        Assert.Contains("gaming.StateChanged -= RetireOnGaming;", editor);
    }

    private static string ReadView(string name)
    {
        string relative = Path.Combine("src", "PaRuX.App", "Views", name);
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        return File.ReadAllText(Path.Combine(root.FullName, relative));
    }
}
