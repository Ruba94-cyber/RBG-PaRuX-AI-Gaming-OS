using System.Globalization;
using System.Text.RegularExpressions;

namespace PaRuX.Contracts;

public enum PrintableReferenceKind { CableClip, TiltedPhoneStand }

/// <summary>Dimensioned exact template request. PrimaryMm is cable diameter or phone width.</summary>
public readonly record struct PrintableReferenceRequest(PrintableReferenceKind Kind, double PrimaryMm, double ThicknessMm, bool Italian);

public static partial class PrintableReferencePhrasing
{
    [GeneratedRegex(@"^(?:create (?:an STL for a|a) cable clip for a (?<diameter>[0-9]{1,2}(?:[.,][0-9])?) mm cable|(?<it>crea (?:un file STL per una|una) clip per un cavo da) (?<diameter>[0-9]{1,2}(?:[.,][0-9])?) mm)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ClipInstruction();

    [GeneratedRegex(@"^(?:create (?:an STL for a|a) tilted phone stand for a phone (?<width>[0-9]{1,3}(?:[.,][0-9])?) mm wide and (?<thickness>[0-9]{1,2}(?:[.,][0-9])?) mm thick|(?<it>crea (?:un file STL per un|un) supporto inclinato per un telefono largo) (?<width>[0-9]{1,3}(?:[.,][0-9])?) mm e spesso (?<thickness>[0-9]{1,2}(?:[.,][0-9])?) mm)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex StandInstruction();

    public static bool TryParse(string? text, out PrintableReferenceRequest request)
    {
        request = default;
        if (text is null || text.Length > 130) return false;
        string exact = text.Trim().TrimEnd('.', '!').Trim();
        Match clip = ClipInstruction().Match(exact);
        if (clip.Success)
        {
            request = new(PrintableReferenceKind.CableClip, Number(clip.Groups["diameter"].Value), 0, clip.Groups["it"].Success);
            return true;
        }

        Match stand = StandInstruction().Match(exact);
        if (!stand.Success) return false;
        request = new(PrintableReferenceKind.TiltedPhoneStand, Number(stand.Groups["width"].Value),
            Number(stand.Groups["thickness"].Value), stand.Groups["it"].Success);
        return true;
    }

    [GeneratedRegex(@"^(?:fit this clip to a (?<diameter>[0-9]{1,2}(?:[.,][0-9])?) mm cable|adatta questa clip a un cavo da (?<diameter>[0-9]{1,2}(?:[.,][0-9])?) mm)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ClipRefitInstruction();

    public static bool IsClipRefitIntent(string? instruction)
    {
        if (instruction is null) return false;
        string text = instruction.Trim().TrimEnd('.', '!').TrimEnd();
        if (text.EndsWith('?')) return false;
        return text.Equals("fit this clip", StringComparison.OrdinalIgnoreCase)
            || text.Equals("adatta questa clip", StringComparison.OrdinalIgnoreCase)
            || HasPrefix("fit this clip to") || HasPrefix("adatta questa clip a");

        bool HasPrefix(string prefix) => text.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            && (text.Length == prefix.Length || char.IsWhiteSpace(text[prefix.Length]));
    }

    public static bool TryClipRefit(string? instruction, out double diameter)
    {
        diameter = 0;
        if (instruction is not { Length: > 0 and <= 80 } || instruction.Any(char.IsControl)) return false;
        Match match = ClipRefitInstruction().Match(instruction.Trim().TrimEnd('.', '!').Trim());
        if (!match.Success) return false;
        double parsed = Number(match.Groups["diameter"].Value);
        if (parsed is < 4 or > 14) return false;
        diameter = parsed;
        return true;
    }

    [GeneratedRegex(@"^(?:fit this stand to a phone (?<thickness>[0-9]{1,2}(?:[.,][0-9])?) mm thick|adatta questo supporto a un telefono spesso (?<thickness>[0-9]{1,2}(?:[.,][0-9])?) mm)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex StandRefitInstruction();

    public static bool IsStandRefitIntent(string? instruction)
    {
        if (instruction is null) return false;
        string text = instruction.Trim().TrimEnd('.', '!').TrimEnd();
        if (text.EndsWith('?')) return false;
        return text.Equals("fit this stand", StringComparison.OrdinalIgnoreCase)
            || text.Equals("adatta questo supporto", StringComparison.OrdinalIgnoreCase)
            || HasPrefix("fit this stand to") || HasPrefix("adatta questo supporto a");

        bool HasPrefix(string prefix) => text.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            && (text.Length == prefix.Length || char.IsWhiteSpace(text[prefix.Length]));
    }

    public static bool TryStandRefit(string? instruction, out double thickness)
    {
        thickness = 0;
        if (instruction is not { Length: > 0 and <= 80 } || instruction.Any(char.IsControl)) return false;
        Match match = StandRefitInstruction().Match(instruction.Trim().TrimEnd('.', '!').Trim());
        if (!match.Success) return false;
        double parsed = Number(match.Groups["thickness"].Value);
        if (parsed is < 5 or > 18) return false;
        thickness = parsed;
        return true;
    }

    [GeneratedRegex(@"^(?:fit this stand to a phone (?<width>[0-9]{2,3}(?:[.,][0-9])?) mm wide|adatta questo supporto a un telefono largo (?<width>[0-9]{2,3}(?:[.,][0-9])?) mm)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex StandWidthInstruction();

    public static bool TryStandWidthRefit(string? instruction, out double width)
    {
        width = 0;
        if (instruction is not { Length: > 0 and <= 80 } || instruction.Any(char.IsControl)) return false;
        Match match = StandWidthInstruction().Match(instruction.Trim().TrimEnd('.', '!').Trim());
        if (!match.Success) return false;
        double parsed = Number(match.Groups["width"].Value);
        if (parsed is < 55 or > 100) return false;
        width = parsed;
        return true;
    }

    private static double Number(string value) => double.Parse(value.Replace(',', '.'), CultureInfo.InvariantCulture);
}
