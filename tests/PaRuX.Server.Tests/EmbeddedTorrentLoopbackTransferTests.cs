using System.Net;
using System.Net.Sockets;
using System.Net.Http;
using System.Security.Cryptography;
using MonoTorrent;
using MonoTorrent.Client;
using MonoTorrent.Connections;
using MonoTorrent.Connections.Peer;
using PaRuX.Contracts;
using PaRuX.Server.Orchestration.Gaming.Downloads;
using ReusableTasks;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class EmbeddedTorrentLoopbackTransferTests
{
    private const string OptIn = "PARUX_TEST_LOOPBACK_TORRENT";

    private sealed class LoopbackPeerFactAttribute : FactAttribute
    {
        public LoopbackPeerFactAttribute()
        {
            if (!string.Equals(Environment.GetEnvironmentVariable(OptIn), "1", StringComparison.Ordinal))
                Skip = $"Set {OptIn}=1 to run the real loopback-only seeded peer fixture.";
        }
    }

    [LoopbackPeerFact]
    public async Task Local_seed_transfers_inert_payload_into_the_managed_part_file()
    {
        string root = Directory.CreateTempSubdirectory("parux-real-peer-").FullName;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        CancellationToken ct = deadline.Token;
        try
        {
            string seed = Directory.CreateDirectory(Path.Combine(root, "seed")).FullName;
            string download = Directory.CreateDirectory(Path.Combine(root, "download")).FullName;
            string sourceFile = Path.Combine(seed, "inert-fixture.bin");
            byte[] payload = Enumerable.Range(0, 40_321).Select(i => (byte)(i % 233)).ToArray();
            await File.WriteAllBytesAsync(sourceFile, payload, ct);
            string metafile = Path.Combine(root, "local-fixture.torrent");
            var creator = new TorrentCreator(TorrentType.V1Only);
            await creator.CreateAsync(new TorrentFileSource(sourceFile), metafile, ct);
            Torrent metadata = await Torrent.LoadAsync(metafile).WaitAsync(ct);
            Assert.Empty(metadata.AnnounceUrls);
            Assert.Empty(metadata.HttpSeeds);

            TorrentSettings torrentSettings = new TorrentSettingsBuilder { AllowDht = false, AllowPeerExchange = false }.ToSettings();
            var seederConnector = new GuardedConnector(null);
            var seederListen = new IPEndPoint(IPAddress.Loopback, 0);
            IPeerConnectionListener? actualListener = null;
            Factories seedFactories = ConfinedFactories(seederConnector)
                .WithPeerConnectionListenerCreator(endpoint =>
                {
                    Assert.Equal(seederListen, endpoint);
                    Assert.Null(actualListener);
                    return actualListener = new PeerConnectionListener(endpoint);
                });
            using var seeder = new ClientEngine(Confine(new EngineSettingsBuilder
            {
                CacheDirectory = Path.Combine(root, "seed-cache")
            }.ToSettings(), seederListen), seedFactories);
            TorrentManager seedManager = await seeder.AddAsync(metadata, seed, torrentSettings).WaitAsync(ct);
            try
            {
                await seedManager.StartAsync().WaitAsync(ct);
                while (seedManager.State != TorrentState.Seeding)
                {
                    Assert.NotEqual(TorrentState.Error, seedManager.State);
                    await Task.Delay(30, ct);
                }
                Assert.True(seedManager.Complete);
                var allowed = Assert.IsType<IPEndPoint>(Assert.IsAssignableFrom<IPeerConnectionListener>(actualListener).LocalEndPoint);
                Assert.Equal(IPAddress.Loopback, allowed.Address);
                Assert.NotEqual(0, allowed.Port);

                var connector = new GuardedConnector(allowed);
                var fixture = new EmbeddedTorrentTransport.PeerTransferFixture(
                    settings => new ClientEngine(Confine(settings, null),
                        ConfinedFactories(connector)
                            .WithPeerConnectionListenerCreator(_ => throw new InvalidOperationException("The downloader must not listen."))),
                    torrentSettings,
                    async manager =>
                    {
                        var peerUri = new UriBuilder("ipv4", allowed.Address.ToString(), allowed.Port).Uri;
                        Assert.True(await manager.AddPeerAsync(new PeerInfo(peerUri)).WaitAsync(ct));
                    });
                using var transport = new EmbeddedTorrentTransport(() => false, Path.Combine(root, "download-cache"), fixture);
                GameTorrentFile selected = GameDownloadSourceValidator.ValidateTorrentFile(metafile);
                var job = new GameDownloadJob
                {
                    Id = Guid.NewGuid().ToString("N"),
                    Kind = GameDownloadKinds.TorrentFile,
                    Directory = download,
                    FileName = "managed-fixture.bin",
                    Source = "torrent-file/synthetic-loopback",
                    Target = selected.FullPath,
                    InfoHash = selected.InfoHashHex
                };
                long reportedBytes = -1;
                var transfer = new GameDownloadTransferContext
                {
                    Job = job, GamingActive = () => false,
                    FreeBytes = _ => long.MaxValue, MaxFileBytes = 1024 * 1024,
                    Throttle = (_, _) => Task.CompletedTask,
                    Report = (current, _) => reportedBytes = current,
                    UserCancelled = () => false
                };
                Assert.False(File.Exists(job.PartPath));
                Assert.False(Directory.Exists(EmbeddedTorrentTransport.StagingPath(job)));
                await ((IGameDownloadTransport)transport).FetchAsync(transfer, ct);
                byte[] received = await File.ReadAllBytesAsync(job.PartPath, ct);
                Assert.Equal(payload, received);
                Assert.Equal(SHA256.HashData(payload), SHA256.HashData(received));
                Assert.Equal(payload.LongLength, reportedBytes);
                Assert.True(connector.PermittedAttempts > 0);
                Assert.Equal(0, connector.BlockedAttempts);
                Assert.Equal(0, seederConnector.PermittedAttempts);
                Assert.Equal(0, seederConnector.BlockedAttempts);
                Assert.False(File.Exists(job.FinalPath)); // transport is not a publisher or installer
                Assert.False(Directory.Exists(EmbeddedTorrentTransport.StagingPath(job)));
                Assert.Null(job.ExternalId);
            }
            finally
            {
                await seedManager.StopAsync(TimeSpan.FromSeconds(3)).WaitAsync(TimeSpan.FromSeconds(5));
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static Factories ConfinedFactories(GuardedConnector connector) =>
        Factories.Default
            .WithSocketConnectorCreator(() => connector)
            .WithPeerConnectionCreator("ipv4", connector.CreatePeerConnection)
            .WithPeerConnectionCreator("ipv6", connector.CreatePeerConnection)
            .WithDhtListenerCreator(_ => throw new InvalidOperationException("The fixture must not bind DHT."))
            .WithHttpClientCreator(_ => new HttpClient(new DisabledHttpHandler()))
            .WithTrackerCreator("udp", _ => throw new InvalidOperationException("The fixture must not use a UDP tracker."));

    private sealed class DisabledHttpHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("The fixture must not make HTTP requests.");
    }

    private static EngineSettings Confine(EngineSettings template, IPEndPoint? listen) =>
        new EngineSettingsBuilder(template)
        {
            AllowPortForwarding = false,
            AllowLocalPeerDiscovery = false,
            AutoSaveLoadDhtCache = false,
            AutoSaveLoadFastResume = false,
            AutoSaveLoadMagnetLinkMetadata = false,
            DhtEndPoint = null,
            ListenEndPoints = listen is null ? new() : new() { ["ipv4"] = listen },
            ReportedListenEndPoints = new()
        }.ToSettings();

    private sealed class GuardedConnector(IPEndPoint? allowed) : ISocketConnector
    {
        private readonly ISocketConnector _inner = Factories.Default.CreateSocketConnector();
        private int _permitted;
        private int _blocked;
        internal int PermittedAttempts => Volatile.Read(ref _permitted);
        internal int BlockedAttempts => Volatile.Read(ref _blocked);

        public ReusableTask<Socket> ConnectAsync(Uri uri, CancellationToken cancellationToken)
        {
            Check(uri);
            return _inner.ConnectAsync(uri, cancellationToken);
        }

        internal IPeerConnection CreatePeerConnection(Uri uri)
        {
            Check(uri);
            return Factories.Default.CreatePeerConnection(uri)
                ?? throw new InvalidOperationException("The fixture has no connection factory for its loopback peer.");
        }

        private void Check(Uri uri)
        {
            if (allowed is null || uri.Scheme != "ipv4" || !IPAddress.TryParse(uri.Host, out IPAddress? address) ||
                !address.Equals(allowed.Address) || uri.Port != allowed.Port)
            {
                Interlocked.Increment(ref _blocked);
                throw new InvalidOperationException("Unexpected peer endpoint; no connection attempted.");
            }
            Interlocked.Increment(ref _permitted);
        }
    }
}
