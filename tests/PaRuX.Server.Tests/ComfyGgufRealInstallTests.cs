using System.Diagnostics;
using System.Net.Http;
using System.Text.Json.Nodes;
using PaRuX.Server;
using Xunit;
using Xunit.Abstractions;

namespace PaRuX.Server.Tests;

/// <summary>
/// Opt-in real acceptance for the ComfyUI-GGUF installer: downloads the pinned archive from GitHub, installs it with
/// the real embedded pip (hash-locked wheel), starts that ComfyUI on CPU on a private port, verifies the required
/// nodes through /object_info, then uninstalls. Runs only when PARUX_REAL_GGUF_COMFY_ROOT points to an ISOLATED copy
/// of a PaRuX-managed ComfyUI portable (never the live runtime); skipped otherwise.
/// </summary>
public sealed class ComfyGgufRealInstallTests
{
    private const int Port = 8199;
    private readonly ITestOutputHelper _out;

    public ComfyGgufRealInstallTests(ITestOutputHelper output) => _out = output;

    [Fact]
    public async Task Real_pinned_install_verify_and_uninstall_in_an_isolated_comfyui_copy()
    {
        string? root = Environment.GetEnvironmentVariable("PARUX_REAL_GGUF_COMFY_ROOT");
        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
            return; // opt-in only

        string manifest = Path.Combine(AppContext.BaseDirectory, "Assets", "config", "comfyui-gguf-pin.json");
        if (!File.Exists(manifest))
            manifest = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..",
                "src", "PaRuX.Server", "Assets", "config", "comfyui-gguf-pin.json"));
        Assert.True(File.Exists(manifest), "pin manifest not found: " + manifest);

        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(2) };
        var service = new ComfyGgufNodeService(new ComfyGgufNodeOptions(
            root, () => true, () => false, () => false, http, manifest));

        _out.WriteLine("before: " + service.Status().State);
        ComfyGgufOperationResult install = await service.InstallAsync(consent: true, CancellationToken.None);
        _out.WriteLine($"install: {install.Success} {install.Outcome} {install.Message}");
        Assert.True(install.Success, install.Message);
        Assert.Equal("installed_unverified", service.Status().State);

        var psi = new ProcessStartInfo(Path.Combine(root, "python_embeded", "python.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = root,
        };
        foreach (string a in new[] { "-s", Path.Combine(root, "ComfyUI", "main.py"), "--cpu", "--listen", "127.0.0.1",
                     "--port", Port.ToString(), "--disable-auto-launch" })
            psi.ArgumentList.Add(a);
        using Process comfy = Process.Start(psi)!;
        var log = new System.Text.StringBuilder();
        comfy.OutputDataReceived += (_, e) => { if (e.Data != null) lock (log) log.AppendLine(e.Data); };
        comfy.ErrorDataReceived += (_, e) => { if (e.Data != null) lock (log) log.AppendLine(e.Data); };
        comfy.BeginOutputReadLine();
        comfy.BeginErrorReadLine();
        try
        {
            using var probe = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
            DateTime deadline = DateTime.UtcNow.AddMinutes(4);
            bool up = false;
            while (DateTime.UtcNow < deadline && !comfy.HasExited)
            {
                try { using var r = await probe.GetAsync($"http://127.0.0.1:{Port}/system_stats"); if (r.IsSuccessStatusCode) { up = true; break; } }
                catch (HttpRequestException) { }
                catch (TaskCanceledException) { }
                await Task.Delay(1000);
            }
            lock (log) _out.WriteLine(string.Join('\n', log.ToString().Split('\n').TakeLast(25)));
            Assert.True(up, "ComfyUI copy did not start");

            ComfyGgufOperationResult verify = await service.VerifyAsync(async (node, token) =>
            {
                using HttpResponseMessage r = await probe.GetAsync($"http://127.0.0.1:{Port}/object_info/" + Uri.EscapeDataString(node), token);
                if (!r.IsSuccessStatusCode) return false;
                return JsonNode.Parse(await r.Content.ReadAsStringAsync(token))?[node] is not null;
            }, CancellationToken.None);
            _out.WriteLine($"verify: {verify.Success} {verify.Outcome} {verify.Message}");
            Assert.True(verify.Success, verify.Message);
            Assert.Equal("verified", service.Status().State);
        }
        finally
        {
            try { comfy.Kill(entireProcessTree: true); comfy.WaitForExit(15000); } catch (InvalidOperationException) { }
        }

        ComfyGgufOperationResult remove = await service.UninstallAsync(CancellationToken.None);
        _out.WriteLine($"uninstall: {remove.Success} {remove.Outcome}");
        Assert.True(remove.Success, remove.Message);
        Assert.Equal("not_installed", service.Status().State);
    }
}
