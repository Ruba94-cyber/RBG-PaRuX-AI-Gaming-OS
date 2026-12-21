namespace PaRuX.Contracts;

// 3D Studio produces a depth relief mesh from one image. Text-to-3D first generates
// a local reference image. The managed Python worker supports CUDA when available and
// CPU otherwise; the status probe checks dependencies, not model files or inference.

public sealed class ThreedEngineStatus
{
    /// <summary>True when the dependency import probe succeeds; not proof of model readiness.</summary>
    public bool Installed { get; set; }
    public string? TorchVersion { get; set; }
    /// <summary>Torch reports a CUDA device. The probe does not run depth inference.</summary>
    public bool CudaVerified { get; set; }
    /// <summary>Presence of the required files in one local cache snapshot; null if not checked.
    /// This does not certify their bytes or prove that the model can run.</summary>
    public bool? DepthCacheDetected { get; set; }
    // In-process change detector only; never expose local metadata via the API.
    [System.Text.Json.Serialization.JsonIgnore]
    public string? DepthInventoryStamp { get; set; }
    [System.Text.Json.Serialization.JsonIgnore]
    internal bool ManagedDepthPackSelected { get; set; }
    /// <summary>Set when a prior install attempt failed, so the UI can show the real reason
    /// instead of a generic "not installed" - these pipelines are known to be dependency-fragile.</summary>
    public string? LastError { get; set; }
}

public sealed class ThreedGenerateRequest
{
    public const int MaximumSourceBytes = 16 * 1024 * 1024;
    public const int MaximumSourceBase64Characters = ((MaximumSourceBytes + 2) / 3) * 4;

    /// <summary>Base64-encoded source image (PNG/JPEG/WebP/BMP). Required - text prompts go through
    /// Image Generation first (text -> image -> 3D), matching spec section 70's two modes.</summary>
    public string SourceImageBase64 { get; set; } = string.Empty;
    public string FileName { get; set; } = "source.png";
    public int Seed { get; set; } = -1;
}

public sealed class ThreedGenerateResponse
{
    public const int MaximumLocalGlbBytes = 16 * 1024 * 1024;

    public string FileName { get; set; } = string.Empty;
    /// <summary>"model/gltf-binary" for .glb.</summary>
    public string MediaType { get; set; } = "model/gltf-binary";
    public string Base64Data { get; set; } = string.Empty;
    public double DurationSeconds { get; set; }
    /// <summary>Managed path under generated/3d when persisted locally.</summary>
    public string? SavedPath { get; set; }
}

public sealed class ThreedTextTo3dRequest
{
    public string Prompt { get; set; } = string.Empty;
    public int Width { get; set; } = 1024;
    public int Height { get; set; } = 1024;
    public int Seed { get; set; } = -1;
}

public sealed class ThreedTextTo3dResponse
{
    public string FileName { get; set; } = string.Empty;
    public string MediaType { get; set; } = "model/gltf-binary";
    public string Base64Data { get; set; } = string.Empty;
    public string SavedPath { get; set; } = string.Empty;
    public string ReferenceImageFileName { get; set; } = string.Empty;
    public double ImageDurationSeconds { get; set; }
    public double MeshDurationSeconds { get; set; }
    public double TotalDurationSeconds { get; set; }
}

public sealed class ThreedExportRequest
{
    /// <summary>Path to an existing .glb artifact inside generated/3d.</summary>
    public string SourcePath { get; set; } = string.Empty;
    /// <summary>Target format: "obj", "stl", or "usdz".</summary>
    public string Format { get; set; } = string.Empty;
    /// <summary>Optional base file name override (sanitized, without directory segments).</summary>
    public string? OutputFileName { get; set; }
}

public sealed class PrintableModelRequest
{
    public string Prompt { get; set; } = string.Empty;
    /// <summary>When supplied, revise exactly this existing recipe. Invalid revisions never fall back to new design.</summary>
    public string? PreviousRecipeJson { get; set; }
    /// <summary>Digest of the verified source STL. Required for every revision through the API.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? PreviousStlSha256 { get; set; }
}

/// <summary>A designed object ready for a slicer, or why there is none (ErrorCode: invalid_request, model_unavailable,
/// needs_larger_model, not_printable).</summary>
public sealed class PrintableModelResponse
{
    public string Title { get; set; } = string.Empty;
    public string Use { get; set; } = string.Empty;
    /// <summary>Versioned, bounded numeric geometry from which this STL was built. Never executable code.</summary>
    public string? RecipeJson { get; set; }
    public string StlBase64 { get; set; } = string.Empty;
    public string PreviewPngBase64 { get; set; } = string.Empty;
    public double WidthMm { get; set; }
    public double DepthMm { get; set; }
    public double HeightMm { get; set; }
    public double VolumeCm3 { get; set; }
    public bool NeedsSupports { get; set; }
    public string GenerationKind { get; set; } = string.Empty;
    public string ModelFile { get; set; } = string.Empty;
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public GoalResearchDesignObservation? DesignObservation { get; set; }
    public string ErrorCode { get; set; } = string.Empty;
    public string Error { get; set; } = string.Empty;
}

/// <summary>First supported deterministic STL edit. Exact intent avoids silently interpreting another change.</summary>
public static partial class PrintableHeightRevision
{
    public const int MaximumRecipeCharacters = 16_384;
    public const double ScaleFactor = 1.10;

    public static bool IsHeightIncrease(string? instruction)
    {
        if (instruction is null || instruction.Length > 80) return false;
        string text = instruction.Trim().TrimEnd('.', '!').Trim().ToLowerInvariant();
        return text is "make it taller" or "make this taller" or "fallo più alto" or "rendilo più alto";
    }

    public static bool IsOriginalHeightRestore(string? instruction)
    {
        if (instruction is null || instruction.Length > 80 || instruction.Any(char.IsControl)) return false;
        string text = instruction.Trim().TrimEnd('.', '!').Trim().ToLowerInvariant();
        return text is "restore the original height" or "restore original stl height"
            or "ripristina l’altezza iniziale" or "ripristina l'altezza iniziale";
    }

    [System.Text.RegularExpressions.GeneratedRegex(
        @"^(?:set (?:the )?height to|imposta (?:l['’])?altezza a|porta (?:l['’])?altezza a) (?<mm>[0-9]{1,3}(?:[.,][0-9]{1,2})?) mm$",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant)]
    private static partial System.Text.RegularExpressions.Regex ExactHeightInstruction();

    public static bool TryExactHeight(string? instruction, out double millimetres)
    {
        millimetres = 0;
        if (instruction is null || instruction.Length > 80) return false;
        var match = ExactHeightInstruction().Match(instruction.Trim().TrimEnd('.', '!').Trim());
        return match.Success && double.TryParse(match.Groups["mm"].Value.Replace(',', '.'),
            System.Globalization.NumberStyles.AllowDecimalPoint, System.Globalization.CultureInfo.InvariantCulture,
            out millimetres) && millimetres > 0;
    }

    [System.Text.RegularExpressions.GeneratedRegex(
        @"^(?:make (?:it|this) (?<mm>[+-]?[0-9]+(?:[.,][0-9]+)?) mm (?:taller|(?<decrease>shorter))|(?:alzalo|aumenta (?:l['’])?altezza|(?<decrease>abbassalo|riduci (?:l['’])?altezza)) di (?<mm>[+-]?[0-9]+(?:[.,][0-9]+)?) mm)$",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant)]
    private static partial System.Text.RegularExpressions.Regex RelativeHeightInstruction();

    /// <summary>Recognizes an exact edit even when the amount is invalid; it is not a new-object prompt.</summary>
    public static bool LooksLikeRelativeHeightEdit(string? instruction) =>
        instruction is { Length: > 0 and <= 4000 } && !instruction.Any(char.IsControl)
        && RelativeHeightInstruction().IsMatch(instruction.Trim().TrimEnd('.', '!').Trim());

    public static bool TryRelativeHeightIncrease(string? instruction, out double millimetres)
    {
        if (TryRelativeHeightDelta(instruction, out millimetres) && millimetres > 0) return true;
        millimetres = 0;
        return false;
    }

    /// <summary>Returns a signed delta from an explicit direction and a positive amount.</summary>
    public static bool TryRelativeHeightDelta(string? instruction, out double millimetres)
    {
        millimetres = 0;
        if (instruction is null || instruction.Length > 80 || instruction.Any(char.IsControl)) return false;
        var match = RelativeHeightInstruction().Match(instruction.Trim().TrimEnd('.', '!').Trim());
        if (!match.Success) return false;
        string amount = match.Groups["mm"].Value.Replace(',', '.');
        int point = amount.IndexOf('.');
        if ((point < 0 ? amount.Length : point) > 3 || (point >= 0 && amount.Length - point - 1 > 2)
            || !double.TryParse(amount, System.Globalization.NumberStyles.AllowDecimalPoint,
                System.Globalization.CultureInfo.InvariantCulture, out double delta) || delta is < 0.01 or > 200)
            return false;
        millimetres = match.Groups["decrease"].Success ? -delta : delta;
        return true;
    }

    public static bool IsSupported(string? instruction) =>
        IsHeightIncrease(instruction) || IsOriginalHeightRestore(instruction)
        || TryExactHeight(instruction, out _) || TryRelativeHeightDelta(instruction, out _);
}

/// <summary>A vertical bore in model-relative millimetres. X and Y are measured from the displayed mesh center.</summary>
public readonly record struct PrintableHolePlacement(double DiameterMm, double XOffsetMm, double YOffsetMm);

/// <summary>Exact, bounded center or explicit XY position for a straight Z-axis through hole.</summary>
public static partial class PrintableHoleRevision
{
    [System.Text.RegularExpressions.GeneratedRegex(
        @"^(?:add (?:a )?cent(?:ered|red) (?<mm>[0-9]{1,2}(?:[.,][0-9])?) mm through[- ]hole|aggiungi (?:un )?foro passante centrato da (?<mm>[0-9]{1,2}(?:[.,][0-9])?) mm)$",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant)]
    private static partial System.Text.RegularExpressions.Regex CenteredInstruction();

    [System.Text.RegularExpressions.GeneratedRegex(
        @"^(?:add (?:a )?(?<mm>[0-9]{1,2}(?:[.,][0-9])?) mm through[- ]hole at|aggiungi (?:un )?foro passante da (?<mm>[0-9]{1,2}(?:[.,][0-9])?) mm a) x=(?<x>[+-]?[0-9]{1,2}(?:[.,][0-9])?) y=(?<y>[+-]?[0-9]{1,2}(?:[.,][0-9])?) mm$",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant)]
    private static partial System.Text.RegularExpressions.Regex OffsetInstruction();

    public static bool TryParse(string? instruction, out PrintableHolePlacement placement)
    {
        placement = default;
        if (instruction is null || instruction.Length > 80) return false;
        string text = instruction.Trim().TrimEnd('.', '!').Trim();
        var centered = CenteredInstruction().Match(text);
        if (centered.Success && TryNumber(centered.Groups["mm"].Value, out double diameter)
            && diameter is >= 4 and <= 20)
        {
            placement = new(diameter, 0, 0);
            return true;
        }

        var explicitOffset = OffsetInstruction().Match(text);
        if (!explicitOffset.Success || !TryNumber(explicitOffset.Groups["mm"].Value, out diameter)
            || diameter is < 4 or > 20 || !TryNumber(explicitOffset.Groups["x"].Value, out double x)
            || !TryNumber(explicitOffset.Groups["y"].Value, out double y)
            || Math.Abs(x) > 90 || Math.Abs(y) > 90)
            return false;
        placement = new(diameter, x, y);
        return true;
    }

    private static bool TryNumber(string value, out double number) =>
        double.TryParse(value.Replace(',', '.'), System.Globalization.NumberStyles.AllowDecimalPoint
            | System.Globalization.NumberStyles.AllowLeadingSign, System.Globalization.CultureInfo.InvariantCulture, out number)
        && double.IsFinite(number);

    public static bool TryDiameter(string? instruction, out double diameter)
    {
        bool valid = TryParse(instruction, out PrintableHolePlacement placement);
        diameter = placement.DiameterMm;
        return valid;
    }

    public static bool IsRemoveLatestBore(string? instruction)
    {
        if (instruction is null || instruction.Length > 80 || instruction.Any(char.IsControl)) return false;
        return instruction.Trim().TrimEnd('.', '!').Trim().ToLowerInvariant() is
            "remove the last added through hole" or "remove the last added through-hole"
            or "rimuovi l’ultimo foro passante aggiunto" or "rimuovi l'ultimo foro passante aggiunto";
    }

    [System.Text.RegularExpressions.GeneratedRegex(
        @"^(?:resize the last added through[- ]hole to|ridimensiona l['’]ultimo foro passante aggiunto a) (?<mm>[+-]?[0-9]+(?:[.,][0-9]+)?) mm$",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant)]
    private static partial System.Text.RegularExpressions.Regex ResizeLatestInstruction();

    public static bool IsLatestBoreResizeIntent(string? instruction) =>
        instruction is { Length: > 0 and <= 80 } && !instruction.Any(char.IsControl)
        && ResizeLatestInstruction().IsMatch(instruction.Trim().TrimEnd('.', '!').Trim());

    public static bool TryResizeLatestBore(string? instruction, out double diameter)
    {
        diameter = 0;
        if (!IsLatestBoreResizeIntent(instruction)) return false;
        var amount = ResizeLatestInstruction().Match(instruction!.Trim().TrimEnd('.', '!').Trim()).Groups["mm"].Value;
        int point = amount.IndexOfAny(['.', ',']);
        if (amount[0] is '+' or '-' || (point < 0 ? amount.Length : point) > 2
            || (point >= 0 && amount.Length - point - 1 > 1)) return false;
        if (!TryNumber(amount, out double parsed) || parsed is < 4 or > 20) return false;
        diameter = parsed;
        return true;
    }

    [System.Text.RegularExpressions.GeneratedRegex(
        @"^(?:move the last added through[- ]hole to|sposta l['’]ultimo foro passante aggiunto a) x=(?<x>[+-]?[0-9]{1,2}(?:[.,][0-9])?) y=(?<y>[+-]?[0-9]{1,2}(?:[.,][0-9])?) mm$",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant)]
    private static partial System.Text.RegularExpressions.Regex MoveLatestInstruction();

    public static bool IsLatestBoreMoveIntent(string? instruction)
    {
        if (instruction is not { Length: > 0 and <= 80 } || instruction.Any(char.IsControl)) return false;
        string text = instruction.Trim().TrimEnd('.', '!').Trim();
        return text.Equals("move the last added through hole", StringComparison.OrdinalIgnoreCase)
            || text.Equals("move the last added through-hole", StringComparison.OrdinalIgnoreCase)
            || text.Equals("sposta l’ultimo foro passante aggiunto", StringComparison.OrdinalIgnoreCase)
            || text.Equals("sposta l'ultimo foro passante aggiunto", StringComparison.OrdinalIgnoreCase)
            || text.StartsWith("move the last added through hole to ", StringComparison.OrdinalIgnoreCase)
            || text.StartsWith("move the last added through-hole to ", StringComparison.OrdinalIgnoreCase)
            || text.StartsWith("sposta l’ultimo foro passante aggiunto a ", StringComparison.OrdinalIgnoreCase)
            || text.StartsWith("sposta l'ultimo foro passante aggiunto a ", StringComparison.OrdinalIgnoreCase);
    }

    public static bool TryMoveLatestBore(string? instruction, out double x, out double y)
    {
        x = y = 0;
        if (!IsLatestBoreMoveIntent(instruction)) return false;
        var match = MoveLatestInstruction().Match(instruction!.Trim().TrimEnd('.', '!').Trim());
        return match.Success && TryNumber(match.Groups["x"].Value, out x)
            && TryNumber(match.Groups["y"].Value, out y) && Math.Abs(x) <= 90 && Math.Abs(y) <= 90;
    }

    [System.Text.RegularExpressions.GeneratedRegex(
        @"^(?:(?<en>move and resize the last added through[- ]hole to)|sposta e ridimensiona l['’]ultimo foro a) x=(?<x>[+-]?[0-9]{1,2}(?:[.,][0-9])?) y=(?<y>[+-]?[0-9]{1,2}(?:[.,][0-9])?) mm, (?(en)diameter|diametro) (?<mm>[0-9]{1,2}(?:[.,][0-9])?) mm$",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant)]
    private static partial System.Text.RegularExpressions.Regex MoveResizeLatestInstruction();

    public const int MaximumCombinedBoreInstructionLength = 96;

    public static bool IsLatestBoreMoveResizeIntent(string? instruction)
    {
        if (instruction is not { Length: > 0 and <= 4000 }) return false;
        string text = instruction.Trim().TrimEnd('.', '!').Trim();
        return HasPrefix("move and resize the last added through hole")
            || HasPrefix("move and resize the last added through-hole")
            || HasPrefix("sposta e ridimensiona l’ultimo foro")
            || HasPrefix("sposta e ridimensiona l'ultimo foro");

        bool HasPrefix(string prefix) => text.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            && (text.Length == prefix.Length || !char.IsLetterOrDigit(text[prefix.Length]));
    }

    public static bool TryMoveResizeLatestBore(string? instruction, out PrintableHolePlacement placement)
    {
        placement = default;
        if (instruction is not { Length: > 0 and <= MaximumCombinedBoreInstructionLength } || instruction.Any(char.IsControl)
            || !IsLatestBoreMoveResizeIntent(instruction)) return false;
        var match = MoveResizeLatestInstruction().Match(instruction.Trim().TrimEnd('.', '!').Trim());
        if (!match.Success || !TryNumber(match.Groups["mm"].Value, out double diameter)
            || diameter is < 4 or > 20 || !TryNumber(match.Groups["x"].Value, out double x)
            || !TryNumber(match.Groups["y"].Value, out double y) || Math.Abs(x) > 90 || Math.Abs(y) > 90) return false;
        placement = new(diameter, x, y);
        return true;
    }

    public static bool IsSupportedRevision(string? instruction) =>
        PrintableHeightRevision.IsSupported(instruction) || IsRemoveLatestBore(instruction) || TryResizeLatestBore(instruction, out _)
            || TryMoveLatestBore(instruction, out _, out _) || TryMoveResizeLatestBore(instruction, out _) || TryParse(instruction, out _)
            || PrintableReferencePhrasing.TryClipRefit(instruction, out _)
            || PrintableReferencePhrasing.TryStandRefit(instruction, out _)
            || PrintableReferencePhrasing.TryStandWidthRefit(instruction, out _);
}

public sealed class ThreedExportResponse
{
    public string Format { get; set; } = string.Empty;
    public string FileName { get; set; } = string.Empty;
    public string MediaType { get; set; } = string.Empty;
    public string OutputPath { get; set; } = string.Empty;
    public string Base64Data { get; set; } = string.Empty;
    public long SizeBytes { get; set; }
    public int VertexCount { get; set; }
    public int TriangleCount { get; set; }
}
