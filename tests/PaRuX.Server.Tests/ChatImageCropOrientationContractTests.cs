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
        Assert.Contains("ExifOrientationMode.RespectExifOrientation", source);
        Assert.DoesNotContain("ExifOrientationMode.IgnoreExifOrientation", source);
        Assert.Contains("EditChatImageRegionAsync(owner, source, selectedPath, original, width, height, area", source);
        Assert.Contains("ChatImageCropGeometry.CopyBgra(original, width, height, area)", source);
    }
}
