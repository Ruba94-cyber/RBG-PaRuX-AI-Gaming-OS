# Real embedded torrent fixture: one loopback peer

From the repository root, opt in on an authorized test host with the normal
.NET test prerequisites:

```sh
PARUX_TEST_LOOPBACK_TORRENT=1 dotnet test tests/PaRuX.Server.Tests -c Release \
  --filter 'FullyQualifiedName~EmbeddedTorrentLoopbackTransferTests'
```

With PowerShell, set the same environment variable to `1` for the test
process. Without the explicit opt-in, this single fixture is reported as
skipped. The supported default production engine is unchanged.

This fixture generates an inert 40,321-byte file and a v1 torrent locally.
The seeder listens only on a dynamically chosen loopback address, the
downloader does not listen, and the fixture admits only the exact numeric
local peer. Trackers, web seeds, DHT, PEX, local discovery and port forwarding
are not used. The in-process networking factories refuse other destinations;
this is not an OS-level packet trace or an internet test.

At source `416a85bca9896a1719c81b70fcf85b446e1317a0`, the transport
received the actual seeded bytes into its managed partial file and matched
the original byte-for-byte, SHA-256
`eaa0f58cf18fd53d94805376172cef295f4e49e41f5e493cfe0d4452671af04d`.
No file was published, installed or executed. This does not verify
qBittorrent, native Windows restart recovery, or an external peer.

| Evidence scope | Result |
|---|---|
| Independent opt-in transport harness, 3 consecutive runs | 20 PASS / 0 FAIL / 0 SKIP each |
| Independent default environment | 19 PASS / 0 FAIL / 1 explicit opt-in SKIP |
| Integrated Release Linux test selection including texture fixes | 103 PASS / 0 FAIL / 1 native texture SKIP |
| Independent first opt-in TRX SHA-256 | `77431f008b61ccea61aa0f2bf8c5542000dbc804ffc5c7e20ebf92fb71211ad4` |
| Integrated selection TRX SHA-256 | `05f2df785e7c85a06f61a0a54213682c28b9fe58a71fd18339d039d8ca6cf137` |
