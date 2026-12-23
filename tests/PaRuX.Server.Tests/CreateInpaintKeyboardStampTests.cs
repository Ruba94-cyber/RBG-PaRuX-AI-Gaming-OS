using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CreateInpaintKeyboardStampTests
{
    [Fact]
    public void Reviewed_pixel_stamp_uses_existing_mask_scope_and_history_without_job_dispatch()
    {
        string view = Source(".Inpaint.cs");
        string build = Method(view, "private void RefreshInpaintStampControls()", "private void ApplyInpaintStamp(");
        Assert.Contains("OwnsInpaintSnapshot(snapshot, visit)", build);
        Assert.Contains("apply.Click += (_, _) => ApplyInpaintStamp(scope, x.Text, y.Text, status);", build);
        Assert.Contains("AutomationProperties.SetName(x, (string)x.Header);", build);
        Assert.Contains("AutomationProperties.SetName(y, (string)y.Header);", build);
        string apply = Method(view, "private void ApplyInpaintStamp(", "private bool CanChangeInpaintMask()");
        InOrder(apply, "if (!OwnsStamp()) return;", "TryInpaintPixel(x, scope.Snapshot.Width, out int pixelX)",
            "TryInpaintPixel(y, scope.Snapshot.Height, out int pixelY)", "!double.IsFinite(brush) || brush is < 1 or > 100",
            "bool erase = _inpaintEraseTool.IsChecked == true;", "if (!OwnsStamp()) return;",
            "(pixelX + 0.5) * scope.Mask.Width / scope.Snapshot.Width",
            "(pixelY + 0.5) * scope.Mask.Height / scope.Snapshot.Height", "ChangeInpaintMask(mask =>",
            "if (!ReferenceEquals(mask, scope.Mask)) return;", "mask.Stamp(maskX, maskY, mask.RadiusFor(brush), erase);",
            "bool OwnsStamp() => ReferenceEquals(_inpaintStampScope, scope)", "OwnsInpaintSnapshot(scope.Snapshot, scope.Visit)",
            "ReferenceEquals(_inpaintMask, scope.Mask)", "ReferenceEquals(_inpaintSourceImage.Source, scope.Image)");
        Assert.DoesNotContain("BeginOperation", apply);
        Assert.DoesNotContain("MediaJob", apply);
    }

    [Fact]
    public void Existing_editor_lifecycle_retires_or_refreshes_exact_stamp_controls()
    {
        string view = Source(".Inpaint.cs");
        InOrder(Method(view, "private async Task SelectEditSourceAsync(", "private void OnInpaintPointerPressed("),
            "++_editSelection;", "_inpaintReviewedSource = null;", "RetireInpaintStampControls();",
            "await VideoStartImageUpload.ReadPickedFileAsync", "_inpaintReviewedSource = reviewed;", "RefreshInpaintStampControls();");
        InOrder(Method(view, "private void ApplyInpaintModeVisibility()", "private long _editVisit;"),
            "if (!InpaintMode)", "FinishInpaintStroke();", "RefreshInpaintStampControls();");
        Assert.Contains("_createLoaded = false;\n                RetireImageDraft();\n                RetireInpaintStampControls();", Source(".cs"));
        Assert.Contains("_selectedMode = selected;\n            RefreshInpaintStampControls();", Source(".Tabs.cs"));
        InOrder(Method(Source(".Result.cs"), "private void OnCreateGamingStateChanged(", "private void LaunchResult("),
            "RefreshInpaintStampControls();", "RetireInpaintStampControls();", "++_editVisit;");
    }

    private static string Source(string suffix)
    {
        string file = "src/PaRuX.App/Views/CreateWorkspaceView" + suffix;
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, file))) root = root.Parent;
        Assert.NotNull(root);
        return File.ReadAllText(Path.Combine(root!.FullName, file)).Replace("\r\n", "\n", StringComparison.Ordinal);
    }

    private static string Method(string source, string start, string end)
    {
        int begin = source.IndexOf(start, StringComparison.Ordinal);
        Assert.True(begin >= 0);
        int finish = source.IndexOf(end, begin + start.Length, StringComparison.Ordinal);
        Assert.True(finish > begin);
        return source[begin..finish];
    }

    private static void InOrder(string body, params string[] pieces)
    {
        int offset = 0;
        foreach (string piece in pieces)
        {
            int found = body.IndexOf(piece, offset, StringComparison.Ordinal);
            Assert.True(found >= 0, "Missing ordered source: " + piece);
            offset = found + piece.Length;
        }
    }
}
