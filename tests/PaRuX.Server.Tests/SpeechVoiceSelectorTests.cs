using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using PaRuX.Contracts;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class SpeechVoiceSelectorTests
{
    [Theory]
    [InlineData("Buongiorno! Oggi il cielo è sereno e la temperatura è di ventidue gradi.", "if_sara")]  // live regression
    [InlineData("The quick brown fox jumps over the lazy dog near the river bank.", "af_heart")]
    [InlineData("Hoy el día está muy bonito y gracias por todo.", "ef_dora")]
    [InlineData("Je vous remercie pour cette très belle journée.", "ff_siwis")]
    [InlineData("こんにちは、元気ですか", "jf_alpha")]
    [InlineData("你好，今天天气很好", "zf_xiaobei")]
    [InlineData("", "af_heart")]
    public void Unchosen_voice_follows_the_text_language(string text, string expected) =>
        Assert.Equal(expected, SpeechVoiceSelector.Resolve(null, text));

    [Fact]
    public void An_explicit_voice_is_always_respected() =>
        Assert.Equal("im_nicola", SpeechVoiceSelector.Resolve(" im_nicola ", "The weather is nice today"));

    [Fact]
    public void The_legacy_blend_is_bounded_and_each_term_is_a_preset()
    {
        Assert.Equal("af_heart,af_bella", SpeechVoiceSelector.ResolvePreset(
            "af_heart, af_bella", "hello", allowBlend: true));
        Assert.Throws<InvalidDataException>(() => SpeechVoiceSelector.ResolvePreset(
            "af_heart,af_bella", "hello", allowBlend: false));
        Assert.Throws<InvalidDataException>(() => SpeechVoiceSelector.ResolvePreset(
            "af_heart,,af_bella", "hello", allowBlend: true));
        Assert.Throws<InvalidDataException>(() => SpeechVoiceSelector.ResolvePreset(
            "af_heart,af_bella,af_jessica,af_nova,af_alloy", "hello", allowBlend: true));
    }

    [Theory]
    [InlineData("preset.pt")]
    [InlineData("presets/example")]
    [InlineData("af_heart,extra.pt")]
    [InlineData("nomè")]
    public async Task The_one_shot_route_rejects_non_preset_input_before_starting_a_worker(string voice)
    {
        using var speech = new SpeechService();
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => speech.SynthesizeAsync(
            new PaRuX.Contracts.SynthesizeRequest { Text = "hello", Voice = voice }, CancellationToken.None));
        Assert.Contains("voice preset name", error.Message);
    }
}

public sealed class SpeechPresetEndpointTests(ApiSecurityTests.PaRuXFactory factory)
    : IClassFixture<ApiSecurityTests.PaRuXFactory>
{
    [Theory]
    [InlineData("/api/v1/speech/synthesize")]
    [InlineData("/api/v2/speech/synthesize/stream")]
    public async Task Both_routes_reject_non_preset_input_before_starting_any_engine(string route)
    {
        using HttpClient client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-PaRuX-Token", factory.Services.GetRequiredService<ServerState>().Token);
        using HttpResponseMessage response = await client.PostAsJsonAsync(route,
            new SynthesizeRequest { Text = "hello", Voice = "example.pt" });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("voice preset name", await response.Content.ReadAsStringAsync());
    }
}
