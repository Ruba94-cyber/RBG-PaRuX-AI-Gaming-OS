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
    private readonly PythonSyntaxSession _session;
    private readonly Task _errorDrain;
    private bool _failed;
    private bool _disposed;

    private PythonSyntaxProcess(PythonSyntaxPack pack, Process process)
    {
        _pack = pack;
        _process = process;
        _session = new PythonSyntaxSession(process.StandardInput.BaseStream, process.StandardOutput.BaseStream, expectedMinor: 15);
        // Diagnostics may include host paths. Do not retain or transmit them.
        _errorDrain = process.StandardError.BaseStream.CopyToAsync(Stream.Null, 8192);
    }

    internal static PythonSyntaxProcess? TryStart(CancellationToken cancellationToken)
    {
        PythonSyntaxPack? pack = PythonSyntaxPack.TryOpenAppPack(cancellationToken);
        if (pack is null) return null;
        Process? process = null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            string systemDirectory = Environment.SystemDirectory;
            if (!Path.IsPathFullyQualified(systemDirectory)) return null;
            var start = CreateStartInfo(pack.Executable, pack.Worker, systemDirectory);
            start.Environment["SystemRoot"] = Path.GetDirectoryName(systemDirectory);
            process = Process.Start(start);
            if (process is null) return null;
            cancellationToken.ThrowIfCancellationRequested();
            var owned = new PythonSyntaxProcess(pack, process);
            process = null;
            pack = null;
            return owned;
        }
        catch (Exception ex) when (ex is IOException or Win32Exception or InvalidOperationException or UnauthorizedAccessException)
        {
            return null;
        }
        finally
        {
            if (process is not null)
            {
                StopOwnedProcess(process);
                process.Dispose();
            }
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
        if (!IsAvailable || PythonSyntaxProtocol.DecodeSource(bytes) is not { } source) return null;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(4)); // Includes first-request parser initialization.
        Task<PythonSyntaxProtocol.Reply> exchange = _session.ReadDeclarationsAsync(source, deadline.Token);
        try
        {
            // Some anonymous pipes do not cancel an in-flight native read. Bound the
            // waiter separately and terminate our process before releasing its lease.
            var reply = exchange.WaitAsync(deadline.Token).GetAwaiter().GetResult();
            ct.ThrowIfCancellationRequested();
            return reply.Status == "ok" ? reply.Declarations : null;
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or InvalidOperationException or InvalidDataException)
        {
            _failed = true;
            StopOwnedProcess(_process);
            ObserveFault(exchange);
            ct.ThrowIfCancellationRequested();
            return null;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try
        {
            try { _process.StandardInput.Close(); } catch (IOException) { }
            if (!_process.WaitForExit(250)) StopOwnedProcess(_process);
        }
        finally
        {
            _process.Dispose();
            _pack.Dispose();
            // The no-output drain never retains data. Observe a possible broken-pipe fault.
            ObserveFault(_errorDrain);
        }
    }

    private static void ObserveFault(Task task) =>
        _ = task.ContinueWith(static failed => _ = failed.Exception,
            CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

    private static void StopOwnedProcess(Process child)
    {
        try
        {
            if (!child.HasExited)
            {
                child.Kill(entireProcessTree: false); // Only the pinned, inert parser process is owned here.
                child.WaitForExit(1000);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException) { }
    }
}
