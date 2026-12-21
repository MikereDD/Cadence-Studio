using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace CadenceStudio.Core.Updates.Installer;

/// <summary>
/// Inventory of every file a protocol-4 Setup installs, generated at packaging time and compiled into
/// the Setup (so it is covered by the Setup's detached signature). It is the ownership record used for
/// final target verification and for removing only files the new Setup introduced during rollback.
/// </summary>
public sealed class InstallReceipt
{
    private static readonly Regex Sha256Pattern = new("^[a-f0-9]{64}$", RegexOptions.CultureInvariant);
    private static readonly JsonSerializerOptions Json = new()
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 8
    };

    [JsonPropertyName("formatVersion")] public int FormatVersion { get; set; }
    [JsonPropertyName("appId")] public string AppId { get; set; } = string.Empty;
    [JsonPropertyName("innoAppId")] public string InnoAppId { get; set; } = string.Empty;
    [JsonPropertyName("version")] public string Version { get; set; } = string.Empty;
    [JsonPropertyName("architecture")] public string Architecture { get; set; } = string.Empty;
    [JsonPropertyName("files")] public Dictionary<string, string> Files { get; set; } = new(StringComparer.Ordinal);

    public static InstallReceipt Read(string installRoot)
    {
        var path = UpdateTransactionPaths.Canonical(Path.Combine(installRoot, InstallerUpdateProtocol.ReceiptFileName));
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length is <= 0 or > InstallerUpdateProtocol.MaximumReceiptBytes)
            throw new InvalidDataException("Install receipt size is invalid.");
        var bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        InstallReceipt receipt;
        try
        {
            using (var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 8 }))
                JsonGuards.RejectDuplicates(document.RootElement);
            receipt = JsonSerializer.Deserialize<InstallReceipt>(bytes, Json) ?? throw new InvalidDataException("Install receipt is empty.");
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException("Install receipt JSON is invalid.", exception);
        }

        if (receipt.FormatVersion != 1 || receipt.AppId != ProductInfo.AppId ||
            receipt.InnoAppId != InstallerUpdateProtocol.InnoAppId ||
            !ReleaseVersion.TryParse(receipt.Version, out _) ||
            receipt.Architecture is not ("win-x64" or "win-arm64") ||
            receipt.Files.Count is 0 or > InstallerUpdateProtocol.MaximumInstalledFiles)
            throw new InvalidDataException("Install receipt identity is invalid.");
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (relative, hash) in receipt.Files)
        {
            ValidateRelative(relative);
            if (!seen.Add(relative) || !Sha256Pattern.IsMatch(hash))
                throw new InvalidDataException("Install receipt entry is invalid: " + relative);
        }
        if (!receipt.Files.ContainsKey(InstallerUpdateProtocol.InstalledExecutableName))
            throw new InvalidDataException("Install receipt omits the application executable.");
        return receipt;
    }

    /// <summary>Every receipt file must exist under the root with the exact recorded bytes.</summary>
    public void VerifyInstalled(string installRoot)
    {
        foreach (var (relative, hash) in Files)
        {
            var path = Resolve(installRoot, relative);
            if (!File.Exists(path)) throw new InvalidDataException("Installed file is missing: " + relative);
            if (!string.Equals(InstallerMaterials.Sha256File(path), hash, StringComparison.Ordinal))
                throw new InvalidDataException("Installed file differs from the install receipt: " + relative);
        }
    }

    public static string Resolve(string root, string relative)
    {
        ValidateRelative(relative);
        var path = UpdateTransactionPaths.Canonical(Path.Combine(root, relative.Replace('/', '\\')));
        if (!UpdateTransactionPaths.Within(path, root)) throw new InvalidDataException("Receipt path escapes the installation.");
        return path;
    }

    public static void ValidateRelative(string relative)
    {
        if (string.IsNullOrEmpty(relative) || relative.Length > 260 || relative.Contains('\\') || relative.Contains(':') ||
            relative.StartsWith('/') || relative.Split('/').Any(s => s.Length == 0 || s is "." or ".."))
            throw new InvalidDataException("Unsafe relative installation path.");
    }
}
