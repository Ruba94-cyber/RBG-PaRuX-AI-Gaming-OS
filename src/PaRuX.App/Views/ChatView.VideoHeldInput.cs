using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using PaRuX.Services;
using Windows.Storage;

namespace PaRuX.Views;

public sealed partial class ChatView
{
    // MediaClip accepts IStorageFile, not IRandomAccessStream. The documented
    // on-demand StorageFile bridges only the same held preview handle.
    private static async Task<StorageFile> CreateReviewedVideoInputAsync(FileStream held, ChatVideoHeldInput input,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var handle = held.SafeFileHandle;
        var operation = StorageFile.CreateStreamedFileAsync("reviewed-video.mp4", Demand, null);
        using var cancel = ChatVideoNativeCancellation.Register(ct, operation.Cancel);
        var file = await operation;
        ct.ThrowIfCancellationRequested();
        return file;

        async void Demand(StreamedFileDataRequest request)
        {
            Stream? output = null;
            bool accepted = false;
            try
            {
                accepted = await input.FeedAsync(
                    (buffer, offset, token) => RandomAccess.ReadAsync(handle, buffer, offset, token),
                    (buffer, token) => (output ??= request.AsStreamForWrite()).WriteAsync(buffer, token),
                    async token =>
                    {
                        if (output is null) throw new InvalidDataException("The decoder did not request the input stream.");
                        await output.FlushAsync(token).ConfigureAwait(false);
                        token.ThrowIfCancellationRequested();
                        output.Dispose();
                        output = null;
                        request.Dispose();
                    }).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or InvalidOperationException
                or ArgumentException or NotSupportedException or COMException)
            {
                input.Refuse();
            }
            finally
            {
                if (!accepted)
                {
                    try { request.FailAndClose(StreamedFileFailureMode.Incomplete); }
                    catch (Exception ex) when (ex is InvalidOperationException or COMException) { }
                    try { output?.Dispose(); }
                    catch (Exception ex) when (ex is IOException or InvalidOperationException or COMException) { }
                }
            }
        }
    }
}
