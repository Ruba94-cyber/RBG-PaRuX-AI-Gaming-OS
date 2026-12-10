using System.Diagnostics;
using PaRuX.Server.ContextGraph;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class SyntaxParserGamingTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Closed_gaming_gate_refuses_even_before_looking_for_the_optional_pack(bool python)
    {
        using var scope = new GamingChildScope("synthetic syntax parser", () => true, registry: null);
        using var current = GamingChildGate.UseForCurrentFlow(scope);
        Assert.Throws<UnavailableDuringGamingException>(() =>
        {
            using IDisposable? parser = python
                ? PythonSyntaxProcess.TryStart(default) : TypeScriptSyntaxProcess.TryStart(default);
        });
        Assert.Equal(0, scope.TrackedCount);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Cancelled_indexing_preserves_the_original_token_even_when_gaming_is_closed(bool python)
    {
        using var scope = new GamingChildScope("synthetic syntax parser", () => true, registry: null);
        using var current = GamingChildGate.UseForCurrentFlow(scope);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var error = Assert.ThrowsAny<OperationCanceledException>(() =>
        {
            using IDisposable? parser = python
                ? PythonSyntaxProcess.TryStart(cancellation.Token) : TypeScriptSyntaxProcess.TryStart(cancellation.Token);
        });
        Assert.Equal(cancellation.Token, error.CancellationToken);
        Assert.Equal(0, scope.TrackedCount);
    }

    [Fact]
    public void Reply_check_rejects_an_invalidated_gaming_epoch_without_overriding_request_cancellation()
    {
        using var scope = new GamingChildScope("synthetic syntax parser", () => false, registry: null);
        using var child = new Process();
        long epoch = scope.Capture();
        using var lease = new GamingChildLease(scope, child, epoch, default, linked: null);
        SyntaxParserGaming.Check(lease, default, default);
        Assert.True(scope.StopForGaming());
        scope.ReopenAfterGaming();
        Assert.Throws<UnavailableDuringGamingException>(() => SyntaxParserGaming.Check(lease, default, default));

        using var request = new CancellationTokenSource();
        request.Cancel();
        var cancellation = Assert.ThrowsAny<OperationCanceledException>(() =>
            SyntaxParserGaming.Check(lease, default, request.Token));
        Assert.Equal(request.Token, cancellation.CancellationToken);
    }
}
