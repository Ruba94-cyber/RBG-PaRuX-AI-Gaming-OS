using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using PaRuX.Models;

namespace PaRuX.Services
{
    /// <summary>
    /// Immutable snapshot representing the draft state of a conversation.
    /// </summary>
    public sealed record ChatDraftSnapshot(
        string ConversationKey,
        string DraftText,
        bool HasDraft,
        DateTimeOffset Timestamp);

    /// <summary>
    /// Pure coordinator managing unsent chat composer drafts per conversation.
    /// Preserves drafts across workspace switches (e.g. Chat -> Model Hub -> Chat)
    /// and between distinct conversation histories.
    /// </summary>
    public sealed class ChatDraftCoordinator
    {
        public const string NewChatDraftKey = "__new_chat_draft__";

        private readonly Dictionary<string, string> _drafts = new(StringComparer.Ordinal);
        // A message edit is never a composer draft or durable history. Copies
        // and reconstructed conversations cannot inherit this weak-key draft.
        private readonly ConditionalWeakTable<ChatMessage, EditState> _messageEdits = new();
        private sealed class EditState
        {
            internal required Conversation Owner { get; init; }
            internal required string Original { get; init; }
            internal MessageEditLease? Active { get; set; }
            internal string? Draft { get; set; }
        }

        internal sealed record MessageEditLease(Conversation Owner, ChatMessage Target, string Original, string InitialText);
        private readonly object _lock = new();

        public static ChatDraftCoordinator Current { get; } = new();

        public void SaveDraft(string? conversationId, string? draftText)
        {
            string key = ResolveKey(conversationId);
            lock (_lock)
            {
                if (string.IsNullOrWhiteSpace(draftText))
                {
                    _drafts.Remove(key);
                }
                else
                {
                    _drafts[key] = draftText;
                }
            }
        }

        public string GetDraft(string? conversationId)
        {
            string key = ResolveKey(conversationId);
            lock (_lock)
            {
                return _drafts.TryGetValue(key, out string? draft) ? draft : string.Empty;
            }
        }

        public bool HasDraft(string? conversationId)
        {
            string key = ResolveKey(conversationId);
            lock (_lock)
            {
                return _drafts.TryGetValue(key, out string? draft) && !string.IsNullOrWhiteSpace(draft);
            }
        }

        public void ClearDraft(string? conversationId)
        {
            string key = ResolveKey(conversationId);
            lock (_lock)
            {
                _drafts.Remove(key);
            }
        }

        internal void ClearDraftIfMatches(string conversationId, string reviewedText)
        {
            string key = ResolveKey(conversationId);
            lock (_lock)
            {
                if (_drafts.TryGetValue(key, out string? current) && string.Equals(current, reviewedText, StringComparison.Ordinal))
                    _drafts.Remove(key);
            }
        }

        internal MessageEditLease? OpenMessageEdit(Conversation owner, ChatMessage target)
        {
            lock (_lock)
            {
                if (owner.IsIncognito || target.Role != "user" || !owner.Messages.Contains(target)) return null;
                string original = target.Content;
                if (_messageEdits.TryGetValue(target, out var state) && !ReferenceEquals(state.Owner, owner))
                    return null;
                if (state is null || state.Original != original)
                {
                    _messageEdits.Remove(target);
                    state = new() { Owner = owner, Original = original };
                    _messageEdits.Add(target, state);
                }
                var lease = new MessageEditLease(owner, target, original, state.Draft ?? original);
                state.Active = lease;
                return lease;
            }
        }

        internal bool CanEditMessage(MessageEditLease lease)
        {
            lock (_lock)
                return OwnsEdit(lease, out _) && OriginalStillPresent(lease);
        }

        internal void SaveMessageEdit(MessageEditLease lease, string text)
        {
            lock (_lock)
                if (OwnsEdit(lease, out var state) && OriginalStillPresent(lease))
                    state.Draft = text == lease.Original ? null : text;
        }

        internal void DiscardMessageEdit(MessageEditLease lease)
        {
            lock (_lock)
                if (OwnsEdit(lease, out var state) && OriginalStillPresent(lease))
                    state.Draft = null;
        }

        internal void CompleteMessageEdit(MessageEditLease lease, string submitted)
        {
            lock (_lock)
                if (OwnsEdit(lease, out var state) && !lease.Owner.IsIncognito
                    && !lease.Owner.Messages.Contains(lease.Target)
                    && string.Equals(state.Draft, submitted, StringComparison.Ordinal))
                    state.Draft = null;
        }

        internal void CloseMessageEdit(MessageEditLease lease)
        {
            lock (_lock)
            {
                if (!OwnsEdit(lease, out var state)) return;
                state.Active = null;
                if (state.Draft is null || !OriginalStillPresent(lease))
                    _messageEdits.Remove(lease.Target);
            }
        }

        private bool OwnsEdit(MessageEditLease lease, out EditState state) =>
            _messageEdits.TryGetValue(lease.Target, out state!) && ReferenceEquals(state.Active, lease);

        private static bool OriginalStillPresent(MessageEditLease lease) => !lease.Owner.IsIncognito
            && lease.Target.Role == "user" && lease.Owner.Messages.Contains(lease.Target)
            && lease.Target.Content == lease.Original;

        public void ClearAll()
        {
            lock (_lock)
            {
                _drafts.Clear();
                _messageEdits.Clear();
            }
        }

        public IReadOnlyDictionary<string, string> GetAllDrafts()
        {
            lock (_lock)
            {
                return new Dictionary<string, string>(_drafts);
            }
        }

        public ChatDraftSnapshot CaptureState(string? conversationId, string? text)
        {
            string key = ResolveKey(conversationId);
            string effectiveText = text ?? string.Empty;
            bool hasDraft = !string.IsNullOrWhiteSpace(effectiveText);
            return new ChatDraftSnapshot(key, effectiveText, hasDraft, DateTimeOffset.UtcNow);
        }

        public static string ResolveKey(string? conversationId) =>
            string.IsNullOrWhiteSpace(conversationId) ? NewChatDraftKey : conversationId.Trim();
    }
}
