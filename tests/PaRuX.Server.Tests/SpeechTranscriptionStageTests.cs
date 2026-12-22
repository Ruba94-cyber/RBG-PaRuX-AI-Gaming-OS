using Xunit;

namespace PaRuX.Server.Tests;

public sealed class SpeechTranscriptionStageTests : IDisposable
{
    private readonly DirectoryInfo _work = Directory.CreateTempSubdirectory("speech-stt-stage-fixture-");
    private static readonly byte[] Audio = [1, 7, 42, 17];

    [Theory]
    [InlineData("caller")]
    [InlineData("gaming")]
    [InlineData("io")]
    public async Task Partial_staging_failure_discards_the_held_file_before_dispatch(string stop)
    {
        string path = Path.Combine(_work.FullName, "input.wav");
        using var caller = new CancellationTokenSource();
        using var gaming = new CancellationTokenSource();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(caller.Token, gaming.Token);
        bool disposedByHandle = false;
        int workers = 0;
        var error = await Record.ExceptionAsync(() => SpeechTranscriptionInput.StageForLocalWorkerAsync<string>(path,
            p => new FileStream(p, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096,
                FileOptions.Asynchronous | FileOptions.DeleteOnClose),
            held =>
            {
                Assert.False(held.SafeFileHandle.IsClosed);
                Assert.Equal(2, held.Length);
                disposedByHandle = true;
            },
            async (file, ct) =>
            {
                await file.WriteAsync(Audio.AsMemory(0, 2), ct);
                await file.FlushAsync(ct);
                if (stop == "io") throw new IOException("Synthetic failure after a partial upload.");
                if (stop == "caller") caller.Cancel(); else gaming.Cancel();
                ct.ThrowIfCancellationRequested();
            },
            () => { workers++; return Task.FromResult("unexpected"); }, linked.Token));

        if (stop == "io") Assert.IsType<IOException>(error);
        else Assert.Equal(linked.Token, Assert.IsAssignableFrom<OperationCanceledException>(error).CancellationToken);
        Assert.True(disposedByHandle);
        Assert.False(File.Exists(path));
        Assert.Equal(0, workers);
    }

    [Fact]
    public async Task Failed_disposition_does_not_hide_the_failure_or_delete_through_the_filename()
    {
        string path = Path.Combine(_work.FullName, "input.wav");
        var expected = new IOException("Synthetic partial write error.");
        int dispositionAttempts = 0;
        var error = await Record.ExceptionAsync(() => SpeechTranscriptionInput.StageForLocalWorkerAsync<string>(path,
            p => new FileStream(p, FileMode.CreateNew, FileAccess.Write, FileShare.None),
            file =>
            {
                Assert.False(file.SafeFileHandle.IsClosed);
                dispositionAttempts++;
                throw new UnauthorizedAccessException("Synthetic unavailable handle deletion.");
            },
            async (file, ct) =>
            {
                await file.WriteAsync(Audio.AsMemory(0, 2), ct);
                await file.FlushAsync(ct);
                throw expected;
            },
            () => throw new InvalidOperationException("No recognizer was authorized."), CancellationToken.None));

        Assert.Same(expected, error);
        Assert.Equal(1, dispositionAttempts);
        Assert.Equal(Audio[..2], await File.ReadAllBytesAsync(path));
    }

    [Fact]
    public async Task Exclusive_create_never_overwrites_or_cleans_an_existing_file()
    {
        string path = Path.Combine(_work.FullName, "input.wav");
        byte[] existing = [88, 55];
        await File.WriteAllBytesAsync(path, existing);
        int workers = 0;
        await Assert.ThrowsAsync<IOException>(() => SpeechTranscriptionInput.StageForLocalWorkerAsync(path, Audio,
            () => { workers++; return Task.FromResult("unexpected"); }, CancellationToken.None));
        Assert.Equal(existing, await File.ReadAllBytesAsync(path));
        Assert.Equal(0, workers);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Committed_audio_is_available_under_its_original_name_and_keeps_worker_cleanup(bool workerFailed)
    {
        string path = Path.Combine(_work.FullName, "input.wav");
        int workers = 0;
        var expected = new IOException("Synthetic recognizer error.");
        Task<string> work = SpeechTranscriptionInput.StageForLocalWorkerAsync(path, Audio,
            async () =>
            {
                workers++;
                Assert.Equal(Audio, await File.ReadAllBytesAsync(path));
                if (workerFailed) throw expected;
                return "fixture transcript";
            }, CancellationToken.None);
        if (workerFailed) Assert.Same(expected, await Record.ExceptionAsync(() => work));
        else Assert.Equal("fixture transcript", await work);
        Assert.Equal(1, workers);
        Assert.False(File.Exists(path));
    }

    [Fact]
    public async Task Pre_cancelled_staging_never_opens_a_file_or_worker()
    {
        string path = Path.Combine(_work.FullName, "input.wav");
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            SpeechTranscriptionInput.StageForLocalWorkerAsync<string>(path,
                _ => throw new InvalidOperationException("No file"), _ => throw new InvalidOperationException("No disposal"),
                (_, _) => throw new InvalidOperationException("No write"), () => throw new InvalidOperationException("No worker"), cancel.Token));
        Assert.False(File.Exists(path));
    }

    public void Dispose() => _work.Delete(recursive: true);
}
