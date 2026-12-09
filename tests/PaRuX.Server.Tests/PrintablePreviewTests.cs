using System.Buffers.Binary;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class PrintablePreviewTests
{
    [Fact]
    public void Cancellation_at_the_projection_boundary_never_returns_a_preview()
    {
        var (mesh, _) = PrintableStlBuilder.Build([new("add", "box", 0, 0, 0, 10, 12, 6)]);
        byte[] stl = Assert.IsType<PrintableMesh>(mesh).Stl;
        using var cancelled = new CancellationTokenSource();
        Assert.ThrowsAny<OperationCanceledException>(() =>
            PrintablePreview.RenderPng(stl, cancelled.Token, cancelled.Cancel));

        byte[] preview = PrintablePreview.RenderPng(stl, CancellationToken.None);
        Assert.Equal(520, BinaryPrimitives.ReadInt32BigEndian(preview.AsSpan(16, 4)));
        Assert.Equal(520, BinaryPrimitives.ReadInt32BigEndian(preview.AsSpan(20, 4)));
        Assert.Equal(preview, PrintablePreview.RenderPng(stl, CancellationToken.None));
    }

    [Fact]
    public void Precancelled_render_stops_before_opening_the_binary_geometry()
    {
        Assert.ThrowsAny<OperationCanceledException>(() =>
            PrintablePreview.RenderPng(Array.Empty<byte>(), new CancellationToken(canceled: true)));
    }
}
