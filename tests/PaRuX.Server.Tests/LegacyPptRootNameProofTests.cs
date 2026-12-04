using System.IO.Compression;
using PaRuX.Server.Knowledge;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class LegacyPptRootNameProofTests
{
    [Theory]
    [InlineData("Quarterly Review (copy).PPT", false)]
    [InlineData("Sales v1.2 (revision 3).pPt", true)]
    [InlineData("Roadmap final.PpT", false)]
    public void Ordinary_ascii_root_names_preserve_exact_archive_member_and_slide_ordinals(string name, bool deflated)
    {
        byte[] deck = LegacyPptCfbStreamProofTests.MixedAuthoredContainer();
        byte[] file = deflated ? LegacyPptDeflatedZipTextProofTests.OrdinaryDeflatedZip(name, deck)
            : LegacyPptStoredZipMemberProofTests.WriteZip(name, deck);
        using (var ordinary = new ZipArchive(new MemoryStream(file), ZipArchiveMode.Read))
            Assert.Equal(name, Assert.Single(ordinary.Entries).FullName);
        using (var probe = new MemoryStream(file))
            Assert.Equal(deflated, LegacyPptStoredZipMemberProof.HasDeflatedRootMemberHeaders(probe, file.Length, default));

        Assert.Equal(LegacyPptRevisionStatus.Proven, LegacyPptStoredZipTextProof.Read(file, 3, 9, out var result));
        Assert.NotNull(result);
        Assert.Equal(name, result.MemberName); // No case-folding or punctuation rewrite in a source coordinate.
        Assert.Collection(result.Slides,
            first => Assert.Equal(new LegacyPptVisibleSlideText(1, 0x100, "first"), first),
            last => Assert.Equal(new LegacyPptVisibleSlideText(3, 0x102, "last"), last));
    }

    [Theory]
    [InlineData("quarterly.ppt", false, false, false)]
    [InlineData("quarterly.ppt", true, true, false)]
    [InlineData("Quarterly.PPT", false, true, true)]
    [InlineData("Quarterly v1.2 (copy).ppt", true, true, true)]
    public void Headers_select_only_features_not_supported_by_that_privacy_safe_epoch(
        string name, bool deflated, bool shouldRefreshV9, bool shouldRefreshV10)
    {
        byte[] deck = LegacyPptCfbStreamProofTests.MixedAuthoredContainer();
        byte[] file = deflated ? LegacyPptDeflatedZipTextProofTests.OrdinaryDeflatedZip(name, deck)
            : LegacyPptStoredZipMemberProofTests.WriteZip(name, deck);
        using var measured = new MeteredHeaderInput(file);
        var headers = LegacyPptStoredZipMemberProof.ReadRootMemberHeaders(measured, file.Length, default);
        Assert.True(headers.HasValue);
        Assert.Equal(deflated, headers.Value.Deflated);
        Assert.Equal(shouldRefreshV9, headers.Value.IsAdditiveCandidate(LegacyPptZipProjectionEpoch.StoredAscii));
        Assert.Equal(shouldRefreshV10, headers.Value.IsAdditiveCandidate(LegacyPptZipProjectionEpoch.DeflatedAscii));
        Assert.False(headers.Value.IsAdditiveCandidate(LegacyPptZipProjectionEpoch.ExpandedAscii));
        Assert.InRange(measured.BytesRead, 1, 338);
    }

    private sealed class MeteredHeaderInput(byte[] file) : MemoryStream(file)
    {
        internal int BytesRead { get; private set; }
        public override int Read(Span<byte> destination)
        {
            int result = base.Read(destination);
            BytesRead += result;
            return result;
        }
    }

    [Theory]
    [InlineData("Slides/Quarterly v1.2 (copy).PPT")]
    [InlineData("Quarterly! (agenda).PPT")]
    [InlineData("Quarterly v1.2 (copy).PPTX")]
    [InlineData("Quarterly v1.2 (copy) .PPT")]
    public void Unadmitted_name_variations_never_publish_slide_text(string name)
    {
        byte[] file = LegacyPptDeflatedZipTextProofTests.OrdinaryDeflatedZip(name,
            LegacyPptCfbStreamProofTests.MixedAuthoredContainer());
        using var probe = new MemoryStream(file);
        Assert.False(LegacyPptStoredZipMemberProof.HasDeflatedRootMemberHeaders(probe, file.Length, default));
        Assert.Equal(LegacyPptRevisionStatus.Unsupported, LegacyPptStoredZipTextProof.Read(file, 3, 9, out var result));
        Assert.Null(result);
    }
}
