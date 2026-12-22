using PaRuX.Services;
using PaRuX.Server.Orchestration.Gaming.Providers.VirtualPad;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ConsoleRawPadMappingResolutionTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Invalid_saved_layout_never_uses_a_preset_or_generic_substitute(bool knownPreset)
    {
        WithStore((root, store) =>
        {
            const string id = "synthetic-pad-one";
            const string malformed = "{broken";
            var fallback = Resolve(store, id, knownPreset);
            Assert.NotNull(fallback.Mapping);
            Assert.StartsWith(knownPreset ? "built-in preset" : "generic fallback", fallback.Source);
            Assert.True(store.Save(id, Custom(), out _));
            string path = Assert.Single(Directory.GetFiles(root));
            File.WriteAllText(path, malformed);

            var result = Resolve(store, id, knownPreset);
            Assert.Null(result.Mapping);
            Assert.Equal("saved device mapping is unavailable", result.Source);
            Assert.Equal(malformed, File.ReadAllText(path));
            Assert.NotNull(Resolve(store, "synthetic-pad-sibling", knownPreset).Mapping);
        });
    }

    [Fact]
    public void Valid_custom_layout_takes_precedence_over_the_builtin_preset()
    {
        WithStore((unusedRoot, store) =>
        {
            const string id = "synthetic-pad-one";
            Assert.True(store.Save(id, Custom(), out _));
            var result = Resolve(store, id, true);
            Assert.Equal("saved device mapping", result.Source);
            Assert.Equal(Xbox360Report.Y, Assert.IsType<PadMapping>(result.Mapping).Buttons[0]);
        });
    }

    [Fact]
    public void Unavailable_local_store_does_not_open_a_different_mapping()
    {
        var result = ConsoleRawPadMappingResolution.Resolve("synthetic-pad-one", 0x18D1, 0x9400, 15, 6, 1,
            () => throw new UnauthorizedAccessException());
        Assert.Null(result.Mapping);
        Assert.Equal("saved device mapping is unavailable", result.Source);
    }

    [Fact]
    public void Playnite_launcher_resolves_exact_device_before_opening_and_keeps_sibling_scan()
    {
        const string relative = "src/PaRuX.App/Services/ConsoleRawPadNavigator.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        Assert.Contains("_resolveMapping = resolveMapping ?? DefaultResolve;", view);
        Assert.Contains("ConsoleRawPadMappingResolution.Resolve(device.Id, device.VendorId, device.ProductId,", view);
        string scan = view.Split("private void TryConnect(", StringSplitOptions.None)[1];
        int resolve = scan.IndexOf("(mapping, source) = _resolveMapping(pick);", StringComparison.Ordinal);
        int refuse = scan.IndexOf("if (mapping is null || mapping.Validate() is not null)", StringComparison.Ordinal);
        int sibling = scan.IndexOf("continue;", refuse, StringComparison.Ordinal);
        int open = scan.IndexOf("opened = _open(pick.Id);", StringComparison.Ordinal);
        Assert.True(resolve >= 0 && refuse > resolve && sibling > refuse && open > sibling);
    }

    private static (PadMapping? Mapping, string Source) Resolve(RawPadMappingStore store, string id, bool knownPreset) =>
        ConsoleRawPadMappingResolution.Resolve(id, knownPreset ? (ushort)0x18D1 : (ushort)0xF123,
            knownPreset ? (ushort)0x9400 : (ushort)0xF456, 15, 6, 1, () => store);

    private static PadMapping Custom() => new() { Buttons = new() { [0] = Xbox360Report.Y } };

    private static void WithStore(Action<string, RawPadMappingStore> use)
    {
        var root = Directory.CreateTempSubdirectory("parux-console-pad-profile-");
        try { use(root.FullName, new RawPadMappingStore(root.FullName)); }
        finally { root.Delete(recursive: true); }
    }
}
