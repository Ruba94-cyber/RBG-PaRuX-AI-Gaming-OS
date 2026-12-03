using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using PaRuX.Contracts;
using PaRuX.Server.Knowledge;

namespace PaRuX.Server;

/// <summary>
/// Two narrow companion routes for paired phones: a path-free text-runtime status (with an explicit
/// "load the model now" action) and a document inbox that lets the phone add a file to the PC's local
/// knowledge index. Neither route exposes workstation paths, and the inbox accepts only a bounded
/// allow-list of document types written under a Core-owned folder, never a caller-chosen location.
/// </summary>
public static class MobileRuntimeDocumentEndpoints
{
    public const string InboxFolderName = "phone-documents";
    public const int MaxDocumentBytes = 8 * 1024 * 1024;

    internal const string StagingFolderName = ".phone-documents-staging";
    private static readonly object FolderAdmissionGate = new();
    private static readonly object SourceRegistrationGate = new();

    private static readonly HashSet<string> AllowedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".txt", ".md", ".csv", ".tsv", ".json", ".xml", ".yaml", ".yml", ".log", ".html",
        ".pdf", ".docx", ".pptx", ".xlsx"
    };

    public static void MapMobileRuntimeDocumentEndpoints(this WebApplication app)
    {
        app.MapGet("/api/v2/mobile/runtime", async (RuntimeManagerService runtimeManager, CancellationToken ct) =>
            Results.Ok(ProjectRuntime(await runtimeManager.GetStatusAsync(ct))));

        // Loads the PC's current text model so the first chat turn is fast. It is the same readiness
        // path a chat request takes, so it honours Gaming Mode, GPU admission and the model the PC picked.
        app.MapPost("/api/v2/mobile/runtime/load", async (
            LocalRuntimeService runtime, RuntimeManagerService runtimeManager, CancellationToken ct) =>
        {
            if (runtime.GamingMode)
                return Results.Json(new { error = "gaming_active" }, statusCode: StatusCodes.Status409Conflict);
            try
            {
                await runtime.EnsureReadyAsync(ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                System.Diagnostics.Trace.TraceWarning("Mobile model load failed: " + ex.Message);
                return Results.Json(new { error = "load_failed" }, statusCode: StatusCodes.Status409Conflict);
            }
            return Results.Ok(ProjectRuntime(await runtimeManager.GetStatusAsync(ct)));
        });

        // Frees GPU/RAM on the PC; the next chat turn reloads on demand. Same Gaming refusal as load.
        app.MapPost("/api/v2/mobile/runtime/unload", async (
            LocalRuntimeService runtime, RuntimeManagerService runtimeManager, CancellationToken ct) =>
        {
            if (runtime.GamingMode)
                return Results.Json(new { error = "gaming_active" }, statusCode: StatusCodes.Status409Conflict);
            LocalRuntimeService.RuntimeResult result;
            try { result = await runtime.UnloadTextExclusivelyAsync(ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                System.Diagnostics.Trace.TraceWarning("Mobile model unload failed: " + ex.Message);
                return Results.Json(new { error = "unload_failed" }, statusCode: StatusCodes.Status409Conflict);
            }
            if (!result.Success)
                return Results.Json(new { error = runtime.GamingMode ? "gaming_active" : "unload_failed" }, statusCode: StatusCodes.Status409Conflict);
            return Results.Ok(ProjectRuntime(await runtimeManager.GetStatusAsync(ct)));
        });

        // Indexing progress for the phone inbox only: any other source id is "not found" so this cannot probe desktop folders.
        app.MapGet("/api/v2/mobile/documents/{sourceId}/status", (string sourceId, RagStore rag, KnowledgeJobService knowledge) =>
        {
            string inboxPath = Path.Combine(PaRuXDataRoot.Path, InboxFolderName);
            bool isInbox = rag.ListSources().Any(s => s.Id == sourceId &&
                IsExactInboxFolder(inboxPath, s.FolderPath));
            if (!isInbox) return Results.NotFound(new { error = "not_found" });
            (int files, int chunks) = knowledge.Index.Stats(sourceId);
            return Results.Ok(ProjectIndexStatus(knowledge.Status(sourceId), files, chunks));
        });

        app.MapPost("/api/v2/mobile/documents", async (
            MobileDocumentUploadRequest request, RagStore rag, KnowledgeJobService knowledge, CancellationToken ct) =>
        {
            if (!TryValidateUpload(request, out string safeName, out byte[] bytes, out string error))
                return Results.BadRequest(new { error });

            string root = PaRuXDataRoot.Path;
            string fileName;
            try { fileName = await PublishUploadAsync(root, safeName, bytes, ct); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException
                or EntryPointNotFoundException or DllNotFoundException or System.Security.SecurityException)
            {
                return Results.Json(new { error = "document_storage_unavailable" },
                    statusCode: StatusCodes.Status503ServiceUnavailable);
            }

            // Publication is already committed. Folder indexing is separate; an existing or
            // queued folder job is never proof that this particular upload has been indexed.
            var indexing = TryStartInboxIndexing(() =>
            {
                string inbox = Path.Combine(root, InboxFolderName);
                lock (SourceRegistrationGate)
                {
                    return (rag.ListSources().FirstOrDefault(s => IsExactInboxFolder(inbox, s.FolderPath))
                        ?? rag.AddSource(inbox)).Id;
                }
            }, knowledge.Start);
            return Results.Ok(new { fileName, sourceId = indexing.SourceId, indexingStarted = indexing.Started });
        });
    }

    // The source ID only scopes the registered inbox, not similar spellings on
    // case-sensitive filesystems or a malformed/relative path loaded from storage.
    internal static bool IsExactInboxFolder(string inboxPath, string registeredPath)
    {
        if (!Path.IsPathFullyQualified(inboxPath) || !Path.IsPathFullyQualified(registeredPath)) return false;
        try
        {
            return string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(inboxPath)),
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(registeredPath)),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException)
        {
            return false;
        }
    }

    /// <summary>Phone-safe indexing progress: counts and a bare file name, never a path or exception text.</summary>
    internal static MobileIndexStatus ProjectIndexStatus(KnowledgeJobStatus? job, int files, int chunks)
    {
        IndexProgress? p = job?.Progress;
        string? current = string.IsNullOrWhiteSpace(p?.Current) ? null : p!.Current!.Replace('\\', '/').Split('/').Last();
        return new MobileIndexStatus
        {
            State = job?.State ?? "idle",
            FilesSeen = p?.FilesSeen ?? 0,
            Indexed = p?.Indexed ?? 0,
            Failed = p?.Failed ?? 0,
            Skipped = p?.Skipped ?? 0,
            CurrentFile = current,
            CurrentPage = p?.CurrentPage,
            TotalPages = p?.TotalPages,
            Error = job?.Error is { Length: > 0 } ? "index_failed" : null,
            Files = files,
            Chunks = chunks
        };
    }

    internal static bool TryValidateUpload(
        MobileDocumentUploadRequest? request, out string safeName, out byte[] bytes, out string error)
    {
        safeName = string.Empty;
        bytes = Array.Empty<byte>();
        error = string.Empty;
        if (request is null || string.IsNullOrWhiteSpace(request.FileName) || string.IsNullOrEmpty(request.ContentBase64))
        { error = "fileName and contentBase64 are required."; return false; }
        // Base64 inflates by 4/3; reject before decoding so an oversized body never allocates.
        if (request.ContentBase64.Length > (long)MaxDocumentBytes * 4 / 3 + 8)
        { error = "The document is larger than 8 MB."; return false; }

        string name = request.FileName.Replace('\\', '/').Split('/').Last().Trim();
        foreach (char c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
        name = name.Trim().TrimStart('.');
        string extension = Path.GetExtension(name);
        if (name.Length is 0 or > 120 || !AllowedExtensions.Contains(extension))
        { error = "That file type cannot be added. Use text, Markdown, CSV, JSON, PDF, Word, PowerPoint or Excel files."; return false; }

        try { bytes = Convert.FromBase64String(request.ContentBase64); }
        catch (FormatException) { error = "contentBase64 is not valid base64."; return false; }
        if (bytes.Length is 0 or > MaxDocumentBytes)
        { error = bytes.Length == 0 ? "The document is empty." : "The document is larger than 8 MB."; return false; }
        safeName = name;
        return true;
    }

    internal static (string SourceId, bool Started) TryStartInboxIndexing(Func<string> register, Func<string, bool> start)
    {
        string sourceId = string.Empty;
        try
        {
            sourceId = register();
            return (sourceId, start(sourceId));
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.TraceWarning("Mobile document saved; inbox indexing could not be requested: " + ex.GetType().Name);
            return (sourceId, false);
        }
    }

    internal static async Task<string> PublishUploadAsync(string dataRoot, string fileName, byte[] bytes,
        CancellationToken ct, Action? afterStagingForTests = null)
    {
        ct.ThrowIfCancellationRequested();
        if (!Path.IsPathFullyQualified(dataRoot) || dataRoot.StartsWith(@"\\", StringComparison.Ordinal)
            || bytes.Length is 0 or > MaxDocumentBytes || Path.GetFileName(fileName) != fileName
            || fileName.Contains('\\') || fileName.Contains(':') || !AllowedExtensions.Contains(Path.GetExtension(fileName)))
            throw new IOException("The mobile inbox publication request is invalid.");

        string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dataRoot));
        string inbox = Path.Combine(root, InboxFolderName);
        string staging = Path.Combine(root, StagingFolderName);
        lock (FolderAdmissionGate)
        {
            RequirePlainOwnedDirectory(root);
            PrepareDirectory(inbox, needsPrivateAccess: false);
            PrepareDirectory(staging, needsPrivateAccess: true);
        }

        string temporary = Path.Combine(staging, Guid.NewGuid().ToString("N") + ".partial");
        bool ownsTemporary = false;
        try
        {
            ct.ThrowIfCancellationRequested();
            var options = new FileStreamOptions
            {
                Access = FileAccess.Write, Mode = FileMode.CreateNew, Share = FileShare.None,
                Options = FileOptions.Asynchronous | FileOptions.WriteThrough
            };
            if (OperatingSystem.IsLinux())
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            await using (var file = new FileStream(temporary, options))
            {
                ownsTemporary = true;
                await file.WriteAsync(bytes, ct);
                file.Flush(flushToDisk: true);
            }

            afterStagingForTests?.Invoke();
            ct.ThrowIfCancellationRequested();
            RequirePlainOwnedDirectory(inbox);
            RequirePlainOwnedDirectory(staging);
            RequirePrivateStaging(staging);

            string stem = Path.GetFileNameWithoutExtension(fileName), ext = Path.GetExtension(fileName);
            for (int n = 1; n <= 1000; n++)
            {
                string candidate = n == 1 ? fileName : $"{stem} ({n}){ext}";
                string destination = Path.Combine(inbox, candidate);
                ct.ThrowIfCancellationRequested();
                if (TryPublishCreateOnly(temporary, destination))
                    return candidate; // Do not observe request cancellation after committing this destination.
            }
            throw new IOException("No unused inbox file name is available.");
        }
        finally
        {
            if (ownsTemporary)
            {
                try
                {
                    RequirePlainOwnedDirectory(staging);
                    if ((File.GetAttributes(temporary) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == 0)
                        File.Delete(temporary);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException
                    or EntryPointNotFoundException or DllNotFoundException or System.Security.SecurityException)
                {
                    // Cleanup is best effort, and must not change a successful commit to an error.
                    // An unremoved staging link has a private .partial name outside the indexed inbox.
                }
            }
        }
    }

    private static void PrepareDirectory(string path, bool needsPrivateAccess)
    {
        bool existed = Directory.Exists(path);
        if (!existed)
        {
            if (OperatingSystem.IsLinux()) Directory.CreateDirectory(path,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            else Directory.CreateDirectory(path);
        }
        RequirePlainOwnedDirectory(path);
        if (needsPrivateAccess && !existed && !LocalFileProtection.RestrictToCurrentUser(path))
            throw new IOException("Private staging for the mobile inbox could not be created.");
        if (needsPrivateAccess) RequirePrivateStaging(path);
    }

    private static void RequirePrivateStaging(string path)
    {
        if (!LocalFileProtection.IsRestricted(path) ||
            (OperatingSystem.IsLinux() && (File.GetUnixFileMode(path) & (UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                UnixFileMode.OtherRead | UnixFileMode.OtherExecute)) != 0))
            throw new IOException("Private staging for the mobile inbox could not be verified.");
    }

    private static void RequirePlainOwnedDirectory(string path)
    {
        if (path == Path.GetPathRoot(path)) throw new IOException("A private PaRuX data folder is required.");
        string? volume = Path.GetPathRoot(path);
        if (volume is null || new DriveInfo(volume).DriveType is not (DriveType.Fixed or DriveType.Removable or DriveType.Ram))
            throw new IOException("A local mobile inbox volume is required.");
        var ancestors = new Stack<string>();
        for (string? ancestor = path; ancestor != null; ancestor = Path.GetDirectoryName(ancestor))
            ancestors.Push(ancestor);
        while (ancestors.TryPop(out string? ancestor))
            if ((File.GetAttributes(ancestor) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
                throw new IOException("The mobile inbox requires plain owned folders.");

        if (OperatingSystem.IsWindows())
        {
            using var identity = WindowsIdentity.GetCurrent();
            var me = identity.User ?? throw new IOException("The mobile inbox owner is unavailable.");
            var acl = new DirectoryInfo(path).GetAccessControl();
            var owner = (SecurityIdentifier?)acl.GetOwner(typeof(SecurityIdentifier));
            // An elevated same-user creation may default its owner to the trusted local administrators group.
            if (owner == null || (!owner.Equals(me) && !owner.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid)))
                throw new IOException("The mobile inbox owner is unavailable.");
            const FileSystemRights mutation = FileSystemRights.Write | FileSystemRights.Delete | FileSystemRights.DeleteSubdirectoriesAndFiles |
                FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership;
            foreach (FileSystemAccessRule rule in acl.GetAccessRules(true, true, typeof(SecurityIdentifier)))
            {
                var sid = (SecurityIdentifier)rule.IdentityReference;
                if (rule.AccessControlType == AccessControlType.Allow && (rule.FileSystemRights & mutation) != 0 &&
                    !sid.Equals(me) && !sid.IsWellKnown(WellKnownSidType.LocalSystemSid) &&
                    !sid.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid))
                    throw new IOException("The mobile inbox is writable outside the owner boundary.");
            }
        }
        else if (OperatingSystem.IsLinux())
        {
            const uint typeModeUid = 0x000B;
            // Linux statx has the same 256-byte UAPI layout on supported x64/arm64.
            if (RuntimeInformation.ProcessArchitecture is not (Architecture.X64 or Architecture.Arm64) ||
                LinuxStat(-100, path, 0x100, typeModeUid, out var stat) != 0 || (stat.Mask & typeModeUid) != typeModeUid ||
                stat.Uid != LinuxEffectiveUid() || (stat.Mode & 0xF000) != 0x4000 || (stat.Mode & 0x12) != 0)
                throw new IOException("The mobile inbox owner is unavailable or the folder is shared.");
        }
        else throw new PlatformNotSupportedException("Atomic mobile inbox publication is unsupported.");
    }

    private static bool TryPublishCreateOnly(string staged, string destination)
    {
        // A local hard-link publishes the flushed inode only if the destination does not
        // exist. It cannot replace another upload or expose partially written bytes.
        // Unsupported or cross-volume filesystems fail closed instead of copying to final.
        if (OperatingSystem.IsWindows())
        {
            if (WindowsCreateHardLink(destination, staged, IntPtr.Zero)) return true;
            int error = Marshal.GetLastPInvokeError();
            if (error is 80 or 183 || Path.Exists(destination)) return false;
        }
        else if (OperatingSystem.IsLinux())
        {
            if (LinuxLink(staged, destination) == 0) return true;
            if (Marshal.GetLastPInvokeError() == 17) return false; // EEXIST
        }
        throw new IOException("Atomic create-only publication of the mobile document is unavailable.");
    }

    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct LinuxFileStat
    {
        [FieldOffset(0)] public uint Mask;
        [FieldOffset(20)] public uint Uid;
        [FieldOffset(28)] public ushort Mode;
    }

    [DllImport("libc", EntryPoint = "statx", SetLastError = true)]
    private static extern int LinuxStat(int dirFd, [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        int flags, uint mask, out LinuxFileStat info);

    [DllImport("libc", EntryPoint = "geteuid")]
    private static extern uint LinuxEffectiveUid();

    [DllImport("libc", EntryPoint = "link", SetLastError = true)]
    private static extern int LinuxLink([MarshalAs(UnmanagedType.LPUTF8Str)] string existing,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string destination);

    [DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WindowsCreateHardLink(string newFileName, string existingFileName, IntPtr security);

    /// <summary>The phone-safe view of the text runtime: model file NAME only, never a path.</summary>
    internal static MobileRuntimeStatus ProjectRuntime(RuntimeManagerStatus status)
    {
        bool loaded = status.Backends.Any(b => b.Backend.StartsWith("text-", StringComparison.OrdinalIgnoreCase)
            && b.Running && b.Healthy);
        string? modelName = string.IsNullOrWhiteSpace(status.ActiveModelPath)
            ? null
            : status.ActiveModelPath.Replace('\\', '/').Split('/').Last();
        return new MobileRuntimeStatus
        {
            TextLoaded = loaded,
            ActiveRole = status.ActiveRole,
            ActiveModelName = modelName,
            HasVision = status.ActiveHasVisionSupport,
            GamingActive = status.GamingActive,
            TextUnloadedForGaming = status.TextUnloadedForGaming,
            GpuDetected = status.GpuDetected,
            VramTotalMib = status.VramTotalMib,
            VramFreeMib = status.VramFreeMib,
            RamTotalBytes = status.RamTotalBytes,
            RamAvailableBytes = status.RamAvailableBytes
        };
    }

    public sealed class MobileIndexStatus
    {
        public string State { get; set; } = "idle";
        public int FilesSeen { get; set; }
        public int Indexed { get; set; }
        public int Failed { get; set; }
        public int Skipped { get; set; }
        public string? CurrentFile { get; set; }
        public int? CurrentPage { get; set; }
        public int? TotalPages { get; set; }
        public string? Error { get; set; }
        public int Files { get; set; }
        public int Chunks { get; set; }
    }

    public sealed class MobileDocumentUploadRequest
    {
        public string FileName { get; set; } = string.Empty;
        public string ContentBase64 { get; set; } = string.Empty;
    }

    public sealed class MobileRuntimeStatus
    {
        public bool TextLoaded { get; set; }
        public string? ActiveRole { get; set; }
        public string? ActiveModelName { get; set; }
        public bool HasVision { get; set; }
        public bool GamingActive { get; set; }
        public bool TextUnloadedForGaming { get; set; }
        public bool GpuDetected { get; set; }
        public int VramTotalMib { get; set; }
        public int? VramFreeMib { get; set; }
        public long RamTotalBytes { get; set; }
        public long? RamAvailableBytes { get; set; }
    }
}
