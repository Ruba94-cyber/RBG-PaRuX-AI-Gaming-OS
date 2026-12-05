using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class TextLaunchBindingTests
{
    private static readonly ExpectedPeerIdentity Peer = new(1234, 5678, Path.GetFullPath("llama-server.exe"));
    private static readonly TextLaunchDescriptor Descriptor =
        TextLaunchDescriptor.Create("text-vulkan", ["--model", "a.gguf", "--host", "127.0.0.1"], null).Descriptor!;

    [Fact]
    public void Same_publication_with_live_exact_peer_passes()
    {
        var admitted = new TextLaunchBinding(Peer, Descriptor);
        Assert.True(admitted.VerifyStillCurrent(() => admitted, new Inspector(Peer)));
        Assert.True(ReferenceEquals(Descriptor, admitted.Descriptor));
    }

    [Theory]
    [InlineData("retired")]
    [InlineData("same_fields")]
    [InlineData("different_model")]
    public void Refuses_publication_changed_during_the_process_query(string mutation)
    {
        var admitted = new TextLaunchBinding(Peer, Descriptor);
        TextLaunchBinding? published = admitted;
        var replacement = mutation switch
        {
            "retired" => null,
            "same_fields" => new TextLaunchBinding(Peer, Descriptor),
            _ => new TextLaunchBinding(Peer, Descriptor with { ModelPath = "different.gguf" })
        };
        var inspector = new Inspector(Peer, onOpen: () => published = replacement);
        Assert.False(admitted.VerifyStillCurrent(() => published, inspector));
        Assert.Equal(1, inspector.OpenCount);
    }

    [Fact]
    public void Already_replaced_binding_does_not_query_the_old_process()
    {
        var admitted = new TextLaunchBinding(Peer, Descriptor);
        var replacement = new TextLaunchBinding(Peer, Descriptor);
        var inspector = new Inspector(Peer);
        Assert.False(admitted.VerifyStillCurrent(() => replacement, inspector));
        Assert.Equal(0, inspector.OpenCount);
    }

    [Theory]
    [InlineData("pid_reuse")]
    [InlineData("different_image")]
    [InlineData("exited")]
    [InlineData("access_denied")]
    public void Refuses_changed_or_unreadable_process_even_with_same_publication(string change)
    {
        var admitted = new TextLaunchBinding(Peer, Descriptor);
        var live = change switch
        {
            "pid_reuse" => Peer with { StartTimeUtcTicks = Peer.StartTimeUtcTicks + 1 },
            "different_image" => Peer with { ImagePath = Path.GetFullPath("different.exe") },
            _ => Peer
        };
        var inspector = new Inspector(live, exited: change == "exited", denied: change == "access_denied");
        Assert.False(admitted.VerifyStillCurrent(() => admitted, inspector));
    }

    private sealed class Inspector(ExpectedPeerIdentity live, Action? onOpen = null,
        bool exited = false, bool denied = false) : IPeerProcessInspector
    {
        internal int OpenCount { get; private set; }

        public bool TryOpen(int processId, out IPeerProcessLease lease)
        {
            OpenCount++;
            onOpen?.Invoke();
            lease = new Lease(live, exited);
            return !denied && live.ProcessId == processId;
        }
    }

    private sealed class Lease(ExpectedPeerIdentity live, bool exited) : IPeerProcessLease
    {
        public long StartTimeUtcTicks => live.StartTimeUtcTicks;
        public string ImagePath => live.ImagePath;
        public bool HasExited => exited;
        public void Dispose() { }
    }
}
