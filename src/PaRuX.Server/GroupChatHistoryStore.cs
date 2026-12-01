using System.Text.Json;
using PaRuX.Contracts;
using PaRuX.Server.Knowledge;

namespace PaRuX.Server;

/// <summary>Owner-local history, one bounded, atomic document per panel. No model execution on read.</summary>
internal sealed class GroupChatHistoryStore
{
    internal const int MaxRuns = 100;
    internal const int MaxRecordBytes = 2 * 1024 * 1024;
    private readonly string _directory;
    private readonly object _gate = new();

    internal sealed record Participant(string Path, string Label);
    internal sealed record Record(GroupChatStatus Status, string Prompt, string SharedContext, List<Participant> Participants);

    internal GroupChatHistoryStore(string directory) => _directory = Path.GetFullPath(directory);

    private static bool ValidId(string? id) => id is { Length: 32 } && Guid.TryParseExact(id, "N", out _);
    private string FileFor(string id) => ValidId(id)
        ? Path.Combine(_directory, id + ".json") : throw new InvalidDataException("Invalid group chat history ID.");

    private void EnsureDirectory()
    {
        Directory.CreateDirectory(_directory);
        for (DirectoryInfo? directory = new(_directory); directory != null; directory = directory.Parent)
            if ((directory.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Group chat history cannot use redirected directories.");
        if (!LocalFileProtection.RestrictToCurrentUser(_directory))
            throw new IOException("Could not protect local group chat history.");
    }

    private static void CheckFile(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Redirected group chat history file.");
    }

    internal void Save(Record record, bool create = false)
    {
        lock (_gate)
        {
            EnsureDirectory();
            string path = FileFor(record.Status.Id);
            if (File.Exists(path)) CheckFile(path);
            if (create && (File.Exists(path) || Directory.EnumerateFiles(_directory, "*.json").Take(MaxRuns).Count() >= MaxRuns))
                throw new InvalidOperationException("Group chat history is full. Delete a saved session before creating another.");
            byte[] data = JsonSerializer.SerializeToUtf8Bytes(record);
            if (data.Length > MaxRecordBytes) throw new IOException("Group chat history record exceeds its local size limit.");
            string temp = Path.Combine(_directory, Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
                {
                    // The newly created file inherits the owner-only directory ACL.
                    stream.Write(data);
                    stream.Flush(flushToDisk: true);
                }
                if (!LocalFileProtection.RestrictToCurrentUser(temp))
                    throw new IOException("Could not protect group chat history file.");
                File.Move(temp, path, overwrite: !create);
            }
            finally
            {
                try { File.Delete(temp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
        }
    }

    internal IReadOnlyList<Record> Load()
    {
        lock (_gate)
        {
            EnsureDirectory();
            // A crash before atomic publication may leave an uncommitted temp.
            // These have no durable identity and must not be loaded as history.
            foreach (string temp in Directory.EnumerateFiles(_directory, "*.tmp").Take(MaxRuns))
            {
                if (!ValidId(Path.GetFileNameWithoutExtension(temp))) continue;
                try { CheckFile(temp); File.Delete(temp); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
            var records = new List<Record>();
            foreach (string file in Directory.EnumerateFiles(_directory, "*.json").Take(MaxRuns))
            {
                try
                {
                    CheckFile(file);
                    if (!LocalFileProtection.IsRestricted(file) || new FileInfo(file).Length > MaxRecordBytes) continue;
                    Record? record = JsonSerializer.Deserialize<Record>(File.ReadAllBytes(file));
                    if (!Valid(record, Path.GetFileNameWithoutExtension(file))) continue;
                    // Do not schedule work, clear replies, or assert completion after a crash.
                    if (record!.Status.Status is "queued" or "running" or "restoring")
                    {
                        record.Status.Status = "failed";
                        record.Status.Stage = "Interrupted by Core restart; completed speakers retained";
                        record.Status.Error = "The previous Group Chat was interrupted. No model was restarted.";
                        record.Status.UpdatedUtc = DateTime.UtcNow;
                    }
                    records.Add(record);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
                {
                    // Preserve unreadable originals. Never substitute an empty history file.
                }
            }
            return records;
        }
    }

    private static bool Valid(Record? record, string filename)
    {
        if (record?.Status is not { } s || !ValidId(s.Id) || s.Id != filename ||
            s.Status is not ("queued" or "running" or "restoring" or "completed" or "failed" or "cancelled") ||
            record.Prompt is not { Length: > 0 and <= GroupChatService.MaxPromptCharacters } ||
            record.SharedContext is not { Length: <= GroupChatService.MaxSharedContextCharacters } ||
            record.Participants is not { Count: >= 2 and <= 4 } ||
            s.Turns == null || s.Turns.Count > record.Participants.Count) return false;
        if (record.Participants.Any(p => p == null || string.IsNullOrWhiteSpace(p.Path) || string.IsNullOrWhiteSpace(p.Label))) return false;
        for (int i = 0; i < s.Turns.Count; i++)
            if (s.Turns[i] is not { } t || t.Label != record.Participants[i].Label || t.Response == null) return false;
        return s.Verdict == null || (s.Verdict.Answer != null && s.Verdict.Disagreements != null && s.Verdict.SupportedBy != null &&
            s.Turns.Count == record.Participants.Count && !s.Turns.Any(t => t.Stale));
    }

    internal void Delete(string id)
    {
        lock (_gate)
        {
            EnsureDirectory();
            string path = FileFor(id);
            if (!File.Exists(path)) return;
            CheckFile(path);
            File.Delete(path);
        }
    }
}
