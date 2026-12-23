using Xunit;

namespace PaRuX.Server.Tests;

public sealed class PlayniteOptionalStartupWiringTests
{
    [Fact]
    public void Only_automatic_startup_keeps_a_live_opt_in_fence_through_the_existing_handoff()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        string app = Path.Combine(root.FullName, "src", "PaRuX.App");
        string startup = File.ReadAllText(Path.Combine(app, "MainWindow.PlayniteStartup.cs"));
        string normal = File.ReadAllText(Path.Combine(app, "MainWindow.ConsoleStartup.cs"));
        string logon = File.ReadAllText(Path.Combine(app, "MainWindow.LogonStartup.cs"));
        Assert.Contains("ownsStartupPreference?.Invoke() ?? true", startup);
        Assert.Contains("ownsStartupPreference: () => ConsoleStartupPreferenceStillEnabled(alwaysConsole: true)", startup);
        Assert.Contains("bool OwnsReviewedTvStartup() => ConsoleStartupPreferenceStillEnabled(alwaysConsole: false)", normal);
        Assert.Contains("ownsStartupPreference: OwnsReviewedTvStartup, reviewedStartupTv: reviewedTv", normal);
        Assert.Contains("ownsStartupPreference: explicitConsole ? null", logon);
        Assert.Contains("ownsStartupPreference: ownsStartupPreference", logon);
        Assert.Contains("if (ownsStartupPreference?.Invoke() ?? true) TryMinimizeForPlayniteConsole();", logon);

        int manual = startup.IndexOf("internal async Task<bool> TryDirectPlayniteConsoleAsync", StringComparison.Ordinal);
        Assert.True(manual >= 0);
        Assert.Contains("TryStartPlayniteConsoleAsync(explicitRequest: true);", startup[manual..]);
    }

    [Fact]
    public void Optional_startup_reads_before_admission_and_rechecks_after_await()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        string source = File.ReadAllText(Path.Combine(root.FullName, "src", "PaRuX.App", "MainWindow.PlayniteStartup.cs"));
        int begin = source.IndexOf("internal async Task ApplyPlayniteStartupAsync", StringComparison.Ordinal);
        int end = source.IndexOf("// The TV-facing game library", StringComparison.Ordinal);
        Assert.True(begin >= 0 && end > begin);
        string startup = source[begin..end];
        Assert.Contains("consoleEpoch == Volatile.Read(ref _playniteConsoleEpoch)", startup, StringComparison.Ordinal);
        Assert.Contains("!App.IsShuttingDown && !_playniteConsoleHandoffActive", startup, StringComparison.Ordinal);
        Assert.Contains("!_playniteDesktopFallbackAtStartup", startup, StringComparison.Ordinal);
        Assert.Contains("!GamingManager.Current.IsActive && !LocalAiController.Current.IsGameActive()", startup, StringComparison.Ordinal);
        Assert.Contains("!s.Settings.LaunchAtStartup || s.Settings.Skipped || !s.Component.Detected", startup, StringComparison.Ordinal);

        int status = startup.IndexOf("await PlayniteClient.Current.GetStatusAsync()", StringComparison.Ordinal);
        int admit = startup.IndexOf("_consoleLaunchAdmission.Wait(0)", StringComparison.Ordinal);
        int current = startup.IndexOf("if (!CanDispatch()) return;", StringComparison.Ordinal);
        int launch = startup.IndexOf("await PlayniteClient.Current.LaunchAtStartupAsync(PlayniteDisplayId())", StringComparison.Ordinal);
        int watch = startup.IndexOf("if (IsCurrent() && result.Succeeded", StringComparison.Ordinal);
        int release = startup.IndexOf("finally { _consoleLaunchAdmission.Release(); }", StringComparison.Ordinal);
        Assert.True(status >= 0 && status < admit && admit < current && current < launch && launch < watch && watch < release);
    }
    [Fact]
    public void Independent_startup_has_a_distinct_owner_route_and_never_uses_manual_fallback()
    {
        const string endpoint = "src/PaRuX.Server/Orchestration/Gaming/Playnite/PlayniteEndpoints.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, endpoint))) root = root.Parent;
        Assert.NotNull(root);
        string core = File.ReadAllText(Path.Combine(root.FullName, endpoint));
        int begin = core.IndexOf("app.MapPost(root + \"/launch-at-startup\"", StringComparison.Ordinal);
        int next = core.IndexOf("app.MapPost(root + \"/launch-connected-tv\"", StringComparison.Ordinal);
        Assert.True(begin >= 0 && next > begin);
        string route = core[begin..next];
        Assert.Contains("launcher.LaunchAtStartup(", route);
        Assert.Contains("!ct.IsCancellationRequested && !session.GameRunningAtDispatch && !runtime.GamingMode", route);
        Assert.Contains("}).RequireDesktopOwner();", route);

        string client = File.ReadAllText(Path.Combine(root.FullName, "src/PaRuX.App/Services/PlayniteClient.cs"));
        int clientBegin = client.IndexOf("LaunchAtStartupAsync(", StringComparison.Ordinal);
        int clientEnd = client.IndexOf("LaunchForConnectedTvAsync(", StringComparison.Ordinal);
        Assert.True(clientBegin >= 0 && clientEnd > clientBegin);
        Assert.Contains("HttpMethod.Post, Root + \"/launch-at-startup\"", client[clientBegin..clientEnd]);
        Assert.DoesNotContain("LaunchAsync(", client[clientBegin..clientEnd]);
    }

    [Fact]
    public void Reviewed_selected_tv_startup_maps_only_an_exact_owner_route_and_disables_generic_fallback()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        string Source(string name) => File.ReadAllText(Path.Combine(root.FullName, "src", name));
        string core = Source("PaRuX.Server/Orchestration/Gaming/Playnite/PlayniteEndpoints.cs");
        int begin = core.IndexOf("app.MapPost(root + \"/launch-reviewed-tv-startup\"", StringComparison.Ordinal);
        int end = core.IndexOf("app.MapPost(root + \"/switch\"", StringComparison.Ordinal);
        Assert.True(begin >= 0 && end > begin);
        Assert.Contains(".RequireDesktopOwner().WithMetadata(new RequestSizeLimitAttribute(1024))", core[begin..end]);
        string startup = Source("PaRuX.App/MainWindow.PlayniteStartup.cs");
        string client = Source("PaRuX.App/Services/PlayniteClient.cs");
        Assert.Contains("!_reviewedTvStartupClaimed", startup);
        Assert.Contains("LaunchReviewedTvStartupAsync(", startup);
        Assert.Contains("Root + \"/launch-reviewed-tv-startup\"", client);
        Assert.Contains("requireNoStore: true, mayDispatch, ct", client);
        Assert.Contains("allowUnattestedWhenPlatformUnsupported: false", client);
    }

    [Fact]
    public void Manual_console_start_rechecks_shutting_down_gaming_and_cancellation_during_preflight()
    {
        const string relative = "src/PaRuX.App/MainWindow.PlayniteStartup.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string source = File.ReadAllText(Path.Combine(root.FullName, relative));
        int begin = source.IndexOf("Task<ConsolePlayniteStartResult> TryStartPlayniteConsoleAsync", StringComparison.Ordinal);
        int end = source.IndexOf("finally { _consoleLaunchAdmission.Release(); }", begin, StringComparison.Ordinal);
        string startup = source[begin..end];
        Assert.Contains("!App.IsShuttingDown && !cancellationToken.IsCancellationRequested", startup);
        Assert.Contains("!GamingManager.Current.IsActive", startup);
        Assert.Contains("!LocalAiController.Current.IsGameActive()", startup);
        int status = startup.IndexOf("await PlayniteClient.Current.GetStatusAsync(cancellationToken)", StringComparison.Ordinal);
        int topology = startup.IndexOf("await GamingCoreTopologyProvider.Provider.ReadAsync(cancellationToken)", StringComparison.Ordinal);
        int publish = startup.IndexOf("RefreshTvSettingsFromSnapshot(topology);", StringComparison.Ordinal);
        int launch = startup.IndexOf("await PlayniteClient.Current.LaunchAsync(PlayniteModes.Console, PlayniteDisplayId(), cancellationToken", StringComparison.Ordinal);
        int stale = startup.IndexOf("if (automaticTv == null && !CanDispatchManual())", launch, StringComparison.Ordinal);
        int handoff = startup.IndexOf("_playniteConsoleHandoffActive = true;", StringComparison.Ordinal);
        Assert.True(status >= 0 && status < topology && topology < publish && publish < launch && launch < stale && stale < handoff);
        Assert.Contains("if (!CanDispatchManual())", startup[status..topology]);
        Assert.Contains("if (!CanDispatchManual())", startup[topology..publish]);
        Assert.Contains("if (automaticTv == null && !CanDispatchManual())", startup[publish..launch]);
        Assert.Contains("ConsolePlayniteStartResult.AcceptedWithoutDesktopHandoff", startup[stale..handoff]);
        Assert.Contains("_playniteAcceptedWithoutDesktopHandoff = true;", startup[stale..handoff]);
        Assert.DoesNotContain("BeginPlayniteReturnWatch", startup[stale..handoff]);
        Assert.Contains("!_playniteAcceptedWithoutDesktopHandoff && consoleEpoch", source);
        Assert.Contains("return result is ConsolePlayniteStartResult.DesktopFallback or ConsolePlayniteStartResult.AcceptedWithoutDesktopHandoff;", source);
    }

    [Fact]
    public void Foreground_side_effects_do_not_follow_a_direct_console_refusal_over_a_game()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        string Read(string name) => File.ReadAllText(Path.Combine(root.FullName, "src", "PaRuX.App", "MainWindow." + name + ".cs"));

        string startup = Read("PlayniteStartup");
        int decision = startup.IndexOf("private static bool CanChangePlayniteForeground()", StringComparison.Ordinal);
        int minimize = startup.IndexOf("internal bool TryMinimizeForPlayniteConsole()", StringComparison.Ordinal);
        Assert.True(decision >= 0 && minimize > decision);
        string gate = startup[decision..minimize];
        Assert.Contains("!App.IsShuttingDown", gate);
        Assert.Contains("!GamingManager.Current.IsActive", gate);
        Assert.Contains("!LocalAiController.Current.IsGameActive()", gate);
        int beforeMinimize = startup.IndexOf("if (!CanChangePlayniteForeground()", minimize, StringComparison.Ordinal);
        Assert.True(beforeMinimize > minimize && beforeMinimize < startup.IndexOf("p.Minimize();", minimize, StringComparison.Ordinal));
        Assert.Contains("TryMinimizeForPlayniteConsole();", Read("LogonStartup"));
        Assert.Contains("TryMinimizeForPlayniteConsole())", Read("ConsoleStartup"));
        int retry = startup.IndexOf("bool MayRaise()", StringComparison.Ordinal);
        int handoffRaise = startup.IndexOf("MayRaise, TimeSpan.FromSeconds(12)", StringComparison.Ordinal);
        Assert.True(retry >= 0 && handoffRaise > retry);
        Assert.Contains("&& CanChangePlayniteForeground();", startup[retry..handoffRaise]);
        string mode = File.ReadAllText(Path.Combine(root.FullName, "src", "PaRuX.App", "Services", "ConsoleModeReadiness.cs"));
        Assert.Contains("or ConsolePlayniteStartResult.AcceptedWithoutDesktopHandoff => ConsoleStartFollowUp.StayOpen", mode);

        string launcher = Read("PlayniteLauncher");
        int direct = launcher.IndexOf("await TryDirectPlayniteConsoleAsync()", StringComparison.Ordinal);
        int lateGame = launcher.IndexOf("RequiresGamePreflight(action) && !CanChangePlayniteForeground()", direct, StringComparison.Ordinal);
        Assert.True(direct >= 0 && lateGame > direct && lateGame < launcher.IndexOf("PadBringForward();", direct, StringComparison.Ordinal));
    }
}
