using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

/// <summary>Hermetic tests for the consented ComfyUI-GGUF installer. Everything runs against a temp
/// runtime tree, a fake archive HttpMessageHandler and a fake pip delegate. No network, no real
/// ComfyUI, no Python.</summary>
public sealed class ComfyGgufNodeServiceTests : IDisposable
{
    private const string Commit = "1234567890abcdef1234567890abcdef12345678";
    private const string Requirement = "gguf==0.13.0";

    private readonly Harness _h = new();

    public void Dispose() => _h.Dispose();

    [Fact]
    public async Task PlaceholderPin_RefusesInstallAndReportsPinMissing()
    {
        byte[] archive = Harness.ValidArchive();
        _h.Handler = new FakeArchiveHandler(archive);
        _h.WriteManifest("PIN_REQUIRED", "PIN_REQUIRED", new[] { "gguf==PIN_REQUIRED" });
        ComfyGgufNodeService service = _h.Create();

        Assert.Equal("pin_missing", service.Status().State);
        ComfyGgufOperationResult result = await service.InstallAsync(consent: true, CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal("pin_missing", result.Outcome);
        Assert.Equal(0, _h.Handler.Requests);
        Assert.False(Directory.Exists(_h.NodeDir));
    }

    [Fact]
    public async Task UnpinnedArchiveUrl_IsRefused()
    {
        _h.Handler = new FakeArchiveHandler(Harness.ValidArchive());
        _h.WriteManifest(Commit, Harness.Sha(Harness.ValidArchive()), new[] { Requirement },
            archiveUrl: "https://example.invalid/other.zip");
        ComfyGgufNodeService service = _h.Create();

        ComfyGgufOperationResult result = await service.InstallAsync(consent: true, CancellationToken.None);

        Assert.Equal("pin_missing", result.Outcome);
        Assert.Equal(0, _h.Handler.Requests);
    }

    [Fact]
    public async Task NoConsent_RefusesWithoutDownloading()
    {
        _h.PinValid(Harness.ValidArchive());
        ComfyGgufNodeService service = _h.Create();

        ComfyGgufOperationResult result = await service.InstallAsync(consent: false, CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal("consent_required", result.Outcome);
        Assert.Equal(0, _h.Handler.Requests);
        Assert.False(Directory.Exists(_h.NodeDir));
    }

    [Theory]
    [InlineData(false, false, false, "internet_disabled")]
    [InlineData(true, true, false, "offline")]
    [InlineData(true, false, true, "gaming_active")]
    public async Task PolicyGates_RefuseInstall(bool internet, bool offline, bool gaming, string expectedOutcome)
    {
        _h.PinValid(Harness.ValidArchive());
        ComfyGgufNodeService service = _h.Create(internet, offline, gaming);

        ComfyGgufOperationResult result = await service.InstallAsync(consent: true, CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal(expectedOutcome, result.Outcome);
        Assert.Equal(0, _h.Handler.Requests);
        Assert.False(Directory.Exists(_h.NodeDir));
    }

    [Fact]
    public async Task UserManagedFolder_IsNeverModifiedOrRemoved()
    {
        _h.PinValid(Harness.ValidArchive());
        Directory.CreateDirectory(_h.NodeDir);
        string userFile = Path.Combine(_h.NodeDir, "my_node.py");
        File.WriteAllText(userFile, "print('mine')");
        ComfyGgufNodeService service = _h.Create();

        Assert.Equal("user_managed", service.Status().State);

        ComfyGgufOperationResult install = await service.InstallAsync(consent: true, CancellationToken.None);
        Assert.False(install.Success);
        Assert.Equal("user_managed", install.Outcome);

        ComfyGgufOperationResult uninstall = await service.UninstallAsync(CancellationToken.None);
        Assert.False(uninstall.Success);
        Assert.Equal("user_managed", uninstall.Outcome);

        Assert.Equal("print('mine')", File.ReadAllText(userFile));
        Assert.Equal(0, _h.Handler.Requests);
        Assert.Empty(_h.PipCalls);
    }

    [Fact]
    public async Task Sha256Mismatch_ExtractsNothingAndLeavesNoFolder()
    {
        _h.Handler = new FakeArchiveHandler(Harness.ValidArchive());
        _h.WriteManifest(Commit, new string('0', 64), new[] { Requirement });
        ComfyGgufNodeService service = _h.Create();

        ComfyGgufOperationResult result = await service.InstallAsync(consent: true, CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal("sha256_mismatch", result.Outcome);
        Assert.False(Directory.Exists(_h.NodeDir));
        Assert.False(_h.StagingHasEntries());
        Assert.Empty(_h.PipCalls);
    }

    [Fact]
    public async Task ZipSlipEntry_IsRejectedBeforeAnyWrite()
    {
        byte[] archive = Harness.BuildZip(
            ($"ComfyUI-GGUF-{Commit}/__init__.py", "x"),
            ($"ComfyUI-GGUF-{Commit}/../escape.py", "owned"));
        _h.PinValid(archive);
        ComfyGgufNodeService service = _h.Create();

        ComfyGgufOperationResult result = await service.InstallAsync(consent: true, CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal("archive_invalid", result.Outcome);
        Assert.False(File.Exists(Path.Combine(_h.Base, "escape.py")));
        Assert.False(File.Exists(Path.Combine(_h.ComfyRoot, "escape.py")));
        Assert.False(File.Exists(Path.Combine(_h.ComfyRoot, "ComfyUI", "custom_nodes", "escape.py")));
        Assert.False(Directory.Exists(_h.NodeDir));
        Assert.False(_h.StagingHasEntries());
        Assert.Empty(_h.PipCalls);
    }

    [Fact]
    public async Task HappyPath_InstallsPinnedNodeWithMarkerAndPinnedRequirement()
    {
        byte[] archive = Harness.ValidArchive();
        _h.PinValid(archive);
        ComfyGgufNodeService service = _h.Create();

        ComfyGgufOperationResult result = await service.InstallAsync(consent: true, CancellationToken.None);

        Assert.True(result.Success, result.Message);
        Assert.Equal("installed", result.Outcome);
        Assert.True(File.Exists(Path.Combine(_h.NodeDir, "__init__.py")));
        Assert.True(File.Exists(Path.Combine(_h.NodeDir, "nodes.py")));
        // The GitHub top-level folder is stripped, so the node sits directly under ComfyUI-GGUF.
        Assert.False(Directory.Exists(Path.Combine(_h.NodeDir, "ComfyUI-GGUF-" + Commit)));

        string marker = File.ReadAllText(Path.Combine(_h.NodeDir, ComfyGgufNodeService.MarkerName));
        Assert.Contains(Commit, marker);
        Assert.Contains(Harness.Sha(archive), marker);
        Assert.Contains("PARUX_MANAGED", marker);

        Assert.Single(_h.PipCalls);
        Assert.Contains("--require-hashes", _h.PipCalls[0]);
        Assert.Contains("--no-deps", _h.PipCalls[0]);
        Assert.Contains("--only-binary=:all:", _h.PipCalls[0]);

        Assert.Equal("installed_unverified", service.Status().State);
        Assert.Equal(Commit, result.Status.Commit);
        Assert.False(service.IsVerified);
        Assert.False(_h.StagingHasEntries());
    }

    [Fact]
    public async Task PipFailure_RollsBackTheInstall()
    {
        _h.PinValid(Harness.ValidArchive());
        _h.PipExitCode = 1;
        _h.PipOutput = "pip exploded";
        ComfyGgufNodeService service = _h.Create();

        ComfyGgufOperationResult result = await service.InstallAsync(consent: true, CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal("pip_failed", result.Outcome);
        Assert.False(Directory.Exists(_h.NodeDir));
        Assert.False(_h.StagingHasEntries());
        Assert.Single(_h.PipCalls);
    }

    [Fact]
    public async Task Verify_RequiresEveryRequiredNodeBeforeVerified()
    {
        _h.PinValid(Harness.ValidArchive());
        ComfyGgufNodeService service = _h.Create();
        Assert.True((await service.InstallAsync(consent: true, CancellationToken.None)).Success);

        ComfyGgufOperationResult partial = await service.VerifyAsync(
            (node, ct) => Task.FromResult(node == "UnetLoaderGGUF"), CancellationToken.None);

        Assert.False(partial.Success);
        Assert.Equal("node_unavailable", partial.Outcome);
        Assert.False(service.IsVerified);
        Assert.Equal(ComfyGgufNodeService.StateInstalledUnverified, service.Status().State);

        ComfyGgufOperationResult full = await service.VerifyAsync(
            (node, ct) => Task.FromResult(true), CancellationToken.None);

        Assert.True(full.Success);
        Assert.Equal("verified", full.Outcome);
        Assert.True(service.IsVerified);
        Assert.Equal(ComfyGgufNodeService.StateVerified, service.Status().State);
        string marker = File.ReadAllText(Path.Combine(_h.NodeDir, ComfyGgufNodeService.MarkerName));
        Assert.Contains("verifiedUtc", marker);
    }

    [Fact]
    public async Task Uninstall_RemovesOnlyThePaRuXFolder()
    {
        _h.PinValid(Harness.ValidArchive());
        ComfyGgufNodeService service = _h.Create();
        Assert.True((await service.InstallAsync(consent: true, CancellationToken.None)).Success);

        ComfyGgufOperationResult result = await service.UninstallAsync(CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal("uninstalled", result.Outcome);
        Assert.False(Directory.Exists(_h.NodeDir));
        Assert.Equal(ComfyGgufNodeService.StateNotInstalled, service.Status().State);
        Assert.True(File.Exists(Path.Combine(_h.ComfyRoot, ".parux-runtime.json")));
    }

    [Fact]
    public async Task UnmanagedRuntime_IsReportedAndRefused()
    {
        _h.PinValid(Harness.ValidArchive());
        File.Delete(Path.Combine(_h.ComfyRoot, ".parux-runtime.json"));
        ComfyGgufNodeService service = _h.Create();

        Assert.Equal(ComfyGgufNodeService.StateRuntimeNotManaged, service.Status().State);

        ComfyGgufOperationResult result = await service.InstallAsync(consent: true, CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal("runtime_not_managed", result.Outcome);
        Assert.Equal(0, _h.Handler.Requests);
        Assert.False(Directory.Exists(_h.NodeDir));
    }

    // ------------------------------------------------------------------ fakes and fixtures

    private sealed class FakeArchiveHandler : HttpMessageHandler
    {
        private readonly byte[] _bytes;

        public FakeArchiveHandler(byte[] bytes) => _bytes = bytes;

        public int Requests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(_bytes)
            });
        }
    }

    private sealed class Harness : IDisposable
    {
        public Harness()
        {
            Directory.CreateDirectory(Path.Combine(ComfyRoot, "python_embeded"));
            File.WriteAllText(Path.Combine(ComfyRoot, "python_embeded", "python.exe"), "");
            Directory.CreateDirectory(Path.Combine(ComfyRoot, "ComfyUI"));
            File.WriteAllText(Path.Combine(ComfyRoot, "ComfyUI", "main.py"), "# test");
            File.WriteAllText(Path.Combine(ComfyRoot, ".parux-runtime.json"), "{\"Tag\":\"b1\",\"Variant\":\"cu\"}");
        }

        public string Base { get; } = Path.Combine(Path.GetTempPath(), "parux-gguf-tests-" + Guid.NewGuid().ToString("N"));
        public string ComfyRoot => Path.Combine(Base, "runtime", "ComfyUI_windows_portable");
        public string ManifestPath => Path.Combine(Base, "comfyui-gguf-pin.json");
        public string NodeDir => Path.Combine(ComfyRoot, "ComfyUI", "custom_nodes", "ComfyUI-GGUF");
        public string StagingParent => Path.Combine(ComfyRoot, "parux-gguf-staging");
        public FakeArchiveHandler Handler { get; set; } = new(Array.Empty<byte>());
        public List<string[]> PipCalls { get; } = new();
        public int PipExitCode { get; set; }
        public string PipOutput { get; set; } = "ok";

        public static byte[] ValidArchive() => BuildZip(
            ($"ComfyUI-GGUF-{Commit}/__init__.py", "from .nodes import *"),
            ($"ComfyUI-GGUF-{Commit}/nodes.py", "class UnetLoaderGGUF: pass"));

        public static string Sha(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

        public static byte[] BuildZip(params (string Name, string Text)[] entries)
        {
            using var memory = new MemoryStream();
            using (var zip = new ZipArchive(memory, ZipArchiveMode.Create, leaveOpen: true))
            {
                foreach ((string name, string text) in entries)
                {
                    ZipArchiveEntry entry = zip.CreateEntry(name);
                    using var writer = new StreamWriter(entry.Open());
                    writer.Write(text);
                }
            }
            return memory.ToArray();
        }

        public void PinValid(byte[] archive)
        {
            Handler = new FakeArchiveHandler(archive);
            WriteManifest(Commit, Sha(archive), new[] { Requirement });
        }

        public void WriteManifest(string commit, string sha, string[] requirements, string? archiveUrl = null)
        {
            string json = JsonSerializer.Serialize(new
            {
                repo = "city96/ComfyUI-GGUF",
                commit,
                archiveUrl = archiveUrl ?? "https://codeload.github.com/city96/ComfyUI-GGUF/zip/" + commit,
                sha256 = sha,
                pythonRequirements = requirements,
                pythonRequirementSha256 = requirements.Select(_ => new string('a', 64)).ToArray(),
                requiredNodes = new[] { "UnetLoaderGGUF", "CLIPLoaderGGUF" }
            });
            File.WriteAllText(ManifestPath, json);
        }

        public bool StagingHasEntries() =>
            Directory.Exists(StagingParent) && Directory.GetFileSystemEntries(StagingParent).Length > 0;

        public ComfyGgufNodeService Create(bool internet = true, bool offline = false, bool gaming = false)
        {
            return new ComfyGgufNodeService(new ComfyGgufNodeOptions(
                ComfyRoot,
                () => internet,
                () => offline,
                () => gaming,
                new HttpClient(Handler),
                ManifestPath,
                (args, ct) =>
                {
                    PipCalls.Add(args);
                    return Task.FromResult((PipExitCode, PipOutput));
                }));
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(Base)) Directory.Delete(Base, recursive: true);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
