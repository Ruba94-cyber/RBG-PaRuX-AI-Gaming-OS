using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ChatImageCropOrientationContractTests
{
    [Fact]
    public void Crop_and_region_edit_use_the_same_oriented_pixel_coordinate_space()
    {
        const string relativePath = "src/PaRuX.App/Views/ChatView.ImageCrop.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, relativePath)))
            root = root.Parent;
        Assert.NotNull(root);
        string source = File.ReadAllText(Path.Combine(root.FullName, relativePath));

        Assert.Contains("IsSupportedSize((int)decoder.OrientedPixelWidth, (int)decoder.OrientedPixelHeight)", source);
        Assert.Contains("int width = (int)decoder.OrientedPixelWidth, height = (int)decoder.OrientedPixelHeight;", source);
        // The source is oriented for display and crop. A separate readback of
        // a newly encoded PNG intentionally has no source orientation to apply.
        int sourceDecode = source.IndexOf("var provider = await decoder.GetPixelDataAsync(", StringComparison.Ordinal);
        int decodedBytes = source.IndexOf("byte[] original = provider.DetachPixelData()", sourceDecode, StringComparison.Ordinal);
        string decode = source[sourceDecode..decodedBytes];
        Assert.Contains("ExifOrientationMode.RespectExifOrientation", decode);
        Assert.DoesNotContain("ExifOrientationMode.IgnoreExifOrientation", decode);
        Assert.Contains("EditChatImageRegionAsync(scope, owner, source, selectedPath, original, width, height, area", source);
        Assert.Contains("ChatImageCropGeometry.CopyBgra(original, width, height, area)", source);
    }
    [Fact]
    public void Ordinary_crop_and_trim_share_the_same_irrevocable_attachment_review()
    {
        const string relativePath = "src/PaRuX.App/Views/ChatView.ImageCrop.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, relativePath)))
            root = root.Parent;
        Assert.NotNull(root);
        string source = File.ReadAllText(Path.Combine(root.FullName, relativePath));

        int scope = source.IndexOf("using var scope = new ImageTransformScope", StringComparison.Ordinal);
        int decode = source.IndexOf("await BitmapDecoder.CreateAsync(stream)", StringComparison.Ordinal);
        int show = source.IndexOf("await scope.ShowAsync(dialog)", StringComparison.Ordinal);
        int copy = source.IndexOf("ChatImageCropGeometry.CopyBgra(original, width, height, area)", StringComparison.Ordinal);
        int save = source.IndexOf("await session.SaveImageCropAsync", StringComparison.Ordinal);
        Assert.True(scope >= 0 && scope < decode && decode < show && show < copy && copy < save);
        Assert.Contains("if (!scope.IsCurrent()) return;", source[copy..save]);
        Assert.Contains("requireGamingIdle: true, ct: ct", source[save..]);
        Assert.DoesNotContain("usedTrimPreset", source);
        Assert.DoesNotContain("dialog.ShowAsync()", source);
    }
    [Fact]
    public void Capture_loss_restores_the_original_reviewed_shape_without_saving()
    {
        const string relativePath = "src/PaRuX.App/Views/ChatView.ImageCrop.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, relativePath)))
            root = root.Parent;
        Assert.NotNull(root);
        string source = File.ReadAllText(Path.Combine(root.FullName, relativePath));

        int capture = source.IndexOf("canvas.PointerPressed +=", StringComparison.Ordinal);
        int move = source.IndexOf("canvas.PointerMoved +=", StringComparison.Ordinal);
        int lost = source.IndexOf("canvas.PointerCaptureLost +=", StringComparison.Ordinal);
        int dialog = source.IndexOf("await scope.ShowAsync(dialog)", StringComparison.Ordinal);
        int restore = source.IndexOf("void RestoreUncommittedSelection()", StringComparison.Ordinal);
        int update = source.IndexOf("void Update(Point end)", StringComparison.Ordinal);
        Assert.True(capture >= 0 && capture < move && move < lost && lost < dialog && dialog < restore && restore < update);
        Assert.Contains("previousShape = !lassoAtPress ? selected : null;", source[capture..move]);
        int canceled = source.IndexOf("canvas.PointerCanceled +=", StringComparison.Ordinal);
        Assert.True(move < canceled && canceled < lost);
        string cancelledHandler = source[canceled..lost];
        int retirePointer = cancelledHandler.IndexOf("pointerId = null;", StringComparison.Ordinal);
        int release = cancelledHandler.IndexOf("ReleasePointerCapture", StringComparison.Ordinal);
        int restoreLasso = cancelledHandler.IndexOf("RestoreUncommittedSelection();", StringComparison.Ordinal);
        Assert.True(retirePointer >= 0 && retirePointer < release && release < restoreLasso);
        Assert.Contains("lassoBeforePress = lassoAtPress ? reviewedLasso : null;", source[capture..move]);
        Assert.Contains("lassoAtPress && lasso.IsChecked == true && CanEditSelection()", source[restore..update]);
        Assert.Contains("reviewedLasso = priorLasso;", source[restore..update]);
        Assert.Contains("RestoreUncommittedSelection();", source[lost..dialog]);
        Assert.Contains("ovalAtPress == (oval.IsChecked == true) && CanEditSelection()", source[restore..update]);
        Assert.Contains("SetFields(originalRectangle);", source[restore..update]);
        Assert.DoesNotContain("Save", source[restore..update]);
    }

    [Fact]
    public void Inpaint_carries_the_exact_crop_review_to_dispatch_and_save()
    {
        const string relativePath = "src/PaRuX.App/Views/ChatView.ImageRegion.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, relativePath)))
            root = root.Parent;
        Assert.NotNull(root);
        string source = File.ReadAllText(Path.Combine(root.FullName, relativePath));

        Assert.Contains("EditChatImageRegionAsync(ImageTransformScope scope,", source);
        Assert.Contains("await scope.ShowAsync(prompt)", source);
        Assert.Contains("CreateLinkedTokenSource(scope.Token)", source);
        Assert.Contains("await scope.ShowAsync(progress)", source);
        Assert.Contains("verifyBeforeCreate: RequireCurrentRegion", source);
        Assert.Contains("if (!scope.IsCurrent()) throw new OperationCanceledException(cts.Token);", source);
        Assert.Contains("await scope.ShowAsync(approve)", source);
        Assert.Contains("ct: cts.Token) && Eligible()", source);
        Assert.DoesNotContain("Eligible() => XamlRoot != null", source);
    }
}
