using Entry = PaRuX.Server.PinnedLocalMediaSnapshot.Entry;

namespace PaRuX.Server;

/// <summary>Exact local inputs for the fixed, independent Z-Image-Turbo renderer.</summary>
internal static class DiffusersZImageLocalSnapshot
{
    internal const string Revision = "f332072aa78be7aecdf3ee76d5c247082da564a6";
    internal const string MissingSource = "The exact local Diffusers pipeline is unavailable. Automatic model download is disabled because some required inputs lack publisher SHA-256.";
    internal const string AssetPolicy = "existing-pinned-local-v1";

    // LFS pins are publisher SHA-256. Git blob identities are used only to
    // verify existing local metadata, never to authorize asset transfers.
    internal static readonly IReadOnlyList<Entry> Entries = Array.AsReadOnly(new[]
    {
        new Entry("model_index.json", 467, "570c63a7c5580f63d0a8ed622324f50015dcf914", false),
        new Entry("scheduler/scheduler_config.json", 173, "2349bc43351afa730341d07dd44fce4ace1c4257", false),
        new Entry("text_encoder/config.json", 726, "e49eccdc32f36da9c09cfa0e737084f9e0105e5e", false),
        new Entry("text_encoder/generation_config.json", 239, "20a8a9156fc8c3f25295ca067f61fdf120d517c5", false),
        new Entry("text_encoder/model-00001-of-00003.safetensors", 3957900840, "328a91d3122359d5547f9d79521205bc0a46e1f79a792dfe650e99fc2d651223", true),
        new Entry("text_encoder/model-00002-of-00003.safetensors", 3987450520, "6cd087b316306a68c562436b5492edbcf6e16c6dba3a1308279caa5a58e21ca5", true),
        new Entry("text_encoder/model-00003-of-00003.safetensors", 99630640, "7ca841ee75b9c61267c0c6148fd8d096d3d21b6d3e161256a9b878154f91fc52", true),
        new Entry("text_encoder/model.safetensors.index.json", 32819, "95c0a0059df040d75dc6c396b174382cf61d2f91", false),
        new Entry("tokenizer/merges.txt", 1671853, "31349551d90c7606f325fe0f11bbb8bd5fa0d7c7", false),
        new Entry("tokenizer/tokenizer.json", 11422654, "aeb13307a71acd8fe81861d94ad54ab689df773318809eed3cbe794b4492dae4", true),
        new Entry("tokenizer/tokenizer_config.json", 9732, "417d038a63fa3de29cfde265caedae14d1a58d92", false),
        new Entry("tokenizer/vocab.json", 2776833, "4783fe10ac3adce15ac8f358ef5462739852c569", false),
        new Entry("transformer/config.json", 473, "c579190a5e03d602a2fd9647221c9d0d9441f150", false),
        new Entry("transformer/diffusion_pytorch_model-00001-of-00003.safetensors", 9973693184, "95facd593e2549e8252acb571c653d57f7ddb7f1060d4e81712f152555a88804", true),
        new Entry("transformer/diffusion_pytorch_model-00002-of-00003.safetensors", 9973714824, "a4bbe43ee184a1fb5af4b412d27555f532893bdc3165b1149e304ed82b5d7015", true),
        new Entry("transformer/diffusion_pytorch_model-00003-of-00003.safetensors", 4672282880, "aba4e37a590e63210878160a718d916d80398f4e1f78ab6c9b2b2a00d92769fa", true),
        new Entry("transformer/diffusion_pytorch_model.safetensors.index.json", 48969, "a3cadc1ed28e334ef58d4e6bbda107e25168ef47", false),
        new Entry("vae/config.json", 805, "894fa30ac1950cef422189d2d4cef11043c62875", false),
        new Entry("vae/diffusion_pytorch_model.safetensors", 167666902, "f5b59a26851551b67ae1fe58d32e76486e1e812def4696a4bea97f16604d40a3", true)
    });

    internal static bool HasExpectedLengths(string root) => PinnedLocalMediaSnapshot.HasExpectedLengths(root, Entries);

    internal static Task<IDisposable> OpenVerifiedAsync(string root, CancellationToken ct) =>
        PinnedLocalMediaSnapshot.OpenVerifiedAsync(root, Entries, ct);
}
