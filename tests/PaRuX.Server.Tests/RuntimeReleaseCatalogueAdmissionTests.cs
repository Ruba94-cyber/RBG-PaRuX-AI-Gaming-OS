using System.Net;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class RuntimeReleaseCatalogueAdmissionTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("runtime-release-admission-");

    public void Dispose()
    {
        if (_root.Exists) _root.Delete(recursive: true);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task Disabled_or_offline_lookup_does_not_dispatch(bool enabled, bool offline)
    {
        using var policy = ModelNetworkPolicy.OverrideForTests(offline);
        var internet = new InternetSettingsService(_root.FullName);
        internet.SetEnabled(enabled);
        using var services = new ServiceCollection().AddLogging().BuildServiceProvider();
        using var body = new MemoryStream();
        var context = Context(services, body);
        int dispatched = 0;

        IResult result = await RuntimeReleaseCatalogueAdmission.RunAsync(context, internet, CancellationToken.None,
            (_, _) => { dispatched++; return Task.FromResult<IResult>(Results.Ok(new[] { "unexpected" })); });

        await AssertUnavailableAsync(context, body, result);
        Assert.Equal(0, dispatched);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Revoked_runtime_release_request_cannot_borrow_reenabled_Internet(bool exLlama)
    {
        using var policy = ModelNetworkPolicy.OverrideForTests(false);
        using var runtimeRoot = LocalAiPaths.UseRootForTests(_root.CreateSubdirectory("localai").FullName);
        using var runtimeState = LocalAiPaths.UseStateDirForTests(_root.CreateSubdirectory("state").FullName);
        var internet = new InternetSettingsService(_root.FullName);
        internet.SetEnabled(true);
        var transport = new HeldTransport();
        using var http = new HttpClient(transport);
        var builds = new RuntimeInstallService(new LocalAiProcessManager(), http,
            new GpuInventoryService(), new ComfyRuntimeStore());
        var packs = new ExLlamaV3ManagedPackService(http, _root.CreateSubdirectory("packs").FullName);
        using var services = new ServiceCollection().AddLogging().BuildServiceProvider();
        using var firstBody = new MemoryStream();
        var firstContext = Context(services, firstBody);
        Task<IResult> List(HttpContext context) => RuntimeReleaseCatalogueAdmission.RunAsync(
            context, internet, CancellationToken.None, async (admission, token) => exLlama
                ? Results.Ok(await packs.ListAvailableAsync(token, admission))
                : Results.Ok(await builds.ListAvailableAsync("text-vulkan", null, token, admission)));

        Task<IResult> stale = List(firstContext);
        await transport.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        internet.SetEnabled(false);
        internet.SetEnabled(true);
        await AssertUnavailableAsync(firstContext, firstBody, await stale.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.True(transport.ObservedCancellation);
        Assert.Equal(1, transport.Requests);

        using var newBody = new MemoryStream();
        var newContext = Context(services, newBody);
        await (await List(newContext)).ExecuteAsync(newContext);
        Assert.Equal(StatusCodes.Status200OK, newContext.Response.StatusCode);
        Assert.Equal("[]", Encoding.UTF8.GetString(newBody.ToArray()));
        Assert.Equal(2, transport.Requests);
    }

    [Fact]
    public async Task Queued_HTTP_execution_never_writes_a_catalogue_from_the_previous_epoch()
    {
        using var policy = ModelNetworkPolicy.OverrideForTests(false);
        var internet = new InternetSettingsService(_root.FullName);
        internet.SetEnabled(true);
        using var services = new ServiceCollection().AddLogging().BuildServiceProvider();
        using var body = new MemoryStream();
        var context = Context(services, body);
        IResult ready = await RuntimeReleaseCatalogueAdmission.RunAsync(context, internet,
            CancellationToken.None, (_, _) => Task.FromResult<IResult>(Results.Ok(new[] { "old-epoch-item" })));

        internet.SetEnabled(false);
        internet.SetEnabled(true);

        await AssertUnavailableAsync(context, body, ready);
        Assert.DoesNotContain("old-epoch-item", Encoding.UTF8.GetString(body.ToArray()), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Caller_cancellation_remains_cancellation_while_Internet_stays_on()
    {
        using var policy = ModelNetworkPolicy.OverrideForTests(false);
        var internet = new InternetSettingsService(_root.FullName);
        internet.SetEnabled(true);
        using var caller = new CancellationTokenSource();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => RuntimeReleaseCatalogueAdmission.RunAsync(
            new DefaultHttpContext(), internet, caller.Token, (_, token) =>
            {
                caller.Cancel();
                return Task.FromCanceled<IResult>(token);
            }));
        Assert.True(internet.GetEnabled());
    }

    [Fact]
    public void Manual_routes_pass_the_current_admission_and_leave_installed_listings_separate()
    {
        string program = ReadCoreFile("Program.cs");
        string engines = ReadCoreFile("RuntimeHardwareEndpointExtensions.cs");
        string builds = Between(program, "/api/v1/runtime/builds/available", "/api/v1/runtime/builds/installed");
        string packs = Between(engines, "/api/v1/runtime/engines/exllamav3/available", "/api/v1/runtime/engines/exllamav3/installed");
        Assert.Contains("RuntimeReleaseCatalogueAdmission.RunAsync", builds, StringComparison.Ordinal);
        Assert.Contains("installer.ListAvailableAsync(backend, null, token, admission)", builds, StringComparison.Ordinal);
        Assert.Contains("RuntimeReleaseCatalogueAdmission.RunAsync", packs, StringComparison.Ordinal);
        Assert.Contains("exLlamaPacks.ListAvailableAsync(token, admission)", packs, StringComparison.Ordinal);
        Assert.Contains("if (!IsLoopback(context))", packs, StringComparison.Ordinal);
        Assert.DoesNotContain("RuntimeReleaseCatalogueAdmission", Between(program,
            "/api/v1/runtime/builds/installed", "/api/v1/runtime/builds/install"), StringComparison.Ordinal);
        Assert.DoesNotContain("RuntimeReleaseCatalogueAdmission", Between(engines,
            "/api/v1/runtime/engines/exllamav3/installed", "/api/v1/runtime/engines/exllamav3/install"), StringComparison.Ordinal);
    }

    private static string Between(string text, string first, string after)
    {
        int start = text.IndexOf("\"" + first + "\"", StringComparison.Ordinal);
        Assert.True(start >= 0);
        int end = text.IndexOf("\"" + after + "\"", start + first.Length, StringComparison.Ordinal);
        Assert.True(end > start);
        return text[start..end];
    }

    private static string ReadCoreFile(string file)
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        return File.ReadAllText(Path.Combine(root.FullName, "src", "PaRuX.Server", file));
    }

    private static DefaultHttpContext Context(IServiceProvider services, Stream body)
    {
        var context = new DefaultHttpContext { RequestServices = services };
        context.Response.Body = body;
        return context;
    }

    private static async Task AssertUnavailableAsync(HttpContext context, MemoryStream body, IResult result)
    {
        await result.ExecuteAsync(context);
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, context.Response.StatusCode);
        Assert.Equal("no-store", context.Response.Headers.CacheControl.ToString());
        Assert.Contains("runtime_catalog_internet_unavailable", Encoding.UTF8.GetString(body.ToArray()), StringComparison.Ordinal);
    }

    private sealed class HeldTransport : HttpMessageHandler
    {
        private int _requests;
        private int _cancelled;
        public int Requests => Volatile.Read(ref _requests);
        public bool ObservedCancellation => Volatile.Read(ref _cancelled) != 0;
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Assert.Equal("api.github.com", request.RequestUri!.Host);
            if (Interlocked.Increment(ref _requests) == 1)
            {
                Entered.TrySetResult();
                try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    Interlocked.Exchange(ref _cancelled, 1);
                    throw;
                }
            }
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = request,
                Content = new StringContent("[]", Encoding.UTF8, "application/json")
            };
        }
    }
}
