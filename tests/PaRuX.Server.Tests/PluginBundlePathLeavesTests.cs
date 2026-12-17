using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class PluginBundlePathLeavesTests
{
    [Theory]
    [InlineData("  Vendor.Reader  ", "vendor.reader")]
    [InlineData("tools_lab-reader2", "tools_lab-reader2")]
    [InlineData("LPT10.tools", "lpt10.tools")]
    public void Ordinary_ids_keep_their_existing_normalization(string raw, string expected) =>
        Assert.Equal(expected, PluginBundlePathLeaves.NormalizeId(raw, "plugin id"));

    [Theory]
    [InlineData("  1.2.3-beta.1+Build.4  ", "1.2.3-beta.1+Build.4")]
    [InlineData("2026.12", "2026.12")]
    [InlineData("Stable", "Stable")]
    [InlineData("1", "1")]
    public void Ordinary_versions_keep_their_existing_spelling(string raw, string expected) =>
        Assert.Equal(expected, PluginBundlePathLeaves.NormalizeVersion(raw));

    [Theory]
    [InlineData("...")]
    [InlineData("vendor.reader.")]
    [InlineData("NUL")]
    [InlineData("COM1.tools")]
    [InlineData("vendor/tools")]
    public void Nonordinary_ids_cannot_be_used_as_storage_leaves(string raw) =>
        Assert.Throws<InvalidDataException>(() => PluginBundlePathLeaves.NormalizeId(raw, "plugin id"));

    [Theory]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("1.2.3.")]
    [InlineData("AUX.1")]
    [InlineData("lpt1")]
    [InlineData("1/2")]
    public void Nonordinary_versions_cannot_be_used_as_storage_leaves(string raw) =>
        Assert.Throws<InvalidDataException>(() => PluginBundlePathLeaves.NormalizeVersion(raw));
}
