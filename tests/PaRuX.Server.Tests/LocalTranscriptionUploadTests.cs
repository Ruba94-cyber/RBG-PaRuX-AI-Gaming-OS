using PaRuX.Contracts;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class LocalTranscriptionUploadTests
{
    [Theory]
    [InlineData(-1, false)]
    [InlineData(0, false)]
    [InlineData(1, true)]
    [InlineData(45 * 1024 * 1024, true)]
    [InlineData(45 * 1024 * 1024 + 1, false)]
    public void LimitStaysUnderJsonBodyBudget(long length, bool allowed)
    {
        Assert.Equal(allowed, LocalTranscriptionUpload.IsAllowedSize(length));
        Assert.True(((LocalTranscriptionUpload.MaximumBytes + 2L) / 3 * 4) < 64L * 1024 * 1024);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(LocalTranscriptionUpload.MaximumBytes + 1)]
    public async Task EmptyOrOversizedSelectionIsRefused(long length)
    {
        string path = Path.GetTempFileName();
        try
        {
            using (var file = File.OpenWrite(path)) file.SetLength(length);
            await Assert.ThrowsAsync<InvalidDataException>(() => LocalTranscriptionUpload.ReadAsync(path, default));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task ReadsExactBytesWithoutTouchingSelectedFile()
    {
        string path = Path.GetTempFileName();
        byte[] input = [0, 1, 255, 128, 0, 2];
        try
        {
            File.WriteAllBytes(path, input);
            Assert.Equal(input, await LocalTranscriptionUpload.ReadAsync(path, default));
            Assert.Equal(input, File.ReadAllBytes(path));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task AlreadyCancelledSelectionNeverOpensTheFile()
    {
        string absent = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => LocalTranscriptionUpload.ReadAsync(absent, new(true)));
    }
    [Fact]
    public void CreateRetiresTheSpeechVisitAndChecksItAcrossReadAndDispatch()
    {
        const string view = "src/PaRuX.App/Views/CreateWorkspaceView";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, view + ".cs")))
            root = root.Parent;
        Assert.NotNull(root);
        string Read(string suffix) => File.ReadAllText(Path.Combine(root.FullName, view + suffix));
        string create = Read(".cs");
        Assert.Contains("await ChooseTranscriptionSourceAsync();", create);
        Assert.Contains("++_sttVisit;", create.Split("Unloaded +=")[1].Split("public void OnShown")[0]);
        Assert.Contains("++_sttVisit;", create.Split("private void OnCreateWorkspaceVisibilityChanged")[1].Split("private void ObserveModelInventory")[0]);
        string tabs = Read(".Tabs.cs");
        int speechExit = tabs.IndexOf("if (_selectedMode == \"Speech\" && selected != \"Speech\")", StringComparison.Ordinal);
        int modePublish = tabs.IndexOf("_selectedMode = selected;", StringComparison.Ordinal);
        Assert.True(speechExit >= 0 && speechExit < modePublish);
        string leaving = tabs[speechExit..modePublish];
        int retire = leaving.IndexOf("++_sttVisit;", StringComparison.Ordinal);
        int clearTimeline = leaving.IndexOf("ClearSpeechTimeline();", StringComparison.Ordinal);
        int changePanel = leaving.IndexOf("pair.Value.Visibility", StringComparison.Ordinal);
        Assert.True(retire >= 0 && retire < clearTimeline && clearTimeline < changePanel);
        Assert.Contains("++_sttVisit;", Read(".Result.cs").Split("private void OnCreateGamingStateChanged")[1].Split("private void LaunchResult")[0]);
        string operation = create.Split("private async Task TranscribeAsync()")[1].Split("/// <summary>")[0];
        int read = operation.IndexOf("LocalTranscriptionUpload.ReadAsync", StringComparison.Ordinal);
        int check = operation.IndexOf("if (!OwnsResult()) return;", StringComparison.Ordinal);
        int dispatch = operation.IndexOf("SpeechClient.Current.TranscribeAsync", StringComparison.Ordinal);
        int lastCheck = operation.LastIndexOf("if (!OwnsResult()) return;", StringComparison.Ordinal);
        int publish = operation.IndexOf("SetTranscriptionText(result.Text);", StringComparison.Ordinal);
        Assert.True(read >= 0 && read < check && check < dispatch && dispatch < lastCheck && lastCheck < publish);
    }
}
