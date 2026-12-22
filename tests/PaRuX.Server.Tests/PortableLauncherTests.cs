using System.Diagnostics;
using PaRuX.Launcher;
using Xunit;

namespace PaRuX.Server.Tests;

// The enclosing PaRuX.Server namespace has its own LaunchPlan; these tests mean the launcher's.
using LaunchPlan = PaRuX.Launcher.LaunchPlan;

/// <summary>
/// The root PaRuX.exe of the layered portable packages. src/PaRuX.Launcher's LauncherCore and KillOnCloseJob are
/// compiled into this test assembly and exercised with a stand-in application (a copy of cmd.exe placed at
/// app\PaRuX.exe): path resolution, argument and exit-code propagation, working directory, the missing-app
/// message and the kill-on-close Job Object. The published single-file launcher itself is not started here.
/// </summary>
public sealed class PortableLauncherTests : IDisposable
{
    private readonly string _package = Path.Combine(Path.GetTempPath(), "parux-launcher-" + Guid.NewGuid().ToString("N"));

    public PortableLauncherTests() => Directory.CreateDirectory(_package);

    public void Dispose()
    {
        try { Directory.Delete(_package, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static readonly string[] DesktopCompanions = ["PaRuX.dll", "PaRuX.deps.json", "PaRuX.runtimeconfig.json"];

    private static bool IsDesktopPayloadLeaf(string path, LaunchPlan plan) =>
        path == plan.AppExecutable || DesktopCompanions.Any(leaf => path == Path.Combine(plan.WorkingDirectory, leaf));

    private static void AddFixtureCompanions(string appDirectory)
    {
        foreach (string leaf in DesktopCompanions)
            File.WriteAllText(Path.Combine(appDirectory, leaf), "Inert fixture; launcher observes metadata only.");
    }

    /// <summary>A package whose "application" is cmd.exe: it returns the exit code it is told to.</summary>
    private string PackageWithFakeApp()
    {
        string app = Path.Combine(_package, "app");
        Directory.CreateDirectory(app);
        File.Copy(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe"), Path.Combine(app, "PaRuX.exe"));
        AddFixtureCompanions(app);
        return _package;
    }

    [Fact]
    public void The_plan_points_at_app_PaRuX_exe_next_to_the_launcher_and_keeps_every_argument()
    {
        string[] args = { "--exit", "--flag=value", "path with spaces", "" };

        PaRuX.Launcher.LaunchPlan plan = LauncherCore.Plan(_package, args);

        Assert.Equal(Path.Combine(_package, "app", "PaRuX.exe"), plan.AppExecutable);
        Assert.Equal(Path.Combine(_package, "app"), plan.WorkingDirectory);
        Assert.Equal(args, plan.Arguments);
    }

    [Fact]
    public void A_missing_application_reports_the_expected_path_and_returns_a_nonzero_code_without_starting_anything()
    {
        var messages = new List<string>();

        int exit = LauncherCore.Run(_package, Array.Empty<string>(), messages.Add);

        Assert.NotEqual(0, exit);
        Assert.Equal(LauncherCore.ExitAppMissing, exit);
        string message = Assert.Single(messages);
        Assert.Contains(Path.Combine(_package, "app", "PaRuX.exe"), message, StringComparison.Ordinal);
        Assert.Contains("Extract the complete ZIP again", message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_launcher_that_sits_in_a_legacy_flat_folder_does_not_run_a_sibling_PaRuX_exe()
    {
        // PaRuX.exe beside the launcher is the launcher itself in a real package; only app\PaRuX.exe counts.
        File.WriteAllText(Path.Combine(_package, "PaRuX.exe"), "Inert test fixture; not executable.");
        var messages = new List<string>();

        Assert.Equal(LauncherCore.ExitAppMissing, LauncherCore.Run(_package, new[] { "/c", "exit", "0" }, messages.Add));
        Assert.Single(messages);
    }

    [Theory]
    [InlineData(5, "Access was denied", "file permissions and application policy")]
    [InlineData(740, "PaRuX Portable does not request it", "approved Portable package")]
    [InlineData(577, "signature or application-control policy", "Ask IT")]
    [InlineData(1260, "signature or application-control policy", "Ask IT")]
    [InlineData(3, "path was not available at launch", "app folder")]
    [InlineData(193, "invalid, or incompatible", "Windows x64 Portable ZIP")]
    [InlineData(12345, "folder remains accessible", "report the error to IT")]
    [InlineData(null, "folder remains accessible", "report the error to IT")]
    public void Start_refusal_preserves_the_error_code_and_gives_a_safe_recovery(int? code, string reason, string nextStep)
    {
        string message = LauncherCore.StartFailureMessage(code);

        Assert.Contains(reason, message, StringComparison.Ordinal);
        Assert.Contains(nextStep, message, StringComparison.Ordinal);
        if (code.HasValue) Assert.Contains($"(Windows error {code})", message, StringComparison.Ordinal);
        else Assert.DoesNotContain("Windows error", message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(FileAttributes.ReparsePoint)]
    [InlineData(FileAttributes.Offline)]
    [InlineData(FileAttributes.Device)]
    [InlineData((FileAttributes)0x00040000)]
    [InlineData((FileAttributes)0x00400000)]
    public void Observed_unavailable_ancestor_stops_before_metadata_for_the_child_or_dispatch(FileAttributes unavailable)
    {
        var plan = LauncherCore.Plan(_package, []);
        var reads = new List<string>();
        var problems = new List<string>();
        int dispatched = 0;
        int state = LauncherCore.RunWithPathPreflight(plan, problems.Add, _ => ++dispatched, path =>
        {
            reads.Add(path);
            Assert.NotEqual(plan.AppExecutable, path);
            return path == _package ? FileAttributes.Directory | unavailable : FileAttributes.Directory;
        });
        Assert.Equal(LauncherCore.ExitStartFailed, state);
        Assert.Equal(0, dispatched);
        Assert.Equal(_package, reads[^1]);
        Assert.DoesNotContain(plan.WorkingDirectory, reads);
        Assert.Contains("redirected or not available", Assert.Single(problems), StringComparison.Ordinal);
        Assert.DoesNotContain(_package, problems[0], StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(FileAttributes.ReparsePoint)]
    [InlineData(FileAttributes.Offline)]
    [InlineData(FileAttributes.Device)]
    [InlineData((FileAttributes)0x00040000)]
    [InlineData((FileAttributes)0x00400000)]
    public void Observed_unavailable_payload_never_dispatches_even_with_an_ordinary_folder(FileAttributes unavailable)
    {
        var plan = LauncherCore.Plan(_package, []);
        var problems = new List<string>();
        int dispatched = 0;
        Assert.Equal(LauncherCore.ExitStartFailed,
            LauncherCore.RunWithPathPreflight(plan, problems.Add, _ => ++dispatched, path =>
                path == plan.AppExecutable ? unavailable : FileAttributes.Directory));
        Assert.Equal(0, dispatched);
        Assert.Contains("redirected or not available", Assert.Single(problems), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("missing", LauncherCore.ExitAppMissing, "Extract the complete ZIP")]
    [InlineData("denied", LauncherCore.ExitStartFailed, "Access was denied")]
    [InlineData("io", LauncherCore.ExitStartFailed, "could not start")]
    public void Missing_and_inaccessible_metadata_are_not_ordinary_and_preserve_existing_messages(
        string failure, int expectedCode, string expectedMessage)
    {
        var plan = LauncherCore.Plan(_package, []);
        var messages = new List<string>();
        int dispatched = 0;
        Assert.Equal(expectedCode, LauncherCore.RunWithPathPreflight(plan, messages.Add, _ => ++dispatched, path =>
        {
            if (path != plan.WorkingDirectory) return FileAttributes.Directory;
            throw failure switch
            {
                "missing" => new DirectoryNotFoundException(),
                "denied" => new UnauthorizedAccessException(),
                _ => new IOException()
            };
        }));
        Assert.Equal(0, dispatched);
        Assert.Contains(expectedMessage, Assert.Single(messages), StringComparison.Ordinal);
    }

    [Fact]
    public void Ordinary_package_metadata_admits_only_the_original_plan_after_ancestor_first_observation()
    {
        string[] args = ["--exit", "name with spaces", ""];
        var plan = LauncherCore.Plan(_package, args);
        var visited = new List<string>();
        var errors = new List<string>();
        int dispatched = 0;
        int result = LauncherCore.RunWithPathPreflight(plan, errors.Add, actual =>
        {
            dispatched++;
            Assert.Same(plan, actual);
            Assert.Equal(args, actual.Arguments);
            Assert.Equal(new[] { _package, plan.WorkingDirectory, plan.AppExecutable }
                .Concat(DesktopCompanions.Select(leaf => Path.Combine(plan.WorkingDirectory, leaf))), visited.TakeLast(6));
            return 17;
        }, path =>
        {
            visited.Add(path);
            return IsDesktopPayloadLeaf(path, plan) ? FileAttributes.Archive : FileAttributes.Directory;
        });
        Assert.Equal(17, result);
        Assert.Equal(1, dispatched);
        Assert.Empty(errors);
    }

    [Theory]
    [InlineData("PaRuX.dll", "absent")]
    [InlineData("PaRuX.deps.json", "absent")]
    [InlineData("PaRuX.runtimeconfig.json", "absent")]
    [InlineData("PaRuX.deps.json", "directory")]
    [InlineData("PaRuX.dll", "offline")]
    [InlineData("PaRuX.runtimeconfig.json", "redirected")]
    public void Incomplete_desktop_publish_reports_an_actionable_failure_without_dispatch(string affected, string problem)
    {
        var plan = LauncherCore.Plan(_package, []);
        var reads = new List<string>();
        var diagnostics = new List<string>();
        int dispatched = 0;
        string affectedPath = Path.Combine(plan.WorkingDirectory, affected);
        int result = LauncherCore.RunWithPathPreflight(plan, diagnostics.Add, _ => { dispatched++; return 17; }, path =>
        {
            reads.Add(path);
            if (path == affectedPath)
                return problem switch
                {
                    "absent" => throw new FileNotFoundException(),
                    "directory" => FileAttributes.Directory,
                    "offline" => FileAttributes.Offline,
                    _ => FileAttributes.ReparsePoint
                };
            return IsDesktopPayloadLeaf(path, plan) ? FileAttributes.Archive : FileAttributes.Directory;
        });

        Assert.Equal(0, dispatched);
        Assert.Equal(affectedPath, reads[^1]);
        string diagnostic = Assert.Single(diagnostics);
        Assert.DoesNotContain(_package, diagnostic, StringComparison.Ordinal);
        if (problem is "absent" or "directory")
        {
            Assert.Equal(LauncherCore.ExitAppMissing, result);
            Assert.Contains(affected, diagnostic, StringComparison.Ordinal);
            Assert.Contains("Extract the complete ZIP again", diagnostic, StringComparison.Ordinal);
        }
        else
        {
            Assert.Equal(LauncherCore.ExitStartFailed, result);
            Assert.Contains("redirected or not available", diagnostic, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void The_current_corporate_shell_and_root_launcher_build_distinct_payloads()
    {
        string root = RepoRoot();
        string desktop = File.ReadAllText(Path.Combine(root, "src", "PaRuX.App", "PaRuX.App.csproj"));
        string launcher = File.ReadAllText(Path.Combine(root, "src", "PaRuX.Launcher", "PaRuX.Launcher.csproj"));
        string shell = File.ReadAllText(Path.Combine(root, "scripts", "build-corporate-app-shell.ps1"));
        Assert.Contains("<AssemblyName>PaRuX</AssemblyName>", desktop, StringComparison.Ordinal);
        Assert.DoesNotContain("<PublishSingleFile>true</PublishSingleFile>", desktop, StringComparison.Ordinal);
        Assert.Contains("<PublishSingleFile>true</PublishSingleFile>", launcher, StringComparison.Ordinal);
        Assert.Contains("$appDir = Join-Path $stageDir \"app\"", shell, StringComparison.Ordinal);
        Assert.Contains("dotnet publish $appProject -c Release -r win-x64 --self-contained true -o $appDir $common", shell, StringComparison.Ordinal);
        Assert.DoesNotContain("PublishSingleFile", shell, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(@"\\fixture.invalid\share\package\app", @"\\fixture.invalid\share")]
    [InlineData(@"\\fixture.invalid\share\package\app", @"\\FIXTURE.invalid\share\")]
    [InlineData(@"\\?\UNC\fixture.invalid\share\package\app", @"\\?\UNC\fixture.invalid\share")]
    [InlineData(@"\\?\UnC\fixture.invalid\share\package\app", @"\\?\UNC\fixture.invalid\share\")]
    public void Exact_bare_unc_boundary_skips_the_unsupported_metadata_probe(string working, string observed)
    {
        FileAttributes result = LauncherCore.ReadLaunchDirectoryAttributes(working, observed, _ =>
            throw new IOException("The OS does not provide bare share metadata."));
        Assert.Equal(FileAttributes.Directory, result);
    }

    [Theory]
    [InlineData(@"\\fixture.invalid\share\package\app", @"\\fixture.invalid\share\package")]
    [InlineData(@"\\?\UNC\fixture.invalid\share\package\app", @"\\?\UNC\fixture.invalid\share\package")]
    [InlineData(@"\\fixture.invalid\share\package\app", @"\\fixture.invalid\shared")]
    [InlineData(@"\\fixture.invalid\share\package\app", @"\\fixture.invalid")]
    [InlineData(@"\\fixture.invalid\share\package\app", @"\\fixture.invalid\share\\")]
    [InlineData(@"\\?\UNC\fixture.invalid\share\package\app", @"\\fixture.invalid\share")]
    [InlineData(@"\\fixture.invalid\share", @"\\fixture.invalid\share")]
    [InlineData(@"\\fixture.invalid\\share\app", @"\\fixture.invalid")]
    [InlineData(@"\\.\pipe\fixture\app", @"\\.\pipe")]
    [InlineData(@"\fixture.invalid\share\package\app", @"\fixture.invalid\share")]
    [InlineData(@"E:\Synthetic Portable\app", @"E:\")]
    [InlineData(@"\\?\E:\Synthetic Portable\app", @"\\?\E:\")]
    public void Nonboundaries_still_use_the_exact_metadata_reader(string working, string observed)
    {
        int reads = 0;
        FileAttributes result = LauncherCore.ReadLaunchDirectoryAttributes(working, observed, path =>
        {
            reads++;
            Assert.Equal(observed, path);
            return FileAttributes.Directory | FileAttributes.ReparsePoint;
        });
        Assert.Equal(FileAttributes.Directory | FileAttributes.ReparsePoint, result);
        Assert.Equal(1, reads);
    }

    [WindowsLauncherTheory]
    [InlineData(@"E:\Synthetic Portable", null)]
    [InlineData(@"\\fixture.invalid\synthetic-share\Synthetic Portable", @"\\fixture.invalid\synthetic-share")]
    [InlineData(@"\\?\UNC\fixture.invalid\synthetic-share\Synthetic Portable", @"\\?\UNC\fixture.invalid\synthetic-share")]
    public void Ordinary_windows_volume_or_unc_spellings_still_require_each_real_descendant(string folder, string? share)
    {
        var plan = LauncherCore.Plan(folder, []);
        var errors = new List<string>();
        var reads = new List<string>();
        int dispatched = 0;
        FileAttributes Observe(string path)
        {
            reads.Add(path);
            // On Windows this root normally fails even for a healthy share.
            if (share is not null && path.TrimEnd('\\').Equals(share, StringComparison.OrdinalIgnoreCase))
                throw new IOException("Synthetic bare share failure.");
            return IsDesktopPayloadLeaf(path, plan) ? FileAttributes.Archive : FileAttributes.Directory;
        }

        Assert.Equal(17, LauncherCore.RunWithPathPreflight(plan, errors.Add, _ => { dispatched++; return 17; }, Observe));
        Assert.Equal(1, dispatched);
        Assert.Empty(errors);
        Assert.Contains(plan.WorkingDirectory, reads);
        Assert.Contains(plan.AppExecutable, reads);
        if (share is null) Assert.Contains(Path.GetPathRoot(plan.WorkingDirectory)!, reads);

        foreach (string failure in new[] { "flagged", "missing", "denied" })
        {
            reads.Clear();
            errors.Clear();
            int result = LauncherCore.RunWithPathPreflight(plan, errors.Add, _ => { dispatched++; return 17; }, path =>
            {
                if (path == plan.WorkingDirectory)
                    return failure switch
                    {
                        "flagged" => FileAttributes.Directory | FileAttributes.Offline,
                        "missing" => throw new DirectoryNotFoundException(),
                        _ => throw new UnauthorizedAccessException(),
                    };
                return Observe(path);
            });
            Assert.Equal(failure == "missing" ? LauncherCore.ExitAppMissing : LauncherCore.ExitStartFailed, result);
            Assert.Equal(1, dispatched);
            Assert.DoesNotContain(plan.AppExecutable, reads);
            Assert.Single(errors);
        }
    }

    [Fact]
    public void The_packaged_launcher_compiles_the_shared_metadata_observation_without_an_additional_runtime_dependency()
    {
        string root = RepoRoot();
        string project = File.ReadAllText(Path.Combine(root, "src", "PaRuX.Launcher", "PaRuX.Launcher.csproj"));
        string source = File.ReadAllText(Path.Combine(root, "src", "PaRuX.Launcher", "LauncherCore.cs"));
        Assert.Contains("PaRuX.Contracts\\CorporatePackagePathObservation.cs", project, StringComparison.Ordinal);
        Assert.DoesNotContain("<ProjectReference", project, StringComparison.Ordinal);
        Assert.Contains("CorporatePackagePathObservation.InspectDirectoryChain", source, StringComparison.Ordinal);
        Assert.Contains("RunWithPathPreflight(Plan(launcherDirectory, arguments), reportError, plan => Start(", source, StringComparison.Ordinal);
    }

    [Fact]
    public void An_existing_invalid_executable_reports_start_failure_without_echoing_its_absolute_path()
    {
        string app = Path.Combine(_package, "app");
        Directory.CreateDirectory(app);
        string executable = Path.Combine(app, "PaRuX.exe");
        File.WriteAllText(executable, "Inert invalid executable format fixture.");
        AddFixtureCompanions(app);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(executable, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var messages = new List<string>();

        Assert.Equal(LauncherCore.ExitStartFailed, LauncherCore.Run(_package, [], messages.Add, useJob: false));
        string message = Assert.Single(messages);
        Assert.Contains("Windows could not start PaRuX.", message, StringComparison.Ordinal);
        Assert.DoesNotContain(_package, message, StringComparison.Ordinal);
    }

    [WindowsLauncherTheory]
    [InlineData(0)]
    [InlineData(7)]
    [InlineData(2)]   // what "PaRuX.exe --exit" returns when no instance was running
    [InlineData(123)]
    public void The_exit_code_of_the_application_is_the_exit_code_of_the_launcher(int code)
    {
        string package = PackageWithFakeApp();
        var messages = new List<string>();

        int exit = LauncherCore.Run(package, new[] { "/c", "exit", code.ToString() }, messages.Add);

        Assert.Equal(code, exit);
        Assert.Empty(messages);
    }

    [WindowsFact("Requires native Windows child argument semantics.")]
    public void Arguments_with_spaces_reach_the_application_as_one_argument()
    {
        string package = PackageWithFakeApp();

        // cmd.exe sees:  /c "exit 9"   (one quoted argument built by ProcessStartInfo.ArgumentList)
        int exit = LauncherCore.Run(package, new[] { "/c", "exit 9" }, _ => { });

        Assert.Equal(9, exit);
    }

    [WindowsFact("Requires native Windows child working-directory semantics.")]
    public void The_application_starts_with_app_as_its_working_directory()
    {
        string package = PackageWithFakeApp();

        // Succeeds with 11 only when the working directory is app\ (where the stand-in PaRuX.exe sits).
        int exit = LauncherCore.Run(package, new[] { "/c", "if exist PaRuX.exe (exit 11) else (exit 12)" }, _ => { });

        Assert.Equal(11, exit);
    }

    [WindowsFact("Requires native Windows Job Object and an owned fixture child.")]
    public void The_job_object_kills_the_child_when_the_last_handle_closes()
    {
        string ping = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "ping.exe");
        var info = new ProcessStartInfo(ping) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
        foreach (string a in new[] { "-n", "60", "127.0.0.1" }) info.ArgumentList.Add(a);
        using Process child = Process.Start(info)!;
        try
        {
            KillOnCloseJob? job = KillOnCloseJob.TryCreate();
            Assert.NotNull(job);
            Assert.True(job!.TryAssign(child), "The child could not be assigned to the job object.");
            Assert.False(child.HasExited);

            job.Dispose();   // the launcher dying has exactly this effect: the last job handle is closed

            Assert.True(child.WaitForExit(10_000), "The child survived the closing of its kill-on-close job.");
        }
        finally
        {
            if (!child.HasExited) child.Kill(entireProcessTree: true);
        }
    }

    [Fact]
    public void The_launcher_sources_stay_offline_unelevated_and_without_a_console()
    {
        string root = RepoRoot();
        string project = File.ReadAllText(Path.Combine(root, "src", "PaRuX.Launcher", "PaRuX.Launcher.csproj"));
        string manifest = File.ReadAllText(Path.Combine(root, "src", "PaRuX.Launcher", "app.manifest"));
        string sources = string.Concat(Directory.GetFiles(Path.Combine(root, "src", "PaRuX.Launcher"), "*.cs").Select(File.ReadAllText));

        Assert.Contains("<OutputType>WinExe</OutputType>", project, StringComparison.Ordinal);
        Assert.Contains("<AssemblyName>PaRuX</AssemblyName>", project, StringComparison.Ordinal);
        Assert.Contains("<RuntimeIdentifier>win-x64</RuntimeIdentifier>", project, StringComparison.Ordinal);
        Assert.Contains("<SelfContained>true</SelfContained>", project, StringComparison.Ordinal);
        Assert.Contains("<PublishSingleFile>true</PublishSingleFile>", project, StringComparison.Ordinal);
        Assert.Contains("<PublishTrimmed>true</PublishTrimmed>", project, StringComparison.Ordinal);
        Assert.Contains("<Version>$(PaRuXProductVersion)</Version>", project, StringComparison.Ordinal);
        Assert.Contains("level=\"asInvoker\"", manifest, StringComparison.Ordinal);
        Assert.DoesNotContain("requireAdministrator", manifest, StringComparison.Ordinal);

        foreach (string forbidden in new[] { "System.Net", "HttpClient", "Socket", "Verb = \"runas\"", "runas", "UseShellExecute = true" })
            Assert.DoesNotContain(forbidden, sources, StringComparison.Ordinal);
        Assert.Contains("0x2000", sources, StringComparison.Ordinal); // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
        Assert.Contains("PARUX_LAUNCHER_NO_UI", sources, StringComparison.Ordinal);
    }

    [Fact]
    public void The_release_version_contract_covers_the_launcher_project()
    {
        string root = RepoRoot();
        string versionTest = File.ReadAllText(Path.Combine(root, "tests", "PaRuX.Server.Tests", "ReleaseVersionSourceContractTests.cs"));
        Assert.Contains("PaRuX.Launcher", versionTest, StringComparison.Ordinal);
        Assert.Contains("PaRuX.Launcher", File.ReadAllText(Path.Combine(root, "PaRuX.sln")), StringComparison.Ordinal);
    }

    private sealed class WindowsLauncherTheoryAttribute : TheoryAttribute
    {
        public WindowsLauncherTheoryAttribute()
        {
            if (!OperatingSystem.IsWindows())
                Skip = "Requires native Windows child exit-code propagation.";
        }
    }

    private static string RepoRoot()
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory != null && !File.Exists(Path.Combine(directory.FullName, "PaRuX.sln"))) directory = directory.Parent;
        Assert.NotNull(directory);
        return directory!.FullName;
    }
}
