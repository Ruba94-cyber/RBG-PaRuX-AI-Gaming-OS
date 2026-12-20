using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.Json;
using System.Threading;
using PaRuX.Contracts;

namespace PaRuX.Services;

/// <summary>Local confirmation aid. It inspects only archive framing and the manifest, not store contents.</summary>
internal static class BackupArchiveReview
{
    internal enum Category
    {
        Conversations, MemoryAndDocuments, Settings, AgentAndAutomation, Workspace, ModelSettings, SkillsAndMedia,
        SecuritySettingsNotApplied
    }

    internal sealed record Count(Category Category, int Stores);
    internal sealed record Summary(IReadOnlyList<Count> Counts);
    private sealed record Store(string Flag, string Member, Category Category);
    private static readonly Store[] Stores =
    [
        new(nameof(BackupContents.ConversationsIncluded), "conversations.db", Category.Conversations),
        new(nameof(BackupContents.MemoryIncluded), "memory.db", Category.MemoryAndDocuments),
        new(nameof(BackupContents.RagSourcesIncluded), "rag-sources.json", Category.MemoryAndDocuments),
        new(nameof(BackupContents.ContextGraphIncluded), "context-graph.db", Category.MemoryAndDocuments),
        new(nameof(BackupContents.SettingsIncluded), "settings.json", Category.Settings),
        new(nameof(BackupContents.ExecutionProfilesIncluded), "execution-profiles.json", Category.Settings),
        new(nameof(BackupContents.TasksIncluded), "orchestrator.db", Category.AgentAndAutomation),
        new(nameof(BackupContents.AutomationsIncluded), "automations.db", Category.AgentAndAutomation),
        new(nameof(BackupContents.AutopilotRunsIncluded), "autopilot.db", Category.AgentAndAutomation),
        new(nameof(BackupContents.WorkflowsIncluded), "workflows.db", Category.AgentAndAutomation),
        new(nameof(BackupContents.McpClientsIncluded), "mcp-clients.json", Category.AgentAndAutomation),
        new(nameof(BackupContents.ArtifactsIncluded), "artifacts.db", Category.Workspace),
        new(nameof(BackupContents.EvalIncluded), "eval.db", Category.Workspace),
        new(nameof(BackupContents.AutoLabIncluded), "autolab.db", Category.Workspace),
        new(nameof(BackupContents.AdaptersIncluded), "adapters.db", Category.ModelSettings),
        new(nameof(BackupContents.CapabilityProfilesIncluded), "capability-profiles.db", Category.ModelSettings),
        new(nameof(BackupContents.LocalAiRoleConfigIncluded), "local-ai-role-config.json", Category.ModelSettings),
        new(nameof(BackupContents.ModelBenchmarksIncluded), "model-benchmarks.db", Category.ModelSettings),
        new(nameof(BackupContents.ModelAliasesIncluded), "model-aliases.json", Category.ModelSettings),
        new(nameof(BackupContents.ModelRepoIdsIncluded), "model-repo-ids.json", Category.ModelSettings),
        new(nameof(BackupContents.ModelProvenanceIncluded), "model-provenance.json", Category.ModelSettings),
        new(nameof(BackupContents.AutoFallbackSettingIncluded), "auto-fallback.json", Category.ModelSettings),
        new(nameof(BackupContents.PersonasIncluded), "personas.json", Category.SkillsAndMedia),
        new(nameof(BackupContents.SkillsIncluded), "skills.db", Category.SkillsAndMedia),
        new(nameof(BackupContents.CustomWorkflowsIncluded), "custom-workflows.json", Category.SkillsAndMedia),
        new(nameof(BackupContents.InternetSettingIncluded), "internet.json", Category.SecuritySettingsNotApplied),
        new(nameof(BackupContents.PairedDevicesIncluded), "paired-devices.json", Category.SecuritySettingsNotApplied),
        new(nameof(BackupContents.RemoteAccessSettingsIncluded), "remote-access-settings.json", Category.SecuritySettingsNotApplied)
    ];

    private const int CentralBytes = 256 * 1024;
    private const int ManifestBytes = 64 * 1024;
    private const int MaximumEntries = 64;
    private const int MaximumReadBytes = 2 * CentralBytes + 4 * ManifestBytes;
    private const int EndSize = 22;
    private const int EndWithZip64 = EndSize + 56 + 20;

    internal static Summary? TryInspectVerifiedWindowsSelection(Stream held, string selectedPath,
        Func<string, DriveType> readDrive, Func<string, DirectoryObservation> readParentChain,
        Action<string> verifyHeldFile, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        // Reuse the same path grammar used by the exact held-file witness.
        // Never ask attributes for a UNC, extended path, or alternate stream.
        if (selectedPath.Length > 1024
            || !DocumentFileIntake.MatchesWindowsFinalPath(selectedPath, @"\\?\" + selectedPath))
            return null;
        string root = selectedPath[..3];
        string parent = selectedPath[..Math.Max(3, selectedPath.LastIndexOf('\\'))];
        try
        {
            if (!Observe()) return null;
            var summary = TryInspect(held, ct);
            ct.ThrowIfCancellationRequested();
            return summary is not null && Observe() ? summary : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }

        bool Observe()
        {
            // Refuse the chain from the root down before observing the held
            // leaf. No new lookup/open of that leaf is done by the preview.
            if (readDrive(root) != DriveType.Fixed || readParentChain(parent) != DirectoryObservation.Ordinary)
                return false;
            ct.ThrowIfCancellationRequested();
            verifyHeldFile(selectedPath);
            ct.ThrowIfCancellationRequested();
            return true;
        }
    }

    internal static Summary? TryInspect(Stream held, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!held.CanRead || !held.CanSeek || held.Length is < EndSize or > BackupTransferLimits.MaximumCompressedImportBytes)
            return null;
        long original = held.Position;
        try
        {
            long length = held.Length;
            int tailSize = (int)Math.Min(length, EndWithZip64);
            var tail = new byte[tailSize];
            held.Position = length - tailSize;
            held.ReadExactly(tail);
            if (BinaryPrimitives.ReadUInt16LittleEndian(tail.AsSpan(tailSize - 2)) != 0
                || BackupClient.DescribeBackupDirectory(tail.AsSpan(tailSize - EndSize),
                    tail.AsSpan(0, tailSize - EndSize), length - EndSize) is not { } directory
                || directory.Size > CentralBytes || directory.Count > MaximumEntries)
                return null; // Only the comment-free framing written by PaRuX can earn a preview.

            held.Position = 0;
            using var bounded = new ReviewReadStream(held, ct);
            using var archive = new ZipArchive(bounded, ZipArchiveMode.Read, leaveOpen: true);
            if ((ulong)archive.Entries.Count != directory.Count) return null;
            var members = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var exactMembers = new HashSet<string>(StringComparer.Ordinal);
            ZipArchiveEntry? manifest = null;
            foreach (var entry in archive.Entries)
            {
                ct.ThrowIfCancellationRequested();
                string name = entry.FullName;
                if (name.Length is < 1 or > 160 || !members.Add(name)) return null;
                if (name == "manifest.json") manifest = entry;
                else if (!Stores.Any(store => store.Member == name)) return null;
                exactMembers.Add(name);
            }
            if (manifest is null || manifest.Length is <= 0 or > ManifestBytes
                || manifest.CompressedLength is <= 0 or > ManifestBytes + 1024) return null;
            using Stream input = manifest.Open();
            var bytes = new byte[(int)manifest.Length];
            input.ReadExactly(bytes);
            if (input.ReadByte() != -1 || held.Length != length) return null;
            ct.ThrowIfCancellationRequested();
            using var json = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 8, AllowDuplicateProperties = false });
            if (!TryFields(json.RootElement, out var fields)
                || !fields.TryGetValue("formatVersion", out var version) || version.ValueKind != JsonValueKind.Number
                || !version.TryGetInt32(out int format) || format != 1
                || !fields.TryGetValue("contents", out var contents) || !TryFields(contents, out var flags))
                return null;

            // Unknown included sections or mismatched/missing entries cannot yield a reassuring partial list.
            foreach (var flag in flags)
                if (flag.Key.EndsWith("Included", StringComparison.OrdinalIgnoreCase) && !Stores.Any(store =>
                    string.Equals(store.Flag, flag.Key, StringComparison.OrdinalIgnoreCase)) && flag.Value.ValueKind != JsonValueKind.False)
                    return null;
            var counts = new Dictionary<Category, int>();
            foreach (var store in Stores)
            {
                bool declared = false;
                if (flags.TryGetValue(store.Flag, out var flag))
                {
                    if (flag.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return null;
                    declared = flag.ValueKind == JsonValueKind.True;
                }
                if (declared != exactMembers.Contains(store.Member)) return null;
                if (declared) counts[store.Category] = counts.GetValueOrDefault(store.Category) + 1;
            }
            ct.ThrowIfCancellationRequested();
            return new(Array.AsReadOnly(counts.OrderBy(entry => entry.Key).Select(entry => new Count(entry.Key, entry.Value)).ToArray()));
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or NotSupportedException or ArgumentException)
        {
            return null;
        }
        finally { held.Position = original; }
    }

    private static bool TryFields(JsonElement element, out Dictionary<string, JsonElement> fields)
    {
        fields = new(StringComparer.OrdinalIgnoreCase);
        if (element.ValueKind != JsonValueKind.Object) return false;
        foreach (var field in element.EnumerateObject())
            if (!fields.TryAdd(field.Name, field.Value)) return false;
        return true;
    }

    // The standard ZIP reader gets a fixed cumulative input budget even when
    // malformed framing causes redundant seeks. Never owns the selected handle.
    private sealed class ReviewReadStream(Stream source, CancellationToken ct) : Stream
    {
        private int _remaining = MaximumReadBytes;
        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => source.Length;
        public override long Position { get => source.Position; set => source.Position = value; }
        public override long Seek(long offset, SeekOrigin origin) => source.Seek(offset, origin);
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override int Read(Span<byte> buffer)
        {
            ct.ThrowIfCancellationRequested();
            if (buffer.IsEmpty) return 0;
            if (_remaining == 0) throw new InvalidDataException("Archive review reached its read budget.");
            int read = source.Read(buffer[..Math.Min(buffer.Length, _remaining)]);
            _remaining -= read;
            return read;
        }
        public override void Flush() => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
