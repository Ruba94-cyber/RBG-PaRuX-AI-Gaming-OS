using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ExactTextModelProofTests
{
    private static readonly string Model = Path.GetFullPath("fixture.gguf");
    private static readonly string Sha = new('a', 64);
    private static readonly ExpectedPeerIdentity Peer = new(1234, 5678, Path.GetFullPath("fixture-runtime.exe"));

    private static TextLaunchBinding Launch(string path) => new(Peer,
        TextLaunchDescriptor.Create("text-vulkan", ["--model", path, "--host", "127.0.0.1"], null).Descriptor);

    [Fact]
    public void Proof_needs_the_actual_bound_launch_and_exact_absolute_file()
    {
        TextLaunchBinding current = Launch(Model);
        string other = Path.GetFullPath("other.gguf");
        Assert.Null(ExactTextModelProof.Create(null, Model, Model, Sha));
        Assert.Null(ExactTextModelProof.Create(new(Peer, null), Model, Model, Sha));
        Assert.Null(ExactTextModelProof.Create(current, other, other, Sha));
        Assert.Null(ExactTextModelProof.Create(current, Model, other, Sha));
        Assert.Null(ExactTextModelProof.Create(current, "fixture.gguf", Model, Sha));
        Assert.Null(ExactTextModelProof.Create(current, Model, Model, "unverified"));
        var result = Assert.IsType<ExactTextModelProof>(ExactTextModelProof.Create(current, Model, Model, Sha));
        Assert.True(result.Matches(current, Model, Model, Sha));
        Assert.False(result.Matches(new(Peer, current.Descriptor), Model, Model, Sha));
        Assert.False(result.Matches(null, Model, Model, Sha));
        Assert.False(result.Matches(current, other, Model, Sha));
        Assert.False(result.Matches(current, Model, other, Sha));
        Assert.False(result.Matches(current, Model, Model, new string('b', 64)));
    }
}
