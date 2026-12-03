using System.Text;
using PaRuX.Server.Knowledge;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class LegacyPptAuthoredTextboxTextProofTests
{
    [Fact]
    public void Reads_only_authored_unicode_from_the_proven_textbox_and_preserves_exact_spacing()
    {
        const string authored = "  Caffè 🧪\rseconda riga\t  ";
        var fixture = Fixture(PlainText(authored));
        Assert.Equal(LegacyPptRevisionStatus.Proven,
            LegacyPptCurrentRevisionProof.ReadAuthoredTextboxText(fixture.Current, fixture.Document, 0x100, 50, out var text));
        Assert.Equal(authored, text);
    }

    [Theory]
    [InlineData("hidden-slide")]
    [InlineData("unlisted")]
    [InlineData("grouped")]
    [InlineData("deleted")]
    [InlineData("hidden-shape")]
    [InlineData("unknown-visibility")]
    [InlineData("two-textboxes")]
    public void Valid_authored_content_without_exact_live_visible_ownership_returns_no_text(string variation)
    {
        var fixture = Fixture(PlainText("Never publish this fixture text"), variation);
        Assert.NotEqual(LegacyPptRevisionStatus.Proven,
            LegacyPptCurrentRevisionProof.ReadAuthoredTextboxText(fixture.Current, fixture.Document, 0x100, 200, out var text));
        Assert.Null(text);
    }

    [Theory]
    [InlineData("outline", (int)LegacyPptRevisionStatus.Unsupported)]
    [InlineData("other-kind", (int)LegacyPptRevisionStatus.Unsupported)]
    [InlineData("missing-content", (int)LegacyPptRevisionStatus.Unsupported)]
    [InlineData("duplicate-text", (int)LegacyPptRevisionStatus.Unsupported)]
    [InlineData("byte-text", (int)LegacyPptRevisionStatus.Unsupported)]
    [InlineData("mixed-text", (int)LegacyPptRevisionStatus.Unsupported)]
    [InlineData("styled", (int)LegacyPptRevisionStatus.Unsupported)]
    [InlineData("unknown-atom", (int)LegacyPptRevisionStatus.Unsupported)]
    [InlineData("null-character", (int)LegacyPptRevisionStatus.Invalid)]
    [InlineData("unpaired-surrogate", (int)LegacyPptRevisionStatus.Invalid)]
    [InlineData("odd-length", (int)LegacyPptRevisionStatus.Invalid)]
    [InlineData("bom", (int)LegacyPptRevisionStatus.Unsupported)]
    [InlineData("control", (int)LegacyPptRevisionStatus.Unsupported)]
    public void Non_supported_or_ambiguous_textbox_bodies_never_return_partial_text(string variation, int expected)
    {
        byte[] plain = PlainText("Authored");
        byte[] payload = variation switch
        {
            "outline" => Atom(0x0F9E, [0, 0, 0, 0]),
            "other-kind" => Join(Header(type: 1), Chars("Authored")),
            "missing-content" => Header(),
            "duplicate-text" => Join(plain, Chars("Second atom")),
            "byte-text" => Join(Header(), Atom(0x0FA8, [(byte)'A'])),
            "mixed-text" => Join(plain, Atom(0x0FA8, [(byte)'A'])),
            "styled" => Join(plain, Atom(0x0FA1, [0, 0])),
            "unknown-atom" => Join(plain, Atom(0x07F0, [0, 0])),
            "null-character" => PlainText("prefix\0suffix"),
            "unpaired-surrogate" => Join(Header(), Atom(0x0FA0, [0, 0xD8])),
            "odd-length" => Join(Header(), Atom(0x0FA0, [65])),
            "bom" => PlainText("\uFEFFauthor"),
            "control" => PlainText("a\u0001b"),
            _ => throw new ArgumentOutOfRangeException(nameof(variation))
        };
        var fixture = Fixture(payload);

        Assert.Equal((LegacyPptRevisionStatus)expected,
            LegacyPptCurrentRevisionProof.ReadAuthoredTextboxText(fixture.Current, fixture.Document, 0x100, 200, out var text));
        Assert.Null(text);
    }

    [Fact]
    public void Caller_and_hard_character_caps_refuse_whole_text_without_truncating()
    {
        const string fiveCodeUnits = "abc🧪";
        var exact = Fixture(PlainText(fiveCodeUnits));
        Assert.Equal(LegacyPptRevisionStatus.Proven,
            LegacyPptCurrentRevisionProof.ReadAuthoredTextboxText(exact.Current, exact.Document, 0x100, 5, out var text));
        Assert.Equal(fiveCodeUnits, text);
        Assert.Equal(LegacyPptRevisionStatus.LimitReached,
            LegacyPptCurrentRevisionProof.ReadAuthoredTextboxText(exact.Current, exact.Document, 0x100, 4, out var smaller));
        Assert.Null(smaller);

        int max = LegacyPptCurrentRevisionProof.MaximumAuthoredTextboxCharacters;
        var full = Fixture(PlainText(new string('a', max)));
        Assert.Equal(LegacyPptRevisionStatus.Proven,
            LegacyPptCurrentRevisionProof.ReadAuthoredTextboxText(full.Current, full.Document, 0x100, int.MaxValue, out var bounded));
        Assert.Equal(max, bounded?.Length);
        var oversized = Fixture(PlainText(new string('a', max + 1)));
        Assert.Equal(LegacyPptRevisionStatus.LimitReached,
            LegacyPptCurrentRevisionProof.ReadAuthoredTextboxText(oversized.Current, oversized.Document, 0x100, int.MaxValue, out var denied));
        Assert.Null(denied);
    }

    [Fact]
    public void Cancellation_does_not_publish_text()
    {
        var fixture = Fixture(PlainText("Cancelled authored text"));
        string? text = "not a result";
        Assert.Throws<OperationCanceledException>(() => LegacyPptCurrentRevisionProof.ReadAuthoredTextboxText(
            fixture.Current, fixture.Document, 0x100, 50, out text, new CancellationToken(canceled: true)));
        Assert.Null(text);
    }

    private static (byte[] Current, byte[] Document, int ShapeOffset, int TextboxOffset) Fixture(byte[] payload, string? variation = null)
        => LegacyPptDirectTextboxProofTests.MakeFixture(variation, textboxPayload: payload);

    private static byte[] PlainText(string text) => Join(Header(), Chars(text));
    private static byte[] Chars(string text) => Atom(0x0FA0, Encoding.Unicode.GetBytes(text));
    private static byte[] Header(uint type = 4) => Atom(0x0F9F, [(byte)type, 0, 0, 0]);
    private static byte[] Join(params byte[][] records) => records.SelectMany(record => record).ToArray();

    private static byte[] Atom(ushort type, byte[] payload)
    {
        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer);
        writer.Write((ushort)0);
        writer.Write(type);
        writer.Write((uint)payload.Length);
        writer.Write(payload);
        return buffer.ToArray();
    }
}
