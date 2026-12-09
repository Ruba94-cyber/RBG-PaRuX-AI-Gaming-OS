using System.Net;
using System.Text.RegularExpressions;
using Xunit.Abstractions;
using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using PaRuX.Contracts;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class SpeechVoiceSelectorTests(ITestOutputHelper output)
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

    private static readonly (string Voice, string[] Words)[] PreviousMarkers =
    {
        ("if_sara", new[] { "il", "lo", "gli", "della", "delle", "che", "non", "sono", "è", "per", "una", "questo", "oggi", "ciao", "grazie", "anche", "molto", "come", "perché", "nel", "alla", "sei", "hai", "di", "e" }),
        ("ef_dora", new[] { "el", "los", "las", "que", "del", "una", "por", "para", "está", "es", "hoy", "gracias", "muy", "pero", "como", "sí", "y" }),
        ("ff_siwis", new[] { "le", "les", "des", "est", "une", "que", "pour", "pas", "avec", "je", "vous", "nous", "aujourd", "merci", "très", "dans", "et" }),
        ("pf_dora", new[] { "o", "os", "as", "que", "não", "uma", "para", "está", "hoje", "obrigado", "muito", "você", "com", "do", "da", "e" }),
        (SpeechVoiceSelector.EnglishVoice, new[] { "the", "and", "is", "are", "you", "this", "that", "with", "for", "not", "have", "today", "thanks", "what", "of", "to" })
    };

    [Fact]
    public void Voice_marker_fast_path_preserves_legacy_choices_and_tie_order()
    {
        string[] phrases = PreviousMarkers.SelectMany(language => language.Words)
            .Concat(["unknown", "İ", "élève", "ß", "Ż", "Γ", "Ж", "Ｍ", "bell’ora"]).ToArray();
        var rng = new Random(11027);
        for (int line = 0; line < 2000; line++)
        {
            string phrase = string.Join(line % 2 == 0 ? " " : " — ", Enumerable.Range(0, line % 23)
                .Select(i => i % 3 == 0 ? phrases[rng.Next(phrases.Length)].ToUpperInvariant() : phrases[rng.Next(phrases.Length)]));
            Assert.Equal(PreviousVoice(phrase), SpeechVoiceSelector.ForText(phrase));
        }
    }

    [BenchmarkOptInFact("PARUX_BENCH_VOICE_MARKERS")]
    public void Report_voice_marker_allocations_on_the_same_synthetic_phrases()
    {
        string[] batch =
        [
            "Oggi il cielo è sereno e la temperatura è di ventidue gradi.",
            "Hoy el día está muy bonito y gracias por todo.",
            "JE VOUS REMERCIE POUR CETTE TRÈS BELLE JOURNÉE.",
            "Obrigado, hoje você está com muito trabalho e uma pausa.",
            "The local preview is open and you have the exact file.",
            "Mixed: Hello, oggi il, merci, hoje, that."
        ];
        foreach (string sentence in batch)
            Assert.Equal(PreviousVoice(sentence), SpeechVoiceSelector.ForText(sentence));

        const int repeats = 1200;
        long before = Observe(PreviousVoice, batch, repeats);
        long after = Observe(SpeechVoiceSelector.ForText, batch, repeats);
        output.WriteLine($"VOICE_MARKERS calls={batch.Length * repeats} previousBytes={before} currentBytes={after}");

        static long Observe(Func<string, string> choose, string[] phrases, int repeats)
        {
            long start = GC.GetAllocatedBytesForCurrentThread();
            int indices = 0;
            for (int i = 0; i < repeats; i++)
                foreach (string phrase in phrases) indices += choose(phrase).Length;
            long allocated = GC.GetAllocatedBytesForCurrentThread() - start;
            if (indices <= 0) throw new InvalidDataException("A benchmark produced no chosen voice.");
            return allocated;
        }
    }

    private static readonly Regex PreviousWord = new(@"\p{L}+", RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static string PreviousVoice(string phrase)
    {
        var words = PreviousWord.Matches(phrase.ToLowerInvariant()).Select(match => match.Value).ToList();
        if (words.Count == 0) return SpeechVoiceSelector.EnglishVoice;
        string best = SpeechVoiceSelector.EnglishVoice;
        int top = 0;
        foreach (var group in PreviousMarkers)
        {
            var known = new HashSet<string>(group.Words, StringComparer.Ordinal);
            int count = words.Count(known.Contains);
            if (count > top) { top = count; best = group.Voice; }
        }
        return best;
    }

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
