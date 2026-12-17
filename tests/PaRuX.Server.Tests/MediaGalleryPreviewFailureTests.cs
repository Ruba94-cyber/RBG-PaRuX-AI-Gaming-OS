using Xunit;

namespace PaRuX.Server.Tests;

public sealed class MediaGalleryPreviewFailureTests
{
    [Fact]
    public void Details_image_admits_only_the_current_decoder_and_unregisters_before_release()
    {
        string method = DetailsMethod();
        InOrder(method, "previewImage = null;", "previous.ImageFailed -= imageFailed;", "previous.Source = null;");
        InOrder(method, "previewImage = imagePreview;", "!ReferenceEquals(previewImage, imagePreview)",
            "imagePreview.ImageFailed += imageFailed;", "imagePreview.Source = bitmap;", "bitmap.UriSource =");
    }

    [Fact]
    public void Details_video_reports_only_the_current_queued_failure_and_releases_owned_player()
    {
        string method = DetailsMethod();
        InOrder(method, "Interlocked.Exchange(ref videoPlayer, null)", "previous.MediaFailed -= videoFailed;",
            "previous.Pause();", "previous.Source = null;", "previous.Dispose();");
        InOrder(method, "videoFailed = (_, _) => DispatcherQueue.TryEnqueue", "!ReferenceEquals(videoPlayer, player)",
            "ReleaseVideoPreview();", "This video could not be decoded locally.", "player.MediaFailed += videoFailed;",
            "StopVideoForGaming();", "player.Source = Windows.Media.Core.MediaSource.CreateFromUri");
        Assert.Contains("AutoPlay = false", method);
    }

    [Fact]
    public void Details_recheck_and_close_retire_both_previews_and_gaming_retires_only_its_observed_player()
    {
        string method = DetailsMethod();
        InOrder(method, "void RenderPreview()", "!OwnsPreviewVisit()", "ReleaseImagePreview();",
            "ReleaseVideoPreview();", "MediaGalleryOutputRecovery.Inspect(item)", "MediaGalleryPreviewPolicy.KindFor(item)");
        InOrder(method, "void StopVideoForGaming()", "ReleaseVideoPreview();", "Gaming stopped video preview.");
        InOrder(method, "EventHandler onGamingChange", "Volatile.Read(ref videoPlayer)", "DispatcherQueue.TryEnqueue",
            "!ReferenceEquals(videoPlayer, player)", "StopVideoForGaming();");
        InOrder(method, "closed = true;", "GamingManager.Current.StateChanged -= onGamingChange;", "UnregisterPropertyChangedCallback", "framework.Unloaded -= OnOriginUnloaded;", "ReleaseImagePreview();",
            "ReleaseVideoPreview();", "previewHost.Children.Clear();");
    }

    [Fact]
    public void Details_watches_its_original_bounded_ancestors_and_retires_stickily_on_hide_or_unload()
    {
        string method = DetailsMethod();
        InOrder(method, "maximumPreviewAncestors = 64", "VisualTreeHelper.GetParent(node)",
            "ancestry.Count == maximumPreviewAncestors", "Visibility: not Visibility.Visible", "ancestry.Add(node)");
        InOrder(method, "bool OwnsPreviewVisit()", "if (closed || !IsLoaded", "ReferenceEquals(XamlRoot, originRoot)",
            "foreach (DependencyObject expected in ancestry)", "ReferenceEquals(node, expected)");
        InOrder(method, "void RetirePreview()", "closed = true;", "ReleaseImagePreview();", "ReleaseVideoPreview();",
            "dialog.Content = null;", "dialog.Hide();");
        InOrder(method, "void OnOriginUnloaded", "=> RetirePreview();", "RegisterPropertyChangedCallback(UIElement.VisibilityProperty",
            "Visibility: not Visibility.Visible }) RetirePreview();", "framework.Unloaded += OnOriginUnloaded;",
            "if (!OwnsPreviewVisit())", "RenderPreview();", "if (OwnsPreviewVisit()) await dialog.ShowAsync();");
    }

    [Fact]
    public void Details_admit_only_the_exact_visible_card_and_retire_on_page_rebuild()
    {
        string method = DetailsMethod();
        InOrder(method, "pageRevision != _pageRenderRevision", "OwnsGalleryControl(origin, originRoot)",
            "maximumPreviewAncestors = 64", "DependencyObject? node = origin;", "ancestry.Add(node)");
        InOrder(method, "bool OwnsPreviewVisit()", "if (closed || !IsLoaded", "pageRevision != _pageRenderRevision",
            "!origin.IsLoaded", "ReferenceEquals(origin.XamlRoot, originRoot)", "DependencyObject? node = origin;",
            "foreach (DependencyObject expected in ancestry)");
        InOrder(method, "void OnOriginUnloaded", "=> RetirePreview();", "foreach (DependencyObject ancestor in ancestry)",
            "framework.Unloaded += OnOriginUnloaded;");
        Assert.DoesNotContain("DependencyObject? node = this;", method);
    }

    [Fact]
    public void Refresh_reports_partial_discovery_only_for_the_current_request()
    {
        string source = GallerySource();
        int start = source.IndexOf("public async Task RefreshAsync()", StringComparison.Ordinal);
        int end = source.IndexOf("private void NavigateGalleryPage", start, StringComparison.Ordinal);
        string refresh = source[start..end];
        InOrder(refresh, "await DiscoverMediaOutputsAsync(ct)", "ct.ThrowIfCancellationRequested();",
            "if (!ReferenceEquals(_refreshCts, request)) return;", "_allItems.AddRange(discovered.Items);",
            "if (discovered.Incomplete)", "Gallery partially updated:", "else", "Gallery updated:");
        string discovery = refresh[refresh.IndexOf("private async Task<", StringComparison.Ordinal)..];
        InOrder(discovery, "FromArtifact(artifact, null), false", "incomplete |= !metadataComplete;",
            "incomplete = true;", "Log.Write(\"Media directory scan warning: \" + ex.GetType().Name);",
            "return (results, incomplete);");
        Assert.DoesNotContain("_status.Text", discovery);
        Assert.DoesNotContain("ex.Message", refresh);
    }

    private static void InOrder(string method, params string[] findings)
    {
        int offset = 0;
        foreach (string finding in findings)
        {
            int index = method.IndexOf(finding, offset, StringComparison.Ordinal);
            Assert.True(index >= 0, $"Missing ordered gallery preview behavior: {finding}");
            offset = index + finding.Length;
        }
    }

    private static string DetailsMethod()
    {
        string source = GallerySource();
        int start = source.IndexOf("private async Task ShowDetailsAsync", StringComparison.Ordinal);
        int end = source.IndexOf("private static bool CanPermanentlyDelete", start, StringComparison.Ordinal);
        return source[start..end];
    }

    private static string GallerySource()
    {
        DirectoryInfo? root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root != null)
        {
            string path = Path.Combine(root.FullName, "src", "PaRuX.App", "Views", "MediaGalleryView.cs");
            if (File.Exists(path))
            {
                return File.ReadAllText(path);
            }
            root = root.Parent;
        }
        throw new FileNotFoundException("Media Gallery source not found.");
    }
}
