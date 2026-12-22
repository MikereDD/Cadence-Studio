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

    /// <summary>Relative path → lowercase SHA-256, always with Windows path identity (case-insensitive).</summary>
    [JsonPropertyName("files")]
    public Dictionary<string, string> Files
    {
        get => _files;
        set => _files = WindowsPathIdentity.Map(value, "Install receipt file list");
    }
    private Dictionary<string, string> _files = new(WindowsPathIdentity.Comparer);

    /// <summary>
    /// Files earlier releases shipped that this release authorizes for retirement (see
    /// <see cref="PayloadRetirement"/>). Optional; absent means nothing is retired.
    /// </summary>
    [JsonPropertyName("retired")] public List<string> Retired { get; set; } = [];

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
            {
                JsonGuards.RejectDuplicates(document.RootElement);
                JsonGuards.RejectNulls(document.RootElement);
            }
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
        foreach (var (relative, hash) in receipt.Files)
        {
            ValidateRelative(relative);
            if (!Sha256Pattern.IsMatch(hash))
                throw new InvalidDataException("Install receipt entry is invalid: " + relative);
        }
        if (receipt.Retired is null || receipt.Retired.Count > InstallerUpdateProtocol.MaximumInstalledFiles)
            throw new InvalidDataException("Install receipt retirement list is invalid.");
        var retired = new HashSet<string>(WindowsPathIdentity.Comparer);
        foreach (var relative in receipt.Retired)
        {
            ValidateRelative(relative);
            if (!retired.Add(relative) || receipt.Files.ContainsKey(relative) || IsReserved(relative))
                throw new InvalidDataException("Install receipt retirement entry is invalid: " + relative);
        }
        if (!receipt.Files.ContainsKey(InstallerUpdateProtocol.InstalledExecutableName))
            throw new InvalidDataException("Install receipt omits the application executable.");
        return receipt;
    }

    /// <summary>Setup's own state can never be retired by a payload declaration.</summary>
    private static bool IsReserved(string relative) =>
        WindowsPathIdentity.Comparer.Equals(relative, InstallerUpdateProtocol.ReceiptFileName) ||
        InnoInstallationClassifier.IsUninstallerName(Path.ChangeExtension(relative, ".exe"));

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
            relative.StartsWith('/') || relative.Split('/').Any(s => s.Length == 0 || s is "." or ".." || s.EndsWith('.') || s.EndsWith(' ')))
            throw new InvalidDataException("Unsafe relative installation path.");
    }
}
