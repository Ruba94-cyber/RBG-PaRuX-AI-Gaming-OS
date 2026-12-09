using System.Text.RegularExpressions;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

/// <summary>
/// SEC-F01 (ComfyUI half): ComfyUI has no API key, so PaRuX's only boundary is binding it to loopback and never forwarding its raw
/// HTTP API. These tests pin the managed launch line, refuse tuning/stored flags that could re-bind it, and scan the server source
/// for any other launch line or raw proxy.
/// </summary>
public sealed class ComfyLoopbackBindTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "parux-comfybind-" + Guid.NewGuid().ToString("N"));
    public ComfyLoopbackBindTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    private static string ListenValue(IReadOnlyList<string> args)
    {
        Assert.Single(args, a => ComfyLaunchArguments.IsNetworkFlag(a) && a.StartsWith("--l", StringComparison.OrdinalIgnoreCase));
        int i = args.ToList().IndexOf("--listen");
        Assert.True(i >= 0 && i + 1 < args.Count, "--listen must be followed by a value");
        return args[i + 1];
    }

    [Fact]
    public void Managed_launch_binds_ComfyUI_to_loopback_only()
    {
        foreach (IReadOnlyList<string> tuning in new[] { ComfyLaunchArguments.Legacy, ComfyLaunchArguments.Balanced, Array.Empty<string>() })
        {
            List<string> args = ComfyLaunchArguments.ForManagedLaunch("main.py", 8188, tuning);
            Assert.Equal("127.0.0.1", ListenValue(args));
            Assert.DoesNotContain("0.0.0.0", args);
            Assert.DoesNotContain("::", args);
            Assert.Equal("8188", args[args.IndexOf("--port") + 1]);
            Assert.Single(args, a => a == "--port");
        }
    }

    [Theory]
    [InlineData("--listen", "0.0.0.0")]
    [InlineData("--listen=0.0.0.0", null)]
    [InlineData("--lis", "0.0.0.0")]
    [InlineData("--LISTEN", "::")]
    [InlineData("--port", "80")]
    [InlineData("--enable-cors-header", "*")]
    [InlineData("--tls-certfile", "x.pem")]
    [InlineData("--multi-user", null)]
    [InlineData("--enable-manager", null)]
    public void Tuning_flags_that_name_a_network_option_cannot_rebind_the_managed_launch(string flag, string? value)
    {
        var tuning = new List<string> { "--cuda-malloc", flag };
        if (value is not null) tuning.Add(value);
        Assert.True(ComfyLaunchArguments.ContainsNetworkFlag(tuning));

        List<string> args = ComfyLaunchArguments.ForManagedLaunch("main.py", 8188, tuning);

        Assert.Equal("127.0.0.1", ListenValue(args));
        // The whole tuning list is replaced by the proven defaults, so neither the flag nor its value survives.
        Assert.Equal(ComfyLaunchArguments.ForManagedLaunch("main.py", 8188, ComfyLaunchArguments.Legacy), args);
    }

    [Theory]
    [InlineData("--cuda-malloc")]
    [InlineData("--fast")]
    [InlineData("--reserve-vram")]
    [InlineData("--preview-method")]
    [InlineData("--extra-model-paths-config")]
    [InlineData("--use-sage-attention")]
    [InlineData("--enable-dynamic-vram")]
    [InlineData("1.0")]
    public void Ordinary_tuning_flags_are_not_treated_as_network_options(string flag) =>
        Assert.False(ComfyLaunchArguments.IsNetworkFlag(flag));

    [Fact]
    public void A_stored_optimisation_record_that_names_a_network_flag_is_never_applied()
    {
        var store = new ComfyOptimizationStore(_dir);
        store.Save(new ComfyOptimizationRecord
        {
            Fingerprint = "fp", StackKey = "stack", TimingContractVersion = ComfyMediaOptimizer.TimingContractVersion, Outcome = "improved", CompletedUtc = DateTime.UtcNow,
            ChosenId = "tampered", ChosenArguments = new List<string> { "--cuda-malloc", "--listen", "0.0.0.0" }
        });

        ComfyLaunchArguments.Resolution r = ComfyLaunchArguments.Resolve(store, "stack", null);

        Assert.Equal("default", r.Source);
        Assert.Equal(ComfyLaunchArguments.Legacy, r.Arguments);
        Assert.Null(r.Fingerprint);
    }

    [Fact]
    public void A_clean_stored_optimisation_record_is_still_applied()
    {
        var store = new ComfyOptimizationStore(_dir);
        store.Save(new ComfyOptimizationRecord
        {
            Fingerprint = "fp", StackKey = "stack", TimingContractVersion = ComfyMediaOptimizer.TimingContractVersion, Outcome = "improved", CompletedUtc = DateTime.UtcNow,
            ChosenId = "fast", ChosenArguments = new List<string> { "--enable-dynamic-vram", "--fast" }
        });

        Assert.Equal("measured", ComfyLaunchArguments.Resolve(store, "stack", null).Source);
    }

    [Fact]
    public void Previous_timing_records_without_owned_output_are_not_used_for_launch()
    {
        var store = new ComfyOptimizationStore(_dir);
        ComfyLaunchArguments.Resolution untreated = ComfyLaunchArguments.Resolve(store, "stack", null);
        store.Save(new ComfyOptimizationRecord
        {
            Fingerprint = "legacy", StackKey = "stack", TimingContractVersion = 2,
            Outcome = "improved", CompletedUtc = DateTime.UtcNow, ChosenId = "fast",
            ChosenArguments = new List<string> { "--enable-dynamic-vram", "--fast" }
        });
        ComfyLaunchArguments.Resolution actual = ComfyLaunchArguments.Resolve(store, "stack", null);
        Assert.Equal(untreated.Source, actual.Source);
        Assert.Equal(untreated.Arguments, actual.Arguments);
        Assert.Null(actual.Fingerprint);
        Assert.NotNull(store.Find("legacy")); // Keep historical evidence; do not silently migrate it.
    }

    [Fact]
    public void Every_ComfyUI_listen_literal_in_the_server_source_is_loopback()
    {
        string src = Path.Combine(RepoRoot(), "src");
        var listen = new Regex("\"--listen\"\\s*,\\s*(?<v>\"[^\"]*\"|[A-Za-z_.]+)", RegexOptions.CultureInvariant);
        int checkedLines = 0;
        foreach (string file in Directory.EnumerateFiles(src, "*.cs", SearchOption.AllDirectories)
                     .Where(f => !f.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar)
                                 && !f.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar)))
        {
            foreach (Match m in listen.Matches(File.ReadAllText(file)))
            {
                string v = m.Groups["v"].Value;
                if (v == "\"--port\"") continue; // ComfyLaunchArguments.NetworkFlags declaration, not a launch line
                checkedLines++;
                Assert.True(v is "\"127.0.0.1\"" or "LoopbackListen",
                    Path.GetFileName(file) + " passes --listen " + v + "; ComfyUI must bind to 127.0.0.1 only.");
            }
        }
        Assert.True(checkedLines >= 3, "Expected the managed, race and calibration ComfyUI launch lines to be scanned.");
    }

    [Fact]
    public void The_Core_never_forwards_raw_ComfyUI_routes()
    {
        string server = Path.Combine(RepoRoot(), "src", "PaRuX.Server");
        var forwarder = new Regex(@"\b(IHttpForwarder|MapForwarder|AddReverseProxy|MapReverseProxy)\b", RegexOptions.CultureInvariant);
        var rawRoute = new Regex(
            @"\.Map(Get|Post|Put|Delete|Patch|Methods)?\(\s*""/(prompt|history|view|upload|ws|queue|interrupt|object_info|system_stats|free|userdata)\b",
            RegexOptions.CultureInvariant);
        foreach (string file in Directory.EnumerateFiles(server, "*.cs", SearchOption.AllDirectories)
                     .Where(f => !f.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar)
                                 && !f.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar)))
        {
            string text = File.ReadAllText(file);
            Assert.False(forwarder.IsMatch(text), Path.GetFileName(file) + " uses a generic HTTP forwarder.");
            Assert.False(rawRoute.IsMatch(text), Path.GetFileName(file) + " maps a raw ComfyUI route on the Core.");
        }
    }

    private static string RepoRoot()
    {
        for (string? dir = AppContext.BaseDirectory; dir != null; dir = Path.GetDirectoryName(dir))
            if (File.Exists(Path.Combine(dir, "PARUX_EXECUTION_PLAN.md")) && Directory.Exists(Path.Combine(dir, "src", "PaRuX.Server")))
                return dir;
        throw new DirectoryNotFoundException("The repository root was not found.");
    }
}
