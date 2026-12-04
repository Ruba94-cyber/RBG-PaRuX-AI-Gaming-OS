using System.Buffers.Binary;
using System.Text;
using PaRuX.Server.Benchmarking;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CoreBenchmarkBootstrapFrameTests
{
    private static readonly Guid Nonce = new("00112233-4455-6677-8899-aabbccddeeff");
    private const int Pid = 417;
    private const long CreationTicks = 638505000000000000;
    private const int Port = 50732;
    private static readonly byte[] InertToken = "fictional fixture only 123456789"u8.ToArray();

    [Fact]
    public async Task Round_trip_commits_exact_wire_identity_and_opaque_token_only_at_EOF()
    {
        byte[] wire = await WriteFixture();
        Assert.Equal(67, wire.Length);
        Assert.Equal("PRXB\x01"u8.ToArray(), wire[..5]);
        Assert.Equal(Convert.FromHexString("00112233445566778899AABBCCDDEEFF"), wire[5..21]);
        Assert.Equal(Pid, BinaryPrimitives.ReadInt32LittleEndian(wire.AsSpan(21)));
        Assert.Equal(CreationTicks, BinaryPrimitives.ReadInt64LittleEndian(wire.AsSpan(25)));
        Assert.Equal((ushort)Port, BinaryPrimitives.ReadUInt16LittleEndian(wire.AsSpan(33)));
        using var source = new MemoryStream(wire, writable: false);
        using var secret = await CoreBenchmarkBootstrapFrame.ReadAsync(source, Nonce, Pid, CreationTicks, default);
        Assert.Equal((ushort)Port, secret.LoopbackPort);

        byte[] copy = new byte[32];
        secret.CopyTokenTo(copy);
        Assert.Equal(InertToken, copy);
        Assert.Equal("Core benchmark bootstrap (redacted)", secret.ToString());
        Assert.DoesNotContain(Encoding.ASCII.GetString(InertToken), secret.ToString());
        secret.Dispose();
        Assert.Throws<ObjectDisposedException>(() => secret.CopyTokenTo(copy));
    }

    [Theory]
    [InlineData("nonce")]
    [InlineData("pid")]
    [InlineData("creation")]
    public async Task Stale_or_wrong_expected_identity_returns_no_token(string mismatch)
    {
        using var source = new MemoryStream(await WriteFixture(), writable: false);
        Guid nonce = mismatch == "nonce" ? new Guid("11112233-4455-6677-8899-aabbccddeeff") : Nonce;
        int pid = mismatch == "pid" ? Pid + 1 : Pid;
        long ticks = mismatch == "creation" ? CreationTicks - 1 : CreationTicks;
        var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            CoreBenchmarkBootstrapFrame.ReadAsync(source, nonce, pid, ticks, default));
        AssertSafeError(error);
    }

    [Theory]
    [InlineData("wrong-version")]
    [InlineData("length-short")]
    [InlineData("length-extra")]
    [InlineData("port-zero")]
    [InlineData("token-zero")]
    public async Task Invalid_or_nonterminal_wire_never_returns_a_partial_secret(string variation)
    {
        byte[] wire = await WriteFixture();
        switch (variation)
        {
            case "wrong-version": wire[4] = 2; break;
            case "length-short": wire = wire[..^1]; break;
            case "length-extra": wire = [.. wire, 0]; break;
            case "port-zero": wire.AsSpan(33, 2).Clear(); break;
            case "token-zero": wire.AsSpan(35).Clear(); break;
            default: throw new ArgumentOutOfRangeException(nameof(variation));
        }
        using var source = new MemoryStream(wire, writable: false);
        var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            CoreBenchmarkBootstrapFrame.ReadAsync(source, Nonce, Pid, CreationTicks, default));
        AssertSafeError(error);
    }

    [Fact]
    public async Task Missing_or_out_of_range_fields_are_not_written()
    {
        using var output = new MemoryStream();
        foreach (var input in new[]
        {
            (Nonce: Guid.Empty, Pid, CreationTicks, Port, Token: InertToken),
            (Nonce, Pid: 0, CreationTicks, Port, Token: InertToken),
            (Nonce, Pid, CreationTicks: DateTime.MaxValue.Ticks + 1, Port, Token: InertToken),
            (Nonce, Pid, CreationTicks, Port: 65536, Token: InertToken),
            (Nonce, Pid, CreationTicks, Port, Token: new byte[31])
        })
        {
            var error = await Assert.ThrowsAsync<InvalidDataException>(() => CoreBenchmarkBootstrapFrame.WriteAsync(
                output, input.Nonce, input.Pid, input.CreationTicks, input.Port, input.Token, default));
            AssertSafeError(error);
            Assert.Equal(0L, output.Length);
        }
    }

    [Fact]
    public async Task Cancellation_before_write_and_during_EOF_probe_withholds_output_and_secret()
    {
        using var stop = new CancellationTokenSource();
        using var destination = new MemoryStream();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => CoreBenchmarkBootstrapFrame.WriteAsync(
            destination, Nonce, Pid, CreationTicks, Port, InertToken, new CancellationToken(canceled: true)));
        Assert.Equal(0L, destination.Length);

        using var source = new CancelAtEof(await WriteFixture(), stop);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            CoreBenchmarkBootstrapFrame.ReadAsync(source, Nonce, Pid, CreationTicks, stop.Token));
        Assert.True(stop.IsCancellationRequested);
    }

    [Fact]
    public async Task Transport_message_is_not_propagated()
    {
        using var source = new BrokenInput(Encoding.ASCII.GetString(InertToken));
        var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            CoreBenchmarkBootstrapFrame.ReadAsync(source, Nonce, Pid, CreationTicks, default));
        AssertSafeError(error);
    }

    private static void AssertSafeError(InvalidDataException error)
    {
        Assert.Equal("Invalid benchmark bootstrap frame.", error.Message);
        Assert.Null(error.InnerException);
        Assert.DoesNotContain(Encoding.ASCII.GetString(InertToken), error.ToString());
    }

    private static async Task<byte[]> WriteFixture()
    {
        Assert.Equal(CoreBenchmarkBootstrapFrame.TokenBytes, InertToken.Length);
        using var buffer = new MemoryStream();
        await CoreBenchmarkBootstrapFrame.WriteAsync(buffer, Nonce, Pid, CreationTicks, Port, InertToken, default);
        return buffer.ToArray();
    }

    private sealed class CancelAtEof(byte[] wire, CancellationTokenSource stop) : MemoryStream(wire, writable: false)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Position == Length) stop.Cancel();
            return base.ReadAsync(buffer, cancellationToken);
        }
    }

    private sealed class BrokenInput(string transportMessage) : MemoryStream
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => ValueTask.FromException<int>(new IOException(transportMessage));
    }
}
