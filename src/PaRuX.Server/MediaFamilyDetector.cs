using System.Text.RegularExpressions;

namespace PaRuX.Server;

/// <summary>Outcome of identifying a checkpoint from its safetensors header. FamilyId is null when the file
/// matches no registered family, or more than one, and Reason then says which.</summary>
internal sealed record MediaFamilyDetection(
    string? FamilyId,
    string? FamilyName,
    string Support,
    string? Reason,
    bool EmbedsTextEncoder,
    bool EmbedsVae,
    long TensorCount);

/// <summary>
/// Identifies a diffusion checkpoint family from the tensor names and the few shape checks declared in the
/// registry. Only the header is read (see <see cref="SafetensorsHeaderReader"/>). A file that matches two
/// families is unidentified, never a guess.
/// </summary>
internal static class MediaFamilyDetector
{
    private const string Wan14BUnsupportedMode = "Wan 2.2 14B image-to-video and speech-to-video builds are not supported yet; PaRuX runs the 14B text-to-video experts only.";
    private static readonly Regex WanUnsupportedModeLabel = new(
        @"(?:^|[^a-z0-9])(?:(?:image|speech|sound|audio)[. -]+to[. -]+video|a2v)(?:$|[^a-z0-9])",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    public static MediaFamilyDetection DetectFile(string path, MediaCompanionRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(registry);
        string extension = Path.GetExtension(path);
        bool stagedSafetensors = string.Equals(extension, ".partial", StringComparison.OrdinalIgnoreCase)
            && path.EndsWith(".safetensors.partial", StringComparison.OrdinalIgnoreCase);
        bool isGguf = string.Equals(extension, ".gguf", StringComparison.OrdinalIgnoreCase)
            || (string.Equals(extension, ".partial", StringComparison.OrdinalIgnoreCase)
                && path.EndsWith(".gguf.partial", StringComparison.OrdinalIgnoreCase));

        if (isGguf)
        {
            if (TryReadGgufInfo(path, out string? arch, out string? ggufName, out long tensorCount))
            {
                string hint = $"{arch} {ggufName} {Path.GetFileName(path)}";
                MediaFamilyDetection detected = DetectByNameHint(hint, registry, pipelineTag: null, tensorCount);
                if (detected.FamilyId is not null || detected.Reason == Wan14BUnsupportedMode) return detected;
            }
            return Unidentified(registry, "Only .safetensors or valid diffusion .gguf headers can be read; this file did not match a media family.");
        }

        if (!string.Equals(extension, ".safetensors", StringComparison.OrdinalIgnoreCase) && !stagedSafetensors)
            return Unidentified(registry, "Only .safetensors headers can be read; this file is " + (extension.Length == 0 ? "unnamed" : extension) + ".");

        SafetensorsHeader header;
        try
        {
            header = SafetensorsHeaderReader.ReadFile(path);
        }
        catch (Exception exception) when (exception is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            // A locked, missing or hostile file is reported as unidentified, so status endpoints still answer.
            return Unidentified(registry, "The file header could not be read: " + exception.Message);
        }
        return Detect(header, registry);
    }

    internal static MediaFamilyDetection DetectByNameHint(
        string hint, MediaCompanionRegistry registry, string? pipelineTag = null, long tensorCount = 0)
    {
        ArgumentNullException.ThrowIfNull(registry);
        string text = (hint ?? string.Empty).ToLowerInvariant().Replace('_', '-');
        string? familyId = null;

        if (text.Contains("qwen-image-2.1", StringComparison.Ordinal) || text.Contains("qwenimage2.1", StringComparison.Ordinal)
            || text.Contains("qwen-image-2-1", StringComparison.Ordinal))
            familyId = "qwen-image-2.1";
        else if (text.Contains("qwen-image", StringComparison.Ordinal) || text.Contains("qwenimage", StringComparison.Ordinal))
            familyId = "qwen-image";
        else if (text.Contains("flux2", StringComparison.Ordinal) || text.Contains("flux-2", StringComparison.Ordinal) || text.Contains("flux.2", StringComparison.Ordinal))
            familyId = "flux2-klein";
        else if (text.Contains("flux", StringComparison.Ordinal))
            familyId = "flux1";
        else if (text.Contains("chroma", StringComparison.Ordinal))
            familyId = "chroma";
        else if (text.Contains("z-image", StringComparison.Ordinal) || text.Contains("lumina2", StringComparison.Ordinal))
            familyId = "z-image";
        else if (text.Contains("wan2.2", StringComparison.Ordinal) || text.Contains("wan-2.2", StringComparison.Ordinal) || text.Contains("wan", StringComparison.Ordinal))
        {
            bool is14B = text.Contains("14b", StringComparison.Ordinal) || text.Contains("a14b", StringComparison.Ordinal);
            // The supported 14B family is the text-to-video graph only; an I2V or S2V build must not be routed to it.
            if (is14B && (text.Contains("i2v", StringComparison.Ordinal) || text.Contains("s2v", StringComparison.Ordinal)
                || WanUnsupportedModeLabel.IsMatch(text) || IsNamedUnsupportedVideoInput(pipelineTag)))
                return Unidentified(registry, Wan14BUnsupportedMode);
            familyId = is14B ? "wan2.2-14b" : "wan2.2-ti2v-5b";
        }
        else if (text.Contains("ltx-video", StringComparison.Ordinal) || text.Contains("ltxv", StringComparison.Ordinal))
            familyId = "ltx-video";
        else if (text.Contains("sdxl", StringComparison.Ordinal))
            familyId = "sdxl";

        if (familyId is null) return Unidentified(registry, "No registered media family matches this GGUF file.");
        RegistryFamily? family = registry.FindFamily(familyId);
        if (family is null) return Unidentified(registry, $"Media family \"{familyId}\" is not registered.");
        return new MediaFamilyDetection(family.Id, family.DisplayName, family.Support,
            family.IsSupported ? null : family.Reason, EmbedsTextEncoder: false, EmbedsVae: false, TensorCount: tensorCount);
    }

    private static bool IsNamedUnsupportedVideoInput(string? pipelineTag) =>
        pipelineTag?.Trim().ToLowerInvariant() is "image-to-video" or "speech-to-video" or "sound-to-video" or "audio-to-video";

    private static bool TryReadGgufInfo(string path, out string? architecture, out string? name, out long tensorCount)
    {
        architecture = null;
        name = null;
        tensorCount = 0;
        try
        {
            if (!File.Exists(path)) return false;
            using FileStream fs = File.OpenRead(path);
            if (fs.Length < 24) return false;
            using var reader = new BinaryReader(fs, System.Text.Encoding.UTF8, leaveOpen: false);
            byte[] magic = reader.ReadBytes(4);
            if (magic.Length != 4 || magic[0] != 'G' || magic[1] != 'G' || magic[2] != 'U' || magic[3] != 'F')
                return false;
            uint version = reader.ReadUInt32();
            if (version is < 2 or > 3) return false;
            ulong tensors = reader.ReadUInt64();
            ulong kvCount = reader.ReadUInt64();
            tensorCount = tensors <= long.MaxValue ? (long)tensors : long.MaxValue;

            int maxKv = (int)Math.Min(kvCount, 128UL);
            for (int i = 0; i < maxKv && fs.Position < fs.Length; i++)
            {
                string? key = ReadGgufString(reader, 256);
                if (key is null) break;
                uint valueType = reader.ReadUInt32();
                if (!TrySkipOrReadGgufValue(reader, valueType, out string? strVal)) break;
                if (string.Equals(key, "general.architecture", StringComparison.OrdinalIgnoreCase)) architecture = strVal;
                else if (string.Equals(key, "general.name", StringComparison.OrdinalIgnoreCase)) name = strVal;
                if (architecture != null && name != null) break;
            }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or EndOfStreamException)
        {
            return false;
        }
    }

    private static string? ReadGgufString(BinaryReader reader, int maxLen)
    {
        ulong len = reader.ReadUInt64();
        if (len > (ulong)maxLen) return null;
        byte[] bytes = reader.ReadBytes((int)len);
        return bytes.Length == (int)len ? System.Text.Encoding.UTF8.GetString(bytes) : null;
    }

    private static bool TrySkipOrReadGgufValue(BinaryReader reader, uint valueType, out string? stringValue)
    {
        stringValue = null;
        switch (valueType)
        {
            case 0: case 1: case 7: reader.ReadByte(); return true;
            case 2: case 3: reader.ReadUInt16(); return true;
            case 4: case 5: case 6: reader.ReadUInt32(); return true;
            case 10: case 11: case 12: reader.ReadUInt64(); return true;
            case 8:
                stringValue = ReadGgufString(reader, 4096);
                return stringValue != null;
            default:
                return false;
        }
    }

    public static MediaFamilyDetection Detect(SafetensorsHeader header, MediaCompanionRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(header);
        ArgumentNullException.ThrowIfNull(registry);

        bool embedsTextEncoder = registry.EmbeddedStems.TextEncoder.Any(stem => AnyTensorStartsWith(header, stem));
        bool embedsVae = registry.EmbeddedStems.Vae.Any(stem => AnyTensorStartsWith(header, stem));
        var matches = registry.Families.Where(family => Matches(family, header)).ToList();

        if (matches.Count == 0)
            return new MediaFamilyDetection(null, null, "unidentified",
                "No registered family matches this file's tensor layout.", embedsTextEncoder, embedsVae, header.Tensors.Count);
        if (matches.Count > 1)
            return new MediaFamilyDetection(null, null, "unidentified",
                "The tensor layout matches more than one family (" + string.Join(", ", matches.Select(family => family.Id)) + ").",
                embedsTextEncoder, embedsVae, header.Tensors.Count);

        RegistryFamily family = matches[0];
        return new MediaFamilyDetection(family.Id, family.DisplayName, family.Support,
            family.IsSupported ? null : family.Reason, embedsTextEncoder, embedsVae, header.Tensors.Count);
    }

    private static bool Matches(RegistryFamily family, SafetensorsHeader header)
    {
        foreach (string stem in family.Signature.RequiredStems)
            if (!AnyTensorStartsWith(header, stem)) return false;
        foreach (string stem in family.Signature.ForbiddenStems)
            if (AnyTensorStartsWith(header, stem)) return false;
        foreach (RegistryShapeCheck check in family.Signature.ShapeChecks)
        {
            SafetensorsTensor? tensor = header.Tensors.FirstOrDefault(candidate => candidate.Name == check.Tensor);
            if (tensor == null || tensor.Shape.Length <= check.Dim || tensor.Shape[check.Dim] != check.Expected) return false;
        }
        return true;
    }

    private static bool AnyTensorStartsWith(SafetensorsHeader header, string stem)
    {
        foreach (SafetensorsTensor tensor in header.Tensors)
            if (tensor.Name.StartsWith(stem, StringComparison.Ordinal)) return true;
        return false;
    }

    private static MediaFamilyDetection Unidentified(MediaCompanionRegistry registry, string reason) =>
        new(null, null, "unidentified", reason, false, false, 0);
}
