using System;
using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class MediaGalleryMetadataFieldTests
{
    [Theory]
    [InlineData("""{"width":"unknown","height":720,"durationSeconds":3.5,"sizeBytes":8,"mediaType":"video/webm"}""")]
    [InlineData("""{"width":-1,"height":720,"durationSeconds":3.5,"sizeBytes":8,"mediaType":"video/webm"}""")]
    public void Invalid_width_does_not_hide_unrelated_media_metadata(string metadata)
    {
        var item = MediaGalleryItemMapper.FromArtifact(new ArtifactDto { ArtifactType = "video", Id = "art", Title = "Clip", Status = "final", CurrentVersionNumber = 1, CreatedUtc = DateTime.UnixEpoch, UpdatedUtc = DateTime.UnixEpoch },
            new ArtifactVersionDto { Id = "version", ArtifactId = "art", VersionNumber = 1, ContentRef = "", CreatedUtc = DateTime.UnixEpoch, MetadataJson = metadata });
        Assert.Null(item.Width);
        Assert.Equal(720, item.Height);
        Assert.Equal(3.5, item.DurationSeconds);
        Assert.Equal(8L, item.SizeBytes);
        Assert.Equal("video/webm", item.MediaType);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("1e400")]
    [InlineData("-4")]
    public void Invalid_duration_does_not_hide_size_or_media_type(string duration)
    {
        var item = MediaGalleryItemMapper.FromArtifact(new ArtifactDto { ArtifactType = "video", Id = "art", Title = "Clip", Status = "final", CurrentVersionNumber = 1, CreatedUtc = DateTime.UnixEpoch, UpdatedUtc = DateTime.UnixEpoch },
            new ArtifactVersionDto { Id = "version", ArtifactId = "art", VersionNumber = 1, ContentRef = "", CreatedUtc = DateTime.UnixEpoch, MetadataJson = $$"""{"durationSeconds":{{duration}},"sizeBytes":8,"mediaType":"video/webm"}""" });
        Assert.Null(item.DurationSeconds);
        Assert.Equal(8L, item.SizeBytes);
        Assert.Equal("video/webm", item.MediaType);
    }
}
