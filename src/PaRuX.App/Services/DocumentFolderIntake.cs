using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using PaRuX.Contracts;

namespace PaRuX.Services;

/// <summary>The Core refused to add a folder: <see cref="Code"/> is "sensitive_blocked" or "consent_required".</summary>
public sealed class SensitiveFolderException : Exception
{
    public string Code { get; }
    public SensitiveFolderException(string code, string message) : base(message) { Code = code; }
}

/// <summary>One explicit folder picker or drop, scoped to its exact visible Documents visit.</summary>
internal sealed class DocumentFolderIntakeVisit
{
    private Lease? _active;

    internal Lease? Begin(Func<bool> visible)
    {
        if (_active is not null || !visible()) return null;
        return _active = new Lease(this, visible);
    }

    internal void Retire()
    {
        Lease? prior = _active;
        _active = null;
        prior?.Cancel();
    }

    internal sealed class Lease : IDisposable
    {
        private readonly DocumentFolderIntakeVisit _owner;
        private readonly Func<bool> _visible;
        private readonly CancellationTokenSource _source = new();
        private bool _disposed;
        internal CancellationToken Token { get; }

        internal Lease(DocumentFolderIntakeVisit owner, Func<bool> visible)
        {
            _owner = owner;
            _visible = visible;
            Token = _source.Token;
        }

        internal bool IsCurrent() => ReferenceEquals(_owner._active, this)
            && !Token.IsCancellationRequested && _visible();

        internal void Cancel()
        {
            try { _source.Cancel(); }
            catch (AggregateException) { }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            if (ReferenceEquals(_owner._active, this)) _owner._active = null;
            Cancel();
            _source.Dispose();
        }
    }
}

internal enum DocumentFolderIntakeResult
{
    Retired, Cancelled, Invalid, Blocked, RegistrationUnconfirmed, RegisteredDisabled,
    RegisteredIndexUnconfirmed, IndexAcknowledged
}

internal static class DocumentFolderIntake
{
    internal static async Task<DocumentFolderIntakeResult> RunAsync(string chosenPath, DocumentFolderIntakeVisit.Lease visit,
        Func<string, bool, CancellationToken, Task<RagSourceDto>> register,
        Func<string, string, CancellationToken, Task<bool>> reviewBroadFolder,
        Func<string, CancellationToken, Task> index)
    {
        if (!visit.IsCurrent()) return DocumentFolderIntakeResult.Retired;
        string? path = Normalize(chosenPath);
        if (path is null) return DocumentFolderIntakeResult.Invalid;

        RagSourceDto source;
        try
        {
            try { source = await register(path, false, visit.Token); }
            catch (SensitiveFolderException error) when (error.Code == "consent_required")
            {
                if (!visit.IsCurrent()) return DocumentFolderIntakeResult.Retired;
                bool confirmed = await reviewBroadFolder(path, error.Message, visit.Token);
                if (!visit.IsCurrent()) return DocumentFolderIntakeResult.Retired;
                if (!confirmed) return DocumentFolderIntakeResult.Cancelled;
                // A confirmed review reuses exactly this path once. Never
                // retry a replacement response or a different location.
                source = await register(path, true, visit.Token);
            }
        }
        catch (SensitiveFolderException error) when (error.Code == "sensitive_blocked")
        {
            return visit.IsCurrent() ? DocumentFolderIntakeResult.Blocked : DocumentFolderIntakeResult.Retired;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            return visit.IsCurrent() ? DocumentFolderIntakeResult.RegistrationUnconfirmed : DocumentFolderIntakeResult.Retired;
        }

        if (!visit.IsCurrent()) return DocumentFolderIntakeResult.Retired;
        if (source is null || !Guid.TryParseExact(source.Id, "N", out Guid id) || id == Guid.Empty
            || source.Id != id.ToString("N") || !string.Equals(path, Normalize(source.FolderPath),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            return DocumentFolderIntakeResult.RegistrationUnconfirmed;
        if (!source.Enabled) return DocumentFolderIntakeResult.RegisteredDisabled;

        try
        {
            // Registration may already have committed even if the view is then
            // retired or indexing is refused. This flow never removes it.
            if (!visit.IsCurrent()) return DocumentFolderIntakeResult.Retired;
            await index(id.ToString("N"), visit.Token);
            return visit.IsCurrent() ? DocumentFolderIntakeResult.IndexAcknowledged : DocumentFolderIntakeResult.Retired;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            return visit.IsCurrent() ? DocumentFolderIntakeResult.RegisteredIndexUnconfirmed : DocumentFolderIntakeResult.Retired;
        }
    }

    private static string? Normalize(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path)) return null;
        try { return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)); }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or IOException) { return null; }
    }
}
