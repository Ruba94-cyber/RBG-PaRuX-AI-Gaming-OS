using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace PaRuX.Server.ContextGraph;

internal interface ITypeScriptDeclarationSource : IDisposable
{
    bool IsAvailable { get; }
    IReadOnlyList<TypeScriptSyntaxProtocol.Declaration>? TryRead(string extension, byte[] bytes, CancellationToken ct);
}


/// <summary>One optional PaRuX-managed parser per indexing pass. No configured executable,
/// repository working directory, PATH lookup, project module or shell is allowed.</summary>
internal sealed class TypeScriptSyntaxProcess : ITypeScriptDeclarationSource
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private readonly TypeScriptSyntaxPack _pack;
    private readonly Process _process;
    private readonly GamingChildLease _gaming;
    private readonly CancellationToken _indexCancellation;
    private readonly TypeScriptSyntaxSession _session;
    private readonly Task _errorDrain;
    private bool _failed;
    private bool _disposed;

    private TypeScriptSyntaxProcess(TypeScriptSyntaxPack pack, Process process, GamingChildLease gaming,
        CancellationToken indexCancellation)
    {
        _pack = pack;
        _process = process;
        _gaming = gaming;
        _indexCancellation = indexCancellation;
        _session = new TypeScriptSyntaxSession(process.StandardInput.BaseStream, process.StandardOutput.BaseStream);
        // Diagnostics may include host paths. Do not retain or transmit them.
        _errorDrain = process.StandardError.BaseStream.CopyToAsync(Stream.Null, 8192);
    }

    internal static TypeScriptSyntaxProcess? TryStart(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // Refuse Gaming before touching even the optional parser pack. The actual start
        // still checks admission atomically with ownership registration.
        GamingChildScope? scope = GamingChildGate.Ambient;
        long ticket = scope?.Capture() ?? 0;
        using var preparation = scope is null ? null
            : CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, scope.Token);
        TypeScriptSyntaxPack? pack = null;
        Process? process = null;
        GamingChildLease? gaming = null;
        try
        {
            pack = TypeScriptSyntaxPack.TryOpenAppPack(preparation?.Token ?? cancellationToken);
            SyntaxParserGaming.CheckPreparation(scope, ticket, cancellationToken);
            if (pack is null) return null;
            string systemDirectory = Environment.SystemDirectory;
            if (!Path.IsPathFullyQualified(systemDirectory)) return null;
            var start = CreateStartInfo(pack.NodePath, pack.WorkerPath, systemDirectory);
            start.Environment["SystemRoot"] = Path.GetDirectoryName(systemDirectory);
            process = new Process { StartInfo = start };
            gaming = GamingChildGate.StartOwned(process, cancellationToken, scope);
            SyntaxParserGaming.CheckPreparation(scope, ticket, cancellationToken);
            SyntaxParserGaming.Check(gaming, cancellationToken, cancellationToken);
            var owned = new TypeScriptSyntaxProcess(pack, process, gaming, cancellationToken);
            gaming = null;
            process = null;
            pack = null;
            return owned;
        }
        catch (OperationCanceledException ex) when (scope?.IsGamingInterruption(ex, cancellationToken, ticket) == true)
        {
            throw scope.Refusal(ex);
        }
        catch (Exception ex) when (ex is not UnavailableDuringGamingException
            && ex is (IOException or Win32Exception or InvalidOperationException or UnauthorizedAccessException))
        {
            SyntaxParserGaming.CheckPreparation(scope, ticket, cancellationToken);
            gaming?.ThrowIfGamingInterrupted();
            return null;
        }
        finally
        {
            if (process is not null)
                SyntaxParserGaming.Release(process, gaming, pack);
            else
                pack?.Dispose();
        }
    }

    // Package path validation is performed by TryStart. Separating this pure argument builder
    // lets the exact flags run with an explicit publisher runtime in the local test fixture.
    internal static ProcessStartInfo CreateStartInfo(string node, string worker, string workingDirectory)
    {
        var start = new ProcessStartInfo(node)
        {
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            StandardInputEncoding = StrictUtf8,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        start.Environment.Clear();
        start.ArgumentList.Add("--permission");
        start.ArgumentList.Add("--no-addons");
        start.ArgumentList.Add("--no-global-search-paths");
        start.ArgumentList.Add("--max-old-space-size=256");
        start.ArgumentList.Add("--allow-fs-read=" + worker);
        start.ArgumentList.Add("--allow-fs-read=" + Path.Combine(Path.GetDirectoryName(worker)!,
            "node_modules", "typescript", "lib", "typescript.js"));
        start.ArgumentList.Add(worker);
        return start;
    }

    public bool IsAvailable => !_failed && !_disposed && !_process.HasExited;

    public IReadOnlyList<TypeScriptSyntaxProtocol.Declaration>? TryRead(string extension, byte[] bytes, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (_disposed) return null;
        SyntaxParserGaming.Check(_gaming, _indexCancellation, ct);
        if (!IsAvailable || !TypeScriptSyntaxProtocol.SupportsExtension(extension) ||
            bytes.Length > TypeScriptSyntaxProtocol.MaximumSourceCharacters * 4 + 3) return null;
        string source;
        try
        {
            ReadOnlySpan<byte> content = bytes;
            if (content.StartsWith("\uFEFF"u8)) content = content[3..];
            source = StrictUtf8.GetString(content);
        }
        catch (DecoderFallbackException) { return null; }

        // PaRuX's line-oriented navigation doesn't split on these separators.
        if (source.Length > TypeScriptSyntaxProtocol.MaximumSourceCharacters ||
            source.AsSpan().IndexOfAny('\u2028', '\u2029') >= 0) return null;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct, _gaming.Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(4)); // Includes first-request compiler initialization.
        Task<TypeScriptSyntaxProtocol.Reply> exchange = _session.ReadDeclarationsAsync(extension, source, deadline.Token);
        try
        {
            // Some anonymous pipes do not cancel an in-flight native read. Bound the
            // waiter separately and terminate our process before releasing its lease.
            var reply = exchange.WaitAsync(deadline.Token).GetAwaiter().GetResult();
            SyntaxParserGaming.Check(_gaming, _indexCancellation, ct);
            return reply.Status == "ok" ? reply.Declarations : null;
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or InvalidOperationException or InvalidDataException)
        {
            _failed = true;
            SyntaxParserGaming.Stop(_process);
            ObserveFault(exchange);
            SyntaxParserGaming.Check(_gaming, _indexCancellation, ct);
            return null;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try
        {
            try { _process.StandardInput.Close(); }
            catch (Exception ex) when (ex is IOException or InvalidOperationException) { }
            try { _process.WaitForExit(250); }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception) { }
        }
        finally
        {
            SyntaxParserGaming.Release(_process, _gaming, _pack);
            // The no-output drain never retains data. Observe a possible broken-pipe fault.
            ObserveFault(_errorDrain);
        }
    }

    private static void ObserveFault(Task task) =>
        _ = task.ContinueWith(static failed => _ = failed.Exception,
            CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
}
