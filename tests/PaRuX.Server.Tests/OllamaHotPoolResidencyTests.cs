using System.Text;
using System.Text.Json;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class OllamaHotPoolResidencyTests
{
    private static HotModelPoolCatalog.Entry[] Routes() =>
        [new(Path.GetFullPath("fixture-a.gguf"), "fixture-a", 10, true),
         new(Path.GetFullPath("fixture-b.gguf"), "fixture-b", 10, true)];

    [Theory]
    [InlineData("loaded", true)]
    [InlineData("loading", false)]
    [InlineData("unloaded", false)]
    [InlineData("sleeping", false)]
    [InlineData("Loaded", false)]
    [InlineData("wrong-path", false)]
    [InlineData("wrong-alias", false)]
    [InlineData("missing-path", false)]
    [InlineData("duplicate-alias", false)]
    public async Task Only_explicit_loaded_status_intersected_with_the_exact_launch_alias_and_path_is_reported(
        string scenario, bool expected)
    {
        HotModelPoolCatalog.Entry[] routes = Routes();
        Dictionary<string, object?> row = new()
        {
            ["id"] = scenario == "wrong-alias" ? "other" : routes[0].Alias,
            ["path"] = scenario == "wrong-path" ? routes[1].ModelPath : routes[0].ModelPath,
            ["status"] = new { value = scenario is "loading" or "unloaded" or "sleeping" or "Loaded" ? scenario : "loaded" }
        };
        if (scenario == "missing-path") row.Remove("path");
        object[] data = scenario == "duplicate-alias"
            ? [row, new { id = "FIXTURE-A", path = routes[0].ModelPath, status = new { value = "loaded" } }]
            : [row, new { id = routes[1].Alias, path = routes[1].ModelPath, status = new { value = "loading" } }];
        using var stream = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(new { data }));
        var loaded = await OllamaOwnedHotPoolResidency.ReadLoadedRowsAsync(stream, routes, CancellationToken.None);
        if (expected) Assert.Same(routes[0], Assert.Single(loaded));
        else Assert.Empty(loaded);
    }

    [Theory]
    [InlineData("stable", 1, 1)]
    [InlineData("foreign", 0, 0)]
    [InlineData("unknown-catalog", 0, 0)]
    [InlineData("launch-replaced", 1, 0)]
    [InlineData("port-replaced", 1, 0)]
    [InlineData("catalog-replaced", 1, 0)]
    [InlineData("owner-replaced", 1, 0)]
    public async Task A_router_read_is_bracketed_by_the_same_owned_launch_and_current_catalog(
        string scenario, int readCount, int outputCount)
    {
        object exact = new(), current = exact;
        int port = 6189, reads = 0;
        bool owned = scenario != "foreign";
        HotModelPoolCatalog.Entry[] planned = Routes();
        HotModelPoolCatalog.Entry[] catalog = scenario == "unknown-catalog" ? [] : Routes();
        var loaded = await OllamaOwnedHotPoolResidency.ReadObservedAsync(exact, planned, () => current,
            () => port, () => catalog, (_, _) => owned, (binding, onPort, selected, _) =>
            {
                Assert.Same(exact, binding);
                Assert.Equal(6189, onPort);
                Assert.Same(planned, selected);
                reads++;
                if (scenario == "launch-replaced") current = new();
                if (scenario == "port-replaced") port = 6190;
                if (scenario == "catalog-replaced") catalog[1] = catalog[1] with { Alias = "replacement" };
                if (scenario == "owner-replaced") owned = false;
                return Task.FromResult<IReadOnlyList<HotModelPoolCatalog.Entry>>(planned[..1]);
            }, CancellationToken.None);

        Assert.Equal(readCount, reads);
        Assert.Equal(outputCount, loaded.Count);
    }

    [Fact]
    public async Task Duplicate_and_oversized_router_json_are_not_residency_evidence()
    {
        const string duplicate = """{"data":[],"data":[]}""";
        using var invalid = new MemoryStream(Encoding.UTF8.GetBytes(duplicate));
        Assert.Empty(await OllamaOwnedHotPoolResidency.ReadLoadedRowsAsync(invalid, Routes(), CancellationToken.None));

        using var large = new MemoryStream(Encoding.UTF8.GetBytes("{\"data\":[],\"padding\":\""
            + new string('x', OllamaOwnedTextResidency.MaximumPropsBytes) + "\"}"));
        Assert.Empty(await OllamaOwnedHotPoolResidency.ReadLoadedRowsAsync(large, Routes(), CancellationToken.None));
    }
}
