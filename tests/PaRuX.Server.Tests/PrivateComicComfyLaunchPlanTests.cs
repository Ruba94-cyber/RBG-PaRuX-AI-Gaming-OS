using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class PrivateComicComfyLaunchPlanTests : IDisposable
{
    private readonly DirectoryInfo _test = Directory.CreateTempSubdirectory("private-comfy-plan-");
    private static readonly string[] Flags =
    [
        "--listen", "--port", "--base-directory", "--input-directory", "--output-directory",
        "--temp-directory", "--user-directory", "--disable-auto-launch", "--preview-method",
        "--disable-metadata", "--disable-all-custom-nodes", "--disable-api-nodes", "--disable-assets"
    ];

    private (string Runtime, string Attempt, string Ordinary) Setup()
    {
        var runtime = _test.CreateSubdirectory("verified-release");
        var attempt = _test.CreateSubdirectory("attempt-01");
        var ordinary = _test.CreateSubdirectory("ordinary");
        File.WriteAllText(Path.Combine(runtime.CreateSubdirectory("ComfyUI").FullName, "main.py"), "inert fixture");
        File.WriteAllText(Path.Combine(runtime.CreateSubdirectory("python_embeded").FullName, "python.exe"), "inert fixture");
        return (runtime.FullName, attempt.FullName, ordinary.FullName);
    }

    private static ComfyCapabilities Capabilities() => ComfyHelpParser.Parse(string.Join('\n', Flags));

    [Fact]
    public void An_exact_prepared_vector_keeps_all_mutable_directories_private_and_does_not_create_them()
    {
        var (runtime, attempt, ordinary) = Setup();
        var actual = PrivateComicComfyLaunchPlanner.Plan(runtime, attempt, ordinary, 51882, Capabilities());
        Assert.NotNull(actual);
        Assert.Equal(Path.Combine(runtime, "python_embeded", "python.exe"), actual.PythonPath);
        Assert.Equal(attempt, actual.WorkingDirectory);
        Assert.Equal(Path.Combine(attempt, "input"), actual.PrivateInput);
        Assert.Equal(Path.Combine(attempt, "output"), actual.PrivateOutput);
        Assert.Equal(Path.Combine(attempt, "temp"), actual.PrivateTemp);
        Assert.Equal(Path.Combine(attempt, "user"), actual.PrivateUser);
        Assert.Equal(new[]
        {
            "-E", "-s", "-B", Path.Combine(runtime, "ComfyUI", "main.py"), "--listen", "127.0.0.1",
            "--port", "51882", "--base-directory", attempt, "--input-directory", actual.PrivateInput,
            "--output-directory", actual.PrivateOutput, "--temp-directory", actual.PrivateTemp, "--user-directory", actual.PrivateUser,
            "--disable-auto-launch", "--preview-method", "none", "--disable-metadata", "--disable-all-custom-nodes",
            "--disable-api-nodes", "--disable-assets"
        }, actual.Arguments);
        Assert.Empty(Directory.EnumerateFileSystemEntries(attempt));
    }

    [Theory]
    [InlineData("--base-directory")]
    [InlineData("--input-directory")]
    [InlineData("--output-directory")]
    [InlineData("--temp-directory")]
    [InlineData("--user-directory")]
    [InlineData("--disable-metadata")]
    [InlineData("--disable-all-custom-nodes")]
    [InlineData("--disable-api-nodes")]
    [InlineData("--disable-assets")]
    public void An_older_or_unobserved_runtime_has_no_less_private_fallback(string omitted)
    {
        var (runtime, attempt, ordinary) = Setup();
        var shortened = ComfyHelpParser.Parse(string.Join('\n', Flags.Where(flag => flag != omitted)));
        Assert.Null(PrivateComicComfyLaunchPlanner.Plan(runtime, attempt, ordinary, 51882, shortened));
        Assert.Null(PrivateComicComfyLaunchPlanner.Plan(runtime, attempt, ordinary, 51882, ComfyCapabilities.None));
    }

    [Theory]
    [InlineData("ordinary-attempt")]
    [InlineData("ordinary-runtime")]
    [InlineData("nested-ordinary")]
    [InlineData("relative-attempt")]
    [InlineData("missing-script")]
    [InlineData("runtime-config")]
    [InlineData("used-attempt")]
    [InlineData("shared-port")]
    [InlineData("invalid-port")]
    public void A_nonisolated_layout_or_ineligible_bind_argument_is_refused(string defect)
    {
        var (runtime, attempt, ordinary) = Setup();
        int port = 51882;
        if (defect == "ordinary-attempt") ordinary = attempt;
        if (defect == "ordinary-runtime") ordinary = runtime;
        if (defect == "nested-ordinary") attempt = Directory.CreateDirectory(Path.Combine(ordinary, "nested")).FullName;
        if (defect == "relative-attempt") attempt = "relative";
        if (defect == "missing-script") File.Delete(Path.Combine(runtime, "ComfyUI", "main.py"));
        if (defect == "runtime-config") File.WriteAllText(Path.Combine(runtime, "ComfyUI", "extra_model_paths.yaml"), "fixture");
        if (defect == "used-attempt") File.WriteAllText(Path.Combine(attempt, "old-artifact"), "fixture");
        if (defect == "shared-port") port = 8188;
        if (defect == "invalid-port") port = 65536;
        Assert.Null(PrivateComicComfyLaunchPlanner.Plan(runtime, attempt, ordinary, port, Capabilities()));
    }

    [Fact]
    public void The_windows_entry_point_never_returns_an_execution_plan_on_this_non_windows_host()
    {
        var (runtime, attempt, ordinary) = Setup();
        if (!OperatingSystem.IsWindows())
            Assert.Null(PrivateComicComfyLaunchPlanner.ForWindows(runtime, attempt, ordinary, 51882, Capabilities()));
    }

    public void Dispose() => _test.Delete(recursive: true);
}
