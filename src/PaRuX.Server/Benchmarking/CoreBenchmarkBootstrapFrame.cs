using System.Buffers.Binary;
using System.Security.Cryptography;

namespace PaRuX.Server.Benchmarking;

/// <summary>
/// A one-shot frame for a future private benchmark channel. A matching frame does not authenticate
/// its sender: the supervisor must independently hold the started Windows process and attest the
/// connected peer. No transport, process, URL, environment, or on-disk fallback is created here.
/// </summary>
internal static class CoreBenchmarkBootstrapFrame
{
    // PRXB V1: magic/version, 16 opaque nonce bytes (Guid big-endian), int32 LE positive PID,
    // int64 LE positive UTC DateTime ticks from process creation, uint16 LE nonzero port,
    // exactly 32 opaque token bytes, and EOF. The port names only the numeric loopback endpoint.
    private static ReadOnlySpan<byte> Preamble => "PRXB\x01"u8;
    private const int NonceOffset = 5, NonceBytes = 16;
    private const int ProcessIdOffset = NonceOffset + NonceBytes;
    private const int CreationTicksOffset = ProcessIdOffset + sizeof(int);
    private const int PortOffset = CreationTicksOffset + sizeof(long);
    private const int TokenOffset = PortOffset + sizeof(ushort);
    internal const int TokenBytes = 32;
    internal const int FrameBytes = TokenOffset + TokenBytes;

    /// <summary>Writes one frame; the caller owns the streams and must close its writer to signal EOF.</summary>
    internal static async Task WriteAsync(Stream destination, Guid nonce, int processId, long creationUtcTicks,
        int port, ReadOnlyMemory<byte> token, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(destination);
        cancellationToken.ThrowIfCancellationRequested();
        if (!IsIdentityValid(nonce, processId, creationUtcTicks) || port is <= 0 or > ushort.MaxValue ||
            token.Length != TokenBytes)
            throw Invalid();

        byte[] frame = new byte[FrameBytes];
        try
        {
            Encode(frame, nonce, processId, creationUtcTicks, port, token.Span);
            cancellationToken.ThrowIfCancellationRequested();
            await destination.WriteAsync(frame, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
        }
        catch (Exception ex) when (IsTransportFailure(ex))
        {
            // Never propagate transport details or attach an inner exception to the receipt.
            cancellationToken.ThrowIfCancellationRequested();
            throw Invalid();
        }
        finally { CryptographicOperations.ZeroMemory(frame); }
    }

    /// <summary>
    /// Returns a disposable token lease only on exact framing, expected launch identity and EOF.
    /// The caller must supply an independent deadline and own cleanup of the private transport.
    /// </summary>
    internal static async Task<CoreBenchmarkBootstrapSecret> ReadAsync(Stream source, Guid expectedNonce,
        int expectedProcessId, long expectedCreationUtcTicks, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        cancellationToken.ThrowIfCancellationRequested();
        if (!IsIdentityValid(expectedNonce, expectedProcessId, expectedCreationUtcTicks)) throw Invalid();

        byte[] frame = new byte[FrameBytes];
        byte[] eof = new byte[1];
        try
        {
            await source.ReadExactlyAsync(frame, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            ushort port = Validate(frame, expectedNonce, expectedProcessId, expectedCreationUtcTicks);
            if (await source.ReadAsync(eof, cancellationToken).ConfigureAwait(false) != 0) throw Invalid();
            cancellationToken.ThrowIfCancellationRequested();
            return new(port, frame.AsSpan(TokenOffset));
        }
        catch (Exception ex) when (IsTransportFailure(ex))
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw Invalid();
        }
        finally
        {
            CryptographicOperations.ZeroMemory(frame);
            CryptographicOperations.ZeroMemory(eof);
        }
    }

    private static void Encode(Span<byte> frame, Guid nonce, int processId, long creationUtcTicks, int port,
        ReadOnlySpan<byte> token)
    {
        Preamble.CopyTo(frame);
        if (!nonce.TryWriteBytes(frame.Slice(NonceOffset, NonceBytes), bigEndian: true, out int written) ||
            written != NonceBytes)
            throw Invalid();
        BinaryPrimitives.WriteInt32LittleEndian(frame[ProcessIdOffset..], processId);
        BinaryPrimitives.WriteInt64LittleEndian(frame[CreationTicksOffset..], creationUtcTicks);
        BinaryPrimitives.WriteUInt16LittleEndian(frame[PortOffset..], (ushort)port);
        token.CopyTo(frame[TokenOffset..]);
        if (!IsTokenPresent(frame[TokenOffset..])) throw Invalid();
    }

    private static ushort Validate(ReadOnlySpan<byte> frame, Guid expectedNonce, int expectedProcessId,
        long expectedCreationUtcTicks)
    {
        if (!frame[..NonceOffset].SequenceEqual(Preamble) ||
            new Guid(frame.Slice(NonceOffset, NonceBytes), bigEndian: true) != expectedNonce ||
            BinaryPrimitives.ReadInt32LittleEndian(frame[ProcessIdOffset..]) != expectedProcessId ||
            BinaryPrimitives.ReadInt64LittleEndian(frame[CreationTicksOffset..]) != expectedCreationUtcTicks ||
            !IsTokenPresent(frame[TokenOffset..]))
            throw Invalid();

        ushort port = BinaryPrimitives.ReadUInt16LittleEndian(frame[PortOffset..]);
        return port == 0 ? throw Invalid() : port;
    }

    private static bool IsIdentityValid(Guid nonce, int processId, long creationUtcTicks) =>
        nonce != Guid.Empty && processId > 0 && creationUtcTicks > 0 && creationUtcTicks <= DateTime.MaxValue.Ticks;

    private static bool IsTokenPresent(ReadOnlySpan<byte> token)
    {
        int combined = 0;
        foreach (byte value in token) combined |= value;
        return combined != 0;
    }

    private static bool IsTransportFailure(Exception ex) => ex is IOException or ObjectDisposedException or
        NotSupportedException or OperationCanceledException;

    private static InvalidDataException Invalid() => new("Invalid benchmark bootstrap frame.");
}

/// <summary>
/// Owns the returned bytes. Its string representation is constant. The caller owns and must erase
/// any destination it copies the token into with this lease.
/// </summary>
internal sealed class CoreBenchmarkBootstrapSecret : IDisposable
{
    private readonly object _gate = new();
    private byte[]? _token;

    internal CoreBenchmarkBootstrapSecret(ushort loopbackPort, ReadOnlySpan<byte> token)
    {
        LoopbackPort = loopbackPort;
        _token = token.ToArray();
    }

    internal ushort LoopbackPort { get; }

    internal void CopyTokenTo(Span<byte> destination)
    {
        if (destination.Length != CoreBenchmarkBootstrapFrame.TokenBytes)
            throw new ArgumentException("Expected an exact-size token destination.", nameof(destination));
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_token is null, this);
            _token.AsSpan().CopyTo(destination);
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_token is null) return;
            CryptographicOperations.ZeroMemory(_token);
            _token = null;
        }
    }

    public override string ToString() => "Core benchmark bootstrap (redacted)";
}
