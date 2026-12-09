using PaRuX.Server.ContextGraph;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class TypeScriptSyntaxPackTests
{
    [Fact]
    public void Missing_package_has_no_runtime_dependency()
    {
        using var root = new Sandbox();
        Assert.Null(TypeScriptSyntaxPack.TryOpenDirectory(Path.Combine(root.Path, "unpublished"), default));
    }

    [Fact]
    public void Incomplete_layout_or_unexpected_entry_is_not_a_package()
    {
        using var root = new Sandbox();
        Directory.CreateDirectory(root.Path + "/node_modules");
        File.WriteAllText(root.Path + "/worker.mjs", "not the project worker");
        Assert.Null(TypeScriptSyntaxPack.TryOpenDirectory(root.Path, default));

        Directory.CreateDirectory(root.Path + "/node_modules/typescript/lib");
        foreach (string file in new[] { "node.exe", "LICENSE", "node_modules/typescript/LICENSE.txt",
                     "node_modules/typescript/ThirdPartyNoticeText.txt", "node_modules/typescript/lib/typescript.js",
                     "extra.dll" })
            File.WriteAllText(root.Path + "/" + file, "");
        Assert.Null(TypeScriptSyntaxPack.TryOpenDirectory(root.Path, default));
    }

    [Fact]
    public void Cancellation_is_not_reported_as_missing_a_dependency()
    {
        using var root = new Sandbox();
        Assert.Throws<OperationCanceledException>(() =>
            TypeScriptSyntaxPack.TryOpenDirectory(root.Path, new CancellationToken(canceled: true)));
        Assert.Throws<OperationCanceledException>(() =>
            TypeScriptSyntaxPack.TryOpenAppPack(new CancellationToken(canceled: true)));
    }

    [Fact]
    public void Relative_or_remote_directories_are_not_admitted()
    {
        Assert.Null(TypeScriptSyntaxPack.TryOpenDirectory("typescript-syntax", default));
        Assert.Null(TypeScriptSyntaxPack.TryOpenDirectory("//host/share/tooling", default));
    }

    private sealed class Sandbox : IDisposable
    {
        private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("parux-ts-pack-test-");
        public string Path => _root.FullName;
        public void Dispose() => _root.Delete(recursive: true);
    }
}
