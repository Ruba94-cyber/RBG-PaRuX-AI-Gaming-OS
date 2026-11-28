using PaRuX.Contracts;

namespace PaRuX.Server;

/// <summary>
/// Curated, live-verified discovery seeds for Model Hub and first-run advice, not quality-validated
/// winners. Capability tags decide which task groups a candidate appears in; they do not certify that
/// the model is good at that task. File identity, revision, licence, runtime compatibility, hardware
/// fit, and comparable local task-quality/performance evidence must still be checked separately.
/// </summary>
public static class RecommendedModelsService
{
    public static IReadOnlyList<RecommendedModel> List { get; } = new List<RecommendedModel>
    {
        // ---- Ultra-light / CPU / 4-8 GB RAM ----
        new()
        {
            Id = "qwen3-0-6b", Title = "Qwen3-0.6B", Category = "Ultra-light / low-RAM CPU",
            Description = "Very small general-chat candidate for tight RAM budgets. Suitable for quick offline replies on low-spec hosts; do not expect strong reasoning or coding.",
            HuggingFaceRepoId = "unsloth/Qwen3-0.6B-GGUF", ApproxParams = "0.6B", QuantHint = "IQ4_XS",
            CapabilityIds = new() { ModelCapabilityIds.GeneralChat },
            EstimatedSizeBytes = 367_804_096,
            DeclaredLicense = "apache-2.0", SizeBasis = "exact_hf_listing", RecommendedContextLength = 32768, RequiredBackend = "text"
        },
        new()
        {
            Id = "qwen3-1-7b", Title = "Qwen3-1.7B", Category = "Lightweight / CPU-friendly",
            Description = "Compact general-chat candidate for 8 GB RAM laptops or CPU-only fallback. Lighter footprint than 4B models at the cost of shallower knowledge.",
            HuggingFaceRepoId = "unsloth/Qwen3-1.7B-GGUF", ApproxParams = "1.7B", QuantHint = "IQ4_XS",
            CapabilityIds = new() { ModelCapabilityIds.GeneralChat },
            EstimatedSizeBytes = 1_010_383_424,
            DeclaredLicense = "apache-2.0", SizeBasis = "exact_hf_listing", RecommendedContextLength = 32768, RequiredBackend = "text"
        },
        new()
        {
            Id = "qwen3-4b", Title = "Qwen3-4B", Category = "Lightweight / low-VRAM fallback",
            Description = "Small general-chat candidate that is easier to fit on 4-6 GB GPUs or 16 GB RAM. Do not assume it matches larger models on reasoning or coding.",
            HuggingFaceRepoId = "Qwen/Qwen3-4B-GGUF", ApproxParams = "4B", QuantHint = "Q4_K_M or Q8_0",
            CapabilityIds = new() { ModelCapabilityIds.GeneralChat },
            EstimatedSizeBytes = 2_500_000_000,
            DeclaredLicense = "apache-2.0", SizeBasis = "exact_hf_listing", RecommendedContextLength = 32768, RequiredBackend = "text"
        },
        new()
        {
            Id = "qwen3-5-4b", Title = "Qwen3.5-4B", Category = "Compact multimodal chat & reasoning",
            Description = "Compact 4B candidate with reasoning and vision-projector support. Fits 4-8 GB GPUs or 16 GB RAM; verify vision projector pairing at download.",
            HuggingFaceRepoId = "unsloth/Qwen3.5-4B-GGUF", ApproxParams = "4B", QuantHint = "IQ4_XS",
            CapabilityIds = new() { ModelCapabilityIds.GeneralChat, ModelCapabilityIds.Reasoning, ModelCapabilityIds.Vision },
            EstimatedSizeBytes = 2_477_053_088,
            DeclaredLicense = "apache-2.0", HasVisionProjector = true, SizeBasis = "exact_hf_listing", RecommendedContextLength = 32768, RequiredBackend = "text"
        },
        new()
        {
            Id = "gemma-4-e4b", Title = "Gemma 4 E4B", Category = "Compact multimodal chat",
            Description = "Compact Gemma 4 multimodal candidate with vision-projector support for 6-8 GB GPUs.",
            HuggingFaceRepoId = "unsloth/gemma-4-E4B-it-GGUF", ApproxParams = "4B", QuantHint = "IQ4_XS",
            CapabilityIds = new() { ModelCapabilityIds.GeneralChat, ModelCapabilityIds.Vision },
            EstimatedSizeBytes = 4_715_416_704,
            DeclaredLicense = "apache-2.0", HasVisionProjector = true, SizeBasis = "exact_hf_listing", RecommendedContextLength = 32768, RequiredBackend = "text"
        },

        // ---- 8 GB VRAM Tier ----
        new()
        {
            Id = "qwen3-vl-4b", Title = "Qwen3-VL-4B-Instruct", Category = "Vision (low-VRAM)",
            Description = "Compact vision-language candidate for image understanding on 4-8 GB GPUs. Requires its paired mmproj projector.",
            HuggingFaceRepoId = "unsloth/Qwen3-VL-4B-Instruct-GGUF", ApproxParams = "4B", QuantHint = "IQ4_XS",
            CapabilityIds = new() { ModelCapabilityIds.GeneralChat, ModelCapabilityIds.Vision },
            EstimatedSizeBytes = 2_270_753_056,
            DeclaredLicense = "apache-2.0", HasVisionProjector = true, SizeBasis = "exact_hf_listing", RecommendedContextLength = 32768, RequiredBackend = "text"
        },
        new()
        {
            Id = "qwen3-vl-8b", Title = "Qwen3-VL-8B-Instruct", Category = "Vision (mid-range)",
            Description = "8B vision-language candidate for image understanding on 8-12 GB GPUs. Requires its paired mmproj projector.",
            HuggingFaceRepoId = "unsloth/Qwen3-VL-8B-Instruct-GGUF", ApproxParams = "8B", QuantHint = "IQ4_XS",
            CapabilityIds = new() { ModelCapabilityIds.GeneralChat, ModelCapabilityIds.Vision },
            EstimatedSizeBytes = 4_585_000_000,
            DeclaredLicense = "apache-2.0", HasVisionProjector = true, SizeBasis = "exact_hf_listing", RecommendedContextLength = 32768, RequiredBackend = "text"
        },
        new()
        {
            Id = "qwen3-5-9b", Title = "Qwen3.5-9B", Category = "General chat, reasoning & vision (8 GB+)",
            Description = "Mid-size 9B candidate with reasoning and vision-projector support, sized for 8-12 GB GPUs.",
            HuggingFaceRepoId = "unsloth/Qwen3.5-9B-GGUF", ApproxParams = "9B", QuantHint = "IQ4_XS",
            CapabilityIds = new() { ModelCapabilityIds.GeneralChat, ModelCapabilityIds.Reasoning, ModelCapabilityIds.Vision },
            EstimatedSizeBytes = 5_168_653_536,
            DeclaredLicense = "apache-2.0", HasVisionProjector = true, SizeBasis = "exact_hf_listing", RecommendedContextLength = 32768, RequiredBackend = "text"
        },
        new()
        {
            Id = "qwen3-8b", Title = "Qwen3-8B", Category = "General chat (8 GB VRAM)",
            Description = "Balanced 8B general-chat candidate for 8 GB GPUs.",
            HuggingFaceRepoId = "Qwen/Qwen3-8B-GGUF", ApproxParams = "8B", QuantHint = "Q4_K_M",
            CapabilityIds = new() { ModelCapabilityIds.GeneralChat, ModelCapabilityIds.Reasoning },
            EstimatedSizeBytes = 5_025_000_000,
            DeclaredLicense = "apache-2.0", SizeBasis = "exact_hf_listing", RecommendedContextLength = 32768, RequiredBackend = "text"
        },
        new()
        {
            Id = "qwen2-5-coder-7b", Title = "Qwen2.5-Coder-7B-Instruct", Category = "Coding (8 GB VRAM)",
            Description = "Code-specialist 7B candidate sized for 8 GB GPUs. Evaluate on your own coding tasks before replacing a current default.",
            HuggingFaceRepoId = "unsloth/Qwen2.5-Coder-7B-Instruct-GGUF", ApproxParams = "7B", QuantHint = "Q4_K_M",
            CapabilityIds = new() { ModelCapabilityIds.GeneralChat, ModelCapabilityIds.Coding },
            EstimatedSizeBytes = 4_683_073_504,
            DeclaredLicense = "apache-2.0", SizeBasis = "exact_hf_listing", RecommendedContextLength = 32768, RequiredBackend = "text"
        },
        new()
        {
            Id = "deepseek-r1-distill-qwen-7b", Title = "DeepSeek-R1-Distill-Qwen-7B", Category = "Reasoning (8 GB VRAM)",
            Description = "Compact reasoning candidate for 8 GB GPUs. Longer reasoning traces do not guarantee correctness.",
            HuggingFaceRepoId = "unsloth/DeepSeek-R1-Distill-Qwen-7B-GGUF", ApproxParams = "7B", QuantHint = "Q4_K_M",
            CapabilityIds = new() { ModelCapabilityIds.GeneralChat, ModelCapabilityIds.Reasoning },
            EstimatedSizeBytes = 4_683_000_000,
            DeclaredLicense = "apache-2.0", SizeBasis = "exact_hf_listing", RecommendedContextLength = 32768, RequiredBackend = "text"
        },
        new()
        {
            Id = "dolphin-3-0-llama3-1-8b", Title = "Dolphin 3.0 Llama 3.1 8B (uncensored)", Category = "General chat, uncensored (8 GB VRAM)",
            Description = "Explicit uncensored-content-profile alternative for 8 GB GPUs. User choice only; PaRuX safety controls still apply.",
            HuggingFaceRepoId = "bartowski/Dolphin3.0-Llama3.1-8B-GGUF", ApproxParams = "8B", QuantHint = "IQ4_XS",
            CapabilityIds = new() { ModelCapabilityIds.GeneralChat },
            ContentProfileId = ModelContentProfileIds.Uncensored,
            EstimatedSizeBytes = 4_445_000_000,
            DeclaredLicense = "llama3.1", SizeBasis = "exact_hf_listing", RecommendedContextLength = 32768, RequiredBackend = "text"
        },

        // ---- 12 GB VRAM Tier ----
        new()
        {
            Id = "mistral-nemo-12b", Title = "Mistral Nemo 12B Instruct", Category = "General chat (12 GB VRAM)",
            Description = "12B multilingual general-chat candidate sized for 12 GB GPUs.",
            HuggingFaceRepoId = "bartowski/Mistral-Nemo-Instruct-2407-GGUF", ApproxParams = "12B", QuantHint = "IQ4_XS",
            CapabilityIds = new() { ModelCapabilityIds.GeneralChat },
            EstimatedSizeBytes = 6_743_000_000,
            DeclaredLicense = "apache-2.0", SizeBasis = "exact_hf_listing", RecommendedContextLength = 32768, RequiredBackend = "text"
        },
        new()
        {
            Id = "gemma-3-12b", Title = "Gemma 3 12B Instruct", Category = "General chat & vision (12 GB VRAM)",
            Description = "12B multimodal Gemma 3 candidate for 12 GB GPUs with vision-projector support.",
            HuggingFaceRepoId = "unsloth/gemma-3-12b-it-GGUF", ApproxParams = "12B", QuantHint = "IQ4_XS",
            CapabilityIds = new() { ModelCapabilityIds.GeneralChat, ModelCapabilityIds.Vision },
            EstimatedSizeBytes = 6_550_000_000,
            DeclaredLicense = "gemma", HasVisionProjector = true, SizeBasis = "exact_hf_listing", RecommendedContextLength = 32768, RequiredBackend = "text"
        },
        new()
        {
            Id = "qwen3-14b", Title = "Qwen3-14B", Category = "General chat & reasoning (12-16 GB VRAM)",
            Description = "14B general-chat and reasoning candidate sized for 12-16 GB GPUs.",
            HuggingFaceRepoId = "unsloth/Qwen3-14B-GGUF", ApproxParams = "14B", QuantHint = "IQ4_XS",
            CapabilityIds = new() { ModelCapabilityIds.GeneralChat, ModelCapabilityIds.Reasoning },
            EstimatedSizeBytes = 8_139_000_000,
            DeclaredLicense = "apache-2.0", SizeBasis = "exact_hf_listing", RecommendedContextLength = 32768, RequiredBackend = "text"
        },
        new()
        {
            Id = "qwen2-5-coder-14b", Title = "Qwen2.5-Coder-14B-Instruct", Category = "Coding (12-16 GB VRAM)",
            Description = "Code-specialist 14B candidate sized for 12-16 GB GPUs.",
            HuggingFaceRepoId = "unsloth/Qwen2.5-Coder-14B-Instruct-GGUF", ApproxParams = "14B", QuantHint = "Q4_K_M",
            CapabilityIds = new() { ModelCapabilityIds.GeneralChat, ModelCapabilityIds.Coding },
            EstimatedSizeBytes = 8_988_110_240,
            DeclaredLicense = "apache-2.0", SizeBasis = "exact_hf_listing", RecommendedContextLength = 32768, RequiredBackend = "text"
        },
        new()
        {
            Id = "deepseek-r1-distill-qwen-14b", Title = "DeepSeek-R1-Distill-Qwen-14B", Category = "Reasoning (12-16 GB VRAM)",
            Description = "14B reasoning candidate for 12-16 GB GPUs.",
            HuggingFaceRepoId = "unsloth/DeepSeek-R1-Distill-Qwen-14B-GGUF", ApproxParams = "14B", QuantHint = "Q4_K_M",
            CapabilityIds = new() { ModelCapabilityIds.GeneralChat, ModelCapabilityIds.Reasoning },
            EstimatedSizeBytes = 8_988_000_000,
            DeclaredLicense = "apache-2.0", SizeBasis = "exact_hf_listing", RecommendedContextLength = 32768, RequiredBackend = "text"
        },
        new()
        {
            Id = "phi-4-reasoning-plus", Title = "Phi-4 Reasoning Plus", Category = "Reasoning (12 GB+ VRAM)",
            Description = "14B reasoning candidate with MIT licence for math and structured logic tasks.",
            HuggingFaceRepoId = "unsloth/Phi-4-reasoning-plus-GGUF", ApproxParams = "14B", QuantHint = "IQ4_XS",
            CapabilityIds = new() { ModelCapabilityIds.GeneralChat, ModelCapabilityIds.Reasoning },
            EstimatedSizeBytes = 7_956_000_000,
            DeclaredLicense = "mit", SizeBasis = "exact_hf_listing", RecommendedContextLength = 32768, RequiredBackend = "text"
        },
        new()
        {
            Id = "qwen3-14b-abliterated", Title = "Qwen3-14B Uncensored (abliterated)", Category = "General chat, uncensored (12-16 GB VRAM)",
            Description = "14B explicit uncensored-content-profile alternative for 12-16 GB GPUs. PaRuX safety controls still apply.",
            HuggingFaceRepoId = "mradermacher/Qwen3-14B-abliterated-GGUF", ApproxParams = "14B", QuantHint = "IQ4_XS",
            CapabilityIds = new() { ModelCapabilityIds.GeneralChat, ModelCapabilityIds.Reasoning },
            ContentProfileId = ModelContentProfileIds.Uncensored,
            EstimatedSizeBytes = 8_180_362_048,
            DeclaredLicense = "apache-2.0", SizeBasis = "exact_hf_listing", RecommendedContextLength = 32768, RequiredBackend = "text"
        },

        // ---- 16 GB VRAM Tier ----
        new()
        {
            Id = "qwen3-8-27b", Title = "Qwen3.8-27B", Category = "General chat (flagship)",
            Description = "Larger general-chat candidate. Quality and speed depend on the exact file, runtime, context and task; it is not a validated universal default.",
            HuggingFaceRepoId = "unsloth/Qwen3.8-27B-GGUF", ApproxParams = "27B", QuantHint = "IQ4_XS (~13.26 GiB tested locally); other quants differ",
            CapabilityIds = new() { ModelCapabilityIds.GeneralChat, ModelCapabilityIds.Reasoning, ModelCapabilityIds.Vision },
            EstimatedSizeBytes = 14_238_000_000,
            EstimatedRuntimeMemoryFactor = 1.15,
            DeclaredLicense = "apache-2.0", HasVisionProjector = true, SizeBasis = "exact_hf_listing", RecommendedContextLength = 32768, RequiredBackend = "text"
        },
        new()
        {
            Id = "qwen3-8-27b-uncensored", Title = "Qwen3.8-27B Uncensored (abliterated)", Category = "General chat, uncensored",
            Description = "Explicit uncensored-content-profile alternative. This is a user preference, not a quality guarantee or a default; PaRuX safety controls still apply.",
            HuggingFaceRepoId = "huihui-ai/Huihui-Qwen3.8-27B-abliterated-GGUF", ApproxParams = "27B", QuantHint = "IQ4_XS or Q4_K_M for 16GB VRAM",
            CapabilityIds = new() { ModelCapabilityIds.GeneralChat, ModelCapabilityIds.Reasoning, ModelCapabilityIds.Vision },
            ContentProfileId = ModelContentProfileIds.Uncensored,
            EstimatedSizeBytes = 16_200_000_000,
            DeclaredLicense = "apache-2.0", HasVisionProjector = true, SizeBasis = "exact_hf_listing", RecommendedContextLength = 32768, RequiredBackend = "text"
        },
        new()
        {
            Id = "gemma-4-26b-a4b", Title = "Gemma 4 26B-A4B (MoE)", Category = "General chat & reasoning (MoE, 16 GB+)",
            Description = "Mixture-of-experts multimodal candidate with vision-projector support. Evaluate actual runtime speed locally.",
            HuggingFaceRepoId = "unsloth/gemma-4-26B-A4B-it-GGUF", ApproxParams = "26B (A4B active)", QuantHint = "UD-IQ4_XS",
            CapabilityIds = new() { ModelCapabilityIds.GeneralChat, ModelCapabilityIds.Reasoning, ModelCapabilityIds.Vision },
            EstimatedSizeBytes = 13_597_177_568,
            DeclaredLicense = "apache-2.0", HasVisionProjector = true, SizeBasis = "exact_hf_listing", RecommendedContextLength = 32768, RequiredBackend = "text"
        },
        new()
        {
            Id = "mistral-small-3-2-24b", Title = "Mistral Small 3.2 24B Instruct", Category = "General chat, multilingual, vision",
            Description = "General-chat and vision candidate with multilingual support. Exact quality, fit and responsiveness remain workload- and runtime-dependent.",
            HuggingFaceRepoId = "bartowski/mistralai_Mistral-Small-3.2-24B-Instruct-2506-GGUF", ApproxParams = "24B", QuantHint = "Q4_K_M for 16GB VRAM",
            CapabilityIds = new() { ModelCapabilityIds.GeneralChat, ModelCapabilityIds.Vision },
            EstimatedSizeBytes = 14_400_000_000,
            DeclaredLicense = "apache-2.0", HasVisionProjector = true, SizeBasis = "exact_hf_listing", RecommendedContextLength = 32768, RequiredBackend = "text"
        },
        new()
        {
            Id = "devstral-small-2505", Title = "Devstral Small 24B", Category = "Coding (16 GB VRAM)",
            Description = "Software-engineering and agentic coding candidate sized for 16 GB GPUs.",
            HuggingFaceRepoId = "unsloth/Devstral-Small-2505-GGUF", ApproxParams = "24B", QuantHint = "IQ4_XS",
            CapabilityIds = new() { ModelCapabilityIds.GeneralChat, ModelCapabilityIds.Coding },
            EstimatedSizeBytes = 12_779_893_824,
            DeclaredLicense = "apache-2.0", SizeBasis = "exact_hf_listing", RecommendedContextLength = 32768, RequiredBackend = "text"
        },
        new()
        {
            Id = "magistral-small-2506", Title = "Magistral Small 24B", Category = "Reasoning (16 GB VRAM)",
            Description = "Reasoning-focused 24B candidate sized for 16 GB GPUs.",
            HuggingFaceRepoId = "unsloth/Magistral-Small-2506-GGUF", ApproxParams = "24B", QuantHint = "IQ4_XS",
            CapabilityIds = new() { ModelCapabilityIds.GeneralChat, ModelCapabilityIds.Reasoning },
            EstimatedSizeBytes = 12_779_888_160,
            DeclaredLicense = "apache-2.0", SizeBasis = "exact_hf_listing", RecommendedContextLength = 32768, RequiredBackend = "text"
        },
        new()
        {
            Id = "gemma-3-27b-qat", Title = "Gemma 3 27B Instruct", Category = "General chat & vision (16 GB+ VRAM)",
            Description = "27B multimodal Gemma 3 candidate from an ungated GGUF repository. Compare its task quality locally before preferring it.",
            HuggingFaceRepoId = "unsloth/gemma-3-27b-it-GGUF", ApproxParams = "27B", QuantHint = "IQ4_XS",
            CapabilityIds = new() { ModelCapabilityIds.GeneralChat, ModelCapabilityIds.Reasoning, ModelCapabilityIds.Vision },
            EstimatedSizeBytes = 14_764_000_000,
            DeclaredLicense = "gemma", HasVisionProjector = true, SizeBasis = "exact_hf_listing", RecommendedContextLength = 32768, RequiredBackend = "text"
        },
        new()
        {
            Id = "dolphin-mistral-24b-venice", Title = "Dolphin Mistral 24B Venice (uncensored)", Category = "General chat, uncensored (16 GB VRAM)",
            Description = "24B explicit uncensored-content-profile alternative for 16 GB GPUs. PaRuX safety controls still apply.",
            HuggingFaceRepoId = "bartowski/cognitivecomputations_Dolphin-Mistral-24B-Venice-Edition-GGUF", ApproxParams = "24B", QuantHint = "IQ4_XS",
            CapabilityIds = new() { ModelCapabilityIds.GeneralChat },
            ContentProfileId = ModelContentProfileIds.Uncensored,
            EstimatedSizeBytes = 12_758_915_456,
            DeclaredLicense = "apache-2.0", SizeBasis = "exact_hf_listing", RecommendedContextLength = 32768, RequiredBackend = "text"
        },

        // ---- 24 GB+ VRAM Tier ----
        new()
        {
            Id = "qwen3-30b-a3b", Title = "Qwen3-30B-A3B", Category = "General chat (mixture-of-experts)",
            Description = "Mixture-of-experts general-chat candidate. Active parameters alone do not predict end-to-end speed or quality; evaluate the exact runtime and task.",
            HuggingFaceRepoId = "Qwen/Qwen3-30B-A3B-GGUF", ApproxParams = "30B (A3B active)", QuantHint = "Q4_K_M",
            CapabilityIds = new() { ModelCapabilityIds.GeneralChat, ModelCapabilityIds.Reasoning },
            EstimatedSizeBytes = 18_554_000_000,
            DeclaredLicense = "apache-2.0", SizeBasis = "exact_hf_listing", RecommendedContextLength = 32768, RequiredBackend = "text"
        },
        new()
        {
            Id = "qwen3-coder-30b-a3b", Title = "Qwen3-Coder-30B-A3B-Instruct", Category = "Coding (MoE, 24 GB VRAM)",
            Description = "Mixture-of-experts coding candidate sized for 20-24 GB GPUs.",
            HuggingFaceRepoId = "unsloth/Qwen3-Coder-30B-A3B-Instruct-GGUF", ApproxParams = "30B (A3B active)", QuantHint = "IQ4_XS",
            CapabilityIds = new() { ModelCapabilityIds.GeneralChat, ModelCapabilityIds.Coding },
            EstimatedSizeBytes = 16_374_000_000,
            DeclaredLicense = "apache-2.0", SizeBasis = "exact_hf_listing", RecommendedContextLength = 32768, RequiredBackend = "text"
        },
        new()
        {
            Id = "gemma-4-31b", Title = "Gemma 4 31B Instruct", Category = "General chat, reasoning & vision (24 GB VRAM)",
            Description = "31B dense Gemma 4 multimodal candidate for 24 GB GPUs.",
            HuggingFaceRepoId = "unsloth/gemma-4-31B-it-GGUF", ApproxParams = "31B", QuantHint = "IQ4_XS",
            CapabilityIds = new() { ModelCapabilityIds.GeneralChat, ModelCapabilityIds.Reasoning, ModelCapabilityIds.Vision },
            EstimatedSizeBytes = 16_372_460_480,
            DeclaredLicense = "apache-2.0", HasVisionProjector = true, SizeBasis = "exact_hf_listing", RecommendedContextLength = 32768, RequiredBackend = "text"
        },
        new()
        {
            Id = "deepseek-r1-distill-qwen-32b", Title = "DeepSeek-R1-Distill-Qwen-32B", Category = "Deep reasoning / math / logic",
            Description = "Reasoning-focused candidate for evaluation on multi-step tasks. Longer reasoning traces are not evidence of correctness by themselves.",
            HuggingFaceRepoId = "unsloth/DeepSeek-R1-Distill-Qwen-32B-GGUF", ApproxParams = "32B", QuantHint = "Q4_K_M for 24GB VRAM",
            CapabilityIds = new() { ModelCapabilityIds.GeneralChat, ModelCapabilityIds.Reasoning },
            EstimatedSizeBytes = 19_853_000_000,
            DeclaredLicense = "apache-2.0", SizeBasis = "exact_hf_listing", RecommendedContextLength = 32768, RequiredBackend = "text"
        },
        new()
        {
            Id = "qwen2-5-coder-32b", Title = "Qwen2.5-Coder-32B-Instruct", Category = "Coding",
            Description = "Code-specialist candidate for code generation, review and patch tasks; promotion requires passing task-specific tests against the incumbent.",
            HuggingFaceRepoId = "Qwen/Qwen2.5-Coder-32B-Instruct-GGUF", ApproxParams = "32B", QuantHint = "Q4_K_M for 24GB VRAM",
            CapabilityIds = new() { ModelCapabilityIds.GeneralChat, ModelCapabilityIds.Coding },
            EstimatedSizeBytes = 19_851_335_840,
            DeclaredLicense = "apache-2.0", SizeBasis = "exact_hf_listing", RecommendedContextLength = 32768, RequiredBackend = "text"
        },
        new()
        {
            Id = "qwen3-vl-32b", Title = "Qwen3-VL-32B-Instruct", Category = "Vision",
            Description = "Vision-language candidate for image understanding. This entry is not evidence of local visual quality or a replacement for image generation/editing models.",
            HuggingFaceRepoId = "unsloth/Qwen3-VL-32B-Instruct-GGUF", ApproxParams = "32B", QuantHint = "IQ4_XS / Q4_K_M for 24GB VRAM",
            CapabilityIds = new() { ModelCapabilityIds.Vision },
            EstimatedSizeBytes = 17_714_800_000,
            DeclaredLicense = "apache-2.0", HasVisionProjector = true, SizeBasis = "exact_hf_listing", RecommendedContextLength = 32768, RequiredBackend = "text"
        },

        // ---- 48 GB+ / Workstation Tier ----
        new()
        {
            Id = "llama-3-3-70b", Title = "Llama 3.3 70B Instruct", Category = "General chat (large, needs 40GB+ or CPU offload)",
            Description = "Large general-chat candidate with substantial storage and memory requirements. Parameter count alone does not establish task quality or acceptable latency.",
            HuggingFaceRepoId = "unsloth/Llama-3.3-70B-Instruct-GGUF", ApproxParams = "70B", QuantHint = "IQ4_XS (~35.3 GiB) or Q4_K_M (~42 GiB)",
            CapabilityIds = new() { ModelCapabilityIds.GeneralChat, ModelCapabilityIds.Reasoning, ModelCapabilityIds.Coding },
            EstimatedSizeBytes = 37_935_000_000,
            DeclaredLicense = "llama3.3", SizeBasis = "exact_hf_listing", RecommendedContextLength = 32768, RequiredBackend = "text"
        },

        // ---- Documents & RAG (GGUF Embeddings & Rerankers) ----
        new()
        {
            Id = "nomic-embed-text-v1-5", Title = "Nomic Embed Text v1.5 (GGUF)", Category = "Documents & RAG (fast embedding)",
            Description = "Lightweight GGUF text-embedding candidate for local document search and RAG indexing.",
            HuggingFaceRepoId = "nomic-ai/nomic-embed-text-v1.5-GGUF", ApproxParams = "0.14B", QuantHint = "Q4_0 or F16",
            CapabilityIds = new() { ModelCapabilityIds.DocumentsRag },
            EstimatedSizeBytes = 75_000_000,
            DeclaredLicense = "apache-2.0", SizeBasis = "exact_hf_listing", RecommendedContextLength = 8192, RequiredBackend = "text"
        },
        new()
        {
            Id = "bge-m3-gguf", Title = "BGE-M3 Multilingual (GGUF)", Category = "Documents & RAG (multilingual embedding)",
            Description = "Multilingual GGUF embedding candidate for cross-language document retrieval.",
            HuggingFaceRepoId = "gpustack/bge-m3-GGUF", ApproxParams = "0.6B", QuantHint = "Q4_0 or F16",
            CapabilityIds = new() { ModelCapabilityIds.DocumentsRag },
            EstimatedSizeBytes = 421_558_336,
            DeclaredLicense = "mit", SizeBasis = "exact_hf_listing", RecommendedContextLength = 8192, RequiredBackend = "text"
        },
        new()
        {
            Id = "qwen3-reranker-0-6b", Title = "Qwen3-Reranker-0.6B (GGUF)", Category = "Documents & RAG (reranker)",
            Description = "Compact GGUF cross-encoder reranker candidate to refine retrieved document chunks.",
            HuggingFaceRepoId = "ggml-org/Qwen3-Reranker-0.6B-Q8_0-GGUF", ApproxParams = "0.6B", QuantHint = "Q8_0",
            CapabilityIds = new() { ModelCapabilityIds.DocumentsRag },
            EstimatedSizeBytes = 639_153_184,
            DeclaredLicense = "apache-2.0", SizeBasis = "exact_hf_listing", RecommendedContextLength = 8192, RequiredBackend = "text"
        },
        new()
        {
            Id = "qwen3-embedding-4b", Title = "Qwen3-Embedding-4B (GGUF)", Category = "Documents & RAG (high-capacity embedding)",
            Description = "Higher-capacity multilingual GGUF embedding candidate for GPU-accelerated RAG retrieval.",
            HuggingFaceRepoId = "Qwen/Qwen3-Embedding-4B-GGUF", ApproxParams = "4B", QuantHint = "Q4_K_M",
            CapabilityIds = new() { ModelCapabilityIds.DocumentsRag },
            EstimatedSizeBytes = 2_500_000_000,
            DeclaredLicense = "apache-2.0", SizeBasis = "exact_hf_listing", RecommendedContextLength = 32768, RequiredBackend = "text"
        },
    };
}
