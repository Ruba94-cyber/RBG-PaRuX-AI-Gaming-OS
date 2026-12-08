using PaRuX.Contracts;

namespace PaRuX.Server;

/// <summary>Two opt-in parametric reference shapes for small everyday objects. These exact forms
/// do not reinterpret a general design request or call the language model.</summary>
internal static class PrintableReferenceTemplates
{
    internal static bool TryInterpret(string text, out PrintableRecipe? recipe, out string? error)
    {
        recipe = null;
        error = null;
        if (!PrintableReferencePhrasing.TryParse(text, out PrintableReferenceRequest request)) return false;
        if (request.Kind == PrintableReferenceKind.CableClip)
        {
            if (request.PrimaryMm is < 4 or > 14)
            {
                error = request.Italian ? "Il modello di clip richiede un cavo da 4 a 14 mm." : "The clip template takes a 4–14 mm cable.";
                return true;
            }
            recipe = Clip(request.PrimaryMm, request.Italian);
            return true;
        }

        if (request.PrimaryMm is < 55 or > 100 || request.ThicknessMm is < 5 or > 18)
        {
            error = request.Italian ? "Il supporto richiede un telefono largo 55–100 mm e spesso 5–18 mm."
                : "The stand template takes phones 55–100 mm wide and 5–18 mm thick.";
            return true;
        }
        recipe = Stand(request.PrimaryMm, request.ThicknessMm, request.Italian);
        return true;
    }

    private static PrintableRecipe Clip(double cable, bool italian)
    {
        const double floor = 3, wall = 3;
        double bore = cable + 0.6, depth = Math.Max(12, cable * 1.5);
        double height = floor + bore + wall;
        return new(PrintableRecipe.CurrentVersion, italian ? "Clip per cavo" : "Cable clip",
            italian ? "Clip aperta per il cavo indicato. Controlla l’inserimento e la flessibilità prima dell’uso."
                : "Open clip for the specified cable. Check the fit and flexibility before use.",
            [
                new("add", "box", 0, 0, 0, bore + wall * 2, depth, height),
                new("cut", "cylinder_y", 0, 0, floor, bore, depth + 2, bore),
                new("cut", "box", 0, 0, floor + bore / 2, cable * 0.75, depth + 2, height - (floor + bore / 2) + 1)
            ], 1);
    }

    private static PrintableRecipe Stand(double phoneWidth, double phoneThickness, bool italian)
    {
        const double baseHeight = 5, backHeight = 60, backDepth = 5, degrees = 20;
        double angle = degrees * Math.PI / 180;
        double backCenterY = 9;
        double backCenterZ = baseHeight - 2 + (backHeight * Math.Cos(angle) + backDepth * Math.Sin(angle)) / 2;
        double seatY = backCenterY - Math.Sin(angle) * backHeight / 2 - backDepth / 2;
        const double lipDepth = 4;
        double lipY = seatY - phoneThickness - 2 - lipDepth / 2;
        return new(PrintableRecipe.CurrentVersion, italian ? "Supporto inclinato per telefono" : "Tilted phone stand",
            italian ? "Supporto da tavolo con base piana, schienale inclinato e fermo frontale. Controlla stabilità e vestibilità per il tuo telefono."
                : "Desk stand with a flat base, tilted backrest and front lip. Check stability and fit for your phone.",
            [
                new("add", "box", 0, -4, 0, phoneWidth + 10, 78, baseHeight),
                new("add", "box", 0, backCenterY, backCenterZ - backHeight / 2, phoneWidth, backDepth, backHeight, -degrees),
                new("add", "box", 0, lipY, baseHeight - 2, phoneWidth - 8, lipDepth, 10)
            ], 1);
    }
}
