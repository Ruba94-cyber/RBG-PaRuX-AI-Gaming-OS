using System.Security.Cryptography;
using System.Text;
using PaRuX.Services;
using PaRuX.UpdateHelper;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ProtectedUpdateWaitReviewTests : IDisposable
{
    private readonly DirectoryInfo _fixture = Directory.CreateTempSubdirectory("parux-protected-wait-");
    private const string ExactEnvelope = "synthetic release envelope";
    private static readonly byte[] ExactPackage = "inert synthetic package, never install"u8.ToArray();
    private static readonly byte[] OtherPackage = "alternative fake package, never install"u8.ToArray();

    [Theory]
    [InlineData("same")]
    [InlineData("package changed")]
    [InlineData("envelope changed")]
    [InlineData("package missing")]
    [InlineData("envelope missing")]
    [InlineData("indeterminate envelope")]
    [InlineData("different verified pair")]
    [InlineData("same envelope with conflicting manifest")]
    [InlineData("mutable previous manifest")]
    [InlineData("wait failed")]
    public async Task Original_pair_is_required_after_the_wait_before_any_dispatch(string scenario)
    {
        string package = Path.Combine(_fixture.FullName, "fixture.msi");
        string envelope = Path.Combine(_fixture.FullName, "fixture.json");
        File.WriteAllBytes(package, ExactPackage);
        File.WriteAllText(envelope, ExactEnvelope);
        var original = Manifest(ExactPackage);
        var before = new ProtectedUpdateWaitReview.Observed(original, ExactEnvelope);
        int readsAfter = 0, dispatches = 0;
        var order = new List<string>();
        async Task<ProtectedUpdateWaitReview.Observed> ReviewCurrent()
        {
            order.Add("review");
            readsAfter++;
            // The product uses its existing release signature verifier before
            // this byte check. This fixture intentionally contains no signature.
            string observedEnvelope = await ProtectedUpdateWaitReview.ReadExactEnvelopeAsync(envelope, 4096);
            SignedAppUpdateManifest manifest = Manifest(ExactPackage);
            if (scenario == "different verified pair") manifest = Manifest(OtherPackage);
            if (scenario is "same envelope with conflicting manifest" or "mutable previous manifest")
                manifest.SourceCommit = new string('b', 40);
            await MsiAppUpdatePackage.VerifyPackageAsync(package, manifest, default);
            return new(manifest, observedEnvelope);
        }

        Task Wait()
        {
            order.Add("wait");
            switch (scenario)
            {
                case "package changed": File.WriteAllBytes(package, OtherPackage); break;
                case "envelope changed": File.WriteAllText(envelope, ExactEnvelope + " "); break;
                case "package missing": File.Delete(package); break;
                case "envelope missing": File.Delete(envelope); break;
                case "indeterminate envelope": File.WriteAllBytes(envelope, [0xff]); break;
                case "different verified pair":
                    File.WriteAllBytes(package, OtherPackage);
                    File.WriteAllText(envelope, "different synthetic envelope");
                    break;
                case "mutable previous manifest": original.SourceCommit = new string('b', 40); break;
                case "wait failed": throw new TimeoutException("synthetic wait failure");
            }
            return Task.CompletedTask;
        }

        async Task DispatchOnlyAdmitted()
        {
            await ProtectedUpdateWaitReview.RequireSameAfterExitAsync(before, Wait, ReviewCurrent);
            dispatches++;
        }

        if (scenario == "same") await DispatchOnlyAdmitted();
        else Assert.IsAssignableFrom<Exception>(await Record.ExceptionAsync(DispatchOnlyAdmitted));
        Assert.Equal(scenario == "same" ? 1 : 0, dispatches);
        Assert.Equal(scenario == "wait failed" ? 0 : 1, readsAfter);
        Assert.Equal(scenario == "wait failed" ? new[] { "wait" } : new[] { "wait", "review" }, order);
    }

    [Fact]
    public async Task Bounded_reader_preserves_exact_utf8_and_rejects_empty_or_oversized_input()
    {
        string path = Path.Combine(_fixture.FullName, "fixture.json");
        string text = "é \r\n";
        File.WriteAllText(path, text);
        Assert.Equal(text, await ProtectedUpdateWaitReview.ReadExactEnvelopeAsync(path, Encoding.UTF8.GetByteCount(text)));
        await Assert.ThrowsAsync<InvalidDataException>(() => ProtectedUpdateWaitReview.ReadExactEnvelopeAsync(path, 1));
        File.WriteAllBytes(path, []);
        await Assert.ThrowsAsync<InvalidDataException>(() => ProtectedUpdateWaitReview.ReadExactEnvelopeAsync(path, 8));
    }

    [Fact]
    public void Existing_protected_worker_places_the_exact_recheck_before_dispatch()
    {
        string code = File.ReadAllText(FindHelper());
        int worker = code.IndexOf("private static async Task<int> RunStagedAsync", StringComparison.Ordinal);
        int first = code.IndexOf("await VerifyInputAsync(msiPath, envelopePath)", worker, StringComparison.Ordinal);
        int gate = code.IndexOf("await ProtectedUpdateWaitReview.RequireSameAfterExitAsync(verified,", worker, StringComparison.Ordinal);
        int wait = code.IndexOf("() => WaitForDesktopExitAsync(waitPid)", worker, StringComparison.Ordinal);
        int final = code.IndexOf("() => VerifyInputAsync(msiPath, envelopePath)", worker, StringComparison.Ordinal);
        int dispatch = code.IndexOf("Process.Start(installerInfo)", worker, StringComparison.Ordinal);
        Assert.True(worker >= 0 && first > worker && gate > first && wait > gate && final > wait && dispatch > final);
    }

    private static SignedAppUpdateManifest Manifest(byte[] bytes) => new()
    {
        Version = "99.1.1", SourceCommit = new string('a', 40),
        PackageSizeBytes = bytes.Length, PackageSha256 = Convert.ToHexStringLower(SHA256.HashData(bytes)),
        IssuedUtc = new DateTime(2026, 12, 21, 0, 0, 0, DateTimeKind.Utc)
    };

    private static string FindHelper()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory != null; directory = directory.Parent)
        {
            string path = Path.Combine(directory.FullName, "src", "PaRuX.UpdateHelper", "Program.cs");
            if (File.Exists(path)) return path;
        }
        throw new FileNotFoundException("Could not locate the protected helper source.");
    }

    public void Dispose() => _fixture.Delete(recursive: true);
}
