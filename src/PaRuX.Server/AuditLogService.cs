using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PaRuX.Contracts;
using PaRuX.Server.Knowledge;

namespace PaRuX.Server;

/// <summary>Local hash-chained audit, with a separately stored last committed sequence/hash.
/// Detects editing, reordering and truncation relative to that checkpoint. Not a signed or
/// independently anchored log: a user who can rewrite both files can defeat it.</summary>
public sealed class AuditLogService
{
    internal const int MaximumFieldLength = 200;
    internal const long MaximumLogBytes = 32L * 1024 * 1024;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly string[] EntryFields =
        ["sequence", "timestampUtc", "action", "subject", "detail", "previousHash", "hash"];
    private static readonly string[] HeadFields = ["sequence", "hash"];
    private static readonly UTF8Encoding Utf8 = new(false, true);
    // Check UTF-32 before UTF-16: the little-endian BOMs share two bytes.
    // Use strict encodings without a preamble after explicitly consuming one.
    private static readonly (byte[] Preamble, Encoding Encoding)[] AuditEncodings =
    [
        ([0xFF, 0xFE, 0x00, 0x00], new UTF32Encoding(false, false, true)),
        ([0x00, 0x00, 0xFE, 0xFF], new UTF32Encoding(true, false, true)),
        ([0xFF, 0xFE], new UnicodeEncoding(false, false, true)),
        ([0xFE, 0xFF], new UnicodeEncoding(true, false, true)),
        ([0xEF, 0xBB, 0xBF], Utf8)
    ];
    private static readonly object Gate = new();
    private static long _observedWriteFailures;
    internal static long ObservedWriteFailureCount => Interlocked.Read(ref _observedWriteFailures);
    private static string DefaultPath => Path.Combine(ServerState.StateDirectory, "audit-log.jsonl");
    private readonly string _path;
    private string AnchorPath => _path + ".head";
    private sealed record Head(long Sequence, string Hash);

    public AuditLogService() : this(DefaultPath) { }

    public AuditLogService(string path) => _path = Path.GetFullPath(path);

    /// <summary>Best effort; never changes the original operation's result. The log's Verify endpoint
    /// reports unreadable, corrupt or uncheckpointed data. No exception contents are audited.</summary>
    public static void TryRecord(string action, string subject, string? detail = null)
    {
        try { new AuditLogService().Append(action, subject, detail); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or JsonException or DecoderFallbackException)
        {
            ObserveWriteFailure();
        }
    }

    // Only for post-operation audit attempts. A failed sink never reserves a
    // policy grant, supplies a durable receipt, or causes a replay of the write.
    internal static void RecordCompletedOperation(Action<string, string, string> sink,
        string action, string subject, string detail)
    {
        try { sink(action, subject, detail); }
        catch (Exception ex) when (ex is not (OutOfMemoryException or AccessViolationException))
        {
            ObserveWriteFailure();
        }
    }

    private static void ObserveWriteFailure()
    {
        Interlocked.Increment(ref _observedWriteFailures);
        try { System.Diagnostics.Trace.TraceWarning("Audit write unavailable."); }
        catch (Exception ex) when (ex is not (OutOfMemoryException or AccessViolationException))
        {
            // Diagnostics may be unavailable too. The review counter remains
            // the source of the redacted warning for this Core process.
        }
    }

    public static event Action<AuditEntry>? Appended;

    public AuditEntry Append(string action, string subject, string? detail = null)
    {
        AuditEntry entry;
        lock (Gate)
        {
            AuditVerification verification = Scan(0, out AuditEntry? last, out _);
            if (!verification.Intact) throw new InvalidDataException("Audit log integrity check failed; original evidence preserved.");

            entry = new AuditEntry
            {
                Sequence = checked((last?.Sequence ?? 0) + 1),
                TimestampUtc = DateTime.UtcNow,
                Action = Clip(action), Subject = Clip(subject), Detail = Clip(detail ?? string.Empty),
                PreviousHash = last?.Hash ?? string.Empty,
            };
            entry.Hash = ComputeHash(entry); // legacy wire hash remains compatible
            string row = JsonSerializer.Serialize(entry, Json) + "\n";
            string directory = Path.GetDirectoryName(_path)!;
            ObserveLocalDirectory(directory);
            Directory.CreateDirectory(directory);
            if (!ExistsSafe(_path))
            {
                using var created = new FileStream(_path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            }
            if (!LocalFileProtection.RestrictToCurrentUser(_path))
                throw new IOException("Could not protect audit log.");
            using (var stream = new FileStream(_path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read, 4096, FileOptions.WriteThrough))
            {
                // Use the format observed on this exact write handle. New logs
                // still use BOM-less UTF-8 and existing BOMs are not emitted again.
                Encoding encoding = ReadAuditEncoding(stream, out int preambleLength);
                byte[] data = encoding.GetBytes(row);
                byte[] newline = encoding.GetBytes("\n");
                long length = stream.Length;
                bool separator = false;
                if (length > preambleLength)
                {
                    // Older logs may have a final JSON object without an encoded LF.
                    if (length - preambleLength < newline.Length)
                        throw new InvalidDataException("Invalid audit log encoding.");
                    Span<byte> suffix = stackalloc byte[newline.Length];
                    stream.Seek(-newline.Length, SeekOrigin.End);
                    stream.ReadExactly(suffix);
                    separator = !suffix.SequenceEqual(newline);
                }
                if (length > MaximumLogBytes - data.Length - (separator ? newline.Length : 0))
                    throw new IOException("Audit log reached its size limit; archive it through IT before continuing.");
                stream.Seek(0, SeekOrigin.End);
                if (separator) stream.Write(newline);
                stream.Write(data);
                stream.Flush(flushToDisk: true);
            }
            // Write-ahead log is durable first. A crash before publishing the head
            // leaves a verifiable extension, explicitly reported as uncheckpointed.
            WriteHead(new Head(entry.Sequence, entry.Hash));
        }
        // Never dispatch while holding the storage lock. Corporate logs remain local.
        if (!CorporateMode.IsActive)
            try { Appended?.Invoke(entry); } catch (Exception) { }
        return entry;
    }

    private static DirectoryObservation ObserveLocalDirectory(string path)
    {
        // Inspect ancestors before the leaf, without traversing an observed
        // redirect or opening a deferred cloud placeholder. This is metadata
        // preflight, not an identity lease against an external path replacement.
        DirectoryObservation observation = CorporatePackagePathObservation.InspectDirectoryChain(path);
        return observation != DirectoryObservation.Unconfirmed
            ? observation : throw new IOException("The audit directory is not an ordinary local directory.");
    }

    private static bool ExistsSafe(string path)
    {
        if (ObserveLocalDirectory(Path.GetDirectoryName(path)!) == DirectoryObservation.Missing) return false;
        try
        {
            var attrs = File.GetAttributes(path);
            if ((attrs & (FileAttributes.Directory | CorporatePackagePathObservation.UnavailableLocalPath)) != 0)
                throw new IOException("The audit file is not an ordinary local file.");
            return true;
        }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }

    private Head? ReadHead()
    {
        if (!ExistsSafe(AnchorPath)) return null;
        using var stream = new FileStream(AnchorPath, FileMode.Open, FileAccess.Read, FileShare.Read,
            bufferSize: 1, FileOptions.SequentialScan);
        Head? head = ReadExactAuditObject<Head>(ReadBoundedCheckpointText(stream), HeadFields);
        if (head == null || head.Sequence <= 0 || head.Hash is not { Length: 64 } ||
            !head.Hash.All(Uri.IsHexDigit)) throw new InvalidDataException("Invalid audit checkpoint.");
        return head;
    }

    internal static string ReadBoundedCheckpointText(Stream stream)
    {
        const int maxBytes = 4096;
        // The size limit applies to the actual bytes read, not a length observed
        // through a separate path or before a checkpoint replacement.
        byte[] bytes = new byte[maxBytes + 1];
        int length = stream.ReadAtLeast(bytes, bytes.Length, false);
        if (length > maxBytes) throw new InvalidDataException("Invalid audit checkpoint.");
        Encoding encoding = DetectAuditEncoding(bytes.AsSpan(0, length), out int preambleLength);
        return encoding.GetString(bytes.AsSpan(preambleLength, length - preambleLength));
    }

    private static Encoding ReadAuditEncoding(Stream stream, out int preambleLength)
    {
        Span<byte> prefix = stackalloc byte[4];
        int read = stream.ReadAtLeast(prefix, prefix.Length, false);
        return DetectAuditEncoding(prefix[..read], out preambleLength);
    }

    private static Encoding DetectAuditEncoding(ReadOnlySpan<byte> prefix, out int preambleLength)
    {
        foreach (var (preamble, encoding) in AuditEncodings)
        {
            if (!prefix.StartsWith(preamble)) continue;
            preambleLength = preamble.Length;
            return encoding;
        }
        preambleLength = 0;
        return Utf8;
    }

    private void WriteHead(Head head)
    {
        ExistsSafe(AnchorPath);
        string temp = AnchorPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            {
                stream.Write(JsonSerializer.SerializeToUtf8Bytes(head, Json));
                stream.Flush(flushToDisk: true);
            }
            if (!LocalFileProtection.RestrictToCurrentUser(temp)) throw new IOException("Could not protect audit checkpoint.");
            File.Move(temp, AnchorPath, overwrite: true);
        }
        finally { try { File.Delete(temp); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
    }

    public IReadOnlyList<AuditEntry> Recent(int limit = 50)
    {
        int take = Math.Clamp(limit, 1, 500);
        lock (Gate)
        {
            var recent = new Queue<AuditEntry>(take);
            foreach (AuditEntry? entry in ReadEntries())
            {
                if (entry is null) continue;
                if (recent.Count == take) recent.Dequeue();
                recent.Enqueue(entry);
            }
            // An ordinary preview is not verification. Keep only the window
            // needed for the response, in the same newest-first order.
            AuditEntry[] rows = recent.ToArray();
            Array.Reverse(rows);
            return rows;
        }
    }

    public AuditVerification Verify() => ReadSnapshot(0).Verification;

    public AuditReviewedSnapshot ReviewRecent(int limit = 50) => ReadSnapshot(Math.Clamp(limit, 1, 500));

    /// <summary>Read one older redacted page only if the exact latest checkpoint
    /// selected by the owner is still the fully verified head.</summary>
    public AuditVerifiedHistoryPage? ReviewEarlier(AuditHistoryCursor cursor)
    {
        if (!cursor.IsValid()) return null;
        var snapshot = ReadSnapshot(AuditHistoryCursor.PageSize, cursor);
        if (!snapshot.Verification.Intact || !snapshot.Verification.Checkpointed || snapshot.Recent.Count == 0)
            return null;

        var rows = snapshot.Recent.Select(entry => new AuditVerifiedHistoryRow(
            checked((int)entry.Sequence), entry.TimestampUtc, AuditHistoryCategoryClassifier.Classify(entry.Action))).ToArray();
        int first = rows[^1].Sequence;
        var page = new AuditVerifiedHistoryPage(rows, first == 1 ? null : cursor with { BeforeSequence = first })
        {
            TerminalCursor = first == 1 ? cursor : null
        };
        return page.Matches(cursor) ? page : null;
    }

    private AuditReviewedSnapshot ReadSnapshot(int take, AuditHistoryCursor? earlier = null)
    {
        lock (Gate)
        {
            long failedWrites = string.Equals(_path, Path.GetFullPath(DefaultPath), StringComparison.OrdinalIgnoreCase)
                ? ObservedWriteFailureCount : 0;
            try
            {
                AuditVerification check = Scan(take, out _, out IReadOnlyList<AuditEntry> rows, earlier);
                check.ObservedWriteFailures = failedWrites;
                return new(check, rows);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or JsonException or DecoderFallbackException)
            {
                return new(new AuditVerification
                {
                    Intact = false, FailureKind = AuditVerificationFailureKind.StorageUnavailable,
                    Message = "The audit log or its checkpoint cannot be read. Preserve the files for review.",
                    ObservedWriteFailures = failedWrites
                }, Array.Empty<AuditEntry>());
            }
        }
    }

    // Keep only the requested tail plus the immediately preceding hash, while checking all
    // records and comparing the checkpoint at its exact sequence (not just against the tail).
    private AuditVerification Scan(int take, out AuditEntry? last, out IReadOnlyList<AuditEntry> rows,
        AuditHistoryCursor? earlier = null)
    {
        last = null;
        rows = Array.Empty<AuditEntry>();
        Head? head = null;
        System.Runtime.ExceptionServices.ExceptionDispatchInfo? deferredHeadFailure = null;
        try { head = ReadHead(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException
            or JsonException or DecoderFallbackException)
        {
            // Match legacy error precedence: a broken or unreadable chain is reported first.
            deferredHeadFailure = System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex);
        }
        Queue<AuditEntry>? recent = take > 0 ? new(take) : null;
        string? hashAtCheckpoint = null;
        long? firstBroken = null;
        int entries = 0, unreadable = 0;
        foreach (AuditEntry? entry in ReadEntries())
        {
            if (entry is null)
            {
                unreadable++;
                continue;
            }
            entries++;
            if (firstBroken is null && (entry.Sequence != entries
                || entry.PreviousHash != (last?.Hash ?? string.Empty) || entry.Hash != ComputeHash(entry)))
                firstBroken = entries;
            if (entries == head?.Sequence)
                hashAtCheckpoint = entry.Hash;
            last = entry;
            if (recent is not null && (earlier is null || entries < earlier.BeforeSequence))
            {
                if (recent.Count == take) recent.Dequeue();
                recent.Enqueue(entry);
            }
        }
        if (firstBroken is { } broken)
            return new AuditVerification
            {
                Intact = false, Entries = entries, FirstBrokenSequence = broken,
                FailureKind = AuditVerificationFailureKind.BrokenChain,
                Message = "The audit log was changed at entry " + broken + ".",
            };
        if (unreadable > 0)
            return new AuditVerification
            {
                Intact = false, Entries = entries, FailureKind = AuditVerificationFailureKind.UnreadableRecords,
                Message = unreadable + " line(s) of the audit log cannot be read."
            };
        deferredHeadFailure?.Throw();
        if (head != ReadHead())
            return new AuditVerification
            {
                Intact = false, Entries = entries,
                FailureKind = AuditVerificationFailureKind.CheckpointChangedDuringRead,
                Message = "The local audit checkpoint changed during this observation. Review again.",
            };
        if (head != null && hashAtCheckpoint != head.Hash)
            return new AuditVerification { Intact = false, Entries = entries,
                FirstBrokenSequence = Math.Min(head.Sequence, (long)entries + 1),
                FailureKind = AuditVerificationFailureKind.CheckpointMismatch,
                Message = "The audit log is shorter than, or disagrees with, its saved checkpoint." };
        bool checkpointed = head != null && head.Sequence == entries;
        if (earlier is not null && (!checkpointed || head is null || entries != earlier.HeadSequence
            || !string.Equals(head.Hash, earlier.HeadHash, StringComparison.Ordinal)))
            return new AuditVerification
            {
                Intact = false, Entries = entries,
                Message = "The reviewed audit checkpoint is no longer the verified head."
            };

        if (recent is not null)
        {
            AuditEntry[] ordered = recent.ToArray();
            Array.Reverse(ordered);
            rows = ordered;
        }
        return new AuditVerification
        {
            Intact = true, Entries = entries, Checkpointed = checkpointed,
            Message = entries == 0 ? "The audit log is empty."
                : checkpointed ? "The audit log is intact and matches its local checkpoint."
                : "The audit chain is intact, but its latest entries have no matching saved checkpoint."
        };
    }

    private static T? ReadExactAuditObject<T>(string text, string[] fields)
    {
        try { return ParseAuditObject<T>(text, fields); }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            // Keep the caller-facing failure in the existing JSON exception
            // lane without exposing input text or parser internals.
            throw new JsonException("Invalid audit record JSON.");
        }
    }

    private static T? ParseAuditObject<T>(string text, string[] fields)
    {
        using JsonDocument document = JsonDocument.Parse(text);
        if (document.RootElement.ValueKind != JsonValueKind.Object)
            throw new JsonException("An audit record must be a JSON object.");
        int seen = 0;
        foreach (JsonProperty property in document.RootElement.EnumerateObject())
        {
            // Legacy casing remains readable, but overlapping case aliases
            // cannot be accepted by a case-insensitive deserializer.
            string name = property.Name;
            int index = 0;
            while (index < fields.Length &&
                !string.Equals(name, fields[index], StringComparison.OrdinalIgnoreCase))
                index++;
            if (index == fields.Length || (seen & (1 << index)) != 0)
                throw new JsonException("Unexpected or duplicate audit record field.");
            if (index == 0 ? property.Value.ValueKind != JsonValueKind.Number ||
                !property.Value.TryGetInt64(out _) : property.Value.ValueKind != JsonValueKind.String)
                throw new JsonException("Invalid audit record field type.");
            seen |= 1 << index;
        }
        if (seen != (1 << fields.Length) - 1)
            throw new JsonException("An audit record field is missing.");
        return document.RootElement.Deserialize<T>(Json);
    }

    internal static string ComputeHash(AuditEntry e)
    {
        const int maximumTypicalChars = 768;
        const int headerRoom = 64; // sequence, timestamp and field delimiters
        long fieldChars = (long)e.Action.AsSpan().Length + e.Subject.AsSpan().Length
            + e.Detail.AsSpan().Length + e.PreviousHash.AsSpan().Length;
        if (fieldChars > maximumTypicalChars - headerRoom) return ComputeLegacyHash(e);
        Span<char> text = stackalloc char[(int)fieldChars + headerRoom];
        var invariant = System.Globalization.CultureInfo.InvariantCulture;
        if (!e.Sequence.TryFormat(text, out int length, provider: invariant)) return ComputeLegacyHash(e);
        text[length++] = '\n';
        if (!e.TimestampUtc.TryFormat(text[length..], out int dateLength, "O", invariant)) return ComputeLegacyHash(e);
        length += dateLength;
        if (!WriteHashField(e.Action, text, ref length) || !WriteHashField(e.Subject, text, ref length)
            || !WriteHashField(e.Detail, text, ref length) || !WriteHashField(e.PreviousHash, text, ref length))
            return ComputeLegacyHash(e);

        Span<byte> bytes = stackalloc byte[length * 3 + 3];
        // Encode the whole legacy payload at once to retain fallback and Unicode boundary semantics.
        int byteCount = Encoding.UTF8.GetBytes(text[..length], bytes);
        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(bytes[..byteCount], hash);
        return Convert.ToHexStringLower(hash);
    }

    private static bool WriteHashField(string? value, Span<char> buffer, ref int length)
    {
        ReadOnlySpan<char> field = value.AsSpan();
        if (field.Length >= buffer.Length - length) return false;
        buffer[length++] = '\n';
        field.CopyTo(buffer[length..]);
        length += field.Length;
        return true;
    }

    private static string ComputeLegacyHash(AuditEntry e)
    {
        string payload = string.Join("\n", e.Sequence.ToString(System.Globalization.CultureInfo.InvariantCulture),
            e.TimestampUtc.ToString("O", System.Globalization.CultureInfo.InvariantCulture), e.Action, e.Subject, e.Detail, e.PreviousHash);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payload))).ToLowerInvariant();
    }

    private static string Clip(string? value)
    {
        ReadOnlySpan<char> source = value.AsSpan();
        int start = 0, end = source.Length;
        while (start < end && (char.IsControl(source[start]) || char.IsWhiteSpace(source[start]))) start++;
        while (end > start && (char.IsControl(source[end - 1]) || char.IsWhiteSpace(source[end - 1]))) end--;
        Span<char> output = stackalloc char[MaximumFieldLength];
        int written = 0;
        for (int i = start; i < end && written < output.Length; i++)
        {
            char next = source[i];
            if (char.IsHighSurrogate(next) && i + 1 < end && char.IsLowSurrogate(source[i + 1]))
            {
                if (output.Length - written < 2) break; // Never split a scalar at the field limit.
                output[written++] = next;
                output[written++] = source[++i];
            }
            else output[written++] = char.IsControl(next) ? ' ' : char.IsSurrogate(next) ? '\uFFFD' : next;
        }
        return new string(output[..written]);
    }

    private static bool IsStoredField(string? value) =>
        value is { Length: <= MaximumFieldLength } && !value.Any(char.IsControl);

    // Null marks a non-blank malformed row; full verification still counts it.
    private IEnumerable<AuditEntry?> ReadEntries()
    {
        if (!ExistsSafe(_path)) yield break;
        using var stream = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.Read,
            bufferSize: 4096, FileOptions.SequentialScan);
        if (stream.Length > MaximumLogBytes) throw new IOException("Audit log exceeds the supported size.");
        Encoding encoding = ReadAuditEncoding(stream, out int preambleLength);
        stream.Position = preambleLength;
        // StreamReader's built-in BOM switching uses its own encoding instances,
        // which may substitute malformed bytes rather than report them.
        using var reader = new StreamReader(stream, encoding, detectEncodingFromByteOrderMarks: false);
        foreach (string? line in ReadBoundedAuditLines(reader))
            yield return line is null ? null : ReadEntry(line);
    }

    // Ignore blank lines and mark oversized nonblank rows without creating an
    // unbounded string or losing the next record. CRLF and bare CR/LF are accepted.
    internal static IEnumerable<string?> ReadBoundedAuditLines(TextReader reader)
    {
        const int maximumLineChars = 16_384;
        char[] line = new char[maximumLineChars];
        char[] chunk = new char[4_096];
        int length = 0;
        bool oversized = false, nonblank = false;
        int read;
        while ((read = reader.Read(chunk, 0, chunk.Length)) > 0)
        {
            for (int i = 0; i < read; i++)
            {
                char next = chunk[i];
                if (next is '\r' or '\n')
                {
                    if (nonblank) yield return oversized ? null : new string(line, 0, length);
                    length = 0;
                    oversized = nonblank = false;
                    continue;
                }

                if (!nonblank && !char.IsWhiteSpace(next)) nonblank = true;
                if (length < line.Length) line[length++] = next;
                else oversized = true;
            }
        }
        if (nonblank) yield return oversized ? null : new string(line, 0, length);
    }

    private static AuditEntry? ReadEntry(string line)
    {
        try
        {
            AuditEntry? entry = ReadExactAuditObject<AuditEntry>(line, EntryFields);
            // The legacy hash uses line delimiters. Only the single-line fields
            // written by the audit store belong to the verified evidence format.
            return entry is not null && IsStoredField(entry.Action) && IsStoredField(entry.Subject)
                && IsStoredField(entry.Detail) && entry.PreviousHash is not null && entry.Hash is not null
                ? entry : null;
        }
        catch (JsonException) { return null; }
    }
}
