using System.Security.Cryptography;
using System.Text;
using PaRuX.Server.Connectors;
using Xunit;
using Binding = PaRuX.Server.Connectors.MicrosoftOAuthTransactions.Binding;

namespace PaRuX.Server.Tests;

public sealed class MicrosoftOAuthTransactionsTests
{
    private const string Redirect = "http://127.0.0.1:43210/oauth/microsoft/callback";

    private static Binding ValidBinding() => new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Redirect,
        MicrosoftOAuthTransactions.MailReadBasicScope);

    [Fact]
    public void S256_challenge_matches_the_independent_verifier_and_can_be_consumed_only_once()
    {
        using var store = new MicrosoftOAuthTransactions();
        var binding = ValidBinding();
        Assert.True(store.TryBegin(binding, out var start));
        Assert.True(store.TryBegin(binding, out var independent));
        Assert.NotEqual(start!.State, independent!.State);
        Assert.NotEqual(start.CodeChallenge, independent.CodeChallenge);
        Assert.Equal("S256", start.CodeChallengeMethod);
        Assert.Matches("^[A-Za-z0-9_-]{43}$", start.State);

        Assert.True(store.TryConsume(binding, Redirect, start.State, out var exchange));
        Assert.Equal(binding, exchange!.Binding);
        Assert.NotEqual(start.State, exchange.CodeVerifier);
        Assert.Matches("^[A-Za-z0-9_-]{43}$", exchange.CodeVerifier);
        string challenge = Convert.ToBase64String(SHA256.HashData(Encoding.ASCII.GetBytes(exchange.CodeVerifier)))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        Assert.Equal(start.CodeChallenge, challenge);

        Assert.DoesNotContain(start.State, start.ToString());
        Assert.DoesNotContain(exchange.CodeVerifier, exchange.ToString());
        Assert.False(store.TryConsume(binding, Redirect, start.State, out var replay));
        Assert.Null(replay);
        Assert.True(store.TryConsume(binding, Redirect, independent.State, out _));
    }

    [Fact]
    public void Every_trusted_binding_field_and_the_observed_redirect_must_match()
    {
        using var store = new MicrosoftOAuthTransactions();
        var binding = ValidBinding();
        Assert.True(store.TryBegin(binding, out var start));

        foreach (var changed in new[]
        {
            binding with { OwnerSessionId = Guid.NewGuid() },
            binding with { ClientId = Guid.NewGuid() },
            binding with { TenantId = Guid.NewGuid() },
            binding with { RedirectUri = "http://127.0.0.1:43211/oauth/microsoft/callback" },
            binding with { Scope = "https://graph.microsoft.com/Mail.Read" },
        })
        {
            Assert.False(store.TryConsume(changed, changed.RedirectUri, start!.State, out var exchange));
            Assert.Null(exchange);
        }

        Assert.False(store.TryConsume(binding, Redirect + "?unexpected", start!.State, out _));
        Assert.False(store.TryConsume(binding, Redirect, null, out _));
        Assert.False(store.TryConsume(binding, Redirect, start.State + "=", out _));
        Assert.False(store.TryConsume(binding, Redirect, start.State[..42] + "é", out _));
        string wrongState = (start.State[0] == 'A' ? "B" : "A") + start.State[1..];
        Assert.False(store.TryConsume(binding, Redirect, wrongState, out _));

        Assert.True(store.TryConsume(binding, Redirect, start.State, out _));
    }

    [Theory]
    [InlineData("http://localhost:43210/oauth/microsoft/callback")]
    [InlineData("http://127.0.0.2:43210/oauth/microsoft/callback")]
    [InlineData("http://127.1:43210/oauth/microsoft/callback")]
    [InlineData("http://[::1]:43210/oauth/microsoft/callback")]
    [InlineData("http://127.0.0.1/oauth/microsoft/callback")]
    [InlineData("http://127.0.0.1:9/oauth/microsoft/callback")]
    [InlineData("https://127.0.0.1:43210/oauth/microsoft/callback")]
    [InlineData("http://127.0.0.1:043210/oauth/microsoft/callback")]
    [InlineData("http://127.0.0.1:43210/oauth/microsoft/%63allback")]
    [InlineData("http://127.0.0.1:43210/oauth/microsoft/callback#fragment")]
    [InlineData("http://127.0.0.1:43210/oauth/microsoft/callback?query")]
    [InlineData("http://user@127.0.0.1:43210/oauth/microsoft/callback")]
    [InlineData("http://127.0.0.1:43210/oauth/microsoft/callback/")]
    public void Redirect_admission_is_literal_and_limited(string redirect)
    {
        using var store = new MicrosoftOAuthTransactions();
        Assert.False(store.TryBegin(ValidBinding() with { RedirectUri = redirect }, out var request));
        Assert.Null(request);
    }

    [Theory]
    [InlineData("https://graph.microsoft.com/Mail.Send")]
    [InlineData("https://graph.microsoft.com/Mail.Read")]
    [InlineData("https://graph.microsoft.com/.default")]
    [InlineData("https://graph.microsoft.com/Mail.ReadBasic offline_access")]
    [InlineData("https://graph.microsoft.com/mail.readbasic")]
    public void Start_cannot_request_a_scope_other_than_the_approved_metadata_read(string scope)
    {
        using var store = new MicrosoftOAuthTransactions();
        Assert.False(store.TryBegin(ValidBinding() with { Scope = scope }, out _));
    }

    [Fact]
    public void Start_requires_explicit_owner_client_and_tenant_ids()
    {
        using var store = new MicrosoftOAuthTransactions();
        var binding = ValidBinding();
        Assert.False(store.TryBegin(binding with { OwnerSessionId = Guid.Empty }, out _));
        Assert.False(store.TryBegin(binding with { ClientId = Guid.Empty }, out _));
        Assert.False(store.TryBegin(binding with { TenantId = Guid.Empty }, out _));
    }

    [Fact]
    public void Denial_and_cancellation_are_one_shot_and_do_not_return_a_verifier()
    {
        using var store = new MicrosoftOAuthTransactions();
        var binding = ValidBinding();
        Assert.True(store.TryBegin(binding, out var first));
        Assert.True(store.TryBegin(binding, out var second));
        Assert.False(store.TryCancel(Guid.NewGuid(), first!.TransactionId));
        Assert.True(store.TryCancel(binding.OwnerSessionId, first.TransactionId));
        Assert.False(store.TryCancel(binding.OwnerSessionId, first.TransactionId));
        Assert.False(store.TryConsume(binding, Redirect, first.State, out _));
        Assert.False(store.TryDeny(binding with { ClientId = Guid.NewGuid() }, Redirect, second!.State));
        Assert.True(store.TryDeny(binding, Redirect, second.State));
        Assert.False(store.TryDeny(binding, Redirect, second.State));
        Assert.False(store.TryConsume(binding, Redirect, second.State, out _));
    }

    [Fact]
    public void Capacity_is_bounded_and_only_old_entries_expire_at_the_monotonic_deadline()
    {
        var clock = new ManualClock();
        using var store = new MicrosoftOAuthTransactions(clock);
        var binding = ValidBinding();
        Assert.True(store.TryBegin(binding, out var old));
        clock.Advance(MicrosoftOAuthTransactions.Lifetime - TimeSpan.FromTicks(1));
        for (int i = 1; i < MicrosoftOAuthTransactions.MaximumPending; i++)
            Assert.True(store.TryBegin(binding, out _));

        // Overflow never evicts an in-flight transaction, and a backwards wall-clock change cannot extend one.
        Assert.False(store.TryBegin(binding, out _));
        clock.RewindWallClock(TimeSpan.FromHours(4));
        clock.Advance(TimeSpan.FromTicks(1));
        Assert.False(store.TryConsume(binding, Redirect, old!.State, out _));
        Assert.True(store.TryBegin(binding, out _));
        Assert.False(store.TryBegin(binding, out _));
    }

    [Fact]
    public async Task Concurrent_callbacks_and_cancellation_can_yield_at_most_one_terminal_result()
    {
        using var store = new MicrosoftOAuthTransactions();
        var binding = ValidBinding();
        Assert.True(store.TryBegin(binding, out var start));
        var go = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var callbacks = Enumerable.Range(0, 32).Select(async index =>
        {
            await go.Task;
            return store.TryConsume(binding, Redirect, start!.State, out _);
        }).ToList();
        callbacks.Add(CancelAsync());
        go.SetResult();

        Assert.Single(await Task.WhenAll(callbacks), result => result);
        Assert.False(store.TryConsume(binding, Redirect, start!.State, out _));

        async Task<bool> CancelAsync()
        {
            await go.Task;
            return store.TryCancel(binding.OwnerSessionId, start!.TransactionId);
        }
    }

    [Fact]
    public void Disposing_core_scope_clears_all_pending_transactions()
    {
        using var store = new MicrosoftOAuthTransactions();
        var binding = ValidBinding();
        Assert.True(store.TryBegin(binding, out var start));
        store.Dispose();
        Assert.False(store.TryConsume(binding, Redirect, start!.State, out _));
        Assert.False(store.TryCancel(binding.OwnerSessionId, start.TransactionId));
        Assert.False(store.TryBegin(binding, out _));
    }

    private sealed class ManualClock : TimeProvider
    {
        private long _timestamp;
        private DateTimeOffset _wall = DateTimeOffset.UnixEpoch;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _timestamp;
        public override DateTimeOffset GetUtcNow() => _wall;
        internal void Advance(TimeSpan span)
        {
            _timestamp += span.Ticks;
            _wall += span;
        }
        internal void RewindWallClock(TimeSpan span) => _wall -= span;
    }
}
