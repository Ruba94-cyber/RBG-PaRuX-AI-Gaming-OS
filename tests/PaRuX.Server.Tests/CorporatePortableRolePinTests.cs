using System.Text.Json;
using PaRuX.Contracts;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CorporatePortableRolePinTests : IDisposable
{
    private readonly DirectoryInfo _fixture = Directory.CreateTempSubdirectory("parux-portable-role-");
    private readonly string _priorData = PaRuXDataRoot.Path;
    private readonly string? _priorMode = Environment.GetEnvironmentVariable(CorporateMode.EnvironmentVariable);
    private const string Model = "local-chat-fixture.gguf";

    [Fact]
    public void Moving_the_same_portable_library_keeps_the_selected_model_and_its_user_origin()
    {
        string old = CreateRoot("before");
        string initial = CreateModel(old);
        Environment.SetEnvironmentVariable(CorporateMode.EnvironmentVariable, "1");
        PaRuXDataRoot.UseForTests(old);
        LocalAiPaths.SetRoleOverride("standard", initial);
        var config = LocalAiPaths.ExportBackupConfig(old);
        var stored = JsonSerializer.Deserialize<Dictionary<string, string>>(config["role-overrides"])!["standard"];
        Assert.True(CorporatePortableRolePin.IsToken(stored));
        Assert.DoesNotContain(old, stored);
        Assert.Equal(RoleOverrideOrigin.User, LocalAiPaths.GetRoleOverrideOrigin("standard"));

        string moved = Path.Combine(_fixture.FullName, "after");
        Directory.Move(old, moved);
        string replacementOnOldDisk = CreateModel(CreateRoot("before"));
        PaRuXDataRoot.UseForTests(moved);

        string expected = Path.Combine(moved, "models", Model);
        Assert.NotEqual(replacementOnOldDisk, LocalAiPaths.GetRoleOverride("standard"));
        Assert.Equal(expected, LocalAiPaths.GetRoleOverride("standard"));
        Assert.Equal(expected, LocalAiPaths.GetRoleModelPathOrNull("standard"));
        Assert.Equal(RoleOverrideOrigin.User, LocalAiPaths.GetRoleOverrideOrigin("standard"));
        Assert.False(LocalAiPaths.CorporatePortableChatPinUnavailable());
        Assert.Equal(config["role-overrides"], LocalAiPaths.ExportBackupConfig(moved)["role-overrides"]);
        Assert.False(File.Exists(Path.Combine(old, "models", CorporatePortableRolePin.MarkerName)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Restored_role_never_rebinds_by_basename_to_a_different_library(bool hasItsOwnMarker)
    {
        Environment.SetEnvironmentVariable(CorporateMode.EnvironmentVariable, "1");
        string original = CreateRoot("original");
        PaRuXDataRoot.UseForTests(original);
        LocalAiPaths.SetRoleOverride("standard", CreateModel(original));
        Dictionary<string, string> backup = LocalAiPaths.ExportBackupConfig(original);
        Assert.DoesNotContain(CorporatePortableRolePin.MarkerName, backup.Keys);
        Assert.DoesNotContain(backup.Keys, key => key.Contains("library-identity", StringComparison.Ordinal));

        string different = CreateRoot("different");
        string model = CreateModel(different);
        string marker = Path.Combine(different, "models", CorporatePortableRolePin.MarkerName);
        if (hasItsOwnMarker)
            Assert.NotNull(CorporatePortableRolePin.EncodeManagedChoice(Path.Combine(different, "models"), model));
        byte[]? independentMarker = hasItsOwnMarker ? File.ReadAllBytes(marker) : null;
        PaRuXDataRoot.UseForTests(different);
        LocalAiPaths.ImportBackupConfig(backup, different);

        Assert.Null(LocalAiPaths.GetRoleOverride("standard"));
        Assert.Null(LocalAiPaths.GetRoleModelPathOrNull("standard"));
        Assert.True(LocalAiPaths.CorporatePortableChatPinUnavailable());
        Assert.True(LocalAiPaths.HasRecordedRoleOverride("standard"));
        Assert.Equal(RoleOverrideOrigin.User, LocalAiPaths.GetRoleOverrideOrigin("standard"));
        Assert.Equal("manual_pin_role_override", LocalAiPaths.UserRoleOverridePinReason("standard"));
        Assert.False(LocalAiPaths.TrySetAutoAssignedRoleOverride("standard", model, out string? reason));
        Assert.Equal("user_override_kept", reason);
        Assert.Equal(backup["role-overrides"], LocalAiPaths.ExportBackupConfig(different)["role-overrides"]);
        if (independentMarker is null) Assert.False(File.Exists(marker));
        else Assert.Equal(independentMarker, File.ReadAllBytes(marker));
    }

    [Fact]
    public void A_missing_redirection_or_changed_length_cannot_resolve_to_another_file()
    {
        string root = CreateRoot("source");
        string path = CreateModel(root);
        string models = Path.Combine(root, "models");
        string value = Assert.IsType<string>(CorporatePortableRolePin.EncodeManagedChoice(models, path));
        Assert.Equal(path, CorporatePortableRolePin.Resolve(models, value));
        Assert.Null(CorporatePortableRolePin.Resolve(models, value.Replace(Model, "../external.gguf")));
        using (var changed = File.OpenWrite(path)) changed.SetLength(changed.Length + 1);
        Assert.Null(CorporatePortableRolePin.Resolve(models, value));
        File.Delete(path);
        if (OperatingSystem.IsLinux())
        {
            string target = CreateModel(CreateRoot("other"));
            File.CreateSymbolicLink(path, target);
            Assert.Null(CorporatePortableRolePin.Resolve(models, value));
            Assert.Throws<InvalidDataException>(() => CorporatePortableRolePin.EncodeManagedChoice(models, path));
        }
    }

    [Fact]
    public void Legacy_absolute_and_standard_assignments_are_not_silently_converted()
    {
        string root = CreateRoot("legacy");
        string path = CreateModel(root);
        PaRuXDataRoot.UseForTests(root);
        Environment.SetEnvironmentVariable(CorporateMode.EnvironmentVariable, null);
        LocalAiPaths.SetRoleOverride("standard", path);
        Environment.SetEnvironmentVariable(CorporateMode.EnvironmentVariable, "1");
        Assert.Equal(path, LocalAiPaths.GetRoleOverride("standard"));
        Assert.Equal(RoleOverrideOrigin.User, LocalAiPaths.GetRoleOverrideOrigin("standard"));
        Assert.False(File.Exists(Path.Combine(root, "models", CorporatePortableRolePin.MarkerName)));
    }

    private string CreateRoot(string name)
    {
        string path = Path.Combine(_fixture.FullName, name);
        Directory.CreateDirectory(Path.Combine(path, "models"));
        return path;
    }

    private static string CreateModel(string root)
    {
        string path = Path.Combine(root, "models", Model);
        using var file = File.Create(path);
        file.Write("GGUF"u8);
        file.SetLength(64 * 1024);
        return path;
    }

    public void Dispose()
    {
        PaRuXDataRoot.UseForTests(_priorData);
        Environment.SetEnvironmentVariable(CorporateMode.EnvironmentVariable, _priorMode);
        _fixture.Delete(recursive: true);
    }
}
