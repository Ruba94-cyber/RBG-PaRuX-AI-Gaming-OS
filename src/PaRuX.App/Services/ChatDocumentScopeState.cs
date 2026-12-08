using System;
using System.Collections.Generic;
using System.Linq;
using PaRuX.Contracts;

namespace PaRuX.Services
{
    /// <summary>
    /// The chat composer's "answer from my documents" choice: on/off and which indexed folders may answer. Kept for the session
    /// only (a document answer is always an explicit choice of the person for that conversation), sent with every chat turn.
    /// </summary>
    public static class ChatDocumentScopeState
    {
        private static readonly object Gate = new object();
        private static readonly HashSet<string> Selected = new HashSet<string>();
        public static bool Enabled { get; private set; }
        private static string? _conversationId;

        // Arrival at another conversation is not permission to carry over
        // either a subset or the deliberate all-documents setting.
        public static bool BindConversation(string? conversationId)
        {
            string? id = string.IsNullOrWhiteSpace(conversationId) ? null : conversationId;
            lock (Gate)
            {
                if (string.Equals(_conversationId, id, StringComparison.Ordinal)) return false;
                _conversationId = id;
                Selected.Clear();
                Enabled = false;
                return true;
            }
        }

        private static IReadOnlyList<(string Id, string FolderPath)> _known = System.Array.Empty<(string, string)>();

        /// <summary>The enabled document folders last listed by Chat, used to resolve "#folder-name" mentions.</summary>
        public static IReadOnlyList<(string Id, string FolderPath)> KnownSources { get { lock (Gate) return _known; } }

        public static void SetKnownSources(IEnumerable<(string Id, string FolderPath)> sources)
        {
            var copy = sources.ToList();
            lock (Gate) _known = copy;
        }

        public static int SelectedCount { get { lock (Gate) return Selected.Count; } }

        public static void SetEnabled(bool enabled) { lock (Gate) Enabled = enabled; }

        public static void SetSource(string id, bool on)
        {
            if (string.IsNullOrWhiteSpace(id) || id.Length > 200 || id.Any(char.IsControl)) return;
            lock (Gate)
            {
                if (on) Selected.Add(id);
                else
                {
                    bool hadExplicitSelection = Selected.Count > 0;
                    Selected.Remove(id);
                    // Empty is a wire-level alias for ALL enabled folders.
                    // Never let unchecking the final explicitly scoped folder
                    // silently broaden the user's knowledge exposure.
                    if (hadExplicitSelection && Selected.Count == 0) Enabled = false;
                }
            }
        }

        public static bool IsSelected(string id) { lock (Gate) return Selected.Contains(id); }

        /// <summary>
        /// Drops removed/disabled folders. Returns true if an explicit source
        /// selection became empty and document mode was disabled fail-closed.
        /// An intentional empty/all scope remains unchanged.
        /// </summary>
        public static bool Prune(IEnumerable<string> existingIds)
        {
            var existing = new HashSet<string>(existingIds, StringComparer.Ordinal);
            lock (Gate)
            {
                bool hadExplicitSelection = Selected.Count > 0;
                Selected.RemoveWhere(id => !existing.Contains(id));
                bool revoked = hadExplicitSelection && Selected.Count == 0;
                if (revoked) Enabled = false;
                return revoked;
            }
        }

        /// <summary>
        /// Sets EXACTLY a server-verified nonempty guide scope for an explicitly
        /// requested Chat draft. Never use the Chat default empty=all semantics.
        /// Preserves an existing selection if validation fails.
        /// </summary>
        public static bool TryUseExplicitSources(IReadOnlyCollection<string>? ids)
        {
            if (ids == null) return false;
            int declaredCount = ids.Count;
            if (declaredCount is < 1 or > LocalGameGuideSourcePicker.MaximumSelected) return false;

            // Validate and copy the same enumeration before publishing. A view
            // backed by refreshed source state can otherwise change after validation.
            var reviewed = new HashSet<string>(StringComparer.Ordinal);
            int read = 0;
            foreach (string id in ids)
            {
                if (++read > declaredCount || string.IsNullOrWhiteSpace(id) ||
                    id.Length > 200 || id.Any(char.IsControl) ||
                    !string.Equals(id, id.Trim(), StringComparison.Ordinal))
                    return false;
                reviewed.Add(id);
            }
            if (read != declaredCount) return false;

            lock (Gate)
            {
                Selected.Clear();
                Selected.UnionWith(reviewed);
                Enabled = true;
            }
            return true;
        }

        public static ChatDocumentScope? ToRequest(string? conversationId)
        {
            lock (Gate)
                return Enabled && _conversationId is not null && string.Equals(conversationId, _conversationId, StringComparison.Ordinal)
                    ? new ChatDocumentScope { Enabled = true, SourceIds = Selected.ToList() } : null;
        }
    }
}
