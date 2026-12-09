using Entry = PaRuX.Server.PinnedLocalMediaSnapshot.Entry;

namespace PaRuX.Server;

/// <summary>The fixed semantic judge evaluation fixture, not a model recommendation.</summary>
internal static class ClipJudgeLocalSnapshot
{
    internal static readonly IReadOnlyList<Entry> Entries = Array.AsReadOnly(new[]
    {
        new Entry("config.json", 4186, "a2a88b96561196777ca173b15309ea859f4d2ce0", false),
        new Entry("merges.txt", 524657, "bbfec752c9a675946c6dce106def6f35c882dcc2", false),
        new Entry("model.safetensors", 605157884, "99d28a652e6ec46629ab7047a0ac82c69b1fe11e0ce672c43af65d3a9a3fc05d", true),
        new Entry("preprocessor_config.json", 316, "5a12a1eb250987a4eee0e3e7d7338c4b22724be1", false),
        new Entry("special_tokens_map.json", 389, "9bfb42aa97dcd61e89f279ccaee988bccb4fabae", false),
        new Entry("tokenizer.json", 2224041, "564c0ebd5ce29c4ee4864004aee693deadd3128c", false),
        new Entry("tokenizer_config.json", 592, "4fdaf6842dd5a725b940c92b6b692490ce59d548", false),
        new Entry("vocab.json", 862328, "182766ce89b439768edadda342519f33802f5364", false)
    });

    internal const string AssetPolicy = "existing-pinned-local-v1";

    internal static bool HasExpectedLengths(string root) => PinnedLocalMediaSnapshot.HasExpectedLengths(root, Entries);

    internal static Task<IDisposable> OpenVerifiedAsync(string root, CancellationToken ct) =>
        PinnedLocalMediaSnapshot.OpenVerifiedAsync(root, Entries, ct);
}
