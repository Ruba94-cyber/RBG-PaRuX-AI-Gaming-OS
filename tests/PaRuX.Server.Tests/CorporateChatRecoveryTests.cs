using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using PaRuX.Contracts;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CorporateChatRecoveryTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("parux-corporate-recovery-").FullName;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Confirmed_missing_pin_restores_only_the_packaged_default_once(bool displacedLibrary)
    {
        Rig rig = CreateRig(displacedLibrary);
        string before = File.ReadAllText(rig.Roles);
        var review = Assert.IsType<CorporateChatRecoveryReview>(rig.Service.Review(default));
        Assert.Equal("starter-fixture.gguf", review.StarterName);
        Assert.Equal(65536, review.StarterBytes);
        Assert.Equal(before, File.ReadAllText(rig.Roles));
        Assert.Equal(0, rig.Saves);
        Assert.False(File.Exists(ManualSelectionGate.LockFilePath(Path.GetDirectoryName(rig.Roles))));
        Assert.Null(rig.Service.Apply(Guid.NewGuid(), default));

        var receipt = Assert.IsType<CorporateChatRecoveryReceipt>(rig.Service.Apply(review.ReviewId, default));
        Assert.Equal(review.ReviewId, receipt.ReviewId);
        Assert.Equal(review.StarterName, receipt.StarterName);
        Assert.Equal(review.StarterBytes, receipt.StarterBytes);
        Assert.Equal(1, rig.Saves);
        var after = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(rig.Roles))!;
        Assert.DoesNotContain("standard", after.Keys);
        Assert.Equal("fixture embedding preference", after["embedding"]);
        Assert.True(File.Exists(rig.Starter));
        Assert.Null(rig.Service.Apply(review.ReviewId, default));
        Assert.Null(rig.Service.Review(default));
    }

    [Theory]
    [InlineData("valid")]
    [InlineData("uncertain-length")]
    [InlineData("uncertain-marker")]
    [InlineData("no-package-marker")]
    [InlineData("no-cpu")]
    [InlineData("not-corporate")]
    [InlineData("unreadable-roles")]
    public void No_review_can_reclassify_a_valid_or_unconfirmed_choice_as_unavailable(string scenario)
    {
        bool confirmedLibrary = scenario is "valid" or "uncertain-length" or "uncertain-marker";
        Rig rig = CreateRig(!confirmedLibrary);
        switch (scenario)
        {
            case "valid": WriteModel(rig.Previous); break;
            case "uncertain-length": WriteModel(rig.Previous, 65537); break;
            case "uncertain-marker": File.WriteAllText(rig.LibraryMarker, "not a verified library ID"); break;
            case "no-package-marker": File.Delete(rig.Marker); break;
            case "no-cpu": File.Delete(rig.Cpu); break;
            case "not-corporate": rig.Corporate = false; break;
            case "unreadable-roles": File.WriteAllText(rig.Roles, "{"); break;
        }
        byte[] reviewed = File.ReadAllBytes(rig.Roles);
        Assert.Null(rig.Service.Review(default));
        Assert.Equal(0, rig.Saves);
        Assert.Equal(reviewed, File.ReadAllBytes(rig.Roles));
    }

    [Theory]
    [InlineData("saved-selection")]
    [InlineData("original-library-returned")]
    [InlineData("package-starter")]
    [InlineData("package-cpu")]
    [InlineData("expiry")]
    public void Stale_review_leaves_new_preferences_and_package_state_untouched(string scenario)
    {
        Rig rig = CreateRig(displacedLibrary: false);
        var review = Assert.IsType<CorporateChatRecoveryReview>(rig.Service.Review(default));
        switch (scenario)
        {
            case "saved-selection":
                File.WriteAllText(rig.Roles, """{"standard":"new fixture choice","embedding":"another fixture preference"}""");
                break;
            case "original-library-returned": WriteModel(rig.Previous); break;
            case "package-starter": WriteModel(rig.Starter, 65537); break;
            case "package-cpu": File.WriteAllBytes(rig.Cpu, new byte[8193]); break;
            case "expiry": rig.Clock.Ticks += CorporateChatRecovery.ReviewLifetime.Ticks; break;
        }
        string before = File.ReadAllText(rig.Roles);
        Assert.Null(rig.Service.Apply(review.ReviewId, default));
        Assert.Null(rig.Service.Apply(review.ReviewId, default));
        Assert.Equal(0, rig.Saves);
        Assert.Equal(before, File.ReadAllText(rig.Roles));
    }

    [Fact]
    public async Task A_newer_writer_committing_under_the_same_lease_retires_the_waiting_recovery()
    {
        Rig rig = CreateRig(displacedLibrary: true);
        var review = Assert.IsType<CorporateChatRecoveryReview>(rig.Service.Review(default));
        const string replacement = """{"standard":"new fixture choice","embedding":"retain this fixture setting"}""";
        using var attempted = new ManualResetEventSlim();
        rig.OnModeCheck = () => attempted.Set();
        Task<CorporateChatRecoveryReceipt?> pending;
        using (ManualSelectionGate.AcquireWrite(Path.GetDirectoryName(rig.Roles)))
        {
            pending = Task.Run(() => rig.Service.Apply(review.ReviewId, default));
            Assert.True(attempted.Wait(TimeSpan.FromSeconds(5)));
            File.WriteAllText(rig.Roles, replacement);
        }
        Assert.Null(await pending.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(0, rig.Saves);
        Assert.Equal(replacement, File.ReadAllText(rig.Roles));
    }

    [Fact]
    public void Opening_a_new_review_retires_only_the_previous_ticket()
    {
        Rig rig = CreateRig(displacedLibrary: true);
        var old = Assert.IsType<CorporateChatRecoveryReview>(rig.Service.Review(default));
        var current = Assert.IsType<CorporateChatRecoveryReview>(rig.Service.Review(default));
        Assert.NotEqual(old.ReviewId, current.ReviewId);
        Assert.Null(rig.Service.Apply(old.ReviewId, default));
        Assert.NotNull(rig.Service.Apply(current.ReviewId, default));
        Assert.Equal(1, rig.Saves);
    }

    [Fact]
    public void Writer_return_without_the_exact_persisted_change_never_produces_a_receipt()
    {
        Rig rig = CreateRig(displacedLibrary: true);
        rig.Persist = false;
        string original = File.ReadAllText(rig.Roles);
        var review = Assert.IsType<CorporateChatRecoveryReview>(rig.Service.Review(default));
        Assert.Null(rig.Service.Apply(review.ReviewId, default));
        Assert.Equal(1, rig.Saves);
        Assert.Equal(original, File.ReadAllText(rig.Roles));
        Assert.Null(rig.Service.Apply(review.ReviewId, default));
    }

    [Theory]
    [InlineData("desktop", true)]
    [InlineData("desktop", false)]
    [InlineData("browser", true)]
    [InlineData("paired", true)]
    public async Task Production_review_and_apply_routes_require_exact_loopback_desktop_owner(string principal, bool loopback)
    {
        Rig rig = CreateRig(displacedLibrary: true);
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        await using var app = builder.Build();
        app.Use(async (http, next) =>
        {
            http.Items["PaRuXOwner"] = principal;
            http.Connection.RemoteIpAddress = loopback ? IPAddress.Loopback : IPAddress.Parse("192.0.2.1");
            await next();
        });
        app.MapCorporateChatRecovery(rig.Service);
        await app.StartAsync();

        using var client = app.GetTestClient();
        bool owner = principal == "desktop" && loopback;
        using var response = await client.PostAsync(CorporateChatRecoveryEndpoints.ReviewRoute, null);
        Assert.Equal(owner ? HttpStatusCode.OK : HttpStatusCode.Forbidden, response.StatusCode);
        var review = owner
            ? Assert.IsType<CorporateChatRecoveryReview>(await response.Content.ReadFromJsonAsync<CorporateChatRecoveryReview>())
            : Assert.IsType<CorporateChatRecoveryReview>(rig.Service.Review(default));
        if (owner)
        {
            string body = await response.Content.ReadAsStringAsync();
            Assert.True(response.Headers.CacheControl?.NoStore == true);
            Assert.DoesNotContain(_root, body, StringComparison.Ordinal);
            Assert.DoesNotContain("corporate-library-v1:", body);
        }
        Assert.Equal(0, rig.Saves);
        using var result = await client.PostAsJsonAsync(CorporateChatRecoveryEndpoints.ApplyRoute,
            new ApplyCorporateChatRecoveryRequest(review.ReviewId));
        Assert.Equal(owner ? HttpStatusCode.OK : HttpStatusCode.Forbidden, result.StatusCode);
        Assert.Equal(owner ? 1 : 0, rig.Saves);
        if (!owner) return;

        var receipt = Assert.IsType<CorporateChatRecoveryReceipt>(await result.Content.ReadFromJsonAsync<CorporateChatRecoveryReceipt>());
        Assert.Equal(review.ReviewId, receipt.ReviewId);
        Assert.Equal(review.StarterName, receipt.StarterName);
        Assert.True(result.Headers.CacheControl?.NoStore == true);
        using var replayed = await client.PostAsJsonAsync(CorporateChatRecoveryEndpoints.ApplyRoute,
            new ApplyCorporateChatRecoveryRequest(review.ReviewId));
        Assert.Equal(HttpStatusCode.Conflict, replayed.StatusCode);
    }

    private Rig CreateRig(bool displacedLibrary)
    {
        string models = Directory.CreateDirectory(Path.Combine(_root, "models")).FullName;
        string original = displacedLibrary ? Directory.CreateDirectory(Path.Combine(_root, "original-models")).FullName : models;
        string chosen = Path.Combine(original, "selected-fixture.gguf");
        WriteModel(chosen);
        var pin = Assert.IsType<string>(CorporatePortableRolePin.EncodeManagedChoice(original, chosen));
        if (!displacedLibrary) File.Delete(chosen);
        else WriteModel(Path.Combine(models, "independent-fixture.gguf"));

        string starter = Path.Combine(models, "starter-fixture.gguf");
        WriteModel(starter);
        string marker = Path.Combine(models, ".corporate-default-model");
        File.WriteAllText(marker, Path.GetFileName(starter));
        string runtime = Path.Combine(_root, "runtime");
        string cpu = Path.Combine(Directory.CreateDirectory(Path.Combine(runtime, "llama.cpp-b12345-cpu")).FullName, "llama-server.exe");
        File.WriteAllBytes(cpu, new byte[8192]);
        CorporateCpuPackageFixture.WriteAppLocalDependencies(Path.GetDirectoryName(cpu)!);
        string roles = Path.Combine(_root, "model-role-overrides.json");
        File.WriteAllText(roles, JsonSerializer.Serialize(new Dictionary<string, string>
        {
            ["standard"] = pin, ["embedding"] = "fixture embedding preference"
        }));
        return new(roles, starter, marker, cpu, Path.Combine(models, Path.GetFileName(chosen)),
            Path.Combine(models, CorporatePortableRolePin.MarkerName), models, runtime);
    }

    private static void WriteModel(string path, int bytes = 65536)
    {
        byte[] model = new byte[bytes];
        "GGUF"u8.CopyTo(model);
        File.WriteAllBytes(path, model);
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private sealed class ManualClock : TimeProvider
    {
        internal long Ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Ticks;
    }

    private sealed class Rig(string roles, string starter, string marker, string cpu, string previous,
        string libraryMarker, string models, string runtime)
    {
        public bool Corporate = true;
        public int Saves;
        public bool Persist = true;
        public Action? OnModeCheck;
        public readonly ManualClock Clock = new();
        public string Roles => roles;
        public string Starter => starter;
        public string Marker => marker;
        public string Cpu => cpu;
        public string Previous => previous;
        public string LibraryMarker => libraryMarker;
        private CorporateChatRecovery? _service;
        public CorporateChatRecovery Service => _service ??= new(() => { OnModeCheck?.Invoke(); return Corporate; },
            () => Roles, () => models,
            () => BundledCpuRuntimeSelection.ObserveCorporate(runtime, Path.GetFileName(Cpu)),
            (file, values) => { Saves++; if (Persist) File.WriteAllText(file, JsonSerializer.Serialize(values)); }, Clock);
    }
}
