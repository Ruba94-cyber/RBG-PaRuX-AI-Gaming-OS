namespace PaRuX.Contracts;

/// <summary>A read-only snapshot can refresh the picker, not select or validate a model for inference.</summary>
public static class ChatPickerInventoryRefresh
{
    public static bool IsUsable(IReadOnlyList<ManagedModelInfo>? models)
    {
        if (models is null) return false;
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        return models.All(model => model?.FileName is { Length: > 5 and <= 255 } name
            && name == name.Trim() && name.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase)
            && !name.Any(ch => ch is '/' or '\\' or ':' || char.IsControl(ch))
            && names.Add(name));
    }

    public static bool HasExactPin(IReadOnlyList<ManagedModelInfo> models, string fileName) =>
        models.Count(model => string.Equals(model?.FileName, fileName, StringComparison.OrdinalIgnoreCase)) == 1;
}
