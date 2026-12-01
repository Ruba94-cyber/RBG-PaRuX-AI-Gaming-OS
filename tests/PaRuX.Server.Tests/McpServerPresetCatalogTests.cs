using System.Text.RegularExpressions;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

/// <summary>Public behaviour of the built-in MCP server presets: unique ids, complete fields, placeholder shape and no credentials.</summary>
public sealed class McpServerPresetCatalogTests
{
    private static readonly Regex Placeholder = new(@"<[^<>]+>", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));

    // Words that only appear in a credential, never in a launch line for a reference server.
    private static readonly string[] SecretMarkers = { "token", "apikey", "api-key", "api_key", "password", "passwd", "secret", "bearer", "authorization", "credential" };

    [Fact]
    public void Catalog_is_not_empty()
    {
        Assert.NotEmpty(McpServerPresetCatalog.All);
    }

    [Fact]
    public void Preset_names_are_unique_and_usable_as_server_names()
    {
        var names = McpServerPresetCatalog.All.Select(p => p.Name).ToList();
        Assert.Equal(names.Count, names.Distinct(StringComparer.Ordinal).Count());
        foreach (string name in names)
            Assert.Matches("^[a-z0-9][a-z0-9-]*$", name);
    }

    [Fact]
    public void Every_preset_has_all_fields_filled_in()
    {
        foreach (McpServerPreset preset in McpServerPresetCatalog.All)
        {
            Assert.False(string.IsNullOrWhiteSpace(preset.DisplayName), preset.Name);
            Assert.False(string.IsNullOrWhiteSpace(preset.Name), preset.DisplayName);
            Assert.False(string.IsNullOrWhiteSpace(preset.Command), preset.Name);
            Assert.False(string.IsNullOrWhiteSpace(preset.Args), preset.Name);
            Assert.Equal(preset.Name, preset.Name.Trim());
            Assert.Equal(preset.Args, preset.Args.Trim());
        }
    }

    [Fact]
    public void Presets_launch_the_published_reference_packages_through_npx()
    {
        foreach (McpServerPreset preset in McpServerPresetCatalog.All)
        {
            Assert.Equal("npx", preset.Command);
            Assert.StartsWith("-y @modelcontextprotocol/server-", preset.Args, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Placeholders_are_well_formed_and_only_mark_values_the_user_must_supply()
    {
        foreach (McpServerPreset preset in McpServerPresetCatalog.All)
        {
            int opens = preset.Args.Count(c => c == '<');
            int closes = preset.Args.Count(c => c == '>');
            Assert.Equal(opens, closes);
            Assert.Equal(opens, Placeholder.Matches(preset.Args).Count);
        }
    }

    [Fact]
    public void No_preset_contains_a_secret_or_an_inline_credential()
    {
        foreach (McpServerPreset preset in McpServerPresetCatalog.All)
        {
            string text = (preset.DisplayName + " " + preset.Args).ToLowerInvariant();
            foreach (string marker in SecretMarkers)
                Assert.DoesNotContain(marker, text);
            Assert.DoesNotContain("://", preset.Args);   // no URL that could embed user:password@host
            Assert.DoesNotContain("=", preset.Args);     // launch flags are bare words; no key=value credentials
        }
    }
}
