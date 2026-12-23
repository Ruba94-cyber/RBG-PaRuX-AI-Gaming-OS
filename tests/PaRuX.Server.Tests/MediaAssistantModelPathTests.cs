using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

/// <summary>
/// Real clean install: the guided setup downloads the Qwen3.5-4B media assistant into PaRuX's managed models folder, while the
/// Local AI root is a different (empty) folder. The assistant lookup must find the downloaded file, not report it missing.
/// </summary>
public sealed class MediaAssistantModelPathTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "parux-assistant-" + Guid.NewGuid().ToString("N"));

    public MediaAssistantModelPathTests() => Directory.CreateDirectory(_dir);

    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    [Fact]
    public void Assistant_model_in_the_managed_download_folder_is_found_when_the_local_ai_root_has_none()
    {
        string root = Path.Combine(_dir, "root");
        string managed = Path.Combine(_dir, "managed");
        Directory.CreateDirectory(managed);
        File.WriteAllText(Path.Combine(managed, "Qwen3.5-4B-Q4_K_M.gguf"), "x");

        using IDisposable r = LocalAiPaths.UseRootForTests(root);
        using IDisposable m = ModelDownloadService.UseModelsDirectoryForTests(managed);

        Assert.Equal(Path.Combine(managed, "Qwen3.5-4B-Q4_K_M.gguf"), LocalAiPaths.SmallModel);
    }

    [Fact]
    public void Assistant_model_in_the_local_ai_root_still_wins()
    {
        string root = Path.Combine(_dir, "root");
        string managed = Path.Combine(_dir, "managed");
        Directory.CreateDirectory(Path.Combine(root, "models"));
        Directory.CreateDirectory(managed);
        File.WriteAllText(Path.Combine(root, "models", "Qwen3.5-4B-Q4_K_M.gguf"), "x");
        File.WriteAllText(Path.Combine(managed, "Qwen3.5-4B-Q4_K_M.gguf"), "y");

        using IDisposable r = LocalAiPaths.UseRootForTests(root);
        using IDisposable m = ModelDownloadService.UseModelsDirectoryForTests(managed);

        Assert.Equal(Path.Combine(root, "models", "Qwen3.5-4B-Q4_K_M.gguf"), LocalAiPaths.SmallModel);
    }

    [Fact]
    public void Missing_assistant_model_keeps_the_local_ai_root_path_so_messages_name_the_expected_location()
    {
        string root = Path.Combine(_dir, "root");
        using IDisposable r = LocalAiPaths.UseRootForTests(root);
        using IDisposable m = ModelDownloadService.UseModelsDirectoryForTests(Path.Combine(_dir, "managed"));

        Assert.Equal(Path.Combine(root, "models", "Qwen3.5-4B-Q4_K_M.gguf"), LocalAiPaths.SmallModel);
    }

    [Fact]
    public async Task An_uncensored_file_alone_never_satisfies_guided_media_or_starts_the_assistant()
    {
        string managed = Path.Combine(_dir, "managed");
        Directory.CreateDirectory(managed);
        using IDisposable r = LocalAiPaths.UseRootForTests(Path.Combine(_dir, "root"));
        using IDisposable state = LocalAiPaths.UseStateDirForTests(Path.Combine(_dir, "state"));
        using IDisposable m = ModelDownloadService.UseModelsDirectoryForTests(managed);
        File.WriteAllText(Path.Combine(managed, "Qwen3.5-4B-Uncensored-Q4_K_M.gguf"), "legacy");
        Assert.False(LocalAiPaths.IsStandardMediaAssistantInstalled);

        var manager = new LocalAiProcessManager(0);
        var started = await manager.StartMediaAssistantAsync(CancellationToken.None);
        Assert.False(started.Success);
        Assert.Contains("standard media assistant is not installed", started.Message);
        Assert.Null(manager.GetTextProcessId());

        string standard = Path.Combine(managed, "Qwen3.5-4B-Q4_K_M.gguf");
        File.WriteAllBytes(standard, GgufHeaderFixture());
        Assert.True(LocalAiPaths.IsStandardMediaAssistantInstalled);
        Assert.Equal(standard, LocalAiPaths.StandardMediaAssistantModel);
    }

    internal static byte[] GgufHeaderFixture()
    {
        var bytes = new byte[96];
        "GGUF"u8.CopyTo(bytes);
        bytes[4] = 3;
        bytes[8] = 1;
        bytes[16] = 1;
        return bytes;
    }

    [Theory]
    [InlineData("empty")]
    [InlineData("truncated")]
    [InlineData("wrong magic")]
    [InlineData("overclaimed tensors")]
    [InlineData("directory")]
    public async Task Occupied_unusable_preferred_assistant_neither_falls_through_nor_touches_the_chat(string damage)
    {
        string root = Path.Combine(_dir, "root");
        string managed = Path.Combine(_dir, "managed");
        string stateRoot = Path.Combine(_dir, "state");
        Directory.CreateDirectory(Path.Combine(root, "models"));
        Directory.CreateDirectory(managed);
        Directory.CreateDirectory(stateRoot);
        using IDisposable r = LocalAiPaths.UseRootForTests(root);
        using IDisposable m = ModelDownloadService.UseModelsDirectoryForTests(managed);
        using IDisposable state = LocalAiPaths.UseStateDirForTests(stateRoot);
        string preferred = Path.Combine(root, "models", LocalAiPaths.StandardAssistantFileName);
        string shadow = Path.Combine(managed, LocalAiPaths.StandardAssistantFileName);
        byte[] header = GgufHeaderFixture();
        byte[] bad = GgufHeaderFixture();
        File.WriteAllBytes(shadow, header);
        switch (damage)
        {
            case "empty": File.WriteAllBytes(preferred, []); break;
            case "truncated": File.WriteAllBytes(preferred, bad[..20]); break;
            case "wrong magic": bad[0] = 0; File.WriteAllBytes(preferred, bad); break;
            case "overclaimed tensors": bad[8] = 32; File.WriteAllBytes(preferred, bad); break;
            default: Directory.CreateDirectory(preferred); break;
        }

        File.WriteAllText(LocalAiPaths.ActiveProfileFile, "Role: Standard");
        File.WriteAllText(LocalAiPaths.ActiveModelPathFile, "fixture-chat.gguf");
        Assert.Equal((preferred, LocalAiPaths.MediaAssistantFileState.OccupiedUnusable),
            LocalAiPaths.ObserveStandardMediaAssistant());
        Assert.False(LocalAiPaths.IsStandardMediaAssistantInstalled);
        bool released = false;
        var result = await new LocalAiProcessManager(0).StartMediaAssistantAsync(CancellationToken.None, () => released = true);
        Assert.False(result.Success);
        Assert.Equal(LocalAiPaths.UnusableMediaAssistant, result.Message);
        Assert.False(released);
        Assert.Equal("Role: Standard", File.ReadAllText(LocalAiPaths.ActiveProfileFile));
        Assert.Equal("fixture-chat.gguf", File.ReadAllText(LocalAiPaths.ActiveModelPathFile));
        Assert.Equal(header, File.ReadAllBytes(shadow));
        Assert.Equal(damage == "directory", Directory.Exists(preferred));
        if (damage != "directory") Assert.True(File.Exists(preferred));
    }

    [Fact]
    public void Reuse_requires_the_new_label_and_exact_standard_path_but_cleanup_recognizes_the_old_label()
    {
        const string legacy = "Qwen3.5-4B Uncensored media assistant";
        const string standard = LocalAiProcessManager.MediaAssistantProfileLabel;
        string standardModel = Path.Combine(_dir, "standard", "Qwen3.5-4B-Q4_K_M.gguf");
        string duplicateName = Path.Combine(_dir, "other", Path.GetFileName(standardModel));
        string uncensored = Path.Combine(_dir, "Qwen3.5-4B-Uncensored-Q4_K_M.gguf");
        Directory.CreateDirectory(Path.GetDirectoryName(standardModel)!);
        Directory.CreateDirectory(Path.GetDirectoryName(duplicateName)!);
        File.WriteAllText(standardModel, "111");
        File.WriteAllText(duplicateName, "222");
        File.WriteAllText(uncensored, "333");

        using IDisposable state = LocalAiPaths.UseStateDirForTests(Path.Combine(_dir, "state"));
        Directory.CreateDirectory(Path.GetDirectoryName(LocalAiPaths.ActiveProfileFile)!);
        File.WriteAllText(LocalAiPaths.ActiveProfileFile, legacy);
        Assert.True(new LocalAiProcessManager(0).HasMediaAssistantProfile);
        Assert.True(LocalAiProcessManager.IsMediaAssistantProfile(legacy));
        Assert.True(LocalAiProcessManager.IsMediaAssistantProfile(standard));
        Assert.False(LocalAiProcessManager.IsMediaAssistantProfile("Role: Standard"));
        Assert.False(LocalAiProcessManager.CanReuseStandardMediaAssistant(legacy, standardModel, standardModel));
        Assert.False(LocalAiProcessManager.CanReuseStandardMediaAssistant(standard, uncensored, standardModel));
        Assert.False(LocalAiProcessManager.CanReuseStandardMediaAssistant(standard, duplicateName, standardModel));
        Assert.True(LocalAiProcessManager.CanReuseStandardMediaAssistant(standard, standardModel, standardModel));
        File.Delete(standardModel);
        Assert.False(LocalAiProcessManager.CanReuseStandardMediaAssistant(standard, standardModel, standardModel));
    }
}
