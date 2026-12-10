using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ChatImageTransformScopeContractTests
{
    [Fact]
    public void Rotation_binds_lifetime_before_decode_and_carries_it_to_the_saved_copy()
    {
        string source = ReadSource("src", "PaRuX.App", "Views", "ChatView.ImageRotation.cs");
        int capture = source.IndexOf("using var scope = new ImageTransformScope(", StringComparison.Ordinal);
        int decode = source.IndexOf("await BitmapDecoder.CreateAsync(stream)", StringComparison.Ordinal);
        Assert.True(capture >= 0 && decode > capture);
        Assert.Contains("CancellationToken ct = scope.Token;", source);
        Assert.Contains("ContentDialogResult choice = await scope.ShowAsync(dialog)", source);
        Assert.Contains("bool acceptedGrayscale = grayscale.IsChecked == true;", source);
        Assert.Contains("!acceptedGeometry && !acceptedGrayscale", source);
        Assert.Contains("acceptedTurns, ct, acceptedMirror, acceptedVerticalMirror, acceptedGrayscale", source);
        Assert.Contains("acceptedGeometry && (acceptedMirror || acceptedVerticalMirror), acceptedGrayscale, ct) && StillAllowed()", source);
        Assert.Contains("session.ConversationChanged += Revoke;", source);
        Assert.Contains("view.Unloaded += OnUnloaded;", source);
        Assert.Contains("_gaming.StateChanged += OnGamingChanged;", source);
        Assert.Contains("_session.ConversationChanged -= Revoke;", source);
        Assert.Contains("_view.Unloaded -= OnUnloaded;", source);
        Assert.Contains("_gaming.StateChanged -= OnGamingChanged;", source);
        Assert.Contains("if (!IsCurrent()) args.Cancel = true;", source);
    }

    [Fact]
    public void Cancelled_image_save_cannot_publish_or_retain_its_owned_uncommitted_copy()
    {
        string source = ReadSource("src", "PaRuX.App", "Services", "ChatSession.ImageCrop.cs");
        Assert.Contains("!ct.IsCancellationRequested && CanEditChatMedia(owner, source, selectedPath)", source);
        Assert.Contains("FileMode.CreateNew, FileAccess.Write, FileShare.None", source);
        Assert.Contains("await stream.WriteAsync(png.AsMemory(), ct);", source);
        Assert.Contains("retained = PublishMediaCopy(owner, copy, notice, StillOwned);", source);
        Assert.Contains("if (!stillOwned()) return false;", source);
        Assert.Contains("if (owned && !retained)", source);
    }

    private static string ReadSource(params string[] relative)
    {
        for (DirectoryInfo? path = new(AppContext.BaseDirectory); path != null; path = path.Parent)
            if (File.Exists(Path.Combine(path.FullName, "PaRuX.sln")))
                return File.ReadAllText(Path.Combine(path.FullName, Path.Combine(relative)));
        throw new DirectoryNotFoundException("PaRuX source checkout unavailable.");
    }
}
