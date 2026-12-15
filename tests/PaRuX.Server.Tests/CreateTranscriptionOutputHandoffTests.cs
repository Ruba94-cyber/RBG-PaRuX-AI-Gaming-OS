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
    public void Stage_is_a_selection_only_and_exact_bytes_are_rechecked_before_local_transcribe()
    {
        string result = Source(".Result.cs");
        Assert.Contains("Create_Result_TranscriptionSource_Button", result);
        string stage = result.Split("private async System.Threading.Tasks.Task StageResultForTranscriptionAsync()", 2)[1]
            .Split("private static string TranscriptionOutputChanged()", 2)[0];
        Assert.Contains("_resultVersion == resultVersion", stage);
        Assert.Contains("_createModeVisit == expectedModeVisit", stage);
        Assert.Contains("_sttVisit == visit && _sttPickerRequest == request", stage);
        Assert.Contains("TryAdmitLocalAudioResult(source, out _)", stage);
        Assert.Contains("SetTranscriptionSource(source, review)", stage);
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
