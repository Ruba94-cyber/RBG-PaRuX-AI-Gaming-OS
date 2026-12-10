using PaRuX.Contracts;
using PaRuX.Server;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class FirstModelSpeechAdviceTests
{
    [Theory]
    [InlineData(true, false, true)]
    [InlineData(false, false, true)]
    [InlineData(false, true, false)]
    [InlineData(true, true, true)]
    public void The_fixed_routes_remain_visible_without_claiming_local_assets_or_catalogue_alternatives(
        bool packages, bool store, bool editionAvailable)
    {
        var catalogue = new MediaCatalogue(1, [], [
            AdvertisedFamily(ModelCapabilityIds.AudioTranscribe, "alien-transcriber"),
            AdvertisedFamily(ModelCapabilityIds.AudioSpeak, "alien-voice")
        ]);
        FirstModelAdvice advice = FirstModelAdvisor.Advise(new FirstModelAdvisorContext
        {
            Catalog = Array.Empty<RecommendedModel>(), SpeechEngineInstalled = packages,
            IsStoreEdition = store, MediaCatalogue = catalogue
        });

        Verify(ModelCapabilityIds.AudioTranscribe, "engine:parakeet-stt", "Parakeet");
        Verify(ModelCapabilityIds.AudioSpeak, "engine:kokoro-tts", "Kokoro");

        void Verify(string capability, string route, string engine)
        {
            FirstModelCapabilityGroup standard = advice.CapabilityGroups.Single(
                g => g.CapabilityId == capability && g.ContentProfileId == ModelContentProfileIds.Standard);
            FirstModelTierAlternative alt = Assert.Single(standard.Alternatives);
            Assert.Equal(route, alt.CandidateId);
            Assert.Equal(editionAvailable, alt.IsAvailableInCurrentEdition);
            Assert.False(alt.IsInstalled);
            Assert.False(alt.HasMeasuredEvidence);
            Assert.Contains("does not verify", alt.Reason);
            Assert.Contains(engine, standard.EvidenceNote);
            Assert.DoesNotContain("Whisper", standard.EvidenceNote);
            Assert.Empty(standard.MediaCandidates);
            FirstModelCapabilityGroup other = advice.CapabilityGroups.Single(
                g => g.CapabilityId == capability && g.ContentProfileId == ModelContentProfileIds.Uncensored);
            Assert.Empty(other.Alternatives);
            Assert.Empty(other.MediaCandidates);
        }
    }

    [Theory]
    [InlineData("audio:audio.transcribe:engine:parakeet-stt", true, false)]
    [InlineData("audio:audio.speak:engine:kokoro-tts", false, true)]
    public void The_fixed_speech_card_opens_settings_instead_of_downloading_or_using_a_model(
        string id, bool italian, bool locate)
    {
        var entry = new DiscoverEntry(id, "fixture", "", "", DiscoverTask.Audio, true,
            0, "", "", 0, DiscoverFit.Unknown, null, false, true, false,
            BackendStatus: locate ? "store_requires_locate" : "ready");
        ModelDiscoverPolicy.CardState card = ModelDiscoverPolicy.DescribeCard(entry, null, false, null, italian);
        Assert.Equal("ConfigureSpeech", card.Primary.ToString());
        Assert.Equal(italian ? "Asset locali non verificati" : "Local assets not verified", card.Headline);
        Assert.False(card.IsProblem);
    }

    [Fact]
    public void An_installed_music_card_keeps_its_existing_route()
    {
        var music = new DiscoverEntry("audio:audio.music:engine:ace-step-1.5-turbo", "fixture", "", "",
            DiscoverTask.Audio, true, 0, "", "", 0, DiscoverFit.Unknown, null, false, true, false);
        Assert.Equal(ModelDiscoverPolicy.CardAction.Use,
            ModelDiscoverPolicy.DescribeCard(music, null, false, null, false).Primary);
    }

    private static MediaCatalogueFamily AdvertisedFamily(string capability, string id) =>
        new(id, id, capability, "supported", null, null, 0, 0, 0, [
            new MediaCatalogueVariant(id, id, ModelContentProfileIds.Standard, null, "fp32",
                "fixture/speech", "model.safetensors", "model.safetensors", 100, "exact_listing",
                "fixture", 4, true, false, "Synthetic catalogue, no loader.", [])
        ]);
}
