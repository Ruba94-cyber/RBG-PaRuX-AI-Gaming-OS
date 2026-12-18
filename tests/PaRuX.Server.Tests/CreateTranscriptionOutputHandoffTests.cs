using System.Reflection;
using PaRuX.Contracts;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CreateTranscriptionOutputHandoffTests
{
    [Fact]
    public void Reviewed_output_matches_exact_bytes_and_does_not_retain_the_original_buffer()
    {
        Type reviewType = ReviewType();
        byte[] selected = [1, 2, 3, 4];
        object review = Activator.CreateInstance(reviewType, [selected])!;
        selected[3] = 9;
        Assert.True(Matches([1, 2, 3, 4]));
        Assert.False(Matches(selected));
        Assert.False(Matches([1, 2, 3]));
        Assert.False(Matches([1, 2, 3, 4, 0]));
        bool Matches(byte[] candidate) => (bool)reviewType.GetMethod("Matches")!.Invoke(review, [candidate])!;
    }

    [Fact]
    public void Empty_or_over_limit_output_cannot_be_reviewed()
    {
        Type review = ReviewType();
        foreach (int length in new[] { 0, LocalTranscriptionUpload.MaximumBytes + 1 })
        {
            var ex = Assert.Throws<TargetInvocationException>(() => Activator.CreateInstance(review, [new byte[length]]));
            Assert.IsType<InvalidDataException>(ex.InnerException);
        }
    }

    [Fact]
    public async Task Selection_captures_the_exact_multi_chunk_audio_without_retaining_its_bytes()
    {
        var root = Directory.CreateTempSubdirectory("parux-audio-review-");
        try
        {
            string path = Path.Combine(root.FullName, "audio.wav");
            byte[] selected = new byte[128 * 1024 + 17];
            new Random(17).NextBytes(selected);
            await File.WriteAllBytesAsync(path, selected);
            var captured = await Capture(path);
            Assert.True(captured.Matches(selected));
            selected[64 * 1024] ^= 0x80;
            await File.WriteAllBytesAsync(path, selected);
            Assert.False(captured.Matches(await LocalTranscriptionUpload.ReadAsync(path, default)));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Capture(
                Path.Combine(root.FullName, "missing.wav"), new(true)));
        }
        finally { root.Delete(recursive: true); }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(LocalTranscriptionUpload.MaximumBytes + 1)]
    public async Task Selection_hash_refuses_empty_or_oversized_files(int length)
    {
        var root = Directory.CreateTempSubdirectory("parux-audio-review-");
        try
        {
            string path = Path.Combine(root.FullName, "audio.wav");
            using (var stream = File.Create(path)) stream.SetLength(length);
            await Assert.ThrowsAsync<InvalidDataException>(() => Capture(path));
        }
        finally { root.Delete(recursive: true); }
    }

    private static Task<LocalTranscriptionUpload.ReviewedOutput> Capture(string path, CancellationToken ct = default)
    {
        MethodInfo? capture = ReviewType().GetMethod("CaptureAsync");
        Assert.NotNull(capture);
        return (Task<LocalTranscriptionUpload.ReviewedOutput>)capture.Invoke(null, [path, ct])!;
    }

    [Fact]
    public void Stage_is_a_selection_only_and_exact_bytes_are_rechecked_before_local_transcribe()
    {
        string result = Source(".Result.cs");
        Assert.Contains("Create_Result_TranscriptionSource_Button", result);
        string stage = result.Split("private async System.Threading.Tasks.Task StageResultForTranscriptionAsync()", 2)[1]
            .Split("private static string TranscriptionOutputChanged()", 2)[0];
        Assert.Contains("_resultVersion == resultVersion", stage);
        Assert.Contains("_createModeVisit == expectedModeVisit", stage);
        Assert.Contains("_sttVisit == visit && _sttPickerRequest == request", stage);
        int admitted = stage.IndexOf("TryAdmitLocalAudioResult(source, out _)", StringComparison.Ordinal);
        int capture = stage.IndexOf("await LocalTranscriptionUpload.ReviewedOutput.CaptureAsync", StringComparison.Ordinal);
        int owned = stage.IndexOf("if (!Current(modeVisit)) return;", StringComparison.Ordinal);
        int adopt = stage.IndexOf("SetTranscriptionSource(source, review)", StringComparison.Ordinal);
        Assert.True(admitted >= 0 && admitted < capture && capture < owned && owned < adopt);
        Assert.DoesNotContain("LocalTranscriptionUpload.ReadAsync", stage);
        Assert.DoesNotContain("TranscribeAsync(", stage);
        Assert.DoesNotContain("SpeechClient", stage);

        string create = Source(".cs");
        Assert.Contains("SetTranscriptionSource(selected, reviewedOutput: null)", create);
        string operation = create.Split("private async Task TranscribeAsync()", 2)[1].Split("/// <summary>", 2)[0];
        int local = operation.IndexOf("TryAdmitLocalAudioResult(source, out _)", StringComparison.Ordinal);
        int read = operation.IndexOf("await LocalTranscriptionUpload.ReadAsync", StringComparison.Ordinal);
        int match = operation.IndexOf("!reviewedOutput.Matches(bytes)", StringComparison.Ordinal);
        int dispatch = operation.IndexOf("SpeechClient.Current.TranscribeAsync", StringComparison.Ordinal);
        Assert.True(local >= 0 && local < read && read < match && match < dispatch);
        Assert.Contains("++_createModeVisit;", Source(".Tabs.cs"));
    }

    private static Type ReviewType() => typeof(LocalTranscriptionUpload).GetNestedType("ReviewedOutput")
        ?? throw new InvalidOperationException("A generated audio output needs a review before adoption.");

    private static string Source(string suffix)
    {
        string relative = Path.Combine("src", "PaRuX.App", "Views", "CreateWorkspaceView" + suffix);
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        return File.ReadAllText(Path.Combine(root.FullName, relative));
    }
}
