using PaRuX.Server.ChatCode;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ChatCodeAppContainerBoundaryTests
{
    [NonWindowsAppContainerFact]
    public async Task Unsupported_host_refuses_before_creating_a_worker_or_run_folder()
    {
        string missing = Path.Combine(Path.GetTempPath(), "parux-no-native-" + Guid.NewGuid().ToString("N"));
        var launch = new ChatCodeLaunch("unavailable-interpreter", [], missing, missing, [],
            new Dictionary<string, string>(), new ChatCodeLimits());

        var result = await new AppContainerChatCodeLauncher().RunAsync(launch, default);

        Assert.Contains("Windows AppContainer", result.LaunchError);
        Assert.Null(result.ExitCode);
        Assert.Empty(result.Output);
        Assert.False(Directory.Exists(missing));
    }
}

internal sealed class NonWindowsAppContainerFactAttribute : FactAttribute
{
    public NonWindowsAppContainerFactAttribute()
    {
        if (OperatingSystem.IsWindows())
            Skip = "Non-Windows refusal fixture; native AppContainer execution must be tested separately.";
    }
}
