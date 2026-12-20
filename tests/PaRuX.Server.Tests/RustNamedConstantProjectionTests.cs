using PaRuX.Server.ContextGraph;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class RustNamedConstantProjectionTests
{
    [Fact]
    public void Rust_const_and_static_items_have_exact_physical_lines()
    {
        var rows = RepoIndexService.ExtractSymbols("fixture.rs",
        [
            "pub(crate) const MAX: usize = 2;",
            "pub static READY: &str = \"ready\";",
            "static mut ACTIVE: bool = false;",
            "pub const fn existing() -> usize { MAX }",
            "const _: () = ();",
            "const { 1 }",
            "const r#enum: usize = 2;",
            "static WRONG::kind;",
            "/* example",
            "static FAKE: usize = 1;",
            "*/",
            "const SOURCE: &str = r#\"",
            "static INSIDE: usize = 1;",
            "\"#;",
            "const END: usize = MAX;"
        ]);
        Assert.Equal(new[]
        {
            ("MAX", 1), ("READY", 2), ("ACTIVE", 3), ("existing", 4), ("enum", 7), ("SOURCE", 12), ("END", 15),
        }, rows.Select(x => (x.Name, x.LineNumber)));
    }

    [Fact]
    public void Rust_raw_names_do_not_become_a_shared_prefix_or_lose_their_source_spelling()
    {
        var rows = RepoIndexService.ExtractSymbols("fixture.rs",
        [
            "pub fn r#match() {}",
            "struct r#type;",
            "static mut r#loop: bool = false;",
            "const r#enum: usize = 2;",
            "type r#async = u32;",
            "fn r#self() {}",
            "fn r#_() {}",
            "struct r##type;",
            "fn r() {}",
        ]);
        Assert.Equal(new[]
        {
            ("match", 1), ("type", 2), ("loop", 3), ("enum", 4), ("async", 5), ("r", 9),
        }, rows.Select(x => (x.Name, x.LineNumber)));
        Assert.Equal("pub fn r#match() {}", rows[0].Signature);
    }
}
