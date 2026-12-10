using System.ComponentModel;
using System.Diagnostics;

namespace PaRuX.Server.ContextGraph;

internal interface IPythonDeclarationSource : IDisposable
{
    bool IsAvailable { get; }
    IReadOnlyList<PythonSyntaxProtocol.Declaration>? TryRead(byte[] bytes, CancellationToken ct);
}


/// <summary>One optional PaRuX-managed parser per indexing pass. No configured executable,
/// repository working directory, PATH lookup, project module or shell is allowed.
/// The trusted parser does not run workspace code; this is not an OS sandbox.</summary>
internal sealed class PythonSyntaxProcess : IPythonDeclarationSource
{
    private readonly PythonSyntaxPack _pack;
    private readonly Process _process;
    private readonly GamingChildLease _gaming;
    private readonly CancellationToken _indexCancellation;
    private readonly PythonSyntaxSession _session;
    private readonly Task _errorDrain;
    private bool _failed;
    private bool _disposed;

    private PythonSyntaxProcess(PythonSyntaxPack pack, Process process, GamingChildLease gaming,
        CancellationToken indexCancellation)
    {
        _pack = pack;
        _process = process;
        _gaming = gaming;
        _indexCancellation = indexCancellation;
        _session = new PythonSyntaxSession(process.StandardInput.BaseStream, process.StandardOutput.BaseStream, expectedMinor: 15);
        // Diagnostics may include host paths. Do not retain or transmit them.
        _errorDrain = process.StandardError.BaseStream.CopyToAsync(Stream.Null, 8192);
    }

    internal static PythonSyntaxProcess? TryStart(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // Refuse Gaming before touching even the optional parser pack. The actual start
        // still checks admission atomically with ownership registration.
        GamingChildScope? scope = GamingChildGate.Ambient;
        long ticket = scope?.Capture() ?? 0;
        using var preparation = scope is null ? null
            : CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, scope.Token);
        PythonSyntaxPack? pack = null;
        Process? process = null;
        GamingChildLease? gaming = null;
        try
        {
            pack = PythonSyntaxPack.TryOpenAppPack(preparation?.Token ?? cancellationToken);
            SyntaxParserGaming.CheckPreparation(scope, ticket, cancellationToken);
            if (pack is null) return null;
            string systemDirectory = Environment.SystemDirectory;
            if (!Path.IsPathFullyQualified(systemDirectory)) return null;
            var start = CreateStartInfo(pack.Executable, pack.Worker, systemDirectory);
            start.Environment["SystemRoot"] = Path.GetDirectoryName(systemDirectory);
            process = new Process { StartInfo = start };
            gaming = GamingChildGate.StartOwned(process, cancellationToken, scope);
            SyntaxParserGaming.CheckPreparation(scope, ticket, cancellationToken);
            SyntaxParserGaming.Check(gaming, cancellationToken, cancellationToken);
            var owned = new PythonSyntaxProcess(pack, process, gaming, cancellationToken);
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
    // lets tests verify the exact arguments and absence of inherited settings.
    internal static ProcessStartInfo CreateStartInfo(string executable, string worker, string workingDirectory)
    {
        var start = new ProcessStartInfo(executable)
        {
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        start.Environment.Clear();
        start.ArgumentList.Add("-I");
        start.ArgumentList.Add("-S");
        start.ArgumentList.Add("-B");
        start.ArgumentList.Add(worker);
        return start;
    }

    public bool IsAvailable => !_failed && !_disposed;

    public IReadOnlyList<PythonSyntaxProtocol.Declaration>? TryRead(byte[] bytes, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (_disposed) return null;
        SyntaxParserGaming.Check(_gaming, _indexCancellation, ct);
        if (!IsAvailable || PythonSyntaxProtocol.DecodeSource(bytes) is not { } source) return null;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct, _gaming.Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(4)); // Includes first-request parser initialization.
        Task<PythonSyntaxProtocol.Reply> exchange = _session.ReadDeclarationsAsync(source, deadline.Token);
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

/// <summary>Shared lifetime rules for the two pinned, inert syntax parser processes.</summary>
internal static class SyntaxParserGaming
{
    internal static void CheckPreparation(GamingChildScope? scope, long ticket, CancellationToken caller)
    {
        caller.ThrowIfCancellationRequested();
        if (scope is not null && (scope.IsClosed || !scope.IsCurrent(ticket)))
            throw scope.Refusal();
    }

    internal static void Check(GamingChildLease gaming, CancellationToken index, CancellationToken request)
    {
        request.ThrowIfCancellationRequested();
        index.ThrowIfCancellationRequested();
        gaming.ThrowIfGamingInterrupted();
        gaming.Token.ThrowIfCancellationRequested();
    }

    internal static bool Stop(Process process)
    {
        try
        {
            if (process.HasExited) return true;
            process.Kill(entireProcessTree: false);
            return process.WaitForExit(1000);
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException)
        {
            try { return process.HasExited; }
            catch (Exception inspection) when (inspection is InvalidOperationException or Win32Exception or NotSupportedException)
            { return false; }
        }
    }

    internal static void Release(Process process, GamingChildLease? gaming, IDisposable? pack)
    {
        bool confirmed = gaming is null || Stop(process);
        try { gaming?.Dispose(); }
        finally
        {
            // Do not dispose an unconfirmed, registered Process: the Gaming guard must
            // retain its exact handle for another stop/exit check.
            if (confirmed) process.Dispose();
            pack?.Dispose();
        }
    }
}
