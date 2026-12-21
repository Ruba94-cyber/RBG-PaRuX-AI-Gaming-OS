using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.AspNetCore.Builder;
using PaRuX.Contracts;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed partial class CorporateNamedAccountReviewTests
{
    private const string NativeSynthetic = "PARUX_CORPORATE_NAMED_SYNTHETIC";
    private const string OfflineFixture = "PARUX_CORPORATE_NAMED_OFFLINE_FIXTURE";
    private const string ReparseFixture = "PARUX_CORPORATE_NAMED_REPARSE_FIXTURE";

    [OptInWindowsAcceptanceFact(NativeSynthetic, requiresOne: true)]
    public void NativeSyntheticProtectedInstallUsesDpapiAndRefusesWrongOwnerOrSharedAcl()
    {
        string sid = AssertNativeSyntheticHost();
        using var sandbox = new Sandbox(sid);
        var owner = Principal("desktop");
        Assert.IsType<PaRuX.Server.DpapiSecretProtector>(sandbox.Protector);
        Assert.True(CorporateHumanAccountVault.IsPrivateLocalPath(sandbox.Server, directory: true));
        _ = InitEnrollmentVault(sandbox);
        Assert.Equal(CorporateHumanInstallationState.ReviewedAccounts, sandbox.Open().ReviewAccounts(owner).State);

        var wrongOwner = new CorporateHumanInstallationBootstrap(sandbox.Package, sandbox.Server, sandbox.Protector,
            () => true, () => new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null).Value);
        Assert.Equal(CorporateHumanInstallationState.IdentityOrLocationUnconfirmed, wrongOwner.ReviewAccounts(owner).State);

        var directory = new DirectoryInfo(sandbox.Server);
        var acl = directory.GetAccessControl();
        var extra = new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null),
            FileSystemRights.ReadAndExecute, AccessControlType.Allow);
        acl.AddAccessRule(extra);
        directory.SetAccessControl(acl);
        try
        {
            Assert.False(CorporateHumanAccountVault.IsPrivateLocalPath(sandbox.Server, directory: true));
            Assert.Equal(CorporateHumanInstallationState.ProtectedLocationRequired, sandbox.Open().ReviewAccounts(owner).State);
            Assert.Null(sandbox.Open().ReviewSetup(owner));
        }
        finally
        {
            acl.RemoveAccessRuleSpecific(extra);
            directory.SetAccessControl(acl);
        }
        Assert.Equal(CorporateHumanInstallationState.ReviewedAccounts, sandbox.Open().ReviewAccounts(owner).State);
    }

    [OptInWindowsAcceptanceFact(NativeSynthetic, requiresOne: true)]
    public async Task NativeSyntheticNamedAccountLifecycleUsesReviewedRoutesAcrossCoreRestart()
    {
        string sid = AssertNativeSyntheticHost();
        using var sandbox = new Sandbox(sid);
        Assert.IsType<PaRuX.Server.DpapiSecretProtector>(sandbox.Protector);
        Assert.True(CorporateHumanAccountVault.IsPrivateLocalPath(sandbox.Server, directory: true));
        await RunReviewedNamedAccountLifecycleAsync(sandbox);
    }

    [OptInWindowsAcceptanceFact(NativeSynthetic, requiresOne: true)]
    public async Task NativeSyntheticNamedOperatorChecksHeldMiniLmAssetAndRevocationRefuses()
    {
        string sid = AssertNativeSyntheticHost();
        using var sandbox = new Sandbox(sid);
        var vault = InitEnrollmentVault(sandbox);
        var owner = Principal("desktop");
        var named = PromoteNamed(vault, sandbox, "Operator Fixture");
        _ = EnableNamed(vault, sandbox, "Viewer Fixture");
        string leaf = NativeSyntheticModelLeaf(sandbox);
        Directory.CreateDirectory(Path.GetDirectoryName(leaf)!);
        await using var app = WebApplication.CreateBuilder().Build();
        // Exercise the shipped observer. No injected filesystem substitute.
        app.MapCorporateNamedAccountReview(() => true, sandbox.Open, mapHumanSignIn: true);
        string viewerGrant = HumanReply(await SignInFromList(app, "Viewer Fixture")).Capability!;
        string operatorGrant = HumanReply(await SignInFromList(app, "Operator Fixture")).Capability!;
        Assert.Equal("unavailable", EmbeddingReply(await Embedding(app, EmbeddingRequest(viewerGrant))).State);
        Assert.Equal("unavailable", EmbeddingReply(await Embedding(app, EmbeddingRequest(new string('F', 64)))).State);
        Assert.Equal("missing", await Run(operatorGrant));
        NativeSyntheticSetLength(leaf, CorporateOfflineReadiness.MinimumMiniLmModelBytes - 1);
        Assert.Equal("incomplete", await Run(operatorGrant));
        NativeSyntheticSetLength(leaf, CorporateOfflineReadiness.MinimumMiniLmModelBytes);
        Assert.Equal("present", await Run(operatorGrant));
        Assert.Equal(CorporateOfflineReadiness.MinimumMiniLmModelBytes, new FileInfo(leaf).Length);
        var old = EmbeddingReply(await Embedding(app, EmbeddingRequest(operatorGrant)));
        Assert.Equal("ready", old.State);
        Assert.Equal(CorporateHumanVaultOutcome.Applied, vault.Revoke(owner, new(sandbox.InstallationId(), 5),
            named.Id, named.SessionGeneration).Outcome);
        Assert.Equal("unavailable", EmbeddingReply(await Embedding(app, EmbeddingRequest(operatorGrant, old.Review))).State);
        Assert.Equal(200, (await Read(app, owner)).Status);

        async Task<string> Run(string cap)
        {
            var review = EmbeddingReply(await Embedding(app, EmbeddingRequest(cap)));
            Assert.Equal("ready", review.State);
            var outcome = EmbeddingReply(await Embedding(app, EmbeddingRequest(cap, review.Review)));
            Assert.Null(outcome.Review);
            Assert.Equal("review-changed", EmbeddingReply(await Embedding(app, EmbeddingRequest(cap, review.Review))).State);
            return outcome.State;
        }
    }

    [OptInWindowsAcceptanceFact(NativeSynthetic, requiresOne: true)]
    public async Task NativeSyntheticNamedOperatorChecksOnlyConfiguredOfflineChatStarter()
    {
        string sid = AssertNativeSyntheticHost();
        using var sandbox = new Sandbox(sid);
        var vault = InitEnrollmentVault(sandbox);
        var owner = Principal("desktop");
        var named = PromoteNamed(vault, sandbox, "Operator Fixture");
        _ = EnableNamed(vault, sandbox, "Viewer Fixture");
        string models = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(sandbox.Server)!, "models")).FullName;
        const string leaf = "fixture-starter_Q4.gguf";
        string model = Path.Combine(models, leaf);
        string marker = Path.Combine(models, ".corporate-default-model");
        await using var app = WebApplication.CreateBuilder().Build();
        // Exercise the product route and its shipped native held-file observer.
        // The small synthetic header is not a loadable model and never starts inference.
        app.MapCorporateNamedAccountReview(() => true, sandbox.Open, mapHumanSignIn: true);
        string viewerGrant = HumanReply(await SignInFromList(app, "Viewer Fixture")).Capability!;
        string operatorGrant = HumanReply(await SignInFromList(app, "Operator Fixture")).Capability!;

        using (var decoy = new FileStream(Path.Combine(models, "fixture-decoy.gguf"), FileMode.CreateNew))
        {
            decoy.Write("GGUF"u8);
            decoy.SetLength(65536);
        }
        Assert.Equal("unavailable", (await Starter(viewerGrant)).State);
        Assert.Equal("missing", await Run());
        File.WriteAllText(marker, "folder/" + leaf);
        Assert.Equal("incomplete", await Run());
        File.WriteAllText(marker, leaf + "\r\n");
        Assert.Equal("missing", await Run());
        NativeSyntheticSetLength(model, 65536);
        Assert.Equal("incomplete", await Run());
        using (var file = new FileStream(model, FileMode.Open, FileAccess.Write, FileShare.None))
            file.Write("GGUF"u8);
        var embedding = EmbeddingReply(await Embedding(app, EmbeddingRequest(operatorGrant)));
        Assert.Equal("ready", embedding.State);
        Assert.Equal("review-changed", (await Starter(operatorGrant, embedding.Review)).State);
        Assert.Equal("present", await Run());
        Assert.Equal(65536L, new FileInfo(model).Length);
        Assert.Equal(leaf + "\r\n", File.ReadAllText(marker));

        var pending = await Starter(operatorGrant);
        Assert.Equal("ready", pending.State);
        Assert.Equal(CorporateHumanVaultOutcome.Applied, vault.Revoke(owner, new(sandbox.InstallationId(), vault.ReadReviewedAccounts(owner)!.Revision),
            named.Id, named.SessionGeneration).Outcome);
        Assert.Equal("unavailable", (await Starter(operatorGrant, pending.Review)).State);
        Assert.Equal(200, (await Read(app, owner)).Status);

        async Task<CorporateNamedEmbeddingAssetCheck> Starter(string cap, string? review = null)
        {
            var ctx = Principal("desktop");
            var result = await Post(app, CorporateNamedEmbeddingAssetCheck.ChatStarterRoute,
                EmbeddingRequest(cap, review), ctx);
            return EmbeddingReply((result.Status, result.Body, ctx.Response.Headers.CacheControl.ToString()));
        }

        async Task<string> Run()
        {
            var review = await Starter(operatorGrant);
            Assert.Equal("ready", review.State);
            var outcome = await Starter(operatorGrant, review.Review);
            Assert.Null(outcome.Review);
            Assert.Equal("review-changed", (await Starter(operatorGrant, review.Review)).State);
            return outcome.State;
        }
    }

    [OptInWindowsAcceptanceFact(OfflineFixture, requiresOne: true)]
    public void NativeSyntheticHeldMiniLmProbeRefusesOfflineAttributedFile()
    {
        string sid = AssertNativeSyntheticHost();
        using var sandbox = new Sandbox(sid);
        string leaf = NativeSyntheticModelLeaf(sandbox);
        Directory.CreateDirectory(Path.GetDirectoryName(leaf)!);
        NativeSyntheticSetLength(leaf, CorporateOfflineReadiness.MinimumMiniLmModelBytes);
        string data = Path.GetDirectoryName(sandbox.Server)!;
        Assert.Equal("present", LocalDepthPackStorage.ObserveCorporateMiniLmFile(data, default));
        var original = File.GetAttributes(leaf);
        try
        {
            // This local synthetic NTFS flag tests the observer's refusal.
            // No placeholder, sync provider or real cloud path is configured.
            File.SetAttributes(leaf, original | FileAttributes.Offline);
            Assert.True((File.GetAttributes(leaf) & FileAttributes.Offline) != 0);
            Assert.Equal("unconfirmed", LocalDepthPackStorage.ObserveCorporateMiniLmFile(data, default));
        }
        finally { File.SetAttributes(leaf, original); }
        Assert.Equal("present", LocalDepthPackStorage.ObserveCorporateMiniLmFile(data, default));
    }

    [OptInWindowsAcceptanceFact(ReparseFixture, requiresOne: true)]
    public void NativeSyntheticHeldMiniLmProbeRefusesLeafAndAncestorReparse()
    {
        string sid = AssertNativeSyntheticHost();
        using var sandbox = new Sandbox(sid);
        string data = Path.GetDirectoryName(sandbox.Server)!;
        string leaf = NativeSyntheticModelLeaf(sandbox);
        string embeddings = Path.GetDirectoryName(leaf)!;
        string other = Directory.CreateDirectory(Path.Combine(sandbox.Package, "synthetic-other")).FullName;
        string otherFile = Path.Combine(other, "model.onnx");
        NativeSyntheticSetLength(otherFile, CorporateOfflineReadiness.MinimumMiniLmModelBytes);
        Directory.CreateDirectory(embeddings);
        File.CreateSymbolicLink(leaf, otherFile);
        try
        {
            Assert.True((File.GetAttributes(leaf) & FileAttributes.ReparsePoint) != 0);
            Assert.Equal("unconfirmed", LocalDepthPackStorage.ObserveCorporateMiniLmFile(data, default));
        }
        finally { File.Delete(leaf); }

        Directory.Delete(embeddings, recursive: false);
        Directory.CreateSymbolicLink(embeddings, other);
        try
        {
            Assert.True((File.GetAttributes(embeddings) & FileAttributes.ReparsePoint) != 0);
            Assert.Equal("unconfirmed", LocalDepthPackStorage.ObserveCorporateMiniLmFile(data, default));
        }
        finally { Directory.Delete(embeddings, recursive: false); }
        Assert.Equal(CorporateOfflineReadiness.MinimumMiniLmModelBytes, new FileInfo(otherFile).Length);
        Assert.Equal("missing", LocalDepthPackStorage.ObserveCorporateMiniLmFile(data, default));
    }

    private static string AssertNativeSyntheticHost()
    {
        Assert.Equal("1", Environment.GetEnvironmentVariable(NativeSynthetic));
        Assert.True(OperatingSystem.IsWindows());
        Assert.Equal(Architecture.X64, RuntimeInformation.OSArchitecture);
        Assert.Equal(Architecture.X64, RuntimeInformation.ProcessArchitecture);
        // The PowerShell harness additionally verifies native AMD64 using IsWow64Process2.
        using var owner = WindowsIdentity.GetCurrent();
        Assert.False(new WindowsPrincipal(owner).IsInRole(WindowsBuiltInRole.Administrator));
        string temp = Path.GetFullPath(Path.GetTempPath());
        string? drive = Path.GetPathRoot(temp);
        Assert.True(drive is { Length: 3 } && drive[1] == ':' && drive[2] == '\\');
        var local = new DriveInfo(drive!);
        Assert.Equal(DriveType.Fixed, local.DriveType);
        Assert.Equal("NTFS", local.DriveFormat, ignoreCase: true);
        Assert.Equal(DirectoryObservation.Ordinary, CorporatePackagePathObservation.InspectDirectoryChain(temp));
        return Assert.IsType<SecurityIdentifier>(owner.User).Value;
    }

    private static string NativeSyntheticModelLeaf(Sandbox sandbox) =>
        Path.Combine(Path.GetDirectoryName(sandbox.Server)!, "ai-runtimes", "embeddings", "model.onnx");

    private static void NativeSyntheticSetLength(string path, long length)
    {
        using var fixture = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
        fixture.SetLength(length);
    }
}
