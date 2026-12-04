using PaRuX.Server.Knowledge;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class LegacyPptStoredZipTextProofTests
{
    [Fact]
    public void Whole_STORED_ZIP_to_CFB_to_current_visible_text_proof_keeps_authored_text()
    {
        var fixture = LegacyPptCfbStreamProofTests.AuthoredContainer();
        byte[] zip = LegacyPptStoredZipMemberProofTests.WriteZip("training.ppt", fixture.Container);
        Assert.Equal(LegacyPptRevisionStatus.Proven,
            LegacyPptStoredZipTextProof.Read(zip, 1, fixture.Text.Length, out var aggregate));
        Assert.NotNull(aggregate);
        Assert.Equal("training.ppt", aggregate.MemberName);
        Assert.Equal(new LegacyPptVisibleSlideText(1, 0x100, fixture.Text), Assert.Single(aggregate.Slides));

        Assert.Equal(LegacyPptRevisionStatus.LimitReached,
            LegacyPptStoredZipTextProof.Read(zip, 1, fixture.Text.Length - 1, out aggregate));
        Assert.Null(aggregate);
        Assert.Throws<OperationCanceledException>(() => LegacyPptStoredZipTextProof.Read(zip, 1, fixture.Text.Length,
            out aggregate, new CancellationToken(canceled: true)));
        Assert.Null(aggregate);
    }

    [Fact]
    public void Exact_STORED_bytes_do_not_publish_hidden_or_non_CFB_content()
    {
        var hidden = LegacyPptCfbStreamProofTests.AuthoredContainer(hidden: true);
        byte[] zip = LegacyPptStoredZipMemberProofTests.WriteZip("training.ppt", hidden.Container);
        Assert.Equal(LegacyPptRevisionStatus.Unsupported,
            LegacyPptStoredZipTextProof.Read(zip, 1, 512, out var aggregate));
        Assert.Null(aggregate);

        byte[] unrelated = LegacyPptStoredZipMemberProofTests.WriteZip("training.ppt", "ordinary inert non-CFB bytes"u8.ToArray());
        Assert.Equal(LegacyPptRevisionStatus.Invalid,
            LegacyPptStoredZipTextProof.Read(unrelated, 1, 512, out aggregate));
        Assert.Null(aggregate);
    }

    [Fact]
    public void Mixed_current_slides_publish_only_visible_authored_text_in_slide_list_order()
    {
        byte[] zip = LegacyPptStoredZipMemberProofTests.WriteZip("training.ppt", LegacyPptCfbStreamProofTests.MixedAuthoredContainer());
        Assert.Equal(LegacyPptRevisionStatus.Proven, LegacyPptStoredZipTextProof.Read(zip, 3, 9, out var aggregate));
        Assert.NotNull(aggregate);
        Assert.Collection(aggregate.Slides,
            first => Assert.Equal(new LegacyPptVisibleSlideText(1, 0x100, "first"), first),
            last => Assert.Equal(new LegacyPptVisibleSlideText(3, 0x102, "last"), last));
        Assert.Equal(LegacyPptRevisionStatus.LimitReached, LegacyPptStoredZipTextProof.Read(zip, 3, 8, out aggregate));
        Assert.Null(aggregate);
        Assert.Equal(LegacyPptRevisionStatus.LimitReached, LegacyPptStoredZipTextProof.Read(zip, 2, 9, out aggregate));
        Assert.Null(aggregate);
    }

    [Fact]
    public void Unicode_and_single_byte_outline_copies_never_become_visible_text_or_change_citations()
    {
        byte[] zip = LegacyPptStoredZipMemberProofTests.WriteZip("training.ppt",
            LegacyPptCfbStreamProofTests.MixedAuthoredContainerWithSavedOutline());

        // The exact nine-character body budget must not count any archived outline copy.
        Assert.Equal(LegacyPptRevisionStatus.Proven, LegacyPptStoredZipTextProof.Read(zip, 3, 9, out var result));
        Assert.NotNull(result);
        Assert.Equal("training.ppt", result.MemberName);
        Assert.Collection(result.Slides,
            first => Assert.Equal(new LegacyPptVisibleSlideText(1, 0x100, "first"), first),
            last => Assert.Equal(new LegacyPptVisibleSlideText(3, 0x102, "last"), last));
    }

    [Fact]
    public void An_incomplete_saved_outline_leaves_no_visible_text_even_for_the_earlier_complete_slide()
    {
        byte[] zip = LegacyPptStoredZipMemberProofTests.WriteZip("training.ppt",
            LegacyPptCfbStreamProofTests.MixedAuthoredContainerWithSavedOutline(incompleteLastOutline: true));
        Assert.Equal(LegacyPptRevisionStatus.Invalid,
            LegacyPptStoredZipTextProof.Read(zip, 3, 512, out var result));
        Assert.Null(result);
    }

    [Fact]
    public void Later_visible_unsupported_shape_cannot_publish_earlier_visible_text()
    {
        byte[] zip = LegacyPptStoredZipMemberProofTests.WriteZip("training.ppt", LegacyPptCfbStreamProofTests.MixedAuthoredContainer(unsupportedLast: true));
        Assert.Equal(LegacyPptRevisionStatus.Unsupported, LegacyPptStoredZipTextProof.Read(zip, 3, 9, out var aggregate));
        Assert.Null(aggregate);
    }
}
