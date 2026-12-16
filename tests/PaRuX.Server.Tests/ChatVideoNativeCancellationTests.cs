using System.Runtime.InteropServices;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ChatVideoNativeCancellationTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Active_native_operation_is_asked_to_cancel_once(bool retiredBeforeRegistration)
    {
        using var lifetime = new CancellationTokenSource();
        if (retiredBeforeRegistration) lifetime.Cancel();
        int calls = 0;
        using var link = ChatVideoNativeCancellation.Register(lifetime.Token, () => calls++);
        lifetime.Cancel();
        lifetime.Cancel();
        Assert.Equal(1, calls);
    }

    [Fact]
    public void A_finished_native_operation_does_not_receive_a_later_cancel()
    {
        using var lifetime = new CancellationTokenSource();
        int calls = 0;
        using (ChatVideoNativeCancellation.Register(lifetime.Token, () => calls++)) { }
        lifetime.Cancel();
        Assert.Equal(0, calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void An_already_unavailable_codec_cannot_break_the_retirement_callback(bool comFailure)
    {
        using var lifetime = new CancellationTokenSource();
        bool observed = false;
        using var observer = lifetime.Token.Register(() => observed = true);
        using var link = ChatVideoNativeCancellation.Register(lifetime.Token, () =>
        {
            if (comFailure) throw new COMException("Synthetic codec unavailable");
            throw new InvalidOperationException("Synthetic codec already finished");
        });
        lifetime.Cancel();
        Assert.True(observed);
    }

    [Fact]
    public void Each_native_stage_keeps_awaiting_its_original_operation_and_never_uses_waitonly_cancel()
    {
        string clip = Read("ChatView.VideoExport.cs");
        string frame = Read("ChatView.VideoFrame.cs");
        string png = Read("ChatView.ImageRegion.cs");
        stages(clip, "cts.Token", "openClip", "render", "verifyClip");
        stages(frame, "cts.Token", "openClip", "extract", "openDecoder", "readPixels");
        stages(png, "ct", "openEncoder", "flush");
        Assert.Contains("EncodePreviewPngAsync(data, width, height, cts.Token)", frame);
        Assert.DoesNotContain("WaitAsync(", clip + frame);
        Assert.True(clip.IndexOf("await verifyClip", StringComparison.Ordinal)
            < clip.IndexOf("await output.DeleteAsync", StringComparison.Ordinal));
        Assert.True(frame.IndexOf("await readPixels", StringComparison.Ordinal)
            < frame.IndexOf("File.Delete(output)", StringComparison.Ordinal));

        static void stages(string source, string token, params string[] operations)
        {
            foreach (string op in operations)
            {
                int register = source.IndexOf($"ChatVideoNativeCancellation.Register({token}, {op}.Cancel)", StringComparison.Ordinal);
                int awaitSame = source.IndexOf($"await {op}", StringComparison.Ordinal);
                Assert.True(register >= 0 && awaitSame > register, op);
            }
        }
    }

    private static string Read(string name)
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        return File.ReadAllText(Path.Combine(root.FullName, "src", "PaRuX.App", "Views", name));
    }
}
