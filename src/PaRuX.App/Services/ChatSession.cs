using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using PaRuX.Contracts;
using PaRuX.Models;

namespace PaRuX.Services
{
    /// <summary>
    /// The one live conversation, shared by the main window and the bubble so both
    /// show the same thread and the same in-flight stream.
    /// </summary>
    public sealed partial class ChatSession
    {
        public static ChatSession Current { get; } = new ChatSession();

        private CancellationTokenSource? _cts;
        private readonly object _persistGate = new object();

        private Conversation _conversation = new Conversation();
        private long _conversationRevision;
        internal long ConversationRevision => Interlocked.Read(ref _conversationRevision);

        public Conversation Conversation
        {
            get => _conversation;
            private set
            {
                lock (_persistGate)
                {
                    ChatDocumentScopeState.BindConversation(value.Id);
                    if (!ReferenceEquals(_conversation, value))
                    {
                        _comicDiscussion = null;
                        if (_conversation.Messages is { } oldMessages)
                            foreach (var oldMessage in oldMessages) oldMessage.ChainedVideoImage = null;
                        _conversation = value;
                        Interlocked.Increment(ref _conversationRevision);
                    }
                }
            }
        }

        private bool _isBusy;
        private CancellationTokenSource? _storyRender;
        private (Conversation Owner, string Attempt)? _storyRenderResume;
        public bool IsBusy { get => _isBusy || _storyRender != null; private set => _isBusy = value; }

        private static string T(string en, string it) =>
            System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "it" ? it : en;

        /// <summary>Transient status such as "Waking up PaRuX…"; null when idle.</summary>
        public string? Status { get; private set; }

        /// <summary>The route chosen for the most recent turn, for the composer label.</summary>
        public RouteKind LastRoute { get; private set; } = RouteKind.ChatNormal;

        /// <summary>
        /// Non-null/non-empty forces every subsequent chat-route turn to that server skill id
        /// instead of AUTO routing. Sticky - set by the composer's skill selector and stays
        /// forced until the user picks Auto again. A slash command overrides this for one
        /// message only via SendAsync's oneShotSkillId parameter, without changing this field.
        /// </summary>
        public string? ForcedSkillId { get; set; }

        /// <summary>A different conversation was loaded; views should rebuild from scratch.</summary>
        public event Action? ConversationChanged;

        /// <summary>The current conversation was committed to local history.</summary>
        public event Action? ConversationPersisted;

        public event Action<ChatMessage>? MessageAdded;

        /// <summary>Fires per streamed fragment. Views are expected to throttle.</summary>
        public event Action<ChatMessage>? MessageUpdated;

        public event Action? StateChanged;

        /// <summary>Raised when the bubble asks to surface the thread in the main window.</summary>
        public event Action? OpenInMainRequested;

        private ChatSession() => ChatDocumentScopeState.BindConversation(_conversation.Id);

        public void RequestOpenInMain()
        {
            Action? h = OpenInMainRequested;
            if (h != null) h();
        }

        private void RaiseState()
        {
            Action? h = StateChanged;
            if (h != null) h();
        }

        // ------------------------------------------------------------------
        // Conversation lifecycle
        // ------------------------------------------------------------------

        public void NewConversation()
        {
            Cancel();
            Persist();
            Conversation = new Conversation();
            Action? h = ConversationChanged;
            if (h != null) h();
        }

        public void NewIncognitoConversation()
        {
            Cancel();
            Persist();
            Conversation = new Conversation { Title = T("Incognito chat", "Chat in incognito"), IsIncognito = true };
            Action? h = ConversationChanged;
            if (h != null) h();
        }

        public bool OpenConversation(string id)
        {
            if (Conversation != null && Conversation.Id == id) return true;
            Conversation? loaded = HistoryStore.Load(id);
            if (loaded == null) return false;

            Cancel();
            Persist();
            Conversation = loaded;
            Action? h = ConversationChanged;
            if (h != null) h();
            return true;
        }

        /// <summary>Creates a NEW conversation containing messages up to and including <paramref name="message"/>,
        /// saves it and opens it. The source conversation is untouched.</summary>
        public bool BranchFromMessage(ChatMessage message)
        {
            Conversation? branch = ConversationBranching.BranchAt(Conversation, message);
            if (branch == null) return false;
            return OpenNewConversation(branch);
        }

        private RewindResult? _lastRewind;

        /// <summary>True while the most recent rewind of the open chat can still be undone.</summary>
        public bool CanUndoRewind => ConversationRewind.CanUndo(Conversation, _lastRewind);

        /// <summary>
        /// Removes every message after <paramref name="message"/> from the open chat. The longer chat is kept as a
        /// retained version (Versions) and can be restored with <see cref="UndoLastRewind"/>; nothing is removed while a
        /// reply is being written or when history cannot be written. See <see cref="ConversationRewind"/>.
        /// </summary>
        public RewindResult RewindToMessage(ChatMessage message) => RewindToMessage(message, rewindFiles: false);

        /// <param name="rewindFiles">Also restore the files the coding tasks in the removed messages changed (only what the
        /// agent wrote, never a file the user edited afterwards). The outcome is on <see cref="RewindResult.FileRewind"/>
        /// and is undone together with the chat by <see cref="UndoLastRewind"/>.</param>
        public RewindResult RewindToMessage(ChatMessage message, bool rewindFiles)
        {
            // IsBusy covers a chat turn; a coding task started from the chat keeps working (and appending notices and
            // cards) without marking any message as streaming, so its execution lease is checked as well.
            if (IsBusy || AgentCodingWorkerService.HasActiveExecutionLease)
                return new RewindResult { Status = RewindStatus.Busy, ConversationId = Conversation.Id };
            RewindResult result = ConversationRewind.Rewind(Conversation, message, conversation =>
            {
                conversation.Title = conversation.Title == "New chat" || string.IsNullOrWhiteSpace(conversation.Title)
                    ? HistoryStore.DeriveTitle(conversation)
                    : conversation.Title;
                return HistoryStore.Save(conversation);
            });
            if (result.Status == RewindStatus.Rewound)
            {
                if (rewindFiles && result.RemovedCodeTaskIds.Count > 0)
                {
                    try { result.FileRewind = CodingTaskChangeTracker.Current.RewindFiles(result.RemovedCodeTaskIds); }
                    catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
                    {
                        Log.Write("File rewind failed: " + ex.Message);
                    }
                }
                _lastRewind = result;
                ConversationPersisted?.Invoke();
                ConversationChanged?.Invoke();
            }
            return result;
        }

        /// <summary>Brings back the messages removed by the last rewind. False when that is no longer possible.</summary>
        public bool UndoLastRewind()
        {
            if (IsBusy || !ConversationRewind.Undo(Conversation, _lastRewind, HistoryStore.RestoreBranch)) return false;
            if (_lastRewind?.FileRewind is { CanUndo: true } fileRewind)
            {
                try { CodingTaskChangeTracker.Current.UndoFileRewind(fileRewind); }
                catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
                {
                    Log.Write("Undo of the file rewind failed: " + ex.Message);
                }
            }
            _lastRewind = null;
            if (!Conversation.IsIncognito) ConversationPersisted?.Invoke();
            ConversationChanged?.Invoke();
            return true;
        }

        /// <summary>
        /// Async rewind that also reverses durable applied worktree patches (<see cref="CodeWorktreeApplyService"/>)
        /// alongside direct in-memory agent snapshots when <paramref name="rewindFiles"/> is true.
        /// </summary>
        public async Task<RewindResult> RewindToMessageAsync(ChatMessage message, bool rewindFiles, CancellationToken ct = default)
        {
            if (IsBusy || AgentCodingWorkerService.HasActiveExecutionLease)
                return new RewindResult { Status = RewindStatus.Busy, ConversationId = Conversation.Id };
            RewindResult result = ConversationRewind.Rewind(Conversation, message, conversation =>
            {
                conversation.Title = conversation.Title == "New chat" || string.IsNullOrWhiteSpace(conversation.Title)
                    ? HistoryStore.DeriveTitle(conversation)
                    : conversation.Title;
                return HistoryStore.Save(conversation);
            });
            if (result.Status == RewindStatus.Rewound)
            {
                if (rewindFiles && result.RemovedCodeTaskIds.Count > 0)
                {
                    try { result.FileRewind = await CodingTaskChangeTracker.Current.RewindFilesAsync(result.RemovedCodeTaskIds, ct); }
                    catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
                    {
                        Log.Write("File rewind failed: " + ex.Message);
                    }
                }
                _lastRewind = result;
                ConversationPersisted?.Invoke();
                ConversationChanged?.Invoke();
            }
            return result;
        }

        /// <summary>Async undo of the last rewind, re-applying both durable worktree patches and in-memory snapshots.</summary>
        public async Task<(bool Restored, CodingFileRewindResult? FileUndo)> UndoLastRewindAsync(CancellationToken ct = default)
        {
            if (IsBusy || !ConversationRewind.Undo(Conversation, _lastRewind, HistoryStore.RestoreBranch))
                return (false, null);
            CodingFileRewindResult? fileUndo = null;
            if (_lastRewind?.FileRewind is { CanUndo: true } fileRewind)
            {
                try { fileUndo = await CodingTaskChangeTracker.Current.UndoFileRewindAsync(fileRewind, ct); }
                catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
                {
                    Log.Write("Undo of the file rewind failed: " + ex.Message);
                }
            }
            _lastRewind = null;
            if (!Conversation.IsIncognito) ConversationPersisted?.Invoke();
            ConversationChanged?.Invoke();
            return (true, fileUndo);
        }

        /// <summary>Duplicates a stored conversation (default: the current one) into a new "Copy of …" conversation and opens it.</summary>
        public bool DuplicateConversation(string? id = null)
        {
            Conversation? source = id == null || id == Conversation.Id ? Conversation : HistoryStore.Load(id);
            if (source == null || source.Messages.Count == 0) return false;
            return OpenNewConversation(ConversationBranching.Duplicate(source));
        }

        private bool OpenNewConversation(Conversation created)
        {
            Cancel();
            Persist(); // keep the source's pending changes (also persists lazily-assigned fork message ids)
            if (!created.IsIncognito && !HistoryStore.Save(created)) return false;
            Conversation = created;
            ConversationPersisted?.Invoke();
            Action? h = ConversationChanged;
            if (h != null) h();
            return true;
        }

        public void Persist()
        {
            Conversation current = Conversation;
            bool incomplete = current.Messages.Any(m => m.IsStreaming && m.TextGenerationId != null);
            PersistConversation(current, localCheckpoint: incomplete);
        }

        private void PersistConversation(Conversation c, bool localCheckpoint)
        {
            bool notify = false;
            lock (_persistGate)
            {
                if (c == null || !ReferenceEquals(c, Conversation) || c.IsIncognito || c.Messages.Count == 0)
                    return;
                PrepareConversationAttribution(c);
                notify = HistoryStore.Save(c, localCheckpoint) && !localCheckpoint;
            }
            if (notify && ReferenceEquals(c, Conversation)) ConversationPersisted?.Invoke();
        }

        private static void PrepareConversationAttribution(Conversation conversation)
        {
            if (string.IsNullOrWhiteSpace(conversation.ProjectId) && !string.IsNullOrWhiteSpace(ProjectWorkspaceSession.Current.ProjectId))
                conversation.ProjectId = ProjectWorkspaceSession.Current.ProjectId;
            if (string.IsNullOrWhiteSpace(conversation.Title) || conversation.Title == "New chat")
                conversation.Title = HistoryStore.DeriveTitle(conversation);
        }

        // Synchronous, throttled local SQLite checkpoints: no queued writes can
        // race a later edit or complete reply. Incognito never touches history.
        private sealed class TextCheckpoint
        {
            private readonly ChatSession _session;
            private readonly Conversation _conversation;
            private readonly ChatMessage _reply;
            private long _lastWrite;

            public TextCheckpoint(ChatSession session, Conversation conversation, ChatMessage reply)
            {
                _session = session; _conversation = conversation; _reply = reply;
                _reply.TextGenerationId ??= Guid.NewGuid().ToString("N");
                _reply.TextInterruption = null;
                if (!_conversation.IsIncognito) _session.PersistConversation(_conversation, localCheckpoint: true);
            }

            public void OnFragment()
            {
                if (_conversation.IsIncognito || !ReferenceEquals(_session.Conversation, _conversation) ||
                    !_reply.IsStreaming) return;
                long now = System.Diagnostics.Stopwatch.GetTimestamp();
                if (_lastWrite != 0 && System.Diagnostics.Stopwatch.GetElapsedTime(_lastWrite, now) < TimeSpan.FromSeconds(3))
                    return;
                _lastWrite = now;
                _session.PersistConversation(_conversation, localCheckpoint: true);
            }
        }

        public bool CanResumeInterrupted(ChatMessage message)
        {
            if (IsBusy || GamingManager.Current.IsActive || message.Role != "assistant" || message.IsError ||
                message.IsStreaming || string.IsNullOrEmpty(message.TextGenerationId) ||
                string.IsNullOrEmpty(message.TextInterruption) || string.IsNullOrWhiteSpace(message.Content) ||
                !ReferenceEquals(Conversation.Messages.LastOrDefault(), message) ||
                message.ActionKind != null || message.CodeTaskId != null || message.MediaJobId != null ||
                Conversation.Messages.Any(m => !ChatCharacterReferencePolicy.IsLocalTurn(m) && (m.Attachments?.Count ?? 0) > 0)) return false;
            ChatMessage? user = Conversation.Messages.LastOrDefault(m => m.Role == "user");
            return user != null && RouterService.Classify(user.Content) is
                (RouteKind.ChatFast or RouteKind.ChatNormal or RouteKind.DeepReasoning);
        }

        public Task ResumeInterruptedAsync(ChatMessage message)
        {
            if (!CanResumeInterrupted(message)) return Task.CompletedTask;
            ChatMessage user = Conversation.Messages.Last(m => m.Role == "user");
            RouteKind route = RouterService.Classify(user.Content);
            LastRoute = route;
            message.Usage = null;
            return RunContinueTurnAsync(message, Conversation.Messages.Count - 1, route);
        }

        public void AppendAssistantNotice(string content)
        {
            var notice = new ChatMessage { Role = "assistant", Content = content };
            Conversation.Messages.Add(notice);
            Action<ChatMessage>? added = MessageAdded;
            if (added != null) added(notice);
            Persist();
        }

        public ChatMessage AppendLiveAssistantMessage()
        {
            var message = new ChatMessage { Role = "assistant", Content = string.Empty, IsStreaming = true };
            Conversation.Messages.Add(message);
            Action<ChatMessage>? added = MessageAdded;
            if (added != null) added(message);
            return message;
        }

        public void NotifyMessageUpdated(ChatMessage message)
        {
            Action<ChatMessage>? upd = MessageUpdated;
            if (upd != null) upd(message);
        }

        public void Cancel(bool forgetStoryResume = false)
        {
            if (forgetStoryResume && _storyRenderResume is { } pending
                && ReferenceEquals(pending.Owner, Conversation))
                HistoryStore.ClearStoryRenderResume(pending.Owner, pending.Attempt);
            try { _storyRender?.Cancel(); } catch { }
            CancellationTokenSource? cts = _cts;
            if (cts != null)
            {
                try { cts.Cancel(); } catch { }
            }
        }

        // ------------------------------------------------------------------
        // Turns
        // ------------------------------------------------------------------

        // Acquire the same gate as Conversation's setter for synchronous turn
        // admission. Do not retain it while awaiting the admitted turn.
        internal bool TrySendFromQuickChat(Conversation owner, long revision, string text)
        {
            lock (_persistGate)
            {
                if (!ReferenceEquals(owner, Conversation) || ConversationRevision != revision || owner.IsIncognito
                    || IsBusy || _characterIntake || string.IsNullOrWhiteSpace(text)) return false;
                _ = SendAsync(text);
                return true;
            }
        }

        public Task SendAsync(string text)
        {
            return SendAsync(text, null);
        }

        public Task SendAsync(string text, IReadOnlyList<ChatAttachment>? attachments)
        {
            return SendAsync(text, attachments, null);
        }

        private ChatAttachment? LastGeneratedImage()
        {
            return RouterService.FindLastGeneratedImage(Conversation.Messages.Where(m => !ChatCharacterReferencePolicy.IsLocalTurn(m)).ToList());
        }

        private static readonly Regex StrengthRx = new(
            @"\b(?:strength|denoise|forza)\s*[:=]?\s*(\d{1,3}(?:\.\d+)?)\s*(%)?",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex VariationRx = new(
            @"\b(variazione|variante|reinterpreta|re-?style|variation|variant)\b",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private const double DefaultImg2ImgStrength = 0.6;

        internal static double? TryParseStrength(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return null;
            Match match = StrengthRx.Match(text);
            if (match.Success && double.TryParse(match.Groups[1].Value, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out double value))
            {
                if (match.Groups[2].Success || value > 1.0) value /= 100.0;
                return Math.Clamp(value, 0.05, 1.0);
            }
            return VariationRx.IsMatch(text) ? DefaultImg2ImgStrength : null;
        }

        private static bool hasAudioOnly(IReadOnlyList<ChatAttachment>? attachments) =>
            attachments != null && attachments.Count > 0
            && attachments.All(a => ChatAudioAttachmentPolicy.IsAudioMediaType(a.MediaType));

        /// <summary>
        /// Set by the chat view: shows the Computer Use consent dialog and returns true only on an explicit confirm.
        /// With no handler (no UI), consent is treated as refused.
        /// </summary>
        public Func<string, Conversation, Func<bool>, Task<bool>>? ComputerUseConsentPrompt { get; set; }

        private async Task<bool> AskComputerUseConsentAsync(ChatMessage? user, string? task, Conversation owner,
            long turnRevision, CancellationToken ct)
        {
            var prompt = ComputerUseConsentPrompt;
            bool StillCurrent() => OwnsComputerUseConsentTurn(user, task, owner, turnRevision, ct);
            if (prompt is null || task is null || user is null || !StillCurrent()) return false;
            try { return await prompt(task, owner, StillCurrent).ConfigureAwait(false) && StillCurrent(); }
            catch (Exception ex) { Log.Write("Computer Use consent prompt failed: " + ex.GetType().Name); return false; }
        }

        private bool OwnsComputerUseConsentTurn(ChatMessage? user, string? task, Conversation owner,
            long turnRevision, CancellationToken ct) =>
            !ct.IsCancellationRequested && ReferenceEquals(Conversation, owner) && !owner.IsIncognito
            && user is not null && task is not null && ConversationRevision == turnRevision && user.Content == task
            && ReferenceEquals(user, owner.Messages.LastOrDefault(message => message.Role == "user"));

        public Task SendAsync(string text, IReadOnlyList<ChatAttachment>? attachments, string? oneShotSkillId)
        {
            if (IsBusy || _characterIntake) return Task.CompletedTask;
            bool hasAttachments = attachments != null && attachments.Count > 0;
            if (string.IsNullOrWhiteSpace(text) && !hasAttachments) return Task.CompletedTask;

            var handoff = TextStoryboardCharacterHandoff.Parse(text);
            if (handoff is not TextStoryboardCharacterHandoff.Intent.None)
            {
                if (!Conversation.IsIncognito && !hasAttachments && string.IsNullOrEmpty(oneShotSkillId)
                    && handoff is TextStoryboardCharacterHandoff.Intent.ReadDraft or TextStoryboardCharacterHandoff.Intent.ReadDraftScene)
                    ReadExactTextCharacterDraft(TextStoryboardCharacterHandoff.ReadDraftSceneNumber(text));
                // Only the visible exact composer confirmation can create the new board.
                return Task.CompletedTask;
            }

            if (TextStoryboardDiscussionContext.Parse(text) is { } storyboardDiscussion)
                return DiscussTextStoryboardSceneAsync(storyboardDiscussion, hasAttachments || !string.IsNullOrEmpty(oneShotSkillId));

            // The visual composer owns this local-only file review. Other paths
            // must not reinterpret its exact command as a provider prompt.
            if (StoryboardStillComparison.Parse(text) is not null
                || CharacterReferenceFileReview.CheckReferenceNumber(text) is not null
                || ComicStoryboardBridge.AppendPanelFromComposer(text) is not null
                || ComicStoryboardBridge.AppendPanelsFromComposer(text) is not null
                || ComicStoryChat.ComparePreviousPanelNumber(text) is not null
                || ComicStoryChat.IsSavedStoryReading(text)
                || ComicStoryChat.IsSavedStoryComparison(text)
                || ComicStoryChat.CurrentPanelNumber(text) is not null
                || ComicStoryChat.CurrentPanelPair(text) is not null
                || ComicStoryChat.IsDraftRouteReview(text)) return Task.CompletedTask;
            if (ChatCharacterReferencePolicy.IsReferenceReview(text))
            {
                ReviewCharacterReferences(hasAttachments || !string.IsNullOrEmpty(oneShotSkillId));
                return Task.CompletedTask;
            }

            bool clipRefit = PrintableReferencePhrasing.IsClipRefitIntent(text);
            bool standRefit = PrintableReferencePhrasing.IsStandRefitIntent(text);
            bool moveResizeBore = PrintableHoleRevision.IsLatestBoreMoveResizeIntent(text);
            if (Conversation.IsIncognito && (hasAttachments || !string.IsNullOrEmpty(oneShotSkillId) || clipRefit || standRefit || moveResizeBore
                || RouterService.Classify(text) is not (RouteKind.ChatFast or RouteKind.ChatNormal or RouteKind.DeepReasoning)))
            {
                AddIncognitoTextOnlyNotice();
                return Task.CompletedTask;
            }

            if (ChatCharacterReferencePolicy.TrySceneDirectionCopyFollowUp(text.Trim()) is { } directionCopy)
            {
                CopyStoryboardDirection(directionCopy, incompatibleInput: hasAttachments || !string.IsNullOrEmpty(oneShotSkillId));
                return Task.CompletedTask;
            }

            if (!Conversation.IsIncognito && TryHandleComicDiscussion(text, hasAttachments || !string.IsNullOrEmpty(oneShotSkillId)) is { } discussion)
                return discussion;

            bool incompatiblePrintable = hasAttachments || !string.IsNullOrEmpty(oneShotSkillId);
            if (!Conversation.IsIncognito && (!incompatiblePrintable || clipRefit || standRefit || moveResizeBore)
                && TrySendPrintableFollowUp(text, incompatiblePrintable) is { } printableFollowUp)
                return printableFollowUp;

            var comic = Conversation.IsIncognito ? ComicStoryChat.ParseLiteralPanelSplit(text)
                ?? ComicStoryChat.ParseLiteralEnding(text) ?? ComicStoryChat.ParsePreviousPanelField(text)
                ?? ComicStoryChat.ParseVisualPromptReuse(text)
                ?? ComicStoryChat.ParseLiteralPanelPair(text) ?? ComicStoryChat.ParseDuplicatePanel(text)
                ?? ComicStoryChat.ParseCaptionInsertion(text) : ComicStoryChat.Parse(text);
            if (comic is not null)
                return RunComicStoryAsync(comic, incompatibleInput: hasAttachments || !string.IsNullOrEmpty(oneShotSkillId));

            RouteKind ordinaryRoute = RouterService.Classify(text);
            bool hasTextStoryboard = ChatCharacterReferencePolicy.ReadTextStoryboard(Conversation).Active is not null;
            var character = ChatCharacterReferencePolicy.Parse(text, ordinaryRoute,
                ChatCharacterReferencePolicy.HasPin(Conversation), hasTextStoryboard);
            if (character.Action == ChatCharacterReferencePolicy.Story
                && (ChatCharacterReferencePolicy.IsTextStoryboardPrompt(character.Prompt) || hasTextStoryboard)
                && (Conversation.IsIncognito || hasAttachments || !string.IsNullOrEmpty(oneShotSkillId)))
            {
                if (!Conversation.IsIncognito)
                    RecordStoryNotice(T("Use the text-only storyboard in its saved chat without attachments or a one-time skill.",
                        "Usa lo storyboard testuale nella chat salvata, senza allegati o skill per questo invio."), error: true, persist: false);
                return Task.CompletedTask;
            }
            if (character.Action == ChatCharacterReferencePolicy.Story
                && ChatCharacterReferencePolicy.ParseStoryCommand(character.Prompt).Operation == ChatCharacterReferencePolicy.CheckSceneNarration
                && (Conversation.IsIncognito || hasAttachments || !string.IsNullOrEmpty(oneShotSkillId)))
            {
                if (!Conversation.IsIncognito)
                    RecordStoryNotice(T("Check the saved narration in its storyboard chat, without attachments or a one-time skill.",
                        "Verifica la narrazione nella chat salvata dello storyboard, senza allegati o skill per questo invio."),
                        error: true, persist: false);
                return Task.CompletedTask;
            }
            if (character.Action == ChatCharacterReferencePolicy.Story
                && ChatCharacterReferencePolicy.IsStoryboardRelativeMoveCommand(character.Prompt)
                && (Conversation.IsIncognito || hasAttachments || !string.IsNullOrEmpty(oneShotSkillId)))
            {
                if (!Conversation.IsIncognito)
                    RecordStoryNotice(T("Move the scene in its saved storyboard chat without attachments or a one-time skill.",
                        "Sposta la scena nella chat dello storyboard salvato, senza allegati o skill per questo invio."), error: true, persist: false);
                return Task.CompletedTask;
            }
            if (character.Action == ChatCharacterReferencePolicy.Story
                && ChatCharacterReferencePolicy.IsNamedStoryboardSwapCommand(character.Prompt)
                && (Conversation.IsIncognito || hasAttachments || !string.IsNullOrEmpty(oneShotSkillId)))
            {
                if (!Conversation.IsIncognito)
                    RecordStoryNotice(T("Swap named scenes in their saved storyboard chat without attachments or a one-time skill.",
                        "Scambia le scene per titolo nella chat salvata dello storyboard, senza allegati o skill per questo invio."),
                        error: true, persist: false);
                return Task.CompletedTask;
            }
            if (character.Action == ChatCharacterReferencePolicy.Story
                && ChatCharacterReferencePolicy.IsNamedStoryboardSceneEditCommand(character.Prompt)
                && (Conversation.IsIncognito || hasAttachments || !string.IsNullOrEmpty(oneShotSkillId)))
            {
                RecordStoryNotice(T("Edit the named scene in its saved storyboard chat without attachments or a one-time skill.",
                    "Modifica la scena per titolo nella chat salvata dello storyboard, senza allegati o skill per questo invio."), error: true, persist: false);
                return Task.CompletedTask;
            }
            if (character.Action == ChatCharacterReferencePolicy.Story
                && (ChatCharacterReferencePolicy.ParseStoryCommand(character.Prompt).Operation
                    is ChatCharacterReferencePolicy.RenderSelectedScene or ChatCharacterReferencePolicy.RenderNamedScene)
                && (Conversation.IsIncognito || hasAttachments || !string.IsNullOrEmpty(oneShotSkillId)))
            {
                if (!Conversation.IsIncognito)
                    RecordStoryNotice(T("Render the selected scene in its saved storyboard chat without attachments or a one-time skill.",
                        "Genera la scena nella chat salvata dello storyboard, senza allegati o skill per questo invio."), error: true, persist: false);
                return Task.CompletedTask;
            }
            if (character.Action == ChatCharacterReferencePolicy.Story
                && ChatCharacterReferencePolicy.ParseStoryCommand(character.Prompt).Operation == ChatCharacterReferencePolicy.DiscardFocusedStoryboardResume
                && (Conversation.IsIncognito || hasAttachments || !string.IsNullOrEmpty(oneShotSkillId)))
            {
                if (!Conversation.IsIncognito)
                    RecordStoryNotice(T("Clear the saved scene selection in its storyboard chat without attachments or a one-time skill.",
                        "Rimuovi la selezione salvata nella chat dello storyboard, senza allegati o skill per questo invio."), error: true, persist: false);
                return Task.CompletedTask;
            }
            if (character.Action == ChatCharacterReferencePolicy.Story
                && ChatCharacterReferencePolicy.IsStoryboardPromptComparisonCommand(character.Prompt)
                && (Conversation.IsIncognito || hasAttachments || !string.IsNullOrEmpty(oneShotSkillId)))
            {
                RecordStoryNotice(T("Compare a saved storyboard edit in its chat without attachments or a one-time skill.",
                    "Confronta una modifica dello storyboard nella sua chat salvata, senza allegati o skill per questo invio."), error: true, persist: false);
                return Task.CompletedTask;
            }
            if (character.Action == ChatCharacterReferencePolicy.Story
                && ChatCharacterReferencePolicy.IsNamedStoryboardSceneInspection(character.Prompt)
                && (Conversation.IsIncognito || hasAttachments || !string.IsNullOrEmpty(oneShotSkillId)))
            {
                RecordStoryNotice(T("Review a named scene in its saved storyboard chat without attachments or a one-time skill.",
                    "Rivedi una scena per titolo nella chat salvata dello storyboard, senza allegati o skill per questo invio."), error: true);
                return Task.CompletedTask;
            }
            if (character.Action == ChatCharacterReferencePolicy.Story
                && ChatCharacterReferencePolicy.ParseStoryCommand(character.Prompt).Operation == ChatCharacterReferencePolicy.RestoreMissingStoryboardClip
                && (Conversation.IsIncognito || hasAttachments || !string.IsNullOrEmpty(oneShotSkillId)))
            {
                if (!Conversation.IsIncognito)
                    RecordStoryNotice(T("Restore the missing copy in the original storyboard chat without attachments or a one-time skill.",
                        "Ripristina la copia mancante nella chat originale dello storyboard, senza allegati o skill per questo invio."),
                        error: true, persist: false);
                return Task.CompletedTask;
            }
            if (character.Action == ChatCharacterReferencePolicy.Story
                && ChatCharacterReferencePolicy.ParseStoryCommand(character.Prompt).Operation == ChatCharacterReferencePolicy.RecoverStoryboardClip
                && (Conversation.IsIncognito || hasAttachments || !string.IsNullOrEmpty(oneShotSkillId)))
            {
                if (!Conversation.IsIncognito)
                    RecordStoryNotice(T("Recover the clip in its saved storyboard chat, without attachments or a one-time skill.",
                        "Recupera la clip nella chat salvata dello storyboard, senza allegati o skill per questo invio."),
                        error: true, persist: false);
                return Task.CompletedTask;
            }
            if (character.Action == ChatCharacterReferencePolicy.Story
                && ChatCharacterReferencePolicy.ParseStoryCommand(character.Prompt).Operation == ChatCharacterReferencePolicy.CheckStoryboardRange
                && (Conversation.IsIncognito || hasAttachments || !string.IsNullOrEmpty(oneShotSkillId)))
            {
                if (!Conversation.IsIncognito)
                    RecordStoryNotice(T("Check the selected clip files in their saved storyboard chat, without attachments or a one-time skill.",
                        "Verifica i file delle clip selezionate nella chat salvata dello storyboard, senza allegati o skill per questo invio."),
                        error: true, persist: false);
                return Task.CompletedTask;
            }
            if (character.Action == ChatCharacterReferencePolicy.Story
                && ChatCharacterReferencePolicy.ParseStoryCommand(character.Prompt).Operation is (ChatCharacterReferencePolicy.ExportPortraitStoryboard or ChatCharacterReferencePolicy.ExportNarratedPortraitStoryboard)
                && (Conversation.IsIncognito || hasAttachments || !string.IsNullOrEmpty(oneShotSkillId)))
            {
                if (!Conversation.IsIncognito)
                    RecordStoryNotice(T("Export the saved storyboard as a portrait video from its original chat, without attachments or a one-time skill.",
                        "Esporta lo storyboard salvato come video verticale dalla chat originale, senza allegati o skill per questo invio."),
                        error: true, persist: false);
                return Task.CompletedTask;
            }
            if (character.Action == ChatCharacterReferencePolicy.Story
                && ChatCharacterReferencePolicy.ParseStoryCommand(character.Prompt).Operation is
                    (ChatCharacterReferencePolicy.ExportNarratedStoryboardInOrder or ChatCharacterReferencePolicy.ExportNarratedStoryboardHoldLastFrame)
                && (Conversation.IsIncognito || hasAttachments || !string.IsNullOrEmpty(oneShotSkillId)))
            {
                if (!Conversation.IsIncognito)
                    RecordStoryNotice(T("Export the selected clips with their saved narration in the original storyboard chat, without new attachments or a one-time skill.",
                        "Esporta le clip selezionate con la narrazione salvata nella chat originale dello storyboard, senza nuovi allegati o skill per questo invio."),
                        error: true, persist: false);
                return Task.CompletedTask;
            }
            if (character.Action == ChatCharacterReferencePolicy.Story
                && ChatCharacterReferencePolicy.ParseStoryCommand(character.Prompt).Operation == ChatCharacterReferencePolicy.ExportStoryboardFadeJoins
                && (Conversation.IsIncognito || hasAttachments || !string.IsNullOrEmpty(oneShotSkillId)))
            {
                if (!Conversation.IsIncognito)
                    RecordStoryNotice(T("Export fade joins in the original saved storyboard chat, without new attachments or a one-time skill.",
                        "Esporta le dissolvenze nella chat originale dello storyboard salvato, senza nuovi allegati o skill per questo invio."),
                        error: true, persist: false);
                return Task.CompletedTask;
            }
            if (character.Action == ChatCharacterReferencePolicy.Story
                && ChatCharacterReferencePolicy.IsStoryboardSceneRangeCommand(character.Prompt)
                && (Conversation.IsIncognito || hasAttachments || !string.IsNullOrEmpty(oneShotSkillId)))
            {
                RecordStoryNotice(T("Review a scene range in its saved storyboard chat without attachments or a one-time skill.",
                    "Rivedi l’intervallo nella chat salvata dello storyboard, senza allegati o skill per questo invio."), error: true);
                return Task.CompletedTask;
            }
            if (character.Action == ChatCharacterReferencePolicy.Story
                && ChatCharacterReferencePolicy.IsStoryboardScenePairCommand(character.Prompt)
                && (Conversation.IsIncognito || hasAttachments || !string.IsNullOrEmpty(oneShotSkillId)))
            {
                RecordStoryNotice(T("Compare scenes in their saved storyboard chat without attachments or a one-time skill.",
                    "Confronta le scene nella chat salvata dello storyboard, senza allegati o skill per questo invio."),
                    error: true, persist: false);
                return Task.CompletedTask;
            }
            if (character.Action == ChatCharacterReferencePolicy.Story
                && ChatCharacterReferencePolicy.IsStoryboardTitleSearchCommand(character.Prompt)
                && (Conversation.IsIncognito || hasAttachments || !string.IsNullOrEmpty(oneShotSkillId)))
            {
                if (!Conversation.IsIncognito)
                    RecordStoryNotice(T("Find scenes in their saved storyboard chat without attachments or a one-time skill.",
                        "Cerca le scene nella chat salvata dello storyboard, senza allegati o skill per questo invio."),
                        error: true, persist: false);
                return Task.CompletedTask;
            }
            if (character.Action == ChatCharacterReferencePolicy.Story
                && ChatCharacterReferencePolicy.IsStoryboardProgressCommand(character.Prompt)
                && (Conversation.IsIncognito || hasAttachments || !string.IsNullOrEmpty(oneShotSkillId)))
            {
                RecordStoryNotice(T("Review storyboard progress in its saved chat, without attachments or a one-time skill.",
                    "Rivedi l’avanzamento nella chat salvata dello storyboard, senza allegati o skill per questo invio."), error: true, persist: false);
                return Task.CompletedTask;
            }
            const string narrationDelay = ChatCharacterReferencePolicy.NarrationDelayCommand;
            bool explicitNarrationDelay = character.Action == ChatCharacterReferencePolicy.Story
                && character.Prompt.StartsWith(narrationDelay, StringComparison.OrdinalIgnoreCase)
                && (character.Prompt.Length == narrationDelay.Length || char.IsWhiteSpace(character.Prompt[narrationDelay.Length]));
            if (character.Action == ChatCharacterReferencePolicy.Story
                && (explicitNarrationDelay || ChatCharacterReferencePolicy.TryNarrationDelayFollowUp(text.Trim()) is not null))
            {
                if (Conversation.IsIncognito) return Task.CompletedTask;
                var delay = ChatCharacterReferencePolicy.ParseStoryCommand(character.Prompt);
                if (hasAttachments || !string.IsNullOrEmpty(oneShotSkillId) || delay.Operation != narrationDelay)
                {
                    RecordStoryNotice(T("Use “Delay narration for storyboard scene 2 by 250 ms” in the saved storyboard, without attachments or a one-time skill.",
                        "Usa «Ritarda la narrazione della scena 2 dello storyboard di 250 ms» nello storyboard salvato, senza allegati o skill per questo invio."),
                        error: true, persist: false);
                    return Task.CompletedTask;
                }
                return DelayStoryNarrationAsync(delay.Number, delay.Milliseconds);
            }
            const string narrationGain = "narration-gain";
            bool explicitNarrationGain = character.Action == ChatCharacterReferencePolicy.Story
                && character.Prompt.StartsWith(narrationGain, StringComparison.OrdinalIgnoreCase)
                && (character.Prompt.Length == narrationGain.Length || char.IsWhiteSpace(character.Prompt[narrationGain.Length]));
            if (Conversation.IsIncognito && character.Action == ChatCharacterReferencePolicy.Story
                && (explicitNarrationGain || ChatCharacterReferencePolicy.TryNarrationGainFollowUp(text.Trim()) is not null))
            {
                RecordStoryNotice(T("Adjust narration in its saved storyboard chat. No audio was changed.",
                    "Regola la narrazione nella sua chat con lo storyboard salvato. Nessun audio è cambiato."), error: true);
                return Task.CompletedTask;
            }
            if (character.Action == ChatCharacterReferencePolicy.EditPinnedReference
                && (Conversation.IsIncognito || !string.IsNullOrEmpty(oneShotSkillId)))
            {
                RecordCharacterNotice(T("Edit the pinned reference in its saved chat without a one-time skill. No image edit was started.",
                    "Modifica il riferimento fissato nella sua chat salvata, senza una skill per questo invio. Nessuna modifica dell’immagine è stata avviata."), error: true);
                return Task.CompletedTask;
            }
            if (Conversation.IsIncognito && ChatCharacterReferencePolicy.IsExplicitPinnedAnimation(character.Action))
            {
                RecordCharacterNotice(T("Pinned character references are unavailable in private chats. No video was started.",
                    "I riferimenti fissati dei personaggi non sono disponibili nelle chat in incognito. Non è stato avviato alcun video."), error: true);
                return Task.CompletedTask;
            }
            if (!Conversation.IsIncognito && character.Action != null)
            {
                if (ChatCharacterReferencePolicy.IsExplicitPinnedAnimation(character.Action) && !string.IsNullOrEmpty(oneShotSkillId))
                {
                    RecordCharacterNotice(T("Animate the pinned reference without a one-time skill.",
                        "Anima il riferimento fissato senza una skill per questo invio."), error: true);
                    return Task.CompletedTask;
                }
                if (explicitNarrationGain && !string.IsNullOrEmpty(oneShotSkillId))
                {
                    RecordStoryNotice(T("Adjust storyboard narration without a one-time skill.",
                        "Regola la narrazione dello storyboard senza una skill per questo invio."), error: true);
                    return Task.CompletedTask;
                }
                return SendCharacterTurnAsync(character.Action, character.Prompt, attachments);
            }

            RouteKind route = hasAttachments ? RouterService.ClassifyWithAttachment(text) : ordinaryRoute;
            if (RouterService.UsesPriorGeneratedImage(route) && !hasAttachments
                && RouterService.ShouldAttachPriorGeneratedImage(route, text))
            {
                ChatAttachment? lastImage = LastGeneratedImage();
                if (lastImage != null)
                {
                    attachments = new List<ChatAttachment> { lastImage };
                    hasAttachments = true;
                    route = RouterService.ClassifyWithAttachment(text);
                }
            }
            bool audioOnly = hasAudioOnly(attachments);
            // Audio is not an image: it goes to the local speech engine via Core, so the Vision route does not apply.
            if (audioOnly && route is RouteKind.VisionDelegated) route = RouteKind.ChatNormal;
            LastRoute = route;
            // A message that asks for an image or video will take the GPU in a moment: let Core start ComfyUI now (a hint; Core may refuse).
            if (route is RouteKind.Image or RouteKind.ImageEdit or RouteKind.Video) MediaPrewarmClient.Request("chat-media-intent");

            var userMessage = new ChatMessage
            {
                Role = "user",
                Content = string.IsNullOrWhiteSpace(text) ? (audioOnly ? "Transcribe this audio." : "Describe this image.") : text.Trim(),
                Route = RouterService.Label(route)
            };
            if (hasAttachments) userMessage.Attachments.AddRange(attachments!);
            Conversation.Messages.Add(userMessage);
            Action<ChatMessage>? added = MessageAdded;
            if (added != null) added(userMessage);

            bool eligibleForForcedModelRoute = !Conversation.IsIncognito && route is (RouteKind.ChatFast or RouteKind.ChatNormal or RouteKind.DeepReasoning)
                && !Conversation.Messages.Any(message => !ChatCharacterReferencePolicy.IsLocalTurn(message)
                    && message.Attachments != null && message.Attachments.Count > 0);
            RouteRequest? forcedModelRoute = eligibleForForcedModelRoute
                ? ModelRoutingClient.Current.TakeForcedNextChatRoute()
                : null;
            return RunTurnAsync(route, oneShotSkillId, forcedModelRoute);
        }

        private void AddIncognitoTextOnlyNotice()
        {
            var notice = new ChatMessage
            {
                Role = "assistant",
                Content = T("Incognito Chat supports text only. Attachments, media, and actions require a normal chat.",
                    "La chat in incognito supporta solo il testo. Allegati, contenuti multimediali e azioni richiedono una chat normale."),
                IsError = true
            };
            Conversation.Messages.Add(notice);
            MessageAdded?.Invoke(notice);
        }

        internal static long CharacterImageLimit =>
            Math.Min(ChatCharacterReferencePolicy.MaximumBytes,
                Math.Max(1L, SettingsStore.Current.Data.MaxImageMegabytes) * 1024L * 1024L);

        private bool _characterIntake;

        private static bool IsManagedCharacterImage(ChatAttachment image) =>
            ChatCharacterReferencePolicy.IsManagedSource(image, AppPaths.AttachmentsDir, AppPaths.GeneratedImagesDir);

        private async Task<string?> CaptureCharacterImageAsync(ChatAttachment image)
        {
            if (!IsManagedCharacterImage(image)) return null;
            _characterIntake = true;
            try
            {
                return await ChatCharacterReferencePolicy.CaptureDigestAsync(image, CharacterImageLimit, CancellationToken.None);
            }
            catch (Exception ex) when (ex is IOException or ArgumentException or NotSupportedException or UnauthorizedAccessException)
            {
                return null;
            }
            finally { _characterIntake = false; }
        }

        private sealed record StoryboardVideoOrigin(Conversation Owner, string OwnerId, long Visit,
            ChatCharacterReferencePolicy.Storyboard Board, ChatMessage Request,
            ChatCharacterReferencePolicy.StoryboardVideoSource Source);

        private async Task SendCharacterTurnAsync(string action, string prompt, IReadOnlyList<ChatAttachment>? input,
            string? replayDigest = null, string? storySceneId = null, string? storyScopeId = null,
            CancellationToken storyCancellation = default, Action? requireSavedStoryDispatch = null)
        {
            bool isRenderStep = storyCancellation.CanBeCanceled && _storyRender is { } batch && batch.Token == storyCancellation;
            if (storyCancellation.CanBeCanceled && !isRenderStep) return;
            storyCancellation.ThrowIfCancellationRequested();
            requireSavedStoryDispatch?.Invoke();
            Conversation owner = Conversation;
            if (action == ChatCharacterReferencePolicy.Story)
            {
                await SendCharacterStoryAsync(prompt, input);
                return;
            }
            if (action is ChatCharacterReferencePolicy.PinSet or ChatCharacterReferencePolicy.UseSetReference)
            {
                await SendCharacterReferenceSetTurnAsync(owner, action, prompt, input);
                return;
            }
            if (action == ChatCharacterReferencePolicy.Pin)
            {
                await PinAttachedCharacterAsync(owner, prompt, input);
                return;
            }
            if (action == ChatCharacterReferencePolicy.Clear)
            {
                if (input is { Count: > 0 })
                {
                    RecordCharacterNotice(T("To clear the character reference, send /character clear without attachments.",
                        "Per rimuovere il riferimento, invia /character clear senza allegati."), error: true);
                    return;
                }
                AddCharacterMessage("user", ChatCharacterReferencePolicy.Clear, "/character clear");
                RecordCharacterNotice(T("Character reference cleared in this chat.", "Riferimento del personaggio rimosso da questa chat."));
                return;
            }
            if (action == ChatCharacterReferencePolicy.EditPinnedReference)
            {
                await SendPinnedCharacterEditAsync(owner, prompt, input);
                return;
            }
            if (ChatCharacterReferencePolicy.IsExplicitPinnedAnimation(action))
            {
                bool byNumber = action == ChatCharacterReferencePolicy.AnimateNumberedPinnedReference;
                int number = 0;
                string motion = prompt;
                if (string.IsNullOrWhiteSpace(prompt) || input is { Count: > 0 } ||
                    byNumber && !ChatCharacterReferencePolicy.TryReadNumberedPinnedMotion(prompt, out number, out motion))
                {
                    RecordCharacterNotice(byNumber
                        ? T("Say Animate the pinned character reference 2: followed by the movement, without attachments.",
                            "Scrivi Anima il riferimento fissato del personaggio 2: seguito dal movimento, senza allegati.")
                        : T("Say Animate the pinned character reference: followed by the movement, without attachments.",
                            "Scrivi Anima il riferimento fissato del personaggio: seguito dal movimento, senza allegati."), error: true);
                    return;
                }
                long visit = ConversationRevision;
                var numbered = byNumber
                    ? ChatCharacterReferencePolicy.ChooseNumberedPinnedVideoReference(owner, number, CharacterImageLimit) : null;
                if (byNumber && (numbered is null || GamingManager.Current.IsActive || _characterIntake
                    || HistoryStore.CaptureNamedStoryboardCheckpoint(owner.Id, readOnly: true) is not { } saved
                    || !HistoryStore.MatchesNamedStoryboardEditableHistory(owner, saved)
                    || !ChatCharacterReferencePolicy.MatchesSavedNumberedVideoPin(saved.Conversation, owner.Id,
                        numbered.Source.Pin.MessageId, number, numbered.SetSha256, CharacterImageLimit)
                    || !ReferenceEquals(owner, Conversation) || visit != ConversationRevision))
                {
                    if (ReferenceEquals(owner, Conversation) && visit == ConversationRevision)
                    {
                        Status = T("That exact reference number is not confirmed in this saved chat. No video was started.",
                            "Quel numero di riferimento esatto non è confermato in questa chat salvata. Non è stato avviato alcun video.");
                        RaiseState();
                    }
                    return;
                }
                var pinned = byNumber ? numbered?.Source : ChatCharacterReferencePolicy.ChoosePinnedVideoReference(owner, CharacterImageLimit);
                if (pinned is null || !IsManagedCharacterImage(pinned.Image))
                {
                    RecordCharacterNotice(T("Pin a supported local PNG, JPEG or WebP character image in this chat first. No video was started.",
                        "Fissa prima in questa chat un’immagine locale PNG, JPEG o WebP del personaggio. Non è stato avviato alcun video."), error: true);
                    return;
                }
                // Older saved pins may not yet have a message ID. Assign one to
                // this exact event, never reuse another event with the same digest.
                string pinId = ConversationBranching.EnsureMessageId(pinned.Pin);
                if (!LocalStoryboardRenderArchive.IsCanonicalId(pinId)
                    || owner.Messages.Count(message => message.MessageId == pinId) != 1)
                {
                    RecordCharacterNotice(T("This pinned reference is ambiguous. Pin it again explicitly before animating.",
                        "Il riferimento fissato è ambiguo. Fissalo di nuovo esplicitamente prima di animarlo."), error: true);
                    return;
                }
                LastRoute = RouteKind.Video;
                var turn = AddCharacterMessage("user", ChatCharacterReferencePolicy.Video, motion, pinned.Image, pinned.Digest,
                    storyLifecycleParentId: pinId, referenceNumber: numbered?.Number,
                    referenceSetSha256: numbered?.SetSha256);
                bool OwnsNumberedVideo() => numbered is not null && ReferenceEquals(owner, Conversation)
                    && visit == ConversationRevision && !owner.IsIncognito && !GamingManager.Current.IsActive
                    && ReferenceEquals(owner.Messages.LastOrDefault(m => m.Role == "user"), turn)
                    && turn.Content == motion && turn.CharacterReferenceIndex == numbered.Number
                    && turn.CharacterReferenceSetSha256 == numbered.SetSha256
                    && ChatCharacterReferencePolicy.MatchesPinnedVideoRequest(owner, turn, CharacterImageLimit);
                await RunTurnAsync(RouteKind.Video, oneShotSkillId: null, forcedModelRoute: null,
                    ownsNumberedVideoInput: numbered is null ? null : OwnsNumberedVideo);
                return;
            }
            if (action == ChatCharacterReferencePolicy.Video)
            {
                if (string.IsNullOrWhiteSpace(prompt) || input is { Count: > 0 })
                {
                    RecordCharacterNotice(T("Send /character video followed by the movement, without attachments.",
                        "Invia /character video seguito dal movimento, senza allegati."), error: true);
                    return;
                }
                var (still, stillDigest) = storySceneId is null
                    ? ChatCharacterReferencePolicy.ChooseOrdinaryCharacterVideoStill(owner, CharacterImageLimit)
                    : ChatCharacterReferencePolicy.ChooseActiveStoryboardStill(owner, CharacterImageLimit, storySceneId, storyScopeId);
                if (still == null || !IsManagedCharacterImage(still))
                {
                    if (storySceneId != null)
                        RecordStoryNotice(T("Create a verified image for this scene with /character story image N before generating its clip.",
                            "Crea un’immagine verificata per questa scena con /character story image N prima di generare la clip."), error: true);
                    else
                        RecordCharacterNotice(T("The video needs a verified image from the latest request for this character in this chat. Wait for it to finish, or create a new image with /character.",
                            "Il video richiede un’immagine verificata dell’ultima richiesta per questo personaggio in questa chat. Attendi che sia pronta o creane una nuova con /character."), error: true);
                    return;
                }
                requireSavedStoryDispatch?.Invoke();
                long videoVisit = ConversationRevision;
                string videoOwnerId = owner.Id;
                var videoBoard = storySceneId is null ? null : ChatCharacterReferencePolicy.ReadStoryboard(owner);
                var videoSource = storySceneId is null ? null : ChatCharacterReferencePolicy.StoryboardVideoSource.Capture(still, stillDigest);
                if (storySceneId is not null && (videoBoard is null || videoSource is null))
                {
                    RecordStoryNotice(T("The selected still has no verifiable storyboard receipt. Create it again before animating.",
                        "L’immagine scelta non ha una ricevuta verificabile. Ricreala prima di animarla."), error: true, persist: false);
                    return;
                }
                LastRoute = RouteKind.Video;
                var videoRequest = AddCharacterMessage("user", ChatCharacterReferencePolicy.Video, prompt, still, stillDigest,
                    storySceneId: storySceneId, storyScopeId: storyScopeId);
                var storyboardVideoOrigin = videoBoard is null || videoSource is null ? null
                    : new StoryboardVideoOrigin(owner, videoOwnerId, videoVisit, videoBoard, videoRequest, videoSource);
                await RunTurnAsync(RouteKind.Video, oneShotSkillId: null, forcedModelRoute: null, storyCancellation,
                    requireSavedStoryDispatch: requireSavedStoryDispatch, storyboardVideoOrigin: storyboardVideoOrigin);
                return;
            }
            if (action != ChatCharacterReferencePolicy.Edit)
            {
                RecordCharacterNotice(T("Attach one image and send /character pin. Then use /character followed by the new scene, or /character video followed by movement to animate the scene. Use /character story for a storyboard. To remove the reference, use /character clear.",
                    "Allega un’immagine e invia /character pin. Poi scrivi /character seguito dalla nuova scena, oppure /character video seguito dal movimento per animarla. Usa /character story per uno storyboard. Per rimuovere il riferimento, usa /character clear."));
                return;
            }

            var (image, pinnedDigest) = ChatCharacterReferencePolicy.ChooseEditSource(owner, input, CharacterImageLimit);
            string? digest = image == null || !IsManagedCharacterImage(image)
                ? null : replayDigest ?? pinnedDigest ?? await CaptureCharacterImageAsync(image);
            if (!ReferenceEquals(owner, Conversation) || (IsBusy && !isRenderStep)) return;
            storyCancellation.ThrowIfCancellationRequested();
            if (image == null || !ChatCharacterReferencePolicy.IsDigest(digest))
            {
                RecordCharacterNotice(T("No usable character reference in this chat. Attach one supported image or pin one with /character pin.",
                    "Nessun riferimento utilizzabile in questa chat. Allega una sola immagine supportata o fissala con /character pin."), error: true);
                return;
            }
            requireSavedStoryDispatch?.Invoke();
            LastRoute = RouteKind.ImageEdit;
            // The batch must not start detached media work that can outlive
            // its exact saved selection. Its awaited job path owns startup.
            if (!isRenderStep) MediaPrewarmClient.Request("chat-media-intent");
            AddCharacterMessage("user", ChatCharacterReferencePolicy.Edit, prompt, image, digest, storySceneId: storySceneId, storyScopeId: storyScopeId);
            await RunTurnAsync(RouteKind.ImageEdit, oneShotSkillId: null, forcedModelRoute: null, storyCancellation,
                requireSavedStoryDispatch: requireSavedStoryDispatch);
        }

        private void SearchSavedStoryboardTitles(Conversation owner, long visit,
            ChatCharacterReferencePolicy.Storyboard? board, string fragment)
        {
            bool Current() => ReferenceEquals(Conversation, owner) && ConversationRevision == visit && !owner.IsIncognito
                && !IsBusy && !_characterIntake && _comicDiscussion is null && !GamingManager.Current.IsActive;
            lock (_persistGate)
            {
                if (!Current()) return;
                var checkpoint = board is null || fragment.Length == 0 ? null
                    : HistoryStore.CaptureNamedStoryboardCheckpoint(owner.Id, readOnly: true);
                if (!Current()) return;
                if (board is null || checkpoint is null || !HistoryStore.MatchesNamedStoryboardEditableHistory(owner, checkpoint)
                    || ChatCharacterReferencePolicy.FindSavedStoryboardSceneTitles(owner, checkpoint.Conversation, board, fragment) is not { } matches)
                {
                    if (Current()) RecordStoryNotice(T("Open the exact saved storyboard and put part of a scene title in quotes.",
                        "Apri lo storyboard salvato e racchiudi tra virgolette parte del titolo di una scena."),
                        error: true, persist: false);
                    return;
                }
                if (HistoryStore.CaptureNamedStoryboardCheckpoint(owner.Id, readOnly: true)?.Identity != checkpoint.Identity
                    || !Current() || !HistoryStore.MatchesNamedStoryboardEditableHistory(owner, checkpoint)) return;
                RecordStoryNotice(matches.Length == 0
                    ? T("No scene titles match in this saved storyboard.", "Nessun titolo corrisponde in questo storyboard salvato.")
                    : T("Matching saved scene titles:", "Titoli delle scene salvate corrispondenti:") + "\n"
                        + string.Join("\n", matches.Select(row => $"{row.Number}. {row.Title}")),
                    persist: false);
            }
        }

        private async Task SendCharacterStoryAsync(string prompt, IReadOnlyList<ChatAttachment>? input)
        {
            var command = ChatCharacterReferencePolicy.ParseStoryCommand(prompt);
            if (TryHandleTextStoryboard(prompt, command, input)) return;
            if (command.Operation == "reopen" && (IsBusy || _characterIntake
                || ChatCharacterReferencePolicy.HasActiveStoryJobs(Conversation))) return;
            if (command.Operation == "invalid" || input is { Count: > 0 })
            {
                RecordStoryNotice(StoryHelp(), error: true, persist: !ChatCharacterReferencePolicy.IsStoryboardScenePairCommand(prompt) && !ChatCharacterReferencePolicy.IsNamedStoryboardSwapCommand(prompt)
                    && !ChatCharacterReferencePolicy.IsStoryboardRelativeMoveCommand(prompt));
                return;
            }

            if (command.Operation == "reopen")
            {
                CommitStoryboardReopen(Conversation, ConversationRevision);
                return;
            }

            long boardVisit = ConversationRevision;
            Conversation boardOwner = Conversation;
            var board = ChatCharacterReferencePolicy.ReadStoryboard(boardOwner);
            if (command.Operation is ChatCharacterReferencePolicy.MoveStoryboardSceneBefore or ChatCharacterReferencePolicy.MoveStoryboardSceneAfter or ChatCharacterReferencePolicy.MoveNamedStoryboardSceneRelative)
            {
                MoveCharacterStoryboardSceneRelative(boardOwner, boardVisit, board, command);
                return;
            }
            if (command.Operation == ChatCharacterReferencePolicy.SwapNamedStoryboardScenes)
            {
                SwapNamedCharacterStoryboardScenes(boardOwner, boardVisit, board, command);
                return;
            }
            if (command.Operation is ChatCharacterReferencePolicy.CompareStoryboardScenes
                or ChatCharacterReferencePolicy.CompareNamedStoryboardScenes)
            {
                ReviewSavedStoryboardScenePair(boardOwner, boardVisit, board, command);
                return;
            }
            if (command.Operation == ChatCharacterReferencePolicy.FindStoryboardScenes)
            {
                SearchSavedStoryboardTitles(boardOwner, boardVisit, board, command.Text);
                return;
            }
            if (command.Operation == ChatCharacterReferencePolicy.ShowStoryboardProgress)
            {
                if (boardOwner.IsIncognito || !ReferenceEquals(boardOwner, Conversation) || boardVisit != ConversationRevision) return;
                var persisted = board is null ? null : HistoryStore.Load(boardOwner.Id);
                var resume = persisted is null ? null : HistoryStore.ReadStoryRenderResume(boardOwner, readOnly: true);
                if (!ReferenceEquals(boardOwner, Conversation) || boardVisit != ConversationRevision) return;
                if (board is null || persisted is null
                    || ChatCharacterReferencePolicy.ReadSavedStoryboardProgress(boardOwner, persisted, board, CharacterImageLimit, resume) is not { } progress)
                {
                    RecordStoryNotice(T("The current storyboard progress does not match an exact saved board. No progress was shown.",
                        "L’avanzamento corrente non corrisponde a uno storyboard salvato verificabile. Nessun avanzamento mostrato."),
                        error: true, persist: false);
                    return;
                }

                // A later change to the private receipt may preserve the visible
                // board. Withhold its target rather than suggesting stale work.
                if (resume is not null && progress.HasSavedSelection
                    && !ChatCharacterReferencePolicy.SameSavedStoryRenderSelection(resume, HistoryStore.ReadStoryRenderResume(boardOwner, readOnly: true)))
                    progress = progress with { HasSavedSelection = false, FocusedResume = null };
                if (!ReferenceEquals(boardOwner, Conversation) || boardVisit != ConversationRevision || boardOwner.IsIncognito) return;

                var lines = new List<string>
                {
                    board.Title,
                    T($"Saved storyboard progress: {progress.SceneCount} scenes.",
                        $"Avanzamento dello storyboard salvato: {progress.SceneCount} scene."),
                    T("Based on saved records. No media or receipts were verified and no render was started.",
                        "Basato sui dati salvati. Nessun media o ricevuta verificati e nessuna generazione avviata.")
                };
                if (progress.Busy)
                    lines.Add(T("A storyboard job is active. Check progress again when it has settled.",
                        "C’è un lavoro attivo sullo storyboard. Ricontrolla l’avanzamento quando sarà terminato."));
                else if (progress.SceneCount == 0)
                    lines.Add(T("No scenes yet.", "Non ci sono ancora scene."));
                else
                {
                    if (progress.FocusedResume is { } focus)
                    {
                        lines.Add(T($"Saved render: only scene {focus.Number}.",
                            $"Generazione salvata: solo la scena {focus.Number}."));
                        lines.Add(focus.Next switch
                        {
                            ChatCharacterReferencePolicy.SceneRenderStage.Image => T("Saved history: the image is still needed.",
                                "Cronologia salvata: manca ancora l’immagine."),
                            ChatCharacterReferencePolicy.SceneRenderStage.Video => T("Saved history: check the recorded still before animating it.",
                                "Cronologia salvata: controlla l’immagine registrata prima di animarla."),
                            ChatCharacterReferencePolicy.SceneRenderStage.Verify => T("Saved history: the recorded clip still needs its receipt checked.",
                                "Cronologia salvata: resta da verificare la ricevuta della clip registrata."),
                            _ => T("Review the previous attempt before retrying. It will not be replaced automatically.",
                                "Controlla il tentativo precedente prima di riprovare. Non verrà sostituito automaticamente.")
                        });
                        lines.Add(focus.Next == ChatCharacterReferencePolicy.SceneRenderStage.Ambiguous
                            ? T($"Say Discard the saved storyboard render for scene {focus.Number} to clear only this selection.",
                                $"Scrivi Scarta la generazione salvata per la scena {focus.Number} dello storyboard per rimuovere solo questa selezione.")
                            : T($"Say Resume the storyboard render to continue only this scene, or Discard the saved storyboard render for scene {focus.Number}.",
                                $"Scrivi Riprendi la generazione dello storyboard per continuare solo questa scena, oppure Scarta la generazione salvata per la scena {focus.Number} dello storyboard."));
                    }
                    else if (progress.HasSavedSelection)
                        lines.Add(T("There is a saved render selection for this storyboard. Review Resume or Discard before starting other scene work.",
                            "C’è una selezione di generazione salvata per questo storyboard. Valuta Riprendi o Scarta prima di avviare altre scene."));
                    AddGroup(progress.NeedsStill, "Still to create", "Immagine da creare");
                    AddGroup(progress.NeedsClip, "Recorded still to animate", "Immagine registrata da animare");
                    AddGroup(progress.VerifyClip, "Recorded clip and receipt to check", "Clip registrata e ricevuta da controllare");
                    AddGroup(progress.ReviewAttempt, "Previous attempt to review before retrying",
                        "Tentativo precedente da controllare prima di riprovare");
                }
                RecordStoryNotice(string.Join("\n", lines), persist: false);
                return;

                void AddGroup(IReadOnlyList<int> ordinals, string en, string it)
                {
                    if (ordinals.Count > 0) lines.Add($"{T(en, it)} ({ordinals.Count}): {string.Join(", ", ordinals)}.");
                }
            }
            if (command.Operation == ChatCharacterReferencePolicy.ComparePromptEdit)
            {
                if (!ReferenceEquals(boardOwner, Conversation) || boardVisit != ConversationRevision) return;
                if (board is null || ChatCharacterReferencePolicy.CompareCurrentStoryPromptEdit(boardOwner, board) is not { } comparison)
                {
                    RecordStoryNotice(T("There is no current, undoable storyboard prompt edit to compare.",
                        "Non c’è una modifica corrente e annullabile dei prompt dello storyboard da confrontare."), error: true, persist: false);
                    return;
                }

                // Some earlier edit paths may still have unsaved activity in memory.
                // A saved comparison must use the same exact board and predecessor in local history.
                var persisted = HistoryStore.Load(boardOwner.Id);
                if (!ReferenceEquals(boardOwner, Conversation) || boardVisit != ConversationRevision) return;
                if (persisted is null || ChatCharacterReferencePolicy.CompareCurrentStoryPromptEdit(persisted, board) is null)
                {
                    RecordStoryNotice(T("The current edit does not match the saved storyboard. No comparison was shown.",
                        "La modifica corrente non coincide con lo storyboard salvato. Nessun confronto mostrato."), error: true, persist: false);
                    return;
                }

                var lines = new List<string>
                {
                    T($"Last undoable prompt edit • Scene {comparison.Number}: {comparison.Title}",
                        $"Ultima modifica annullabile dei prompt • Scena {comparison.Number}: {comparison.Title}"),
                    T("Saved text only. No media was opened or changed.", "Solo testo salvato. Nessun file multimediale aperto o modificato.")
                };
                foreach (var change in comparison.Changes)
                {
                    string label = change.Field switch
                    {
                        ChatCharacterReferencePolicy.StoryPromptField.Title => T("Scene title", "Titolo della scena"),
                        ChatCharacterReferencePolicy.StoryPromptField.Still => T("Image description", "Descrizione dell’immagine"),
                        _ => T("Motion description", "Descrizione del movimento")
                    };
                    lines.Add(label + "\n" + T("Before: ", "Prima: ") + change.Before
                        + "\n" + T("After: ", "Dopo: ") + change.After);
                }
                lines.Add(T("Say Undo the last storyboard prompt edit if you want to restore the previous text.",
                    "Scrivi Annulla l’ultima modifica dei prompt dello storyboard per ripristinare il testo precedente."));
                RecordStoryNotice(string.Join("\n\n", lines), persist: false);
                return;
            }
            if (command.Operation == ChatCharacterReferencePolicy.DiscardFocusedStoryboardResume)
            {
                DiscardReviewedFocusedStoryboardRender(boardOwner, boardVisit, board, command.Number);
                return;
            }
            if (command.Operation == ChatCharacterReferencePolicy.DiscardStoryboardResume)
            {
                if (IsBusy || _characterIntake || ChatCharacterReferencePolicy.HasActiveStoryJobs(Conversation))
                {
                    RecordStoryNotice(T("Wait for the current storyboard job to finish before discarding a saved render.",
                        "Attendi la fine del lavoro sullo storyboard prima di scartare una generazione salvata."), error: true);
                    return;
                }
                Conversation owner = Conversation;
                string? observedAttempt = HistoryStore.ReadStoryRenderDiscardAttempt(owner);
                if (!ReferenceEquals(owner, Conversation)) return;
                if (observedAttempt is null)
                {
                    RecordStoryNotice(T("No saved render was discarded. The selection is missing or its identity could not be verified.",
                        "Nessuna generazione salvata è stata scartata. La selezione manca o non è stato possibile verificarne l’identità."), error: true);
                    return;
                }
                if (!HistoryStore.ClearStoryRenderResume(owner, observedAttempt))
                {
                    RecordStoryNotice(T("No saved render was discarded. The selection changed or could not be cleared; check the storyboard and retry.",
                        "Nessuna generazione salvata è stata scartata. La selezione è cambiata o non è stato possibile rimuoverla; controlla lo storyboard e riprova."), error: true);
                    return;
                }
                RecordStoryNotice(T("Saved render selection discarded. Your storyboard, reference and generated media were kept.",
                    "Selezione salvata scartata. Lo storyboard, il riferimento e i media generati sono rimasti invariati."));
                return;
            }

            if (board is not null && command.Operation == "duplicate")
            {
                CommitStoryboardSceneDuplicate(boardOwner, boardVisit, board, command.Number, command.Destination);
                return;
            }

            if (command.Operation is ChatCharacterReferencePolicy.NamedSceneEdit or ChatCharacterReferencePolicy.NamedSceneStillEdit
                or ChatCharacterReferencePolicy.NamedSceneTitleEdit or ChatCharacterReferencePolicy.NamedSceneMotionEdit)
            {
                if (board is null)
                    RecordStoryNotice(T("Open the saved storyboard with the named scene first. Nothing was changed.",
                        "Apri prima lo storyboard salvato che contiene la scena indicata. Nessuna modifica effettuata."),
                        error: true, persist: false);
                else
                    CommitWholeStoryboardSceneEdit(boardOwner, boardVisit, board, command);
                return;
            }
            if (command.Operation == "edit-motion")
            {
                if (board is null)
                    RefuseNumberedMotionWithoutStoryboard(boardOwner, boardVisit);
                else
                    CommitWholeStoryboardSceneEdit(boardOwner, boardVisit, board, command);
                return;
            }

            if (board is not null && command.Operation is ("edit" or "rename-scene"))
            {
                CommitWholeStoryboardSceneEdit(boardOwner, boardVisit, board, command);
                return;
            }

            if (board is not null && command.Operation == "remove")
            {
                CommitStoryboardSceneRemoval(boardOwner, boardVisit, board, command.Number);
                return;
            }

            if (board is not null && command.Operation == "restore")
            {
                CommitStoryboardSceneRestore(boardOwner, boardVisit, board);
                return;
            }

            // These existing storyboard mutations also respect the saved-render admission.
            if (board is not null && command.Operation is ("new" or "scene" or "move" or "image" or "video"))
            {
                var (pin, digest) = ChatCharacterReferencePolicy.ChooseEditSource(Conversation, null, CharacterImageLimit);
                var admission = ChatCharacterReferencePolicy.AdmitIdleStoryboardChange(Conversation, board, pin, digest,
                    HistoryStore.ReadStoryRenderResume(Conversation));
                if (admission == ChatCharacterReferencePolicy.StoryboardChangeAdmission.HasResume)
                {
                    RecordStoryNotice(StoryResumePendingNotice(), error: true);
                    return;
                }
                if (admission == ChatCharacterReferencePolicy.StoryboardChangeAdmission.Busy || IsBusy || _characterIntake)
                {
                    RecordStoryNotice(T("Wait for the current storyboard job to finish before making this change.",
                        "Attendi la fine del lavoro sullo storyboard prima di proseguire."), error: true);
                    return;
                }
            }

            if (command.Operation is "new" or "start")
            {
                var admission = ChatCharacterReferencePolicy.AdmitStoryboardStart(Conversation, board, allowReplace: command.Operation == "new");
                if (admission == ChatCharacterReferencePolicy.StoryStartAdmission.Busy)
                {
                    RecordStoryNotice(T("Wait for the current storyboard job to finish before starting a new storyboard.",
                        "Attendi la fine del lavoro sullo storyboard prima di iniziarne uno nuovo."), error: true);
                    return;
                }
                if (admission == ChatCharacterReferencePolicy.StoryStartAdmission.ExistingBoard)
                {
                    RecordStoryNotice(T("This chat already has a storyboard. Use /character story new <title> if you want to replace the active board.",
                        "Questa chat ha già uno storyboard. Usa /character story new <titolo> se vuoi sostituire quello attivo."), error: true);
                    return;
                }
                var (pin, digest) = ChatCharacterReferencePolicy.ChooseEditSource(Conversation, null, CharacterImageLimit);
                if (pin == null || !ChatCharacterReferencePolicy.IsDigest(digest) || !IsManagedCharacterImage(pin))
                {
                    RecordStoryNotice(T("Pin a character image in this chat before starting a story.",
                        "Fissa l’immagine di un personaggio in questa chat prima di iniziare una storia."), error: true);
                    return;
                }
                AddCharacterMessage("user", ChatCharacterReferencePolicy.StoryStart, command.Text);
                RecordStoryNotice(T("Storyboard created. Add a scene with Add storyboard scene: <title> | <still prompt> | <movement>.",
                    "Storyboard creato. Usa Aggiungi una scena allo storyboard: <titolo> | <descrizione immagine> | <movimento>."));
                return;
            }
            if (command.Operation == "runtime")
            {
                RecordStoryNotice(T("Use /character story runtime in the main desktop chat to choose the verified offline wheel.",
                    "Usa /character story runtime nella chat desktop principale per scegliere il pacchetto offline verificato."));
                return;
            }
            if (board == null)
            {
                RecordStoryNotice(StoryHelp(), error: true);
                return;
            }
            if (command.Operation is "close" or "rename")
            {
                bool rename = command.Operation == "rename";
                if (IsBusy || _characterIntake) return;
                var (pin, digest) = ChatCharacterReferencePolicy.ChooseEditSource(Conversation, null, CharacterImageLimit);
                var resume = HistoryStore.ReadStoryRenderResume(Conversation);
                var admission = ChatCharacterReferencePolicy.AdmitIdleStoryboardChange(Conversation, board, pin, digest, resume);
                if (admission != ChatCharacterReferencePolicy.StoryboardChangeAdmission.Allowed)
                {
                    RecordStoryNotice(admission switch
                    {
                        ChatCharacterReferencePolicy.StoryboardChangeAdmission.Busy when rename => T(
                            "Wait for the current storyboard job to finish before renaming the board.",
                            "Attendi la fine del lavoro sullo storyboard prima di rinominarlo."),
                        ChatCharacterReferencePolicy.StoryboardChangeAdmission.Busy => T(
                            "Wait for the current storyboard job to finish before closing the board.",
                            "Attendi la fine del lavoro sullo storyboard prima di chiuderlo."),
                        ChatCharacterReferencePolicy.StoryboardChangeAdmission.HasResume => StoryResumePendingNotice(),
                        _ => T("The active storyboard could not be confirmed; nothing was changed.",
                            "Impossibile confermare lo storyboard attivo; nessuna modifica è stata effettuata.")
                    }, error: true);
                    return;
                }
                if (rename)
                {
                    if (board.Title == command.Text)
                    {
                        RecordStoryNotice(T("This storyboard already has that title.", "Questo storyboard ha già questo titolo."));
                        return;
                    }
                    AddCharacterMessage("user", ChatCharacterReferencePolicy.StoryRename, command.Text, storyScopeId: board.ScopeId);
                    RecordStoryNotice(T("Storyboard renamed. Its scenes and files were kept.",
                        "Storyboard rinominato. Le scene e i file sono rimasti invariati."));
                    return;
                }
                AddCharacterMessage("user", ChatCharacterReferencePolicy.StoryClose, "close", storyScopeId: board.ScopeId,
                    storyLifecycleParentId: board.ReopenedById ?? board.ScopeId);
                RecordStoryNotice(T(
                    "Storyboard closed. Its messages and files remain in this chat. Say Reopen the character storyboard before starting another one.",
                    "Storyboard chiuso. I suoi messaggi e file rimangono in questa chat. Scrivi Riapri lo storyboard del personaggio prima di iniziarne un altro."));
                return;
            }
            if (command.Operation == "narration")
            {
                RecordStoryNotice(T("Use /character story narration N from the main desktop chat to choose a local WAV.",
                    "Usa /character story narration N dalla chat desktop principale per scegliere un WAV locale."), error: true);
                return;
            }
            if (command.Operation == ChatCharacterReferencePolicy.CheckSceneNarration)
            {
                if (ReferenceEquals(boardOwner, Conversation) && boardVisit == ConversationRevision)
                    await CheckStoryNarrationAsync(command.Number);
                return;
            }
            if (command.Operation == "narration-copy")
            {
                await CopyStoryNarrationAsync(command.Number, command.Destination);
                return;
            }
            if (command.Operation is "narration-restore" or "narration-restore-previous")
            {
                await RestoreStoryNarrationAsync(command.Number, replacing: command.Operation == "narration-restore-previous");
                return;
            }
            if (command.Operation == "narration-gain")
            {
                await ReduceStoryNarrationAsync(command.Number, command.GainPercent);
                return;
            }
            if (command.Operation is "narration-trim" or "narration-range" or "narration-silence")
            {
                await TrimStoryNarrationAsync(command.Number, command.Milliseconds,
                    command.Operation == "narration-trim" ? null : command.StartMilliseconds,
                    silence: command.Operation == "narration-silence");
                return;
            }
            if (command.Operation == "narration-clear")
            {
                ClearStoryNarration(command.Number);
                return;
            }
            if (command.Operation is "narrate" or "narration-replace")
            {
                await GenerateStoryNarrationAsync(command.Number, command.Text, command.Voice,
                    replace: command.Operation == "narration-replace");
                return;
            }
            if (command.Operation == "insert")
            {
                var (pin, digest) = ChatCharacterReferencePolicy.ChooseEditSource(Conversation, null, CharacterImageLimit);
                Conversation owner = Conversation;
                var (admission, anchor) = ChatCharacterReferencePolicy.PrepareSceneInsertion(
                    owner, board, command.Number, command.Text, pin, digest, HistoryStore.ReadStoryRenderResume(Conversation));
                if (admission != ChatCharacterReferencePolicy.SceneDuplicateAdmission.Allowed || anchor is null)
                {
                    RecordStoryNotice(admission switch
                    {
                        ChatCharacterReferencePolicy.SceneDuplicateAdmission.HasResume => StoryResumePendingNotice(),
                        ChatCharacterReferencePolicy.SceneDuplicateAdmission.Busy => T(
                            "Wait for the current storyboard job to finish before inserting a scene.",
                            "Attendi la fine del lavoro sullo storyboard prima di inserire una scena."),
                        ChatCharacterReferencePolicy.SceneDuplicateAdmission.FullBoard => T(
                            "The storyboard is full. No scene was inserted.", "Lo storyboard è pieno. Nessuna scena è stata inserita."),
                        ChatCharacterReferencePolicy.SceneDuplicateAdmission.MissingScene => T(
                            "There is no scene at that position. No scene was inserted.",
                            "Non c’è una scena in quella posizione. Nessuna scena è stata inserita."),
                        _ => T("The current storyboard could not be confirmed; nothing was changed.",
                            "Impossibile confermare lo storyboard corrente; nessuna modifica è stata effettuata.")
                    }, error: true);
                    return;
                }
                if (IsBusy || _characterIntake)
                {
                    RecordStoryNotice(T("Wait for the current storyboard job to finish before inserting a scene.",
                        "Attendi la fine del lavoro sullo storyboard prima di inserire una scena."), error: true);
                    return;
                }
                if (!ReferenceEquals(owner, Conversation)) return;
                ChatMessage inserted = AddCharacterMessage("user", ChatCharacterReferencePolicy.StoryInsert, command.Text, digest: digest,
                    storySceneId: anchor.Id, storyScopeId: board.ScopeId, storyLifecycleParentId: board.ReopenedById ?? board.ScopeId,
                    storyInsertion: new StorySceneInsertionReceipt(command.Number, anchor.RevisionId));
                if (!ReferenceEquals(owner, Conversation)) return;
                var updated = ChatCharacterReferencePolicy.ReadStoryboard(owner);
                if (updated is null || updated.ScopeId != board.ScopeId || updated.ReopenedById != board.ReopenedById
                    || ChatCharacterReferencePolicy.NumberedScene(updated, command.Number)?.Id != inserted.MessageId)
                {
                    RecordStoryNotice(T("Scene insertion could not be confirmed. Check the storyboard before retrying.",
                        "Non è stato possibile confermare l’inserimento. Controlla lo storyboard prima di riprovare."), error: true);
                    return;
                }
                RecordStoryNotice(T($"Scene inserted at position {command.Number}. Existing scenes and media were kept.",
                    $"Scena inserita in posizione {command.Number}. Le scene e i media esistenti sono rimasti invariati."));
                return;
            }
            if (command.Operation == "scene")
            {
                if (board.Scenes.Count >= ChatCharacterReferencePolicy.MaximumScenes)
                {
                    RecordStoryNotice(T("This storyboard already has 12 scenes.", "Questo storyboard contiene già 12 scene."), error: true);
                    return;
                }
                if (!Guid.TryParseExact(board.ScopeId, "N", out _))
                {
                    RecordStoryNotice(T("This storyboard cannot be edited safely. Start a new storyboard in this chat.",
                        "Non è possibile modificare in sicurezza questo storyboard. Creane uno nuovo in questa chat."), error: true);
                    return;
                }
                if (ChatCharacterReferencePolicy.HasActiveStoryJobs(Conversation))
                {
                    RecordStoryNotice(T("Wait for the current storyboard job to finish before adding a scene.",
                        "Attendi la fine del lavoro sullo storyboard prima di aggiungere una scena."), error: true);
                    return;
                }
                AddCharacterMessage("user", ChatCharacterReferencePolicy.StoryScene, command.Text, storyScopeId: board.ScopeId);
                RecordStoryNotice(T("Scene saved. View the storyboard with /character story show.",
                    "Scena salvata. Visualizza lo storyboard con /character story show."));
                return;
            }
            if (command.Operation == ChatCharacterReferencePolicy.ResumeStoryboard)
            {
                if (IsBusy || _characterIntake) return;
                StoryRenderResumeTicket? resume = HistoryStore.ReadStoryRenderResume(Conversation);
                if (resume is null)
                {
                    RecordStoryNotice(T("There is no saved interrupted render on this device for this chat.",
                        "Su questo dispositivo non c’è una generazione interrotta da riprendere per questa chat."), error: true);
                    return;
                }
                await RenderCharacterStoryAsync(board, resume.AllowedRevisions.Length, resume.NextOnly, resume);
                return;
            }
            if (command.Operation is ChatCharacterReferencePolicy.RenderSelectedScene or ChatCharacterReferencePolicy.RenderNamedScene)
            {
                if (boardOwner.IsIncognito || !ReferenceEquals(boardOwner, Conversation) || boardVisit != ConversationRevision) return;
                int number = command.Number;
                if (command.Operation == ChatCharacterReferencePolicy.RenderNamedScene)
                {
                    if (command.TargetTitle is not { } title) return;
                    int[] matches = ChatCharacterReferencePolicy.NamedSceneOrdinals(board, title);
                    if (matches.Length > 1)
                    {
                        string numbers = string.Join(", ", matches.Select(ordinal => ordinal.ToString(System.Globalization.CultureInfo.InvariantCulture)));
                        RecordStoryNotice(T($"That title matches scenes {numbers}. Use a scene number to render only one. Nothing was queued.",
                            $"Il titolo corrisponde alle scene {numbers}. Usa il numero per generarne una sola. Non è stato messo in coda nulla."),
                            error: true, persist: false);
                        return;
                    }
                    if (matches is [int exact]) number = exact;
                }
                if (ChatCharacterReferencePolicy.NumberedScene(board, number) is not { } scene)
                {
                    RecordStoryNotice(T("That scene does not exist in the saved storyboard. Nothing was queued.",
                        "La scena non esiste nello storyboard salvato. Non è stato messo in coda nulla."), error: true, persist: false);
                    return;
                }
                await RenderCharacterStoryAsync(board, 1, nextOnly: true, focusedRevision: scene.RevisionId);
                return;
            }
            if (command.Operation is "render" or ChatCharacterReferencePolicy.RenderWholeBoard
                or ChatCharacterReferencePolicy.RenderNextScene)
            {
                int limit = ChatCharacterReferencePolicy.StoryRenderSceneBudget(command.Operation, board.Scenes.Count);
                await RenderCharacterStoryAsync(board, limit, command.Operation == ChatCharacterReferencePolicy.RenderNextScene);
                return;
            }
            if (command.Operation == ChatCharacterReferencePolicy.RestoreMissingStoryboardClip)
            {
                await RestoreMissingStoryboardCopyAsync(boardOwner, boardVisit, board, command.Number);
                return;
            }
            if (command.Operation == ChatCharacterReferencePolicy.RecoverStoryboardClip)
            {
                await RecoverStoryboardClipAsync(boardOwner, boardVisit, board, command.Number);
                return;
            }
            if (command.Operation == "check-scene")
            {
                if (GamingManager.Current.IsActive)
                {
                    RecordStoryNotice(StorySceneVerificationGamingNotice(), error: true);
                    return;
                }
                if (ChatCharacterReferencePolicy.NumberedScene(board, command.Number) == null)
                {
                    RecordStoryNotice(T("That scene number does not exist in this storyboard.",
                        "Quel numero di scena non esiste in questo storyboard."), error: true);
                    return;
                }
                await CheckCharacterStoryAsync(assemble: false, narrated: false, sceneNumber: command.Number);
                return;
            }
            if (command.Operation == ChatCharacterReferencePolicy.CheckStoryboardRange)
            {
                if (boardOwner.IsIncognito || !ReferenceEquals(boardOwner, Conversation) || boardVisit != ConversationRevision) return;
                await CheckCharacterStoryAsync(assemble: false, narrated: false,
                    exportRange: new ChatCharacterReferencePolicy.StorySceneRange(command.Number, command.Destination));
                return;
            }
            if (command.Operation is ChatCharacterReferencePolicy.ExportStoryboardInOrder
                or ChatCharacterReferencePolicy.ExportNarratedStoryboardInOrder)
            {
                if (boardOwner.IsIncognito || !ReferenceEquals(boardOwner, Conversation) || boardVisit != ConversationRevision)
                    return;
                if (ChatCharacterReferencePolicy.StorySceneOrder.Read(command.Text) is not { } exact)
                    return;
                await CheckCharacterStoryAsync(assemble: true,
                    narrated: command.Operation == ChatCharacterReferencePolicy.ExportNarratedStoryboardInOrder, exportOrder: exact);
                return;
            }
            if (command.Operation is ChatCharacterReferencePolicy.ExportPortraitStoryboard or ChatCharacterReferencePolicy.ExportNarratedPortraitStoryboard)
            {
                if (boardOwner.IsIncognito || !ReferenceEquals(boardOwner, Conversation) || boardVisit != ConversationRevision)
                    return;
                await CheckCharacterStoryAsync(assemble: true,
                    narrated: command.Operation == ChatCharacterReferencePolicy.ExportNarratedPortraitStoryboard, portrait: true);
                return;
            }
            if (command.Operation == ChatCharacterReferencePolicy.ExportNarratedStoryboardHoldLastFrame)
            {
                if (boardOwner.IsIncognito || !ReferenceEquals(boardOwner, Conversation) || boardVisit != ConversationRevision)
                    return;
                await CheckCharacterStoryAsync(assemble: true, narrated: true, holdLastFrameForNarration: true);
                return;
            }
            if (command.Operation == ChatCharacterReferencePolicy.ExportStoryboardFadeJoins)
            {
                if (boardOwner.IsIncognito || !ReferenceEquals(boardOwner, Conversation) || boardVisit != ConversationRevision)
                    return;
                await CheckCharacterStoryAsync(assemble: true, narrated: false, fadeJoins: true);
                return;
            }
            if (command.Operation == "assemble-narrated-range")
            {
                await CheckCharacterStoryAsync(assemble: true, narrated: true,
                    exportRange: new ChatCharacterReferencePolicy.StorySceneRange(command.Number, command.Destination));
                return;
            }
            if (command.Operation == "assemble-range")
            {
                await CheckCharacterStoryAsync(assemble: true, narrated: false,
                    exportRange: new ChatCharacterReferencePolicy.StorySceneRange(command.Number, command.Destination));
                return;
            }
            if (command.Operation is "check" or "assemble" or "assemble-narrated" or "assemble-narrated-except")
            {
                await CheckCharacterStoryAsync(assemble: command.Operation != "check",
                    narrated: command.Operation is "assemble-narrated" or "assemble-narrated-except",
                    omittedNarrationScene: command.Operation == "assemble-narrated-except" ? command.Number : 0);
                return;
            }
            if (command.Operation == "checklist")
            {
                if (ChatCharacterReferencePolicy.ReadStoryboardChecklist(Conversation, board, CharacterImageLimit) is not { } items)
                {
                    RecordStoryNotice(T("The current storyboard could not be confirmed.",
                        "Non è stato possibile confermare lo storyboard corrente."), error: true);
                    return;
                }
                var lines = new List<string>
                {
                    board.Title,
                    T("Checklist from saved history. No files were checked and no render was started.",
                        "Checklist dalla cronologia salvata. Nessun file controllato e nessuna generazione avviata.")
                };
                if (items.Count == 0) lines.Add(T("No scenes yet.", "Non ci sono ancora scene."));
                else if (items.Any(item => item.Next == ChatCharacterReferencePolicy.SceneRenderStage.Busy))
                    lines.Add(T("A storyboard job is active. Check again when it has settled.",
                        "C’è un lavoro attivo sullo storyboard. Ricontrolla quando sarà terminato."));
                else foreach (var item in items)
                {
                    string next = item.Next switch
                    {
                        ChatCharacterReferencePolicy.SceneRenderStage.Image => T("create the still", "crea l’immagine"),
                        ChatCharacterReferencePolicy.SceneRenderStage.Video => T("animate the recorded still", "anima l’immagine registrata"),
                        ChatCharacterReferencePolicy.SceneRenderStage.Verify => T("check the recorded clip and its receipt", "controlla la clip registrata e la sua ricevuta"),
                        _ => T("check the previous attempt before retrying", "controlla il tentativo precedente prima di riprovare")
                    };
                    lines.Add($"{item.Number}. {item.Title}: {next}");
                }
                RecordStoryNotice(string.Join("\n", lines));
                return;
            }
            if (command.Operation == "show-scene-title")
            {
                if (!ReferenceEquals(boardOwner, Conversation) || boardVisit != ConversationRevision) return;
                int[] matches = ChatCharacterReferencePolicy.NamedSceneOrdinals(board, command.Text);
                if (matches.Length != 1)
                {
                    if (matches.Length == 0)
                        RecordStoryNotice(T("No scene has that full title in the current storyboard.",
                            "Nessuna scena ha quel titolo completo nello storyboard corrente."), error: true);
                    else
                    {
                        string numbers = string.Join(", ", matches);
                        RecordStoryNotice(T($"More than one scene matches that title ({numbers}). Ask for one scene by number.",
                            $"Più scene corrispondono a quel titolo ({numbers}). Indica il numero della scena."), error: true);
                    }
                    return;
                }

                int number = matches[0];
                RecordStoryNotice(board.Title + "\n" + StoryboardMediaReviewNotice() + "\n\n"
                    + DescribeStoryboardScene(board, board.Scenes[number - 1], number));
                return;
            }
            if (command.Operation == "show-scenes")
            {
                if (command.Number < 1 || command.Destination <= command.Number
                    || command.Destination > board.Scenes.Count)
                {
                    RecordStoryNotice(T("That scene range does not exist in this storyboard.",
                        "Quell’intervallo di scene non esiste in questo storyboard."), error: true);
                    return;
                }
                var lines = new List<string>
                {
                    board.Title,
                    T($"Scenes {command.Number} to {command.Destination} in current storyboard order.",
                        $"Scene dalla {command.Number} alla {command.Destination} nell’ordine attuale dello storyboard."),
                    StoryboardMediaReviewNotice()
                };
                for (int number = command.Number; number <= command.Destination; number++)
                    lines.Add(DescribeStoryboardScene(board, board.Scenes[number - 1], number));
                RecordStoryNotice(string.Join("\n\n", lines));
                return;
            }
            if (command.Operation == "show-scene")
            {
                if (ChatCharacterReferencePolicy.NumberedScene(board, command.Number) is not { } scene)
                {
                    RecordStoryNotice(T("That scene number does not exist in this storyboard.",
                        "Quel numero di scena non esiste in questo storyboard."), error: true);
                    return;
                }
                RecordStoryNotice(board.Title + "\n" + StoryboardMediaReviewNotice() + "\n\n" + DescribeStoryboardScene(board, scene, command.Number));
                return;
            }
            if (command.Operation == "show")
            {
                var lines = new List<string> { board.Title, StoryboardMediaReviewNotice() };
                for (int i = 0; i < board.Scenes.Count; i++)
                    lines.Add(DescribeStoryboardScene(board, board.Scenes[i], i + 1));
                if (board.Scenes.Count == 0) lines.Add(StoryHelp());
                if (board.Scenes.Count >= 2)
                    lines.Add(T("To render one scene without queuing earlier scenes, say: Render only storyboard scene 2.",
                        "Per generare una sola scena senza mettere in coda quelle precedenti, scrivi: Genera solo la scena 2 dello storyboard."));
                if (board.Scenes.Count >= 2)
                    lines.Add(T("To export just two or more consecutive finished scenes, say: Export storyboard scenes 1 to 2 without audio.",
                        "Per esportare solo due o più scene consecutive già pronte, scrivi: Esporta le scene dalla 1 alla 2 dello storyboard senza audio."));
                if (board.Scenes.Count >= 2)
                    lines.Add(T("To copy both prompts between unique titles, say: Copy visual direction from storyboard scene named “Arrival” to scene named “Departure”.",
                        "Per copiare entrambi i prompt tra titoli univoci, scrivi: Copia la regia visiva dalla scena dello storyboard intitolata «Arrivo» alla scena intitolata «Partenza»."));
                if (board.Scenes.Count >= 2)
                    lines.Add(T("When two scenes have recorded stills, compare them with: Compare storyboard stills 1 and 2.",
                        "Quando due scene hanno immagini registrate, confrontale con: Confronta le immagini delle scene 1 e 2 dello storyboard."));
                if (board.Scenes.Count > 0)
                    lines.Add(T("When a scene has a recorded still, say: Compare the pinned character reference with storyboard scene 1.",
                        "Quando una scena ha un’immagine registrata, scrivi: Confronta il riferimento fissato del personaggio con la scena 1 dello storyboard."));
                if (board.Scenes.Count > 0 && HistoryStore.ReadStoryRenderResume(Conversation) is { } paused)
                {
                    var (pin, digest) = ChatCharacterReferencePolicy.ChooseEditSource(Conversation, null, CharacterImageLimit);
                    if (pin != null && digest != null
                        && ChatCharacterReferencePolicy.MatchesStoryRenderResume(Conversation, board, pin, digest, paused))
                        lines.Add(T("A render selection was saved on this device. Say Resume the storyboard render to continue those scenes, or Discard the saved storyboard render to clear only the selection.",
                            "Su questo dispositivo è salvata una selezione di scene. Scrivi Riprendi la generazione dello storyboard per continuarle, oppure Scarta la generazione salvata dello storyboard per eliminare solo la selezione."));
                }
                RecordStoryNotice(string.Join("\n\n", lines));
                return;
            }
            if (command.Operation == "undo-prompt-edit")
            {
                if (IsBusy || _characterIntake) return;
                Conversation owner = Conversation;
                var (pin, digest) = ChatCharacterReferencePolicy.ChooseEditSource(owner, null, CharacterImageLimit);
                var (admission, edit) = ChatCharacterReferencePolicy.PrepareScenePromptUndo(owner, board, pin, digest,
                    HistoryStore.ReadStoryRenderResume(owner));
                if (!ReferenceEquals(owner, Conversation) || IsBusy || _characterIntake) return;
                if (admission != ChatCharacterReferencePolicy.StoryboardChangeAdmission.Allowed || edit is null)
                {
                    RecordStoryNotice(admission switch
                    {
                        ChatCharacterReferencePolicy.StoryboardChangeAdmission.Busy => T(
                            "Wait for the current storyboard job to finish before undoing the edit.",
                            "Attendi la fine del lavoro sullo storyboard prima di annullare la modifica."),
                        ChatCharacterReferencePolicy.StoryboardChangeAdmission.HasResume => StoryResumePendingNotice(),
                        ChatCharacterReferencePolicy.StoryboardChangeAdmission.Allowed => T(
                            "There is no recent prompt edit to undo on this storyboard.",
                            "Non c’è una modifica recente dei prompt da annullare in questo storyboard."),
                        _ => T("The current storyboard could not be confirmed. Nothing was changed.",
                            "Non è stato possibile confermare lo storyboard corrente. Nessuna modifica è stata effettuata.")
                    }, error: true);
                    return;
                }
                var marker = AddCharacterMessage("user", ChatCharacterReferencePolicy.StoryUndoPromptEdit, "undo-prompt-edit",
                    digest: digest, storySceneId: edit.Edited.Id, storyScopeId: board.ScopeId,
                    storyLifecycleParentId: board.ReopenedById ?? board.ScopeId, storyPromptEditId: edit.Edited.RevisionId);
                if (!ReferenceEquals(owner, Conversation)) return;
                var restored = ChatCharacterReferencePolicy.ReadStoryboard(owner);
                if (restored is null || restored.ScopeId != board.ScopeId || restored.ReopenedById != board.ReopenedById
                    || ChatCharacterReferencePolicy.NumberedScene(restored, edit.Index + 1)?.RevisionId != marker.MessageId)
                {
                    RecordStoryNotice(T("The prompt undo could not be confirmed. Review the storyboard before retrying.",
                        "Non è stato possibile confermare l’annullamento. Controlla lo storyboard prima di riprovare."), error: true);
                    return;
                }
                RecordStoryNotice(T("The previous scene text was restored as a new revision. Existing media files were left in place, not reused.",
                    "Il testo precedente è stato ripristinato come nuova revisione. I file multimediali esistenti sono rimasti al loro posto, senza essere riutilizzati."));
                return;
            }
            if (command.Operation == "undo-move")
            {
                if (IsBusy || _characterIntake) return;
                if (board.UndoMove is not { } move)
                {
                    RecordStoryNotice(T("There is no latest move to undo on this storyboard.",
                        "Non c’è un ultimo spostamento da annullare in questo storyboard."), error: true);
                    return;
                }
                var (pin, digest) = ChatCharacterReferencePolicy.ChooseEditSource(Conversation, null, CharacterImageLimit);
                var resume = HistoryStore.ReadStoryRenderResume(Conversation);
                var admission = ChatCharacterReferencePolicy.AdmitIdleStoryboardChange(Conversation, board, pin, digest, resume);
                if (admission != ChatCharacterReferencePolicy.StoryboardChangeAdmission.Allowed)
                {
                    RecordStoryNotice(admission switch
                    {
                        ChatCharacterReferencePolicy.StoryboardChangeAdmission.Busy => T(
                            "Wait for the current storyboard job to finish before undoing the move.",
                            "Attendi la fine del lavoro sullo storyboard prima di annullare lo spostamento."),
                        ChatCharacterReferencePolicy.StoryboardChangeAdmission.HasResume => StoryResumePendingNotice(),
                        _ => T("The active storyboard could not be confirmed; nothing was changed.",
                            "Impossibile confermare lo storyboard attivo; nessuna modifica è stata effettuata.")
                    }, error: true);
                    return;
                }
                AddCharacterMessage("user", ChatCharacterReferencePolicy.StoryUndoMove,
                    T("Undo the last storyboard move", "Annulla l’ultimo spostamento dello storyboard"),
                    storySceneId: move.Scene.Id, storyScopeId: board.ScopeId, storyMoveId: move.MoveId);
                var restored = ChatCharacterReferencePolicy.ReadStoryboard(Conversation);
                if (restored is null || restored.ScopeId != board.ScopeId || restored.UndoMove != null
                    || restored.Scenes.Count != board.Scenes.Count || restored.Scenes[move.PreviousIndex] != move.Scene
                    || (move.SwapPartner is { } partner && restored.Scenes[move.NewIndex] != partner))
                {
                    RecordStoryNotice(T("The move could not be undone safely.", "Non è stato possibile annullare lo spostamento in sicurezza."), error: true);
                    return;
                }
                RecordStoryNotice(move.SwapPartner is null
                    ? T("Scene returned to its previous position. Its media is unchanged.",
                        "Scena riportata nella posizione precedente. I suoi media non cambiano.")
                    : T("Both scenes returned to their previous positions. Their media is unchanged.",
                        "Entrambe le scene tornano alle posizioni precedenti. I loro media non cambiano."));
                return;
            }
            if (command.Operation is "edit-still" or "motion-copy" or "still-copy")
            {
                if (IsBusy || _characterIntake) return;
                var (pin, digest) = ChatCharacterReferencePolicy.ChooseEditSource(Conversation, null, CharacterImageLimit);
                Conversation owner = Conversation;
                bool copyMotion = command.Operation == "motion-copy";
                bool copyStill = command.Operation == "still-copy";
                bool copyPrompt = copyMotion || copyStill;
                int target = copyPrompt ? command.Destination : command.Number;
                var resume = HistoryStore.ReadStoryRenderResume(owner);
                var (admission, fields) = copyMotion
                    ? ChatCharacterReferencePolicy.PrepareMotionCopy(owner, board, command, pin, digest, resume)
                    : copyStill ? ChatCharacterReferencePolicy.PrepareStillCopy(owner, board, command, pin, digest, resume)
                    : ChatCharacterReferencePolicy.PrepareScenePromptChange(owner, board, command, pin, digest, resume);
                if (admission != ChatCharacterReferencePolicy.SceneDuplicateAdmission.Allowed)
                {
                    RecordStoryNotice(admission switch
                    {
                        ChatCharacterReferencePolicy.SceneDuplicateAdmission.Busy => T(
                            "Wait for the current storyboard job to finish before changing the prompt.",
                            "Attendi la fine del lavoro sullo storyboard prima di cambiare la descrizione."),
                        ChatCharacterReferencePolicy.SceneDuplicateAdmission.HasResume => StoryResumePendingNotice(),
                        ChatCharacterReferencePolicy.SceneDuplicateAdmission.MissingScene => T(
                            "That scene number does not exist in this storyboard.",
                            "Quel numero di scena non esiste in questo storyboard."),
                        _ => T("The active storyboard could not be confirmed; nothing was changed.",
                            "Impossibile confermare lo storyboard attivo; nessuna modifica è stata effettuata.")
                    }, error: true);
                    return;
                }
                if (fields is null)
                {
                    RecordStoryNotice(copyMotion
                        ? T("The destination already uses that motion. Nothing was changed.",
                            "La scena di destinazione usa già quel movimento. Nessuna modifica effettuata.")
                        : T("This scene already uses that prompt.", "Questa scena usa già quella descrizione."));
                    return;
                }
                var existing = board.Scenes[target - 1];
                bool motionOnly = copyMotion;
                StoryStillReuseReceipt? anchor = null;
                if (motionOnly)
                {
                    var (selectedStill, selectedDigest) = ChatCharacterReferencePolicy.ChooseActiveStoryboardStill(
                        Conversation, CharacterImageLimit, existing.RevisionId, board.ScopeId);
                    if (selectedStill is not null && IsManagedCharacterImage(selectedStill))
                        anchor = ChatCharacterReferencePolicy.MakeStillReuseReceipt(selectedStill, selectedDigest);
                }
                if (copyPrompt && (!ReferenceEquals(owner, Conversation) || owner.IsIncognito || IsBusy || _characterIntake))
                    return;
                ChatMessage updatedPrompt = AddCharacterMessage("user", ChatCharacterReferencePolicy.StoryEdit, fields,
                    digest: motionOnly ? digest : null, storySceneId: existing.Id, storyScopeId: board.ScopeId,
                    storyStillParentRevisionId: motionOnly ? existing.RevisionId : null, storyStillReuse: anchor);
                var revisedBoard = motionOnly || copyStill ? ChatCharacterReferencePolicy.ReadStoryboard(Conversation) : null;
                var revised = revisedBoard is not null && revisedBoard.ScopeId == board.ScopeId
                    ? revisedBoard.Scenes.FirstOrDefault(scene => scene.Id == existing.Id) : null;
                bool hasStill = motionOnly && revised is not null
                    && ChatCharacterReferencePolicy.ChooseActiveStoryboardStill(Conversation, CharacterImageLimit,
                        revised.RevisionId, board.ScopeId).Still is { } still && IsManagedCharacterImage(still);
                if (copyStill)
                {
                    if (!ReferenceEquals(owner, Conversation)) return;
                    RecordStoryNotice(revised?.RevisionId == updatedPrompt.MessageId && revisedBoard?.ReopenedById == board.ReopenedById
                        ? T($"Still prompt copied from scene {command.Number} to scene {target}. No image was copied. The destination keeps its title and motion, but needs its own media.",
                            $"Descrizione dell’immagine copiata dalla scena {command.Number} alla scena {target}. Nessuna immagine copiata. La destinazione conserva titolo e movimento, ma richiede i propri media.")
                        : T("The still-prompt copy could not be confirmed. Check the storyboard before retrying.",
                            "Impossibile confermare la copia della descrizione. Controlla lo storyboard prima di riprovare."),
                        error: revised?.RevisionId != updatedPrompt.MessageId || revisedBoard?.ReopenedById != board.ReopenedById);
                    return;
                }
                if (copyMotion)
                {
                    if (!ReferenceEquals(owner, Conversation)) return;
                    if (revised?.RevisionId != updatedPrompt.MessageId || revisedBoard?.ReopenedById != board.ReopenedById)
                    {
                        RecordStoryNotice(T("The motion copy could not be confirmed. Check the storyboard before retrying.",
                            "Impossibile confermare la copia del movimento. Controlla lo storyboard prima di riprovare."), error: true);
                        return;
                    }
                    RecordStoryNotice(hasStill
                        ? T($"Motion copied from scene {command.Number} to scene {target}. The destination still can be reused after its file is checked. Earlier clips and narration are not active for the new revision.",
                            $"Movimento copiato dalla scena {command.Number} alla scena {target}. Potrai riutilizzare l’immagine della destinazione dopo la verifica del file. Le clip e la narrazione precedenti non sono attive nella nuova revisione.")
                        : T($"Motion copied from scene {command.Number} to scene {target}. The destination keeps its title and still prompt. The new revision needs its own media.",
                            $"Movimento copiato dalla scena {command.Number} alla scena {target}. La destinazione conserva titolo e descrizione dell’immagine. La nuova revisione richiede i propri media."));
                    return;
                }
                RecordStoryNotice(hasStill
                    ? T("Motion updated. You can animate the previously generated still after its file is checked. Earlier clips and narration remain in this chat, but are not part of this revision.",
                        "Movimento aggiornato. Puoi animare l’immagine già generata dopo la verifica del file. Le clip e la narrazione precedenti restano nella chat, ma non fanno parte di questa revisione.")
                    : T("Prompt updated. Earlier files remain in this chat; the new revision needs its own media.",
                        "Descrizione aggiornata. I file precedenti restano nella chat; la nuova revisione richiede nuovi media."));
                return;
            }
            if (command.Number < 1 || command.Number > board.Scenes.Count)
            {
                RecordStoryNotice(T("That scene number does not exist in this storyboard.",
                    "Quel numero di scena non esiste in questo storyboard."), error: true);
                return;
            }

            var chosen = board.Scenes[command.Number - 1];
            if (command.Operation == "swap")
            {
                if (IsBusy || _characterIntake) return;
                var (pin, digest) = ChatCharacterReferencePolicy.ChooseEditSource(Conversation, null, CharacterImageLimit);
                var resume = HistoryStore.ReadStoryRenderResume(Conversation);
                var (admission, swap) = ChatCharacterReferencePolicy.PrepareSceneSwap(Conversation, board,
                    command.Number, command.Destination, pin, digest, resume);
                if (admission != ChatCharacterReferencePolicy.StoryboardChangeAdmission.Allowed)
                {
                    RecordStoryNotice(admission switch
                    {
                        ChatCharacterReferencePolicy.StoryboardChangeAdmission.Busy => T(
                            "Wait for the current storyboard job to finish before swapping scenes.",
                            "Attendi la fine del lavoro sullo storyboard prima di scambiare le scene."),
                        ChatCharacterReferencePolicy.StoryboardChangeAdmission.HasResume => StoryResumePendingNotice(),
                        _ => T("The active storyboard could not be confirmed; nothing was changed.",
                            "Impossibile confermare lo storyboard attivo; nessuna modifica è stata effettuata.")
                    }, error: true);
                    return;
                }
                if (swap is null)
                {
                    RecordStoryNotice(T("Both scene positions must exist on this storyboard.",
                        "Entrambe le posizioni devono esistere in questo storyboard."), error: true);
                    return;
                }
                AddCharacterMessage("user", ChatCharacterReferencePolicy.StoryMove, T(
                    FormattableString.Invariant($"Swap storyboard scenes {command.Number} and {command.Destination}"),
                    FormattableString.Invariant($"Scambia le scene {command.Number} e {command.Destination} dello storyboard")),
                    storySceneId: chosen.Id, storyScopeId: board.ScopeId, storySwap: swap);
                RecordStoryNotice(T("Scene positions swapped; existing media is unchanged. Say Undo the last storyboard move to reverse it.",
                    "Posizioni delle scene scambiate. I media non cambiano. Scrivi Annulla l’ultimo spostamento dello storyboard per annullare."));
                return;
            }
            if (command.Operation == "move")
            {
                if (command.Destination < 1 || command.Destination > board.Scenes.Count)
                {
                    RecordStoryNotice(T("The destination is outside this storyboard.", "La destinazione non è in questo storyboard."), error: true);
                    return;
                }
                if (command.Destination == command.Number)
                {
                    RecordStoryNotice(T("The scene is already at that position.", "La scena è già in quella posizione."));
                    return;
                }
                if (!Guid.TryParseExact(board.ScopeId, "N", out _))
                {
                    RecordStoryNotice(T("This storyboard cannot be edited safely. Start a new storyboard in this chat.",
                        "Non è possibile modificare in sicurezza questo storyboard. Creane uno nuovo in questa chat."), error: true);
                    return;
                }
                if (ChatCharacterReferencePolicy.HasActiveStoryJobs(Conversation))
                {
                    RecordStoryNotice(T("Wait for the current storyboard job to finish before moving a scene.",
                        "Attendi la fine del lavoro sullo storyboard prima di spostare una scena."), error: true);
                    return;
                }
                AddCharacterMessage("user", ChatCharacterReferencePolicy.StoryMove,
                    command.Destination.ToString(System.Globalization.CultureInfo.InvariantCulture), storySceneId: chosen.Id,
                    storyScopeId: board.ScopeId);
                RecordStoryNotice(T("Scene moved. Existing media is unchanged. Say Undo the last storyboard move before the next scene edit to reverse it.",
                    "Scena spostata. I media non cambiano. Scrivi Annulla l’ultimo spostamento dello storyboard prima di modificare un’altra scena."));
                return;
            }
            if (command.Operation is not ("image" or "video")) return;
            if (!ReferenceEquals(boardOwner, Conversation) || boardVisit != ConversationRevision) return;
            var (manualPin, manualDigest) = ChatCharacterReferencePolicy.ChooseEditSource(boardOwner, null, CharacterImageLimit);
            var manualAdmission = ChatCharacterReferencePolicy.AdmitIdleStoryboardChange(boardOwner, board,
                manualPin, manualDigest, HistoryStore.ReadStoryRenderResume(boardOwner));
            if (!ReferenceEquals(boardOwner, Conversation) || boardVisit != ConversationRevision) return;
            if (manualAdmission != ChatCharacterReferencePolicy.StoryboardChangeAdmission.Allowed)
            {
                RecordStoryNotice(manualAdmission switch
                {
                    ChatCharacterReferencePolicy.StoryboardChangeAdmission.HasResume => StoryResumePendingNotice(),
                    ChatCharacterReferencePolicy.StoryboardChangeAdmission.Busy => T(
                        "Wait for the current storyboard job to finish before generating this scene.",
                        "Attendi la fine del lavoro sullo storyboard prima di generare questa scena."),
                    _ => T("The active storyboard changed. No scene was started.",
                        "Lo storyboard attivo è cambiato. Nessuna scena è stata avviata.")
                }, error: true, persist: false);
                return;
            }
            if (command.Operation == "image")
                await SendCharacterTurnAsync(ChatCharacterReferencePolicy.Edit, chosen.Still, null, storySceneId: chosen.RevisionId, storyScopeId: board.ScopeId);
            else
                await SendCharacterTurnAsync(ChatCharacterReferencePolicy.Video, chosen.Motion, null, storySceneId: chosen.RevisionId, storyScopeId: board.ScopeId);
        }

        private async Task RenderCharacterStoryAsync(ChatCharacterReferencePolicy.Storyboard board, int newSceneLimit, bool nextOnly,
            StoryRenderResumeTicket? resume = null, string? focusedRevision = null)
        {
            Conversation owner = Conversation;
            if (owner.IsIncognito || IsBusy || _characterIntake) return;
            string ownerId = owner.Id;
            long ownerVisit = ConversationRevision;
            var pinEvent = ChatCharacterReferencePolicy.CurrentComicPin(owner);
            int? pinIndex = pinEvent?.CharacterReferenceIndex;
            string? pinEventId = pinEvent?.MessageId;
            var gaming = GamingManager.Current;
            long imageLimit = CharacterImageLimit;
            var (pin, pinDigest) = ChatCharacterReferencePolicy.ChooseEditSource(owner, null, imageLimit);
            if (gaming.IsActive)
            {
                RecordStoryNotice(T("End Gaming Mode before starting or resuming a storyboard render.",
                    "Termina la modalità Gaming prima di avviare o riprendere la generazione dello storyboard."), error: true);
                return;
            }
            if (pinEvent is null || newSceneLimit <= 0 || !Guid.TryParseExact(board.ScopeId, "N", out _) || pin == null
                || !ChatCharacterReferencePolicy.IsDigest(pinDigest) || !IsManagedCharacterImage(pin))
            {
                RecordStoryNotice(T("Render needs a current pinned image and a storyboard with at least one scene.",
                    "Per generare le scene serve un riferimento fissato e uno storyboard con almeno una scena."), error: true);
                return;
            }
            using var batch = new CancellationTokenSource();
            CancellationToken ct = batch.Token;
            int preserved = 0, rendered = 0, sceneNumber = 0;
            void Retire()
            {
                try { batch.Cancel(); }
                catch (Exception ex) when (ex is ObjectDisposedException or AggregateException) { }
            }
            void RetireForGaming(object? sender, EventArgs e) { if (gaming.IsActive) Retire(); }
            void CheckScope()
            {
                if (gaming.IsActive) throw new StoryMediaException("gaming_active");
                ct.ThrowIfCancellationRequested();
                if (!ReferenceEquals(_storyRender, batch) || !ReferenceEquals(owner, Conversation) || ConversationRevision != ownerVisit)
                    throw new OperationCanceledException(ct);
                var (current, digest) = ChatCharacterReferencePolicy.ChooseEditSource(owner, null, imageLimit);
                if (owner.IsIncognito || owner.Id != ownerId || !ReferenceEquals(pinEvent, ChatCharacterReferencePolicy.CurrentComicPin(owner))
                    || pinEvent.MessageId != pinEventId || pinEvent.CharacterReferenceIndex != pinIndex
                    || current is null || current.Id != pin.Id || current.LocalPath != pin.LocalPath
                    || current.FileName != pin.FileName || current.MediaType != pin.MediaType || current.SizeBytes != pin.SizeBytes
                    || current.MediaJobId != pin.MediaJobId || digest != pinDigest || !ChatCharacterReferencePolicy.MatchesRenderStoryboard(owner, board))
                    throw new StoryMediaException("story_scope_changed");
            }

            _storyRender = batch;
            ConversationChanged += Retire;
            gaming.StateChanged += RetireForGaming;
            try
            {
                Status = T("Checking the pinned reference locally…", "Verifica locale del riferimento fissato…");
                RaiseState();
                CheckScope();
                string observedDigest;
                try { observedDigest = await ChatCharacterReferencePolicy.CaptureDigestAsync(pin, imageLimit, ct); }
                catch (Exception ex) when (ex is IOException or ArgumentException or NotSupportedException
                    or UnauthorizedAccessException or System.Security.SecurityException)
                {
                    throw new StoryMediaException("story_pin_unverified");
                }
                CheckScope();
                if (!IsManagedCharacterImage(pin) || !string.Equals(observedDigest, pinDigest, StringComparison.OrdinalIgnoreCase))
                    throw new StoryMediaException("story_pin_unverified");

                var observed = HistoryStore.ReadStoryRenderResume(owner);
                CheckScope();
                StoryRenderResumeTicket? checkpoint = resume;
                if (resume != null && (observed is null || observed.AttemptId != resume.AttemptId
                    || observed.BoardSha256 != resume.BoardSha256 || observed.NextOnly != resume.NextOnly
                    || !observed.AllowedRevisions.SequenceEqual(resume.AllowedRevisions, StringComparer.Ordinal)
                    || !ChatCharacterReferencePolicy.TryGetStoryRenderResumeFocus(owner, board, pin, pinDigest!, resume, out focusedRevision)))
                {
                    RecordStoryNotice(T("The saved render changed or no longer matches the reference and scene revisions. No render was started.",
                        "La generazione salvata è cambiata o non corrisponde più al riferimento e alle revisioni delle scene. Nessuna generazione è stata avviata."),
                        error: true);
                    return;
                }
                var targets = ChatCharacterReferencePolicy.StoryRenderTargets(board, focusedRevision);
                if (targets.Length == 0) throw new StoryMediaException("story_scope_changed");
                if (checkpoint == null)
                {
                    var admission = ChatCharacterReferencePolicy.AdmitIdleStoryboardChange(owner, board, pin, pinDigest, observed);
                    if (admission == ChatCharacterReferencePolicy.StoryboardChangeAdmission.HasResume)
                    {
                        RecordStoryNotice(StoryResumePendingNotice(), error: true);
                        return;
                    }
                    if (admission != ChatCharacterReferencePolicy.StoryboardChangeAdmission.Allowed)
                    {
                        RecordStoryNotice(T("Wait for current work and review the active storyboard before rendering.",
                            "Attendi il lavoro in corso e controlla lo storyboard attivo prima di avviare una generazione."), error: true);
                        return;
                    }
                    var selected = focusedRevision is null
                        ? ChatCharacterReferencePolicy.SelectStoryRenderResume(owner, board, pin, pinDigest!,
                            newSceneLimit, nextOnly, CharacterImageLimit)
                        : ChatCharacterReferencePolicy.SelectFocusedStoryRenderResume(owner, board, pin, pinDigest!,
                            focusedRevision, CharacterImageLimit);
                    if (selected != null)
                    {
                        CheckScope();
                        if (!HistoryStore.SaveStoryRenderResume(owner, selected, observed?.AttemptId))
                        {
                            RecordStoryNotice(T("The render selection could not be saved safely. Check the storyboard and retry; no render was started.",
                                "Non è stato possibile salvare in sicurezza la selezione. Controlla lo storyboard e riprova; nessuna generazione è stata avviata."), error: true);
                            return;
                        }
                        checkpoint = selected;
                    }
                }

                _storyRenderResume = checkpoint == null ? null : (owner, checkpoint.AttemptId);
                var allowed = checkpoint?.AllowedRevisions.ToHashSet(StringComparer.Ordinal);
                var verifiedSelection = new HashSet<string>(StringComparer.Ordinal);

                foreach (var (scene, number) in targets)
                {
                    sceneNumber = number;
                    CheckScope();
                    var stage = ChatCharacterReferencePolicy.NextSceneRenderStage(owner, board, scene, CharacterImageLimit);
                    if (stage == ChatCharacterReferencePolicy.SceneRenderStage.Busy)
                        throw new StoryMediaException("story_job_pending");
                    if (stage == ChatCharacterReferencePolicy.SceneRenderStage.Ambiguous)
                        throw new StoryMediaException("story_scene_unverified");
                    bool needsGeneration = stage != ChatCharacterReferencePolicy.SceneRenderStage.Verify;
                    if (needsGeneration && allowed is null)
                        throw new StoryMediaException("story_selection_unverified");
                    if (needsGeneration && (rendered >= newSceneLimit
                        || allowed?.Contains(scene.RevisionId) != true))
                        break;

                    Status = T($"Story scene {sceneNumber}/{board.Scenes.Count}…", $"Scena {sceneNumber}/{board.Scenes.Count}…");
                    RaiseState();
                    CheckScope();
                    bool OwnsStageVisit() => !owner.IsIncognito && owner.Id == ownerId
                        && ReferenceEquals(owner, Conversation) && ConversationRevision == ownerVisit
                        && ReferenceEquals(_storyRender, batch) && !ct.IsCancellationRequested && !gaming.IsActive;
                    void RequireSavedStoryDispatch()
                    {
                        CheckScope();
                        if (checkpoint is null || !LocalStoryboardRenderArchive.OwnsStageDispatch(
                            checkpoint, scene.RevisionId, OwnsStageVisit,
                            () => HistoryStore.ReadStoryRenderResume(owner, readOnly: true)))
                            throw new StoryMediaException("story_selection_retired");
                    }

                    if (stage == ChatCharacterReferencePolicy.SceneRenderStage.Image)
                    {
                        await SendCharacterTurnAsync(ChatCharacterReferencePolicy.Edit, scene.Still, null,
                            storySceneId: scene.RevisionId, storyScopeId: board.ScopeId, storyCancellation: ct,
                            requireSavedStoryDispatch: RequireSavedStoryDispatch);
                        RequireSavedStoryDispatch();
                        stage = ChatCharacterReferencePolicy.NextSceneRenderStage(owner, board, scene, CharacterImageLimit);
                        if (stage != ChatCharacterReferencePolicy.SceneRenderStage.Video)
                            throw new StoryMediaException("story_image_failed");
                    }

                    if (stage == ChatCharacterReferencePolicy.SceneRenderStage.Video)
                    {
                        await SendCharacterTurnAsync(ChatCharacterReferencePolicy.Video, scene.Motion, null,
                            storySceneId: scene.RevisionId, storyScopeId: board.ScopeId, storyCancellation: ct,
                            requireSavedStoryDispatch: RequireSavedStoryDispatch);
                        RequireSavedStoryDispatch();
                        if (ChatCharacterReferencePolicy.NextSceneRenderStage(owner, board, scene, CharacterImageLimit)
                            != ChatCharacterReferencePolicy.SceneRenderStage.Verify)
                            throw new StoryMediaException("story_clip_failed");
                    }

                    var manifest = await ChatCharacterReferencePolicy.BuildClipManifestAsync(owner, CharacterImageLimit,
                        AppPaths.GeneratedVideosDir, ct, scene.RevisionId, exactLiveHandoff: true);
                    CheckScope();
                    var clip = manifest.Clips.Single();
                    var expected = new PaRuX.Contracts.StoryClipCheckItem(clip.JobId, clip.RevisionId, clip.StartImageSha256, clip.Sha256);
                    await PaRuXServerController.Current.EnsureRunningAsync(null, ct);
                    CheckScope();
                    if (!await StoryMediaClient.VerifyCoreClipAsync(board.ScopeId!, expected, ct))
                        throw new StoryMediaException("missing_clip_receipt");
                    CheckScope();
                    if (allowed?.Contains(scene.RevisionId) == true) verifiedSelection.Add(scene.RevisionId);
                    if (needsGeneration)
                    {
                        rendered++;
                        if (nextOnly) break;
                    }
                    else preserved++;
                }

                CheckScope();
                if (checkpoint != null && verifiedSelection.Count == checkpoint.AllowedRevisions.Length
                    && !HistoryStore.ClearCompletedStoryRenderResume(owner, checkpoint, CheckScope))
                {
                    CheckScope();
                    RecordStoryNotice(T(
                        "The selected clips were verified, but their saved render selection could not be retired. Check storyboard progress before continuing. Nothing was assembled.",
                        "Le clip selezionate sono state verificate, ma non è stato possibile chiudere la selezione di generazione salvata. Controlla l’avanzamento dello storyboard prima di continuare. Nessun montaggio eseguito."),
                        error: true);
                    return;
                }
                if (focusedRevision is not null)
                {
                    if (preserved + rendered != 1) throw new StoryMediaException("story_selection_unverified");
                    RecordStoryNotice(rendered == 1
                        ? T($"Scene {sceneNumber} rendered and its clip receipt verified. Other scenes were left unchanged. Nothing was assembled.",
                            $"Scena {sceneNumber} generata e ricevuta della clip verificata. Le altre scene sono rimaste invariate. Nessun montaggio eseguito.")
                        : T($"Scene {sceneNumber} already had a verified clip. No generation or assembly was started.",
                            $"La scena {sceneNumber} aveva già una clip verificata. Nessuna generazione o montaggio avviato."));
                    return;
                }
                bool complete = preserved + rendered == board.Scenes.Count;
                string continueCommand = nextOnly ? "/character story render-next" : "/character story render";
                RecordStoryNotice(complete
                    ? T($"All {board.Scenes.Count} scenes verified. Generated {rendered}; kept {preserved}. Nothing was assembled.",
                        $"Verificate tutte le {board.Scenes.Count} scene. Generate {rendered}; mantenute {preserved}. Nessun montaggio eseguito.")
                    : T($"Generated and verified {rendered} scene(s); kept {preserved}. Run {continueCommand} again to continue. Nothing was assembled.",
                        $"Generate e verificate {rendered} scene; mantenute {preserved}. Esegui di nuovo {continueCommand} per continuare. Nessun montaggio eseguito."));
            }
            catch (OperationCanceledException)
            {
                if (ReferenceEquals(owner, Conversation))
                    RecordStoryNotice(T("Story rendering stopped. Verified scenes were kept; no further scenes were queued.",
                        "Generazione della storia interrotta. Le scene verificate sono state mantenute; nessun’altra scena è stata messa in coda."));
            }
            catch (Exception ex) when (ex is IOException or LocalAiException or System.Net.Http.HttpRequestException
                or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                if (!ReferenceEquals(owner, Conversation)) return;
                string detail = (ex as StoryMediaException)?.Code switch
                {
                    "gaming_active" => T("Gaming Mode is active.", "La modalità Gaming è attiva."),
                    "story_pin_unverified" => T("The pinned local reference is missing, changed or no longer a supported image. Restore the reviewed file before starting.",
                        "Il riferimento locale fissato manca, è cambiato o non è più un’immagine supportata. Ripristina il file già verificato prima di avviare la generazione."),
                    "story_scope_changed" => T("The character reference, scene order or revision changed.",
                        "Il riferimento del personaggio, l’ordine o la revisione delle scene è cambiato."),
                    "story_selection_retired" => StoryRenderSelectionRetiredNotice(),
                    "story_selection_unverified" => T("No verified render selection was saved. Review the storyboard and try again.",
                        "Non è stata salvata una selezione di generazione verificata. Controlla lo storyboard e riprova."),
                    "story_job_pending" => T("A story job is already running. Check its result before continuing.",
                        "C’è già un lavoro della storia in corso. Controlla l’esito prima di continuare."),
                    "story_scene_unverified" => T("Check or explicitly retry the preceding scene job. This batch will not replace an uncertain result.",
                        "Controlla o riprova esplicitamente il lavoro precedente della scena. La generazione in sequenza non sostituisce un risultato incerto."),
                    "story_image_failed" => T("The scene image did not complete. Check the preceding media result.",
                        "L’immagine della scena non è stata completata. Controlla il risultato precedente."),
                    "story_clip_failed" => T("The scene clip did not complete. Check the preceding media result.",
                        "La clip della scena non è stata completata. Controlla il risultato precedente."),
                    _ => T("The exact local clip or its Core receipt could not be verified. No replacement was submitted.",
                        "Non è stato possibile verificare la clip locale o la ricevuta Core. Nessuna sostituzione è stata inviata.")
                };
                string context = sceneNumber == 0
                    ? T("Story rendering did not start. ", "La generazione dello storyboard non è partita. ")
                    : T($"Story render stopped at scene {sceneNumber}. ", $"Generazione interrotta alla scena {sceneNumber}. ");
                RecordStoryNotice(context + detail, error: true);
            }
            finally
            {
                gaming.StateChanged -= RetireForGaming;
                ConversationChanged -= Retire;
                if (ReferenceEquals(_storyRender, batch))
                {
                    _storyRender = null;
                    _storyRenderResume = null;
                    Status = null;
                    RaiseState();
                }
            }
        }

        private static string StorySceneVerificationGamingNotice() => T(
            "End Gaming Mode before verifying this scene with the local Core.",
            "Esci dalla modalità Gaming prima di verificare questa scena con il Core locale.");

        private async Task CheckCharacterStoryAsync(bool assemble, bool narrated, int sceneNumber = 0, int omittedNarrationScene = 0,
            ChatCharacterReferencePolicy.StorySceneRange? exportRange = null,
            ChatCharacterReferencePolicy.StorySceneOrder? exportOrder = null, bool portrait = false, bool holdLastFrameForNarration = false, bool fadeJoins = false)
        {
            Conversation owner = Conversation;
            var reviewedBoard = ChatCharacterReferencePolicy.ReadStoryboard(owner);
            bool pinBoundExport = portrait || exportOrder is not null || holdLastFrameForNarration || fadeJoins;
            var reportPin = assemble && !pinBoundExport ? null : ChatCharacterReferencePolicy.CurrentComicPin(owner);
            string ownerId = owner.Id;
            long ownerVisit = ConversationRevision;
            string? reportPinId = reportPin?.MessageId, reportPinDigest = reportPin?.CharacterReferenceDigest;
            int? reportPinIndex = reportPin?.CharacterReferenceIndex;
            var gaming = GamingManager.Current;
            var reviewedScene = sceneNumber != 0 && reviewedBoard is not null
                ? ChatCharacterReferencePolicy.NumberedScene(reviewedBoard, sceneNumber) : null;
            var reviewedNarration = assemble && narrated && reviewedBoard is not null
                ? portrait || holdLastFrameForNarration
                    ? ChatCharacterReferencePolicy.CaptureNarrationExport(owner, reviewedBoard, exactCurrent: true)
                    : exportOrder is null
                        ? ChatCharacterReferencePolicy.CaptureNarrationExport(owner, reviewedBoard, exportRange)
                        : ChatCharacterReferencePolicy.CaptureNarrationExport(owner, reviewedBoard, exportOrder: exportOrder)
                : null;
            var omitted = reviewedNarration is not null && omittedNarrationScene != 0
                ? ChatCharacterReferencePolicy.SelectNarrationOmission(reviewedNarration, omittedNarrationScene) : null;
            using var cts = new CancellationTokenSource();
            _cts = cts;
            IsBusy = true;
            Status = assemble ? T("Assembling the story locally…", "Montaggio locale della storia…")
                : T("Checking story clips locally…", "Verifica locale delle clip della storia…");
            bool OwnsStoryVisit() => ReferenceEquals(_cts, cts) && ReferenceEquals(owner, Conversation)
                && owner.Id == ownerId && !owner.IsIncognito && ConversationRevision == ownerVisit;
            void RetireReport()
            {
                try { cts.Cancel(); }
                catch (Exception ex) when (ex is ObjectDisposedException or AggregateException) { }
            }
            void RetireReportForGaming(object? sender, EventArgs e) { if (gaming.IsActive) RetireReport(); }
            void CheckReportLifetime()
            {
                RequireStoryOperation();
                if (reportPin is null || reviewedBoard is null
                    || !ReferenceEquals(reportPin, ChatCharacterReferencePolicy.CurrentComicPin(owner))
                    || reportPin.MessageId != reportPinId || reportPin.CharacterReferenceDigest != reportPinDigest
                    || reportPin.CharacterReferenceIndex != reportPinIndex
                    || !ChatCharacterReferencePolicy.MatchesRenderStoryboard(owner, reviewedBoard))
                    throw new StoryMediaException("story_check_selection_changed");
            }

            ConversationChanged += RetireReport;
            gaming.StateChanged += RetireReportForGaming;
            void RequireStoryOperation()
            {
                cts.Token.ThrowIfCancellationRequested();
                if (!OwnsStoryVisit()) throw new OperationCanceledException(cts.Token);
                if (gaming.IsActive) throw new StoryMediaException("gaming_active");
            }
            try
            {
                RaiseState();
                if (assemble) RequireStoryOperation();
                if (exportRange is { } interval)
                {
                    if ((!assemble && narrated) || sceneNumber != 0 || omittedNarrationScene != 0
                        || reviewedBoard is null || !interval.Fits(reviewedBoard.Scenes.Count))
                        throw new StoryMediaException("invalid_story_scene_range");
                    if (GamingManager.Current.IsActive) throw new StoryMediaException("gaming_active");
                }
                if (assemble && narrated && reviewedNarration is null)
                    throw new StoryMediaException("invalid_story_narration");
                if (omittedNarrationScene != 0 && omitted is null)
                    throw new StoryMediaException("invalid_story_narration_omission");
                if (sceneNumber != 0)
                {
                    if (GamingManager.Current.IsActive) throw new StoryMediaException("gaming_active");
                    if (reviewedScene is null || !LocalStoryboardRenderArchive.IsCanonicalId(reviewedBoard?.ScopeId))
                        throw new StoryMediaException("story_check_selection_changed");
                }
                if (!assemble)
                {
                    if (reviewedBoard is null) throw new ChatCharacterReferencePolicy.StoryClipCheckException("empty", 0);
                    CheckReportLifetime();
                }
                var exportPeer = assemble ? PaRuXServerController.TryReadReviewedCoreIdentity() : null;
                if (assemble && exportPeer is null) throw new StoryMediaException("story_export_core_unavailable");
                bool OwnsOrderedExport() => !cts.IsCancellationRequested && OwnsStoryVisit() && !gaming.IsActive
                    && owner.ParentConversationId is null && owner.ParentMessageId is null
                    && PaRuXServerController.TryReadReviewedCoreIdentity() == exportPeer
                    && reportPin is not null && LocalStoryboardRenderArchive.IsCanonicalId(reportPinId)
                    && ChatCharacterReferencePolicy.IsDigest(reportPinDigest) && ReferenceEquals(reportPin, ChatCharacterReferencePolicy.CurrentComicPin(owner))
                    && reportPin.MessageId == reportPinId && reportPin.CharacterReferenceDigest == reportPinDigest
                    && reportPin.CharacterReferenceIndex == reportPinIndex
                    && reviewedBoard is not null && ChatCharacterReferencePolicy.ReadStoryboard(owner)?.Title == reviewedBoard.Title
                    && ChatCharacterReferencePolicy.MatchesRenderStoryboard(owner, reviewedBoard);
                HistoryStore.NamedStoryboardCheckpoint? orderedCheckpoint = null;
                if (pinBoundExport)
                {
                    if (!assemble || exportRange is not null || sceneNumber != 0 || omittedNarrationScene != 0
                        || reviewedBoard is null || (portrait && exportOrder is not null)
                        || (holdLastFrameForNarration && (!narrated || portrait || exportOrder is not null))
                        || (fadeJoins && (narrated || portrait || exportOrder is not null || reviewedBoard.Scenes.Count < 2))
                        || (exportOrder is not null && !exportOrder.Fits(reviewedBoard.Scenes.Count)))
                        throw new StoryMediaException("invalid_story_scene_order");
                    if (!OwnsOrderedExport() ||
                        (orderedCheckpoint = HistoryStore.CaptureNamedStoryboardCheckpoint(ownerId, readOnly: true)) is null
                        || !HistoryStore.MatchesNamedStoryboardEditableHistory(owner, orderedCheckpoint))
                        throw new StoryMediaException("story_export_history_unavailable");
                }
                var manifest = await ChatCharacterReferencePolicy.BuildClipManifestAsync(owner, CharacterImageLimit,
                    AppPaths.GeneratedVideosDir, cts.Token, reviewedScene?.RevisionId, exportRange, exactLiveHandoff: assemble,
                    exportOrder: exportOrder, ownsOrderedRead: pinBoundExport ? OwnsOrderedExport : null);
                RequireStoryOperation();
                if (assemble)
                {
                    if (exportPeer is null || reviewedBoard is null || !Guid.TryParseExact(reviewedBoard.ScopeId, "N", out _))
                        throw new StoryMediaException("missing_clip_receipt");
                    var exportCheckpoint = orderedCheckpoint ?? HistoryStore.CaptureNamedStoryboardCheckpoint(ownerId, readOnly: true);
                    if (exportCheckpoint is null || !HistoryStore.MatchesNamedStoryboardEditableHistory(owner, exportCheckpoint))
                        throw new StoryMediaException("story_export_history_unavailable");

                    bool MatchesClips() => ChatCharacterReferencePolicy.MatchesStoryExportSelection(
                        owner, reviewedBoard, manifest, CharacterImageLimit, exportRange, exactLiveHandoff: true, exportOrder: exportOrder);
                    bool MatchesNarration() => reviewedNarration is null
                        || (portrait || holdLastFrameForNarration
                            ? ChatCharacterReferencePolicy.MatchesNarrationExport(owner, reviewedBoard, reviewedNarration, exactCurrent: true)
                            : exportOrder is null
                                ? ChatCharacterReferencePolicy.MatchesNarrationExport(owner, reviewedBoard, reviewedNarration, exportRange)
                                : ChatCharacterReferencePolicy.MatchesNarrationExport(owner, reviewedBoard, reviewedNarration, exportOrder: exportOrder));
                    bool CanCommitExport() => !cts.IsCancellationRequested && OwnsStoryVisit() && !gaming.IsActive
                        && PaRuXServerController.TryReadReviewedCoreIdentity() == exportPeer
                        && (!pinBoundExport || OwnsOrderedExport()) && MatchesClips() && MatchesNarration();

                    void CheckExportSelection()
                    {
                        RequireStoryOperation();
                        if (PaRuXServerController.TryReadReviewedCoreIdentity() != exportPeer)
                            throw new StoryMediaException("story_export_core_unavailable");
                        if (!MatchesClips() || (pinBoundExport && (!OwnsOrderedExport()
                            || HistoryStore.CaptureNamedStoryboardCheckpoint(ownerId, readOnly: true)?.Identity != exportCheckpoint.Identity)))
                            throw new StoryMediaException("story_export_selection_changed");
                        if (!MatchesNarration()) throw new StoryMediaException("story_export_narration_changed");
                    }

                    CheckExportSelection();
                    var selection = new PaRuX.Contracts.StoryClipCheckRequest(reviewedBoard.ScopeId!, manifest.Clips.Select(clip =>
                        new PaRuX.Contracts.StoryClipCheckItem(clip.JobId, clip.RevisionId, clip.StartImageSha256, clip.Sha256)).ToList());
                    string text = fadeJoins
                            ? T("Exported a separate silent storyboard with fade-to-black joins. The original clips and timing are unchanged.",
                                "Esportato un video separato e muto con dissolvenze al nero tra le scene. Le clip originali e i tempi restano invariati.")
                            : holdLastFrameForNarration
                            ? T("Exported the storyboard with the saved narration. Longer lines hold the last frame of their scene; source clips and narration were not changed.",
                                "Storyboard esportato con la narrazione salvata. Per le battute più lunghe resta visibile l’ultimo fotogramma della scena; clip e narrazione originali restano invariate.")
                            : portrait && narrated
                            ? T("Exported the storyboard as a 720 × 1280 portrait video with the saved narration. Scenes with no attached narration are silent.",
                                "Storyboard esportato in un video verticale 720 × 1280 con la narrazione salvata. Le scene senza narrazione allegata sono mute.")
                            : portrait
                            ? T("Exported the storyboard as a 720 × 1280 portrait video without narration. The source clips are unchanged.",
                                "Storyboard esportato in un video verticale 720 × 1280 senza narrazione. Le clip originali sono invariate.")
                            : exportOrder is { } narratedOrder && narrated
                            ? T($"Exported storyboard clips locally with narration in this order: {narratedOrder.Text}. Scenes without narration are silent. The storyboard is unchanged.",
                                $"Clip dello storyboard esportate in locale con narrazione in questo ordine: {narratedOrder.Text}. Le scene senza narrazione sono mute. Lo storyboard non è cambiato.")
                            : exportOrder is { } ordered
                            ? T($"Exported storyboard clips locally in this order: {ordered.Text}. No audio. The storyboard and its source clips were not changed.",
                                $"Clip dello storyboard esportate in locale in questo ordine: {ordered.Text}. Senza audio. Lo storyboard e le clip originali non sono cambiati.")
                            : exportRange is { } exported && narrated
                            ? T($"Exported storyboard scenes {exported.First} to {exported.Last} locally with their attached narration. Scenes without narration are silent.",
                                $"Esportate in locale le scene dalla {exported.First} alla {exported.Last} dello storyboard con la narrazione allegata. Le scene senza narrazione sono mute.")
                            : exportRange is { } silent
                            ? T($"Exported storyboard scenes {silent.First} to {silent.Last} locally without audio. Original clips and narration were kept.",
                                $"Esportate in locale le scene dalla {silent.First} alla {silent.Last} dello storyboard, senza audio. Clip e narrazione originali restano invariate.")
                            : omitted is not null
                            ? T($"The local export omits narration from scene {omittedNarrationScene} only. The original scene tracks are unchanged.",
                                $"L’esportazione locale omette solo la narrazione della scena {omittedNarrationScene}. Le tracce originali restano invariate.")
                            : narrated
                            ? T("Story assembled locally with the attached narration. Scenes with no narration are silent.",
                                "Storia montata in locale con la narrazione allegata. Le scene senza narrazione sono mute.")
                            : T("Story assembled locally in storyboard order, without audio. No files were uploaded to the internet.",
                                "Storia montata in locale nell’ordine dello storyboard, senza audio. Nessun file è stato caricato su Internet.");
                    bool localCheckpoint = holdLastFrameForNarration || fadeJoins || owner.Messages.Any(m => m.IsStreaming && m.TextGenerationId != null);
                    ChatMessage? result = null;
                    var pendingSync = new HistoryStore.DeferredConversationSync();
                    ChatAttachment? savedMovie = null;
                    string? savedDigest = null;
                    DateTime? committed = null;
                    bool CommitResult(ChatAttachment movie, string digest, Func<bool> ownsTransport)
                    {
                        lock (_persistGate)
                        {
                            CheckExportSelection();
                            var candidate = new ChatMessage
                            {
                                Role = "assistant", Content = text,
                                CharacterReferenceAction = ChatCharacterReferencePolicy.StorySummary,
                                CharacterReferenceOwnerId = ownerId, Attachments = [movie]
                            };
                            committed = HistoryStore.SaveStoryboardExport(
                                owner, exportCheckpoint, candidate, localCheckpoint,
                                () => ownsTransport() && CanCommitExport(), pendingSync);
                            if (!committed.HasValue) return false;
                            result = candidate;
                            savedMovie = movie;
                            savedDigest = digest;
                            return true;
                        }
                    }

                    async Task RecheckDerivedClips(CancellationToken token)
                    {
                        CheckExportSelection();
                        var clips = await ChatCharacterReferencePolicy.BuildClipManifestAsync(owner, CharacterImageLimit,
                            AppPaths.GeneratedVideosDir, token, exactLiveHandoff: true, ownsOrderedRead: OwnsOrderedExport);
                        CheckExportSelection();
                        if (!manifest.Clips.SequenceEqual(clips.Clips) || !manifest.LocalSelection.SequenceEqual(clips.LocalSelection))
                            throw new StoryMediaException("story_export_selection_changed");
                    }

                    if (narrated)
                    {
                        CheckExportSelection();
                        var input = portrait || holdLastFrameForNarration
                            ? await ReadNarratedStoryExportAsync(owner, selection, reviewedNarration!, cts.Token,
                                checkOrderedSelection: CheckExportSelection)
                            : exportOrder is null
                                ? await ReadNarratedStoryExportAsync(owner, selection, reviewedNarration!, cts.Token, omitted, exportRange)
                                : await ReadNarratedStoryExportAsync(owner, selection, reviewedNarration!, cts.Token,
                                    exportOrder: exportOrder, checkOrderedSelection: CheckExportSelection);
                        CheckExportSelection();
                        async Task RecheckHeldNarrationSources(CancellationToken token)
                        {
                            await RecheckDerivedClips(token);
                            var audio = await ReadNarratedStoryExportAsync(owner, selection, reviewedNarration!, token,
                                checkOrderedSelection: CheckExportSelection);
                            CheckExportSelection();
                            if (!input.Narration.Select(x => (x.RevisionId, x.Sha256))
                                .SequenceEqual(audio.Narration.Select(x => (x.RevisionId, x.Sha256))))
                                throw new StoryMediaException("story_export_narration_changed");
                        }
                        if (portrait)
                            await StoryMediaClient.AssembleNarratedPortraitAsync(exportPeer, input, OwnsStoryVisit, CanCommitExport, CommitResult, cts.Token);
                        else
                            await StoryMediaClient.AssembleNarratedAsync(exportPeer,
                                holdLastFrameForNarration ? input with { HoldLastFrameForNarration = true } : input,
                                OwnsStoryVisit, CanCommitExport, CommitResult, cts.Token,
                                recheckDerivedSources: holdLastFrameForNarration ? RecheckHeldNarrationSources : null);
                    }
                    else if (fadeJoins)
                    {
                        CheckExportSelection();
                        await StoryMediaClient.AssembleFadeJoinsAsync(exportPeer, selection, OwnsStoryVisit, CanCommitExport, CommitResult,
                            RecheckDerivedClips, cts.Token);
                    }
                    else
                    {
                        CheckExportSelection();
                        if (portrait)
                            await StoryMediaClient.AssemblePortraitAsync(exportPeer, selection, OwnsStoryVisit, CanCommitExport, CommitResult, cts.Token);
                        else
                            await StoryMediaClient.AssembleAsync(exportPeer, selection, OwnsStoryVisit, CanCommitExport, CommitResult, cts.Token);
                    }
                    bool attached = false;
                    lock (_persistGate)
                    {
                        if (result is not null && committed.HasValue && OwnsStoryVisit())
                        {
                            owner.Messages.Add(result);
                            owner.UpdatedUtc = committed.Value;
                            attached = true;
                        }
                    }
                    if (attached && OwnsStoryVisit())
                    {
                        try { MessageAdded?.Invoke(result!); }
                        catch (Exception) { } // The exact movie was already checkpointed.
                    }
                    if (attached && !localCheckpoint && OwnsStoryVisit())
                    {
                        // Ordinary history sync and artifact capture may read the finished file.
                        // Keep them outside the exclusive stage lifetime and never resave the movie.
                        if (pendingSync.Saved is { } saved && savedMovie is { } movie && savedDigest is { } digest)
                            _ = StoryMediaClient.ShareCommittedMovieAsync(movie, digest,
                                () => ReferenceEquals(owner, Conversation) && owner.Id == ownerId && !owner.IsIncognito
                                    && ConversationRevision == ownerVisit && !gaming.IsActive
                                    && PaRuXServerController.TryReadReviewedCoreIdentity() == exportPeer,
                                () => HistoryStore.MatchesDeferredStoryboardExport(saved)
                                    && PaRuXServerController.TryReadReviewedCoreIdentity() == exportPeer
                                    ? ConversationSyncClient.Current.PushAsync(saved) : Task.CompletedTask);
                        ConversationPersisted?.Invoke();
                    }
                    return;
                }
                WorkflowQueueIdentity? sceneReportPeer = null;
                void CheckReportSelection()
                {
                    CheckReportLifetime();
                    if (!MatchesReportSelection()) throw new StoryMediaException("story_check_selection_changed");
                    if (sceneReportPeer is not null && PaRuXServerController.TryReadReviewedCoreIdentity() != sceneReportPeer)
                        throw new StoryMediaException("story_check_core_unavailable");
                }

                bool MatchesReportSelection() => reviewedBoard is not null && (reviewedScene is null
                    ? (exportRange is null
                        ? ChatCharacterReferencePolicy.MatchesStoryExportSelection(owner, reviewedBoard, manifest, CharacterImageLimit)
                        : ChatCharacterReferencePolicy.MatchesStoryExportSelection(owner, reviewedBoard, manifest, CharacterImageLimit, exportRange))
                    : ChatCharacterReferencePolicy.MatchesSingleStoryClipSelection(
                        owner, reviewedBoard, sceneNumber, manifest, CharacterImageLimit));

                CheckReportSelection();
                bool coreReceiptVerified = false;
                StorySubmittedVideoRoute? submittedRoute = null;
                if (reviewedScene is not null && reviewedBoard is not null)
                {
                    var clip = manifest.Clips.Single();
                    var peer = PaRuXServerController.TryReadReviewedCoreIdentity();
                    if (peer is null) throw new StoryMediaException("story_check_core_unavailable");
                    sceneReportPeer = peer;
                    bool OrdinaryRootStory() => owner.ParentConversationId is null && owner.ParentMessageId is null;
                    bool routeRequested = OrdinaryRootStory();
                    var observed = await StoryMediaClient.CheckCurrentSceneAsync(peer, reviewedBoard.ScopeId!,
                        new(clip.JobId, clip.RevisionId, clip.StartImageSha256, clip.Sha256), clip.SizeBytes, routeRequested,
                        () => OwnsStoryVisit() && !gaming.IsActive && (!routeRequested || OrdinaryRootStory())
                            && MatchesReportSelection(), cts.Token);
                    CheckReportSelection();
                    if (observed is null) throw new StoryMediaException("missing_clip_receipt");
                    coreReceiptVerified = true;
                    submittedRoute = routeRequested && OrdinaryRootStory() ? observed.Route : null;
                }
                var reportOptions = new System.Text.Json.JsonSerializerOptions { WriteIndented = true };
                byte[] json = submittedRoute is null
                    ? System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new
                    {
                        manifest.SchemaVersion, manifest.Kind, manifest.Assembly, manifest.Clips, CoreReceiptVerified = coreReceiptVerified
                    }, reportOptions)
                    : System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new
                    {
                        manifest.SchemaVersion, manifest.Kind, manifest.Assembly, manifest.Clips, CoreReceiptVerified = coreReceiptVerified,
                        SubmittedVideoRoute = submittedRoute
                    }, reportOptions);
                StorageQuotaService.EnsureCapacity(json.LongLength);
                CheckReportSelection();
                string folder = AppPaths.AttachmentsDir;
                Directory.CreateDirectory(folder);
                if ((File.GetAttributes(folder) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("The local attachments folder is not an ordinary directory.");
                string path = Path.Combine(folder, Guid.NewGuid().ToString("N") + ".json");
                // Own scope: the montage branch above has its own "committed" timestamp.
                {
                    bool created = false, committed = false;
                    var report = new ChatMessage
                    {
                        Role = "assistant", CharacterReferenceAction = ChatCharacterReferencePolicy.StorySummary,
                        CharacterReferenceOwnerId = ownerId,
                        Content = coreReceiptVerified
                            ? T($"Scene {sceneNumber}: the local clip and its Core receipt match. No other scene was checked and no film was assembled.",
                                $"Scena {sceneNumber}: la clip locale e la ricevuta del Core corrispondono. Nessun’altra scena è stata controllata e nessun film è stato montato.")
                                + (submittedRoute is null
                                    ? T(" The submitted checkpoints could not be attributed.", " Non è stato possibile attribuire i checkpoint inviati.")
                                    : T(" Submitted checkpoint(s): ", " Checkpoint inviati: ") + submittedRoute.Primary
                                        + (submittedRoute.Secondary is { } secondary ? " + " + secondary : string.Empty)
                                        + ". " + T("Recorded runtime build: ", "Build del runtime registrata: ")
                                        + submittedRoute.BuildTag + " / " + submittedRoute.BuildVariant + ". "
                                        + T("These are graph and build labels, not proof of the loaded model bytes.",
                                            "Sono etichette del grafo e della build, non prove dei file del modello caricati."))
                            : exportRange is { } checkedRange
                                ? T($"Checked only the local clips for scenes {checkedRange.First} to {checkedRange.Last} against their saved size and SHA-256. Core receipts were not checked and no film was assembled.",
                                    $"Verificate solo le clip locali delle scene dalla {checkedRange.First} alla {checkedRange.Last} rispetto alle dimensioni e allo SHA-256 salvati. Le ricevute del Core non sono state controllate e nessun film è stato montato.")
                            : T($"Checked {manifest.Clips.Count} clip file(s) against their saved size and SHA-256. Core receipts were not checked and no film was assembled.",
                                $"Verificati {manifest.Clips.Count} file di clip rispetto alle dimensioni e allo SHA-256 salvati. Le ricevute del Core non sono state controllate e nessun film è stato montato."),
                        Attachments = [new ChatAttachment { LocalPath = path, FileName = "story-clip-check.json",
                            MediaType = "application/json", SizeBytes = json.LongLength }]
                    };
                    try
                    {
                        using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                        {
                            created = true;
                            output.Write(json);
                            output.Flush(flushToDisk: true);
                        }
                        lock (_persistGate)
                        {
                            CheckReportSelection();
                            owner.Messages.Add(report);
                            try { committed = HistoryStore.Save(owner, localCheckpoint: true); }
                            finally { if (!committed) owner.Messages.Remove(report); }
                        }
                        if (!committed) throw new IOException("The report could not be attached to its local chat.");
                    }
                    finally
                    {
                        if (created && !committed) { try { File.Delete(path); } catch { } }
                    }
                    if (OwnsStoryVisit())
                    {
                        try { MessageAdded?.Invoke(report); }
                        catch (Exception) { } // An observer cannot undo the saved report.
                    }
                }
            }
            catch (ChatCharacterReferencePolicy.StoryClipCheckException ex)
            {
                if (!OwnsStoryVisit()) return;
                string detail = ex.Code switch
                {
                    "range" => T("The selected scene range is no longer available.", "L’intervallo di scene selezionato non è più disponibile."),
                    "selection-changed" => T("The reviewed storyboard selection changed. No movie was attached.",
                        "La selezione verificata dello storyboard è cambiata. Nessun filmato allegato."),
                    "empty" => T("Add at least one scene before running the check.", "Aggiungi almeno una scena prima del controllo."),
                    "missing" => T("Generate a completed clip for the current version of this scene.", "Genera una clip completa per la versione corrente di questa scena."),
                    "path" => T("The clip is missing or outside PaRuX’s managed video folder.", "La clip manca o non è nella cartella video gestita da PaRuX."),
                    "format" => T("The clip does not have the expected MP4 or WebM signature.", "La clip non ha la firma MP4 o WebM prevista."),
                    "duplicate" => T("A clip or job is reused by multiple scenes.", "Una clip o un lavoro è riutilizzato da più scene."),
                    "size" => T("The clip is invalid or the story exceeds the 256 MiB verification limit.", "La clip non è valida o la storia supera il limite di verifica di 256 MiB."),
                    "changed" => T("The clip’s SHA-256 or size no longer matches the original output.", "Lo SHA-256 o la dimensione della clip non corrisponde più all’output originale."),
                    _ => T("PaRuX could not read the clip.", "PaRuX non ha potuto leggere la clip.")
                };
                RecordStoryNotice(ex.Order > 0 ? T($"Scene {ex.Order}: ", $"Scena {ex.Order}: ") + detail : detail, error: true, persist: exportOrder is null);
            }
            catch (StoryMediaException ex)
            {
                if (!OwnsStoryVisit()) return;
                if (ex.Code == "story_export_history_unavailable")
                {
                    // Report the refused attachment in memory; do not immediately
                    // retry the failed checkpoint or restage the prior title/project.
                    RecordStoryNotice(T("The chat could not save the reviewed montage. No movie was attached.",
                        "La chat non ha potuto salvare il montaggio verificato. Nessun filmato allegato."),
                        error: true, persist: false);
                    return;
                }
                RecordStoryNotice(ex.Code switch
                {
                    "story_export_core_unavailable" => T("The reviewed local Core is no longer available. Start it explicitly and review the current storyboard before exporting.",
                        "Il Core locale verificato non è più disponibile. Avvialo esplicitamente e rivedi lo storyboard prima di esportare."),
                    "invalid_story_scene_order" => T("Choose two or more different scene numbers from the current storyboard, in the order you want in the film.",
                        "Scegli almeno due numeri di scena diversi dello storyboard attuale, nell’ordine in cui li vuoi nel film."),
                    "invalid_story_scene_range" => T("Choose two or more consecutive scenes from the current storyboard, in increasing order.",
                        "Scegli due o più scene consecutive dello storyboard corrente, in ordine crescente."),
                    "story_runtime_unavailable" => T("Set up the offline story encoder with /character story runtime in the main desktop chat.",
                        "Configura il codificatore offline con /character story runtime nella chat desktop principale."),
                    "story_check_selection_changed" => T("The selected scene or its clip changed. No report was attached.",
                        "La scena scelta o la sua clip è cambiata. Nessun report è stato allegato."),
                    "story_export_selection_changed" => T("The storyboard or its clips changed. No result was attached. Review the current storyboard before exporting again.",
                        "Lo storyboard o le sue clip sono cambiati. Non è stato allegato alcun risultato. Controlla lo storyboard corrente prima di esportare di nuovo."),
                    "story_export_narration_changed" => T("The narration selection changed. No result was attached. Review the current scene tracks before exporting again.",
                        "La selezione delle narrazioni è cambiata. Nessun risultato è stato allegato. Controlla le tracce attuali delle scene prima di esportare di nuovo."),
                    "story_check_core_unavailable" => T("The same running Core is not available. Start Core explicitly and check the existing clip again; it does not need to be rerendered.",
                        "Lo stesso Core in esecuzione non è disponibile. Avvia il Core esplicitamente e controlla di nuovo la clip esistente, senza rigenerarla."),
                    "missing_clip_receipt" when fadeJoins => T(
                        "Fade joins need the exact saved image-to-video clips with confirmed local Standard model routes. The storyboard is unchanged.",
                        "Le dissolvenze richiedono clip salvate da immagine a video con percorso del modello locale Standard confermato. Lo storyboard non è cambiato."),
                    "story_clip_too_short_for_fade" => T(
                        "A scene is too short for the fixed four-frame fades. No movie was saved.",
                        "Una scena è troppo breve per le dissolvenze fisse di quattro fotogrammi. Nessun video salvato."),
                    "missing_clip_receipt" when holdLastFrameForNarration => T(
                        "This mode requires the current Standard lane and current saved image-to-video clips with confirmed local Standard model routes. The storyboard is unchanged.",
                        "Questa modalità richiede la corsia Standard e clip attuali da immagine a video con percorso del modello locale Standard confermato. Lo storyboard non è cambiato."),
                    "missing_clip_receipt" => T("Core could not verify the exact scene clips. Generate the current clips again, then retry.",
                        "Core non ha verificato le clip esatte delle scene. Genera di nuovo le clip correnti e riprova."),
                    "gaming_active" when !assemble => T("End Gaming Mode before checking storyboard clips.",
                        "Termina la modalità Gaming prima di controllare le clip dello storyboard."),
                    "gaming_active" => T("End Gaming Mode before assembling the story.", "Esci dalla modalità Gaming prima di montare la storia."),
                    "encoder_termination_unconfirmed" => T("The local encoder has not confirmed that it stopped. Nothing was published, and new assemblies are paused.",
                        "Il codificatore locale non ha confermato l’arresto. Nessun filmato pubblicato; i nuovi montaggi restano sospesi."),
                    "unsupported_or_changed_clip" => T("One clip changed or exceeds the supported duration, resolution or format.",
                        "Una clip è cambiata o supera i limiti di durata, risoluzione o formato."),
                    "invalid_story_narration_omission" => T("Choose a scene with attached narration and keep at least one other narrated scene. Use the separate silent export if no narration should remain.",
                        "Scegli una scena con narrazione allegata e mantieni almeno un’altra scena narrata. Se non vuoi alcuna narrazione, usa l’esportazione senza audio."),
                    "invalid_story_narration" => T("Attach at least one current scene WAV. The selected narration must verify and fit the 4 MiB story limit.",
                        "Allega almeno un WAV a una scena corrente. La narrazione deve verificarsi e rientrare nel limite di 4 MiB per storia."),
                    "story_narration_longer_than_scene" when holdLastFrameForNarration => T(
                        "The scene would exceed 20 seconds even with a last-frame hold. No audio was cut and no movie was saved.",
                        "La scena supererebbe i 20 secondi anche tenendo l’ultimo fotogramma. Nessun audio tagliato e nessun video salvato."),
                    "story_narration_longer_than_scene" => T(
                        "A narration is longer than its clip. No audio was cut. For verified Standard image-to-video clips, try: Export the storyboard with narration, holding the last frame for longer lines.",
                        "Una narrazione è più lunga della clip. Nessun audio tagliato. Per clip verificate da immagine a video in Standard, prova: Esporta lo storyboard con narrazione, tenendo l’ultimo fotogramma per le battute più lunghe."),
                    "story_assembly_timeout" => T("The montage exceeded its time limit. No file was published.",
                        "Il montaggio ha superato il limite di tempo. Nessun file è stato pubblicato."),
                    _ => T("The montage could not be saved or verified. No movie was published.",
                        "Il montaggio non ha potuto essere salvato o verificato. Nessun filmato pubblicato.")
                }, error: true, persist: exportOrder is null);
            }
            catch (OperationCanceledException)
            {
                if (OwnsStoryVisit())
                    RecordStoryNotice(assemble ? T("Story assembly stopped. No movie was published.",
                        "Montaggio interrotto. Nessun filmato pubblicato.")
                        : T("Story clip check stopped. No report was created.", "Controllo delle clip interrotto. Nessun report creato."),
                        persist: exportOrder is null);
            }
            catch (Exception ex) when (ex is IOException or ArgumentException or NotSupportedException or UnauthorizedAccessException
                or System.Net.Http.HttpRequestException or LocalAiException)
            {
                if (OwnsStoryVisit())
                    RecordStoryNotice(assemble ? T("Local story assembly did not complete.", "Il montaggio locale non è stato completato.")
                        : T("The local check could not write a report.", "Il controllo locale non ha potuto scrivere il report."),
                        error: true, persist: exportOrder is null);
            }
            finally
            {
                gaming.StateChanged -= RetireReportForGaming;
                ConversationChanged -= RetireReport;
                if (ReferenceEquals(_cts, cts))
                {
                    _cts = null;
                    IsBusy = false;
                    Status = null;
                    RaiseState();
                }
            }
        }

        internal async Task ProvisionStoryRuntimeFromPickerAsync(Conversation owner, string selectedFilePath)
        {
            if (!ReferenceEquals(owner, Conversation) || IsBusy || _characterIntake) return;
            using var cts = new CancellationTokenSource();
            _cts = cts;
            IsBusy = true;
            Status = T("Verifying the offline story runtime…", "Verifica del runtime offline per le storie…");
            RaiseState();
            try
            {
                await PaRuXServerController.Current.EnsureRunningAsync(null, cts.Token);
                bool provisioned = await StoryMediaClient.ProvisionRuntimeAsync(selectedFilePath, cts.Token);
                if (ReferenceEquals(owner, Conversation))
                    RecordStoryNotice(provisioned
                        ? T("The offline story runtime is verified and available. Use /character story assemble when the clips are ready.",
                            "Il runtime offline per le storie è verificato e disponibile. Usa /character story assemble quando le clip sono pronte.")
                        : T("The existing offline runtime was verified. The file you selected was not checked.",
                            "Il runtime offline già presente è stato verificato. Il file selezionato non è stato controllato."));
            }
            catch (StoryMediaException ex)
            {
                if (ReferenceEquals(owner, Conversation))
                    RecordStoryNotice(ex.Code == "invalid_wheel"
                        ? T("Choose the exact offline package " + StoryMediaClient.RuntimePackageName + ". Core must verify it against the reviewed Story encoder pin.",
                            "Scegli il pacchetto offline esatto " + StoryMediaClient.RuntimePackageName + ". Core deve verificarlo con il riferimento verificato del codificatore Storia.")
                        : T("The offline runtime could not be provisioned. No existing runtime was overwritten.",
                            "Non è stato possibile preparare il runtime offline. Nessun runtime esistente è stato sovrascritto."), error: true);
            }
            catch (OperationCanceledException)
            {
                if (ReferenceEquals(owner, Conversation))
                    RecordStoryNotice(T("Offline runtime setup stopped.", "Configurazione del runtime offline interrotta."));
            }
            catch (Exception ex) when (ex is IOException or ArgumentException or NotSupportedException or UnauthorizedAccessException
                or System.Net.Http.HttpRequestException or LocalAiException)
            {
                if (ReferenceEquals(owner, Conversation))
                    RecordStoryNotice(T("The selected offline runtime package could not be read or verified.",
                        "Non è stato possibile leggere o verificare il pacchetto offline selezionato."), error: true);
            }
            finally
            {
                if (ReferenceEquals(_cts, cts)) _cts = null;
                IsBusy = false;
                Status = null;
                RaiseState();
            }
        }

        private string StoryboardMediaReviewNotice() => T(
            "Media status is from saved history. No files or receipts were verified.",
            "Lo stato dei media viene dalla cronologia salvata. Nessun file o ricevuta è stato verificato.");

        private string DescribeStoryboardScene(ChatCharacterReferencePolicy.Storyboard board, ChatCharacterReferencePolicy.Scene scene, int number)
        {
            var (still, clip) = ChatCharacterReferencePolicy.ReviewStoryboardSceneMedia(Conversation, board, scene, CharacterImageLimit);
            string imageStatus = still switch
            {
                ChatCharacterReferencePolicy.RecordedSceneMedia.Recorded => T("still recorded", "immagine registrata"),
                ChatCharacterReferencePolicy.RecordedSceneMedia.Unconfirmed => T("still unconfirmed", "immagine non confermata"),
                _ => T("no still recorded", "nessuna immagine registrata")
            };
            string clipStatus = clip switch
            {
                ChatCharacterReferencePolicy.RecordedSceneMedia.Recorded => T("clip recorded", "clip registrata"),
                ChatCharacterReferencePolicy.RecordedSceneMedia.Running => T("clip recorded as running", "clip registrata come in corso"),
                ChatCharacterReferencePolicy.RecordedSceneMedia.Failed => T("clip recorded as failed", "clip registrata come non riuscita"),
                ChatCharacterReferencePolicy.RecordedSceneMedia.Cancelled => T("clip recorded as cancelled", "clip registrata come annullata"),
                ChatCharacterReferencePolicy.RecordedSceneMedia.Unconfirmed => T("clip unconfirmed", "clip non confermata"),
                _ => T("no clip recorded", "nessuna clip registrata")
            };
            var narration = ChatCharacterReferencePolicy.ReviewStoryboardSceneNarration(Conversation, board, scene, number);
            string duration = narration.Seconds is { } seconds
                ? seconds < 0.001 ? "<0.001 s" : FormattableString.Invariant($"{seconds:0.###} s")
                : string.Empty;
            string narrationStatus = narration.Status switch
            {
                ChatCharacterReferencePolicy.RecordedSceneNarration.Recorded =>
                    T($"narration recorded, {duration}", $"narrazione registrata, {duration}"),
                ChatCharacterReferencePolicy.RecordedSceneNarration.Detached when narration.Seconds.HasValue =>
                    T($"narration detached; previous track recorded, {duration}", $"narrazione scollegata; traccia precedente registrata, {duration}"),
                ChatCharacterReferencePolicy.RecordedSceneNarration.Detached =>
                    T("narration detached", "narrazione scollegata"),
                ChatCharacterReferencePolicy.RecordedSceneNarration.Unconfirmed =>
                    T("narration unconfirmed", "narrazione non confermata"),
                _ => T("no narration recorded", "nessuna narrazione registrata")
            };
            return $"{number}. {scene.Title} ({imageStatus}, {clipStatus}, {narrationStatus})" +
                $"\n   {T("Still", "Immagine")}: {scene.Still}\n   {T("Motion", "Movimento")}: {scene.Motion}";
        }

        private static string StoryResumePendingNotice() => T(
            "This storyboard has a saved interrupted render. Resume the storyboard render or say Discard the saved storyboard render before making this change.",
            "Questo storyboard ha una generazione interrotta salvata. Riprendi la generazione dello storyboard oppure scrivi Scarta la generazione salvata dello storyboard prima di proseguire.");

        private static string StoryHelp() => StoryHelpBase() + "\n\n" + T(
            "Say Move storyboard scene 2 before scene 5 to move an existing scene by its anchor without changing the media. You can also use two exact, unique quoted scene titles.",
            "Scrivi Sposta la scena 2 dello storyboard prima della scena 5 oppure Sposta la scena 2 dello storyboard dopo la scena 5 per spostare una scena rispetto all’altra senza cambiare i media. Puoi usare anche due titoli esatti e univoci tra virgolette.")
            + "\n\n" + T(
            "Say Compare storyboard scene named “Arrival” with scene named “Departure” to compare two saved scenes without opening their media.",
            "Scrivi Confronta la scena dello storyboard intitolata «Arrivo» con la scena intitolata «Partenza» per confrontare due scene salvate senza aprire i media.")
            + "\n\n" + T(
            "Say Duplicate storyboard scene 2 before scene 4 to insert only the title and prompts before that scene. Say Rename storyboard scene named “The pier”: Moonlit pier to change only the title. Say Change the still prompt for storyboard scene named “The pier”: Moonlight on the water to change only the image description. Say Compare storyboard scenes 1 and 3 to see only differences in their saved text. Say Show storyboard progress for a saved overview by next step. Say Preview the clip for storyboard scene named “The pier” to open the recorded local clip.",
            "Scrivi Duplica la scena 2 dello storyboard prima della scena 4 per inserire solo il titolo e le descrizioni prima di quella scena. Scrivi Rinomina la scena dello storyboard intitolata «Il molo»: Molo al chiaro di luna per cambiare solo il titolo. Scrivi Cambia la descrizione dell’immagine della scena dello storyboard intitolata «Il molo»: Luna sull’acqua per modificare soltanto la descrizione dell’immagine. Scrivi Confronta le scene 1 e 3 dello storyboard per vedere solo le differenze del testo salvato. Scrivi Mostra l’avanzamento dello storyboard per vedere un riepilogo salvato per prossimo passaggio. Scrivi Mostra l’anteprima della clip della scena intitolata «Il molo» per aprire la clip locale registrata.") + "\n\n" + T(
            "If the last scene clip was interrupted before being attached, say Recover the clip for storyboard scene N in the same saved chat. This only uses a completed local MP4; it does not restart rendering.",
            "Se l’ultima clip si è interrotta prima di essere allegata, scrivi Recupera la clip della scena N dello storyboard nella stessa chat salvata. Usa solo un MP4 locale già completato; non riavvia la generazione.");

        private static string StoryHelpBase() => T(
            "After pinning your character, use /character story new <title>, /character story scene <title> | <still prompt> | <movement>, /character story show, /character story image N, and /character story video N. Use /character story render for up to three missing scenes, or say Render the next storyboard scene for just one. Say Render all storyboard scenes to finish the current board in one interactive run without assembling a movie. After an interruption or restart, say Resume the storyboard render in the same saved chat to continue only the previously selected scenes. Say Discard the saved storyboard render to clear only the saved selection. Say Check storyboard scene N to verify just one local clip and its Core receipt, or run /character story check to verify the ordered clips or /character story assemble to export a silent MP4. Use /character story narration N to attach a local WAV, or Narrate storyboard scene N: <text> for the offline voice. Add with voice if_sara before the colon to use that installed preset. Say Replace narration for storyboard scene N: <text> to keep the current track until its replacement is saved. Say Copy narration from storyboard scene 1 to scene 2 to reuse a verified track in a scene with no narration. Say Keep the first 1.5 seconds of narration for storyboard scene N to trim it without changing the old WAV or video. Say Keep narration from 0.5 to 2 seconds for storyboard scene N to retain only that interval. Say Silence narration from 0.5 to 2 seconds for storyboard scene N to mute only that interval without changing its duration. Say Reduce narration for storyboard scene N to 60% to lower the current local WAV without changing its duration. Say Restore narration for storyboard scene N to reattach the most recently detached verified WAV for the same scene revision. Use /character story assemble-narrated to export with the attached tracks, or say Export the storyboard with narration except scene 2 to omit only that track without detaching it. Use /character story edit N with the same three scene fields or /character story move N M to change its position, or /character story remove N to remove it without deleting files. Say Restore the last removed storyboard scene before the next scene edit to undo the removal. In normal Chat, say Start a character storyboard: <title> to create a board when none is active. Then use Add storyboard scene: <title> | <still prompt> | <movement>, or say “Move storyboard scene 2 to position 1, or Move storyboard scene 2 after scene 4.” Say Insert before storyboard scene 2: followed by the same three fields to add a scene at that position. Say Swap storyboard scenes 1 and 3 to exchange only those positions. Say Undo the last storyboard move before making another scene change. Use Edit storyboard scene 1: or Edit storyboard scene named “The pier”: followed by the same three fields to revise a scene. Say Change storyboard scene N motion: <prompt> or Change storyboard scene N still: <prompt> to replace one prompt. Say Copy motion from storyboard scene 1 to scene 2 to reuse only its movement, or Copy still prompt from storyboard scene 1 to scene 2 to reuse the image description without copying the image. Say Copy visual direction from storyboard scene 1 to scene 2 to copy both prompts in one edit without copying media. Say Compare the last storyboard prompt edit to review only what changed, or Undo the last storyboard prompt edit to restore the previous text as a new revision before another storyboard change. Say Show storyboard scene N to read just that scene, Show storyboard scenes 2 to 4 to review an exact range, Show storyboard scene named “The pier” to find one by title, or Show storyboard checklist to see the next steps without starting a render. Say Generate the image for storyboard scene 1, then Animate storyboard scene 1, or Export the storyboard without narration. Say Rename storyboard scene N: <title> to change only the scene title, or Duplicate storyboard scene N to copy its title and prompts without copying media. Say Rename the character storyboard: <title> to change its title without changing its scenes. Say Close the character storyboard to end the active board without deleting its files. Say Reopen the character storyboard to reopen it before starting another. For verified Standard image-to-video clips, say Export the storyboard with fade-to-black joins to make a separate silent montage.",
            "Dopo aver fissato il personaggio usa /character story new <titolo>, /character story scene <titolo> | <descrizione immagine> | <movimento>, /character story show, /character story image N e /character story video N. Usa /character story render per generare fino a tre scene mancanti, oppure scrivi Genera la prossima scena dello storyboard per farne una sola. Scrivi Genera tutte le scene dello storyboard per completare lo storyboard corrente in un unico lavoro, senza montaggio. Dopo un’interruzione o un riavvio, scrivi Riprendi la generazione dello storyboard nella stessa chat salvata per continuare solo le scene già selezionate. Scrivi Scarta la generazione salvata dello storyboard per eliminare solo la selezione salvata. Scrivi Controlla la scena N dello storyboard per verificare solo una clip locale e la ricevuta del Core, oppure usa /character story check per verificare le clip nell’ordine previsto o /character story assemble per esportare un MP4 senza audio. Usa /character story narration N per associare un WAV locale, oppure Narra la scena N dello storyboard: <testo> (oppure aggiungi con la voce if_sara prima dei due punti per usare quel preset installato) per usare la voce offline installata. Scrivi Sostituisci la narrazione della scena N dello storyboard: <testo> per conservare la traccia corrente fino al salvataggio della nuova. Scrivi Copia la narrazione dalla scena 1 alla scena 2 dello storyboard per riutilizzare una traccia verificata in una scena senza narrazione. Scrivi Mantieni i primi 1,5 secondi della narrazione della scena N dello storyboard per tagliarla senza modificare il WAV precedente o il video. Scrivi Mantieni la narrazione da 0,5 a 2 secondi della scena N dello storyboard per conservare solo quell’intervallo. Scrivi Silenzia la narrazione da 0,5 a 2 secondi della scena N dello storyboard per silenziare solo quell’intervallo senza cambiarne la durata. Scrivi Riduci la narrazione della scena N dello storyboard al 60% per abbassare il WAV locale senza modificarne la durata. Scrivi Ripristina la narrazione della scena N dello storyboard per associare di nuovo l’ultimo WAV verificato scollegato dalla stessa revisione. Usa /character story assemble-narrated per esportare con le tracce allegate, oppure scrivi Esporta lo storyboard con narrazione tranne la scena 2 per omettere solo quella traccia senza scollegarla. Usa /character story edit N con gli stessi tre campi o /character story move N M per spostare la scena, oppure /character story remove N per rimuoverla senza cancellare i file. Scrivi Ripristina l’ultima scena rimossa dallo storyboard prima della prossima modifica per annullare la rimozione. Nella chat normale, usa Inizia uno storyboard del personaggio: <titolo> per creare uno storyboard quando non ce n’è uno attivo. Poi usa Aggiungi una scena allo storyboard: <titolo> | <descrizione immagine> | <movimento>, oppure “Sposta la scena 2 dello storyboard in posizione 1.” Scrivi Inserisci prima della scena 2 dello storyboard: seguito dagli stessi tre campi per aggiungere una scena in quella posizione. Scrivi Scambia le scene 1 e 3 dello storyboard per scambiare solo quelle posizioni. Scrivi Annulla l’ultimo spostamento dello storyboard prima di un’altra modifica alle scene. Per modificare una scena, usa Modifica la scena 1 dello storyboard: o Modifica la scena dello storyboard intitolata «Il molo»: seguito dagli stessi tre campi. Scrivi Cambia movimento della scena N dello storyboard: <descrizione> o Cambia immagine della scena N dello storyboard: <descrizione> per sostituire una sola descrizione. Scrivi Copia il movimento dalla scena 1 alla scena 2 dello storyboard per riutilizzare solo il suo movimento, oppure Copia la descrizione dell’immagine dalla scena 1 alla scena 2 dello storyboard per copiare il testo senza copiare l’immagine. Scrivi Copia la regia visiva dalla scena 1 alla scena 2 dello storyboard per copiare entrambe le descrizioni senza copiare i media. Scrivi Confronta l’ultima modifica dei prompt dello storyboard per rivedere solo le differenze, oppure Annulla l’ultima modifica dei prompt dello storyboard per ripristinare il testo precedente come nuova revisione prima di un’altra modifica allo storyboard. Scrivi Mostra la scena N dello storyboard per leggere solo quella scena, Mostra le scene dalla 2 alla 4 dello storyboard per un intervallo esatto, Mostra la scena dello storyboard intitolata «Il molo» per trovarla per titolo, o Mostra la checklist dello storyboard per vedere i prossimi passaggi, senza avviare una generazione. Scrivi Genera l’immagine per la scena 1 dello storyboard, poi Anima la scena 1 dello storyboard, oppure Esporta lo storyboard senza narrazione. Scrivi Rinomina la scena N dello storyboard: <titolo> per cambiare solo il titolo della scena, oppure Duplica la scena N dello storyboard per copiarne il titolo e le descrizioni senza copiare i media. Scrivi Rinomina lo storyboard del personaggio: <titolo> per cambiare il titolo senza modificare le scene. Scrivi Chiudi lo storyboard del personaggio per terminare quello attivo senza cancellarne i file. Scrivi Riapri lo storyboard del personaggio prima di iniziarne un altro. Per le clip verificate da immagine a video in Standard, scrivi Esporta lo storyboard con dissolvenze al nero tra le scene per ottenere un video separato e muto.");

        private void SwapNamedCharacterStoryboardScenes(Conversation owner, long visit,
            ChatCharacterReferencePolicy.Storyboard? board, ChatCharacterReferencePolicy.StoryCommand command)
        {
            bool Current() => ReferenceEquals(Conversation, owner) && ConversationRevision == visit && !owner.IsIncognito
                && !IsBusy && !_characterIntake && _comicDiscussion is null && !GamingManager.Current.IsActive;
            if (!Current()) return;
            ChatMessage? marker = null, notice = null;
            lock (_persistGate)
            {
                if (!Current()) return;
                string? failure = null;
                if (board is null || ChatCharacterReferencePolicy.BindNamedStoryboardSwap(board, command) is not { } pair)
                    failure = T("Use two different exact scene titles. For repeated titles, use scene numbers. Nothing was changed.",
                        "Usa due titoli esatti e diversi. Per i titoli ripetuti, usa i numeri delle scene. Nessuna modifica effettuata.");
                else
                {
                    var checkpoint = HistoryStore.CaptureNamedStoryboardCheckpoint(owner.Id, readOnly: true);
                    var (pin, digest) = ChatCharacterReferencePolicy.ChooseEditSource(owner, null, CharacterImageLimit);
                    var resume = HistoryStore.ReadStoryRenderResume(owner, readOnly: true);
                    var (admission, swap) = ChatCharacterReferencePolicy.PrepareSceneSwap(owner, board, pair.First, pair.Second, pin, digest, resume);
                    if (!Current()) return;
                    if (admission == ChatCharacterReferencePolicy.StoryboardChangeAdmission.HasResume)
                        failure = StoryResumePendingNotice();
                    else if (checkpoint is null || swap is null || !HistoryStore.MatchesNamedStoryboardEditableHistory(owner, checkpoint)
                        || !ChatCharacterReferencePolicy.MatchesNamedSceneEditPredecessor(owner, checkpoint.Conversation, board))
                        failure = T("The idle saved storyboard could not be confirmed. Nothing was changed.",
                            "Non è stato possibile confermare lo storyboard inattivo salvato. Nessuna modifica effettuata.");
                    else
                    {
                        marker = new ChatMessage
                        {
                            Role = "user", MessageId = Guid.NewGuid().ToString("N"),
                            Content = FormattableString.Invariant($"Swap storyboard scenes {pair.First} and {pair.Second}"),
                            CharacterReferenceAction = ChatCharacterReferencePolicy.StoryMove, CharacterReferenceOwnerId = owner.Id,
                            CharacterStoryScopeId = board.ScopeId, CharacterStorySceneId = board.Scenes[pair.First - 1].Id,
                            CharacterStorySwap = swap
                        };
                        notice = MakeNotice(T("Scene positions swapped; existing media is unchanged. Say Undo the last storyboard move to reverse it.",
                            "Posizioni delle scene scambiate. I media non cambiano. Scrivi Annulla l’ultimo spostamento dello storyboard per annullare."), false);
                        owner.Messages.Add(marker);
                        owner.Messages.Add(notice);
                        bool saved = false;
                        try { saved = Current() && HistoryStore.SaveNamedStoryboardSwap(owner, checkpoint, board, swap, marker.MessageId!); }
                        finally
                        {
                            if (!saved)
                            {
                                owner.Messages.Remove(notice);
                                owner.Messages.Remove(marker);
                                marker = notice = null;
                            }
                        }
                        if (!saved)
                            failure = T("The scene positions could not be saved. Nothing was changed.",
                                "Impossibile salvare le posizioni delle scene. Nessuna modifica effettuata.");
                    }
                }
                if (failure is not null)
                {
                    if (!Current()) return;
                    notice = MakeNotice(failure, true);
                    owner.Messages.Add(notice);
                }
            }
            if (!Current() || notice is null) return;
            if (marker is not null) PublishWholeSceneEditRow(new(owner, owner.Id, visit, marker, null));
            if (Current()) PublishWholeSceneEditRow(new(owner, owner.Id, visit, notice, marker));

            ChatMessage MakeNotice(string text, bool error) => new()
            {
                Role = "assistant", Content = text, IsError = error,
                CharacterReferenceOwnerId = owner.Id, CharacterReferenceAction = ChatCharacterReferencePolicy.StorySummary
            };
        }

        private void ReviewSavedStoryboardScenePair(Conversation owner, long visit,
            ChatCharacterReferencePolicy.Storyboard? board, ChatCharacterReferencePolicy.StoryCommand command)
        {
            bool OwnsVisit() => !owner.IsIncognito && ReferenceEquals(owner, Conversation) && visit == ConversationRevision;
            if (!OwnsVisit()) return;
            bool named = command.Operation == ChatCharacterReferencePolicy.CompareNamedStoryboardScenes;
            (int First, int Second)? selection = named
                ? (board is null ? null : ChatCharacterReferencePolicy.BindNamedStoryboardScenePair(board, command))
                : (command.Number, command.Destination);
            if (selection is not { } pair)
            {
                RecordStoryNotice(T("Choose two distinct scenes by their exact, unique titles, or use their scene numbers. No comparison was shown.",
                    "Scegli due scene distinte con titoli esatti e univoci, oppure usa i numeri delle scene. Nessun confronto mostrato."),
                    error: true, persist: false);
                return;
            }
            var (first, second) = pair;
            var checkpoint = board is null ? null : HistoryStore.CaptureNamedStoryboardCheckpoint(owner.Id, readOnly: true);
            if (!OwnsVisit()) return;
            var comparison = board is null || checkpoint is null || !HistoryStore.MatchesNamedStoryboardEditableHistory(owner, checkpoint)
                ? null : ChatCharacterReferencePolicy.CompareSavedScenePair(owner, checkpoint.Conversation, board, first, second);
            if (checkpoint is null || comparison is null)
            {
                RecordStoryNotice(T("Choose two distinct scenes on the exact saved storyboard. No comparison was shown.",
                    "Scegli due scene distinte sullo storyboard salvato. Nessun confronto mostrato."), error: true, persist: false);
                return;
            }
            var lines = new List<string>
            {
                T($"Saved scenes {comparison.First} and {comparison.Second}: {comparison.FirstTitle} / {comparison.SecondTitle}",
                    $"Scene salvate {comparison.First} e {comparison.Second}: {comparison.FirstTitle} / {comparison.SecondTitle}"),
                T("Saved text only. No media was opened or changed.", "Solo testo salvato. Nessun file multimediale aperto o modificato.")
            };
            foreach (var difference in comparison.Changes)
            {
                string label = difference.Field switch
                {
                    ChatCharacterReferencePolicy.StoryPromptField.Title => T("Scene title", "Titolo della scena"),
                    ChatCharacterReferencePolicy.StoryPromptField.Still => T("Image description", "Descrizione dell’immagine"),
                    _ => T("Motion description", "Descrizione del movimento")
                };
                lines.Add(label + "\n" + T($"Scene {first}: ", $"Scena {first}: ") + difference.Before
                    + "\n" + T($"Scene {second}: ", $"Scena {second}: ") + difference.After);
            }
            if (comparison.Changes.Count == 0)
                lines.Add(T("The saved scene text is identical.", "Il testo delle scene salvate è identico."));
            if (!OwnsVisit() || HistoryStore.CaptureNamedStoryboardCheckpoint(owner.Id, readOnly: true)?.Identity != checkpoint.Identity
                || !OwnsVisit() || !HistoryStore.MatchesNamedStoryboardEditableHistory(owner, checkpoint))
                return;
            RecordStoryNotice(string.Join("\n\n", lines), persist: false);
        }

        private void DiscardReviewedFocusedStoryboardRender(Conversation owner, long visit,
            ChatCharacterReferencePolicy.Storyboard? board, int number)
        {
            bool OwnsVisit() => ReferenceEquals(owner, Conversation) && visit == ConversationRevision
                && !owner.IsIncognito && !IsBusy && !_characterIntake && !GamingManager.Current.IsActive
                && !ChatCharacterReferencePolicy.HasActiveStoryJobs(owner);
            bool removed;
            lock (_persistGate)
            {
                if (!OwnsVisit()) return;
                var observed = board is null ? null : HistoryStore.ReadStoryRenderResume(owner, readOnly: true);
                removed = observed is not null && OwnsVisit()
                    && HistoryStore.ClearReviewedFocusedStoryRender(owner, board!, number, CharacterImageLimit, observed, OwnsVisit);
            }
            if (!OwnsVisit()) return;
            RecordStoryNotice(removed
                ? T($"Cleared the saved render selection for scene {number} only. The storyboard and media were kept.",
                    $"Rimossa solo la selezione di generazione salvata per la scena {number}. Lo storyboard e i media sono rimasti invariati.")
                : T("No selection was cleared. An exact saved render for only that scene could not be confirmed.",
                    "Nessuna selezione rimossa. Non è stato possibile confermare una generazione salvata per quella sola scena."),
                error: !removed, persist: false);
        }

        private void RecordStoryNotice(string text, bool error = false, bool persist = true)
        {
            AddCharacterMessage("assistant", ChatCharacterReferencePolicy.StorySummary, text, error: error);
            if (persist) Persist();
        }

            private async Task SendCharacterReferenceSetTurnAsync(Conversation owner, string action, string prompt, IReadOnlyList<ChatAttachment>? input)
        {
            if (action == ChatCharacterReferencePolicy.PinSet)
            {
                await PinAttachedCharacterSetAsync(owner, prompt, input);
                return;
            }

            long revision = ConversationRevision;
            string ownerId = owner.Id;
            if (owner.IsIncognito || !ReferenceEquals(owner, Conversation) || IsBusy || GamingManager.Current.IsActive) return;
            ChatMessage? marker = ChatCharacterReferencePolicy.CurrentReferenceSet(owner);
            if (input is { Count: > 0 } || marker is null)
            {
                RecordCharacterNotice(T("Choose a saved reference without attachments and before starting a storyboard.",
                    "Scegli un riferimento già salvato, senza allegati e prima di avviare uno storyboard."), error: true);
                return;
            }
            var (source, expectedDigest, index) = ChatCharacterReferencePolicy.SelectStoredReference(marker, prompt, CharacterImageLimit);
            if (source is not null && index == marker.CharacterReferenceIndex)
            {
                // Appending an equivalent pin event would sever the previous
                // storyboard's reopening history even though nothing changed.
                ReportUnchanged(T($"Reference {index} is already active. The image file was not checked.",
                    $"Il riferimento {index} è già attivo. Il file immagine non è stato controllato."), false,
                    () => marker.CharacterReferenceIndex == index
                        && string.Equals(marker.CharacterReferenceDigest, expectedDigest, StringComparison.OrdinalIgnoreCase));
                return;
            }
            if (!ChatCharacterReferencePolicy.MaySwitchReferenceSet(owner, marker))
            {
                ReportUnchanged(T("This storyboard keeps its character reference, even while closed. Use another chat to start with a different reference.",
                    "Questo storyboard conserva il proprio riferimento, anche quando è chiuso. Usa un’altra chat per iniziare con un riferimento diverso."), true,
                    () => !ChatCharacterReferencePolicy.MaySwitchReferenceSet(owner, marker));
                return;
            }

            if (source is null || !await TrySaveStoredCharacterReferenceSwitchAsync(owner, marker, index, revision))
            {
                ReportUnchanged(T("The reference could not be verified or saved. The active reference did not change.",
                    "Non è stato possibile verificare o salvare il riferimento. Il riferimento attivo non è cambiato."), true,
                    () => ChatCharacterReferencePolicy.MaySwitchReferenceSet(owner, marker));
            }

            void ReportUnchanged(string text, bool error, Func<bool> stillApplies)
            {
                var message = new ChatMessage
                {
                    Role = "assistant", Content = text, IsError = error,
                    CharacterReferenceAction = ChatCharacterReferencePolicy.Notice, CharacterReferenceOwnerId = ownerId
                };
                lock (_persistGate)
                {
                    if (!ReferenceEquals(owner, Conversation) || revision != ConversationRevision || owner.Id != ownerId
                        || owner.IsIncognito || IsBusy || GamingManager.Current.IsActive
                        || !ReferenceEquals(ChatCharacterReferencePolicy.CurrentReferenceSet(owner), marker)
                        || !stillApplies())
                        return;
                    owner.Messages.Add(message);
                }
                // A local reply only: do not persist a fresh pin or sync for a refusal/no-op.
                PublishWholeSceneEditRow(new(owner, ownerId, revision, message, null));
            }
        }

        private void ReviewCharacterReferences(bool incompatibleInput)
        {
            if (Conversation.IsIncognito || incompatibleInput)
            {
                RecordCharacterNotice(T("Review references in their saved chat without attachments or a one-time skill.",
                    "Rivedi i riferimenti nella loro chat salvata, senza allegati o skill per questo invio."), error: true);
                return;
            }

            var review = ChatCharacterReferencePolicy.ReadReferenceReview(Conversation, CharacterImageLimit);
            if (!review.HasPin || review.Rows.Count == 0)
            {
                RecordCharacterNotice(!review.HasPin
                    ? T("This chat has no pinned character reference.", "In questa chat non c’è un riferimento fissato per il personaggio.")
                    : T("The saved character reference could not be confirmed. No reference was changed.",
                        "Non è stato possibile confermare il riferimento salvato. Nessun riferimento è cambiato."), error: true);
                return;
            }

            var lines = new List<string>
            {
                T("Character references in this chat (saved selection; image files not checked).",
                    "Riferimenti del personaggio in questa chat (selezione salvata; file immagine non controllati).")
            };
            foreach (var row in review.Rows)
            {
                string name = row.DisplayName is string display ? "`" + display + "`"
                    : T("Image without a display name", "Immagine senza nome visualizzabile");
                lines.Add(FormattableString.Invariant($"{row.Number}. {name}")
                    + (row.Active ? T(" (active)", " (attivo)") : string.Empty));
            }
            lines.Add(T("Say Preview pinned character reference 1 (or another listed number) to see that saved image without switching.",
                "Scrivi Mostra l’anteprima del riferimento fissato 1 del personaggio (o un altro numero della lista) per vedere l’immagine salvata senza cambiare selezione."));
            if (review.Rows.Count > 1)
                lines.Add(T("Say Animate the pinned character reference 2: followed by the movement to use that image once without switching the active reference.",
                    "Scrivi Anima il riferimento fissato del personaggio 2: seguito dal movimento per usare quell’immagine una volta senza cambiare il riferimento attivo."));
            lines.Add(T("Use Check reference files on the current pin to verify the local files without switching.",
                "Usa Controlla i file dei riferimenti sul riferimento fissato corrente per verificare i file locali senza cambiarlo."));
            RecordCharacterNotice(string.Join("\n", lines));
        }

        private void RecordCharacterNotice(string text, bool error = false)
        {
            AddCharacterMessage("assistant", ChatCharacterReferencePolicy.Notice, text, error: error);
            Persist();
        }

        private ChatMessage AddCharacterMessage(string role, string action, string text, ChatAttachment? image = null, string? digest = null, bool error = false, string? storySceneId = null, string? storyScopeId = null, string? storyRemovalId = null, string? storyMoveId = null, string? storyStillParentRevisionId = null, StoryStillReuseReceipt? storyStillReuse = null, StorySceneSwapReceipt? storySwap = null, string? storyLifecycleParentId = null, StorySceneInsertionReceipt? storyInsertion = null, string? storyPromptEditId = null, int? referenceNumber = null,
            string? referenceSetSha256 = null)
        {
            var message = new ChatMessage
            {
                Role = role, Content = text, IsError = error,
                Route = action == ChatCharacterReferencePolicy.Edit ? RouterService.Label(RouteKind.ImageEdit)
                    : action == ChatCharacterReferencePolicy.Video ? RouterService.Label(RouteKind.Video) : null,
                CharacterReferenceAction = action, CharacterReferenceOwnerId = Conversation.Id, CharacterReferenceDigest = digest,
                CharacterReferenceIndex = referenceNumber, CharacterReferenceSetSha256 = referenceSetSha256,
                CharacterStorySceneId = storySceneId,
                CharacterStoryScopeId = storyScopeId,
                CharacterStoryRemovalId = storyRemovalId,
                CharacterStoryMoveId = storyMoveId,
                CharacterStoryLifecycleParentId = storyLifecycleParentId,
                CharacterStorySwap = storySwap,
                CharacterStoryInsertion = storyInsertion,
                CharacterStoryPromptEditId = storyPromptEditId,
                CharacterStoryStillParentRevisionId = storyStillParentRevisionId,
                CharacterStoryStillReuseReceipt = storyStillReuse
            };
            if (action is ChatCharacterReferencePolicy.StoryStart or ChatCharacterReferencePolicy.StoryClose or ChatCharacterReferencePolicy.StoryReopen or ChatCharacterReferencePolicy.StoryRename or ChatCharacterReferencePolicy.StoryScene or ChatCharacterReferencePolicy.StoryInsert
                or ChatCharacterReferencePolicy.StoryEdit or ChatCharacterReferencePolicy.StoryRemove
                or ChatCharacterReferencePolicy.StoryRestore or ChatCharacterReferencePolicy.StoryMove
                or ChatCharacterReferencePolicy.StoryUndoMove or ChatCharacterReferencePolicy.StoryUndoPromptEdit)
                ConversationBranching.EnsureMessageId(message);
            if (action is (ChatCharacterReferencePolicy.Video or ChatCharacterReferencePolicy.Edit)
                && storyLifecycleParentId is not null)
                ConversationBranching.EnsureMessageId(message);
            if (image != null) message.Attachments.Add(image);
            Conversation.Messages.Add(message);
            MessageAdded?.Invoke(message);
            return message;
        }

        /// <summary>
        /// Edit-and-resend for the owner's own message (ChatGPT, Open WebUI and Jan do the same): the message and everything
        /// after it are dropped, then the edited text is sent as a new turn with the same attachments. Like Regenerate, the
        /// earlier path is retained by the conversation-branch history, so nothing is lost.
        /// </summary>
        public Task ResendEditedUserMessageAsync(ChatMessage? target, string editedText)
        {
            if (IsBusy || _characterIntake || target == null || target.Role != "user") return Task.CompletedTask;
            // A targeted STL instruction is not an ordinary draft; re-select the exact source to change it.
            if (target.PrintableRevisionTargetId != null || ChatCharacterReferencePolicy.IsPinnedImageEditRequest(target))
                return Task.CompletedTask;
            string text = (editedText ?? string.Empty).Trim();
            if (text.Length == 0) return Task.CompletedTask;
            List<ChatMessage> msgs = Conversation.Messages;
            int index = msgs.IndexOf(target);
            if (index < 0) return Task.CompletedTask;
            if (ChatCharacterReferencePolicy.IsLocalTurn(target)
                && (target.CharacterReferenceAction != ChatCharacterReferencePolicy.Edit
                    || ChatCharacterReferencePolicy.IsStoryTurn(target)
                    || !ChatCharacterReferencePolicy.IsOwnedBy(Conversation, target)
                    || !ChatCharacterReferencePolicy.IsDigest(target.CharacterReferenceDigest)
                    || ChatCharacterReferencePolicy.SingleImage(target.Attachments, CharacterImageLimit) == null))
                return Task.CompletedTask;
            var attachments = target.Attachments is { Count: > 0 } ? target.Attachments.ToList() : null;
            msgs.RemoveRange(index, msgs.Count - index);
            Action? changed = ConversationChanged;
            if (changed != null) changed();
            return target.CharacterReferenceAction == ChatCharacterReferencePolicy.Edit
                ? SendCharacterTurnAsync(ChatCharacterReferencePolicy.Edit, text, attachments, target.CharacterReferenceDigest)
                : SendAsync(text, attachments);
        }

        public Task RegenerateAsync(ChatMessage? targetAssistant = null)
        {
            if (IsBusy || _characterIntake) return Task.CompletedTask;

            List<ChatMessage> msgs = Conversation.Messages;
            if (msgs.Count == 0) return Task.CompletedTask;

            if (targetAssistant?.PrintableRecipeOwnerId != null
                && !ChatPrintableRevisionPolicy.IsSelectable(Conversation, targetAssistant))
                return Task.CompletedTask;

            int lastAssistant = targetAssistant == null ? -1 : msgs.IndexOf(targetAssistant);
            if (lastAssistant >= 0 && msgs[lastAssistant].Role != "assistant") lastAssistant = -1;
            for (int i = msgs.Count - 1; lastAssistant < 0 && i >= 0; i--)
            {
                if (msgs[i].Role == "assistant") { lastAssistant = i; break; }
            }
            if (lastAssistant < 0 || ChatCharacterReferencePolicy.HasPinnedImageEditBinding(Conversation, msgs[lastAssistant]))
                return Task.CompletedTask;
            if (ChatCharacterReferencePolicy.IsLocalTurn(msgs[lastAssistant])
                && (msgs[lastAssistant].CharacterReferenceAction != ChatCharacterReferencePolicy.Render
                    || ChatCharacterReferencePolicy.IsStoryTurn(msgs[lastAssistant])
                    || !ChatCharacterReferencePolicy.IsOwnedBy(Conversation, msgs[lastAssistant])))
                return Task.CompletedTask;
            ChatMessage? priorUser = msgs.Take(lastAssistant).LastOrDefault(m => m.Role == "user");
            if (priorUser != null && ChatCharacterReferencePolicy.IsLocalTurn(priorUser)
                && (ChatCharacterReferencePolicy.IsPinnedImageEditRequest(priorUser)
                    || priorUser.CharacterReferenceAction != ChatCharacterReferencePolicy.Edit
                    || ChatCharacterReferencePolicy.IsStoryTurn(priorUser)
                    || !ChatCharacterReferencePolicy.IsOwnedBy(Conversation, priorUser)
                    || !ChatCharacterReferencePolicy.IsDigest(priorUser.CharacterReferenceDigest)
                    || ChatCharacterReferencePolicy.SingleImage(priorUser.Attachments, CharacterImageLimit) == null))
                return Task.CompletedTask;

            bool printableRevision = priorUser?.PrintableRevisionTargetId != null;
            if (printableRevision && ChatPrintableRevisionPolicy.Resolve(Conversation, priorUser!) == null)
                return Task.CompletedTask;

            msgs.RemoveRange(lastAssistant, msgs.Count - lastAssistant);

            ChatMessage? lastUser = msgs.LastOrDefault(m => m.Role == "user");
            RouteKind route = printableRevision ? RouteKind.PrintableModel
                : lastUser?.CharacterReferenceAction == ChatCharacterReferencePolicy.Edit
                ? RouteKind.ImageEdit
                : lastUser != null
                ? (lastUser.Attachments != null && lastUser.Attachments.Count > 0
                    ? RouterService.ClassifyWithAttachment(lastUser.Content)
                    : RouterService.Classify(lastUser.Content))
                : RouteKind.ChatNormal;
            LastRoute = route;

            Action? changed = ConversationChanged;
            if (changed != null) changed();

            return RunTurnAsync(route, oneShotSkillId: null, forcedModelRoute: null);
        }

        /// <summary>
        /// Loads a vision-capable local profile and waits until it is actually serving. Required by
        /// every route that sends an image to the model - the Vision route, and Computer Use, whose
        /// agent loop sends a screenshot on every single step.
        ///
        /// Computer Use previously skipped this. Verified live: with the small Qwen3.5-4B fallback
        /// loaded (hasVisionSupport=false), the agent sent screenshots to a model that could not see
        /// them and failed at step 1 with "the model's response wasn't a recognizable action" - the
        /// model was being asked to pick a screen coordinate from an image it never received.
        /// </summary>
        private async Task EnsureVisionProfileReadyAsync(CancellationToken ct)
        {
            Status = T("Loading the local vision profile…", "Caricamento del profilo di visione locale…");
            RaiseState();
            string profile = SettingsStore.Current.Data.DefaultProfile;
            if (profile == "AUTO" && File.Exists(AppPaths.TextProfileFile))
                profile = File.ReadAllText(AppPaths.TextProfileFile).Trim().ToUpperInvariant();
            string action = profile == "UNCENSORED" ? "Uncensored" : "Standard";
            Task<LocalAiController.ActionResult> switchTask = LocalAiController.Current
                .RunActionAsync(action, ct);
            DateTime visionDeadline = DateTime.UtcNow.AddMinutes(5);
            bool visionReady = false;
            while (DateTime.UtcNow < visionDeadline)
            {
                ct.ThrowIfCancellationRequested();
                string active = File.Exists(AppPaths.ActiveProfileFile)
                    ? File.ReadAllText(AppPaths.ActiveProfileFile) : string.Empty;
                if (!active.Contains("media assistant", StringComparison.OrdinalIgnoreCase)
                    && await LocalAiController.Current.IsHealthyAsync(ct).ConfigureAwait(false))
                {
                    visionReady = true;
                    break;
                }
                if (switchTask.IsCompleted)
                {
                    LocalAiController.ActionResult switched = await switchTask.ConfigureAwait(false);
                    if (!switched.Success)
                        throw new LocalAiException(string.IsNullOrWhiteSpace(switched.Message)
                            ? "The local vision profile could not be loaded." : switched.Message.Trim());
                }
                await Task.Delay(500, ct).ConfigureAwait(false);
            }
            if (!visionReady) throw new LocalAiException("The local vision profile timed out while loading.");

            await EnsureLoadedModelCanSeeImagesAsync(ct).ConfigureAwait(false);
            Status = null;
            RaiseState();
        }

        /// <summary>
        /// Fails honestly when the model that is actually serving cannot accept an image.
        ///
        /// The profile being "ready" is not the same as it being vision-capable: on a machine with
        /// no heavy GPU the runtime deliberately loads the small text-only fallback instead of the
        /// configured 27B+projector profile. Before 2026-09-02 nothing could see that - the roles
        /// endpoint reported the CONFIGURED model, so a capability check read "vision available"
        /// while a text-only model was serving, and the request failed further downstream with a
        /// misleading error ("the model's response wasn't a recognizable action" for Computer Use,
        /// which is a parse failure, not the real cause). The runtime now reports the projector it
        /// really attached, so the precondition can be enforced where it belongs.
        ///
        /// A status call that itself fails is deliberately non-fatal: inability to observe the
        /// runtime is not evidence that it lacks vision, and turning it into a hard stop would
        /// block a working machine over a transient local API error.
        /// </summary>
        private static async Task EnsureLoadedModelCanSeeImagesAsync(CancellationToken ct)
        {
            PaRuX.Contracts.RuntimeManagerStatus status;
            try { status = await ModelRolesClient.Current.GetRuntimeStatusAsync(ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { throw; }
            catch { return; }

            if (status == null || status.ActiveHasVisionSupport) return;
            throw new LocalAiException(
                "The model currently loaded ("
                + (string.IsNullOrWhiteSpace(status.ActiveProfile) ? "unknown profile" : status.ActiveProfile)
                + ") is text-only and cannot read images"
                + (status.GpuDetected
                    ? "."
                    : ", because no GPU with at least 12GB VRAM was detected and PaRuX fell back to the small local model.")
                + " Connect a supported GPU, or assign a vision-capable model to this role, and try again.");
        }

        /// <summary>
        /// LM Studio-style "edit and continue": <paramref name="editedContent"/> replaces
        /// <paramref name="targetAssistant"/>'s text, and the model resumes generating from exactly
        /// that edited prefix instead of PaRuX discarding it and re-rolling the whole reply. Lets a
        /// user nudge one wrong line of an otherwise good answer and steer the rest, rather than
        /// losing everything that was already right.
        ///
        /// Anything the user sent after this reply is dropped, same as RegenerateAsync: continuing
        /// an edited mid-thread reply while later turns still reference the old text would leave the
        /// conversation internally inconsistent.
        /// </summary>
        public Task ContinueAsync(ChatMessage targetAssistant, string editedContent)
        {
            if (IsBusy || targetAssistant == null || targetAssistant.Role != "assistant"
                || ChatCharacterReferencePolicy.IsComicTurn(targetAssistant))
                return Task.CompletedTask;

            List<ChatMessage> msgs = Conversation.Messages;
            int index = msgs.IndexOf(targetAssistant);
            if (index < 0) return Task.CompletedTask;

            targetAssistant.Content = editedContent ?? string.Empty;
            if (targetAssistant.Content.Length == 0) return Task.CompletedTask;
            targetAssistant.IsError = false;
            targetAssistant.TextGenerationId = Guid.NewGuid().ToString("N");
            targetAssistant.TextInterruption = null;
            targetAssistant.Usage = null;

            if (index < msgs.Count - 1) msgs.RemoveRange(index + 1, msgs.Count - index - 1);

            ChatMessage? lastUser = msgs.Take(index + 1).LastOrDefault(m => m.Role == "user");
            RouteKind route = lastUser != null
                ? (lastUser.Attachments != null && lastUser.Attachments.Count > 0
                    ? RouterService.ClassifyWithAttachment(lastUser.Content)
                    : RouterService.Classify(lastUser.Content))
                : RouteKind.ChatNormal;
            LastRoute = route;

            Action? changed = ConversationChanged;
            if (changed != null) changed();

            return RunContinueTurnAsync(targetAssistant, index, route);
        }

        private async Task RunContinueTurnAsync(ChatMessage targetAssistant, int index, RouteKind route)
        {
            Conversation turnConversation = Conversation;
            targetAssistant.IsStreaming = true;
            Action<ChatMessage>? upd0 = MessageUpdated;
            if (upd0 != null) upd0(targetAssistant);

            var cts = new CancellationTokenSource();
            _cts = cts;
            IsBusy = true;
            var checkpoint = new TextCheckpoint(this, turnConversation, targetAssistant);
            RaiseState();

            try
            {
                var progress = new Progress<string?>(s => { Status = s; RaiseState(); });
                await PaRuXServerController.Current.EnsureRunningAsync(progress, cts.Token).ConfigureAwait(false);
                Status = null;
                RaiseState();

                cts.Token.ThrowIfCancellationRequested();
                if (!ReferenceEquals(turnConversation, Conversation)) throw new OperationCanceledException();
                List<ChatMessage> historyThroughTarget = turnConversation.Messages.Take(index + 1).ToList();
                await ChatClient.Current.ContinueAsync(
                    historyThroughTarget,
                    RouterService.SystemPrompt(route, incognito: turnConversation.IsIncognito) ?? string.Empty,
                    fragment =>
                    {
                        targetAssistant.AppendContent(fragment);
                        checkpoint.OnFragment();
                        Action<ChatMessage>? upd = MessageUpdated;
                        if (upd != null) upd(targetAssistant);
                    },
                    cts.Token, turnConversation.IsIncognito ? null : turnConversation.Id,
                    incognito: turnConversation.IsIncognito).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                targetAssistant.TextInterruption = "cancelled";
            }
            catch (LocalAiException ex)
            {
                if (!turnConversation.IsIncognito) Log.Write("Continue turn refused: " + ex.Message);
                targetAssistant.TextInterruption = "failed";
            }
            catch (Exception ex)
            {
                if (!turnConversation.IsIncognito) Log.Write("Continue turn failed: " + ex);
                targetAssistant.TextInterruption = "failed";
            }
            finally
            {
                targetAssistant.IsStreaming = false;
                IsBusy = false;
                Status = null;
                _cts = null;
                try { cts.Dispose(); } catch { }

                Action<ChatMessage>? upd = MessageUpdated;
                if (upd != null) upd(targetAssistant);
                if (ReferenceEquals(turnConversation, Conversation))
                    PersistConversation(turnConversation, localCheckpoint: false);
                RaiseState();
            }
        }

        /// <summary>
        /// Ask-mode Computer Use approval. The action card is an authorization request, not a
        /// suggestion: clicking it grants exactly this launch/task once. The persistent Full
        /// Computer Use setting is the explicit "pre-authorize all" mode and bypasses this card.
        /// </summary>
        /// <param name="plan">Null for a multi-step Computer Use goal; non-null only for the
        /// simple "open this app" case, which is the distinction the message body turns on.</param>
        private void AddComputerUseApproval(ComputerActionPlan? plan, string? goal)
        {
            string? launchTarget = plan?.Name;
            bool simpleLaunch = launchTarget != null;
            var approval = new ChatMessage
            {
                Role = "assistant",
                Content = simpleLaunch
                    ? T("PaRuX wants permission to open **", "PaRuX richiede l'autorizzazione per aprire **") + launchTarget + T("** on this PC. Nothing will run until you approve this request. ", "** su questo PC. Non verrà eseguito nulla senza la tua autorizzazione. ")
                      + T("Select **Allow once** below, or enable **Full Computer Use** in Settings to pre-authorize future Computer Use requests.", "Seleziona **Consenti una volta** di seguito o abilita **Uso completo del computer** nelle Impostazioni per pre-autorizzare le future richieste.")
                    : T("PaRuX wants permission to control this PC's screen, mouse, and keyboard for this task. ", "PaRuX richiede l'autorizzazione per controllare lo schermo, il mouse e la tastiera del PC per questa attività. ")
                      + T("Approval applies only to this goal, is capped at ", "L'autorizzazione vale solo per questo obiettivo, per un massimo di ") + ComputerUseAgentService.MaxSteps + T(" steps, and can be stopped at any time. ", " passaggi, e può essere interrotta in qualsiasi momento. ")
                      + T("Select **Allow once** below, or enable **Full Computer Use** in Settings to pre-authorize future Computer Use requests.", "Seleziona **Consenti una volta** di seguito o abilita **Uso completo del computer** nelle Impostazioni per pre-autorizzare le future richieste."),
                ActionKind = simpleLaunch ? "computer-launch" : "computer-agent",
                ActionLabel = simpleLaunch ? T("Allow once · Open ", "Consenti una volta · Apri ") + launchTarget : T("Allow once · Start Computer Use", "Consenti una volta · Avvia Computer Use"),
                ActionPayload = plan != null ? ComputerUseService.SerializePlan(plan) : goal
            };
            Conversation.Messages.Add(approval);
            MessageAdded?.Invoke(approval);
            Persist();
        }

        private async Task RunPreauthorizedComputerLaunchAsync(ComputerActionPlan plan)
        {
            var reply = new ChatMessage
            {
                Role = "assistant",
                Content = T("Opening **", "Apertura di **") + plan.Name + "**…",
                IsStreaming = true
            };
            Conversation owner = Conversation;
            ConversationBranching.EnsureMessageId(reply);
            owner.Messages.Add(reply);
            MessageAdded?.Invoke(reply);

            var cts = new CancellationTokenSource();
            _cts = cts;
            IsBusy = true;
            Status = T("Computer Use · opening ", "Computer Use · apertura di ") + plan.Name + "…";
            RaiseState();

            try
            {
                ComputerActionResult result = await ComputerUseService.ExecuteAsync(
                    ComputerUseService.SerializePlan(plan), cts.Token).ConfigureAwait(false);
                reply.Content = result.Message;
                reply.IsError = !result.Success;
                if (result.ShellCallAttempted && ReferenceEquals(owner, Conversation))
                    reply.LocalComputerUseReceipt = ChatComputerUseReceipt.CaptureDirectLaunch(owner, reply,
                        result.ShellReturnedProcessHandle);
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested)
            {
                reply.Content = T("Local launch stopped. An already opened app is not closed automatically.",
                    "Avvio locale interrotto. Un'app già aperta non viene chiusa automaticamente.");
            }
            catch (Exception ex)
            {
                Log.Write("Pre-authorized Computer Use launch failed: " + ex);
                reply.Content = T("Couldn't open ", "Impossibile aprire ") + plan.Name + ": " + ex.Message;
                reply.IsError = true;
            }
            finally
            {
                reply.IsStreaming = false;
                IsBusy = false;
                Status = null;
                _cts = null;
                try { cts.Dispose(); } catch { }
                MessageUpdated?.Invoke(reply);
                RaiseState();
                if (ReferenceEquals(owner, Conversation))
                {
                    PersistConversation(owner, localCheckpoint: false);
                    HistoryStore.TrySaveLocalComputerUseReceipt(owner, reply);
                }
            }
        }

        private async Task RunPreauthorizedComputerAgentAsync(string? goal, bool taskConsent = false, string? originalUserGoal = null)
        {
            var reply = new ChatMessage
            {
                Role = "assistant",
                Content = string.Empty,
                IsStreaming = true
            };
            Conversation owner = Conversation;
            ConversationBranching.EnsureMessageId(reply);
            owner.Messages.Add(reply);
            MessageAdded?.Invoke(reply);

            var cts = new CancellationTokenSource();
            _cts = cts;
            IsBusy = true;
            Status = T("Computer Use · controlling the PC…", "Computer Use · controllo del PC in corso…");
            RaiseState();
            Guid cancellationRegistration = LocalAgentCancellationRegistry.Register(cts);
            var log = new System.Text.StringBuilder();
            var trace = new ComputerUseGuiRunTrace();
            string origin = originalUserGoal ?? (taskConsent ? string.Empty : goal) ?? string.Empty;

            try
            {
                await EnsureVisionProfileReadyAsync(cts.Token).ConfigureAwait(false);
                Status = T("Computer Use · controlling the PC…", "Computer Use · controllo del PC in corso…");
                RaiseState();

                ComputerUseAgentResult result = await ComputerUseAgentService.RunAsync(
                    string.IsNullOrWhiteSpace(goal) ? "Carry out the requested action on this PC." : goal,
                    line =>
                    {
                        if (log.Length > 0) log.AppendLine();
                        log.Append(line);
                        reply.Content = log.ToString();
                        MessageUpdated?.Invoke(reply);
                    },
                    cts.Token,
                    // Full Computer Use is this run's authorization, so turning it off mid-run stops the run.
                    persistentAuthorizationStillValid: taskConsent ? null : () => SettingsStore.Current.Data.ComputerUseFullAutomationEnabled,
                    originalGoal: origin, trace: trace).ConfigureAwait(false);

                if (result.Cancelled || cts.IsCancellationRequested)
                {
                    if (log.Length > 0) log.AppendLine().AppendLine();
                    log.Append(T("_Computer Use stopped._", "_Computer Use interrotto._"));
                    reply.Content = log.ToString();
                }
                else
                {
                    if (log.Length > 0) log.AppendLine().AppendLine();
                    log.Append(result.Summary);
                    reply.Content = log.ToString();
                    reply.IsError = !result.GoalReported;
                }
                if (!result.NotStarted && ReferenceEquals(owner, Conversation))
                    reply.LocalComputerUseReceipt = ChatComputerUseReceipt.Capture(owner, reply,
                        stopped => trace.Build(ComputerUseGuiTestEvidenceGate.IsGuiTestGoal(origin),
                            false, result.GoalReported, stopped, result.GuiTestProofSatisfied,
                            result.GuiFinalReadbackVerified, result.VerifiedUiAssertions, result.StepsTaken),
                        () => result.Cancelled || cts.IsCancellationRequested);
            }
            catch (OperationCanceledException)
            {
                if (log.Length > 0) log.AppendLine().AppendLine();
                log.Append(T("_Computer Use stopped._", "_Computer Use interrotto._"));
                reply.Content = log.ToString();
            }
            catch (Exception ex)
            {
                Log.Write("Pre-authorized Computer Use agent failed: " + ex);
                if (log.Length > 0) log.AppendLine().AppendLine();
                log.Append(T("Computer Use failed: ", "Computer Use non riuscito: ")).Append(ex.Message);
                reply.Content = log.ToString();
                reply.IsError = true;
            }
            finally
            {
                LocalAgentCancellationRegistry.Unregister(cancellationRegistration);
                reply.IsStreaming = false;
                IsBusy = false;
                Status = null;
                _cts = null;
                try { cts.Dispose(); } catch { }
                MessageUpdated?.Invoke(reply);
                RaiseState();
                if (ReferenceEquals(owner, Conversation))
                {
                    PersistConversation(owner, localCheckpoint: false);
                    HistoryStore.TrySaveLocalComputerUseReceipt(owner, reply);
                }
            }
        }

        /// <summary>
        /// Runs the evidence-driven Binary Analysis agent directly from Chat. An attached local
        /// artifact takes precedence and scopes the read-only workspace to its containing folder.
        /// Without an attachment, direct analysis may use only the repository explicitly selected
        /// for the active Project or the dedicated Binary Analysis workspace. It never borrows the
        /// Coding Agent's global/legacy repository authority.
        /// </summary>
        private async Task RunDirectBinaryAnalysisAsync(string? goal)
        {
            var reply = new ChatMessage
            {
                Role = "assistant",
                Content = string.Empty,
                IsStreaming = true
            };
            Conversation.Messages.Add(reply);
            MessageAdded?.Invoke(reply);

            var cts = new CancellationTokenSource();
            _cts = cts;
            IsBusy = true;
            Status = T("Binary Analysis · collecting local evidence…", "Analisi binaria · raccolta prove locali in corso…");
            RaiseState();
            Guid cancellationRegistration = LocalAgentCancellationRegistry.Register(cts);
            var log = new System.Text.StringBuilder();

            try
            {
                ChatMessage? request = Conversation.Messages.LastOrDefault(message => message.Role == "user");
                ChatAttachment? attachedArtifact = request?.Attachments?.FirstOrDefault(attachment =>
                    !string.IsNullOrWhiteSpace(attachment.LocalPath) && File.Exists(attachment.LocalPath));

                string? workspace;
                string effectiveGoal = string.IsNullOrWhiteSpace(goal)
                    ? "Analyze the selected binary artifact and report evidence-backed findings."
                    : goal.Trim();

                if (attachedArtifact != null)
                {
                    workspace = Path.GetDirectoryName(Path.GetFullPath(attachedArtifact.LocalPath));
                    string artifactName = Path.GetFileName(attachedArtifact.LocalPath);
                    effectiveGoal += "\n\nPrimary attached artifact: " + artifactName
                        + ". Start by analyzing this file before exploring related files.";
                }
                else
                {
                    string projectRepository = ProjectWorkspaceSession.Current.RepositoryRoot?.Trim() ?? string.Empty;
                    string dedicatedBinary = SettingsStore.Current.Data.BinaryAnalysisWorkspaceRoot?.Trim() ?? string.Empty;
                    workspace = projectRepository.Length > 0 ? projectRepository : dedicatedBinary;
                    if (string.IsNullOrWhiteSpace(workspace) || !Directory.Exists(workspace))
                        throw new InvalidOperationException(
                            "No explicit Binary Analysis workspace is available. Attach the target file, choose a repository for the active Project, or configure the dedicated Binary Analysis workspace in Settings.");
                    workspace = Path.GetFullPath(workspace);
                }

                if (string.IsNullOrWhiteSpace(workspace))
                    throw new InvalidOperationException(
                        "Could not determine a workspace folder for the selected artifact.");

                await PaRuXServerController.Current.EnsureRunningAsync(
                    new Progress<string?>(status =>
                    {
                        Status = status;
                        RaiseState();
                    }), cts.Token).ConfigureAwait(false);

                Status = T("Binary Analysis · local agent running…", "Analisi binaria · agente locale in esecuzione…");
                RaiseState();

                BinaryAnalysisAgentResult result = await BinaryAnalysisAgentService.RunAsync(
                    workspace,
                    effectiveGoal,
                    line =>
                    {
                        if (log.Length > 0) log.AppendLine();
                        log.Append("- ").Append(line);
                        reply.Content = log.ToString();
                        MessageUpdated?.Invoke(reply);
                    },
                    cts.Token).ConfigureAwait(false);

                if (log.Length > 0) log.AppendLine().AppendLine();
                if (result.Cancelled || cts.IsCancellationRequested)
                {
                    log.Append(T("_Binary Analysis stopped._", "_Analisi binaria interrotta._"));
                }
                else
                {
                    log.Append("**").Append(result.GoalReported ? T("Done", "Fatto") : T("Stopped", "Interrotto")).Append(":** ")
                        .Append(result.Summary);
                    reply.IsError = !result.GoalReported;
                }
                reply.Content = log.ToString();
            }
            catch (OperationCanceledException)
            {
                if (log.Length > 0) log.AppendLine().AppendLine();
                log.Append(T("_Binary Analysis stopped._", "_Analisi binaria interrotta._"));
                reply.Content = log.ToString();
            }
            catch (Exception ex)
            {
                Log.Write("Direct Binary Analysis failed: " + ex);
                if (log.Length > 0) log.AppendLine().AppendLine();
                log.Append(T("Binary Analysis failed: ", "Analisi binaria non riuscita: ")).Append(ex.Message);
                reply.Content = log.ToString();
                reply.IsError = true;
            }
            finally
            {
                LocalAgentCancellationRegistry.Unregister(cancellationRegistration);
                reply.IsStreaming = false;
                IsBusy = false;
                Status = null;
                _cts = null;
                try { cts.Dispose(); } catch { }
                MessageUpdated?.Invoke(reply);
                RaiseState();
                Persist();
            }
        }

        private static string StoryRenderSelectionRetiredNotice() => T(
            "The saved selection is no longer current. No further stage was submitted. Existing scene results were kept.",
            "La selezione salvata non è più attuale. Nessuna fase successiva è stata inviata. I risultati delle scene sono stati mantenuti.");

        private async Task RunTurnAsync(RouteKind route, string? oneShotSkillId, RouteRequest? forcedModelRoute,
            CancellationToken storyCancellation = default, ChatCharacterReferencePolicy.PinnedImageEditInput? pinnedImageEdit = null,
            Conversation? dictationOwner = null, ChatMessage? dictatedRequest = null,
            string? dictationOwnerId = null, long dictationRevision = 0, string? dictatedText = null,
            Action? requireSavedStoryDispatch = null, StoryboardVideoOrigin? storyboardVideoOrigin = null,
            Func<bool>? ownsNumberedVideoInput = null)
        {
            if (ownsNumberedVideoInput?.Invoke() == false) return;
            if (storyboardVideoOrigin is { } origin && (!ReferenceEquals(origin.Owner, Conversation)
                || origin.Owner.Id != origin.OwnerId || origin.Visit != ConversationRevision
                || !ReferenceEquals(origin.Owner.Messages.LastOrDefault(), origin.Request)))
                return;
            bool OwnsDictationTurn() => dictationOwner is null || (!storyCancellation.IsCancellationRequested
                && ReferenceEquals(dictationOwner, Conversation) && dictationOwner.Id == dictationOwnerId
                && ConversationRevision == dictationRevision
                && !dictationOwner.IsIncognito && !GamingManager.Current.IsActive
                && ReferenceEquals(dictationOwner.Messages.LastOrDefault(message => message.Role == "user"), dictatedRequest)
                && string.Equals(dictatedRequest?.Content, dictatedText, StringComparison.Ordinal));
            bool DictationStillOwned() => OwnsDictationTurn() && (dictationOwner is null
                || ReferenceEquals(dictationOwner.Messages.LastOrDefault(), dictatedRequest));
            if (!DictationStillOwned()) return;
            storyCancellation.ThrowIfCancellationRequested();
            requireSavedStoryDispatch?.Invoke();
            if (Conversation.IsIncognito && route is not (RouteKind.ChatFast or RouteKind.ChatNormal or RouteKind.DeepReasoning))
            {
                AddIncognitoTextOnlyNotice();
                return;
            }
            if (GamingManager.Current.IsActive)
            {
                if (dictationOwner is not null) return;
                var blocked = new ChatMessage
                {
                    Role = "assistant",
                    Content = T("**AI paused by Gaming — Return to AI.** Use the Return to AI button in the chat header (or Settings > Gaming). PaRuX will not reload a model automatically; it loads on your next message after you return.", "**AI in pausa per il Gaming — Torna all'AI.** Usa il pulsante Torna all'AI nell'intestazione della chat (o Impostazioni > Gaming). PaRuX non ricaricherà automaticamente un modello: verrà caricato al tuo prossimo messaggio dopo il ritorno.")
                };
                Conversation.Messages.Add(blocked);
                MessageAdded?.Invoke(blocked);
                Persist();
                return;
            }

            string? lastUserContent = Conversation.Messages.LastOrDefault(m => m.Role == "user")?.Content;
            ComputerActionPlan? computerPlan = route == RouteKind.ComputerUse
                ? ComputerUseService.TryPlan(lastUserContent)
                : null;

            if (route == RouteKind.BinaryAnalysis)
            {
                await RunDirectBinaryAnalysisAsync(lastUserContent).ConfigureAwait(false);
                return;
            }

            if (route == RouteKind.ComputerUse)
            {
                if (!SettingsStore.Current.Data.ComputerUseFullAutomationEnabled)
                {
                    AddComputerUseApproval(computerPlan, lastUserContent);
                    return;
                }

                if (computerPlan != null)
                    await RunPreauthorizedComputerLaunchAsync(computerPlan).ConfigureAwait(false);
                else
                    await RunPreauthorizedComputerAgentAsync(lastUserContent).ConfigureAwait(false);
                return;
            }

            if (!RouterService.IsChatRoute(route) && route != RouteKind.Image && route != RouteKind.Video && route != RouteKind.ImageEdit && route != RouteKind.Music && route != RouteKind.PrintableModel)
            {
                var deferred = new ChatMessage
                {
                    Role = "assistant",
                    Content = RouterService.DeferredReply(route),
                    ActionKind = route == RouteKind.CodeHandoff ? "code-handoff" : null,
                    ActionLabel = route == RouteKind.CodeHandoff ? T("Start PaRuX Coding Agent", "Avvia PaRuX Coding Agent") : null,
                    ActionPayload = null
                };
                Conversation.Messages.Add(deferred);
                Action<ChatMessage>? addedDeferred = MessageAdded;
                if (addedDeferred != null) addedDeferred(deferred);
                Persist();
                return;
            }

            Conversation turnConversation = dictationOwner ?? Conversation;
            long printableVisit = ConversationRevision;
            long turnConversationRevision = ConversationRevision;
            long computerUseTurnRevision = ConversationRevision;
            var reply = new ChatMessage { Role = "assistant", Content = string.Empty, IsStreaming = true };
            ChatMessage? turnUser = turnConversation.Messages.LastOrDefault(m => m.Role == "user");
            if (route == RouteKind.ImageEdit
                && turnUser?.CharacterReferenceAction == ChatCharacterReferencePolicy.Edit)
            {
                reply.CharacterReferenceAction = ChatCharacterReferencePolicy.Render;
                if (ChatCharacterReferencePolicy.IsPinnedImageEditRequest(turnUser))
                    reply.CharacterStoryLifecycleParentId = turnUser.CharacterStoryLifecycleParentId;
                reply.CharacterReferenceOwnerId = turnConversation.Id;
                reply.CharacterStorySceneId = turnUser?.CharacterStorySceneId;
                reply.CharacterStoryScopeId = turnUser?.CharacterStoryScopeId;
            }
            if (route == RouteKind.Video
                && turnUser?.CharacterReferenceAction == ChatCharacterReferencePolicy.Video)
            {
                reply.CharacterReferenceAction = ChatCharacterReferencePolicy.VideoRender;
                reply.CharacterReferenceOwnerId = turnConversation.Id;
                reply.CharacterStorySceneId = turnUser?.CharacterStorySceneId;
                reply.CharacterStoryScopeId = turnUser?.CharacterStoryScopeId;
                reply.CharacterStoryLifecycleParentId = turnUser?.CharacterStoryLifecycleParentId;
                reply.CharacterReferenceIndex = turnUser?.CharacterReferenceIndex;
                reply.CharacterReferenceSetSha256 = turnUser?.CharacterReferenceSetSha256;
                reply.MediaJobKind = "video";
            }
            DictationRow? dictationReply = dictationOwner is null ? null
                : new(dictationOwner, dictationOwnerId!, dictationRevision, dictatedRequest!, reply);
            if (dictationReply is null)
                Conversation.Messages.Add(reply);
            else if (!TryAppendDictationReply(dictationReply, DictationStillOwned))
                return;
            bool pinsImageEdit = pinnedImageEdit is not null || ChatCharacterReferencePolicy.HasPinnedImageEditBinding(turnConversation, reply);
            if (pinsImageEdit) ConversationBranching.EnsureMessageId(reply);
            var imageEditSnapshot = pinsImageEdit ? ChatCharacterReferencePolicy.CapturePinnedImageEdit(turnConversation, reply, CharacterImageLimit) : null;
            bool pinsVideo = ChatCharacterReferencePolicy.HasPinnedVideoBinding(turnConversation, reply);
            if (pinsVideo) ConversationBranching.EnsureMessageId(reply);
            var pinnedSnapshot = pinsVideo ? ChatCharacterReferencePolicy.CapturePinnedVideo(turnConversation, reply, CharacterImageLimit) : null;
            bool requiresStoryboardTail = route == RouteKind.Video && (storyboardVideoOrigin is not null
                || ChatCharacterReferencePolicy.RequiresTrackedStoryboardClipTail(turnUser, storyCancellation.CanBeCanceled));
            var trackedStoryboard = storyboardVideoOrigin?.Board;
            if (requiresStoryboardTail && turnUser is not null)
            {
                ConversationBranching.EnsureMessageId(turnUser);
                ConversationBranching.EnsureMessageId(reply);
            }
            var storyboardVideoDispatch = requiresStoryboardTail && storyboardVideoOrigin is not null
                && ReferenceEquals(storyboardVideoOrigin.Request, turnUser)
                ? ChatCharacterReferencePolicy.CaptureStoryboardVideoDispatch(turnConversation, trackedStoryboard,
                    storyboardVideoOrigin.Request, reply, CharacterImageLimit) : null;
            string? storyboardRequestId = storyboardVideoDispatch?.RequestId, storyboardReplyId = storyboardVideoDispatch?.ReplyId;
            if (dictationReply is not null)
                PublishDictationRow(dictationReply);
            else
                MessageAdded?.Invoke(reply);
            if (!OwnsDictationTurn())
            {
                reply.IsStreaming = false;
                return;
            }

            var cts = storyCancellation.CanBeCanceled
                ? CancellationTokenSource.CreateLinkedTokenSource(storyCancellation) : new CancellationTokenSource();
            void RequireCurrentPinnedVideo()
            {
                if (ownsNumberedVideoInput is not null && (!pinsVideo || !ownsNumberedVideoInput()))
                    throw PinnedVideoParametersUnavailable();
                if (!pinsVideo) return;
                cts.Token.ThrowIfCancellationRequested();
                if (!ReferenceEquals(turnConversation, Conversation))
                    throw new OperationCanceledException(cts.Token);
                if (pinnedSnapshot is null || pinnedSnapshot != ChatCharacterReferencePolicy.CapturePinnedVideo(turnConversation, reply, CharacterImageLimit)
                    || pinnedSnapshot.ReferenceNumber is int selected && (turnConversationRevision != ConversationRevision
                        || GamingManager.Current.IsActive
                        || ReadSavedPinForVideoInput(turnConversation.Id) is not { } saved
                        || !ChatCharacterReferencePolicy.MatchesSavedNumberedVideoPin(saved, turnConversation.Id,
                            pinnedSnapshot.PinId, selected, pinnedSnapshot.ReferenceSetSha256, CharacterImageLimit)))
                    throw new LocalAiException(T("The selected character reference changed. The pinned-image video cannot continue.",
                        "Il riferimento del personaggio selezionato è cambiato. Non è possibile proseguire con il video dall’immagine fissata."));
            }
            void RequireTrackedStoryboardDispatch()
            {
                if (!requiresStoryboardTail) return;
                cts.Token.ThrowIfCancellationRequested();
                if (storyboardVideoDispatch is null || storyboardVideoOrigin is null
                    || storyboardVideoDispatch.Source != storyboardVideoOrigin.Source || !ReferenceEquals(cts, _cts)
                    || !ReferenceEquals(turnConversation, Conversation) || turnConversation.Id != storyboardVideoOrigin.OwnerId
                    || storyboardVideoOrigin.Visit != ConversationRevision
                    || GamingManager.Current.IsActive || storyboardVideoDispatch != ChatCharacterReferencePolicy.CaptureStoryboardVideoDispatch(
                        turnConversation, trackedStoryboard, storyboardVideoOrigin.Request, reply, CharacterImageLimit))
                    throw new LocalAiException(T("The tracked storyboard scene changed. No video was started from a different scene.",
                        "La scena dello storyboard è cambiata. Nessun video è stato avviato da una scena diversa."));
                requireSavedStoryDispatch?.Invoke();
            }
            _cts = cts;
            IsBusy = true;
            RaiseState();

            // Only ordinary text turns are checkpointed here; media and agents
            // keep their separate job reconciliation and never replay on restart.
            TextCheckpoint? checkpoint = route is (RouteKind.ChatFast or RouteKind.ChatNormal or RouteKind.DeepReasoning)
                ? new TextCheckpoint(this, turnConversation, reply) : null;

            // Set when the Core reports it had to compact this turn; used to explain an empty reply
            // instead of leaving the user with a bare notice.
            string? contextCompactedDetail = null;
            bool scopedStoryboardTailHandled = false;
            bool scopedStoryboardTailCommitted = false;
            // Set when Core answered with a computer_use_handoff; the agent starts after this turn's bookkeeping is done.
            string? computerUseHandoffTask = null;
            try
            {
                var progress = new Progress<string?>(s =>
                {
                    Status = s;
                    RaiseState();
                });

                if (dictationOwner is not null)
                {
                    cts.Token.ThrowIfCancellationRequested();
                    if (!OwnsDictationTurn()) throw new OperationCanceledException(cts.Token);
                }
                RequireCurrentPinnedVideo();
                RequireTrackedStoryboardDispatch();
                if (pinsImageEdit)
                {
                    RequirePinnedImageEdit(pinnedImageEdit, imageEditSnapshot, cts.Token);
                    await PaRuXServerController.Current.EnsureRunningAsync(progress, cts.Token).ConfigureAwait(false);
                    await RunPinnedImageEditAsync(pinnedImageEdit!, imageEditSnapshot!, cts.Token).ConfigureAwait(false);
                    return;
                }
                requireSavedStoryDispatch?.Invoke();
                await PaRuXServerController.Current.EnsureRunningAsync(progress, cts.Token).ConfigureAwait(false);

                Status = null;
                RaiseState();

                if (route == RouteKind.Vision)
                {
                    await EnsureVisionProfileReadyAsync(cts.Token).ConfigureAwait(false);
                }

                string? chainedVideoSourceBase64 = null;
                if (route == RouteKind.Image)
                {
                    Status = T("Generating your image locally…", "Generazione dell'immagine in corso localmente…");
                    RaiseState();
                    ChatMessage request = Conversation.Messages.Last(m => m.Role == "user");
                    AppSettings settings = SettingsStore.Current.Data;
                    var imageProgress = new Progress<PaRuX.Contracts.MediaJobStatus>(job =>
                    {
                        if (job.Status == "completed")
                        {
                            Status = T("Saving image locally…", "Salvataggio dell'immagine localmente…");
                            RaiseState();
                            return;
                        }
                        string eta = job.EtaSeconds.HasValue ? " · ETA ~" + job.EtaSeconds.Value + "s" : string.Empty;
                        Status = job.Stage + " · " + job.ProgressPercent + "%" + eta;
                        RaiseState();
                    });
                    PaRuX.Contracts.MediaAsset image = await RunTrackedMediaJobAsync(reply, "image", RouterService.HasFollowUpVideoStep(request.Content),
                        new PaRuX.Contracts.MediaJobRequest
                        {
                            Type = "image", Prompt = request.Content,
                            Width = settings.GeneratedImageWidth, Height = settings.GeneratedImageHeight,
                            Seed = -1
                        }, imageProgress, cts.Token).ConfigureAwait(false);

                    byte[] bytes = Convert.FromBase64String(image.Base64Data);
                    string extension = image.MediaType == "image/jpeg" ? ".jpg" : ".png";
                    string outputFolder = string.IsNullOrWhiteSpace(settings.GeneratedImagesFolder)
                        ? AppPaths.GeneratedImagesDir
                        : settings.GeneratedImagesFolder;
                    if (StorageQuotaService.IsManagedPath(outputFolder)) StorageQuotaService.EnsureCapacity(bytes.LongLength);
                    Directory.CreateDirectory(outputFolder);
                    string path = Path.Combine(outputFolder,
                        Guid.NewGuid().ToString("N") + extension);
                    File.WriteAllBytes(path, bytes);
                    var saved = new ChatAttachment
                    {
                        FileName = image.FileName,
                        LocalPath = path,
                        MediaType = image.MediaType,
                        SizeBytes = bytes.LongLength
                    };
                    string imageJobId = reply.MediaJobId ?? Guid.NewGuid().ToString("N");
                    ChatMediaJobReconciler.ApplyCompleted(reply, saved, imageJobId, T("Generated locally · ", "Generato localmente · ") + image.Width + "×" + image.Height
                        + " · seed " + image.Seed);
                    if (reply.MediaChainVideoPending && bytes.LongLength <= ChatMediaRetryPlanner.MaximumRetainedVideoSourceBytes)
                        SaveChainedImageReceipt(turnConversation, turnConversationRevision, reply, saved, imageJobId,
                            Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)), bytes.LongLength);
                    Persist();
                    // "Generate an image, then animate it": the second step reuses this image.
                    if (RouterService.HasFollowUpVideoStep(request.Content))
                        chainedVideoSourceBase64 = image.Base64Data;
                }

                if (route == RouteKind.Video || chainedVideoSourceBase64 != null)
                {
                    ChatMessage request = turnConversation.Messages.Last(m => m.Role == "user");
                    AppSettings settings = SettingsStore.Current.Data;
                    string videoSourceBase64 = chainedVideoSourceBase64 ?? string.Empty;
                    bool characterVideo = reply.CharacterReferenceAction == ChatCharacterReferencePolicy.VideoRender;
                    bool explicitVideoImage = !characterVideo && chainedVideoSourceBase64 is null
                        && ChatMediaRetryPlanner.HasExplicitVideoImage(request);
                    var videoStartImage = explicitVideoImage ? ChatMediaRetryPlanner.SelectExplicitVideoImage(request) : null;
                    void RequireExplicitVideoScope()
                    {
                        cts.Token.ThrowIfCancellationRequested();
                        if (!ReferenceEquals(turnConversation, Conversation))
                            throw new OperationCanceledException(cts.Token);
                        if (!ReferenceEquals(request, turnConversation.Messages.LastOrDefault(m => m.Role == "user"))
                            || videoStartImage is null || videoStartImage != ChatMediaRetryPlanner.SelectExplicitVideoImage(request))
                            throw new LocalAiException(T("Choose one readable start image. No video was started from a different image.",
                                "Scegli una sola immagine iniziale leggibile. Nessun video è stato avviato da un’altra immagine."));
                    }
                    RequireCurrentPinnedVideo();
                    if (characterVideo)
                    {
                        if (!ReferenceEquals(turnConversation, Conversation))
                            throw new OperationCanceledException(cts.Token);
                        RequireTrackedStoryboardDispatch();
                        ChatAttachment? scene = pinnedSnapshot?.CopySource() ?? storyboardVideoDispatch?.Source.CopyStill()
                            ?? ChatCharacterReferencePolicy.SingleVideoStill(request.Attachments, CharacterImageLimit);
                        if (request.CharacterReferenceAction != ChatCharacterReferencePolicy.Video
                            || !ChatCharacterReferencePolicy.IsOwnedBy(turnConversation, request)
                            || scene == null || !IsManagedCharacterImage(scene))
                            throw new LocalAiException(T("The original scene image is unavailable. The video was not started.",
                                "L’immagine originale della scena non è disponibile. Il video non è stato avviato."));
                        bool IsCurrentStoryStill() => request.CharacterStorySceneId is not { } revision
                            || ChatCharacterReferencePolicy.MatchesCurrentStoryboardStill(turnConversation, CharacterImageLimit,
                                revision, request.CharacterStoryScopeId, scene, request.CharacterReferenceDigest);
                        if (!IsCurrentStoryStill())
                            throw new LocalAiException(T("The selected scene image is no longer current. The video was not started.",
                                "L’immagine scelta non è più quella attuale della scena. Il video non è stato avviato."));
                        string? reviewedStoryboardStillDigest = pinnedSnapshot?.Digest ?? storyboardVideoDispatch?.Source.Digest
                            ?? request.CharacterReferenceDigest;
                        try
                        {
                            videoSourceBase64 = await ChatCharacterReferencePolicy.ReadSourceAsync(scene,
                                reviewedStoryboardStillDigest, CharacterImageLimit, cts.Token,
                                requireCompletePng: storyboardVideoDispatch?.RequiresCompletePng == true).ConfigureAwait(false);
                        }
                        catch (Exception ex) when (ex is IOException or ArgumentException or NotSupportedException or UnauthorizedAccessException)
                        {
                            throw new LocalAiException(T("The original scene image changed or is unreadable. The video was not started.",
                                "L’immagine originale della scena è cambiata o illeggibile. Il video non è stato avviato."));
                        }
                        if (!ReferenceEquals(turnConversation, Conversation))
                            throw new OperationCanceledException(cts.Token);
                        if (!IsCurrentStoryStill())
                            throw new LocalAiException(T("The selected scene image changed while it was checked. The video was not started.",
                                "L’immagine scelta per la scena è cambiata durante la verifica. Il video non è stato avviato."));
                    }
                    else if (explicitVideoImage)
                    {
                        RequireExplicitVideoScope();
                        try
                        {
                            videoSourceBase64 = await ChatMediaRetryPlanner.ReadExplicitVideoImageAsync(videoStartImage!, cts.Token)
                                .ConfigureAwait(false);
                        }
                        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException
                            or ArgumentException or NotSupportedException)
                        {
                            throw new LocalAiException(T("The selected start image cannot be read. The video was not started.",
                                "L’immagine iniziale selezionata non è leggibile. Il video non è stato avviato."));
                        }
                        RequireExplicitVideoScope();
                    }
                    Status = T("Generating your video locally…", "Generazione del video in corso localmente…");
                    RaiseState();
                    var mediaProgress = new Progress<PaRuX.Contracts.MediaJobStatus>(job =>
                    {
                        if (job.Status == "completed")
                        {
                            Status = T("Saving video locally…", "Salvataggio del video localmente…");
                            RaiseState();
                            return;
                        }
                        string eta = job.EtaSeconds.HasValue ? " · ETA ~" + job.EtaSeconds.Value + "s" : string.Empty;
                        Status = job.Stage + " · " + job.ProgressPercent + "%" + eta;
                        RaiseState();
                    });
                    RequireCurrentPinnedVideo();
                    var storyboardBinding = storyboardVideoDispatch?.Binding;
                    if (requiresStoryboardTail) RequireTrackedStoryboardDispatch();
                    WorkflowQueueIdentity? storyDeliveryCore = requiresStoryboardTail && storyboardBinding is not null
                        ? PaRuXServerController.TryReadReviewedCoreIdentity() : null;
                    void RequireReviewedStoryDeliveryCore()
                    {
                        RequireTrackedStoryboardDispatch();
                        if (storyDeliveryCore is not null && PaRuXServerController.TryReadReviewedCoreIdentity() != storyDeliveryCore)
                            throw new IOException("The reviewed Core changed before starting the storyboard clip.");
                    }
                    Action? reviewedChainedDelivery = null;
                    PaRuX.Contracts.MediaAsset video = await RunTrackedMediaJobAsync(reply, "video", chainedVideoSourceBase64 != null,
                        new PaRuX.Contracts.MediaJobRequest
                        {
                            Type = "video", Prompt = characterVideo
                                ? ChatCharacterReferencePolicy.VideoPrompt(storyboardVideoDispatch?.Motion ?? request.Content)
                                : request.Content,
                            SourceImageBase64 = videoSourceBase64,
                            StoryClip = storyboardBinding,
                            StoryClipPreferStreaming = storyDeliveryCore is not null,
                            Width = settings.GeneratedVideoWidth, Height = settings.GeneratedVideoHeight,
                            DurationSeconds = settings.GeneratedVideoDurationSeconds,
                            Fps = settings.GeneratedVideoFps, Steps = settings.GeneratedVideoSteps, Seed = -1
                        }, mediaProgress, cts.Token,
                        pinsVideo ? RequireCurrentPinnedVideo : explicitVideoImage ? RequireExplicitVideoScope
                            : requiresStoryboardTail ? RequireReviewedStoryDeliveryCore : null,
                        firstPinnedVideoAttempt: pinsVideo,
                        verifyBeforeTracking: requiresStoryboardTail ? RequireTrackedStoryboardDispatch : null,
                        captureInitialDelivery: verify => reviewedChainedDelivery = verify).ConfigureAwait(false);
                    RequireCurrentPinnedVideo();
                    if (characterVideo && !ChatCharacterReferencePolicy.IsVideoOutput(video.MediaType))
                        throw new LocalAiException(T("The local engine did not return a video for this scene.",
                            "Il motore locale non ha restituito un video per questa scena."));
                    if (pinnedSnapshot?.ReferenceNumber is not null)
                    {
                        SaveNumberedPinnedVideoResult(turnConversation, reply, video, RequireCurrentPinnedVideo,
                            () => ReferenceEquals(turnConversation, Conversation) && turnConversationRevision == ConversationRevision
                                && !cts.IsCancellationRequested && !GamingManager.Current.IsActive);
                    }
                    else if (pinsVideo)
                    {
                        string? pinnedJobId = reply.MediaJobId;
                        if (!MediaJobReceiptPolicy.IsJobId(pinnedJobId))
                            throw new LocalAiException(T("The local video receipt could not be verified.", "La ricevuta del video locale non è verificabile."));
                        ChatMediaJobReconciler.ApplyCompleted(reply,
                            SaveMediaAsset(video, true, reply, RequireCurrentPinnedVideo),
                            pinnedJobId!,
                            T("Used the pinned image as the starting frame · ", "Immagine fissata usata come fotogramma iniziale · ")
                            + DescribeAsset(video, video: true, edited: false));
                    }
                    else if (requiresStoryboardTail)
                    {
                        scopedStoryboardTailHandled = true;
                        string jobId = reply.MediaJobId ?? string.Empty;
                        bool OwnsVisit() => !cts.IsCancellationRequested && ReferenceEquals(cts, _cts)
                            && !GamingManager.Current.IsActive && ReferenceEquals(turnConversation, Conversation)
                            && ConversationRevision == computerUseTurnRevision;
                        void RequireTail()
                        {
                            RequireTrackedStoryboardDispatch();
                            if (!OwnsVisit() || trackedStoryboard is null || !ChatCharacterReferencePolicy.IsRunningOwnedStoryboardClipTail(
                                turnConversation, trackedStoryboard, storyboardRequestId!, storyboardReplyId!, jobId, CharacterImageLimit))
                                throw new IOException("The tracked storyboard reply changed.");
                        }

                        bool streamed = storyDeliveryCore is not null
                            && string.IsNullOrEmpty(video.Base64Data) && string.IsNullOrEmpty(video.FilePath)
                            && video.MediaType == "video/mp4";
                        bool OwnsCommit() => OwnsVisit() && (!streamed ||
                            PaRuXServerController.TryReadReviewedCoreIdentity() == storyDeliveryCore);
                        string note = streamed
                            ? T("The verified local clip was saved to this storyboard.", "La clip locale verificata è stata salvata nello storyboard.")
                            : T("Clip saved locally. Its storyboard receipt still needs verification.",
                                "Clip salvata in locale. La ricevuta dello storyboard deve ancora essere verificata.");
                        HistoryStore.TrackedStoryboardClipCommit? committed = null;
                        bool CommitOwnedClip(ChatAttachment clip, string digest)
                        {
                            lock (_persistGate)
                            {
                                RequireTail();
                                var checkpoint = HistoryStore.CaptureNamedStoryboardCheckpoint(turnConversation.Id, readOnly: true);
                                if (checkpoint is null || !OwnsCommit()) return false;
                                committed = HistoryStore.SaveTrackedStoryboardClip(turnConversation, checkpoint,
                                    trackedStoryboard!, storyboardRequestId!, storyboardReplyId!, jobId, CharacterImageLimit,
                                    clip, digest, note, OwnsCommit, streamed: streamed);
                                return committed is not null;
                            }
                        }
                        try
                        {
                            RequireTail();
                            if (streamed && storyboardVideoDispatch is { } exact && storyDeliveryCore is not null)
                            {
                                var still = exact.Source.CopyStill();
                                if (!IsManagedCharacterImage(still)) throw new IOException("The exact scene still is unavailable.");
                                await using var held = StoryNarrationWav.OpenOrdinaryWindowsStageRead(still.LocalPath);
                                string digest = await ChatCharacterReferencePolicy.CaptureViewerPinDigestAsync(
                                    held, still, CharacterImageLimit, cts.Token).ConfigureAwait(false);
                                RequireTail();
                                if (!string.Equals(digest, exact.Source.Digest, StringComparison.OrdinalIgnoreCase)
                                    || !await StoryMediaClient.RecoverClipAsync(storyDeliveryCore,
                                        new PaRuX.Contracts.StoryClipRecoveryRequest(exact.Binding.ScopeId, jobId, exact.Binding.RevisionId, digest),
                                        CommitOwnedClip, () => OwnsCommit()
                                            && ChatCharacterReferencePolicy.IsRunningOwnedStoryboardClipTail(turnConversation,
                                                trackedStoryboard!, exact.RequestId, exact.ReplyId, jobId, CharacterImageLimit),
                                        cts.Token, waitForNewReceipt: true).ConfigureAwait(false))
                                    throw new IOException("The exact completed storyboard clip could not be transferred.");
                            }
                            else
                            {
                                // An older Core, or an artifact larger than the existing streaming lane,
                                // can still return the original bounded inline representation.
                                if (string.IsNullOrEmpty(video.Base64Data) || !string.IsNullOrEmpty(video.FilePath))
                                    throw new IOException("The legacy storyboard result did not carry an inline clip.");
                                SaveMediaAsset(video, true, verifySource: RequireTail, commitStoryboardClip: (clip, digest) =>
                                {
                                    if (!CommitOwnedClip(clip, digest))
                                        throw new IOException("The tracked storyboard clip could not be committed.");
                                });
                            }
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
                            or NotSupportedException or FormatException or LocalAiException or HttpRequestException)
                        {
                            if (ReferenceEquals(turnConversation, Conversation) && ConversationRevision == computerUseTurnRevision)
                                ChatCharacterReferencePolicy.TryMarkUnconfirmedStoryboardVideo(turnConversation, reply, T(
                                    "The clip could not be saved safely to this storyboard. It was not attached or restarted.",
                                    "Non è stato possibile salvare la clip in modo sicuro nello storyboard. La clip non è stata allegata né riavviata."));
                            return;
                        }

                        if (committed is not null)
                        {
                            lock (_persistGate)
                            {
                                // A committed local record is not a new render. A late
                                // cancellation does not undo or hide it on this exact
                                // still-current row, but another visit never inherits it.
                                if (ReferenceEquals(turnConversation, Conversation)
                                    && ConversationRevision == computerUseTurnRevision && trackedStoryboard is not null
                                    && storyboardVideoOrigin?.OwnerId == turnConversation.Id
                                    && (!streamed || PaRuXServerController.TryReadReviewedCoreIdentity() == storyDeliveryCore)
                                    && storyboardVideoDispatch is { } dispatch
                                    && dispatch == ChatCharacterReferencePolicy.CaptureStoryboardVideoDispatch(
                                        turnConversation, trackedStoryboard, dispatch.Request, reply, CharacterImageLimit)
                                    && ChatCharacterReferencePolicy.IsRunningOwnedStoryboardClipTail(turnConversation,
                                        trackedStoryboard, storyboardRequestId!, storyboardReplyId!, jobId, CharacterImageLimit))
                                {
                                    reply.CharacterReferenceDigest = committed.Reply.CharacterReferenceDigest;
                                    ChatMediaJobReconciler.ApplyCompleted(reply, committed.Reply.Attachments.Single(), jobId, note);
                                    turnConversation.UpdatedUtc = committed.UpdatedUtc;
                                    scopedStoryboardTailCommitted = true;
                                }
                            }
                        }
                    }
                    else if (reviewedChainedDelivery is not null)
                        AttachReviewedChainedVideo(reply, video, reviewedChainedDelivery);
                    else
                    {
                        byte[] bytes = Convert.FromBase64String(video.Base64Data);
                        // Only ordinary videos reach this destination; scoped clips use managed receipt storage above.
                        string outputFolder = string.IsNullOrWhiteSpace(settings.GeneratedVideosFolder)
                            ? AppPaths.GeneratedVideosDir : settings.GeneratedVideosFolder;
                        if (StorageQuotaService.IsManagedPath(outputFolder)) StorageQuotaService.EnsureCapacity(bytes.LongLength);
                        Directory.CreateDirectory(outputFolder);
                        string extension = video.MediaType == "video/webm" ? ".webm" : ".mp4";
                        string path = Path.Combine(outputFolder, Guid.NewGuid().ToString("N") + extension);
                        File.WriteAllBytes(path, bytes);
                        if (characterVideo && reply.CharacterStorySceneId != null)
                            reply.CharacterReferenceDigest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));
                        ChatMediaJobReconciler.ApplyCompleted(reply, new ChatAttachment
                        {
                            FileName = video.FileName, LocalPath = path,
                            MediaType = video.MediaType, SizeBytes = bytes.LongLength
                        }, reply.MediaJobId ?? Guid.NewGuid().ToString("N"), T("Generated locally · ", "Generato localmente · ") + video.Width + "×" + video.Height
                            + " · " + video.DurationSeconds.ToString("0.0") + "s · " + video.Fps
                            + " fps · " + video.Steps + " steps · seed " + video.Seed);
                    }
                }
                else if (route == RouteKind.ImageEdit)
                {
                    cts.Token.ThrowIfCancellationRequested();
                    if (!ReferenceEquals(turnConversation, Conversation))
                        throw new OperationCanceledException(cts.Token);
                    ChatMessage request = turnConversation.Messages.Last(m => m.Role == "user");
                    bool characterEdit = request.CharacterReferenceAction == ChatCharacterReferencePolicy.Edit;
                    ChatAttachment? sourceAttachment = characterEdit
                        ? ChatCharacterReferencePolicy.IsOwnedBy(Conversation, request)
                            ? ChatCharacterReferencePolicy.SingleImage(request.Attachments, CharacterImageLimit) : null
                        : request.Attachments?.FirstOrDefault(a =>
                            a.MediaType != null && a.MediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase)
                            && !string.IsNullOrWhiteSpace(a.LocalPath) && File.Exists(a.LocalPath));
                    if (sourceAttachment == null || (characterEdit && !IsManagedCharacterImage(sourceAttachment)))
                    {
                        reply.Content = T("I need an attached image to edit - attach one and describe the change.", "È necessaria un'immagine allegata da modificare: allegala e descrivi la modifica.");
                        reply.IsError = true;
                    }
                    else if (!characterEdit && CutoutPhrasing.IsBackgroundRemoval(request.Content))
                    {
                        // "Remove the background" / "rimuovi lo sfondo" is a cutout (transparent PNG), not a diffusion edit.
                        Status = T("Removing the background locally…", "Rimozione dello sfondo localmente…");
                        RaiseState();
                        PaRuX.Contracts.MediaAsset cutout = await CutoutClient.Current.RemoveAsync(sourceAttachment.LocalPath, cts.Token).ConfigureAwait(false);
                        AppSettings cutoutSettings = SettingsStore.Current.Data;
                        string cutoutPath = await CutoutClient.SaveAsync(cutout,
                            string.IsNullOrWhiteSpace(cutoutSettings.GeneratedImagesFolder) ? null : cutoutSettings.GeneratedImagesFolder,
                            cts.Token).ConfigureAwait(false);
                        ChatMediaJobReconciler.ApplyCompleted(reply, new ChatAttachment
                        {
                            FileName = cutout.FileName, LocalPath = cutoutPath,
                            MediaType = cutout.MediaType, SizeBytes = new FileInfo(cutoutPath).Length
                        }, reply.MediaJobId ?? Guid.NewGuid().ToString("N"),
                        T("Background removed locally · ", "Sfondo rimosso localmente · ") + "BiRefNet-lite · " + cutout.Width + "×" + cutout.Height + " · transparent PNG");
                        Persist();
                    }
                    else
                    {
                        Status = T("Editing your image locally…", "Modifica dell'immagine in corso localmente…");
                        RaiseState();
                        string sourceBase64 = characterEdit
                            ? await ChatCharacterReferencePolicy.ReadSourceAsync(sourceAttachment, request.CharacterReferenceDigest, CharacterImageLimit, cts.Token).ConfigureAwait(false)
                            : Convert.ToBase64String(await File.ReadAllBytesAsync(sourceAttachment.LocalPath, cts.Token).ConfigureAwait(false));
                        if (characterEdit && !ReferenceEquals(turnConversation, Conversation))
                            throw new OperationCanceledException(cts.Token);
                        var mediaProgress = new Progress<PaRuX.Contracts.MediaJobStatus>(job =>
                        {
                            if (job.Status == "completed")
                            {
                                Status = T("Saving edited image locally…", "Salvataggio dell'immagine modificata localmente…");
                                RaiseState();
                                return;
                            }
                            string eta = job.EtaSeconds.HasValue ? " · ETA ~" + job.EtaSeconds.Value + "s" : string.Empty;
                            Status = job.Stage + " · " + job.ProgressPercent + "%" + eta;
                            RaiseState();
                        });
                        double? strength = characterEdit ? null : TryParseStrength(request.Content);
                        PaRuX.Contracts.MediaAsset edited = await RunTrackedMediaJobAsync(reply, strength.HasValue ? "img2img" : "edit", false,
                            new PaRuX.Contracts.MediaJobRequest
                            {
                                Type = strength.HasValue ? "img2img" : "edit",
                                Prompt = characterEdit
                                    ? ChatCharacterReferencePolicy.RenderPrompt(request.Content)
                                    : request.Content,
                                SourceImageBase64 = sourceBase64, Seed = -1,
                                Strength = strength
                            }, mediaProgress, cts.Token, verifyBeforeCreate: requireSavedStoryDispatch).ConfigureAwait(false);

                        AppSettings settings = SettingsStore.Current.Data;
                        byte[] bytes = Convert.FromBase64String(edited.Base64Data);
                        string extension = edited.MediaType == "image/jpeg" ? ".jpg" : ".png";
                        // Keep batch stills in the managed folder so the next stage can verify them.
                        string outputFolder = storyCancellation.CanBeCanceled || string.IsNullOrWhiteSpace(settings.GeneratedImagesFolder)
                            ? AppPaths.GeneratedImagesDir : settings.GeneratedImagesFolder;
                        if (StorageQuotaService.IsManagedPath(outputFolder)) StorageQuotaService.EnsureCapacity(bytes.LongLength);
                        Directory.CreateDirectory(outputFolder);
                        string path = Path.Combine(outputFolder, Guid.NewGuid().ToString("N") + extension);
                        File.WriteAllBytes(path, bytes);
                        if (characterEdit)
                            reply.CharacterReferenceDigest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));
                        ChatMediaJobReconciler.ApplyCompleted(reply, new ChatAttachment
                        {
                            FileName = edited.FileName, LocalPath = path,
                            MediaType = edited.MediaType, SizeBytes = bytes.LongLength
                        }, reply.MediaJobId ?? Guid.NewGuid().ToString("N"),
                        T("Edited locally · ", "Modificato localmente · ") + edited.Width + "×" + edited.Height + " · seed " + edited.Seed
                        + (RouterService.RegionEditHint(request.Content) is { } regionHint ? "\n\n" + regionHint : string.Empty));
                    }
                }
                else if (route == RouteKind.Music)
                {
                    ChatMessage request = Conversation.Messages.Last(m => m.Role == "user");
                    Status = T("Composing your music locally…", "Composizione della musica in corso localmente…");
                    RaiseState();
                    PaRuX.Contracts.MediaAsset song = await MusicClient.Current.GenerateAsync(new PaRuX.Contracts.MusicGenerateRequest
                    {
                        Prompt = request.Content, WriteLyrics = true, Language = MediaPhrasing.GuessLanguage(request.Content),
                        DurationSeconds = 45, Seed = -1
                    }, cts.Token).ConfigureAwait(false);
                    string songPath = await MusicClient.SaveAsync(song, cts.Token).ConfigureAwait(false);
                    ChatMediaJobReconciler.ApplyCompleted(reply, new ChatAttachment
                    {
                        FileName = song.FileName, LocalPath = songPath, MediaType = song.MediaType, SizeBytes = new FileInfo(songPath).Length
                    }, reply.MediaJobId ?? Guid.NewGuid().ToString("N"),
                    T("Composed locally · ", "Composto localmente · ") + "ACE-Step 1.5 · "
                        + T("FLAC metadata: ≈", "Metadati FLAC: ≈") + song.DurationSeconds.ToString("0.#") + " s · seed " + song.Seed);
                    Persist();
                }
                else if (route == RouteKind.PrintableModel)
                {
                    ChatMessage request = turnConversation.Messages.Last(m => m.Role == "user");
                    string? submittedRevision = request.PrintableRevisionTargetId is null ? null : request.Content;
                    var holeRetryInputs = ChatPrintableRevisionPolicy.CaptureHoleRetryInputs(turnConversation, request);
                    var revisionSource = submittedRevision is null ? null :
                        ChatPrintableRevisionPolicy.CaptureRevisionSource(turnConversation, printableVisit, request, reply);
                    Status = request.PrintableRevisionTargetId == null
                        && PrintableReferencePhrasing.TryParse(request.Content, out _)
                        ? T("Building the printable shape from your measurements…", "Creazione della forma stampabile dalle tue misure…")
                        : T("Designing your 3D object locally… this can take a few minutes.",
                            "Progettazione dell'oggetto 3D in corso localmente… può richiedere qualche minuto.");
                    RaiseState();
                    bool OwnsRevisionVisit() => ReferenceEquals(turnConversation, Conversation)
                        && ConversationRevision == printableVisit && !turnConversation.IsIncognito;
                    bool RevisionCurrent() => revisionSource?.Matches(Conversation, ConversationRevision) == true;
                    LocalAiException RevisionRetired(bool leftUnlinked = false) => new(leftUnlinked ? T(
                        "The STL revision was not attached because its source or request changed. Its new files were left unlinked.",
                        "La revisione STL non è stata allegata perché l’originale o la richiesta sono cambiati. I nuovi file non sono stati collegati.") : T(
                        "The selected STL or request changed. No revision was attached to this chat.",
                        "Lo STL selezionato o la richiesta sono cambiati. Non è stata allegata alcuna revisione a questa chat."));
                    PaRuX.Contracts.PrintableModelResponse model =
                        await DesignOrRevisePrintableAsync(request, revisionSource, submittedRevision is not null, cts.Token)
                            .ConfigureAwait(false);
                    if (submittedRevision is not null && !OwnsRevisionVisit()) return;
                    if (revisionSource is not null && !RevisionCurrent()) throw RevisionRetired();
                    if (!string.IsNullOrEmpty(model.ErrorCode))
                    {
                        reply.Content = model.ErrorCode switch
                        {
                            "needs_larger_model" => T(model.Error, "Per progettare oggetti stampabili serve un modello locale compatibile più grande (circa 9 GB o più). Cerca le opzioni nel Model Hub e riprova."),
                            "model_unavailable" => T(model.Error, "Il modello locale non ha finito il progetto in tempo o non è in esecuzione. Riprova, o descrivi un oggetto più semplice."),
                            "not_printable" when request.PrintableRevisionTargetId != null => T(model.Error,
                                "La modifica non rientra nei limiti del modello stampabile. Lo STL precedente è rimasto invariato."),
                            "invalid_recipe" => T(model.Error, "La geometria selezionata non è più disponibile in questa chat. Seleziona un altro STL."),
                            "hole_position_required" => T(model.Error,
                                "Non è stato possibile verificare materiale pieno e spazio sufficiente nella posizione richiesta. Lo STL originale è rimasto invariato."),
                            "hole_verification_failed" => T(model.Error,
                                "Apertura, rimozione del materiale o misure esterne non verificate. Lo STL originale non è cambiato."),
                            "not_printable" => T(model.Error, "Il modello non ha prodotto un oggetto stampabile. Riprova descrivendo la forma e le misure."),
                            _ => model.Error
                        };
                        reply.IsError = true;
                        if (!cts.IsCancellationRequested && ReferenceEquals(turnConversation, Conversation)
                            && ChatPrintableRevisionPolicy.RememberHolePositionRefusal(turnConversation, request, reply, model, holeRetryInputs))
                            reply.Content += "\n\n" + T(
                                "To retry the same diameter on the original STL, give both coordinates, for example: X=0 Y=-25 mm.",
                                "Per riprovare con lo stesso diametro sullo STL originale, indica entrambe le coordinate, ad esempio: X=0 Y=-25 mm.");
                    }
                    else
                    {
                        cts.Token.ThrowIfCancellationRequested();
                        if (!ReferenceEquals(turnConversation, Conversation)) return;
                        if (revisionSource is not null && !await revisionSource.VerifyAsync(RevisionCurrent,
                            VerifyPrintableRevisionFileAsync, cts.Token).ConfigureAwait(false))
                            throw RevisionRetired();
                        (string stlPath, string previewPath, string stlSha256) saved;
                        try
                        {
                            saved = await PrintableModelClient.SaveAsync(model, cts.Token,
                                revisionSource is null ? null : RevisionCurrent,
                                revisionSource is null ? null : () => revisionSource.VerifyAsync(RevisionCurrent,
                                    VerifyPrintableRevisionFileAsync, cts.Token)).ConfigureAwait(false);
                        }
                        catch (PrintableModelClient.RevisionStageRetiredException retired)
                        {
                            if (!OwnsRevisionVisit()) return;
                            throw RevisionRetired(retired.LeftUnlinked);
                        }
                        var (stlPath, previewPath, stlSha256) = saved;
                        if (revisionSource is not null && (!RevisionCurrent() || cts.IsCancellationRequested))
                        {
                            // Stage ownership ended on return. Do not delete a path that may
                            // no longer be ours or attach an output to a retired source.
                            if (!OwnsRevisionVisit()) return;
                            throw RevisionRetired(leftUnlinked: true);
                        }
                        if (model.RecipeJson is { Length: > 0 and <= PrintableHeightRevision.MaximumRecipeCharacters })
                        {
                            ConversationBranching.EnsureMessageId(reply);
                            reply.PrintableRecipeJson = model.RecipeJson;
                            reply.PrintableStlSha256 = stlSha256;
                            reply.PrintableRecipeOwnerId = turnConversation.Id;
                        }
                        string jobId = Guid.NewGuid().ToString("N");
                        reply.Attachments.Add(new ChatAttachment
                        {
                            FileName = Path.GetFileName(previewPath), LocalPath = previewPath, MediaType = "image/png",
                            SizeBytes = new FileInfo(previewPath).Length
                        });
                        string size = FormattableString.Invariant($"{model.WidthMm:0.#} × {model.DepthMm:0.#} × {model.HeightMm:0.#} mm · {model.VolumeCm3:0.#} cm³");
                        ChatMediaJobReconciler.ApplyCompleted(reply, new ChatAttachment
                        {
                            FileName = Path.GetFileName(stlPath), LocalPath = stlPath, MediaType = "model/stl",
                            SizeBytes = new FileInfo(stlPath).Length
                        }, jobId, "**" + model.Title + "** · " + size + "\n\n" + model.Use + "\n\n"
                            + (model.NeedsSupports
                                ? T("Turn on supports in your slicer: parts of it overhang.", "Attiva i supporti nello slicer: alcune parti sporgono.")
                                : T("It should print without supports.", "Dovrebbe stampare senza supporti."))
                            + " " + (submittedRevision != null
                                ? ChatPrintableRevisionPolicy.DescribeCompletedRevision(submittedRevision, T)
                                    + " " + T("Inspect the new STL in your slicer before printing.",
                                        "Controlla il nuovo STL nello slicer prima di stampare.")
                                : model.GenerationKind == "reference_template"
                                    ? T("Built from a parametric reference shape. Check the actual fit in your slicer before printing.",
                                        "Creato da una forma parametrica di riferimento. Controlla le misure nello slicer prima di stampare.")
                                    : T("It was designed by a local AI: check shape and sizes in the preview and in your slicer before printing.",
                                        "È progettato da un'AI locale: controlla forma e misure nell'anteprima e nello slicer prima di stampare."))
                            + "\n\n" + T("STL file: ", "File STL: ") + stlPath
                            + (string.IsNullOrEmpty(model.ModelFile) ? string.Empty : "\n" + T("Model: ", "Modello: ") + model.ModelFile));
                    }
                    Persist();
                }
                else if (route != RouteKind.Image)
                {
                    if (route == RouteKind.Vision)
                    {
                        Status = T("Analyzing visual media locally…", "Analisi dei contenuti visivi in corso localmente…");
                        RaiseState();
                    }
                    cts.Token.ThrowIfCancellationRequested();
                    if (!ReferenceEquals(turnConversation, Conversation)) throw new OperationCanceledException();
                    var history = turnConversation.Messages.Where(m => !ReferenceEquals(m, reply)).ToList();
                    bool incognito = turnConversation.IsIncognito;
                    string? forcedSkillId = incognito ? null : oneShotSkillId ?? ForcedSkillId;
                    // Streamed text is appended to the message's own lazy builder (no per-token full-string copy);
                    // "fresh" means the next fragment starts the reply over (first attempt, or after a consent retry).
                    bool replyContentFresh = true;
                    bool reasoningFresh = true;
                    bool computerUseConsent = false;
                    bool computerUseDeclined = false;
                    string? modalityTask = turnUser?.Content;
                    // The intent step already knows this is a Computer Use request: ask before anything is sent.
                    if (!incognito && ModalityIntent.IsComputerUse(modalityTask))
                    {
                        Status = T("Waiting for your Computer Use decision…", "In attesa della tua decisione per Computer Use…");
                        RaiseState();
                        computerUseConsent = await AskComputerUseConsentAsync(turnUser, modalityTask, turnConversation, computerUseTurnRevision, cts.Token).ConfigureAwait(false);
                        computerUseDeclined = !computerUseConsent;
                        Status = null;
                        RaiseState();
                    }
                    if (computerUseDeclined)
                    {
                        reply.Content = T("Computer Use was not started because you did not approve it.", "Computer Use non avviato: autorizzazione non concessa.");
                    }
                    else
                    for (int attempt = 0; ; attempt++)
                    {
                    try
                    {
                    cts.Token.ThrowIfCancellationRequested();
                    if (!ReferenceEquals(turnConversation, Conversation) || !OwnsDictationTurn())
                        throw new OperationCanceledException();
                    if (computerUseConsent && !OwnsComputerUseConsentTurn(turnUser, modalityTask, turnConversation,
                        computerUseTurnRevision, cts.Token)) throw new OperationCanceledException();
                    await ChatClient.Current.StreamAsync(
                        history,
                        RouterService.SystemPrompt(route, incognito: incognito) ?? string.Empty,
                        fragment =>
                        {
                            if (replyContentFresh) { reply.Content = string.Empty; replyContentFresh = false; }
                            reply.AppendContent(fragment);
                            checkpoint?.OnFragment();
                            Action<ChatMessage>? upd = MessageUpdated;
                            if (upd != null) upd(reply);
                        },
                        () =>
                        {
                            reply.SwitchedToUncensored = true;
                            Action<ChatMessage>? upd = MessageUpdated;
                            if (upd != null) upd(reply);
                        },
                        sources =>
                        {
                            reply.RagSources = sources;
                            Action<ChatMessage>? upd = MessageUpdated;
                            if (upd != null) upd(reply);
                        },
                        (displayName, mode) =>
                        {
                            if (mode == "auto" && string.Equals(displayName, "General", StringComparison.OrdinalIgnoreCase)) return;
                            reply.SkillUsed = displayName + (mode == "forced" ? " (forced)" : mode == "slash" ? " (/" + displayName.ToLowerInvariant() + ")" : string.Empty);
                            Action<ChatMessage>? upd = MessageUpdated;
                            if (upd != null) upd(reply);
                        },
                        forcedSkillId,
                        reasoningFragment =>
                        {
                            if (reasoningFresh) { reply.Reasoning = string.Empty; reasoningFresh = false; }
                            reply.AppendReasoning(reasoningFragment);
                            checkpoint?.OnFragment();
                            Action<ChatMessage>? upd = MessageUpdated;
                            if (upd != null) upd(reply);
                        },
                        route == RouteKind.ChatFast,
                        cts.Token,
                        detail => contextCompactedDetail = detail,
                        forcedModelRoute: forcedModelRoute,
                        onProvenance: provenance =>
                        {
                            reply.ModelId = provenance.ModelId;
                            reply.Provider = provenance.Provider;
                            reply.Locality = provenance.Locality;
                            reply.FallbackReason = provenance.FallbackReason;
                            reply.ManualLock = provenance.ManualLock;
                            reply.VerifiedSelection = provenance.VerifiedSelectionRoute is { } selection
                                ? (turnConversation, selection) : null;
                            Action<ChatMessage>? upd = MessageUpdated;
                            if (upd != null) upd(reply);
                        },
                        computerUseConsent: computerUseConsent,
                        onComputerUseHandoff: task => computerUseHandoffTask = string.IsNullOrWhiteSpace(task) ? modalityTask : task,
                        onUsage: usage =>
                        {
                            reply.Usage = usage;
                            Action<ChatMessage>? upd = MessageUpdated;
                            if (upd != null) upd(reply);
                        }, incognito: incognito).ConfigureAwait(false);
                    break;
                    }
                    catch (ModalityRefusalException refused)
                        when (!incognito && refused.Refusal.Code == ModalityRefusalPresenter.ConsentRequired && !computerUseConsent && attempt == 0)
                    {
                        // Core asked for consent the intent step did not foresee. Ask once; resend only on an explicit yes.
                        computerUseConsent = await AskComputerUseConsentAsync(turnUser, modalityTask, turnConversation, computerUseTurnRevision, cts.Token).ConfigureAwait(false);
                        if (!computerUseConsent)
                        {
                            reply.Content = T("Computer Use was not started because you did not approve it.", "Computer Use non avviato: autorizzazione non concessa.");
                            break;
                        }
                        replyContentFresh = true;
                        reasoningFresh = true;
                    }
                    }
                }

                if (reply.Content.Length == 0)
                {
                    // An empty reply is almost never the model "having nothing to say": when the
                    // Core had to compact the turn, or could not fit it at all, it says exactly why.
                    // Repeating that beats the bare notice, which left a user with no way to tell a
                    // model quirk from a window too small to hold their question.
                    reply.Content = contextCompactedDetail == null
                        ? T("_The model returned an empty response._", "_Il modello ha restituito una risposta vuota._")
                        : T("_The model returned an empty response. ", "_Il modello ha restituito una risposta vuota. ") + contextCompactedDetail.TrimEnd('.') + "._";
                }
            }
            catch (StoryMediaException ex) when (requireSavedStoryDispatch is not null
                && ex.Code == "story_selection_retired" && string.IsNullOrEmpty(reply.MediaJobId))
            {
                // This refusal is local and precedes a job receipt. Do not
                // turn it into a generic recoverable/retryable media failure.
                ChatMediaJobReconciler.MarkStoryboardUnconfirmed(reply, StoryRenderSelectionRetiredNotice());
                throw; // Let the batch stop; its finally still releases the turn.
            }
            catch (OperationCanceledException) when (ChatMediaJobReconciler.NeedsReconcile(reply))
            {
                ChatMediaJobReconciler.ApplyCancelled(reply);
            }
            catch (LocalAiException ex) when (ChatMediaJobReconciler.NeedsReconcile(reply))
            {
                ChatMediaJobReconciler.ApplyFailure(reply, ex.Message);
            }
            catch (Exception ex) when (ChatMediaJobReconciler.NeedsReconcile(reply) && ex is not OperationCanceledException)
            {
                Log.Write("Chat media turn failed: " + ex);
                ChatMediaJobReconciler.ApplyFailure(reply, ex.Message);
            }
            catch (OperationCanceledException) when (checkpoint != null)
            {
                reply.TextInterruption = "cancelled";
            }
            catch (LocalAiException ex) when (checkpoint != null)
            {
                if (!turnConversation.IsIncognito) Log.Write("Text generation interrupted: " + ex.Message);
                reply.TextInterruption = "failed";
                if (reply.Content.Length == 0 && reply.Reasoning.Length == 0)
                {
                    reply.Content = ex.Message;
                    reply.IsError = true;
                }
            }
            catch (Exception ex) when (checkpoint != null)
            {
                if (!turnConversation.IsIncognito) Log.Write("Text generation interrupted: " + ex);
                reply.TextInterruption = "failed";
                if (reply.Content.Length == 0 && reply.Reasoning.Length == 0)
                {
                    reply.Content = T("The response could not be completed.", "Non è stato possibile completare la risposta.");
                    reply.IsError = true;
                }
            }
            catch (OperationCanceledException)
            {
                if (reply.Content.Length == 0)
                {
                    reply.Content = T("_Stopped._", "_Interrotto._");
                    reply.IsError = true;
                }
                else
                {
                    reply.Content += "\n\n" + T("_Stopped._", "_Interrotto._");
                }
            }
            catch (LocalAiException ex)
            {
                reply.Content = ex.Message;
                reply.IsError = true;
            }
            catch (Exception ex)
            {
                Log.Write("Chat turn failed: " + ex);
                reply.Content = T("Something went wrong talking to the local model: ", "Si è verificato un errore durante la comunicazione con il modello locale: ") + ex.Message;
                reply.IsError = true;
            }
            finally
            {
                reply.IsStreaming = false;
                IsBusy = false;
                Status = null;
                _cts = null;
                try { cts.Dispose(); } catch { }

                Action<ChatMessage>? upd = MessageUpdated;
                bool numberedPinnedVideo = ownsNumberedVideoInput is not null || turnUser?.CharacterReferenceIndex is not null && pinsVideo;
                bool exactNumberedVisit = ReferenceEquals(turnConversation, Conversation) && turnConversationRevision == ConversationRevision;
                if (numberedPinnedVideo && reply.MediaJobState != ChatMediaJobReconciler.Completed)
                    reply.MediaProgressStage = ChatCharacterReferencePolicy.UnconfirmedPinnedVideoStage;
                if (upd != null && (!numberedPinnedVideo || exactNumberedVisit)
                    && (!scopedStoryboardTailHandled || (ReferenceEquals(turnConversation, Conversation)
                    && ConversationRevision == computerUseTurnRevision))) upd(reply);
                if (ReferenceEquals(turnConversation, Conversation))
                {
                    if (!scopedStoryboardTailHandled && !numberedPinnedVideo) PersistConversation(turnConversation, localCheckpoint: false);
                    else if (scopedStoryboardTailCommitted && ConversationRevision == computerUseTurnRevision)
                        ConversationPersisted?.Invoke();
                }
                RaiseState();
            }

            if (!turnConversation.IsIncognito && computerUseHandoffTask != null && !cts.IsCancellationRequested &&
                !reply.IsError && reply.TextInterruption == null && ReferenceEquals(turnConversation, Conversation))
            {
                // Consent was given in this turn (the request carried ComputerUseConsent), so the run holds an explicit
                // per-task approval. The agent itself still refuses when Gaming mode is active or the input gate is taken.
                await RunPreauthorizedComputerAgentAsync(computerUseHandoffTask, taskConsent: true, originalUserGoal: lastUserContent).ConfigureAwait(false);
            }
        }
    }
}
