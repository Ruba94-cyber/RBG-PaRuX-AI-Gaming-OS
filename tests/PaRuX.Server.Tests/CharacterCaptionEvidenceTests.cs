using PaRuX.Contracts;
using PaRuX.Server.CharacterStudio;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CharacterCaptionEvidenceTests
{
    [Theory]
    [InlineData(null, null)]
    [InlineData("prx_sample", null)]
    [InlineData("The image shows a red jacket.", "prx_sample, a red jacket")]
    public void Missing_or_empty_photo_evidence_is_never_an_automatic_caption(string? observation, string? expected)
    {
        var photo = new CharacterImage { Id = "photo-one", Source = CharacterImageSource.User, Label = "private.jpg" };
        var evidence = new Dictionary<string, string>(StringComparer.Ordinal)
        { ["different-photo"] = "blue wallpaper" };
        if (observation is not null) evidence[photo.Id] = observation;
        Assert.Equal(expected, CharacterCaptions.ReviewAutomatic("prx_sample", photo, evidence));
        Assert.Empty(photo.Caption);
        Assert.Equal("prx_sample, photo", CharacterCaptions.ForTraining("prx_sample", photo));
        Assert.Empty(photo.Caption);
    }

    [Fact]
    public void Generated_shot_labels_and_existing_manual_captions_keep_their_meanings()
    {
        var image = new CharacterImage { Source = CharacterImageSource.Generated, Label = "profile under warm light" };
        Assert.Equal("prx_sample, profile under warm light", CharacterCaptions.ReviewAutomatic("prx_sample", image, new Dictionary<string, string>()));
        image.Caption = "prx_sample, manually corrected";
        Assert.Equal(image.Caption, CharacterCaptions.ForTraining("prx_sample", image));
    }

    [Theory]
    [InlineData("caption")]
    [InlineData("digest")]
    [InlineData("filename")]
    [InlineData("origin")]
    public void A_caption_cannot_apply_to_a_changed_photo_or_overwrite_a_newer_caption(string fault)
    {
        CharacterImage NewPhoto() => new()
        {
            Id = "one", File = "one.png", Source = CharacterImageSource.User, SizeBytes = 33,
            Sha256 = new string('a', 64), Label = "unnamed", Caption = ""
        };
        var reviewed = NewPhoto();
        var current = NewPhoto();
        Assert.True(CharacterCaptions.MatchesReviewedInput(current, reviewed));
        switch (fault)
        {
            case "caption": current.Caption = "prx_test, new caption"; break;
            case "digest": current.Sha256 = new string('b', 64); break;
            case "filename": current.File = "new.png"; break;
            case "origin": current.Source = CharacterImageSource.Generated; break;
        }
        Assert.False(CharacterCaptions.MatchesReviewedInput(current, reviewed));
    }
}
