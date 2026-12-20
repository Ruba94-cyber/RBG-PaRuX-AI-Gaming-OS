using System.IO.Compression;
using System.Net;
using Microsoft.AspNetCore.Http;
using PaRuX.Contracts;
using PaRuX.Server.Knowledge;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CorporateHumanInstallationBootstrapTests
{
    private const string OwnerIdentity = "fixture-local-owner";

    [Fact]
    public void Reviewed_setup_persists_one_protected_anchor_without_creating_a_vault_or_enabling_an_account()
    {
        using var sandbox = new Sandbox();
        var owner = Principal("desktop");
        var bootstrap = sandbox.Open();
        Assert.Equal(CorporateHumanInstallationState.Unconfigured, bootstrap.ReviewAccounts(owner).State);
        var review = Assert.IsType<CorporateHumanInstallationBootstrap.SetupReview>(bootstrap.ReviewSetup(owner));
        Assert.False(Directory.Exists(sandbox.IdentityRoot));
        Assert.False(File.Exists(Path.Combine(sandbox.Server, CorporateHumanInstallationBootstrap.SetupLockFile)));
        Assert.Equal(CorporateHumanSetupOutcome.Published, bootstrap.PublishReviewedSetup(owner, review));
        Assert.Equal(CorporateHumanSetupOutcome.ReviewChanged, bootstrap.PublishReviewedSetup(owner, review));
        Assert.Null(sandbox.Open().ReviewSetup(owner));

        Assert.Equal(CorporateHumanInstallationState.BootstrapReady, sandbox.Open().ReviewAccounts(owner).State);
        Assert.True(File.Exists(sandbox.Anchor));
        Assert.Empty(Directory.GetFileSystemEntries(sandbox.Vault));
        Assert.Empty(sandbox.Stages());
        string id = sandbox.ReadFixtureInstallationId();
        Assert.DoesNotContain(id, File.ReadAllText(sandbox.Anchor));

        // This is a separate explicit synthetic vault action, never an effect of
        // reviewing or publishing installation setup.
        var vault = new CorporateHumanAccountVault(sandbox.Vault, id, sandbox.Protector, () => true);
        Assert.Equal(CorporateHumanVaultOutcome.Applied, vault.Initialize(owner));
        var result = vault.Enroll(owner, new(id, 0), "Named Synthetic Fixture", CorporateHumanRole.Viewer, "synthetic enrollment phrase");
        Assert.Equal(CorporateHumanVaultOutcome.Applied, result.Outcome);
        var status = sandbox.Open().ReviewAccounts(owner);
        Assert.Equal(CorporateHumanInstallationState.ReviewedAccounts, status.State);
        Assert.False(Assert.Single(status.Accounts!.Accounts).Value.Enabled);
        Assert.Equal(id, status.Accounts.InstallationId);
    }

    [Theory]
    [InlineData("browser", "127.0.0.1", true)]
    [InlineData("paired", "127.0.0.1", true)]
    [InlineData("desktop", "192.0.2.1", true)]
    [InlineData("desktop", "127.0.0.1", false)]
    public void Desktop_transport_and_corporate_profile_must_both_be_current(
        string principal, string remote, bool corporate)
    {
        using var sandbox = new Sandbox();
        var owner = Principal("desktop");
        var approved = sandbox.Open();
        var valid = approved.ReviewSetup(owner)!;
        var actor = Principal(principal, remote);
        var denied = sandbox.Open(corporate: () => corporate);
        Assert.Null(denied.ReviewSetup(actor));
        Assert.Equal(CorporateHumanInstallationState.Denied, denied.ReviewAccounts(actor).State);
        Assert.Equal(CorporateHumanSetupOutcome.Denied, denied.PublishReviewedSetup(actor, valid));
        Assert.False(Directory.Exists(sandbox.IdentityRoot));
        Assert.Equal(CorporateHumanSetupOutcome.Published, approved.PublishReviewedSetup(owner, valid));
        Assert.Equal(CorporateHumanInstallationState.Denied, denied.ReviewAccounts(actor).State);
    }

    [Fact]
    public void Windows_package_binary_updates_keep_the_same_durable_package_parent()
    {
        using var sandbox = new Sandbox();
        string app = Path.Combine(sandbox.Package, "app");
        string first = Directory.CreateDirectory(Path.Combine(app, "v1", "PaRuX.Server")).FullName;
        string replacement = Directory.CreateDirectory(Path.Combine(app, "v2", "PaRuX.Server")).FullName;
        File.WriteAllText(Path.Combine(app, CorporateMode.MarkerFileName), "synthetic edition marker");
        string stableServer = Directory.CreateDirectory(Path.Combine(sandbox.Package, "PaRuXData", "server")).FullName;
        Assert.Equal(sandbox.Package, CorporateHumanInstallationBootstrap.FindStablePackageParent(first, stableServer));
        Assert.Equal(sandbox.Package, CorporateHumanInstallationBootstrap.FindStablePackageParent(replacement, stableServer));
        Assert.Null(CorporateHumanInstallationBootstrap.FindStablePackageParent(replacement, sandbox.Server));
        Assert.False(Directory.Exists(Path.Combine(app, "PaRuXData")));
    }

    [Fact]
    public void Passive_factory_cannot_trigger_the_lazy_core_data_root_setup()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        string bootstrap = File.ReadAllText(Path.Combine(root.FullName, "src", "PaRuX.Server", "CorporateHumanInstallationBootstrap.cs"));
        int a = bootstrap.IndexOf("ForCurrentWindowsInstallation()", StringComparison.Ordinal);
        string factory = bootstrap[a..bootstrap.IndexOf("FindStablePackageParent(string", a, StringComparison.Ordinal)];
        Assert.Contains("PaRuXDataRoot.ReadResolvedPath()", factory);
        Assert.DoesNotContain("ServerState.StateDirectory", factory);
        Assert.DoesNotContain("PaRuXDataRoot.Path", factory);
        string data = File.ReadAllText(Path.Combine(root.FullName, "src", "PaRuX.Contracts", "PaRuXDataRoot.cs"));
        Assert.Contains("ReadResolvedPath() => Volatile.Read(ref _resolved);", data);
        int createLatch = bootstrap.IndexOf("private static FileStream OpenSetupLatch", StringComparison.Ordinal);
        string latch = bootstrap[createLatch..bootstrap.IndexOf("private static void RestrictNewDirectory", createLatch, StringComparison.Ordinal)];
        Assert.Contains("FileMode.Open, FileAccess.ReadWrite, FileShare.None", latch);
        Assert.Contains("acl.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);", latch);
        Assert.Contains("new FileInfo(path).Create(FileMode.CreateNew, FileSystemRights.FullControl, FileShare.None,", latch);
        Assert.DoesNotContain("FileMode.OpenOrCreate", latch);
    }

    [Fact]
    public void Owner_change_moved_package_or_copied_anchor_with_the_same_protector_remains_unconfirmed()
    {
        using var installed = new Sandbox();
        var owner = Principal("desktop");
        var first = installed.Open();
        Assert.Equal(CorporateHumanSetupOutcome.Published, first.PublishReviewedSetup(owner, first.ReviewSetup(owner)!));
        var differentOwner = installed.Open(readOwner: () => "another-fixture-owner");
        Assert.Equal(CorporateHumanInstallationState.IdentityOrLocationUnconfirmed, differentOwner.ReviewAccounts(owner).State);
        Assert.Null(differentOwner.ReviewSetup(owner));

        using var moved = new Sandbox();
        var movedPackage = installed.Open(package: moved.Package);
        Assert.Equal(CorporateHumanInstallationState.IdentityOrLocationUnconfirmed, movedPackage.ReviewAccounts(owner).State);
        Assert.Null(movedPackage.ReviewSetup(owner));

        Directory.CreateDirectory(moved.IdentityRoot);
        Directory.CreateDirectory(moved.Vault);
        Assert.True(LocalFileProtection.RestrictToCurrentUser(moved.IdentityRoot));
        Assert.True(LocalFileProtection.RestrictToCurrentUser(moved.Vault));
        File.Copy(installed.Anchor, moved.Anchor);
        Assert.True(LocalFileProtection.RestrictToCurrentUser(moved.Anchor));
        var copied = moved.Open(protector: installed.Protector);
        Assert.Equal(CorporateHumanInstallationState.IdentityOrLocationUnconfirmed, copied.ReviewAccounts(owner).State);
        Assert.Null(copied.ReviewSetup(owner));
        Assert.False(File.Exists(Path.Combine(moved.Vault, CorporateHumanAccountVault.FileName)));
    }

    [Fact]
    public void Reviews_cannot_be_replayed_by_another_instance_after_expiry_or_after_ownership_changes()
    {
        using var sandbox = new Sandbox();
        var owner = Principal("desktop");
        var clock = new FakeClock();
        string identity = OwnerIdentity;
        var first = sandbox.Open(readOwner: () => identity, clock: clock);
        var near = first.ReviewSetup(owner)!;
        Assert.Equal(CorporateHumanSetupOutcome.ReviewChanged, sandbox.Open(clock: clock).PublishReviewedSetup(owner, near));
        clock.Ticks = TimeSpan.FromMinutes(6).Ticks;
        Assert.Equal(CorporateHumanSetupOutcome.ReviewChanged, first.PublishReviewedSetup(owner, near));
        var next = first.ReviewSetup(owner)!;
        identity = "new-fixture-owner";
        Assert.Equal(CorporateHumanSetupOutcome.ReviewChanged, first.PublishReviewedSetup(owner, next));
        Assert.False(Directory.Exists(sandbox.IdentityRoot));
        Assert.Empty(sandbox.Stages());
    }

    [Fact]
    public void Shared_location_requires_explicit_provisioning_without_rewriting_permissions()
    {
        if (OperatingSystem.IsWindows()) return; // Windows DACL requires native acceptance.
        using var sandbox = new Sandbox();
        var owner = Principal("desktop");
        var mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead;
        File.SetUnixFileMode(sandbox.Server, mode);
        var bootstrap = sandbox.Open();
        Assert.Equal(CorporateHumanInstallationState.ProtectedLocationRequired, bootstrap.ReviewAccounts(owner).State);
        Assert.Null(bootstrap.ReviewSetup(owner));
        Assert.False(File.Exists(Path.Combine(sandbox.Server, CorporateHumanInstallationBootstrap.SetupLockFile)));
        Assert.False(Directory.Exists(sandbox.IdentityRoot));
        Assert.Equal(mode, File.GetUnixFileMode(sandbox.Server));
    }

    [Fact]
    public void Authority_loss_after_protection_removes_only_the_unpublished_stage_and_permits_fresh_review()
    {
        using var sandbox = new Sandbox();
        var owner = Principal("desktop");
        bool active = true;
        var first = sandbox.Open(corporate: () => active, protector: new AfterProtect(sandbox.Protector, () => active = false));
        var review = Assert.IsType<CorporateHumanInstallationBootstrap.SetupReview>(first.ReviewSetup(owner));
        Assert.Equal(CorporateHumanSetupOutcome.ReviewChanged, first.PublishReviewedSetup(owner, review));
        Assert.False(Directory.Exists(sandbox.IdentityRoot));
        Assert.Empty(sandbox.Stages());

        var again = sandbox.Open();
        Assert.Equal(CorporateHumanSetupOutcome.Published, again.PublishReviewedSetup(owner, again.ReviewSetup(owner)!));
    }

    [Fact]
    public async Task Competing_explicit_confirmations_never_replace_the_first_published_identity()
    {
        using var sandbox = new Sandbox();
        var owner = Principal("desktop");
        var first = sandbox.Open();
        var second = sandbox.Open();
        var left = first.ReviewSetup(owner)!;
        var right = second.ReviewSetup(owner)!;
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<CorporateHumanSetupOutcome> Publish(CorporateHumanInstallationBootstrap bootstrap,
            CorporateHumanInstallationBootstrap.SetupReview approval)
        {
            await start.Task;
            return bootstrap.PublishReviewedSetup(Principal("desktop"), approval);
        }
        var a = Task.Run(() => Publish(first, left));
        var b = Task.Run(() => Publish(second, right));
        start.SetResult();
        var outcomes = await Task.WhenAll(a, b);
        Assert.Single(outcomes, outcome => outcome == CorporateHumanSetupOutcome.Published);
        byte[] admitted = File.ReadAllBytes(sandbox.Anchor);
        Assert.Null(sandbox.Open().ReviewSetup(owner));
        Assert.Equal(admitted, File.ReadAllBytes(sandbox.Anchor));
        Assert.Empty(sandbox.Stages());
    }

    [Fact]
    public void Partial_bootstrap_and_orphan_vault_sidecar_are_not_setup_candidates()
    {
        using var sandbox = new Sandbox();
        var owner = Principal("desktop");
        Directory.CreateDirectory(sandbox.IdentityRoot);
        Assert.True(LocalFileProtection.RestrictToCurrentUser(sandbox.IdentityRoot));
        var first = sandbox.Open();
        Assert.Null(first.ReviewSetup(owner));
        Assert.Equal(CorporateHumanInstallationState.IdentityOrLocationUnconfirmed, first.ReviewAccounts(owner).State);
        Directory.Delete(sandbox.IdentityRoot);
        Assert.Equal(CorporateHumanSetupOutcome.Published, first.PublishReviewedSetup(owner, first.ReviewSetup(owner)!));
        string sidecar = Path.Combine(sandbox.Vault, CorporateHumanAccountVault.FileName + "-wal");
        File.WriteAllText(sidecar, "synthetic orphan sidecar");
        Assert.True(LocalFileProtection.RestrictToCurrentUser(sidecar));
        Assert.Equal(CorporateHumanInstallationState.IdentityOrLocationUnconfirmed, sandbox.Open().ReviewAccounts(owner).State);
        Assert.Null(sandbox.Open().ReviewSetup(owner));
    }

    [Theory]
    [InlineData("corporate-human-installation.v1")]
    [InlineData("CORPORATE-HUMAN-INSTALLATION.LOCK")]
    [InlineData("corporate-human-accounts.db")]
    [InlineData("corporate-human-accounts.db-wal")]
    [InlineData("corporate-human-accounts.db-shm")]
    [InlineData("corporate-human-accounts.db-journal")]
    public void Actual_portable_zip_admission_refuses_only_reserved_local_account_members(string name)
    {
        using var buffer = Zip(name);
        var refused = Assert.Throws<InvalidDataException>(() => BackupImportGuardMiddleware.EnsureRestorable(buffer, default));
        Assert.Equal("Corporate local account identity and credentials are not portable backup entries.", refused.Message);
        Assert.Equal(0, buffer.Position);
    }

    [Theory]
    [InlineData("notes-corporate-human-accounts.db")]
    [InlineData("corporate-human-installation.v1.notes")]
    [InlineData("settings.json")]
    public void Existing_unrelated_archive_members_are_not_newly_blocked(string name)
    {
        using var buffer = Zip(name);
        BackupImportGuardMiddleware.EnsureRestorable(buffer, default);
        Assert.Equal(0, buffer.Position);
    }

    [Fact]
    public async Task Actual_zip_writer_helpers_refuse_private_state_before_creating_an_archive_member()
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            var methods = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static;
            var writeFile = typeof(BackupService).GetMethod("WriteFileEntryAsync", methods)!;
            var writeJson = typeof(BackupService).GetMethod("WriteJsonEntryAsync", methods)!.MakeGenericMethod(typeof(string));
            var fileError = await Record.ExceptionAsync(() => (Task)writeFile.Invoke(null,
                [zip, CorporateHumanAccountVault.FileName, "fixture-not-opened", CancellationToken.None])!);
            var jsonError = await Record.ExceptionAsync(() => (Task)writeJson.Invoke(null,
                [zip, CorporateHumanInstallationBootstrap.AnchorFile, "synthetic anchor", CancellationToken.None])!);
            Assert.IsType<InvalidDataException>(fileError);
            Assert.IsType<InvalidDataException>(jsonError);
            await (Task)writeJson.Invoke(null, [zip, "settings.json", "ordinary fixture", CancellationToken.None])!;
        }

        buffer.Position = 0;
        using var written = new ZipArchive(buffer, ZipArchiveMode.Read);
        Assert.Equal("settings.json", Assert.Single(written.Entries).FullName);
    }

    [Fact]
    public void Backup_writer_and_non_http_restore_apply_the_same_exact_boundary_before_their_work()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        string source = File.ReadAllText(Path.Combine(root.FullName, "src", "PaRuX.Server", "BackupService.cs"));
        int a = source.IndexOf("private async Task<BackupImportResult> ImportCoreAsync(", StringComparison.Ordinal);
        int check = source.IndexOf("CorporateHumanInstallationBootstrap.RequirePortableBackupMember(entry.FullName)", a, StringComparison.Ordinal);
        int manifest = source.IndexOf("ReadManifestAsync(archive", a, StringComparison.Ordinal);
        Assert.True(a >= 0 && check > a && manifest > check);
        Assert.Equal(2, source.Split("ZipArchiveEntry entry = archive.CreateEntry(entryName, CompressionLevel.Optimal)",
            StringSplitOptions.None).Length - 1);
        Assert.Equal(2, source.Replace("\r\n", "\n").Split(
            "CorporateHumanInstallationBootstrap.RequirePortableBackupMember(entryName);\n        ZipArchiveEntry entry = archive.CreateEntry",
            StringSplitOptions.None).Length - 1);
    }

    private static MemoryStream Zip(string name)
    {
        var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            using (var manifest = zip.CreateEntry("manifest.json").Open()) manifest.Write("{\"formatVersion\":1}"u8);
            using (var candidate = zip.CreateEntry(name).Open()) candidate.Write("synthetic archive entry"u8);
        }
        stream.Position = 0;
        return stream;
    }

    private static HttpContext Principal(string principal, string ip = "127.0.0.1")
    {
        var ctx = new DefaultHttpContext();
        ctx.Connection.RemoteIpAddress = IPAddress.Parse(ip);
        ctx.Items["PaRuXOwner"] = principal;
        return ctx;
    }

    private sealed class FakeClock : TimeProvider
    {
        public long Ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Ticks;
    }

    private sealed class AfterProtect(ISecretProtector existing, Action callback) : ISecretProtector
    {
        public string Description => existing.Description;
        public string Protect(string purpose, string plaintext)
        {
            string blob = existing.Protect(purpose, plaintext);
            callback();
            return blob;
        }
        public string? Unprotect(string purpose, string blob) => existing.Unprotect(purpose, blob);
    }

    private sealed class Sandbox : IDisposable
    {
        private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("parux-corporate-installation-");
        public string Package => Path.Combine(_root.FullName, "package");
        public string Server => Path.Combine(Package, "data", "server");
        public string IdentityRoot => Path.Combine(Server, CorporateHumanInstallationBootstrap.LocalFolder);
        public string Anchor => Path.Combine(IdentityRoot, CorporateHumanInstallationBootstrap.AnchorFile);
        public string Vault => Path.Combine(IdentityRoot, CorporateHumanInstallationBootstrap.VaultFolder);

        public Sandbox()
        {
            Directory.CreateDirectory(Server);
            Assert.True(LocalFileProtection.RestrictToCurrentUser(Server));
        }

        public ISecretProtector Protector => OperatingSystem.IsWindows()
            ? new DpapiSecretProtector() : new FileKeySecretProtector(Server);
        public CorporateHumanInstallationBootstrap Open(string? package = null,
            Func<bool>? corporate = null, Func<string?>? readOwner = null,
            ISecretProtector? protector = null, TimeProvider? clock = null) =>
            new(package ?? Package, Server, protector ?? Protector, corporate ?? (() => true), readOwner ?? (() => OwnerIdentity), clock);
        public string[] Stages() => Directory.GetDirectories(Server, CorporateHumanInstallationBootstrap.LocalFolder + ".init-*");

        public string ReadFixtureInstallationId()
        {
            string path(string value) => OperatingSystem.IsWindows() ? value.ToUpperInvariant() : value;
            string purpose = "parux.corporate-human-installation.v1\0" + OwnerIdentity + "\0" + path(Package) + "\0" + path(Server);
            return Assert.IsType<string>(Protector.Unprotect(purpose, File.ReadAllText(Anchor)));
        }

        public void Dispose() => _root.Delete(recursive: true);
    }
}
