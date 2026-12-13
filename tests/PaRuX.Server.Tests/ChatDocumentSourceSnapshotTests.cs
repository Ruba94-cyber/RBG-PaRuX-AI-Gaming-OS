using System;
using System.IO;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ChatDocumentSourceSnapshotTests
{
    [Fact]
    public void Only_the_live_successful_folder_read_can_prune_or_publish_sources()
    {
        string part = Method("private async Task LoadDocumentSourcesAsync()", "private void RenderDocumentSourcePage()");
        InOrder(part, "_documentsSourceSnapshotCurrent = false;", "RenderDocumentSourcePage();",
            "Loading local folders", "generation == _documentsSourceLoadGeneration && DocumentsFlyoutOwnsConversation()",
            "ListSourcesAsync(", "catch (Exception)", "if (!OwnsSourceRead()) return;",
            "Could not verify the local folder list", "return;", "if (!OwnsSourceRead()) return;",
            "_documentsSourceSnapshotCurrent = true;", "ChatDocumentScopeState.SetKnownSources(",
            "ChatDocumentScopeState.Prune(");
        Assert.DoesNotContain("SetEnabled(", part, StringComparison.Ordinal);
    }

    [Fact]
    public void Stale_filter_and_page_renders_cannot_recreate_editable_folders_or_override_status()
    {
        string part = Method("private void RenderDocumentSourcePage()", "private void InvalidateDocumentsReadiness");
        InOrder(part, "++_documentsSourceRenderGeneration", "_documentsSources.Children.Clear()",
            "if (!CanEditDocumentSources())", "_documentsPreviousPage.IsEnabled = false",
            "_documentsNextPage.IsEnabled = false", "_documentsSourcePageLabel.Text = string.Empty;",
            "return;", "DocumentSourcePicker.Filter(", "renderGeneration == _documentsSourceRenderGeneration",
            "&& CanEditDocumentSources()", "box.Checked", "if (!OwnsRenderedRows()) return;", "SetSource(id, true)",
            "box.Unchecked", "if (!OwnsRenderedRows()) return;", "SetSource(id, false)");
        Assert.Contains("if (_documentsNote == null || !CanEditDocumentSources()) return;",
            Method("private void UpdateDocumentScopeSummary()", "    }\n}"), StringComparison.Ordinal);
    }

    [Fact]
    public void Unverified_scope_can_be_turned_off_but_not_implicitly_enabled()
    {
        InOrder(Method("private void EnsureDocumentsFlyoutContent", "private Button SkillButton"),
            "if (!DocumentsFlyoutOwnsConversation()) return;",
            "if (_documentsSwitch.IsOn && !ChatDocumentScopeState.Enabled && !CanEditDocumentSources())",
            "_documentsSwitch.IsOn = false;", "return;", "ChatDocumentScopeState.SetEnabled(_documentsSwitch.IsOn);");
        InOrder(Method("private Button SkillButton", "internal void DismissOpenFlyouts"),
            "if (!CanEditDocumentSources() || _documentsScopeRevoked) return;",
            "!string.IsNullOrWhiteSpace(InputBox.Text)", "ChatDocumentScopeState.SetEnabled(true)");
        InOrder(Method("private void InitDocumentsButton()", "private void EnsureDocumentsFlyoutContent"),
            "flyout.Closed", "_documentsFlyoutOwner = null;", "++_documentsSourceLoadGeneration",
            "_documentsSourceSnapshotCurrent = false;", "RenderDocumentSourcePage();");
    }

    private static void InOrder(string content, params string[] snippets)
    {
        int position = 0;
        foreach (string snippet in snippets)
        {
            int found = content.IndexOf(snippet, position, StringComparison.Ordinal);
            Assert.True(found >= 0, "Missing or out of order: " + snippet);
            position = found + snippet.Length;
        }
    }

    private static string Method(string start, string next)
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        string code = File.ReadAllText(Path.Combine(root!.FullName, "src", "PaRuX.App", "Views", "ChatView.Documents.cs"))
            .Replace("\r\n", "\n", StringComparison.Ordinal);
        int startIndex = code.IndexOf(start, StringComparison.Ordinal);
        Assert.True(startIndex >= 0);
        int nextIndex = code.IndexOf(next, startIndex + start.Length, StringComparison.Ordinal);
        Assert.True(nextIndex > startIndex);
        return code[startIndex..nextIndex];
    }
}
