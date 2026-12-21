using System;
using System.Collections.Generic;
using System.Text.Json;
using PaRuX.Models;

namespace PaRuX.Services
{
    /// <summary>
    /// Pure logic for creating a NEW conversation from an existing one (branch at a message, or full duplicate).
    /// Attachments are copied as metadata only: they keep pointing at the same files on disk (referenced, never duplicated).
    /// </summary>
    public static class ConversationBranching
    {
        public const string BranchTitlePrefix = "Branch of ";
        public const string DuplicateTitlePrefix = "Copy of ";
        private const int MaxTitleLength = 80;

        public static string EnsureMessageId(ChatMessage message)
        {
            if (string.IsNullOrEmpty(message.MessageId)) message.MessageId = Guid.NewGuid().ToString("N");
            return message.MessageId!;
        }

        /// <summary>Branch containing messages [0..messageIndex] inclusive. Returns null for an out-of-range index.</summary>
        public static Conversation? BranchAt(Conversation source, int messageIndex)
        {
            if (source == null || messageIndex < 0 || messageIndex >= source.Messages.Count) return null;
            string parentMessageId = EnsureMessageId(source.Messages[messageIndex]);
            return Build(source, messageIndex + 1, BranchTitlePrefix, parentMessageId);
        }

        public static Conversation? BranchAt(Conversation source, ChatMessage message)
        {
            if (source == null || message == null) return null;
            return BranchAt(source, source.Messages.IndexOf(message));
        }

        public static Conversation Duplicate(Conversation source) =>
            Build(source, source.Messages.Count, DuplicateTitlePrefix, null);

        private static Conversation Build(Conversation source, int count, string prefix, string? parentMessageId)
        {
            var copy = new Conversation
            {
                Title = MakeTitle(prefix, source.Title),
                CodingRunPermissionMode = source.CodingRunPermissionMode,
                IsIncognito = source.IsIncognito,
                ParentConversationId = source.Id,
                ParentMessageId = parentMessageId
            };
            var privateCharacterAttachmentIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (ChatMessage message in source.Messages)
                if (ChatCharacterReferencePolicy.IsLocalTurn(message) && ChatCharacterReferencePolicy.IsOwnedBy(source, message)
                    && message.Attachments != null)
                    foreach (ChatAttachment attachment in message.Attachments)
                        if (!string.IsNullOrEmpty(attachment.Id)) privateCharacterAttachmentIds.Add(attachment.Id);

            for (int i = 0; i < count; i++)
            {
                if (ChatCharacterReferencePolicy.IsStoryTurn(source.Messages[i])) continue;
                ChatMessage clone = CloneMessage(source.Messages[i]);
                if (ChatCharacterReferencePolicy.IsLocalTurn(clone))
                {
                    // A new conversation does not carry the source chat's private reference or derived image.
                    clone.Attachments?.Clear();
                    clone.CharacterReferenceDigest = null;
                    clone.CharacterReferenceDigests = null;
                    clone.CharacterReferenceIndex = null;
                    clone.CharacterReferenceSetSha256 = null;
                    if (clone.PinnedVideoGeneration is { Version: 2 }) clone.PinnedVideoGeneration = null;
                    ClearMediaMetadata(clone);
                }
                else
                {
                    // A viewer-pinned image can also appear on its original ordinary turn.
                    if (clone.Attachments?.RemoveAll(a => privateCharacterAttachmentIds.Contains(a.Id)) > 0)
                        ClearMediaMetadata(clone);
                }
                copy.Messages.Add(clone);
            }
            return copy;
        }

        private static void ClearMediaMetadata(ChatMessage clone)
        {
            clone.MediaJobId = null;
            clone.MediaJobKind = null;
            clone.MediaJobState = null;
            clone.MediaJobError = null;
            clone.MediaProgressPercent = 0;
            clone.MediaProgressStage = null;
            clone.MediaEtaSeconds = null;
            clone.MediaChainVideoPending = false;
        }

        internal static ChatMessage CloneMessage(ChatMessage message)
        {
            // JSON round trip: the shape the history store persists, so future fields clone without extra code.
            ChatMessage clone = JsonSerializer.Deserialize<ChatMessage>(JsonSerializer.Serialize(message)) ?? new ChatMessage();
            clone.RecoverInterruptedText();
            clone.IsStreaming = false;
            return clone;
        }

        public static string MakeTitle(string prefix, string? sourceTitle)
        {
            string baseTitle = string.IsNullOrWhiteSpace(sourceTitle) ? Conversation.DefaultTitle : sourceTitle.Trim();
            string title = prefix + baseTitle;
            return title.Length <= MaxTitleLength ? title : title.Substring(0, MaxTitleLength - 1) + "…";
        }
    }
}
