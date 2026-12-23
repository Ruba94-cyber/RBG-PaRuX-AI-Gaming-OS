using System.Text.Json.Serialization;

namespace PaRuX.Contracts;

public sealed class ChatCompletionRequest
{
    public string Model { get; set; } = "local-default";
    /// <summary>Optional exact model selected in Model Intelligence for this single desktop chat turn.</summary>
    public RouteRequest? ForcedModelRoute { get; set; }
    public List<ChatCompletionMessage> Messages { get; set; } = new();
    public bool Stream { get; set; } = true;
    /// <summary>Explicit non-retained text turn; only the dedicated incognito endpoint accepts it.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Incognito { get; set; }
    /// <summary>Hints that this is a simple interactive turn where first-token latency matters
    /// more than optional retrieval and tool discovery. The server still applies routing,
    /// persona, safety and the conversation messages supplied by the client.</summary>
    public bool PreferLowLatency { get; set; }
    /// <summary>Optional id of the server-synced persisted conversation this turn belongs to.
    /// Older clients omit it and keep the exact pre-existing behavior; when present, the Context
    /// Engine may include bounded recent history from that one conversation only.</summary>
    public string? ConversationId { get; set; }
    /// <summary>Document questions: when enabled the answer is grounded on the chosen folders with citations, or the chat says there is not enough information.</summary>
    public ChatDocumentScope? Documents { get; set; }
    /// <summary>Optional per-turn override for persisted conversation history. Null preserves the
    /// legacy behavior (include history when ConversationId is present); false is an explicit
    /// privacy/context opt-out for this request; true includes it when an id is available.</summary>
    public bool? IncludeConversationHistory { get; set; }
    /// <summary>Non-empty forces this skill id instead of AUTO routing. See SkillRouter.</summary>
    public string? SkillId { get; set; }
    /// <summary>Values for the forced skill's declared Parameters (e.g. Grill Me's difficulty/style/questions).</summary>
    public Dictionary<string, string> SkillParameters { get; set; } = new();
    /// <summary>
    /// LM Studio-style "edit and continue": when true, the final message in <see cref="Messages"/>
    /// must be role "assistant" (the client's user-edited text), and the provider is asked to
    /// resume generating from exactly that text rather than starting a fresh turn. Requires the
    /// PaRuX-managed local runtime - llama.cpp's continuation extension has no guaranteed
    /// equivalent on an arbitrary USER_MANAGED OpenAI-compatible endpoint.
    /// </summary>
    public bool ContinueFinalMessage { get; set; }
    /// <summary>OpenAI-compatible cap on generated tokens. Forwarded to the runtime; non-positive values are rejected with HTTP 400.</summary>
    [JsonPropertyName("max_tokens")]
    public int? MaxTokens { get; set; }
    /// <summary>OpenAI's newer name for <see cref="MaxTokens"/>; wins when both are supplied.</summary>
    [JsonPropertyName("max_completion_tokens")]
    public int? MaxCompletionTokens { get; set; }
    /// <summary>Sampling temperature (0..2). Forwarded when set, otherwise PaRuX's launch defaults apply.</summary>
    [JsonPropertyName("temperature")]
    public double? Temperature { get; set; }
    /// <summary>Nucleus sampling (0..1). Forwarded when set.</summary>
    [JsonPropertyName("top_p")]
    public double? TopP { get; set; }
    /// <summary>Sampling seed. Forwarded when set.</summary>
    [JsonPropertyName("seed")]
    public long? Seed { get; set; }
    /// <summary>Top-k sampling (0 disables). Forwarded when set; otherwise the model's launch default applies.</summary>
    [JsonPropertyName("top_k")]
    public int? TopK { get; set; }
    /// <summary>Min-p sampling (0..1). Forwarded when set.</summary>
    [JsonPropertyName("min_p")]
    public double? MinP { get; set; }
    /// <summary>llama.cpp/OpenAI-compatible template arguments. An explicit <c>enable_thinking</c> or
    /// <c>reasoning_effort</c> here outranks PaRuX's adaptive reasoning decision for this turn.</summary>
    [JsonPropertyName("chat_template_kwargs")]
    public System.Text.Json.JsonElement? ChatTemplateKwargs { get; set; }
    /// <summary>OpenAI-style top-level reasoning effort ("none"/"minimal"/"low"/"medium"/"high"). Explicit values outrank the adaptive decision.</summary>
    [JsonPropertyName("reasoning_effort")]
    public string? ReasoningEffort { get; set; }
    /// <summary>Optional id of a saved sampling preset. Unset sampling values are filled from it; values in the request win. An unknown id is a 400.</summary>
    [JsonPropertyName("preset_id")]
    public string? PresetId { get; set; }
    /// <summary>A stop string or an array of up to four stop strings (OpenAI shape). Forwarded when set.</summary>
    [JsonPropertyName("stop")]
    public System.Text.Json.JsonElement? Stop { get; set; }
    /// <summary>The client's explicit, per-request approval for Computer Use. Absent/false means a computer-use request is refused.</summary>
    public bool ComputerUseConsent { get; set; }
}

public sealed class ChatCompletionMessage
{
    public string Role { get; set; } = "user";
    public string Content { get; set; } = string.Empty;
    public List<ChatImageContent> Images { get; set; } = new();
    /// <summary>Audio attachments (additive). A user turn with audio is routed to the local speech engine, never to a text model.</summary>
    public List<ChatAudioContent> Audio { get; set; } = new();
}

public sealed class ChatAudioContent
{
    public string FileName { get; set; } = "audio.wav";
    public string MediaType { get; set; } = "audio/wav";
    public string Base64Data { get; set; } = string.Empty;
}

public sealed class ChatImageContent
{
    public string FileName { get; set; } = string.Empty;
    public string MediaType { get; set; } = "image/png";
    public string Base64Data { get; set; } = string.Empty;
}

public sealed class ServerHealth
{
    public string Status { get; set; } = "ok";
    /// <summary>Product version of the Server that answered (e.g. 4.4.0). Set by the Server; clients treat it as informational.</summary>
    public string Version { get; set; } = string.Empty;
    public bool ProviderReady { get; set; }
    public bool IncognitoChat { get; set; }
    public bool GamingMode { get; set; }
}

/// <summary>One thing to do next, and the measurement that says so.</summary>
public sealed class TrainingAdvice
{
    /// <summary>Lower runs first. Ordering is by what the evidence most supports, not by category.</summary>
    public int Priority { get; set; }

    /// <summary>Machine-readable kind: measure, speculative-decoding, latency, prompt-cache,
    /// evidence, prompt-first, adapter-candidate, no-training.</summary>
    public string Category { get; set; } = string.Empty;

    public string Title { get; set; } = string.Empty;
    public string Detail { get; set; } = string.Empty;

    /// <summary>The measurement this rests on, so the user can check it rather than trust it.</summary>
    public string Evidence { get; set; } = string.Empty;
}

public sealed class TrainingAdviceReport
{
    public string Workload { get; set; } = string.Empty;

    /// <summary>False when PaRuX has never benchmarked this model on this hardware, which is the
    /// one case where the honest advice is to measure before doing anything else.</summary>
    public bool HasMeasurement { get; set; }

    public List<TrainingAdvice> Advice { get; set; } = new();
}

/// <summary>A durable key another application uses to call PaRuX as an OpenAI or Ollama provider.</summary>
public sealed class ApiKeyInfo
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public DateTime CreatedUtc { get; set; }

    /// <summary>Null until the key is first used, so a user revoking keys can see which are dead.</summary>
    public DateTime? LastUsedUtc { get; set; }

    /// <summary>Whether the owner let this key call /v1/images/generations. Off by default.</summary>
    public bool AllowImageGeneration { get; set; }
}

/// <summary>The one and only time the plaintext key exists outside the caller's program.</summary>
public sealed class ApiKeyCreated
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public DateTime CreatedUtc { get; set; }

    /// <summary>Shown once. PaRuX keeps only a hash and cannot display this again.</summary>
    public string Key { get; set; } = string.Empty;
}

public sealed class ApiKeyCreateRequest
{
    public string Name { get; set; } = string.Empty;
}

public sealed class ApiKeyImageGenerationRequest
{
    public bool Enabled { get; set; }
}

/// <summary>The passphrase a browser presents to open a PaRuX session through a reverse proxy.</summary>
public sealed class WebSessionRequest
{
    public string Passphrase { get; set; } = string.Empty;
}

public sealed class WebSessionResponse
{
    public bool Authenticated { get; set; }

    /// <summary>Echoed back in the X-PaRuX-Csrf header on every state-changing request. Kept in the
    /// page's memory rather than a cookie, because the point of it is to be the half a cross-site
    /// attacker cannot reproduce.</summary>
    public string CsrfToken { get; set; } = string.Empty;
}

/// <summary>What Settings shows about the browser door, and what it can change.</summary>
public sealed class WebAccessStatus
{
    public bool Enabled { get; set; }
    public bool PassphraseSet { get; set; }
    public int ActiveSessions { get; set; }

    /// <summary>Where to point the reverse proxy, and what to open locally to check it works.</summary>
    public string LocalUrl { get; set; } = string.Empty;
}

/// <summary>Desktop owner's non-credential view of one browser sign-in.</summary>
public sealed class WebBrowserSessionSummary
{
    public string ManagementHandle { get; set; } = string.Empty;
    public DateTime IssuedUtc { get; set; }
    public DateTime LastSeenUtc { get; set; }
    /// <summary>Null outside Corporate mode. A role is not another authentication credential.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? EffectiveRole { get; set; }
    /// <summary>Only present for an existing role that the desktop owner can restrict.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? RestrictionRevision { get; set; }
}

public sealed class WebBrowserSessionInventory
{
    public const int MaximumSessions = 128;
    public List<WebBrowserSessionSummary> Sessions { get; set; } = new();
}

public sealed class WebBrowserSessionRevocationRequest
{
    public string ManagementHandle { get; set; } = string.Empty;
}

public sealed class WebBrowserSessionRestrictionRequest
{
    public string ManagementHandle { get; set; } = string.Empty;
    public string ExpectedRole { get; set; } = string.Empty;
    public string RestrictionRevision { get; set; } = string.Empty;
    public string TargetRole { get; set; } = string.Empty;
}

public sealed class WebAccessConfigRequest
{
    public bool? Enabled { get; set; }

    /// <summary>Null leaves the existing passphrase alone; a value replaces it and signs everyone out.</summary>
    public string? Passphrase { get; set; }
}

public sealed class RemoteAccessStatus
{
    public bool Enabled { get; set; }
    public string Address { get; set; } = string.Empty;
    public int Port { get; set; } = 51124;
    public string Endpoint { get; set; } = string.Empty;
    public string CertificateFingerprint { get; set; } = string.Empty;
    public bool RestartRequired { get; set; }

    /// <summary>
    /// How Windows classifies the network this PC is on: "Public", "Private", "Domain" or
    /// "unknown". A private IPv4 address is not the same thing - Windows Firewall applies its rules
    /// by this category, not by address range - and on a Public network an inbound allowance for
    /// PaRuX Core has to be made against the Public profile or the network reclassified, so a phone
    /// on the same Wi-Fi cannot pair until one of those happens.
    /// </summary>
    public string NetworkCategory { get; set; } = string.Empty;

    public List<PairedDeviceInfo> Devices { get; set; } = new();
}

public sealed class RemoteAccessConfigRequest
{
    public bool Enabled { get; set; }
    public string Address { get; set; } = string.Empty;
    public int Port { get; set; } = 51124;
}

public sealed class PairingStartResponse
{
    public string Code { get; set; } = string.Empty;
    public DateTime ExpiresUtc { get; set; }
    public string Endpoint { get; set; } = string.Empty;
    public string CertificateFingerprint { get; set; } = string.Empty;
    /// <summary>Public https address while the opt-in Internet tunnel is online; empty otherwise. Additive field.</summary>
    public string TunnelEndpoint { get; set; } = string.Empty;
}

public sealed class PairingCompleteRequest
{
    public string Code { get; set; } = string.Empty;
    public string DeviceName { get; set; } = string.Empty;
}

public sealed class PairingCompleteResponse
{
    public string DeviceId { get; set; } = string.Empty;
    public string DeviceToken { get; set; } = string.Empty;
    public string Endpoint { get; set; } = string.Empty;
    public string CertificateFingerprint { get; set; } = string.Empty;
    /// <summary>Public https address while the opt-in Internet tunnel is online; empty otherwise. Additive field.</summary>
    public string TunnelEndpoint { get; set; } = string.Empty;
}

public sealed class PairedDeviceInfo
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public DateTime CreatedUtc { get; set; }
    public DateTime? LastSeenUtc { get; set; }
    /// <summary>True when the device's token has lapsed (idle or absolute lifetime); it must pair again. Additive field.</summary>
    public bool Expired { get; set; }
}

public sealed class ServerBootstrap
{
    public string Endpoint { get; set; } = string.Empty;
    public string Token { get; set; } = string.Empty;
    public int ProcessId { get; set; }
    public DateTime StartedUtc { get; set; }
}

public sealed class RuntimeActionRequest
{
    public string Action { get; set; } = string.Empty;
}

public sealed class RuntimeActionResponse
{
    public bool Success { get; set; }
    public string Message { get; set; } = string.Empty;
}

public sealed class LocalAiRootStatus
{
    public string Root { get; set; } = string.Empty;
    public bool Configured { get; set; }
    public bool LooksConfigured { get; set; }
}

public sealed class LocalAiRootRequest
{
    public string Root { get; set; } = string.Empty;
}

public static class ModelCapabilityIds
{
    public const string GeneralChat = "chat.general";
    public const string Reasoning = "chat.reasoning";
    public const string Coding = "coding";
    public const string DocumentsRag = "documents.rag";
    public const string Vision = "vision";
    public const string ImageGenerate = "image.generate";
    public const string ImageEdit = "image.edit";
    public const string VideoGenerate = "video.generate";
    /// <summary>Speech-to-text and audio understanding (transcribe first, then reason over the transcript).</summary>
    public const string AudioTranscribe = "audio.transcribe";
    public const string AudioSpeak = "audio.speak";
    public const string AudioMusic = "audio.music";
    /// <summary>A text model with verified tool-calling support.</summary>
    public const string ToolUse = "tool.use";
    /// <summary>The Computer Use agent path; never a plain model, always consent-gated.</summary>
    public const string ComputerUse = "computer.use";
}

/// <summary>Content preference is an independent axis, not a task capability or quality score.</summary>
public static class ModelContentProfileIds
{
    public const string Standard = "standard";
    public const string Uncensored = "uncensored";
}

public static class ModelAdviceEvidenceStates
{
    /// <summary>Hardware/workflow fit may be estimated, but no scoped quality/performance winner exists.</summary>
    public const string Provisional = "provisional_no_quality_winner";
}

public sealed class RecommendedModel
{
    public string Id { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Category { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string HuggingFaceRepoId { get; set; } = string.Empty;
    public string ApproxParams { get; set; } = string.Empty;
    public string QuantHint { get; set; } = string.Empty;
    /// <summary>Explicit task tags; display-category text is never parsed as capability evidence.</summary>
    public List<string> CapabilityIds { get; set; } = new();
    /// <summary>Separate content preference, such as standard or uncensored. Defaults to standard.</summary>
    public string ContentProfileId { get; set; } = ModelContentProfileIds.Standard;
    /// <summary>Rough on-disk size of the recommended quant, for client-side hardware-fit
    /// classification (ModelFitClassifier) before any file is actually chosen or downloaded.</summary>
    public long EstimatedSizeBytes { get; set; }
    /// <summary>Optional per-quant runtime-memory multiplier. Null uses the conservative shared
    /// estimate; a value is still provisional and must not be treated as a measured fit unless its
    /// exact file/runtime/configuration evidence is available.</summary>
    public double? EstimatedRuntimeMemoryFactor { get; set; }
    /// <summary>Bytes of <see cref="EstimatedSizeBytes"/> that the runtime reads on demand from disk (a quantisation-independent embedding
    /// or n-gram table), so they are not held in VRAM or RAM. Zero for ordinary models. Fit is judged on size minus this.</summary>
    public long OnDemandBytes { get; set; }
    /// <summary>True for a Mixture-of-Experts model (only a few experts run per token). It lets the advisor use the 3-bit Dynamic
    /// quality floor and judge fit on resident bytes when <see cref="QuantVariants"/> are listed.</summary>
    public bool MixtureOfExperts { get; set; }
    /// <summary>The repository's real quantisation files (label and exact bytes). When present, the advisor picks the variant that suits
    /// the detected hardware instead of judging one fixed file, so the same entry advises a 12 GB, 16 GB or 24 GB GPU differently.</summary>
    public List<RecommendedModelQuantVariant> QuantVariants { get; set; } = new();
    /// <summary>Set by the advisor on a returned candidate: the variant chosen for this PC (for example "IQ2_M"); null otherwise.</summary>
    public string? ChosenQuant { get; set; }
    /// <summary>"installed" | "curated" | "discovered" | "builtin_engine".</summary>
    public string SourceKind { get; set; } = "curated";
    /// <summary>Public discovery signals only; missing fields are not replaced with guesses.</summary>
    public DateTime? PublisherUpdatedUtc { get; set; }
    public long? PublisherDownloads { get; set; }
    public bool PublisherTrending { get; set; }
    public string? DeclaredLicense { get; set; }
    public bool IsGated { get; set; }
    /// <summary>Selected publisher rows explicitly attest to public and ungated access; not download authority.</summary>
    public bool PublicUngatedVerified { get; set; }
    /// <summary>Oldest UTC observation among the exact publisher rows backing this proof; null when unknown.</summary>
    public DateTime? ProviderObservedUtc { get; set; }
    /// <summary>Immutable publisher revision for the selected quantisation, when exactly identified.</summary>
    public string? ProviderRevision { get; set; }
    /// <summary>Exact model files for the selected quantisation, in part order. Empty when not identified.</summary>
    public List<RecommendedModelPublisherFile> ProviderFiles { get; set; } = new();
    /// <summary>Last-write time from the inventory row that produced installed advice. Not a byte hash or load grant.</summary>
    public DateTime? InstalledObservationWriteUtc { get; set; }
    public bool HasVisionProjector { get; set; }

    /// <summary>First-run Vision advice for current installed text GGUFs only.
    /// The ordinary local inventory observed one recorded companion; no inference was run.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool HasObservedRecordedProjectorPair { get; set; }

    public long RecommendedContextLength { get; set; }
    /// <summary>"exact_local_file" | "exact_hf_listing" | "curated_quant_estimate" | "parameter_estimate".</summary>
    public string SizeBasis { get; set; } = "curated_quant_estimate";
    /// <summary>"text" | "comfyui" | "speech" | "onnx-retrieval".</summary>
    public string? RequiredBackend { get; set; }
    public bool IsFixedEngineModel { get; set; }
    /// <summary>GGUF architecture of the recommended file (for example "qwen4exp"), when known. It lets the installed runtime be asked
    /// whether it can load the family before anything is downloaded. Null for older entries.</summary>
    public string? Architecture { get; set; }
    /// <summary>A shallow copy; the advisor sizes the copy for one PC without touching the shared catalog entry.</summary>
    public RecommendedModel Clone() => (RecommendedModel)MemberwiseClone();
}

/// <summary>Publisher identity of one model file; never a download grant or local path.</summary>
public sealed class RecommendedModelPublisherFile
{
    public string Path { get; set; } = string.Empty;
    public long SizeBytes { get; set; }
    public string Sha256 { get; set; } = string.Empty;
}

/// <summary>One downloadable quantisation of a catalog model: facts about the files, never a judgement about a PC.</summary>
public sealed class RecommendedModelQuantVariant
{
    /// <summary>Canonical quantisation label such as "IQ2_M" (the repository folder or file stem names it "UD-IQ2_M").</summary>
    public string Label { get; set; } = string.Empty;
    /// <summary>The repository set name, which also carries the Unsloth Dynamic marker.</summary>
    public string SetName { get; set; } = string.Empty;
    public long TotalBytes { get; set; }
    /// <summary>Separate catalog assumption for bytes read on demand from disk.
    /// A remote file listing and repeated hashes alone cannot supply this value.</summary>
    public long OnDemandBytes { get; set; }
}

/// <summary>
/// Hardware-fit candidates for a first-time user. Fit is not task-quality evidence and does not
/// establish a universal winner. The capability groups keep task and content-profile advice separate.
/// </summary>
public sealed class FirstModelAdvice
{
    public string HardwareSummary { get; set; } = string.Empty;
    public bool GpuDetected { get; set; }
    public long VramBytes { get; set; }
    public long RamBytes { get; set; }

    /// <summary>Optional general-chat starter candidate selected by the current fit heuristic.</summary>
    public string? RecommendedId { get; set; }
    public string Headline { get; set; } = string.Empty;

    /// <summary>File name of the Standard Portable starter model the Core accepted
    /// (pinned marker, valid GGUF header, not Corporate). Null when absent or when the Core could not
    /// confirm it; clients must then treat the starter as NOT included.</summary>
    public string? BundledPortableStarterModel { get; set; }

    /// <summary>Same advice response's observed Standard Portable CPU executable; null when unknown.
    /// Presence is not runtime health, package completeness or a successful Chat result.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? BundledPortableStarterCpuExecutablePresent { get; set; }

    public bool IsStoreEdition { get; set; }
    /// <summary>This response uses discovery-first setup rules. Missing on older Core responses.</summary>
    public bool DiscoveryFirst { get; set; }
    public bool OfflineMode { get; set; }
    /// <summary>"live" | "cached" | "stale" | "curated_only".</summary>
    public string CatalogFreshness { get; set; } = "curated_only";
    /// <summary>Most recent positively observed publisher metadata; can be from one exact repository.</summary>
    public DateTime? DiscoveryLastSuccessUtc { get; set; }
    /// <summary>The independently observed broad catalogue time, not an exact repository lookup or a completeness claim.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTime? DiscoveryLastBroadSuccessUtc { get; set; }
    public string? CatalogWarning { get; set; }
    public long? DestinationFreeBytes { get; set; }
    public long? QuotaHeadroomBytes { get; set; }

    /// <summary>Hardware-fit list, including candidates that do not fit this machine.</summary>
    public List<FirstModelCandidate> Candidates { get; set; } = new();

    /// <summary>Task-specific provisional candidate groups. Empty groups deliberately mean the
    /// local starter catalog has no candidate for that capability, not that another model can serve it.</summary>
    public List<FirstModelCapabilityGroup> CapabilityGroups { get; set; } = new();

    /// <summary>Motivated general-chat alternatives (installed, fast, balanced, quality).</summary>
    public List<FirstModelTierAlternative> Alternatives { get; set; } = new();
}

public sealed class FirstModelCapabilityGroup
{
    public string CapabilityId { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    /// <summary>Optional content preference axis, for example standard or uncensored chat.</summary>
    public string ContentProfileId { get; set; } = string.Empty;
    public string EvidenceState { get; set; } = ModelAdviceEvidenceStates.Provisional;
    public string EvidenceNote { get; set; } = string.Empty;
    public List<FirstModelCandidate> TextCandidates { get; set; } = new();
    public List<RecommendedCheckpoint> MediaCandidates { get; set; } = new();
    public List<FirstModelTierAlternative> Alternatives { get; set; } = new();
}

public sealed class FirstModelTierAlternative
{
    /// <summary>"installed" | "fast" | "balanced" | "quality".</summary>
    public string Tier { get; set; } = string.Empty;
    public string CandidateId { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Reason { get; set; } = string.Empty;
    public string Tradeoff { get; set; } = string.Empty;
    /// <summary>"high" | "medium" | "low" | "unknown".</summary>
    public string EstimateConfidence { get; set; } = "medium";
    public bool IsInstalled { get; set; }
    public bool IsAvailableInCurrentEdition { get; set; } = true;
    public bool HasMeasuredEvidence { get; set; }
}

public sealed class FirstModelCandidate
{
    public RecommendedModel Model { get; set; } = new();
    /// <summary>"FitsOnGpu" | "SplitWithRam" | "CpuOnly" | "TooLarge" | "Unknown".</summary>
    public string Suitability { get; set; } = string.Empty;
    /// <summary>One sentence naming the actual hardware, for display next to the model.</summary>
    public string Reason { get; set; } = string.Empty;
    public int Rank { get; set; }
    /// <summary>Null when the model has no known runtime requirement; otherwise "Satisfied" |
    /// "NeedsRuntimeUpdate" | "NeedsUserAction" | "Unverified". An advisory observation is not native load proof.</summary>
    public string? RuntimeRequirementState { get; set; }
    public string? RuntimeRequirementMessage { get; set; }
    /// <summary>"high" | "medium" | "low" | "unknown".</summary>
    public string EstimateConfidence { get; set; } = "low";
    /// <summary>"measured-kv-cache" | "file-size-heuristic" | "catalog-estimate" | "parameter-estimate" | "unknown".</summary>
    public string EstimateBasis { get; set; } = "file-size-heuristic";
    public string? ConfidenceReason { get; set; }
    public string? RequirementsSummary { get; set; }
    public string? TradeoffsSummary { get; set; }
    /// <summary>"ok" | "tight" | "not_enough_space" | "quota_exceeded" | "unknown".</summary>
    public string DiskStatus { get; set; } = "unknown";
    public string? DiskMessage { get; set; }
    /// <summary>"ready" | "installable" | "store_requires_locate" | "needs_runtime_update" | "needs_user_action" | "runtime_unverified" | "unavailable".</summary>
    public string BackendAvailability { get; set; } = "ready";
    public string? BackendMessage { get; set; }
    /// <summary>"permissive" | "review_required" | "undeclared" | "gated".</summary>
    public string LicenseStatus { get; set; } = "undeclared";
    public string? DeclaredLicense { get; set; }
    public bool HasComparableBenchmark { get; set; }
    public double? MeasuredTokensPerSecond { get; set; }
    public string? MeasuredPerformanceNote { get; set; }
    public bool HasComparableQualityEvidence { get; set; }
    /// <summary>"unmeasured" | "profiler_measured" | "candidate_verified" | "coding_verified".</summary>
    public string QualityEvidenceState { get; set; } = "unmeasured";
    public string? MeasuredQualityNote { get; set; }
    public bool IsInstalled { get; set; }
    public bool IsCurrentlyAssigned { get; set; }
    public string? AssignedRole { get; set; }
    /// <summary>"fast" | "balanced" | "quality" | "installed" | null.</summary>
    public string? RecommendedTier { get; set; }
}

public sealed class ImageGenerationRequest
{
    public string Prompt { get; set; } = string.Empty;
    public int Width { get; set; } = 1024;
    public int Height { get; set; } = 1024;
    public long Seed { get; set; } = -1;
}

public sealed class ImageGenerationResponse
{
    public string FileName { get; set; } = string.Empty;
    public string MediaType { get; set; } = "image/png";
    public string Base64Data { get; set; } = string.Empty;
    public long Seed { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
}

public sealed class ConversationSummary
{
    public string Id { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public DateTime CreatedUtc { get; set; }
    public DateTime UpdatedUtc { get; set; }
}

public sealed class ConversationDocument
{
    public string Id { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public DateTime CreatedUtc { get; set; }
    public DateTime UpdatedUtc { get; set; }
    public string DocumentJson { get; set; } = string.Empty;
}

public sealed class ConversationUpsertRequest
{
    public string Title { get; set; } = string.Empty;
    public DateTime CreatedUtc { get; set; }
    public DateTime UpdatedUtc { get; set; }
    public string DocumentJson { get; set; } = string.Empty;
}

public sealed class ConversationRenameRequest
{
    public string? Title { get; set; }
}

public sealed class AiProfileStatus
{
    public string Mode { get; set; } = "AUTO";
    public string TextProfile { get; set; } = "STANDARD";
    public string ActiveProfile { get; set; } = string.Empty;
    public bool GamingMode { get; set; }

    /// <summary>
    /// Whether PaRuX may automatically escalate a refused/limited STANDARD reply
    /// to the UNCENSORED profile and retry. Server-owned so every client (desktop,
    /// paired devices) reads and toggles the same switch.
    /// </summary>
    public bool AutoUncensoredFallback { get; set; } = true;
}

public sealed class AiProfileRequest
{
    public string TextProfile { get; set; } = "STANDARD";
}

public sealed class AiAutoFallbackRequest
{
    public bool Enabled { get; set; } = true;
}

/// <summary>A local AI backend (Ollama, LM Studio, koboldcpp, text-generation-webui, ...) found
/// actually answering on its own well-known default port right now.</summary>
public sealed class DetectedTextBackend
{
    public string Name { get; set; } = string.Empty;
    public string Endpoint { get; set; } = string.Empty;
}

/// <summary>Whether chat is currently routed to PaRuX's own bundled model (Configured=false) or
/// to a user-configured external OpenAI-compatible backend instead.</summary>
public sealed class ExternalTextProviderStatus
{
    public bool Configured { get; set; }
    public string? ProviderName { get; set; }
    public string? Endpoint { get; set; }
    public bool Reachable { get; set; }

    /// <summary>True when the configured endpoint is off this machine and its private LAN, i.e.
    /// prompts sent through it leave the device. Surfaced so the UI can say so plainly rather than
    /// leaving a remote provider visually indistinguishable from a local one.</summary>
    public bool IsRemote { get; set; }
}

/// <summary>
/// Toggles the remote-inference opt-in. <see cref="ApiKey"/> is null when the caller is not
/// changing the credential, so flipping the policy does not silently wipe a key set earlier;
/// an empty string clears it. Disabling the policy always drops the key regardless.
/// </summary>
public sealed class SetRemoteProviderPolicyRequest
{
    public bool AllowRemoteProviders { get; set; }
    public string? ApiKey { get; set; }
}

public sealed class SetExternalTextProviderRequest
{
    public string ProviderName { get; set; } = string.Empty;
    public string Endpoint { get; set; } = string.Empty;
}

/// <summary>
/// State of the cloud <em>fallback</em> provider - the one PaRuX may call only when its own local
/// runtime could not serve a turn. <see cref="Armed"/> is the single question the UI actually needs
/// answered ("could a fallback happen right now?"); <see cref="NotArmedReason"/> says why not, so a
/// half-configured fallback is never silently inert.
/// </summary>
public sealed class CloudFallbackStatus
{
    public bool Enabled { get; set; }
    public string ProviderId { get; set; } = string.Empty;
    public string ProviderDisplayName { get; set; } = string.Empty;
    public string BaseUrl { get; set; } = string.Empty;
    public string Model { get; set; } = string.Empty;
    public bool HasApiKey { get; set; }
    public bool Armed { get; set; }
    public string? NotArmedReason { get; set; }

    /// <summary>When a turn last actually left the device through the fallback, and why. Null until
    /// it has been used - the user is entitled to see this after the fact, not only in the moment.</summary>
    public DateTime? LastUsedUtc { get; set; }
    public string? LastUsedReason { get; set; }
    public int UseCount { get; set; }

    public List<CloudFallbackProviderOption> AvailableProviders { get; set; } = new();
}

/// <summary>One selectable provider preset. <see cref="BaseUrl"/> is empty for the custom entry,
/// where the user supplies an OpenAI-compatible https endpoint themselves.</summary>
public sealed class CloudFallbackProviderOption
{
    public string Id { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string BaseUrl { get; set; } = string.Empty;
    public string SuggestedModel { get; set; } = string.Empty;
}

/// <summary>
/// Configures the cloud fallback. <see cref="ApiKey"/> is null when the caller is not changing the
/// credential, so re-saving a model id does not wipe a working key; an empty string clears it.
/// Setting <see cref="Enabled"/> to false always drops the stored key.
/// </summary>
public sealed class SetCloudFallbackRequest
{
    public bool Enabled { get; set; }
    public string ProviderId { get; set; } = "openrouter";
    public string? BaseUrl { get; set; }
    public string Model { get; set; } = string.Empty;
    public string? ApiKey { get; set; }
}

/// <summary>Result of checking the fallback credential against the provider's model list. The check
/// never sends any of the user's text off the device.</summary>
public sealed class CloudFallbackTestResult
{
    public bool Success { get; set; }
    public bool ModelAvailable { get; set; }
    public string Detail { get; set; } = string.Empty;
}

public sealed class MediaJobRequest
{
    /// <summary>"image" | "video" | "edit" | "img2img" | "inpaint" | "upscale" | "custom" | "imported" (a stored user template; its id travels in CustomWorkflowId)</summary>
    public string Type { get; set; } = "image";
    /// <summary>For "edit"/"img2img", this describes the desired result. For "custom", used only
    /// if the imported workflow has a detected, overridable prompt node - otherwise ignored and
    /// the workflow's own baked-in prompt runs unchanged.</summary>
    public string Prompt { get; set; } = string.Empty;
    /// <summary>True when the user already reviewed/accepted this exact prompt (Create workspace review dialog):
    /// the server must run it verbatim and skip its own silent prompt refinement. Default false = existing behaviour.</summary>
    public bool PromptAlreadyReviewed { get; set; }
    /// <summary>Optional text-to-image negative conditioning, appended to the graph default.
    /// Unsupported models or non-image requests are refused rather than silently ignoring this field.</summary>
    public string? NegativePrompt { get; set; }
    /// <summary>Optional shipped catalogue variant ID for this image, video or edit job only.
    /// No path, installation, global activation or fallback is implied.</summary>
    public string? MediaModelId { get; set; }
    /// <summary>Optional saved chat UUID for an explicit paired Android chat submission.</summary>
    public string? ConversationId { get; set; }
    /// <summary>Explicitly allow a minimal media-only history entry when the chat does not exist.</summary>
    public bool CreateMediaConversationAnchor { get; set; }
    public int Width { get; set; } = 1024;
    public int Height { get; set; } = 1024;
    public double DurationSeconds { get; set; } = 5;
    public int Fps { get; set; } = 24;
    public int Steps { get; set; } = 30;
    public long Seed { get; set; } = -1;
    /// <summary>"edit"/"img2img"/"upscale": base64-encoded source image. "custom": only if the
    /// imported workflow has a detected LoadImage node.</summary>
    public string SourceImageBase64 { get; set; } = string.Empty;
    /// <summary>"img2img" only: how much the result may deviate from the source image (0-1;
    /// ComfyUI's own KSampler "denoise" value). Low = stays close to the source, high = mostly
    /// ignores it and follows the prompt. Defaults to 0.6 when omitted.</summary>
    public double? Strength { get; set; }
    /// <summary>"custom" only: id of a previously imported workflow (see CustomWorkflowInfo).</summary>
    public string? CustomWorkflowId { get; set; }
    /// <summary>"imported" only: parameter key (for example "6.text") to value overrides for a stored user template.
    /// The server validates every key, type and range against the template's schema before anything is queued.</summary>
    public Dictionary<string, System.Text.Json.JsonElement>? WorkflowOverrides { get; set; }
    /// <summary>"inpaint" only: base64 PNG mask, white = repaint, black = keep. It may be lower resolution than the source
    /// image (the graph scales it to the source), but it must have the same aspect ratio.</summary>
    public string MaskImageBase64 { get; set; } = string.Empty;
    /// <summary>"inpaint" only: pixels the repaint area is grown by so the edit blends into its surroundings (0-64, default 6).</summary>
    public int? MaskGrowPixels { get; set; }
    /// <summary>"image" and "inpaint": up to three LoRAs applied in order as chained LoraLoader nodes. Each name must be an
    /// installed ComfyUI LoRA and its family must match the checkpoint family, otherwise the job is refused with the reason.</summary>
    public List<MediaLoraSelection>? Loras { get; set; }
    /// <summary>"image" only: a Character Studio character id, or "active" for the character bound to the active chat persona. The server adds that character's LoRA and trigger word.</summary>
    public string? CharacterId { get; set; }
    /// <summary>Desktop-only, for a video generated from an explicit storyboard scene image.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public StoryClipBinding? StoryClip { get; set; }
    /// <summary>Desktop storyboard clients can prefer the existing exact, bounded MP4 transfer for the result.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool StoryClipPreferStreaming { get; set; }
}

/// <summary>One LoRA of a stack: the installed file name (relative to ComfyUI models/loras) and its strength.</summary>
public sealed class MediaLoraSelection
{
    public string Name { get; set; } = string.Empty;
    public double Strength { get; set; } = 1.0;
}

/// <summary>A user-imported ComfyUI "API format" workflow. The booleans reflect what
/// CustomWorkflowService could actually auto-detect by node class_type when the workflow was
/// imported - never the underlying node ids, which stay a server-internal implementation
/// detail. A workflow with HasPromptControl=false / HasSeedControl=false still runs; it just
/// always uses its own baked-in prompt/seed rather than the caller's.</summary>
public sealed class CustomWorkflowInfo
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public bool HasPromptControl { get; set; }
    public bool HasSeedControl { get; set; }
    public bool RequiresSourceImage { get; set; }
    public DateTime CreatedUtc { get; set; }
}

public sealed class ImportCustomWorkflowRequest
{
    public string Name { get; set; } = string.Empty;
    /// <summary>The raw ComfyUI "API format" workflow JSON, exactly as exported from ComfyUI's
    /// own web UI (Workflow -> Export (API)) - either the bare node-id-&gt;node dict, or that
    /// dict nested under a top-level "prompt" key (both real ComfyUI export shapes).</summary>
    public string WorkflowJson { get; set; } = string.Empty;
}

public sealed class MediaAsset
{
    public string FileName { get; set; } = string.Empty;
    public string MediaType { get; set; } = string.Empty;
    public string Base64Data { get; set; } = string.Empty;
    /// <summary>Optional local file reference when recovery keeps the output on disk instead of embedding it.</summary>
    public string? FilePath { get; set; }
    public long Seed { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public double DurationSeconds { get; set; }
    public int Fps { get; set; }
    public int Steps { get; set; }
}

[JsonConverter(typeof(JsonStringEnumConverter<MobileContentAvailability>))]
public enum MobileContentAvailability
{
    [JsonStringEnumMemberName("inline")] Inline,
    [JsonStringEnumMemberName("desktop-only")] DesktopOnly,
    [JsonStringEnumMemberName("unavailable")] Unavailable
}

public sealed class MediaJobStatus
{
    public string Id { get; set; } = string.Empty;
    public string Type { get; set; } = string.Empty;
    public string Status { get; set; } = "queued";
    public string Stage { get; set; } = "Queued";
    public int ProgressPercent { get; set; }
    public int? EtaSeconds { get; set; }
    public string? Error { get; set; }
    /// <summary>Stable machine-readable failure category when available.</summary>
    public string? ErrorCode { get; set; }
    /// <summary>Typed reason behind <see cref="Error"/> when the failure is a missing or incompatible
    /// ComfyUI component, node or value. Null for untyped failures.</summary>
    public MediaDependencyError? ErrorDetail { get; set; }
    public DateTime CreatedUtc { get; set; }
    public DateTime UpdatedUtc { get; set; }
    /// <summary>Receipt-only result of trying to link an accepted job to chat history.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? ConversationLink { get; set; }
    public MediaAsset? Asset { get; set; }
    /// <summary>Completed output representation only. A desktop reference does not guarantee file existence.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public MobileContentAvailability? MobileContentAvailability { get; set; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public MediaJobProvenance? Provenance { get; set; }
}

/// <summary>Path-free attribution for the managed engine that produced or failed a media job.</summary>
public sealed class MediaJobProvenance
{
    public string EngineFamily { get; set; } = string.Empty;
    public string RuntimeIdentityHash { get; set; } = string.Empty;
    public string? ModelFileName { get; set; }
    /// <summary>Second expert checkpoint observed in a completed managed video graph, when applicable.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SecondaryModelFileName { get; set; }
    /// <summary>True only when every managed video clip supplied a matching submitted loader set.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool VideoCheckpointsObserved { get; set; }
    public string Locality { get; set; } = "local";
    public string? FallbackReason { get; set; }
    /// <summary>Why the router chose this model for this request (short, no paths, no prompt text). Null when not routed.</summary>
    public string? ModelSelectionReason { get; set; }
    public string? FailureClass { get; set; }
}

// ---- Memory (server-owned, so desktop and paired devices share one store) ----

public sealed class MemoryEntryDto
{
    public string Id { get; set; } = string.Empty;
    public string Scope { get; set; } = "User";
    public string? ScopeKey { get; set; }
    public string Content { get; set; } = string.Empty;
    public DateTime CreatedUtc { get; set; }
    public DateTime UpdatedUtc { get; set; }
    public bool Enabled { get; set; } = true;
}

public sealed class MemoryAddRequest
{
    public string Scope { get; set; } = "User";
    public string? ScopeKey { get; set; }
    public string Content { get; set; } = string.Empty;
}

public sealed class MemoryUpdateRequest
{
    public string Content { get; set; } = string.Empty;
}

public sealed class MemoryEnabledRequest
{
    public bool Enabled { get; set; } = true;
}

// ---- RAG (server-owned; folder paths are on the PC's own filesystem) ----

public sealed class RagSourceDto
{
    public string Id { get; set; } = string.Empty;
    public string FolderPath { get; set; } = string.Empty;
    public DateTime AddedUtc { get; set; }
    public bool Enabled { get; set; } = true;
    public int DocumentCount { get; set; }
    public int ChunkCount { get; set; }
    /// <summary>Enabled classic RAG documents with at least one read-eligible chunk; null if not evaluated.</summary>
    public int? SearchableDocumentCount { get; set; }
    /// <summary>Read-eligible classic RAG chunks in this enabled source; null if not evaluated.</summary>
    public int? SearchableChunkCount { get; set; }
}

public sealed class RagAddSourceRequest
{
    public string FolderPath { get; set; } = string.Empty;
    /// <summary>True only after the person confirmed a broad/risky location (whole drive, user profile, app data). Never overrides a blocked credential/system folder.</summary>
    public bool ConsentSensitive { get; set; }
}

/// <summary>Per-turn "answer from my documents" scope for the classic Chat. Null/disabled keeps the legacy behaviour.</summary>
public sealed class ChatDocumentScope
{
    public bool Enabled { get; set; }
    /// <summary>RAG source ids to search; empty = every enabled source.</summary>
    public List<string> SourceIds { get; set; } = new();
}

public sealed class RagEnabledRequest
{
    public bool Enabled { get; set; } = true;
}

// ---- Internet (server-owned; keyless web search, off by default) ----

public sealed class InternetStatus
{
    public bool Enabled { get; set; }
}

public sealed class InternetEnabledRequest
{
    public bool Enabled { get; set; }
}

/// <summary>One web search provider as the Settings page shows it. State is one of: unused, ok, no_results,
/// failed, not_configured, disabled.</summary>
public sealed class WebSearchProviderInfo
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public bool Enabled { get; set; }
    public string State { get; set; } = "unused";
    public string Detail { get; set; } = string.Empty;
    public DateTimeOffset? LastUsedUtc { get; set; }
}

public sealed class WebSearchProvidersStatus
{
    public bool InternetEnabled { get; set; }
    public string SearxngUrl { get; set; } = string.Empty;
    public string LastProvider { get; set; } = string.Empty;
    public List<WebSearchProviderInfo> Providers { get; set; } = new();
    /// <summary>The local search engine PaRuX can install (PARUX_MANAGED); null from a server without it.</summary>
    public ManagedSearxngStatus? ManagedEngine { get; set; }
}

public sealed class ManagedSearxngStatus
{
    /// <summary>not_installed, installing, installed, running or failed.</summary>
    public string State { get; set; } = "not_installed";
    /// <summary>While installing: download, extract, python, packages or verify.</summary>
    public string Step { get; set; } = string.Empty;
    public string Error { get; set; } = string.Empty;
    public string Version { get; set; } = string.Empty;
    public bool CanInstall { get; set; }
    public bool CanRemove { get; set; }
}

public sealed class WebSearchProvidersRequest
{
    /// <summary>Self-hosted SearXNG root on loopback or a private LAN IPv4 address; empty clears it.</summary>
    public string? SearxngUrl { get; set; }
    public List<string>? DisabledProviders { get; set; }
    /// <summary>Optional Brave Search API key. Write-only: null leaves it unchanged, empty clears it; it is never returned by any read.</summary>
    public string? BraveApiKey { get; set; }
}

// ---- Research Engine (Fast/Balanced/Deep Research, built on the Internet toggle above) ----

public sealed class ResearchSource
{
    public string Title { get; set; } = string.Empty;
    public string Url { get; set; } = string.Empty;
    public string Domain { get; set; } = string.Empty;
    public string Snippet { get; set; } = string.Empty;
    public DateTime RetrievedUtc { get; set; }
    public string? FullText { get; set; }
}

public sealed class ResearchResult
{
    public string Answer { get; set; } = string.Empty;
    public List<ResearchSource> Sources { get; set; } = new();
    public List<string> QueriesUsed { get; set; } = new();
    /// <summary>Structured form of the same result - source_card blocks + numbered citations, per the Interactive Response Protocol. Answer/Sources above remain the plain-text source of truth; this is additive.</summary>
    public InteractiveMessage? Interactive { get; set; }
}

public sealed class ResearchRequest
{
    public string Question { get; set; } = string.Empty;
    /// <summary>"fast" | "balanced" | "deep"</summary>
    public string Mode { get; set; } = "balanced";
}

// ---- Presentations (native PPTX generation, no external service) ----

public sealed class PresentationSlideDto
{
    public string Title { get; set; } = string.Empty;
    public List<string> Bullets { get; set; } = new();
    public string SpeakerNotes { get; set; } = string.Empty;
}

public sealed class PresentationRequest
{
    public string Topic { get; set; } = string.Empty;
    public int SlideCount { get; set; } = 10;
}

public sealed class PresentationResponse
{
    public string FileName { get; set; } = string.Empty;
    public List<PresentationSlideDto> Slides { get; set; } = new();
    /// <summary>Base64-encoded .pptx bytes, same pattern as ImageGenerationResponse/MediaAsset.</summary>
    public string Base64Data { get; set; } = string.Empty;
}

// ---- WorkloadOrchestrator (Gaming & AI Resource Sharing Subsystem) ----

public sealed class GamingProfileDto
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public bool Enabled { get; set; } = true;
    /// <summary>"local" | "remote"</summary>
    public string SessionType { get; set; } = "local";
    /// <summary>"manual" | "display" | "sunshine"</summary>
    public string TriggerProvider { get; set; } = "manual";
    public Dictionary<string, string> TriggerSettings { get; set; } = new();
    /// <summary>"playnite" | "steam" | "custom" | "none"</summary>
    public string LauncherProvider { get; set; } = "playnite";
    public Dictionary<string, string> LauncherSettings { get; set; } = new();
    /// <summary>"native" | "xoutput" | "sunshine" | "custom"</summary>
    public string InputProvider { get; set; } = "native";
    public Dictionary<string, string> InputSettings { get; set; } = new();
    /// <summary>"nyrna" | "win32native" | "none"</summary>
    // Legacy DTO fallback is retained for JSON profiles missing this field.
    // New built-in presets explicitly choose the native Windows provider.
    public string SuspendProvider { get; set; } = "nyrna";
    public Dictionary<string, string> SuspendSettings { get; set; } = new();
    /// <summary>"release_gpu" | "maintain_light_services"</summary>
    public string AiResourcePolicy { get; set; } = "release_gpu";
    /// <summary>"off" | "always" | "auto"</summary>
    public string QuickResumePolicy { get; set; } = "auto";
    /// <summary>
    /// Explicit user policy: when the session ends WITHOUT the user asking to return to AI (remote
    /// grace period expiry, failed-entry rollback), reload the local AI runtime. Default false:
    /// Gaming Mode lifts the hard-off but never silently reloads a model/GPU resident after a game.
    /// An explicit "Return to AI" action always restores.
    /// </summary>
    public bool RestoreAiOnExit { get; set; }
    public int GracePeriodSeconds { get; set; } = 30;
    public List<string> StartupActions { get; set; } = new();
    public List<string> ShutdownActions { get; set; } = new();
    public Dictionary<string, string> EnvironmentVariables { get; set; } = new();
    public string? PreCommand { get; set; }
    public string? PostCommand { get; set; }
}

public sealed class GamingStatusDto
{
    /// <summary>State: "AiReady" | "EnteringGaming" | "GamingLocal" | "GamingRemote" | "ExitingGaming" | "GameSuspended" | "RestoringAi" | "Error"</summary>
    public string State { get; set; } = "AiReady";
    public bool IsGamingActive { get; set; }
    public string? ActiveProfileName { get; set; }
    public string? ActiveLauncher { get; set; }
    public string? ActiveInput { get; set; }
    public string? ActiveTrigger { get; set; }
    public int? SuspendedProcessId { get; set; }
    public string? SuspendedProcessName { get; set; }
    /// <summary>VRAM held by the suspended game, in MiB. 0 when nothing is suspended. Null when a game is
    /// suspended and the driver cannot report its GPU memory: clients must show "unknown", never a number.</summary>
    public long? SuspendedVramMib { get; set; }
    public long SystemTotalVramMib { get; set; }
    public long SystemFreeVramMib { get; set; }
    /// <summary>Code for <c>Message</c> when it is a fixed state sentence.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public UiNote? MessageNote { get; set; }
    public List<string> SuspendedAiWorkloads { get; set; } = new();
    public bool CanQuickResume { get; set; }
    public string? Message { get; set; }
    public DateTime LastStateChangeUtc { get; set; } = DateTime.UtcNow;
    /// <summary>Optional code: bootstrap-exited-early, child-still-active or
    /// child-check-inconclusive. Contains no PID, paths, titles or private data.</summary>
    public string? ManualReturnRequiredReason { get; set; }

    /// <summary>Only populated when PaRuX observed exit of the exact process it launched
    /// and verified. Not a window scan or proof that a child/bootstrap game exited.
    /// Optional additions so existing clients can deserialize older Core responses.</summary>
    public DateTime? LastVerifiedOwnedGameExitUtc { get; set; }
    public bool? LastVerifiedOwnedGameExitRestoredAi { get; set; }

    /// <summary>Result of the post-release GPU check for the current session: "verified", "unverified"
    /// (degraded: telemetry missing or memory still moving) or "not_released". Null when no check ran.</summary>
    public string? AiReleaseVerification { get; set; }
    /// <summary>Legacy unbound figure; current Core does not publish it as release evidence.</summary>
    public long? AiVramReleasedMib { get; set; }
    /// <summary>Signed after-minus-before used MiB on the same observed adapter; not per-process attribution.</summary>
    public long? AiVramUsedChangeMib { get; set; }
}

public sealed class GamingProviderStatusDto
{
    public string Category { get; set; } = string.Empty;
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public bool Installed { get; set; }
    public bool Available { get; set; }
    public string? ExecutablePath { get; set; }
    public string Description { get; set; } = string.Empty;
}

public sealed class GamingActionRequest
{
    public string Action { get; set; } = string.Empty; // "enter", "exit", "suspend", "resume"
    public string? ProfileName { get; set; }
}

public sealed class RoleAutoAssignItem
{
    public string Role { get; set; } = string.Empty;
    public string ModelPath { get; set; } = string.Empty;
    public string ModelName { get; set; } = string.Empty;
    public string Reason { get; set; } = string.Empty;
}

public sealed class RoleAutoAssignResponse
{
    public bool Success { get; set; }
    public string Summary { get; set; } = string.Empty;
    public List<RoleAutoAssignItem> Assignments { get; set; } = new();
    /// <summary>Roles left unchanged, as "role: reason" (e.g. a role you assigned yourself is never replaced).</summary>
    public List<string> Skipped { get; set; } = new();
}
