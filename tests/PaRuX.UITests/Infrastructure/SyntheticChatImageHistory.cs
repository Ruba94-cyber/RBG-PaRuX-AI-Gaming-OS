using System.Text.Json;

namespace PaRuX.UITests.Infrastructure;

/// <summary>A color-asymmetric local PNG and one ordinary saved Chat; no real media, renderer or model.</summary>
internal static class SyntheticChatImageHistory
{
    internal const string Id = "3815c61b23b34c89aa6d228b430f5acd";
    internal const string Title = "Native local image copy fixture";
    internal const string Marker = "Ordinary saved image fixture";
    internal const string FileName = "synthetic-review.png";
    private const string Png = "iVBORw0KGgoAAAANSUhEUgAAAAMAAAACCAYAAACddGYaAAAAGklEQVR4nGP4z8DwHwwZ/gMxA4j63wBk/gcAkQsMdbQMZKoAAAAASUVORK5CYII=";

    internal static string SourcePath(string dataRoot) => Path.Combine(dataRoot, "attachments", FileName);

    internal static string Document(string dataRoot, DateTime timestamp)
    {
        string source = SourcePath(dataRoot);
        Directory.CreateDirectory(Path.GetDirectoryName(source)!);
        byte[] bytes = Convert.FromBase64String(Png);
        using (var file = new FileStream(source, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            file.Write(bytes);
        return JsonSerializer.Serialize(new
        {
            Id,
            Title,
            CreatedUtc = timestamp,
            UpdatedUtc = timestamp,
            IsIncognito = false,
            Messages = new[]
            {
                new
                {
                    Role = "assistant",
                    Content = Marker,
                    MessageId = "8c8ed00d780b44b98534e676ec1dea5e",
                    TimestampUtc = timestamp,
                    Attachments = new[]
                    {
                        new { Id = "ada731125c7f4e378674b8f3464d4140", FileName, LocalPath = source,
                            MediaType = "image/png", SizeBytes = bytes.Length }
                    }
                }
            },
            Branches = Array.Empty<object>()
        });
    }
}
