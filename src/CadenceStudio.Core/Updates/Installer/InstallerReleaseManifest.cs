using System.Text.Json;
using System.Text.Json.Serialization;

namespace CadenceStudio.Core.Updates.Installer;

/// <summary>Installer-manifest schema 4. Unknown and duplicate properties are rejected.</summary>
public sealed class InstallerReleaseManifest
{
    [JsonPropertyName("schemaVersion")] public int SchemaVersion { get; set; }
    [JsonPropertyName("manifestSequence")] public long ManifestSequence { get; set; }
    [JsonPropertyName("appId")] public string AppId { get; set; } = string.Empty;
    [JsonPropertyName("displayName")] public string DisplayName { get; set; } = string.Empty;
    [JsonPropertyName("platform")] public string Platform { get; set; } = string.Empty;
    [JsonPropertyName("architecture")] public string Architecture { get; set; } = string.Empty;
    [JsonPropertyName("channel")] public string Channel { get; set; } = string.Empty;
    [JsonPropertyName("version")] public string Version { get; set; } = string.Empty;
    [JsonPropertyName("publishedAt")] public string PublishedAt { get; set; } = string.Empty;
    [JsonPropertyName("minimumVersion")] public string MinimumVersion { get; set; } = string.Empty;
    [JsonPropertyName("updaterProtocolVersion")] public int UpdaterProtocolVersion { get; set; }
    [JsonPropertyName("minimumUpdaterProtocolVersion")] public int MinimumUpdaterProtocolVersion { get; set; }
    [JsonPropertyName("mandatory")] public bool Mandatory { get; set; }
    [JsonPropertyName("mandatoryReason")] public string? MandatoryReason { get; set; }
    [JsonPropertyName("releaseNotesUrl")] public string ReleaseNotesUrl { get; set; } = string.Empty;
    [JsonPropertyName("changelogUrl")] public string ChangelogUrl { get; set; } = string.Empty;
    [JsonPropertyName("installer")] public InstallerPackage Installer { get; set; } = new();
    [JsonPropertyName("source")] public ReleaseSource Source { get; set; } = new();
    [JsonPropertyName("rollback")] public ReleaseRollback Rollback { get; set; } = new();

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 16
    };

    /// <summary>Parses exact, already-authenticated bytes. Never call before signature verification.</summary>
    public static InstallerReleaseManifest Parse(ReadOnlySpan<byte> authenticatedBytes)
    {
        if (authenticatedBytes.IsEmpty || authenticatedBytes.Length > InstallerUpdateProtocol.MaximumManifestBytes)
            throw new InvalidDataException("Installer manifest size is invalid.");
        try
        {
            using (var document = JsonDocument.Parse(authenticatedBytes.ToArray(), new JsonDocumentOptions { MaxDepth = 16 }))
            {
                JsonGuards.RejectDuplicates(document.RootElement);
                JsonGuards.RejectNulls(document.RootElement, "mandatoryReason", "authenticodeSignerThumbprint");
            }
            return JsonSerializer.Deserialize<InstallerReleaseManifest>(authenticatedBytes, Json)
                ?? throw new InvalidDataException("Installer manifest is empty.");
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException("Installer manifest JSON was rejected: " + exception.Message, exception);
        }
    }
}

public sealed class InstallerPackage
{
    [JsonPropertyName("packageKind")] public string PackageKind { get; set; } = string.Empty;
    [JsonPropertyName("installScope")] public string InstallScope { get; set; } = string.Empty;
    [JsonPropertyName("innoAppId")] public string InnoAppId { get; set; } = string.Empty;
    [JsonPropertyName("fileName")] public string FileName { get; set; } = string.Empty;
    [JsonPropertyName("downloadUrl")] public string DownloadUrl { get; set; } = string.Empty;
    [JsonPropertyName("size")] public long Size { get; set; }
    [JsonPropertyName("sha256")] public string Sha256 { get; set; } = string.Empty;
    [JsonPropertyName("signature")] public ReleaseSignature Signature { get; set; } = new();
    [JsonPropertyName("authenticodeSignerThumbprint")] public string? AuthenticodeSignerThumbprint { get; set; }
}

internal static class JsonGuards
{
    /// <summary>
    /// An explicit null bypasses a property's default value and would surface later as a null reference.
    /// Only the named properties may be null.
    /// </summary>
    public static void RejectNulls(JsonElement value, params string[] nullable)
    {
        if (value.ValueKind == JsonValueKind.Null) throw new InvalidDataException("JSON document or array element is null.");
        if (value.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in value.EnumerateObject())
            {
                if (property.Value.ValueKind == JsonValueKind.Null)
                {
                    if (nullable.Contains(property.Name, StringComparer.Ordinal)) continue;
                    throw new InvalidDataException("Required JSON property is null: " + property.Name);
                }
                RejectNulls(property.Value, nullable);
            }
        }
        else if (value.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in value.EnumerateArray()) RejectNulls(item, nullable);
        }
    }

    public static void RejectDuplicates(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in value.EnumerateObject())
            {
                if (!names.Add(property.Name)) throw new InvalidDataException("Duplicate JSON property: " + property.Name);
                RejectDuplicates(property.Value);
            }
        }
        else if (value.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in value.EnumerateArray()) RejectDuplicates(item);
        }
    }
}
