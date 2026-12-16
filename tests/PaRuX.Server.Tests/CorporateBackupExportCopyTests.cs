using System.IO.Compression;
using System.Security.AccessControl;
using System.Security.Principal;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CorporateBackupExportCopyTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("parux-private-backup-");
    private static readonly DateTime Utc = new(2026, 12, 14, 11, 0, 0, DateTimeKind.Utc);
    private static readonly Guid Nonce = new("731d9493-5046-42db-9bbb-5d22f70e4d14");
    private const string Name = "parux-backup-20261214T110000Z-731d9493504642db9bbb5d22f70e4d14";
    private CorporateBackupExportCopy.Destination Destination => Assert.IsType<CorporateBackupExportCopy.Destination>(
        CorporateBackupExportCopy.ObserveFolder(_root.FullName));

    [Fact]
    public async Task Publishes_one_private_new_copy_of_the_exact_admitted_ZIP_bytes()
    {
        byte[] zip = Zip("this is a synthetic manifest");
        int reads = 0;
        var name = await CorporateBackupExportCopy.PrepareAndSaveAsync(Destination,
            _ => { reads++; return Task.FromResult(zip); }, Utc, Nonce, () => true, default);

        Assert.Equal(Name + ".zip", name);
        Assert.Equal(1, reads);
        string published = Path.Combine(_root.FullName, name!);
        Assert.Equal(zip, File.ReadAllBytes(published));
        Assert.Single(_root.GetFileSystemInfos());
        using var archived = ZipFile.OpenRead(published);
        using var member = new StreamReader(Assert.Single(archived.Entries).Open());
        Assert.Equal("this is a synthetic manifest", await member.ReadToEndAsync());
        if (OperatingSystem.IsWindows())
        {
            // Inspect the final name after the move, not just the temporary file
            // or the intended ACL. Never emit account SIDs if this fails.
            FileSecurity acl = new FileInfo(published).GetAccessControl(AccessControlSections.Access);
            Assert.True(acl.AreAccessRulesProtected, "The published ZIP permits inherited access.");
            using var identity = WindowsIdentity.GetCurrent();
            SecurityIdentifier user = identity.User ?? throw new InvalidOperationException("No current-user SID.");
            var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
            FileSystemAccessRule[] rules = acl.GetAccessRules(includeExplicit: true, includeInherited: true,
                targetType: typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().ToArray();
            Assert.True(rules.All(rule => !rule.IsInherited
                && rule.AccessControlType == AccessControlType.Allow
                && rule.FileSystemRights == FileSystemRights.FullControl
                && (rule.IdentityReference.Equals(user) || rule.IdentityReference.Equals(system))),
                "The published ZIP contains an unexpected access rule.");
            Assert.True(rules.Any(rule => rule.IdentityReference.Equals(user))
                && rules.Any(rule => rule.IdentityReference.Equals(system)),
                "The published ZIP lacks an expected explicit access grant.");
        }
        else
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(published));
        }
    }

    [Fact]
    public async Task An_existing_same_name_ZIP_keeps_its_original_bytes_and_the_new_stage_is_removed()
    {
        string output = Path.Combine(_root.FullName, Name + ".zip");
        byte[] previous = Zip("original backup");
        File.WriteAllBytes(output, previous);
        await Assert.ThrowsAsync<IOException>(() => CorporateBackupExportCopy.SaveCopyAsync(
            Destination, Zip("new backup"), Utc, Nonce, () => true, default));
        Assert.Equal(previous, File.ReadAllBytes(output));
        Assert.False(File.Exists(Path.Combine(_root.FullName, Name + ".partial")));
    }

    [Theory]
    [InlineData("bad-framing")]
    [InlineData("bad-count")]
    [InlineData("retired")]
    public async Task Stream_failure_does_not_publish_or_retain_its_own_partial(string scenario)
    {
        bool owns = true;
        async Task<long> Write(Stream stage, CancellationToken ct)
        {
            await stage.WriteAsync(Zip("synthetic staged bytes"), ct);
            if (scenario == "bad-framing") throw new IOException("synthetic refusal");
            if (scenario == "retired") owns = false;
            return scenario == "bad-count" ? stage.Length + 1 : stage.Length;
        }
        var task = CorporateBackupExportCopy.SaveStreamedCopyAsync(Destination, Write, Utc, Nonce, () => owns, default);
        if (scenario == "bad-framing") await Assert.ThrowsAsync<IOException>(() => task);
        else Assert.Null(await task);
        Assert.Empty(_root.GetFileSystemInfos());
    }

    [Fact]
    public async Task A_stage_name_collision_never_truncates_or_deletes_the_existing_partial()
    {
        string stage = Path.Combine(_root.FullName, Name + ".partial");
        File.WriteAllText(stage, "independent staged bytes");
        await Assert.ThrowsAsync<IOException>(() => CorporateBackupExportCopy.SaveCopyAsync(
            Destination, Zip("new backup"), Utc, Nonce, () => true, default));
        Assert.Equal("independent staged bytes", File.ReadAllText(stage));
        Assert.Single(_root.GetFiles());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Retiring_the_view_or_cancelling_during_the_admitted_read_produces_no_file(bool cancel)
    {
        using var lifetime = new CancellationTokenSource();
        bool owns = true;
        var result = await CorporateBackupExportCopy.PrepareAndSaveAsync(Destination, _ =>
        {
            if (cancel) lifetime.Cancel(); else owns = false;
            return Task.FromResult(Zip("late fixture archive"));
        }, Utc, Nonce, () => owns, lifetime.Token);

        Assert.Null(result);
        Assert.Empty(_root.GetFileSystemInfos());
    }

    [Fact]
    public async Task A_retired_view_after_writing_the_stage_cannot_publish()
    {
        string staging = Path.Combine(_root.FullName, Name + ".partial");
        Assert.Null(await CorporateBackupExportCopy.SaveCopyAsync(
            Destination, Zip("staged fixture"), Utc, Nonce, () => !File.Exists(staging) || new FileInfo(staging).Length == 0, default));
        Assert.Empty(_root.GetFileSystemInfos());
    }

    [Theory]
    [InlineData("changed before read")]
    [InlineData("changed during read")]
    public async Task An_unavailable_named_folder_is_not_recreated_or_used_for_preparation(string changed)
    {
        string selected = Directory.CreateDirectory(Path.Combine(_root.FullName, "selected")).FullName;
        var destination = Assert.IsType<CorporateBackupExportCopy.Destination>(CorporateBackupExportCopy.ObserveFolder(selected));
        string moved = Path.Combine(_root.FullName, "moved");
        if (changed == "changed before read") Directory.Move(selected, moved);
        int reads = 0;
        var result = await CorporateBackupExportCopy.PrepareAndSaveAsync(destination, _ =>
        {
            reads++;
            Directory.Move(selected, moved);
            return Task.FromResult(Zip("synthetic staged response"));
        }, Utc, Nonce, () => true, default);
        Assert.Null(result);
        Assert.Equal(changed == "changed before read" ? 0 : 1, reads);
        Assert.False(Directory.Exists(selected));
        Assert.Empty(Directory.GetFileSystemEntries(moved));
    }

    [Fact]
    public void Refuses_nonordinary_destinations_before_any_archive_is_requested()
    {
        Assert.Null(CorporateBackupExportCopy.ObserveFolder("relative"));
        Assert.Null(CorporateBackupExportCopy.ObserveFolder(Path.Combine(_root.FullName, "missing")));
        string regularFile = Path.Combine(_root.FullName, "not-a-folder");
        File.WriteAllText(regularFile, "fixture");
        Assert.Null(CorporateBackupExportCopy.ObserveFolder(regularFile));
        if (OperatingSystem.IsWindows())
        {
            Assert.Null(CorporateBackupExportCopy.ObserveFolder(@"\\example.invalid\share"));
            Assert.Null(CorporateBackupExportCopy.ObserveFolder(@"\\?\C:\fixture"));
        }
        else
        {
            string target = Directory.CreateDirectory(Path.Combine(_root.FullName, "target")).FullName;
            string redirect = Path.Combine(_root.FullName, "redirect");
            Directory.CreateSymbolicLink(redirect, target);
            Assert.Null(CorporateBackupExportCopy.ObserveFolder(redirect));
            Assert.Empty(Directory.GetFileSystemEntries(target));
        }
    }

    [Fact]
    public async Task A_failed_admitted_archive_read_never_creates_any_destination_file()
    {
        await Assert.ThrowsAsync<IOException>(() => CorporateBackupExportCopy.PrepareAndSaveAsync(
            Destination, _ => Task.FromException<byte[]>(new IOException("fixture read failure")),
            Utc, Nonce, () => true, default));
        Assert.Empty(_root.GetFileSystemInfos());
    }

    [Fact]
    public void Corporate_settings_use_the_new_copy_path_without_repurposing_standard_save_or_restore()
    {
        const string relative = "src/PaRuX.App/Views/SettingsView.xaml.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        int a = view.IndexOf("private async void ExportBackup_Click(", StringComparison.Ordinal);
        int b = view.IndexOf("private async Task ExportCorporateBackupCopyAsync()", a, StringComparison.Ordinal);
        int c = view.IndexOf("private async void ExportAllChats_Click(", b, StringComparison.Ordinal);
        Assert.True(a >= 0 && b > a && c > b);
        Assert.Contains("if (CorporateMode.IsActive)", view[a..b]);
        Assert.Contains("new FileSavePicker", view[a..b]);
        string corporate = view[b..c];
        Assert.Contains("new FolderPicker", corporate);
        Assert.Contains("destination, BackupClient.Current.ExportToStageAsync,", corporate);
        Assert.Contains("CorporateBackupExportCopy.SaveStreamedCopyAsync", corporate);
        Assert.DoesNotContain("BackupClient.Current.ExportAsync", corporate);
        Assert.Contains("if (!OwnsVisit()) return;", corporate);
        Assert.DoesNotContain("WriteBytesAsync", corporate);
        Assert.DoesNotContain("+ folder.Path", corporate);
        Assert.DoesNotContain("ex.Message", corporate);
        Assert.Contains("""if (_selectedSettingsCategory == "Data" && category != "Data") RetireCorporateBackupExport();""", view);
    }

    private static byte[] Zip(string text)
    {
        using var bytes = new MemoryStream();
        using (var archive = new ZipArchive(bytes, ZipArchiveMode.Create, leaveOpen: true))
        using (var member = new StreamWriter(archive.CreateEntry("manifest.json").Open()))
            member.Write(text);
        return bytes.ToArray();
    }

    public void Dispose() => _root.Delete(recursive: true);
}
