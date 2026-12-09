using System.Text;
using PaRuX.Server.ContextGraph;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class PythonSyntaxProtocolTests
{
    [Fact]
    public void ReadsBoundedExactDeclarationsAndRelativeImports()
    {
        const string frame = """
            {"id":2,"status":"ok","pythonMinor":15,"rows":[{"kind":"class","name":"Board","scope":"","line":1,"endLine":4},{"kind":"async-function","name":"open","scope":"Board","line":2,"endLine":3},{"kind":"import","name":"helpers","scope":"Board","line":4,"endLine":4,"alias":"util","module":null,"level":1}]}
            """;
        var reply = Read(frame);
        Assert.Equal("ok", reply.Status);
        Assert.Collection(reply.Declarations!,
            row => Assert.Equal(("class", "Board", 1, 4), (row.Kind, row.Name, row.Line, row.EndLine)),
            row => Assert.Equal(("async-function", "Board"), (row.Kind, row.Scope)),
            row => Assert.Equal(("import", "helpers", "util", null, 1),
                (row.Kind, row.Name, row.Alias, row.Module, row.Level)));
    }

    [Theory]
    [InlineData("""{"id":2,"status":"syntax_error"}""", "syntax_error")]
    [InlineData("""{"id":2,"status":"limit"}""", "limit")]
    public void KeepsLimitsAndSyntaxErrorsDistinctFromEmptySuccess(string frame, string status)
    {
        var reply = Read(frame);
        Assert.Equal(status, reply.Status);
        Assert.Null(reply.Declarations);
    }

    [Theory]
    [InlineData("""{"id":1,"status":"syntax_error"}""")]
    [InlineData("""{"id":2,"status":"limit","extra":"untrusted"}""")]
    [InlineData("""{"id":2,"id":2,"status":"syntax_error"}""")]
    [InlineData("""{"id":2,"status":"ok","pythonMinor":12,"rows":[]}""")]
    [InlineData("""{"id":2,"status":"ok","pythonMinor":15,"rows":[]}{}""")]
    [InlineData("""{"id":2,"status":"ok","pythonMinor":15,"rows":[{"kind":"class","name":"A","scope":"","line":2,"endLine":6}]}""")]
    [InlineData("""{"id":2,"status":"ok","pythonMinor":15,"rows":[{"kind":"import","name":"pkg","scope":"","line":1,"endLine":1,"alias":null,"module":null,"level":-1}]}""")]
    public void RejectsMismatchedOrMalformedReply(string frame) => Assert.Throws<InvalidDataException>(() => Read(frame));

    [Fact]
    public async Task SessionPreservesOrderedRepliesButCannotReuseAFaultedChannel()
    {
        using var input = new MemoryStream();
        using var output = new MemoryStream("""
            {"id":1,"status":"ok","pythonMinor":15,"rows":[]}
            {"id":3,"status":"limit"}
            {"id":2,"status":"ok","pythonMinor":15,"rows":[]}
            """u8.ToArray());
        var channel = new PythonSyntaxSession(input, output, 15);
        Assert.Empty((await channel.ReadDeclarationsAsync("# first", default)).Declarations!);
        await Assert.ThrowsAsync<InvalidDataException>(() => channel.ReadDeclarationsAsync("# second", default));
        long written = input.Length;
        await Assert.ThrowsAsync<InvalidDataException>(() => channel.ReadDeclarationsAsync("# third", default));
        Assert.Equal(written, input.Length);
    }

    [Theory]
    [InlineData(7)]
    [InlineData(8192)]
    public async Task Reused_input_buffer_does_not_change_returned_python_declarations(int chunkBytes)
    {
        const string frames = "{\"id\":1,\"status\":\"ok\",\"pythonMinor\":15,\"rows\":[{\"kind\":\"class\",\"name\":\"One\",\"scope\":\"\",\"line\":1,\"endLine\":1}]}\n"
            + "{\"id\":2,\"status\":\"ok\",\"pythonMinor\":15,\"rows\":[{\"kind\":\"class\",\"name\":\"Two\",\"scope\":\"\",\"line\":1,\"endLine\":1}]}\n";
        using var output = new ChunkedSyntaxMemoryStream(Encoding.UTF8.GetBytes(frames), chunkBytes);
        var channel = new PythonSyntaxSession(Stream.Null, output, 15);
        var one = await channel.ReadDeclarationsAsync("class One: pass", default);
        var two = await channel.ReadDeclarationsAsync("class Two: pass", default);
        Assert.Equal("One", Assert.Single(one.Declarations!).Name);
        Assert.Equal("Two", Assert.Single(two.Declarations!).Name);
    }

    [Fact]
    public void RejectsUnmappableSourceAndFramesThatCannotFitJsonEscaping()
    {
        Assert.Null(PythonSyntaxProtocol.DecodeSource([0xc3, 0x28]));
        Assert.Null(PythonSyntaxProtocol.DecodeSource("a\rb"u8.ToArray()));
        Assert.Equal("a\r\nb", PythonSyntaxProtocol.DecodeSource("\uFEFFa\r\nb"u8.ToArray()));
        Assert.Null(PythonSyntaxProtocol.BuildRequest(2, new string('\0', 239999)));
    }

    [Fact]
    public void ProcessArgumentsDoNotUseShellOrInheritCallerEnvironment()
    {
        string work = Path.GetFullPath("inert-working-dir");
        string runtime = Path.Combine(work, "A Folder", "python.exe");
        string worker = Path.Combine(work, "A Folder", "worker.py");
        var start = PythonSyntaxProcess.CreateStartInfo(runtime, worker, work);
        Assert.Equal(runtime, start.FileName);
        Assert.Equal(work, start.WorkingDirectory);
        Assert.Equal(new[] { "-I", "-S", "-B", worker }, start.ArgumentList);
        Assert.False(start.UseShellExecute);
        Assert.True(start.RedirectStandardInput && start.RedirectStandardOutput && start.RedirectStandardError);
        Assert.Empty(start.Environment);
    }

    private static PythonSyntaxProtocol.Reply Read(string frame) =>
        PythonSyntaxProtocol.ReadReply(2, "one\ntwo\nthree\nfour", Encoding.UTF8.GetBytes(frame), 15);
}

internal sealed class ChunkedSyntaxMemoryStream(byte[] bytes, int chunkBytes) : MemoryStream(bytes, writable: false)
{
    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
        base.ReadAsync(buffer[..Math.Min(chunkBytes, buffer.Length)], cancellationToken);
}
