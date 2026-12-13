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

    [Theory]
    [InlineData("--mmproj", "LLAMA_ARG_MMPROJ", false, "unbound_file_or_router_argument")]
    [InlineData("--mmproj", "LLAMA_ARG_MMPROJ", true, "unbound_file_or_router_environment")]
    public void Reports_projector_refusal_only_for_the_exact_tracked_launch(string argument, string variable,
        bool useEnvironment, string expected)
    {
        string[] argv = ["--model", "a.gguf", "--host", "127.0.0.1"];
        TextLaunchDescriptorResult outcome = TextLaunchDescriptor.Create("text-vulkan",
            useEnvironment ? argv : [.. argv, argument, "projector.gguf"],
            useEnvironment ? new Dictionary<string, string> { [variable] = "projector.gguf" } : null);
        Assert.Null(outcome.Descriptor);
        Assert.Equal(expected, outcome.Reason);
        var launch = new TextLaunchBinding(Peer, outcome.Descriptor, descriptorRefusal: outcome.Reason);
        Assert.Equal(expected, launch.ReadCurrentDescriptorRefusal(Peer.ProcessId, () => launch, new Inspector(Peer)));
        Assert.Null(launch.Descriptor);
    }

    [Theory]
    [InlineData("untracked")]
    [InlineData("other-pid")]
    [InlineData("reused-pid")]
    [InlineData("new-publication")]
    [InlineData("retired-during-query")]
    [InlineData("successful-descriptor")]
    public void Diagnostic_never_inherits_a_refusal_from_a_different_launch(string scenario)
    {
        var launch = new TextLaunchBinding(Peer, scenario == "successful-descriptor" ? Descriptor : null,
            descriptorRefusal: "unbound_file_or_router_argument");
        TextLaunchBinding? published = scenario == "new-publication" ? new TextLaunchBinding(Peer, Descriptor) : launch;
        var inspector = new Inspector(scenario == "reused-pid" ? Peer with { StartTimeUtcTicks = -1 } : Peer,
            onOpen: () => { if (scenario == "retired-during-query") published = null; });
        int? recordedPid = scenario is "untracked" ? null : Peer.ProcessId + (scenario is "other-pid" ? 1 : 0);
        Assert.Null(launch.ReadCurrentDescriptorRefusal(recordedPid, () => published, inspector));
        Assert.Equal(scenario is "reused-pid" or "retired-during-query" ? 1 : 0, inspector.OpenCount);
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
