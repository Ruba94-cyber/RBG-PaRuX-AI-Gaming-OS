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
            ("MAX", 1), ("READY", 2), ("ACTIVE", 3), ("existing", 4), ("SOURCE", 12), ("END", 15),
        }, rows.Select(x => (x.Name, x.LineNumber)));
    }
}
