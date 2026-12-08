using System.Diagnostics;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class MediaModelChildEnvironmentTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void Child_has_no_inherited_hub_credentials_and_probes_or_strict_mode_use_cache_only(
        bool offline, bool statusProbe)
    {
        using IDisposable scope = ModelNetworkPolicy.OverrideForTests(offline);
        var info = new ProcessStartInfo();
        info.Environment["HF_TOKEN"] = "fixture-value";
        info.Environment["HUGGING_FACE_HUB_TOKEN"] = "fixture-value";
        info.Environment["HF_DEBUG"] = "1";
        info.Environment.Remove("HF_HUB_OFFLINE");
        info.Environment.Remove("TRANSFORMERS_OFFLINE");

        MediaModelChildEnvironment.Apply(info, statusProbe);

        Assert.False(info.Environment.ContainsKey("HF_TOKEN"));
        Assert.False(info.Environment.ContainsKey("HUGGING_FACE_HUB_TOKEN"));
        Assert.False(info.Environment.ContainsKey("HF_DEBUG"));
        Assert.Equal("1", info.Environment["HF_HUB_DISABLE_IMPLICIT_TOKEN"]);
        Assert.Equal("1", info.Environment["HF_HUB_DISABLE_TELEMETRY"]);
        Assert.Equal("1", info.Environment["DO_NOT_TRACK"]);
        Assert.Equal(offline || statusProbe, info.Environment.ContainsKey("HF_HUB_OFFLINE"));
        Assert.Equal(offline || statusProbe, info.Environment.ContainsKey("TRANSFORMERS_OFFLINE"));
    }

    [Fact]
    public void Child_privacy_does_not_override_an_existing_offline_setting()
    {
        using IDisposable scope = ModelNetworkPolicy.OverrideForTests(false);
        var info = new ProcessStartInfo();
        info.Environment["HF_HUB_OFFLINE"] = "1";

        MediaModelChildEnvironment.Apply(info);

        Assert.Equal("1", info.Environment["HF_HUB_OFFLINE"]);
    }
}
