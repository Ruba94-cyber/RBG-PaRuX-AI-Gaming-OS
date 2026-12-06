using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CorporateTempFilesTests : IDisposable
{
    private readonly string _work = Path.Combine(Path.GetTempPath(), "parux-corptmp-" + Guid.NewGuid().ToString("N"));

    private readonly CorporateTempFiles.Workspace _workspace = new();

    public void Dispose()
    {
        _workspace.Dispose();
        try { Directory.Delete(_work, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    [Fact]
    public void Corporate_scratch_lives_under_the_data_root_and_other_editions_keep_the_os_temp()
    {
        string data = Path.Combine(_work, "PaRuXData");
        string osTemp = Path.Combine(_work, "os-temp");

        Assert.Equal(Path.Combine(data, "tmp"), CorporateTempFiles.ResolveRoot(true, data, osTemp));
        Assert.Equal(osTemp, CorporateTempFiles.ResolveRoot(false, data, osTemp));
    }

    [Fact]
    public void Sweep_removes_known_stage_directories_and_preserves_unrelated_contents()
    {
        string root = Path.Combine(_work, "PaRuXData", "tmp");
        string leftover = Path.Combine(root, "parux-att-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(leftover);
        File.WriteAllText(Path.Combine(leftover, "secret.docx"), "x");
        string note = Path.Combine(root, "parux-backup-stray.zip");
        File.WriteAllText(note, "keep");
        string unknown = Directory.CreateDirectory(Path.Combine(root, "parux-att-incomplete-name")).FullName;
        File.WriteAllText(Path.Combine(unknown, "keep.txt"), "keep");

        Assert.Equal(root, _workspace.PrepareCorporateRoot(Directory.GetParent(root)!.FullName, _ => true));

        Assert.True(Directory.Exists(root));
        Assert.False(Directory.Exists(leftover));
        Assert.Equal("keep", File.ReadAllText(note));
        Assert.Equal("keep", File.ReadAllText(Path.Combine(unknown, "keep.txt")));
    }

    [Fact]
    public void An_admitted_missing_folder_is_created_before_protection()
    {
        string root = Path.Combine(_work, "fresh", "tmp");
        Assert.Equal(root, _workspace.PrepareCorporateRoot(Directory.GetParent(root)!.FullName, _ => true));
        Assert.True(Directory.Exists(root));
    }

    [Fact]
    public void Refused_protection_preserves_residue_and_a_successful_retry_sweeps_only_after_protection()
    {
        string data = Path.Combine(_work, "PaRuXData");
        string root = Directory.CreateDirectory(Path.Combine(data, "tmp")).FullName;
        string residue = Directory.CreateDirectory(Path.Combine(root, "parux-backup-" + Guid.NewGuid().ToString("N"))).FullName;
        string content = Path.Combine(residue, "temp.bin");
        File.WriteAllText(content, "disposable fixture");

        UnauthorizedAccessException error = Assert.Throws<UnauthorizedAccessException>(() =>
            _workspace.PrepareCorporateRoot(data, path =>
            {
                Assert.Equal(root, path);
                Assert.True(File.Exists(content));
                return false;
            }));
        Assert.Equal(CorporateTempFiles.ProtectionFailureMessage, error.Message);
        Assert.True(File.Exists(content));

        Assert.Equal(root, _workspace.PrepareCorporateRoot(data, path =>
        {
            Assert.Equal(root, path);
            Assert.True(File.Exists(content));
            return true;
        }));
        Assert.False(File.Exists(content));
    }

    [Fact]
    public void Earlier_success_does_not_allow_checkout_after_protection_fails()
    {
        string data = Path.Combine(_work, "PaRuXData");
        string root = _workspace.PrepareCorporateRoot(data, _ => true);
        string active = Path.Combine(root, "active.txt");
        File.WriteAllText(active, "not crash residue");
        Assert.Equal(root, _workspace.PrepareCorporateRoot(data, _ => true));
        Assert.True(File.Exists(active));

        UnauthorizedAccessException error = Assert.Throws<UnauthorizedAccessException>(() =>
            _workspace.PrepareCorporateRoot(data, _ => throw new IOException(active)));
        Assert.Equal(CorporateTempFiles.ProtectionFailureMessage, error.Message);
        Assert.True(File.Exists(active));
    }

    [Fact]
    public void A_file_instead_of_the_scratch_directory_fails_without_invoking_protection()
    {
        string data = Directory.CreateDirectory(Path.Combine(_work, "PaRuXData")).FullName;
        string obstruction = Path.Combine(data, "tmp");
        File.WriteAllText(obstruction, "disposable fixture");

        var error = Assert.Throws<UnauthorizedAccessException>(() =>
            _workspace.PrepareCorporateRoot(data, _ => throw new InvalidOperationException("Protector must not run.")));
        Assert.Equal(CorporateTempFiles.ProtectionFailureMessage, error.Message);
        Assert.Equal("disposable fixture", File.ReadAllText(obstruction));
    }

    [Fact]
    public void Second_workspace_cannot_sweep_active_stages_but_can_claim_after_release()
    {
        string data = Path.Combine(_work, "PaRuXData");
        string root = _workspace.PrepareCorporateRoot(data, _ => true);
        string activeDir = Directory.CreateDirectory(Path.Combine(root, "parux-restore-" + Guid.NewGuid().ToString("N"))).FullName;
        string activeFile = Path.Combine(activeDir, "active.txt");
        File.WriteAllText(activeFile, "keep until owner exits");
        using var second = new CorporateTempFiles.Workspace();
        var error = Assert.Throws<UnauthorizedAccessException>(() => second.PrepareCorporateRoot(data, _ => true));
        Assert.Equal(CorporateTempFiles.WorkspaceBusyMessage, error.Message);
        Assert.Equal("keep until owner exits", File.ReadAllText(activeFile));

        _workspace.Dispose();
        Assert.Equal(root, second.PrepareCorporateRoot(data, _ => true));
        Assert.False(Directory.Exists(activeDir));
    }

    [Fact]
    public void Incompatible_workspace_receipt_preserves_user_bytes_and_does_not_sweep()
    {
        string data = Path.Combine(_work, "PaRuXData");
        string root = Directory.CreateDirectory(Path.Combine(data, "tmp")).FullName;
        string stage = Directory.CreateDirectory(Path.Combine(root, "parux-att-" + Guid.NewGuid().ToString("N"))).FullName;
        string occupied = Path.Combine(root, ".parux-workspace-lease");
        File.WriteAllText(occupied, "do not replace");
        var error = Assert.Throws<UnauthorizedAccessException>(() => _workspace.PrepareCorporateRoot(data, _ => true));
        Assert.Equal(CorporateTempFiles.WorkspaceBusyMessage, error.Message);
        Assert.Equal("do not replace", File.ReadAllText(occupied));
        Assert.True(Directory.Exists(stage));
    }

    [Theory]
    [InlineData("Knowledge", "DocumentContainerExtractors.cs")]
    [InlineData("Knowledge", "LegacyOfficeExtractors.cs")]
    [InlineData("", "BackupService.cs")]
    public void Attachment_and_backup_staging_use_the_corporate_aware_root(string subfolder, string file)
    {
        string path = Path.Combine(new[] { RepoRoot(), "src", "PaRuX.Server" }.Concat(subfolder.Length == 0 ? Array.Empty<string>() : new[] { subfolder }).Append(file).ToArray());
        string source = File.ReadAllText(path);
        Assert.DoesNotContain("Path.GetTempPath()", source, StringComparison.Ordinal);
        Assert.Contains("CorporateTempFiles.Root", source, StringComparison.Ordinal);
    }

    private static string RepoRoot()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln")))
            root = root.Parent;
        Assert.NotNull(root);
        return root!.FullName;
    }
}
