using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class StoryPortraitExportTests
{
    [Theory]
    [InlineData(720, 1280, false, false, true)]
    [InlineData(1280, 720, false, false, false)]
    [InlineData(720, 1280, true, false, false)]
    [InlineData(720, 1280, false, true, false)]
    public async Task Desktop_staging_requires_owned_single_AVC_portrait_even_with_matching_transport_digest(
        int width, int height, bool extraTrack, bool fragmented, bool accepts)
    {
        byte[] source = Framing(width, height, extraTrack, fragmented);
        using var output = new MemoryStream();
        Assert.Equal(accepts, await StoryExportBody.TryCopyAsync(new MemoryStream(source), output,
            source.Length, SHA256.HashData(source), default, requirePortraitCanvas: true));
    }

    [Fact]
    public void Portrait_uses_one_fixed_explicit_silent_route_and_exact_saved_order_guards()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        string Read(string path) => File.ReadAllText(Path.Combine(root!.FullName, "src", path));
        string chat = Read("PaRuX.App/Services/ChatSession.cs");
        string client = Read("PaRuX.App/Services/StoryMediaClient.cs");
        string policy = Read("PaRuX.App/Services/ChatCharacterReferencePolicy.cs");
        string core = Read("PaRuX.Server/StoryClipValidationEndpoints.cs");
        Assert.Contains("CheckCharacterStoryAsync(assemble: true, narrated: false, portrait: true)", chat);
        Assert.Contains("bool pinBoundExport = portrait || exportOrder is not null", chat);
        Assert.Contains("ownsOrderedRead: pinBoundExport ? OwnsOrderedExport : null", chat);
        Assert.Contains("if (portrait)\n                            await StoryMediaClient.AssemblePortraitAsync", chat);
        Assert.Contains("&& (!pinBoundExport || OwnsOrderedExport())", chat);
        Assert.Contains("export the storyboard in portrait without narration", policy);
        Assert.Contains("AssembleCoreAsync(peer, \"assemble-portrait\", selection, requireNarration: false", client);
        Assert.Contains("requirePortraitCanvas: true", client);
        string route = core.Split("internal static async Task<IResult> AssemblePortrait")[1]
            .Split("internal static async Task<IResult> AssembleNarrated")[0];
        Assert.Contains("DesktopOwnerRouteExtensions.IsDesktopOwner(context)", route);
        Assert.Contains("ReadSelectionAsync(context)", route);
        Assert.Contains("narration: null, portrait: true", route);
    }

    internal static byte[] Framing(int width, int height, bool extraTrack, bool fragmented)
    {
        byte[] header = new byte[78];
        BinaryPrimitives.WriteUInt16BigEndian(header.AsSpan(6), 1);
        BinaryPrimitives.WriteUInt16BigEndian(header.AsSpan(24), (ushort)width);
        BinaryPrimitives.WriteUInt16BigEndian(header.AsSpan(26), (ushort)height);
        byte[] handler = new byte[24];
        "vide"u8.CopyTo(handler.AsSpan(8));
        byte[] description = [0, 0, 0, 0, 0, 0, 0, 1, .. Atom("avc1", [.. header, .. Atom("avcC", [1])])];
        byte[] track = Atom("trak", Atom("mdia", [.. Atom("hdlr", handler),
            .. Atom("minf", Atom("stbl", Atom("stsd", description)))]));
        return [.. Atom("ftyp", [0x69, 0x73, 0x6f, 0x6d, 0, 0, 0, 0]),
            .. Atom("moov", extraTrack ? [.. track, .. track] : track),
            .. (fragmented ? Atom("moof", [1]) : []), .. Atom("mdat", [1, 2, 3])];
    }

    private static byte[] Atom(string type, byte[] payload)
    {
        byte[] box = new byte[8 + payload.Length];
        BinaryPrimitives.WriteInt32BigEndian(box, box.Length);
        Encoding.ASCII.GetBytes(type, box.AsSpan(4, 4));
        payload.CopyTo(box, 8);
        return box;
    }
}
