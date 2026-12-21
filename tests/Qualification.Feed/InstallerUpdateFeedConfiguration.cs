namespace CadenceStudio.Core.Updates.Installer;

// QUALIFICATION BUILD ONLY. Replaces the production HTTPS feed binding with a read-only local folder
// (C:\CadenceFeed, mapped read-only into a disposable Windows Sandbox). Only transport differs: every
// byte is still authenticated by the unchanged manifest-signature, replay, validation and installer
// verification code, against the test-only trust anchor compiled in alongside this file.
public static class InstallerUpdateFeedConfiguration
{
    public const bool IsQualificationBuild = true;
    public const string FeedRoot = @"C:\CadenceFeed";

    public static IInstallerUpdateFeed Create() => new FolderInstallerUpdateFeed(FeedRoot);
}

public sealed class FolderInstallerUpdateFeed(string root) : IInstallerUpdateFeed
{
    public string Description => root;

    public Task<byte[]> GetManifestAsync(CancellationToken cancellationToken) =>
        Read(Path.Combine(root, InstallerUpdateProtocol.ManifestFileName), InstallerUpdateProtocol.MaximumManifestBytes, cancellationToken);

    public Task<byte[]> GetManifestSignatureAsync(CancellationToken cancellationToken) =>
        Read(Path.Combine(root, InstallerUpdateProtocol.ManifestSignatureFileName), ReleaseManifestAuthentication.MaximumSignatureBytes, cancellationToken);

    public async Task DownloadAsync(string url, string destination, long size, CancellationToken cancellationToken)
    {
        // Same exact-origin rule as production: the URL must be the approved release URL; only the
        // byte source is local (releases\v<version>\<file name>).
        const string prefix = "https://github.com/MikereDD/Cadence-Studio/releases/download/";
        if (!url.StartsWith(prefix, StringComparison.Ordinal)) throw new InvalidDataException("Unapproved release origin.");
        var parts = url[prefix.Length..].Split('/');
        if (parts.Length != 2 || !parts[0].StartsWith('v') || parts[1] != Path.GetFileName(parts[1]))
            throw new InvalidDataException("Unapproved release path.");
        var source = Path.Combine(root, "releases", parts[0], parts[1]);
        if (!File.Exists(source)) throw new FileNotFoundException("Release asset is not present in the qualification feed.");
        await using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (input.Length != size) throw new InvalidDataException("Unexpected release byte size.");
        await BoundedCopy.ToNewFileAsync(input, destination, size, cancellationToken);
    }

    private static async Task<byte[]> Read(string path, int maximum, CancellationToken cancellationToken)
    {
        if (!File.Exists(path)) throw new FileNotFoundException("No installer update document is published in the qualification feed.");
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        return await BoundedCopy.ToArrayAsync(stream, maximum, cancellationToken);
    }
}
