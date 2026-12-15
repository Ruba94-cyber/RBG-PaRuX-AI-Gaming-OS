using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PaRuX.Server;
using Xunit;
using Xunit.Abstractions;

namespace PaRuX.Server.Tests;

/// <summary>Actual external Python SDK -> socket -> production Ollama route -> local CPU fixture.
/// Authentication and runtime ownership are diagnostic seams, not production admission tests.</summary>
public sealed class OllamaPythonSdkLiveSmokeTests(ITestOutputHelper output)
{
    private const string PythonVariable = "PARUX_OLLAMA_SMOKE_PYTHON";
    private const string WheelVariable = "PARUX_OLLAMA_SMOKE_WHEEL";
    public sealed class LiveSdkFactAttribute : FactAttribute
    {
        public LiveSdkFactAttribute()
        {
            if (new[] { PythonVariable, WheelVariable, RuntimeTokenCounterLiveSmokeTests.PortVariable,
                    RuntimeTokenCounterLiveSmokeTests.KeyFileVariable }.Any(name =>
                    string.IsNullOrEmpty(Environment.GetEnvironmentVariable(name))))
                Skip = "NOT RUN: requires explicit verified SDK tooling and a private authenticated llama fixture.";
        }
    }

    [LiveSdkFact]
    public async Task PinnedPythonClientGeneratesAndClosesAnActiveStreamThroughTheRealLoopbackRoutes()
    {
        string python = Environment.GetEnvironmentVariable(PythonVariable)!;
        string wheel = Environment.GetEnvironmentVariable(WheelVariable)!;
        Assert.True(Path.IsPathFullyQualified(python) && File.Exists(python));
        Assert.True(Path.IsPathFullyQualified(wheel) && File.Exists(wheel));
        string probe = FindTrackedTool("tools/validation-runs/verify-ollama-python-client.py");
        await ExerciseExternalProbeAsync(python, address => ["-I", "-B", probe, "--host", address, "--wheel", wheel, "--live-chat"],
            "ollama==0.6.5", ["list_models", "running_models", "show_completion_model", "whitespace_model", "unknown_model",
                "owner_scope_rejected", "buffered_chat", "streamed_generate", "client_closes_active_stream"], output);
    }

    internal static string FindTrackedTool(string relativePath)
    {
        for (DirectoryInfo? ancestor = new(AppContext.BaseDirectory); ancestor is not null; ancestor = ancestor.Parent)
        {
            string path = Path.Combine(ancestor.FullName, relativePath);
            if (File.Exists(path)) return path;
        }
        throw new InvalidOperationException("The tracked acceptance tool was not found.");
    }

    internal static async Task ExerciseExternalProbeAsync(string executable, Func<string, string[]> arguments,
        string expectedSdk, string[] expectedChecks, ITestOutputHelper output)
    {
        Assert.True(int.TryParse(Environment.GetEnvironmentVariable(RuntimeTokenCounterLiveSmokeTests.PortVariable),
            NumberStyles.None, CultureInfo.InvariantCulture, out int upstreamPort) && upstreamPort is >= 1024 and <= 65535);
        using var providerPort = LocalAiPaths.UseTextPortForTests(upstreamPort);
        using var upstream = new HttpClient(new SocketsHttpHandler
        {
            AllowAutoRedirect = false, UseProxy = false, UseCookies = false, ConnectTimeout = TimeSpan.FromSeconds(3)
        }) { Timeout = TimeSpan.FromSeconds(12), MaxResponseContentBufferSize = 64 * 1024 };
        upstream.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer",
            RuntimeTokenCounterLiveSmokeTests.ReadFixtureKey());

        // Obtain the production service dependencies without starting real Core listeners.
        using var root = new ApiSecurityTests.PaRuXFactory();
        var router = new FakeRoleRouter();
        var service = new LocalApiServerService(root.Services.GetRequiredService<LocalRuntimeService>(), router,
            upstream, ownsRuntime: () => true);

        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [] });
        builder.Configuration.Sources.Clear();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
        builder.Services.AddSingleton(service);
        builder.Services.AddSingleton<LocalApiEmbeddingsService>(_ =>
            throw new InvalidOperationException("Embedding is not installed in this fixture."));
        await using var app = builder.Build();
        string token = "parux-sk-" + Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        byte[] expected = Encoding.ASCII.GetBytes("Bearer " + token);
        app.Use(async (context, next) =>
        {
            var header = context.Request.Headers.Authorization;
            if (!Equals(context.Connection.RemoteIpAddress, IPAddress.Loopback)
                || header.Count != 1 || header[0] is not { } authorization
                || authorization.Length != expected.Length
                || !CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(authorization), expected))
            { context.Response.StatusCode = StatusCodes.Status401Unauthorized; return; }
            // This isolated surface has no owner routes. Both SDK probes
            // observe the fixture's denial, not production gateway authentication.
            if (context.Request.Path.Value == "/api/v1/conversations")
            { context.Response.StatusCode = StatusCodes.Status403Forbidden; return; }
            await next();
        });
        app.MapOllamaCompatibilityEndpoints();
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        await app.StartAsync(budget.Token);
        string address = Assert.Single(app.Services.GetRequiredService<IServer>().Features
            .Get<IServerAddressesFeature>()!.Addresses);
        Assert.True(Uri.TryCreate(address, UriKind.Absolute, out Uri? host)
            && host.Scheme == "http" && host.Host == "127.0.0.1" && host.Port >= 1024);
        using var anonymous = new HttpClient(new SocketsHttpHandler
        {
            AllowAutoRedirect = false, UseProxy = false, UseCookies = false
        });
        using var refused = await anonymous.GetAsync(new Uri(host!, "/api/parux/capabilities"), budget.Token);
        Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);

        var childInfo = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true
        };
        childInfo.Environment.Clear();
        if (OperatingSystem.IsWindows() && Environment.GetEnvironmentVariable("SystemRoot") is { } systemRoot)
            childInfo.Environment["SystemRoot"] = systemRoot;
        childInfo.Environment["PARUX_OLLAMA_ACCEPTANCE_BEARER"] = token;
        foreach (string value in arguments(address))
            childInfo.ArgumentList.Add(value);
        using Process child = Process.Start(childInfo) ?? throw new InvalidOperationException("A verified SDK fixture is required.");
        try
        {
            Task<string> receipt = DrainBoundedAsync(child.StandardOutput, budget.Token);
            Task stderr = child.StandardError.BaseStream.CopyToAsync(Stream.Null, budget.Token);
            await child.WaitForExitAsync(budget.Token);
            await stderr;
            using JsonDocument report = JsonDocument.Parse(await receipt);
            Assert.Equal(0, child.ExitCode);
            Assert.Equal(expectedSdk, report.RootElement.GetProperty("sdk").GetString());
            var checks = report.RootElement.GetProperty("checks").EnumerateArray().ToArray();
            Assert.Equal(expectedChecks, checks.Select(check => check.GetProperty("check").GetString()));
            // The checked probe prints only fixed cases; no upstream body or bearer is logged.
            foreach (var check in checks)
                Assert.Equal("PASS", check.GetProperty("status").GetString());
            output.WriteLine($"Pinned {expectedSdk}: {checks.Length}/{expectedChecks.Length} checks with a real local llama-server.");
        }
        finally
        {
            try
            {
                if (!child.HasExited) { child.Kill(entireProcessTree: false); child.WaitForExit(2000); }
            }
            catch (InvalidOperationException) { } // The owned probe has already exited.
            using var shutdown = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await app.StopAsync(shutdown.Token);
        }
    }

    private static async Task<string> DrainBoundedAsync(StreamReader stream, CancellationToken token)
    {
        char[] chars = new char[16 * 1024 + 1];
        int length = 0;
        while (length < chars.Length)
        {
            int read = await stream.ReadAsync(chars.AsMemory(length), token);
            if (read == 0) break;
            length += read;
        }
        if (length == chars.Length) throw new InvalidDataException("SDK fixture receipt exceeded its bound.");
        return new string(chars, 0, length);
    }
}
