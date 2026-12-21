using System.Text.RegularExpressions;

namespace CadenceStudio.Core.Updates.Installer;

public enum InstallerEligibility
{
    Eligible,
    Current,
    NewerThanPublished,
    BelowMinimumVersion,
    UpdaterTooOld
}

public sealed record InstallerSelection(
    InstallerReleaseManifest Manifest,
    ReleaseVersion Target,
    InstallerEligibility Eligibility);

/// <summary>
/// Schema-4 validation. Every security-relevant field is bound to a compiled expectation; the manifest
/// can only repeat what this build already knows (product, channel, platform, architecture, package
/// kind, scope, Inno AppId, exact file name, exact origin, pinned signing identity).
/// </summary>
public static class InstallerManifestValidator
{
    private static readonly Regex Sha256Pattern = new("^[a-f0-9]{64}$", RegexOptions.CultureInvariant);
    private static readonly Regex CommitPattern = new("^(?:[a-f0-9]{40}|[a-f0-9]{64})$", RegexOptions.CultureInvariant);
    private static readonly Regex SafeRelativePathPattern = new("^[A-Za-z0-9._/-]+$", RegexOptions.CultureInvariant);

    /// <summary>
    /// Windows publisher identities this build accepts. Released Cadence Setups carry no Authenticode
    /// signature, so none is pinned: a manifest naming a thumbprint is rejected rather than trusted,
    /// because a remote document must never introduce a new signing identity.
    /// </summary>
    internal static IReadOnlyList<string> PinnedAuthenticodeThumbprints { get; } = [];

    public static InstallerSelection Validate(
        InstallerReleaseManifest manifest,
        string expectedArchitecture,
        string installedVersion,
        int localProtocol = InstallerUpdateProtocol.UpdaterProtocolVersion)
    {
        Require(manifest.SchemaVersion == InstallerUpdateProtocol.ManifestSchemaVersion,
            $"Unsupported installer manifest schema {manifest.SchemaVersion}.");
        Require(manifest.ManifestSequence > 0, "manifestSequence must be positive.");
        Require(manifest.AppId == ProductInfo.AppId, "Manifest appId does not identify Cadence Studio.");
        Require(manifest.DisplayName == ProductInfo.Name, "Manifest displayName does not match.");
        Require(manifest.Platform == "windows", "Manifest platform is not windows.");
        Require(manifest.Architecture == expectedArchitecture, "Manifest architecture does not match this process.");
        Require(manifest.Channel == ProductInfo.UpdateChannel, "Manifest channel does not match; channels never switch silently.");
        Require(ReleaseVersion.TryParse(manifest.Version, out var target), "Manifest version is malformed.");
        Require(ReleaseVersion.TryParse(manifest.MinimumVersion, out var minimum), "Manifest minimumVersion is malformed.");
        Require(minimum!.CompareTo(target) <= 0, "minimumVersion is newer than the target.");
        Require(target!.IsDevelopment == (ProductInfo.UpdateChannel == "development"),
            "Version grammar does not match the channel.");
        Require(DateTimeOffset.TryParse(manifest.PublishedAt, out _), "publishedAt is invalid.");
        Require(manifest.UpdaterProtocolVersion == InstallerUpdateProtocol.UpdaterProtocolVersion,
            "Installer manifests must declare updater protocol 4.");
        Require(manifest.MinimumUpdaterProtocolVersion >= InstallerUpdateProtocol.UpdaterProtocolVersion &&
                manifest.MinimumUpdaterProtocolVersion <= manifest.UpdaterProtocolVersion,
            "minimumUpdaterProtocolVersion is inconsistent.");
        Require(!manifest.Mandatory || !string.IsNullOrWhiteSpace(manifest.MandatoryReason),
            "Mandatory manifest is missing mandatoryReason.");
        Require(IsHttpsOrSafeRelativePath(manifest.ReleaseNotesUrl), "releaseNotesUrl is not approved.");
        Require(IsHttpsOrSafeRelativePath(manifest.ChangelogUrl), "changelogUrl is not approved.");

        ValidateInstaller(manifest.Installer, manifest.Version, expectedArchitecture);

        Require(string.Equals(manifest.Source.RepositoryUrl.TrimEnd('/'), ProductInfo.SourceRepositoryUrl,
            StringComparison.OrdinalIgnoreCase), "Source repository does not match.");
        Require(manifest.Source.Tag == "v" + manifest.Version, "Source tag does not equal v + version.");
        Require(CommitPattern.IsMatch(manifest.Source.Commit), "Source commit must be a full lowercase identifier.");
        Require(manifest.Rollback.Supported && manifest.Rollback.RetainVersions == 1 &&
                ReleaseVersion.TryParse(manifest.Rollback.MinimumRollbackVersion, out var rollbackMinimum) &&
                rollbackMinimum!.CompareTo(target) <= 0,
            "Windows rollback policy must retain exactly one known-good version.");

        Require(ReleaseVersion.TryParse(installedVersion, out var installed), "Installed version is malformed.");
        InstallerEligibility eligibility;
        if (localProtocol < manifest.MinimumUpdaterProtocolVersion) eligibility = InstallerEligibility.UpdaterTooOld;
        else if (target.CompareTo(installed) == 0) eligibility = InstallerEligibility.Current;
        else if (target.CompareTo(installed) < 0) eligibility = InstallerEligibility.NewerThanPublished;
        else if (installed!.CompareTo(minimum) < 0) eligibility = InstallerEligibility.BelowMinimumVersion;
        else eligibility = InstallerEligibility.Eligible;
        return new InstallerSelection(manifest, target, eligibility);
    }

    private static void ValidateInstaller(InstallerPackage installer, string version, string architecture)
    {
        Require(installer.PackageKind == InstallerUpdateProtocol.PackageKind, "Unsupported package kind.");
        Require(installer.InstallScope == InstallerUpdateProtocol.InstallScope, "Unsupported installation scope.");
        Require(string.Equals(installer.InnoAppId, InstallerUpdateProtocol.InnoAppId, StringComparison.Ordinal),
            "Installer AppId does not match the registered Cadence installation identity.");
        var expectedName = InstallerUpdateProtocol.ExpectedInstallerFileName(version, architecture);
        Require(installer.FileName == expectedName, $"Installer must be named exactly {expectedName}.");
        Require(installer.DownloadUrl == InstallerUpdateProtocol.ExpectedDownloadUrl(version, expectedName),
            "Unapproved installer origin.");
        Require(installer.Size is > 0 and <= InstallerUpdateProtocol.MaximumInstallerBytes, "Installer size is invalid.");
        Require(Sha256Pattern.IsMatch(installer.Sha256), "Installer sha256 must be 64 lowercase hex characters.");
        Require(installer.AuthenticodeSignerThumbprint is null ||
                PinnedAuthenticodeThumbprints.Contains(installer.AuthenticodeSignerThumbprint, StringComparer.Ordinal),
            "Manifest names an Authenticode publisher this build does not pin.");

        var signature = installer.Signature;
        Require(signature.FileName == expectedName + ".sig", "Installer signature file name is not exact.");
        Require(signature.DownloadUrl == InstallerUpdateProtocol.ExpectedDownloadUrl(version, signature.FileName),
            "Unapproved installer signature origin.");
        Require(signature.Size is > 0 and <= ReleaseManifestAuthentication.MaximumSignatureBytes,
            "Installer signature size is invalid.");
        Require(Sha256Pattern.IsMatch(signature.Sha256), "Installer signature sha256 is invalid.");
        // Pinned identity: key ID, algorithm and SPKI fingerprint must name a locally authorized key.
        var trusted = ReleaseTrustPolicy.RequireAuthorizingReleaseKey(signature.KeyId, signature.Algorithm);
        Require(string.Equals(trusted.PublicKeySha256, signature.PublicKeySha256, StringComparison.Ordinal),
            "Installer signature names an unapproved key fingerprint.");
    }

    private static bool IsHttpsOrSafeRelativePath(string value)
    {
        if (Uri.TryCreate(value, UriKind.Absolute, out var uri))
            return uri.Scheme == Uri.UriSchemeHttps && !string.IsNullOrWhiteSpace(uri.Host);
        return !string.IsNullOrWhiteSpace(value) && !value.StartsWith('/') && !value.Contains('\\') &&
               SafeRelativePathPattern.IsMatch(value) && value.Split('/').All(segment => segment != "..");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidDataException(message);
    }
}
