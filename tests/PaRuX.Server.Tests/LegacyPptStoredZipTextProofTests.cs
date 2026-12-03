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
        Assert.Equal(new LegacyPptVisibleSlideText(0x100, fixture.Text), Assert.Single(aggregate.Slides));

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
}
