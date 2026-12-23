using PaRuX.Server.ContextGraph;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class JavaScriptDestructuredRequireNavigationTests
{
    [Fact]
    public void Top_level_const_destructuring_appends_exact_literal_edges_without_suppressing_earlier_hints()
    {
        string[] lines =
        [
            "const { decode, 'encode-item': encode } = require(",
            "  './codec.cjs');",
            "const module = require(",
            "  './utility.js');",
            "require('./legacy.cjs');",
            "const { open } = require(",
            "  '../items/reader.mjs');"
        ];
        // Plain requires in AST source order, then the destructured ones appended.
        Assert.Equal(new[] { "./utility.js", "./legacy.cjs", "./codec.cjs", "../items/reader.mjs" },
            RepoIndexService.ExtractImportSpecs("src/main.cjs", lines));
        // require() is not module syntax in an .mjs file.
        Assert.Empty(RepoIndexService.ExtractImportSpecs("src/main.mjs", lines));
    }

    [Theory]
    [InlineData("const require = ownLoader;")]
    [InlineData("eval(source);")]
    [InlineData("const { key } = require(modulePath);")]
    [InlineData("with (source) { }")]
    [InlineData("const { [key]: alias } = require(\n'./computed.js');")]
    [InlineData("const { item = value } = require(\n'./default.js');")]
    [InlineData("const { ...all } = require(\n'./rest.js');")]
    [InlineData("const { outer: { inner } } = require(\n'./nested.js');")]
    [InlineData("function load() { const { key } = require(\n'./nested.js'); }")]
    public void Unknown_loader_or_unadmitted_pattern_cannot_establish_new_edges(string uncertainty)
    {
        string[] lines = ["const { read } = require(", " './read.cjs');", .. uncertainty.Split('\n')];
        Assert.Empty(RepoIndexService.ExtractImportSpecs("src/main.cjs", lines));
    }

    [Theory]
    [InlineData("'./wrong.ts'")]
    [InlineData("'package.js'")]
    [InlineData("'./escaped\\u002Ejs'")]
    [InlineData("modulePath")]
    public void Destructuring_never_broadens_exact_relative_module_admission(string argument)
    {
        string[] lines = ["const { read } = require(", argument + ");"];
        Assert.Empty(RepoIndexService.ExtractImportSpecs("src/main.cjs", lines));
    }
}
