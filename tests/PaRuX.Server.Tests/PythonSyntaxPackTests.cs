using PaRuX.Server.ContextGraph;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class PythonSyntaxPackTests
{
    [Fact]
    public void MissingRelativeAndUncFoldersCannotBeOpened()
    {
        Assert.Null(PythonSyntaxPack.TryOpenDirectory("relative", default));
        Assert.Null(PythonSyntaxPack.TryOpenDirectory(@"\\unused\python-syntax", default));
        Assert.Null(PythonSyntaxPack.TryOpenDirectory(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")), default));
    }

    [Fact]
    public void CancelledVerificationNeverInterpretsTheLocation()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        Assert.Throws<OperationCanceledException>(() => PythonSyntaxPack.TryOpenDirectory("relative", cancellation.Token));
        Assert.Throws<OperationCanceledException>(() => PythonSyntaxPack.TryOpenAppPack(cancellation.Token));
    }

    [Fact]
    public void UnknownMembersAreRefusedBeforeRuntimeOrWorkerInspection()
    {
        string directory = Directory.CreateTempSubdirectory("python-syntax-test-").FullName;
        try
        {
            foreach (string name in new[] { "LICENSE.txt", "python.exe", "python315._pth", "python315.dll",
                "python315.zip", "vcruntime140.dll", "worker.py", "foreign.dll" })
                File.WriteAllBytes(Path.Combine(directory, name), []);
            Assert.Null(PythonSyntaxPack.TryOpenDirectory(directory, default));
            File.Delete(Path.Combine(directory, "foreign.dll"));
            // Even the exact names cannot substitute for matching lengths and hashes.
            Assert.Null(PythonSyntaxPack.TryOpenDirectory(directory, default));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }
}
