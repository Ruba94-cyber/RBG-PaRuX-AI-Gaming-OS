using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ChatVideoHeldInputTests
{
    [Fact]
    public void The_OS_decoder_bridge_is_bounded_to_the_same_handle_and_has_no_path_fallback()
    {
        const string relative = "src/PaRuX.App/Views/ChatView.VideoHeldInput.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root!.FullName, relative));
        int handle = view.IndexOf("var handle = held.SafeFileHandle", StringComparison.Ordinal);
        int create = view.IndexOf("StorageFile.CreateStreamedFileAsync", StringComparison.Ordinal);
        int feed = view.IndexOf("input.FeedAsync", StringComparison.Ordinal);
        int read = view.IndexOf("RandomAccess.ReadAsync(handle, buffer, offset, token)", StringComparison.Ordinal);
        Assert.True(handle >= 0 && create > handle && feed > create && read > feed);
        Assert.Contains("request.FailAndClose(StreamedFileFailureMode.Incomplete)", view);
        Assert.DoesNotContain("GetFileFromPathAsync", view);
        Assert.DoesNotContain("new FileStream", view);
    }

    [Fact]
    public async Task Out_of_position_source_is_copied_at_absolute_offsets_without_a_path_lookup()
    {
        byte[] bytes = Enumerable.Range(0, 180_029).Select(i => (byte)(13 * i)).ToArray();
        using var delivered = new MemoryStream();
        var input = new ChatVideoHeldInput(bytes.Length, default);
        long address = 0;
        var result = await input.FeedAsync((buffer, offset, _) =>
        {
            Assert.Equal(address, offset);
            int size = (int)Math.Min(Math.Min(buffer.Length, bytes.Length - offset), 17_103);
            bytes.AsMemory((int)offset, size).CopyTo(buffer);
            address += size;
            return ValueTask.FromResult(size);
        }, delivered.WriteAsync, _ => Task.CompletedTask);
        await input.RequireCompleteAsync();
        Assert.True(result && input.IsComplete);
        Assert.Equal(bytes, delivered.ToArray());
        input.Refuse();
        Assert.False(input.IsComplete);
    }

    [Fact]
    public async Task Reused_path_does_not_replace_the_held_review_source()
    {
        // Delete-sharing here deliberately permits controlled path substitution
        // on the fixture host. Production keeps its stronger read-only share.
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            string path = Path.Combine(root, "preview.mp4");
            string oldPath = Path.Combine(root, "old.mp4");
            byte[] expected = new byte[] { 1, 4, 9, 20 };
            await File.WriteAllBytesAsync(path, expected);
            using var held = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            var handle = held.SafeFileHandle;
            File.Move(path, oldPath);
            await File.WriteAllBytesAsync(path, new byte[] { 7, 7, 7, 7 });
            using var delivered = new MemoryStream();
            var input = new ChatVideoHeldInput(expected.Length, default);
            Assert.True(await input.FeedAsync((buffer, offset, token) => RandomAccess.ReadAsync(handle, buffer, offset, token),
                delivered.WriteAsync, _ => Task.CompletedTask));
            Assert.Equal(expected, delivered.ToArray());
            Assert.NotEqual(expected, await File.ReadAllBytesAsync(path));
        }
        finally { Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData(0L)]
    [InlineData(ChatVideoHeldInput.MaximumBytes + 1)]
    public async Task Invalid_length_never_reads_or_closes(long size)
    {
        var input = new ChatVideoHeldInput(size, default);
        Assert.False(await input.FeedAsync((_, _, _) => throw new Exception(), (_, _) => throw new Exception(),
            _ => throw new Exception()));
        await Assert.ThrowsAsync<InvalidDataException>(input.RequireCompleteAsync);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Short_read_trailing_bytes_or_cancellation_does_not_close_successfully(bool trailing, bool cancel)
    {
        using var cts = new CancellationTokenSource();
        var input = new ChatVideoHeldInput(4, cts.Token);
        async Task Run() => _ = await input.FeedAsync((_, address, _) =>
        {
            if (cancel) cts.Cancel();
            return ValueTask.FromResult(trailing ? (address == 0 ? 4 : 1) : 0);
        }, (_, _) => ValueTask.CompletedTask, _ => throw new Exception("No success close."));
        if (cancel) await Assert.ThrowsAnyAsync<OperationCanceledException>(Run);
        else await Assert.ThrowsAsync<InvalidDataException>(Run);
        Assert.False(input.IsComplete);
    }

    [Fact]
    public async Task Duplicate_demand_retires_the_first_in_flight_without_a_second_read()
    {
        var input = new ChatVideoHeldInput(4, default);
        var finishRead = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<bool> first = input.FeedAsync((_, _, _) => new(finishRead.Task), (_, _) => throw new Exception("No write."),
            _ => throw new Exception());
        Assert.False(await input.FeedAsync((_, _, _) => throw new Exception("No second read."), (_, _) => throw new Exception(),
            _ => throw new Exception()));
        finishRead.SetResult(4);
        await Assert.ThrowsAsync<InvalidDataException>(async () => await first);
        Assert.False(input.IsComplete);
    }

    [Fact]
    public async Task Already_retired_late_demand_never_opens_the_source()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var input = new ChatVideoHeldInput(4, cts.Token);
        Assert.False(await input.FeedAsync((_, _, _) => throw new Exception(), (_, _) => throw new Exception(),
            _ => throw new Exception()));
        Assert.False(input.IsComplete);
    }
}
