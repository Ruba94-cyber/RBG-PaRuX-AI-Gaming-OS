using System.Text;
using System.Text.Json.Nodes;
using PaRuX.Server.Orchestration.Gaming.Providers.VirtualPad;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class GamePadProfileMappingReceiptTests : IDisposable
{
    private const string Device = "synthetic-controller";
    private const string Game = "synthetic-game";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "px-profile-fixture-" + Guid.NewGuid().ToString("N"));
    private readonly GamePadProfileStore _games;

    public GamePadProfileMappingReceiptTests()
    {
        var devices = new RawPadMappingStore(Path.Combine(_root, "devices"));
        _games = new GamePadProfileStore(Path.Combine(_root, "games"), devices);
        Assert.True(devices.Save(Device, Map(Xbox360Report.A), out _));
    }

    [Theory]
    [InlineData("repeat-version")]
    [InlineData("repeat-game")]
    [InlineData("repeat-device")]
    [InlineData("repeat-mapping")]
    [InlineData("repeat-axis")]
    [InlineData("case-alias")]
    [InlineData("escaped-alias")]
    [InlineData("exact-button")]
    [InlineData("numeric-button-alias")]
    [InlineData("numeric-minus-zero-alias")]
    public void Ambiguous_game_mapping_cannot_override_the_device_mapping_or_be_overwritten(string scenario)
    {
        string path = Save();
        string valid = File.ReadAllText(path);
        string ambiguous = scenario switch
        {
            "repeat-version" => valid.Insert(1, "\"Version\":0,"),
            "repeat-game" => valid.Insert(1, "\"GameHash\":\"other\","),
            "repeat-device" => valid.Insert(1, "\"DeviceHash\":\"other\","),
            "repeat-mapping" => valid.Insert(1, "\"Mapping\":{\"Buttons\":{\"0\":4096}},"),
            "repeat-axis" => Replace(valid, "\"LeftXAxis\":0", "\"LeftXAxis\":1,\"LeftXAxis\":0"),
            "case-alias" => Replace(valid, "\"LeftXAxis\":0", "\"leftXAxis\":1,\"LeftXAxis\":0"),
            "escaped-alias" => Replace(valid, "\"LeftXAxis\":0", "\"LeftXAx\\u0069s\":1,\"LeftXAxis\":0"),
            "exact-button" => Replace(valid, "\"Buttons\":{\"0\":8192}", "\"Buttons\":{\"0\":4096,\"0\":8192}"),
            "numeric-button-alias" => Replace(valid, "\"Buttons\":{\"0\":8192}", "\"Buttons\":{\"00\":4096,\"0\":8192}"),
            "numeric-minus-zero-alias" => Replace(valid, "\"Buttons\":{\"0\":8192}", "\"Buttons\":{\"-0\":4096,\"0\":8192}"),
            _ => throw new ArgumentOutOfRangeException(nameof(scenario))
        };
        File.WriteAllText(path, ambiguous);
        byte[] receipt = File.ReadAllBytes(path);

        Assert.Null(_games.Load(Game, Device, out string? loadError));
        Assert.NotNull(loadError);
        ResolvedPadMapping fallback = _games.Resolve(Device, Game);
        Assert.Equal(PadMappingSource.DeviceMapping, fallback.Source);
        Assert.Equal(loadError, fallback.Error);
        PadMapping retained = Assert.IsType<PadMapping>(fallback.Mapping);
        Assert.Equal(Xbox360Report.A, retained.Buttons[0]);
        Assert.Equal(Xbox360Report.A, GenericPadMapper.Map(new RawGamepadState([true], [0.0], -1), retained).Buttons);
        Assert.False(_games.Save(Game, Device, Map(Xbox360Report.B), out string? saveError));
        Assert.Equal(loadError, saveError);
        Assert.Equal(receipt, File.ReadAllBytes(path));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(path)!, "*.tmp"));
    }

    [Fact]
    public void Saving_before_any_read_does_not_replace_a_conflicting_snapshot()
    {
        string path = Save();
        string conflict = File.ReadAllText(path).Insert(1, "\"Version\":0,");
        File.WriteAllText(path, conflict);
        Assert.False(_games.Save(Game, Device, Map(Xbox360Report.A), out string? error));
        Assert.NotNull(error);
        Assert.Equal(conflict, File.ReadAllText(path));
    }

    [Fact]
    public void Unique_profile_can_be_written_read_and_restored_to_the_device_mapping()
    {
        string path = Save();
        Assert.Equal(PadMappingSource.GameProfile, _games.Resolve(Device, Game).Source);
        Assert.Equal(Xbox360Report.B, _games.Resolve(Device, Game).Mapping!.Buttons[0]);
        Assert.Equal(PadMappingSource.DeviceMapping, _games.Resolve(Device, null).Source);
        Assert.True(_games.Save(Game, Device, Map(Xbox360Report.A), out _));
        Assert.Equal(Xbox360Report.A, _games.Load(Game, Device, out _)!.Buttons[0]);
        Assert.True(File.Exists(path));
    }

    [Fact]
    public void Existing_BOM_and_unrelated_single_metadata_remain_readable()
    {
        string path = Save();
        JsonObject existing = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        existing["futureNote"] = "unused";
        File.WriteAllText(path, existing.ToJsonString(), Encoding.Unicode);
        Assert.Equal(Xbox360Report.B, _games.Load(Game, Device, out string? error)!.Buttons[0]);
        Assert.Null(error);
    }

    [Fact]
    public void No_profile_differs_from_an_invalid_existing_path()
    {
        Assert.Null(_games.Load(Game, Device, out string? missing));
        Assert.Null(missing);
        string path = Save();
        File.Delete(path);
        Directory.CreateDirectory(path);
        Assert.Null(_games.Load(Game, Device, out string? failure));
        Assert.NotNull(failure);
        Assert.False(_games.Save(Game, Device, Map(Xbox360Report.A), out _));
        Assert.True(Directory.Exists(path));
    }

    [Fact]
    public void Oversize_existing_profile_does_not_get_read_or_replaced()
    {
        string path = Save();
        string valid = File.ReadAllText(path);
        File.WriteAllText(path, valid + new string(' ', 16 * 1024));
        long length = new FileInfo(path).Length;
        Assert.Null(_games.Load(Game, Device, out string? error));
        Assert.NotNull(error);
        Assert.False(_games.Save(Game, Device, Map(Xbox360Report.A), out _));
        Assert.Equal(length, new FileInfo(path).Length);
    }

    private string Save()
    {
        Assert.True(_games.Save(Game, Device, Map(Xbox360Report.B), out _));
        return Assert.Single(Directory.GetFiles(Path.Combine(_root, "games"), "*.json"));
    }

    private static PadMapping Map(ushort value) => new() { LeftXAxis = 0, Buttons = new() { [0] = value } };

    private static string Replace(string value, string oldValue, string newValue)
    {
        Assert.Contains(oldValue, value);
        return value.Replace(oldValue, newValue, StringComparison.Ordinal);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
