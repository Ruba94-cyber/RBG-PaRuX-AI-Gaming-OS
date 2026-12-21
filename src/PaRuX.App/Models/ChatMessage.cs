using System;
using System.Collections.Generic;
using System.Text;

namespace PaRuX.Models
{
    public sealed record StoryStillReuseReceipt(string AttachmentId, string MediaJobId, string Sha256, string PathSha256);

    internal sealed record LocalTextStoryboardReviewNotice(string OwnerId, long Visit, string ScopeId, string ActivationId, string DraftSha256, string Content);

    public sealed record StoryTextHandoffReceipt(string TextScopeId, string TextActivationId, string PinMessageId, string PinSha256, string DraftSha256);

    public sealed record StoryNarrationReceipt(string AssetId, string Sha256, long SizeBytes, int Frames, int SampleRate, int Channels);
    public sealed record PinnedVideoGenerationRequest(int Version, string ChatId, string PinId, string RequestId,
        string ReplyId, string SourceId, string SourceSha256, string PromptSha256,
        int Width, int Height, double DurationSeconds, int Fps, int Steps, long Seed,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        int? ReferenceNumber = null,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        string? ReferenceSetSha256 = null);

    internal sealed record ChainedVideoPeerEvidence(int ProcessId, long ProcessStartUtcTicks, long BootstrapUtcTicks,
        string Endpoint, string ImagePath, string BootstrapPath);

    internal sealed record ChainedVideoImageReceipt(long Visit, string ChatId, string RequestId, string ReplyId,
        string AttachmentId, string ImageJobId, string MediaType, string PathSha256, string ImageSha256, string PromptSha256, long SizeBytes,
        string? PriorConfirmedFailureJobId = null, ChainedVideoPeerEvidence? PriorFailurePeer = null);

    public sealed record PrintableHoleRetryReceipt(string RequestId, string TargetId, string SourceSha256, string InputsSha256);

    internal sealed record LocalChatComputerUseOutcome(Guid AttemptId, string ResultJson)
    {
        // This is transient write admission evidence, never a persisted or synchronized field.
        internal string? CompletedReplyScope { get; init; }
    }

    public class ChatMessage
    {
        /// <summary>"user" | "assistant" | "system"</summary>
        public string Role { get; set; } = "user";

        private readonly StreamingText _content = new StreamingText();
        private readonly StreamingText _reasoning = new StreamingText();

        /// <summary>Reply text. While streaming, fragments go through <see cref="AppendContent"/> and the
        /// string is only materialised when something reads it (once per UI flush, not once per token).</summary>
        public string Content { get => _content.Value; set => _content.Value = value ?? string.Empty; }

        /// <summary>Appends a streamed fragment without copying the whole reply (amortised O(1)).</summary>
        public void AppendContent(string fragment) => _content.Append(fragment);

        /// <summary>Appends a streamed reasoning fragment (see <see cref="AppendContent"/>).</summary>
        public void AppendReasoning(string fragment) => _reasoning.Append(fragment);

        /// <summary>Stable id assigned lazily (ConversationBranching.EnsureMessageId) so a branch can reference its fork point.
        /// Null in documents saved before branching existed.</summary>
        public string? MessageId { get; set; }

        /// <summary>Device-local execution evidence stored outside the synchronized Chat document.</summary>
        [System.Text.Json.Serialization.JsonIgnore]
        internal LocalChatComputerUseOutcome? LocalComputerUseReceipt { get; set; }

        /// <summary>Chain-of-thought text from a reasoning model's reasoning_content stream
        /// (DeepReasoning route, --reasoning auto on the server). Empty for routes/models that
        /// don't emit it. Rendered separately from Content, in a collapsible panel.</summary>
        public string Reasoning { get => _reasoning.Value; set => _reasoning.Value = value ?? string.Empty; }

        public List<ChatAttachment> Attachments { get; set; } = new List<ChatAttachment>();

        /// <summary>Local visual-character control or media turn. Never part of model chat history.</summary>
        public string? CharacterReferenceAction { get; set; }

        /// <summary>Only the owning conversation may resolve this pin or replay the captured reference.</summary>
        public string? CharacterReferenceOwnerId { get; set; }

        /// <summary>SHA-256 of the local image explicitly captured for this pin or edit.</summary>
        public string? CharacterReferenceDigest { get; set; }

        /// <summary>Local ordered reference-set receipts, never sent as model chat context.</summary>
        public List<string>? CharacterReferenceDigests { get; set; }

        /// <summary>The one-based active image in the reference set, when a set was explicitly pinned.</summary>
        public int? CharacterReferenceIndex { get; set; }

        /// <summary>Ordered pin metadata observed by an explicit one-use numbered video command; not a media or route receipt.</summary>
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public string? CharacterReferenceSetSha256 { get; set; }

        /// <summary>Local storyboard scene identity; never sent as model chat context.</summary>
        public string? CharacterStorySceneId { get; set; }

        /// <summary>Opaque Core storyboard scope for desktop-owned scene video jobs.</summary>
        public string? CharacterStoryScopeId { get; set; }

        // A live read-only outline notice, not serialized or transferable across visits.
        [System.Text.Json.Serialization.JsonIgnore]
        internal LocalTextStoryboardReviewNotice? TextStoryboardReviewOrigin { get; set; }

        /// <summary>Exact local-origin link between the two separate saved storyboard scopes.</summary>
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public StoryTextHandoffReceipt? CharacterStoryTextHandoff { get; set; }

        /// <summary>The exact activation closed by this marker, or the exact close consumed by a reopen.</summary>
        public string? CharacterStoryLifecycleParentId { get; set; }

        /// <summary>Exact local removal event targeted by an undo, not shown in the chat bubble.</summary>
        public string? CharacterStoryRemovalId { get; set; }

        /// <summary>Exact local move event targeted by an undo, not shown in the chat bubble.</summary>
        public string? CharacterStoryMoveId { get; set; }
        public StorySceneSwapReceipt? CharacterStorySwap { get; set; }

        /// <summary>The reviewed anchor position and revision for an atomic storyboard insertion.</summary>
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public StorySceneInsertionReceipt? CharacterStoryInsertion { get; set; }

        /// <summary>Exact prompt edit targeted by a text-only undo, never a new media authority.</summary>
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public string? CharacterStoryPromptEditId { get; set; }

        /// <summary>Exact previous full revision explicitly retaining its still lineage after a motion-only edit.</summary>
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public string? CharacterStoryStillParentRevisionId { get; set; }

        /// <summary>Local receipt for the exact still selected when an explicit motion-only edit was saved.</summary>
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public StoryStillReuseReceipt? CharacterStoryStillReuseReceipt { get; set; }

        /// <summary>Exact current character pin that admitted an explicit cross-scene still association.</summary>
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public string? CharacterStoryStillAdoptionPinId { get; set; }

        /// <summary>Opaque local story WAV evidence. The filename, source path and samples are not part of history.</summary>
        public StoryNarrationReceipt? CharacterStoryNarration { get; set; }

        /// <summary>The exact requested parameters saved with this chat turn, not a result or model attestation.</summary>
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public PinnedVideoGenerationRequest? PinnedVideoGeneration { get; set; }

        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public PaRuX.Contracts.ComicStoryDraft? ComicStory { get; set; }

        /// <summary>Exact fields in a local atomic text revision, or its inverse. Not media authorization.</summary>
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public int? ComicStoryBatchFields { get; set; }

        /// <summary>Optional local managed text backend observed for this exact comic reply.</summary>
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public string? ComicTextRuntimeBackend { get; set; }

        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public PaRuX.Contracts.ComicTextRoleReceipt? ComicTextRoles { get; set; }

        /// <summary>Optional presentation evidence for the exact saved comic reply.</summary>
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public string? ComicTextSelection { get; set; }

        /// <summary>Bounded numeric geometry of a successfully saved local STL, never sent as chat prompt text.</summary>
        public string? PrintableRecipeJson { get; set; }
        /// <summary>Local receipt for the exact STL bytes produced from this recipe; not prompt content.</summary>
        public string? PrintableStlSha256 { get; set; }
        /// <summary>Conversation to which this generated geometry or targeted revision belongs.</summary>
        public string? PrintableRecipeOwnerId { get; set; }
        /// <summary>Exact earlier assistant message selected for this user revision turn.</summary>
        public string? PrintableRevisionTargetId { get; set; }
        /// <summary>Exact local request and source evidence for one refused hole placement.</summary>
        public PrintableHoleRetryReceipt? PrintableHoleRetry { get; set; }

        /// <summary>Route label recorded for user turns, e.g. "Fast". Null for assistant turns.</summary>
        public string? Route { get; set; }

        public DateTime TimestampUtc { get; set; } = DateTime.UtcNow;

        /// <summary>True while this message is still being streamed. Text checkpoints persist this flag until completion.</summary>
        public bool IsStreaming { get; set; }

        /// <summary>Stable identity of a checkpointed text generation; absent for older replies and media/agent jobs.</summary>
        public string? TextGenerationId { get; set; }

        /// <summary>Null for a completed reply; cancelled, failed or restart for incomplete text. Never part of model content.</summary>
        public string? TextInterruption { get; set; }

        public bool RecoverInterruptedText()
        {
            if (Role != "assistant" || !IsStreaming || string.IsNullOrEmpty(TextGenerationId)) return false;
            IsStreaming = false;
            TextInterruption = "restart";
            return true;
        }

        // A checkpoint is not a new conversation branch. Only the same
        // generation, with unchanged earlier turns and monotonic text, qualifies.
        public static bool IsTextCheckpointExtension(ChatMessage previous, ChatMessage next) =>
            previous.Role == "assistant" && next.Role == "assistant" &&
            !string.IsNullOrEmpty(previous.TextGenerationId) &&
            previous.TextGenerationId == next.TextGenerationId &&
            (previous.IsStreaming || previous.TextInterruption != null) &&
            next.Content.StartsWith(previous.Content, StringComparison.Ordinal) &&
            next.Reasoning.StartsWith(previous.Reasoning, StringComparison.Ordinal) &&
            (previous.Attachments?.Count ?? 0) == 0 && (next.Attachments?.Count ?? 0) == 0;

        /// <summary>Set when the turn failed, so the UI can style it as an error.</summary>
        public bool IsError { get; set; }

        /// <summary>Optional local action rendered below an assistant message.</summary>
        public string? ActionKind { get; set; }
        public string? ActionLabel { get; set; }
        public string? ActionPayload { get; set; }

        /// <summary>Set when the one-time "Allow once" approval on this card has been used. It is persisted with the
        /// conversation, so a re-opened conversation cannot replay the approval.</summary>
        public bool ActionConsumed { get; set; }

        /// <summary>Set when PaRuX auto-escalated this reply from Standard to Uncensored.</summary>
        public bool SwitchedToUncensored { get; set; }

        /// <summary>Reviewable local path for a native coding handoff. It is stored only in the
        /// owner's local conversation document; Core's remotely visible AgentTaskDto never contains
        /// workstation paths.</summary>
        public string? CodeWorkspacePath { get; set; }

        /// <summary>Durable Core task created by the native PaRuX coding handoff. Persisting the id
        /// lets a re-opened conversation reconnect to the same checkpoint/verifier/worktree instead
        /// of creating another disconnected coding session.</summary>
        public string? CodeTaskId { get; set; }

        /// <summary>File names of local documents RAG retrieved for this turn, for the source citation line.</summary>
        public List<string>? RagSources { get; set; }

        /// <summary>Server-reported skill that actually ran this turn (from the "skill_selected" SSE
        /// event), e.g. "Deep Research (forced)". Null when the default General skill ran in AUTO mode.</summary>
        public string? SkillUsed { get; set; }

        /// <summary>Model that produced an assistant reply, as Core reported it (a model file name or a remote model id).
        /// Null for user turns, for replies that never reached a model, and for conversations saved before this field.</summary>
        public string? ModelId { get; set; }

        /// <summary>Transient route basis from this live reply, never copied into saved history or forks.</summary>
        [System.Text.Json.Serialization.JsonIgnore]
        internal (Conversation Owner, PaRuX.Services.ChatModelRouteInfo Route)? VerifiedSelection { get; set; }

        internal PaRuX.Services.ChatModelRouteInfo? VerifiedSelectionFor(Conversation conversation) =>
            VerifiedSelection is { } selection && ReferenceEquals(selection.Owner, conversation)
                ? selection.Route : null;


        /// <summary>Token usage of this reply exactly as the model server reported it. Null when the server reported none
        /// (external provider, tool-using turn, older chats). Never estimated. Additive to saved conversations.</summary>
        public PaRuX.Intelligence.ChatTokenUsage? Usage { get; set; }

        /// <summary>True when the model was chosen via a manual lock rather than auto routing.</summary>
        public bool ManualLock { get; set; }

        /// <summary>Provider that produced an assistant reply: "local" for PaRuX's managed runtime, otherwise the provider id.</summary>
        public string? Provider { get; set; }

        /// <summary>"local" or "remote": where Core ran the reply. Null when Core did not report it.</summary>
        public string? Locality { get; set; }

        /// <summary>Why the reply did not run on the route first requested, when Core reported a fallback. Null otherwise.</summary>
        public string? FallbackReason { get; set; }

        /// <summary>"up" | "down" | null. User feedback on an assistant reply.</summary>
        public string? FeedbackRating { get; set; }

        /// <summary>Optional short tags alongside a rating, e.g. "Too verbose", "Wrong tool".</summary>
        public List<string> FeedbackTags { get; set; } = new();

        /// <summary>Explicitly marked by the user as worth keeping for a future training dataset.</summary>
        public bool TrainingCandidate { get; set; }

        // ---- Inline media job state (additive: chats saved before these fields load with all-null/false). ----

        /// <summary>Server media job id of the step this reply is currently waiting on or last ran.</summary>
        public string? MediaJobId { get; set; }

        /// <summary>"image" | "video" | "edit" | "img2img" for the step in <see cref="MediaJobId"/>.</summary>
        public string? MediaJobKind { get; set; }

        /// <summary>"running" | "completed" | "failed" | "cancelled". Null for ordinary text replies.</summary>
        public string? MediaJobState { get; set; }

        /// <summary>Last failure text of the media job, shown with the Retry action.</summary>
        public string? MediaJobError { get; set; }

        /// <summary>Last server-reported progress, for a job re-attached after a restart.</summary>
        public int MediaProgressPercent { get; set; }

        public string? MediaProgressStage { get; set; }

        /// <summary>Optional seconds remaining reported by the local media engine.
        /// Null means there is no estimate; never fabricate one from progress
        /// percentages. Additive to old conversation JSON.</summary>
        public int? MediaEtaSeconds { get; set; }

        /// <summary>True while an image-then-video chat request still owes its video step.</summary>
        public bool MediaChainVideoPending { get; set; }
        // Same-visit Retry admission, never part of history/sync/backup or a branch.
        [System.Text.Json.Serialization.JsonIgnore]
        internal ChainedVideoImageReceipt? ChainedVideoImage { get; set; }
    }

    /// <summary>Thread-safe text holder: appends go to a StringBuilder, the string is built lazily and cached.</summary>
    internal sealed class StreamingText
    {
        private readonly object _gate = new object();
        private string _value = string.Empty;
        private StringBuilder? _builder;
        private bool _stale;

        public string Value
        {
            get
            {
                lock (_gate)
                {
                    if (_stale) { _value = _builder!.ToString(); _stale = false; }
                    return _value;
                }
            }
            set
            {
                lock (_gate) { _value = value; _builder = null; _stale = false; }
            }
        }

        public void Append(string fragment)
        {
            if (string.IsNullOrEmpty(fragment)) return;
            lock (_gate)
            {
                _builder ??= new StringBuilder(_value);
                _builder.Append(fragment);
                _stale = true;
            }
        }
    }
    public sealed record StorySceneInsertionReceipt(int Position, string AnchorRevision);
    public sealed record StorySceneSwapReceipt(int FirstPosition, int SecondPosition,
        string FirstRevision, string SecondSceneId, string SecondRevision);
}
