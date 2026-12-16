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

    private static double Number(string value) => double.Parse(value.Replace(',', '.'), CultureInfo.InvariantCulture);
}
