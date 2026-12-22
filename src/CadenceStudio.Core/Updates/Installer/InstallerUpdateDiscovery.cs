namespace CadenceStudio.Core.Updates.Installer;

public enum InstallerCheckState
{
    Current,
    UpdateAvailable,
    Unavailable,
    Rejected,
    UpdaterTooOld,
    ManualInstallerRequired,
    Failed
}

public sealed record InstallerCheckResult(
    InstallerCheckState State,
    string Message,
    InstallerSelection? Selection = null,
    byte[]? ManifestBytes = null,
    byte[]? ManifestSignature = null);

/// <summary>
/// Protocol-4 discovery. The exact published bytes are authenticated with the pinned release identity
/// before any field is read; then schema, identity and eligibility are validated; then the shared
/// replay high-water mark is advanced (rollback and equal-sequence equivocation are rejected).
/// </summary>
public sealed class InstallerUpdateDiscovery(IInstallerUpdateFeed feed, ManifestReplayStateStore replayStore)
{
    public async Task<InstallerCheckResult> CheckAsync(string installedVersion, CancellationToken cancellationToken = default)
    {
        byte[] manifestBytes, signature;
        try
        {
            manifestBytes = await feed.GetManifestAsync(cancellationToken);
            signature = await feed.GetManifestSignatureAsync(cancellationToken);
        }
        catch (FileNotFoundException)
        {
            return new(InstallerCheckState.Unavailable, $"No {ProductInfo.UpdateChannel} installer update is published yet.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception exception) when (exception is IOException or HttpRequestException or TaskCanceledException or InvalidDataException)
        {
            return new(InstallerCheckState.Failed, "Update check could not reach the approved feed: " + exception.Message);
        }

        try
        {
            var authorization = ReleaseManifestAuthentication.VerifyExact(manifestBytes, signature);
            var manifest = InstallerReleaseManifest.Parse(manifestBytes);
            var selection = InstallerManifestValidator.Validate(manifest, UpdateMaterials.Architecture, installedVersion);
            // May wait briefly for another process; keep that off the caller's (UI) thread.
            await Task.Run(() => replayStore.Observe(manifest.ManifestSequence,
                ReleaseManifestAuthentication.ComputeSha256(manifestBytes), manifest.PublishedAt), cancellationToken);
            return selection.Eligibility switch
            {
                InstallerEligibility.Eligible => new(InstallerCheckState.UpdateAvailable,
                    $"Update v{manifest.Version} is available. Manifest sequence {manifest.ManifestSequence} authorized by {authorization.KeyId}.",
                    selection, manifestBytes, signature),
                InstallerEligibility.Current => new(InstallerCheckState.Current,
                    $"Cadence Studio {ProductInfo.DisplayVersion} is current. Signed manifest sequence {manifest.ManifestSequence} is trusted.", selection),
                InstallerEligibility.NewerThanPublished => new(InstallerCheckState.Current,
                    $"This build is newer than the published release ({manifest.Version}).", selection),
                InstallerEligibility.BelowMinimumVersion => new(InstallerCheckState.ManualInstallerRequired,
                    $"Update {manifest.Version} cannot be applied automatically from {installedVersion}; run its Setup manually.", selection),
                _ => new(InstallerCheckState.UpdaterTooOld,
                    $"Update {manifest.Version} requires updater protocol {manifest.MinimumUpdaterProtocolVersion}.", selection)
            };
        }
        catch (InvalidDataException exception)
        {
            return new(InstallerCheckState.Rejected, "Update metadata was rejected: " + exception.Message);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Nothing was recorded as trusted, so nothing is offered.
            return new(InstallerCheckState.Failed, "Update check could not record trusted state: " + exception.Message);
        }
    }
}
