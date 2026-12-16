using System;
using System.Collections.Generic;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using PaRuX.Models;
using PaRuX.Services;

namespace PaRuX.Views
{
    public sealed partial class ChatView
    {
        private int _renderedMessageBudget = ChatRenderWindowPolicy.InitialMessageBudget;
        private bool _boundedChatRenderingInitialized;

        /// <summary>
        /// Bounds message materialization while retaining the shared conversation-change
        /// handler that retires the old composer and binds the new visible visit.
        /// </summary>
        private void InitializeBoundedChatRendering()
        {
            if (_boundedChatRenderingInitialized) return;
            _boundedChatRenderingInitialized = true;

            Loaded -= OnLoaded;
            Loaded += OnLoadedWindowed;

            ChatSession.Current.MessageAdded -= OnMessageAdded;
            ChatSession.Current.MessageAdded += OnMessageAddedWindowed;
        }

        private void OnLoadedWindowed(object sender, RoutedEventArgs e)
        {
            SyncProfileToggles(SettingsStore.Current.Data.DefaultProfile);
            RebuildMessagesWindowed(resetBudget: true, preserveViewport: false);
            _ = RefreshHeaderAsync();
            _ = LoadSkillsAsync();
        }

        private void OnMessageAddedWindowed(ChatMessage message) =>
            QueueMessagePaint(message, windowed: true);

        private void PaintMessageAddedWindowed(ChatMessage message, Conversation owner)
        {
            // Story commits can retire the active WAV even if a rebuild already drew the row.
            StopStaleStoryNarration();
            // A rebuild can have materialized the exact row already.
            ComposerAttachmentVisit? visit = _boundAttachmentVisit;
            if (!OwnsComposerVisit(owner, visit) || !owner.Messages.Contains(message)
                || _contentPanels.ContainsKey(message)) return;
            EmptyState.Visibility = Visibility.Collapsed;

            if (ChatRenderWindowPolicy.NeedsLiveCompaction(
                    _contentPanels.Count + 1,
                    _renderedMessageBudget))
            {
                // Compact only the current visual visit, never a later queued chat.
                RebuildMessagesWindowed(resetBudget: false, preserveViewport: false, owner: owner);
                return;
            }

            AppendMessageElement(message, true, owner, visit);
            ScrollToBottom(true);
        }

        private void RebuildMessagesWindowed(bool resetBudget, bool preserveViewport, Conversation? owner = null)
        {
            owner ??= ChatSession.Current.Conversation;
            ComposerAttachmentVisit? visit = _boundAttachmentVisit;
            if (!OwnsComposerVisit(owner, visit)) return;

            double oldScrollableHeight = 0;
            double oldOffset = 0;
            if (preserveViewport)
            {
                try
                {
                    MessagesScroll.UpdateLayout();
                    oldScrollableHeight = MessagesScroll.ScrollableHeight;
                    oldOffset = MessagesScroll.VerticalOffset;
                }
                catch { preserveViewport = false; }
            }

            foreach (KeyValuePair<ChatMessage, MessageVisuals> pair in _visuals)
            {
                StopBoard(pair.Value.CaretAnimation);
                StopBoard(pair.Value.ThinkingAnimation);
            }
            ResetMessageVisuals();

            MessagesPanel.Children.Clear();
            _contentPanels.Clear();
            _editingMessages.Clear();
            lock (_dirtyGate) _dirty.Clear();

            List<ChatMessage> messages = owner.Messages;
            _renderedMessageBudget = resetBudget
                ? ChatRenderWindowPolicy.InitialBudget(messages.Count)
                : ChatRenderWindowPolicy.ClampBudget(messages.Count, _renderedMessageBudget);

            int hidden = ChatRenderWindowPolicy.HiddenCount(messages.Count, _renderedMessageBudget);
            if (hidden > 0) MessagesPanel.Children.Add(BuildLoadEarlierMessagesButton(hidden));

            int start = ChatRenderWindowPolicy.StartIndex(messages.Count, _renderedMessageBudget);
            for (int index = start; index < messages.Count; index++)
            {
                // One message that cannot be drawn must not blank the whole conversation.
                try { AppendMessageElement(messages[index], false, owner, visit); }
                catch (Exception ex)
                {
                    Log.Write("Chat message " + index + " could not be rendered: " + ex);
                }
            }

            EmptyState.Visibility = messages.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            UpdateRouteLabel();

            if (!preserveViewport)
            {
                ScrollToBottom(true);
                return;
            }

            // Loading an older page inserts content above the current first visible row. Preserve
            // that row's apparent screen position rather than jumping the reader to the top/bottom.
            try
            {
                MessagesScroll.UpdateLayout();
                double addedHeight = Math.Max(0, MessagesScroll.ScrollableHeight - oldScrollableHeight);
                MessagesScroll.ChangeView(null, oldOffset + addedHeight, null, true);
            }
            catch (Exception ex)
            {
                Log.Write("Preserving chat history viewport failed: " + ex.Message);
            }
        }

        private Button BuildLoadEarlierMessagesButton(int hiddenCount)
        {
            int nextCount = Math.Min(ChatRenderWindowPolicy.HistoryPageSize, hiddenCount);
            var button = new Button
            {
                Content = T("Load ", "Carica ") + nextCount + T(" earlier messages · ", " messaggi precedenti · ") + hiddenCount + T(" hidden", " nascosti"),
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 0, 0, 8),
                Padding = new Thickness(12, 6, 12, 6)
            };
            ToolTipService.SetToolTip(button,
                T("Only the chat visual tree is paged. The complete conversation remains saved and available to PaRuX.", "Solo l'albero visivo della chat è paginato. L'intera conversazione resta salvata e disponibile per PaRuX."));
            button.Click += (s, e) =>
            {
                List<ChatMessage> messages = ChatSession.Current.Conversation.Messages;
                _renderedMessageBudget = ChatRenderWindowPolicy.GrowBudget(
                    messages.Count,
                    _renderedMessageBudget);
                RebuildMessagesWindowed(resetBudget: false, preserveViewport: true);
            };
            return button;
        }
    }
}
