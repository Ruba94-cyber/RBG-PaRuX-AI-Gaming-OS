using PaRuX.Server.ContextGraph;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class TypeScriptSyntaxProcessTests
{
    [Fact]
    public void Process_arguments_never_expand_a_shell_environment_or_workspace()
    {
        string basePath = Path.GetFullPath("test fixture directory");
        string runtime = Path.Combine(basePath, "node.exe");
        string worker = Path.Combine(basePath, "runtime folder", "worker.mjs");
        string systemDirectory = Path.Combine(basePath, "system folder");
        var settings = TypeScriptSyntaxProcess.CreateStartInfo(runtime, worker, systemDirectory);

        Assert.Equal(runtime, settings.FileName);
        Assert.Equal(systemDirectory, settings.WorkingDirectory);
        Assert.False(settings.UseShellExecute);
        Assert.True(settings.CreateNoWindow);
        Assert.True(settings.RedirectStandardInput && settings.RedirectStandardOutput && settings.RedirectStandardError);
        Assert.Empty(settings.StandardInputEncoding!.GetPreamble());
        Assert.Empty(settings.Environment);
        Assert.Equal(new[]
        {
            "--permission", "--no-addons", "--no-global-search-paths", "--max-old-space-size=256",
            "--allow-fs-read=" + worker,
            "--allow-fs-read=" + Path.Combine(Path.GetDirectoryName(worker)!,
                "node_modules", "typescript", "lib", "typescript.js"),
            worker
        }, settings.ArgumentList.ToArray());
    }

}
