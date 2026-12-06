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
            Id = "qwen4-35b-a3b", Title = "Qwen4-35B-A3B (MoE)", Category = "General chat & reasoning (Mixture-of-Experts)",
            Description = "Mixture-of-experts candidate: 35B parameters in total, about 3B active per token, with its own MTP draft head. PaRuX picks the quantisation that suits this PC from the repository's real files: the largest Dynamic file whose weights stay in the GPU (or GPU plus RAM) without dropping below the quality floor for a model of this kind. Part of the file is a table the runtime reads from disk on demand and is not counted as held in memory. Needs a llama.cpp build that lists the qwen4exp architecture. Speed and quality depend on the PC; measure on yours.",
            HuggingFaceRepoId = "unsloth/Qwen4-35B-A3B-GGUF", ApproxParams = "35B (A3B active)", QuantHint = "Dynamic quantisation chosen for this PC",
            CapabilityIds = new() { ModelCapabilityIds.GeneralChat, ModelCapabilityIds.Reasoning, ModelCapabilityIds.Coding, ModelCapabilityIds.DocumentsRag },
            EstimatedSizeBytes = 26_612_994_336,
            OnDemandBytes = 11_520_258_240,
            MixtureOfExperts = true,
            QuantVariants = new()
            {
                new() { Label = "IQ2_XXS", SetName = "UD-IQ2_XXS", TotalBytes = 23396782368, OnDemandBytes = 11520258240 },
                new() { Label = "IQ2_XS", SetName = "UD-IQ2_XS", TotalBytes = 24474366240, OnDemandBytes = 11520258240 },
                new() { Label = "IQ2_S", SetName = "UD-IQ2_S", TotalBytes = 25540333856, OnDemandBytes = 11520258240 },
                new() { Label = "IQ2_M", SetName = "UD-IQ2_M", TotalBytes = 26612994336, OnDemandBytes = 11520258240 },
                new() { Label = "Q2_K_XL", SetName = "UD-Q2_K_XL", TotalBytes = 27681796384, OnDemandBytes = 11520258240 },
                new() { Label = "IQ3_XXS", SetName = "UD-IQ3_XXS", TotalBytes = 28735222048, OnDemandBytes = 11520258240 },
                new() { Label = "IQ3_S", SetName = "UD-IQ3_S", TotalBytes = 29809193248, OnDemandBytes = 11520258240 },
                new() { Label = "Q3_K_XL", SetName = "UD-Q3_K_XL", TotalBytes = 30881001760, OnDemandBytes = 11520258240 },
                new() { Label = "IQ4_XS", SetName = "UD-IQ4_XS", TotalBytes = 32036540704, OnDemandBytes = 11520258240 },
                new() { Label = "Q4_K_M", SetName = "UD-Q4_K_M", TotalBytes = 35184587040, OnDemandBytes = 11520258240 },
                new() { Label = "Q4_K_XL", SetName = "UD-Q4_K_XL", TotalBytes = 36239364384, OnDemandBytes = 11520258240 },
                new() { Label = "Q5_K_M", SetName = "UD-Q5_K_M", TotalBytes = 42378167072, OnDemandBytes = 15360344256 },
                new() { Label = "Q6_K", SetName = "UD-Q6_K", TotalBytes = 50947469600, OnDemandBytes = 21760487616 },
                new() { Label = "Q8_K_XL", SetName = "UD-Q8_K_XL", TotalBytes = 62290657568, OnDemandBytes = 21760487616 },
            },
            // Measured: 14.06 GiB of weights used 14.56 GiB of VRAM at an 8k context (factor 1.04); 1.06 keeps a margin.
            EstimatedRuntimeMemoryFactor = 1.06,
            DeclaredLicense = "apache-2.0", SizeBasis = "exact_hf_listing", RecommendedContextLength = 32768, RequiredBackend = "text",
            Architecture = "qwen4exp"
        },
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
            CapabilityIds = new() { ModelCapabilityIds.GeneralChat, ModelCapabilityIds.Reasoning, ModelCapabilityIds.Vision, ModelCapabilityIds.DocumentsRag },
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

        // ---- Uncensored Parity Across Capabilities & Tiers (abliterated / uncensored) ----
        new()
        {
            Id = "huihui-qwen3-5-4b-abliterated", Title = "Huihui-Qwen3.5-4B Abliterated", Category = "General chat, uncensored (4-6 GB VRAM)",
            Description = "Compact abliterated Qwen3.5 4B chat candidate for low-VRAM GPUs or 16 GB RAM. User preference only; PaRuX safety controls still apply.",
            HuggingFaceRepoId = "mradermacher/Huihui-Qwen3.5-4B-abliterated-GGUF", ApproxParams = "4B", QuantHint = "IQ4_XS",
            CapabilityIds = new() { ModelCapabilityIds.GeneralChat },
            ContentProfileId = ModelContentProfileIds.Uncensored,
            EstimatedSizeBytes = 2_450_388_288,
            DeclaredLicense = "apache-2.0", SizeBasis = "exact_hf_listing", RecommendedContextLength = 32768, RequiredBackend = "text"
        },
        new()
        {
            Id = "huihui-qwen3-5-9b-abliterated", Title = "Huihui-Qwen3.5-9B Abliterated", Category = "General chat, reasoning & RAG, uncensored (8 GB VRAM)",
            Description = "Mid-size 9B abliterated Qwen3.5 candidate for general chat, reasoning, and document QA on 8-12 GB GPUs.",
            HuggingFaceRepoId = "mradermacher/Huihui-Qwen3.5-9B-abliterated-GGUF", ApproxParams = "9B", QuantHint = "IQ4_XS",
            CapabilityIds = new() { ModelCapabilityIds.GeneralChat, ModelCapabilityIds.Reasoning, ModelCapabilityIds.DocumentsRag },
            ContentProfileId = ModelContentProfileIds.Uncensored,
            EstimatedSizeBytes = 5_102_069_120,
            DeclaredLicense = "apache-2.0", SizeBasis = "exact_hf_listing", RecommendedContextLength = 32768, RequiredBackend = "text"
        },
        new()
        {
            Id = "qwen2-5-coder-7b-abliterated", Title = "Qwen2.5-Coder-7B-Instruct Abliterated", Category = "Coding, uncensored (8 GB VRAM)",
            Description = "Uncensored 7B coding specialist candidate sized for 8 GB GPUs.",
            HuggingFaceRepoId = "bartowski/Qwen2.5-Coder-7B-Instruct-abliterated-GGUF", ApproxParams = "7B", QuantHint = "IQ4_XS",
            CapabilityIds = new() { ModelCapabilityIds.GeneralChat, ModelCapabilityIds.Coding },
            ContentProfileId = ModelContentProfileIds.Uncensored,
            EstimatedSizeBytes = 4_218_473_312,
            DeclaredLicense = "apache-2.0", SizeBasis = "exact_hf_listing", RecommendedContextLength = 32768, RequiredBackend = "text"
        },
        new()
        {
            Id = "qwen2-5-coder-14b-abliterated", Title = "Qwen2.5-Coder-14B-Instruct Abliterated", Category = "Coding, uncensored (12-16 GB VRAM)",
            Description = "Uncensored 14B coding specialist candidate sized for 12-16 GB GPUs.",
            HuggingFaceRepoId = "bartowski/Qwen2.5-Coder-14B-Instruct-abliterated-GGUF", ApproxParams = "14B", QuantHint = "IQ4_XS",
            CapabilityIds = new() { ModelCapabilityIds.GeneralChat, ModelCapabilityIds.Coding },
            ContentProfileId = ModelContentProfileIds.Uncensored,
            EstimatedSizeBytes = 8_119_841_120,
            DeclaredLicense = "apache-2.0", SizeBasis = "exact_hf_listing", RecommendedContextLength = 32768, RequiredBackend = "text"
        },
        new()
        {
            Id = "qwen2-5-coder-32b-abliterated", Title = "Qwen2.5-Coder-32B-Instruct Abliterated", Category = "Coding, uncensored (24 GB VRAM)",
            Description = "Uncensored 32B coding specialist candidate sized for 24 GB GPUs.",
            HuggingFaceRepoId = "bartowski/Qwen2.5-Coder-32B-Instruct-abliterated-GGUF", ApproxParams = "32B", QuantHint = "IQ4_XS",
            CapabilityIds = new() { ModelCapabilityIds.GeneralChat, ModelCapabilityIds.Coding },
            ContentProfileId = ModelContentProfileIds.Uncensored,
            EstimatedSizeBytes = 17_693_154_400,
            DeclaredLicense = "apache-2.0", SizeBasis = "exact_hf_listing", RecommendedContextLength = 32768, RequiredBackend = "text"
        },
        new()
        {
            Id = "deepseek-r1-qwen3-8b-abliterated", Title = "DeepSeek-R1-0528-Qwen3-8B Abliterated", Category = "Reasoning, uncensored (8 GB VRAM)",
            Description = "Uncensored 8B reasoning candidate for 8 GB GPUs.",
            HuggingFaceRepoId = "noteventhrice/DeepSeek-R1-0528-Qwen3-8B-abliterated-Q4_K_M-GGUF", ApproxParams = "8B", QuantHint = "Q4_K_M",
            CapabilityIds = new() { ModelCapabilityIds.GeneralChat, ModelCapabilityIds.Reasoning },
            ContentProfileId = ModelContentProfileIds.Uncensored,
            EstimatedSizeBytes = 5_027_783_168,
            DeclaredLicense = "mit", SizeBasis = "exact_hf_listing", RecommendedContextLength = 32768, RequiredBackend = "text"
        },
        new()
        {
            Id = "deepseek-r1-distill-qwen-14b-abliterated", Title = "DeepSeek-R1-Distill-Qwen-14B Abliterated", Category = "Reasoning, uncensored (12-16 GB VRAM)",
            Description = "Uncensored 14B reasoning candidate for 12-16 GB GPUs.",
            HuggingFaceRepoId = "mradermacher/DeepSeek-R1-Distill-Qwen-14B-abliterated-v2-GGUF", ApproxParams = "14B", QuantHint = "IQ4_XS",
            CapabilityIds = new() { ModelCapabilityIds.GeneralChat, ModelCapabilityIds.Reasoning },
            ContentProfileId = ModelContentProfileIds.Uncensored,
            EstimatedSizeBytes = 8_186_196_032,
            DeclaredLicense = "mit", SizeBasis = "exact_hf_listing", RecommendedContextLength = 32768, RequiredBackend = "text"
        },
        new()
        {
            Id = "deepseek-r1-distill-qwen-32b-abliterated", Title = "DeepSeek-R1-Distill-Qwen-32B Abliterated", Category = "Reasoning, uncensored (24 GB VRAM)",
            Description = "Uncensored 32B reasoning candidate for 24 GB GPUs.",
            HuggingFaceRepoId = "bartowski/DeepSeek-R1-Distill-Qwen-32B-abliterated-GGUF", ApproxParams = "32B", QuantHint = "IQ4_XS",
            CapabilityIds = new() { ModelCapabilityIds.GeneralChat, ModelCapabilityIds.Reasoning },
            ContentProfileId = ModelContentProfileIds.Uncensored,
            EstimatedSizeBytes = 17_693_153_888,
            DeclaredLicense = "mit", SizeBasis = "exact_hf_listing", RecommendedContextLength = 32768, RequiredBackend = "text"
        },
        new()
        {
            Id = "huihui-qwen3-vl-4b-abliterated", Title = "Huihui-Qwen3-VL-4B-Instruct Abliterated", Category = "Vision, uncensored (low-VRAM)",
            Description = "Uncensored 4B vision-language candidate for 4-8 GB GPUs. Requires its paired mmproj projector.",
            HuggingFaceRepoId = "noctrex/Huihui-Qwen3-VL-4B-Instruct-abliterated-GGUF", ApproxParams = "4B", QuantHint = "IQ4_XS",
            CapabilityIds = new() { ModelCapabilityIds.GeneralChat, ModelCapabilityIds.Vision },
            ContentProfileId = ModelContentProfileIds.Uncensored,
            EstimatedSizeBytes = 2_270_752_960,
            DeclaredLicense = "apache-2.0", HasVisionProjector = true, SizeBasis = "exact_hf_listing", RecommendedContextLength = 32768, RequiredBackend = "text"
        },
        new()
        {
            Id = "huihui-qwen3-vl-32b-abliterated", Title = "Huihui-Qwen3-VL-32B-Instruct Abliterated", Category = "Vision, uncensored (24 GB VRAM)",
            Description = "Uncensored 32B vision-language candidate for 24 GB GPUs. Requires its paired mmproj projector.",
            HuggingFaceRepoId = "mradermacher/Huihui-Qwen3-VL-32B-Instruct-abliterated-GGUF", ApproxParams = "32B", QuantHint = "IQ4_XS",
            CapabilityIds = new() { ModelCapabilityIds.Vision },
            ContentProfileId = ModelContentProfileIds.Uncensored,
            EstimatedSizeBytes = 17_854_336_864,
            DeclaredLicense = "apache-2.0", HasVisionProjector = true, SizeBasis = "exact_hf_listing", RecommendedContextLength = 32768, RequiredBackend = "text"
        },
    };

    /// <summary>Bilingual EN/IT purpose and best-for guidance for curated recommendations.</summary>
    public sealed record RecommendedModelGuidance(string Purpose, string PurposeIt, string BestFor, string BestForIt);

    public static IReadOnlyDictionary<string, RecommendedModelGuidance> GuidanceById { get; } =
        new Dictionary<string, RecommendedModelGuidance>(StringComparer.OrdinalIgnoreCase)
        {
            ["qwen3-0-6b"] = new("Ultra-compact offline chat on tight RAM budgets", "Chat offline ultra-compatta con poca RAM", "4-8 GB RAM / CPU-only quick replies", "PC con 4-8 GB RAM o solo CPU"),
            ["qwen3-1-7b"] = new("Lightweight everyday chat without a GPU", "Chat leggera quotidiana senza GPU", "8 GB RAM laptops and fast CPU fallback", "Portatili con 8 GB RAM o solo CPU"),
            ["qwen3-4b"] = new("Compact general chat for entry GPUs", "Chat generale compatta per GPU base", "4-6 GB VRAM or 16 GB RAM hosts", "GPU da 4-6 GB VRAM o 16 GB RAM"),
            ["qwen3-5-4b"] = new("Compact chat, reasoning, and vision", "Chat compatta, ragionamento e visione", "4-8 GB VRAM multimodal starter", "Avvio multimodale su GPU 4-8 GB"),
            ["gemma-4-e4b"] = new("Compact Gemma 4 multimodal assistant", "Assistente multimodale Gemma 4 compatto", "6-8 GB VRAM chat and image Q&A", "Chat e analisi immagini su 6-8 GB"),
            ["qwen3-vl-4b"] = new("Low-VRAM image understanding and OCR", "Comprensione immagini e OCR a bassa VRAM", "4-8 GB VRAM visual Q&A", "Domande su immagini con 4-8 GB VRAM"),
            ["qwen3-vl-8b"] = new("Mid-range vision-language assistant", "Assistente visione-linguaggio di fascia media", "8-12 GB VRAM document & screen reading", "Lettura schermo e documenti su 8-12 GB"),
            ["qwen3-5-9b"] = new("Balanced chat, reasoning, and vision", "Chat, ragionamento e visione bilanciati", "8-12 GB VRAM all-round local model", "Modello versatile per GPU 8-12 GB"),
            ["qwen3-8b"] = new("Balanced 8B general chat & reasoning", "Chat generale e ragionamento 8B bilanciati", "8 GB VRAM daily text assistant", "Assistente testo quotidiano su 8 GB"),
            ["qwen2-5-coder-7b"] = new("Compact code generation and debugging", "Generazione e debug codice compatti", "8 GB VRAM local coding helper", "Supporto programmazione su 8 GB VRAM"),
            ["deepseek-r1-distill-qwen-7b"] = new("Compact step-by-step reasoning", "Ragionamento passo-passo compatto", "8 GB VRAM math and logic tasks", "Logica e matematica su 8 GB VRAM"),
            ["dolphin-3-0-llama3-1-8b"] = new("Uncensored 8B general chat", "Chat generale 8B senza censure", "8 GB VRAM unrestricted creative chat", "Chat creativa libera su 8 GB VRAM"),
            ["mistral-nemo-12b"] = new("Multilingual 12B general chat", "Chat generale multilingue 12B", "12 GB VRAM multilingual writing", "Scrittura multilingue su 12 GB VRAM"),
            ["gemma-3-12b"] = new("Mid-size multimodal chat & vision", "Chat multimodale e visione di fascia media", "12 GB VRAM chat + image analysis", "Chat e immagini su 12 GB VRAM"),
            ["qwen3-14b"] = new("Strong 14B chat and reasoning", "Chat e ragionamento 14B solidi", "12-16 GB VRAM daily driver", "Uso quotidiano su 12-16 GB VRAM"),
            ["qwen2-5-coder-14b"] = new("Mid-size code generation and refactoring", "Generazione e refactoring codice 14B", "12-16 GB VRAM coding workflows", "Sviluppo software su 12-16 GB VRAM"),
            ["deepseek-r1-distill-qwen-14b"] = new("14B step-by-step reasoning", "Ragionamento passo-passo 14B", "12-16 GB VRAM complex problem solving", "Problemi complessi su 12-16 GB VRAM"),
            ["phi-4-reasoning-plus"] = new("MIT-licensed 14B math and logic reasoning", "Ragionamento logico-matematico 14B (MIT)", "12+ GB VRAM structured analysis", "Analisi strutturata su 12+ GB VRAM"),
            ["qwen3-14b-abliterated"] = new("Uncensored 14B chat and reasoning", "Chat e ragionamento 14B senza censure", "12-16 GB VRAM unfiltered responses", "Risposte senza filtri su 12-16 GB VRAM"),
            ["qwen4-35b-a3b"] = new("Fast 35B MoE chat, reasoning and coding", "Chat, ragionamento e codice MoE 35B veloce", "Fast replies with the Dynamic file chosen for this GPU", "Risposte veloci con il file Dynamic scelto per questa GPU"),
            ["qwen3-8-27b"] = new("Flagship 27B chat, reasoning, and vision", "Chat, ragionamento e visione flagship 27B", "16 GB VRAM high-capability assistant", "Assistente completo su 16 GB VRAM"),
            ["qwen3-8-27b-uncensored"] = new("Uncensored 27B chat, reasoning, vision & RAG", "Chat, ragionamento, visione e RAG 27B senza censure", "16+ GB VRAM unfiltered flagship", "Flagship senza filtri su 16+ GB VRAM"),
            ["gemma-4-26b-a4b"] = new("Fast MoE multimodal chat & reasoning", "Chat multimodale MoE veloce", "16+ GB VRAM throughput-focused tasks", "Risposte rapide su 16+ GB VRAM"),
            ["mistral-small-3-2-24b"] = new("Multilingual 24B chat and vision", "Chat multilingue e visione 24B", "16 GB VRAM European languages & vision", "Lingue europee e visione su 16 GB VRAM"),
            ["devstral-small-2505"] = new("Agentic 24B software engineering", "Ingegneria software agentica 24B", "16 GB VRAM multi-file coding", "Coding multi-file su 16 GB VRAM"),
            ["magistral-small-2506"] = new("Dedicated 24B reasoning specialist", "Specialista ragionamento 24B", "16 GB VRAM analytical reasoning", "Ragionamento analitico su 16 GB VRAM"),
            ["gemma-3-27b-qat"] = new("Dense 27B multimodal chat & reasoning", "Chat multimodale densa 27B", "16+ GB VRAM rich writing & vision", "Scrittura ricca e visione su 16+ GB"),
            ["dolphin-mistral-24b-venice"] = new("Uncensored 24B creative & roleplay chat", "Chat creativa 24B senza censure", "16 GB VRAM uncensored writing", "Scrittura libera su 16 GB VRAM"),
            ["qwen3-30b-a3b"] = new("High-capacity 30B MoE chat & reasoning", "Chat e ragionamento MoE 30B ad alta capacità", "24 GB VRAM fast MoE flagship", "MoE veloce su 24 GB VRAM"),
            ["qwen3-coder-30b-a3b"] = new("Fast 30B MoE coding specialist", "Specialista coding MoE 30B veloce", "20-24 GB VRAM rapid code synthesis", "Sintesi codice rapida su 20-24 GB VRAM"),
            ["gemma-4-31b"] = new("High-capacity 31B multimodal chat", "Chat multimodale 31B ad alta capacità", "24 GB VRAM dense multimodal quality", "Qualità multimodale su 24 GB VRAM"),
            ["deepseek-r1-distill-qwen-32b"] = new("Deep 32B math and logic reasoning", "Ragionamento profondo 32B logica e math", "24 GB VRAM multi-step verification", "Verifica multi-step su 24 GB VRAM"),
            ["qwen2-5-coder-32b"] = new("High-capacity 32B code generation & review", "Generazione e revisione codice 32B", "24 GB VRAM complex coding tasks", "Coding complesso su 24 GB VRAM"),
            ["qwen3-vl-32b"] = new("High-resolution 32B visual understanding", "Comprensione visiva 32B ad alta precisione", "24 GB VRAM detailed image analysis", "Analisi immagini dettagliata su 24 GB"),
            ["llama-3-3-70b"] = new("Workstation 70B general, coding & reasoning", "Modello workstation 70B generale e coding", "40+ GB VRAM or high-RAM CPU offload", "Workstation 40+ GB VRAM o tanta RAM"),
            ["nomic-embed-text-v1-5"] = new("Fast compact text embeddings for RAG", "Embedding compatti e veloci per RAG", "Lightweight local document indexing", "Indicizzazione documenti leggera"),
            ["bge-m3-gguf"] = new("Multilingual document embeddings for RAG", "Embedding multilingue per RAG", "Cross-language document retrieval", "Ricerca documenti multilingue"),
            ["qwen3-reranker-0-6b"] = new("Cross-encoder reranker for RAG precision", "Reranker cross-encoder per precisione RAG", "Refining top retrieved document chunks", "Ordinamento risultati RAG"),
            ["qwen3-embedding-4b"] = new("High-capacity 4B multilingual embeddings", "Embedding multilingue 4B ad alta capacità", "GPU-accelerated large document corpora", "Grandi archivi documenti con GPU"),
            ["huihui-qwen3-5-4b-abliterated"] = new("Compact abliterated chat for low VRAM", "Chat abliterated compatta per poca VRAM", "4-6 GB VRAM unfiltered replies", "Risposte senza filtri su 4-6 GB VRAM"),
            ["huihui-qwen3-5-9b-abliterated"] = new("Uncensored 9B chat, reasoning & RAG", "Chat, ragionamento e RAG 9B senza censure", "8-12 GB VRAM unfiltered multi-tasking", "Multi-task senza filtri su 8-12 GB"),
            ["qwen2-5-coder-7b-abliterated"] = new("Uncensored 7B coding specialist", "Specialista coding 7B senza censure", "8 GB VRAM unfiltered coding help", "Coding senza filtri su 8 GB VRAM"),
            ["qwen2-5-coder-14b-abliterated"] = new("Uncensored 14B coding specialist", "Specialista coding 14B senza censure", "12-16 GB VRAM unfiltered engineering", "Sviluppo senza filtri su 12-16 GB"),
            ["qwen2-5-coder-32b-abliterated"] = new("Uncensored 32B coding specialist", "Specialista coding 32B senza censure", "24 GB VRAM unfiltered code review", "Code review senza filtri su 24 GB"),
            ["deepseek-r1-qwen3-8b-abliterated"] = new("Uncensored 8B reasoning specialist", "Specialista ragionamento 8B senza censure", "8 GB VRAM unfiltered logic & analysis", "Logica senza filtri su 8 GB VRAM"),
            ["deepseek-r1-distill-qwen-14b-abliterated"] = new("Uncensored 14B reasoning specialist", "Specialista ragionamento 14B senza censure", "12-16 GB VRAM unfiltered reasoning", "Ragionamento senza filtri su 12-16 GB"),
            ["deepseek-r1-distill-qwen-32b-abliterated"] = new("Uncensored 32B reasoning specialist", "Specialista ragionamento 32B senza censure", "24 GB VRAM deep unfiltered analysis", "Analisi profonda senza filtri su 24 GB"),
            ["huihui-qwen3-vl-4b-abliterated"] = new("Uncensored 4B vision-language assistant", "Assistente visione 4B senza censure", "4-8 GB VRAM unfiltered image Q&A", "Analisi immagini senza filtri su 4-8 GB"),
            ["huihui-qwen3-vl-32b-abliterated"] = new("Uncensored 32B vision-language assistant", "Assistente visione 32B senza censure", "24 GB VRAM detailed unfiltered vision", "Visione dettagliata senza filtri su 24 GB"),
        };

    public static RecommendedModelGuidance GetGuidance(string modelId) =>
        GuidanceById.TryGetValue(modelId, out RecommendedModelGuidance? g)
            ? g
            : new RecommendedModelGuidance("Local GGUF model candidate", "Modello GGUF locale", "General local inference", "Inferenza locale generale");
}
