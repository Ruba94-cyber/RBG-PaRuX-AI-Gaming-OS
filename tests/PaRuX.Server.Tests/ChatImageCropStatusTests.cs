using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ChatImageCropStatusTests
{
    [Fact]
    public void Settled_selection_has_a_polite_live_status_separate_from_persistent_copy_guidance()
    {
        string view = ReadView();
        int guidance = view.IndexOf("content.Children.Add(info);", StringComparison.Ordinal);
        int status = view.IndexOf("content.Children.Add(selectionStatus);", StringComparison.Ordinal);
        Assert.True(guidance >= 0 && status > guidance);
        Assert.Contains("Chat_ImageCrop_SelectionStatus", view[guidance..status]);
        Assert.Contains("AutomationProperties.SetLiveSetting(selectionStatus, AutomationLiveSetting.Polite)", view[guidance..status]);
        Assert.DoesNotContain("info.Text =", view);
        string update = view.Split("void RefreshSelectionStatus(", StringSplitOptions.None)[1];
        Assert.Contains("bool OwnsStatus() => (!pointerId.HasValue || outlineTooComplex) && CanEditSelection();", update);
        int noDuplicate = update.IndexOf("if (selectionStatus.Text == message) return;", StringComparison.Ordinal);
        int setText = update.IndexOf("selectionStatus.Text = message;", StringComparison.Ordinal);
        int notify = update.IndexOf("peer?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);", StringComparison.Ordinal);
        Assert.True(noDuplicate >= 0 && setText > noDuplicate && notify > setText);
        Assert.Contains("!selectionStatus.IsLoaded || !OwnsStatus()", update[setText..notify]);
        Assert.Contains("if (OwnsStatus() && selectionStatus.Text == message)", update[setText..notify]);
    }

    [Fact]
    public void A_lasso_limit_warning_survives_release_and_does_not_repeat_during_the_drag()
    {
        string view = ReadView();
        int trace = view.IndexOf("void TraceLasso(Point pointer)", StringComparison.Ordinal);
        int append = view.IndexOf("void AppendLassoPreviewPoint(", trace, StringComparison.Ordinal);
        string lasso = view[trace..append];
        int alreadyExceeded = lasso.IndexOf("if (overflow) return;", StringComparison.Ordinal);
        int setOverflow = lasso.IndexOf("overflow = true;", StringComparison.Ordinal);
        int notice = lasso.IndexOf("RefreshSelectionStatus(null, useLasso: true, useOval: false, outlineTooComplex: true);",
            StringComparison.Ordinal);
        Assert.True(alreadyExceeded >= 0 && setOverflow > alreadyExceeded && notice > setOverflow);
        int release = view.IndexOf("canvas.PointerReleased +=", StringComparison.Ordinal);
        int cancel = view.IndexOf("canvas.PointerCanceled +=", release, StringComparison.Ordinal);
        string settle = view[release..cancel];
        int snapshot = settle.IndexOf("bool outlineTooComplex = overflow;", StringComparison.Ordinal);
        int clear = settle.IndexOf("ClearLasso();", snapshot, StringComparison.Ordinal);
        int select = settle.IndexOf("Select(null, outlineTooComplex);", StringComparison.Ordinal);
        Assert.True(snapshot >= 0 && clear > snapshot && select > clear);
    }

    private static string ReadView()
    {
        const string relative = "src/PaRuX.App/Views/ChatView.ImageCrop.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        return File.ReadAllText(Path.Combine(root.FullName, relative));
    }
}
