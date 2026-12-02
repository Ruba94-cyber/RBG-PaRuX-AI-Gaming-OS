using System.Text.Json.Serialization;

namespace PaRuX.Contracts;

/// <summary>A versioned catalog of existing connector capabilities, not a connection or grant.</summary>
public sealed record AppConnectorDiscoveryResponse(
    int SchemaVersion,
    bool DiscoveryRequiresOnline,
    IReadOnlyList<AppConnectorDescriptor> Connectors);

/// <summary>Redacted discovery for one supported source. No selected path, account or credential is present.</summary>
public sealed record AppConnectorDescriptor(
    string Id,
    int Version,
    string DisplayName,
    AppConnectorResourceKind ResourceKind,
    AppConnectorTransport Transport,
    AppConnectorAuthorization SelectionAuthorization,
    AppConnectorSelection Selection,
    AppConnectorOfflineScope OfflineScope,
    IReadOnlyList<AppConnectorCapability> Capabilities);

[JsonConverter(typeof(JsonStringEnumConverter<AppConnectorResourceKind>))]
public enum AppConnectorResourceKind { Notes, Documents, MailExport, CalendarExport, Bookmarks }

[JsonConverter(typeof(JsonStringEnumConverter<AppConnectorTransport>))]
public enum AppConnectorTransport { LocalFiles }

[JsonConverter(typeof(JsonStringEnumConverter<AppConnectorAuthorization>))]
public enum AppConnectorAuthorization { DesktopOwnerAndExplicitSourceSelection }

[JsonConverter(typeof(JsonStringEnumConverter<AppConnectorSelection>))]
public enum AppConnectorSelection
{
    RequiresLocalSelection,
    /// <summary>A selection exists; discovery does not verify its location, readability or availability.</summary>
    SelectionSavedUnverified
}

[JsonConverter(typeof(JsonStringEnumConverter<AppConnectorOfflineScope>))]
public enum AppConnectorOfflineScope
{
    /// <summary>No external API; underlying files must be available locally (such as already synced files).</summary>
    RequiresAvailableLocalFiles
}

[JsonConverter(typeof(JsonStringEnumConverter<AppConnectorCapability>))]
public enum AppConnectorCapability { ReadOnlyPreview }
