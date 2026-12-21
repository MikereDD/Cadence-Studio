using System.Net;
using System.Net.Http.Headers;

namespace CadenceStudio.Core.Updates.Installer;

/// <summary>
/// Transport for the installer feed. Transport only moves bytes: every byte it returns is authenticated
/// by the caller (manifest signature, installer size/hash/signature) before use.
/// </summary>
public interface IInstallerUpdateFeed
{
    string Description { get; }
    Task<byte[]> GetManifestAsync(CancellationToken cancellationToken);
    Task<byte[]> GetManifestSignatureAsync(CancellationToken cancellationToken);
    /// <summary>Writes exactly <paramref name="size"/> bytes to a new file at <paramref name="destination"/>.</summary>
    Task DownloadAsync(string url, string destination, long size, CancellationToken cancellationToken);
}

/// <summary>Production transport: approved HTTPS origins only, no cross-origin redirects except GitHub release storage.</summary>
public sealed class HttpsInstallerUpdateFeed : IInstallerUpdateFeed
{
    public static Uri ManifestEndpoint { get; } = new(
        $"https://raw.githubusercontent.com/MikereDD/Cadence-Studio/main/updates/{ProductInfo.UpdateChannel}/{InstallerUpdateProtocol.ManifestFileName}");

    public static Uri ManifestSignatureEndpoint { get; } = new(
        $"https://raw.githubusercontent.com/MikereDD/Cadence-Studio/main/updates/{ProductInfo.UpdateChannel}/{InstallerUpdateProtocol.ManifestSignatureFileName}");

    private static readonly HttpClient MetadataClient = CreateClient(TimeSpan.FromSeconds(15));

    public string Description => ManifestEndpoint.ToString();

    public Task<byte[]> GetManifestAsync(CancellationToken cancellationToken) =>
        GetBoundedAsync(ManifestEndpoint, InstallerUpdateProtocol.MaximumManifestBytes, cancellationToken);

    public Task<byte[]> GetManifestSignatureAsync(CancellationToken cancellationToken) =>
        GetBoundedAsync(ManifestSignatureEndpoint, ReleaseManifestAuthentication.MaximumSignatureBytes, cancellationToken);

    public async Task DownloadAsync(string url, string destination, long size, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(20));
        using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, AutomaticDecompression = DecompressionMethods.None })
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("CadenceStudio/" + ProductInfo.InformationalVersion);
        var uri = new Uri(url);
        HttpResponseMessage? response = null;
        try
        {
            for (var hop = 0; hop < 4; hop++)
            {
                response?.Dispose();
                response = await client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                if ((int)response.StatusCode is not (301 or 302 or 303 or 307 or 308)) break;
                var location = response.Headers.Location ?? throw new InvalidDataException("Missing redirect location.");
                uri = location.IsAbsoluteUri ? location : new Uri(uri, location);
                if (uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort || uri.UserInfo.Length != 0 || uri.Fragment.Length != 0 ||
                    uri.Host is not ("release-assets.githubusercontent.com" or "objects.githubusercontent.com"))
                    throw new InvalidDataException("Unapproved release download redirect.");
            }
            if (response is null || response.StatusCode != HttpStatusCode.OK ||
                response.Content.Headers.ContentEncoding.Count != 0 ||
                (response.Content.Headers.ContentLength is long length && length != size))
                throw new InvalidDataException("Unexpected release response or byte size.");
            await using var input = await response.Content.ReadAsStreamAsync(timeout.Token);
            await BoundedCopy.ToNewFileAsync(input, destination, size, timeout.Token);
        }
        finally { response?.Dispose(); }
    }

    private static async Task<byte[]> GetBoundedAsync(Uri uri, int maximum, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true };
        using var response = await MetadataClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
            throw new FileNotFoundException("No installer update document is published at the approved endpoint.");
        if (!response.IsSuccessStatusCode)
            throw new IOException($"Installer feed returned HTTP {(int)response.StatusCode}.");
        if (response.Content.Headers.ContentEncoding.Count != 0)
            throw new InvalidDataException("Installer feed response must not use content encoding.");
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        return await BoundedCopy.ToArrayAsync(stream, maximum, cancellationToken);
    }

    private static HttpClient CreateClient(TimeSpan timeout)
    {
        var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = timeout };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("CadenceStudio/" + ProductInfo.InformationalVersion);
        return client;
    }
}

public static class BoundedCopy
{
    public static async Task<byte[]> ToArrayAsync(Stream source, int maximum, CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        int read;
        while ((read = await source.ReadAsync(chunk, cancellationToken)) != 0)
        {
            if (buffer.Length + read > maximum) throw new InvalidDataException("Response exceeds its size limit.");
            await buffer.WriteAsync(chunk.AsMemory(0, read), cancellationToken);
        }
        if (buffer.Length == 0) throw new InvalidDataException("Response is empty.");
        return buffer.ToArray();
    }

    public static async Task ToNewFileAsync(Stream input, string destination, long size, CancellationToken cancellationToken)
    {
        UpdateTransactionPaths.Canonical(destination);
        await using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        var buffer = new byte[81920];
        long count = 0;
        int read;
        while ((read = await input.ReadAsync(buffer, cancellationToken)) != 0)
        {
            count += read;
            if (count > size) throw new InvalidDataException("Download exceeds the exact expected size.");
            await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
        }
        if (count != size) throw new InvalidDataException("Download is truncated.");
        output.Flush(true);
    }
}
