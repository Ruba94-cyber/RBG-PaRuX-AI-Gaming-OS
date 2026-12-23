using System.Net;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ExLlamaV3InstallAdmissionTests : IDisposable
{
    private const string Tag = "v1.4.3";
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("exllama-install-admission-");

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); if (_root.Exists) _root.Delete(recursive: true);
    }

    [Fact]
    public void Internet_off_refuses_a_new_job_before_touching_the_offer()
    {
        using var policy = ModelNetworkPolicy.OverrideForTests(false);
        var internet = Internet(enabled: false);
        var transport = new InertTransport();
        using var http = new HttpClient(transport);
        var offers = Offers();
        using var jobs = Jobs(Packs(http, internet), offers);

        var refusal = Assert.Throws<InvalidOperationException>(() => jobs.Start(Tag));

        Assert.Contains("Internet permission", refusal.Message, StringComparison.Ordinal);
        Assert.Empty(jobs.List());
        Assert.False(File.Exists(Path.Combine(_root.FullName, "offers.json")));
        Assert.Equal(0, transport.Requests);
    }

    [Fact]
    public async Task Already_installed_pack_can_be_reused_offline_without_transport_or_process()
    {
        using var policy = ModelNetworkPolicy.OverrideForTests(false);
        var internet = Internet(enabled: false);
        var transport = new InertTransport();
        using var http = new HttpClient(transport);
        var packs = Packs(http, internet);
        string folder = Path.Combine(_root.FullName, "packs", Tag);
        string python = ManagedPythonRuntime.VenvPython(Path.Combine(folder, "venv"));
        Directory.CreateDirectory(Path.GetDirectoryName(python)!);
        File.WriteAllText(python, "Inert installed-pack sentinel; not executable.");
        using var jobs = Jobs(packs, Offers());

        var completed = await TerminalAsync(jobs, jobs.Start(Tag).Id);

        Assert.Equal("completed", completed.State);
        Assert.Equal(folder, completed.InstalledPath);
        Assert.False(internet.GetEnabled());
        Assert.Equal(0, transport.Requests);
    }

    [Fact]
    public async Task A_new_pack_does_not_dispatch_under_a_replacement_Internet_period()
    {
        using var policy = ModelNetworkPolicy.OverrideForTests(false);
        var internet = Internet(enabled: true);
        var transport = new InertTransport();
        using var http = new HttpClient(transport);
        var packs = Packs(http, internet);
        var original = Assert.IsType<RuntimeDependencyInternetAdmission>(packs.CaptureInstallAdmission());
        internet.SetEnabled(false);
        internet.SetEnabled(true);

        await Assert.ThrowsAsync<InvalidOperationException>(() => packs.InstallAsync(Tag, null,
            CancellationToken.None, original));

        Assert.Equal(0, transport.Requests);
    }

    [Fact]
    public async Task Turning_off_Internet_retires_the_in_flight_release_request()
    {
        using var policy = ModelNetworkPolicy.OverrideForTests(false);
        var internet = Internet(enabled: true);
        var transport = new InertTransport(hold: true);
        using var http = new HttpClient(transport);
        using var jobs = Jobs(Packs(http, internet), Offers());
        var queued = jobs.Start(Tag);
        await transport.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        internet.SetEnabled(false);
        internet.SetEnabled(true);

        var cancelled = await TerminalAsync(jobs, queued.Id);
        Assert.Equal("cancelled", cancelled.State);
        Assert.Contains("original Internet permission ended", cancelled.Progress, StringComparison.Ordinal);
        Assert.True(transport.ObservedCancellation);
        Assert.Equal(1, transport.Requests);
        Assert.False(Directory.Exists(Path.Combine(_root.FullName, "packs")));
    }

    [Fact]
    public void Manual_pack_entry_uses_shared_Internet_and_passes_admission_to_all_network_capable_stages()
    {
        string pack = ReadCoreFile("ExLlamaV3ManagedPackService.cs");
        string jobs = ReadCoreFile("ExLlamaV3InstallJobService.cs");
        string routes = ReadCoreFile("RuntimeHardwareEndpointExtensions.cs");
        Assert.Contains("CaptureInstallAdmission()", jobs, StringComparison.Ordinal);
        Assert.Contains("RunAsync(entry, admission)", jobs, StringComparison.Ordinal);
        Assert.Contains("gaming.Token, admission)", jobs, StringComparison.Ordinal);
        Assert.Contains("if (IsInstalled(tag)) return PackageRoot(tag);", pack, StringComparison.Ordinal);
        Assert.Contains("CreateLinkedTokenSource(caller, admission.Epoch)", pack, StringComparison.Ordinal);
        Assert.Contains("GetReleaseByTagAsync(tag, ct, admission)", pack, StringComparison.Ordinal);
        Assert.Contains("PythonVersion, ct, admission)", pack, StringComparison.Ordinal);
        Assert.Contains("TimeSpan.FromMinutes(30), null, admission)", pack, StringComparison.Ordinal);
        Assert.Contains("wheelPath, progress, ct, admission)", pack, StringComparison.Ordinal);
        Assert.Contains("\"exllamav3-wheel\", admission)", pack, StringComparison.Ordinal);
        Assert.Contains("admission.Start(() => _http.SendAsync(request, ct))", pack, StringComparison.Ordinal);
        Assert.Contains("using HttpResponseMessage response = await admission.Start(() => _http.SendAsync(",
            pack, StringComparison.Ordinal);
        Assert.Contains("new ExLlamaV3ManagedPackService(", routes, StringComparison.Ordinal);
        Assert.Contains("internet: app.Services.GetRequiredService<InternetSettingsService>());", routes, StringComparison.Ordinal);
    }

    private InternetSettingsService Internet(bool enabled)
    {
        var internet = new InternetSettingsService(_root.FullName);
        internet.SetEnabled(enabled);
        return internet;
    }

    private ManagedAiUpdateStore Offers() => new(Path.Combine(_root.FullName, "offers.json"));

    private ExLlamaV3ManagedPackService Packs(HttpClient http, InternetSettingsService internet) =>
        new(http, Path.Combine(_root.FullName, "packs"),
            () => GpuInventoryFixtures.Inventory(GpuInventoryFixtures.Nvidia()), internet);

    private static ExLlamaV3InstallJobService Jobs(ExLlamaV3ManagedPackService pack, ManagedAiUpdateStore offers) =>
        new(pack, offers) { GamingActive = () => false };

    private static async Task<ExLlamaV3InstallJobStatus> TerminalAsync(ExLlamaV3InstallJobService jobs, string id)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (true)
        {
            var status = Assert.IsType<ExLlamaV3InstallJobStatus>(jobs.Get(id));
            if (status.State is "completed" or "cancelled" or "failed") return status;
            await Task.Delay(10, deadline.Token);
        }
    }

    private static string ReadCoreFile(string file)
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        return File.ReadAllText(Path.Combine(root.FullName, "src", "PaRuX.Server", file));
    }

    private sealed class InertTransport(bool hold = false) : HttpMessageHandler
    {
        private int _requests;
        private int _cancelled;
        public int Requests => Volatile.Read(ref _requests);
        public bool ObservedCancellation => Volatile.Read(ref _cancelled) != 0;
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Interlocked.Increment(ref _requests);
            Assert.Equal("api.github.com", request.RequestUri!.Host);
            Assert.Contains("/releases/tags/", request.RequestUri.AbsolutePath, StringComparison.Ordinal);
            Entered.TrySetResult();
            if (hold)
            {
                try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    Interlocked.Exchange(ref _cancelled, 1);
                    throw;
                }
            }
            return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { RequestMessage = request };
        }
    }
}
