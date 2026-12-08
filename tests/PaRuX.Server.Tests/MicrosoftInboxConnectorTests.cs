using System.Net;
using System.Net.Http.Json;
using PaRuX.Server.Connectors;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class MicrosoftInboxConnectorTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "parux-inbox-composition-" + Guid.NewGuid().ToString("N"));
    private readonly Guid _client = Guid.NewGuid();
    private readonly InternetSettingsService _internet;
    private const string FixtureBearer = "synthetic-connector-attestation";

    public MicrosoftInboxConnectorTests()
    {
        _internet = new InternetSettingsService(_root);
        _internet.SetEnabled(true);
    }

    [Fact]
    public async Task Default_off_never_invokes_acquisition_or_constructs_transport()
    {
        MicrosoftInboxAccount account = Account();
        int acquisitions = 0, transports = 0;
        using var connector = new MicrosoftInboxConnector(new Acquirer((_, _) =>
        {
            acquisitions++;
            return Task.FromResult<MicrosoftInboxAttestation?>(null);
        }), _internet, account.OwnerSessionId, _client, testTransport: () =>
        {
            transports++;
            throw new InvalidOperationException("No transport is allowed.");
        });
        Assert.Null(connector.TryCreateAcquisitionPrompt(account));
        Assert.Null(await connector.PrepareAsync(account, Guid.NewGuid(), true));
        Assert.False(connector.TryDecide(account, Guid.NewGuid(), true));
        Assert.Null(await connector.ReadAsync(account));
        Assert.Equal(0, acquisitions);
        Assert.Equal(0, transports);
    }

    [Fact]
    public void Empty_local_owner_session_cannot_create_a_facade()
    {
        Assert.Throws<ArgumentException>(() => new MicrosoftInboxConnector(
            new Acquirer((_, _) => Task.FromResult<MicrosoftInboxAttestation?>(null)),
            _internet, Guid.Empty, _client));
    }

    [Fact]
    public async Task Two_local_profiles_never_admit_one_anothers_prompt_grant_or_disconnect()
    {
        MicrosoftInboxAccount first = Account();
        // Keep the provider identity and public client identical; only the local profile differs.
        MicrosoftInboxAccount second = first with { OwnerSessionId = Guid.NewGuid() };
        var firstAcquisitions = new List<MicrosoftInboxAccount>();
        var secondAcquisitions = new List<MicrosoftInboxAccount>();

        using var firstConnector = Create(first, firstAcquisitions);
        using var secondConnector = Create(second, secondAcquisitions);
        Assert.Null(firstConnector.TryCreateAcquisitionPrompt(second));
        Assert.Null(secondConnector.TryCreateAcquisitionPrompt(first));

        var firstPrompt = Assert.IsType<MicrosoftInboxAcquisitionPrompt>(firstConnector.TryCreateAcquisitionPrompt(first));
        var secondPrompt = Assert.IsType<MicrosoftInboxAcquisitionPrompt>(secondConnector.TryCreateAcquisitionPrompt(second));
        Assert.Null(await firstConnector.PrepareAsync(second, firstPrompt.IntentId, true));
        Assert.Null(await secondConnector.PrepareAsync(first, secondPrompt.IntentId, true));
        Assert.False(firstConnector.Disconnect(second.OwnerSessionId));
        Assert.False(secondConnector.Disconnect(first.OwnerSessionId));
        Assert.Empty(firstAcquisitions);
        Assert.Empty(secondAcquisitions);

        Guid firstDecision = Assert.IsType<Guid>(await firstConnector.PrepareAsync(first, firstPrompt.IntentId, true));
        Guid secondDecision = Assert.IsType<Guid>(await secondConnector.PrepareAsync(second, secondPrompt.IntentId, true));
        Assert.Equal(first, Assert.Single(firstAcquisitions));
        Assert.Equal(second, Assert.Single(secondAcquisitions));
        Assert.False(firstConnector.TryDecide(second, firstDecision, true));
        Assert.False(secondConnector.TryDecide(first, secondDecision, true));
        Assert.True(firstConnector.TryDecide(first, firstDecision, true));
        Assert.True(secondConnector.TryDecide(second, secondDecision, true));
        Assert.Null(await firstConnector.ReadAsync(second));
        Assert.Null(await secondConnector.ReadAsync(first));
        Assert.True(firstConnector.Disconnect(first.OwnerSessionId));
        Assert.False(secondConnector.Disconnect(first.OwnerSessionId));
        Assert.Null(await firstConnector.ReadAsync(first));
        Assert.Equal(GraphInboxReadStatus.Success,
            Assert.IsType<GraphInboxReadResult>(await secondConnector.ReadAsync(second)).Status);

        MicrosoftInboxConnector Create(MicrosoftInboxAccount profile, List<MicrosoftInboxAccount> acquisitions) =>
            new(new Acquirer((selected, _) =>
            {
                acquisitions.Add(selected);
                return Task.FromResult<MicrosoftInboxAttestation?>(Attest(selected));
            }), _internet, profile.OwnerSessionId, _client, ownerOptedIn: true,
                testTransport: () => new Handler((_, _) => Task.FromResult(Reply())));
    }

    [Fact]
    public async Task Only_the_twice_approved_exact_client_and_account_can_read_the_bounded_inbox()
    {
        MicrosoftInboxAccount account = Account();
        int acquisitions = 0, sends = 0;
        using var connector = new MicrosoftInboxConnector(new Acquirer((selected, _) =>
        {
            acquisitions++;
            Assert.Equal(account, selected);
            return Task.FromResult<MicrosoftInboxAttestation?>(Attest(selected));
        }), _internet, account.OwnerSessionId, _client, ownerOptedIn: true, testTransport: () => new Handler((request, _) =>
        {
            sends++;
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("https://graph.microsoft.com/v1.0/me/mailFolders/inbox/messages?$top=25&$select=id,subject,receivedDateTime",
                request.RequestUri!.OriginalString);
            Assert.Equal(FixtureBearer, request.Headers.Authorization?.Parameter);
            Assert.Null(request.Content);
            return Task.FromResult(Reply());
        }));

        Assert.Null(connector.TryCreateAcquisitionPrompt(account with { ClientId = Guid.NewGuid() }));
        Assert.Null(await connector.ReadAsync(account));
        var prompt = Assert.IsType<MicrosoftInboxAcquisitionPrompt>(connector.TryCreateAcquisitionPrompt(account));
        Assert.Equal(0, acquisitions);
        Assert.Null(await connector.PrepareAsync(account with { ClientId = Guid.NewGuid() }, prompt.IntentId, true));
        Guid decision = Assert.IsType<Guid>(await connector.PrepareAsync(account, prompt.IntentId, true));
        Assert.Equal(1, acquisitions);
        Assert.Null(await connector.ReadAsync(account));
        Assert.False(connector.TryDecide(account with { OwnerSessionId = Guid.NewGuid() }, decision, true));
        Assert.True(connector.TryDecide(account, decision, true));
        Assert.Null(await connector.ReadAsync(account with { OwnerSessionId = Guid.NewGuid() }));
        Assert.Null(await connector.ReadAsync(account with { AccountObjectId = Guid.NewGuid() }));
        Assert.Null(await connector.ReadAsync(account with { ClientId = Guid.NewGuid() }));
        Assert.Equal(0, sends);

        var result = Assert.IsType<GraphInboxReadResult>(await connector.ReadAsync(account));
        Assert.Equal(GraphInboxReadStatus.Success, result.Status);
        Assert.Equal("Fixture subject", Assert.Single(result.Messages).Subject);
        Assert.Equal(1, sends);
        Assert.False(connector.Disconnect(Guid.NewGuid()));
        Assert.True(connector.Disconnect(account.OwnerSessionId));
        Assert.Null(await connector.ReadAsync(account));
        Assert.Equal(1, sends);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Disconnect_or_offline_suppresses_late_transport_and_does_not_restore_the_grant(bool disconnect)
    {
        MicrosoftInboxAccount account = Account();
        var entered = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var late = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var connector = new MicrosoftInboxConnector(
            new Acquirer((selected, _) => Task.FromResult<MicrosoftInboxAttestation?>(Attest(selected))),
            _internet, account.OwnerSessionId, _client, ownerOptedIn: true, testTransport: () => new Handler((_, ct) =>
            {
                entered.SetResult(ct);
                return late.Task; // A provider that ignores cancellation must still not publish.
            }));
        var prompt = Assert.IsType<MicrosoftInboxAcquisitionPrompt>(connector.TryCreateAcquisitionPrompt(account));
        Guid decision = Assert.IsType<Guid>(await connector.PrepareAsync(account, prompt.IntentId, true));
        Assert.True(connector.TryDecide(account, decision, true));

        Task<GraphInboxReadResult?> read = connector.ReadAsync(account);
        try
        {
            CancellationToken transport = await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (disconnect) Assert.True(connector.Disconnect(account.OwnerSessionId));
            else _internet.SetEnabled(false);
            Assert.Null(await read.WaitAsync(TimeSpan.FromSeconds(5)));
            var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using (transport.Register(() => { cancelled.TrySetResult(); }))
                await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
            _internet.SetEnabled(true);
            Assert.Null(await connector.ReadAsync(account));
        }
        finally { late.TrySetResult(Reply()); }
    }

    private MicrosoftInboxAccount Account()
    {
        Guid tenant = Guid.NewGuid();
        return new(Guid.NewGuid(), tenant, Guid.NewGuid(), "fixture-home",
            $"https://login.microsoftonline.com/{tenant:D}/v2.0") { ClientId = _client };
    }

    private static MicrosoftInboxAttestation Attest(MicrosoftInboxAccount account) =>
        new(account, true, MicrosoftGraphInboxGrant.GlobalAudience, MicrosoftGraphInboxGrant.BasicScope,
            DateTimeOffset.UtcNow.AddMinutes(2), FixtureBearer);

    private static HttpResponseMessage Reply() => new(HttpStatusCode.OK)
    {
        Content = JsonContent.Create(new { value = new[] { new
            { id = "fixture-message", subject = "Fixture subject", receivedDateTime = "2026-01-01T12:00:00Z" } } })
    };

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private sealed class Acquirer(Func<MicrosoftInboxAccount, CancellationToken, Task<MicrosoftInboxAttestation?>> acquire)
        : IMicrosoftInboxTrustedAcquirer
    {
        public Task<MicrosoftInboxAttestation?> AcquireAsync(MicrosoftInboxAccount account, CancellationToken ct) => acquire(account, ct);
    }

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => send(request, ct);
    }
}
