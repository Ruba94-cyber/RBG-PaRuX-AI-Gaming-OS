using PaRuX.Server.ContextGraph;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class PythonRelativeImportResolutionTests
{
    private static readonly string Root = Path.GetTempPath();

    private static IReadOnlyList<string> Resolve(string source, string spec, params string[] paths) =>
        RepoIndexService.ResolveImportSpecs(Root, source, [spec],
            paths.ToHashSet(StringComparer.OrdinalIgnoreCase));

    [Fact]
    public void Where_a_python_package_is_the_unique_target_do_not_choose_a_different_language()
    {
        Assert.Equal(["pkg/helper/__init__.py"],
            Resolve("pkg/consumer.py", ".helper", "pkg/helper.ts", "pkg/helper/__init__.py"));
        Assert.Empty(Resolve("pkg/consumer.py", ".helper", "pkg/helper.js", "pkg/helper/index.ts"));
    }

    [Fact]
    public void A_python_module_and_package_at_the_same_stem_are_not_guessed()
    {
        Assert.Empty(Resolve("pkg/consumer.py", ".helper", "pkg/helper.py", "pkg/helper/__init__.py"));
        Assert.Equal(["pkg/helper.py"], Resolve("pkg/consumer.py", ".helper", "pkg/helper.py"));
    }

    [Fact]
    public void Package_ascent_stops_at_the_indexed_root_without_clamping_the_target()
    {
        Assert.Equal(["pkg/helper.py"],
            Resolve("pkg/level/consumer.py", "..helper", "pkg/helper.py"));
        Assert.Equal(["helper.py"],
            Resolve("pkg/level/consumer.py", "...helper", "helper.py"));
        Assert.Empty(Resolve("pkg/level/consumer.py", "....helper", "helper.py"));
        Assert.Empty(Resolve("consumer.py", "..helper", "helper.py"));
    }

    [Theory]
    [InlineData(".helper..other")]
    [InlineData(".helper.")]
    [InlineData(".7name")]
    [InlineData(".nested/entry")]
    public void Malformed_relative_module_names_are_not_coerced_to_files(string malformed) =>
        Assert.Empty(Resolve("pkg/consumer.py", malformed, "pkg/7name.py", "pkg/helper/other.py",
            "pkg/helper.py", "pkg/nested/entry.py"));

    [Fact]
    public void Importing_from_the_package_only_uses_its_initializer()
    {
        Assert.Equal(["pkg/__init__.py"], Resolve("pkg/consumer.py", ".", "pkg.py", "pkg/__init__.py"));
        Assert.Equal(["__init__.py"], Resolve("consumer.py", ".", "__init__.py"));
    }
}
