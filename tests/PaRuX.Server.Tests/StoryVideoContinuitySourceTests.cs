using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class StoryVideoContinuitySourceTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("parux-story-intermediate-").FullName;

    [Fact]
    public async Task Private_matching_clip_is_verified_before_decode_and_removed_afterward()
    {
        byte[] source = Fixture(false);
        var witness = Witness(source);
        string original = Path.Combine(_root, "rendered.mp4");
        string work = Directory.CreateDirectory(Path.Combine(_root, "private")).FullName;
        await File.WriteAllBytesAsync(original, source);
        bool recorded = false;
        int result = await StoryVideoContinuitySource.UseAsync(original, work, witness,
            observed => { Assert.Equal(witness, observed); recorded = true; },
            async (staged, token) =>
            {
                Assert.True(recorded);
                Assert.NotEqual(original, staged);
                Assert.Equal(work, Path.GetDirectoryName(staged));
                Assert.Equal(source, await File.ReadAllBytesAsync(staged, token));
                return 1;
            }, default);
        Assert.Equal(1, result);
        Assert.Empty(Directory.GetFiles(work));
        Assert.Equal(source, await File.ReadAllBytesAsync(original));
    }

    [Fact]
    public async Task Same_length_different_valid_clip_is_not_decoded_or_recorded()
    {
        byte[] prior = Fixture(false), next = Fixture(true);
        var witness = Witness(prior);
        Assert.Equal(prior.Length, next.Length);
        Assert.NotEqual(witness.Sha256, Witness(next).Sha256);
        string original = Path.Combine(_root, "rendered.mp4");
        string work = Directory.CreateDirectory(Path.Combine(_root, "private")).FullName;
        await File.WriteAllBytesAsync(original, next);
        await Assert.ThrowsAsync<VideoContinuityWitnessException>(() =>
            StoryVideoContinuitySource.UseAsync<int>(original, work, witness,
                _ => throw new InvalidOperationException("Unexpected record"),
                (string _, CancellationToken _) => throw new InvalidOperationException("Unexpected decoder"), default));
        Assert.Empty(Directory.GetFiles(work));
        Assert.Equal(next, await File.ReadAllBytesAsync(original));
    }

    [Fact]
    public async Task Newly_finished_clip_witness_can_be_recorded_but_uncommitted_receipt_blocks_decode()
    {
        string work = Directory.CreateDirectory(Path.Combine(_root, "private")).FullName;
        string original = Path.Combine(_root, "rendered.mp4");
        byte[] source = Fixture(false);
        await File.WriteAllBytesAsync(original, source);
        bool observed = false;
        await Assert.ThrowsAsync<VideoContinuityWitnessException>(() =>
            StoryVideoContinuitySource.UseAsync<int>(original, work, null, persisted =>
            {
                observed = true;
                Assert.Equal(Witness(source), persisted);
                throw new IOException("Synthetic store failure");
            }, (string _, CancellationToken _) => throw new InvalidOperationException("Unexpected decoder"), default));
        Assert.True(observed);
        Assert.Empty(Directory.GetFiles(work));
        Assert.Equal(source, await File.ReadAllBytesAsync(original));
    }

    internal static StoryIntermediateClipWitness Witness(byte[] bytes) =>
        new(1, bytes.LongLength, Convert.ToHexString(SHA256.HashData(bytes)));

    // Two locally generated 49-frame 640x352 MP4s, red and blue.
    // Append a legal trailing free box to give both one identical byte length.
    internal static byte[] Fixture(bool blue)
    {
        string packed = blue ? "H4sIAAAAAAACA+1WS2wbRRge23lUKAqkOIHSqBogB5Bie9d284IVSayIIIKoqlKEhLQd746zW+9617vjxC5C6qEJiAsXFKCVkl5QKVRQxKMXUIOACxx64ZAgDqBKiKoSILiER23+2Y3rV1xUEOLCyrvzP7/5//n/mTFCCGdYydZdy0QoiPgIb5wsKKJpJ0WEOpdNy1pACBnmgqaihif0PULdv6EA4r/aE2i0auYn0Q2fIEId7zCHZIF+mmW9OUOtaDAvuvE8O80bPA7iIx47RFXmwjhIDZfVPDhux7Zvx/2mqhMgsKk25y7Am0ZPfOoxEU01nKpmQVdpveVh4K1ZklMNym1CX5p6LgNEeMH0QOvDHFJ93aDq0ExdGj0Fx8A+HXrJZWkD6HWXuWqdzXletDZLAYlD2rNAzFYt+ufAfkSMiuNRURCxoaeL8ZFkncudlQp8R8AqFVDRvsq3aM88jOc2J09HzvfxovBokHDrQGQlgLq0q5e/uGf92tYW973NJq69HQd/w2nmbC/y3r1VfJd5BajGK3q1B1vIq17O2+sVpWYr+rKObf0tqJGv+gX/1//7+kGoldJYq2p90AbojtX1E8hDu2Hsh3d33cv7Ifwf8nfdJA/9qVi1nDs/gJEUVMYPiqdM6o38ubv+UICDxCG2bdTvyWHdP3mGzjLL8jY98Zy9RYbdmYHdOQqbMwHsroxD4VTp+sUEI1j8t7o6K5U3vp658tF3m7MXVoY38Oa9P/zIdzCOYMVyKBaBdBKiMIYTIhXHM+OgmI2CQeyxAzMPR5J46nAKLFWqgCJl2SWDZhiOC0IiEhfiCRBqjNkTsdji4mKUn2mWQXJRy5mP8VmiGjMNsLFspls5dwIrJE0UScRwbkkJrNK0YSlZSZwQJgRMcsQouVQSiokJoSiKCWxSSaNF7BbSQI1i2y2BK3xlR5XEqABO8MGmXqSqzBFF8JAdkpunkjiCFc2xTCKDq4iZQw1Dd4EaK46pCgNCyZuSACEQ9ZiVo1JcHBZFnCEuk203q9vcwgfI27KVybiUSZE4ZpoDHhzIsKws0YCRazLX0BVaEwg453hzKLpJGI9DzzHqGASMQJ42Cg4pyYpl2oQBr8ASwZWm5wACDB3CbTIOMakLi5WW7RLQuirFgSYqsXkWaTmtEz4TdA718lqk+rzG0kBZNs3J85YNWl9og2uWlgBbiu8XtkkZLhopnsSuQnNUKTApKWBvdr6kDnU1cHcU+Xq6XO8okuJksAnnNeVpASPFE1EB53kykhAdAdLmwN5IitLIOBAuo7aUxLoNRYKGgBoCFslD/Xk10XF+l9PnT6AHKuXLb26FNw4cYnOf3Vdeek95/FL4ZePn20cH3y53P7v/iHfXwy/87tKlwjN7XlTW4UqeCxzsPp36pCeaOvRgZ0/hhTzCk1VD/gvwHdM3dXLISF0sn13xhcFlEPZOrU4Xlyq+JMT/RvQGVgmbvrgt+cOXKEevS66B5I6pk9ojr09pr87tWqzUAJ/jF9vU6vJM33CsCfI11gAAkjNHGyYByHMAaTRBLvuQn8/0t0BeaYnyagvkTztA+lGu9bZCrkWao1yLNUOeSraNcu3gDpD55ijX3BbIYvsoV+ohgz7A+y1RXmguz6kP20f51Q5R/toS5e8tkN+0jXJ1X2uUq1JLeR5qaaKh9hWf3qHif9mXA35fckirUj5zwlN1dlbbsv/m23Kg1pZ1iB3/oCsHal35ZKU85u/TRz/+u035JxmGBS+hDAAA" : "H4sIAAAAAAACA+1WXWgcVRS+m5+mSIimJtHaUK6aFyG7mdndbn50MMkSjBhRi1YEYXp35m5muvO3M3ezuxWhD20UX3yRqC0kFZTaWkxFtC9KI/qkD0HwoREflIJYCirqQ/xp1nNndrubnaRSRXxx2Jl7fr97zj3n3rsIIZxlZUf3bBOhFsRHeONkThFNJyki1D5v2vYcQsgw5zQVbXpav0Oo4zcUQfxXfyKbrZr5cXTdpwWhtneYS3JAP81y/pytYTSYF11/nq3mbTkC4oM+O0BV5sHYTw2P1T04blvVt+0eU9UJENhUm3MX4M2gJz7xmaimGm5NM6ertNHyAPD2NLFUg3Kb1i9M3coC0TNn+qCNYQ6oga5fdWm2IY3OgmvggG59yWMZA+gVj3lqg805XrRtlgISh7SngZiuWfTOgH1KjImjMVEQsaFnSvFUssHl9koFvimwSkdUtLfyDdo9C+PZtfGT0XPdvCg8GiTc3BddiKAd2pVLn921cnV9nfve4hDPqcbB354Mc6uLvGdPDd9jfgFq8Yp+7cEW8mqU8/Z6RanbioGsraq/CW3ma34t/+v/fX0/1ErZXKtafdBF0B1u6CeQt+6CsRfeXQ0v74ee/5C/4wZ56E/Frufc/j6MpKAyflA8ZVJ/5M+djYcCHCQucRyjcU8O6sHJM3Ca2ba/6Ynv7C8y7M4s7M5h2JwJYHdmXQqnyo6fTTCCxX97R3ulcuarqcsffrs2fX5h8CJeu/v7H/gOxlGs2C7FIpBuQhRGcEKk4mh2FBTTMTAYevjRqQeiSTxxIA2WKlVAkbadskGzDMcFIRGNC/EECDXGnLGhoWKxGONnmm0QK2a7s0N8lpjGTANsbIfptuWNYYVkiCKJGM4tKYFVmjFsJSeJY8KYgIlFjLJHJaGUGBNKopjAJpU0WsJeIQPUMHa8MrjCV3ZVSYwJ4AQfbOolqsocUQQP2SXWLJXEFFY01zaJDK4iZi41DN0DaqQ0oioMCCVvSgKEQNTDtkWluDgoijhLPCY7Xk53uEUAkHdkO5v1KJOiccw0Fzw4kGHbOaIBI9dlnqErtC4QsOX6cyi6SRiPQ7cYdQ0CRiDPGAWXlGXFNh3CgFdgieBK0y2AAEOXcJusS0zqwWJlZKcMtK5KcaCJShyeRUbO6ITPBJ1D/byKVJ/VWAYo26GWPGs7oA2EDrjmaBmwpfg+oUrKcNFI8ST2FGpRpcCkpID92fmSutTTwN1V5Gvpcr2rSIqbxSac15SnBYwUT8QEnOfJSEIsBaTDgf2RlKTUKBAeo46UxLoDRYKGgBoCFslD/Xk10RF+l9Pnj6J7KxuX3lrv+Xz5tdXi648NL/+iPLLa87Lx063D/csbHc/uO+jf9fDreffYauGZ3S8qK3Alz0T2d5xMf9wZSz9+X3tn4YU8wuM1Q/6L8B3TPXF8wEhf2Di9EAhb5kHYNbE4WTpWCSSt/G9EV2SRsMkLVckfgUQ5dE1yFSS3TRzXHnxzQnt1ZmexUgd8jl9sE4vzU92DQ02Qb7BNACA5dWjTJAB5FiCNJsj5APLTqd4Q5OVQlFdCkD9uARlEudQVhlyKNke5NNQMeSK5bZRL+7eAzDdHueSFIEvbR7nQCNkSALwXivJ8c3lOfLB9lF9uEeWvoSh/D0F+vW2Ui3vDUS5KofLcH2qige0rPrlFxf+yL/uCvuSQdmXj1FFf1d5ea8veG2/LvnpbNiC2/YOu7Kt35ZOVjZFgnz700d9tyj8BrgPOaaEMAAA=";
        using var buffer = new MemoryStream(Convert.FromBase64String(packed));
        using var compressed = new GZipStream(buffer, CompressionMode.Decompress);
        using var opened = new MemoryStream();
        compressed.CopyTo(opened);
        byte[] raw = opened.ToArray(), padded = new byte[3241];
        raw.CopyTo(padded, 0);
        BinaryPrimitives.WriteInt32BigEndian(padded.AsSpan(raw.Length), padded.Length - raw.Length);
        "free"u8.CopyTo(padded.AsSpan(raw.Length + 4));
        return padded;
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
