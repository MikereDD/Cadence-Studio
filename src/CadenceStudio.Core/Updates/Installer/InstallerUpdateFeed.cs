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

/// <summary>
/// Production transport: approved HTTPS origins only, no redirects except from github.com to GitHub release
/// storage, no content encoding, bounded sizes and times. A timeout is an <see cref="IOException"/>;
/// <see cref="OperationCanceledException"/> always means the caller cancelled.
/// </summary>
public sealed class HttpsInstallerUpdateFeed : IInstallerUpdateFeed
{
    private const int MaximumRedirects = 3;

    public static Uri ManifestEndpoint { get; } = new(
        $"https://raw.githubusercontent.com/MikereDD/Cadence-Studio/main/updates/{ProductInfo.UpdateChannel}/{InstallerUpdateProtocol.ManifestFileName}");

    public static Uri ManifestSignatureEndpoint { get; } = new(
        $"https://raw.githubusercontent.com/MikereDD/Cadence-Studio/main/updates/{ProductInfo.UpdateChannel}/{InstallerUpdateProtocol.ManifestSignatureFileName}");

    private static readonly HttpClient ProductionClient = CreateClient(CreateHandler());

    private readonly HttpClient _client;
    private readonly TimeSpan _metadataTimeout = TimeSpan.FromSeconds(15);
    private readonly TimeSpan _downloadTimeout = TimeSpan.FromMinutes(20);

    public HttpsInstallerUpdateFeed() => _client = ProductionClient;

    /// <summary>
    /// Tests only. The handler comes from <see cref="CreateHandler"/>, adjusted to dial a loopback server and
    /// trust its certificate; URLs, origin checks, redirects and limits are the production ones.
    /// </summary>
    internal HttpsInstallerUpdateFeed(SocketsHttpHandler handler, TimeSpan metadataTimeout, TimeSpan downloadTimeout)
    {
        _client = CreateClient(handler);
        _metadataTimeout = metadataTimeout;
        _downloadTimeout = downloadTimeout;
    }

    internal static SocketsHttpHandler CreateHandler() => new()
    {
        AllowAutoRedirect = false,
        AutomaticDecompression = DecompressionMethods.None,
        UseCookies = false,
        ConnectTimeout = TimeSpan.FromSeconds(15)
    };

    public string Description => ManifestEndpoint.ToString();

    public Task<byte[]> GetManifestAsync(CancellationToken cancellationToken) =>
        GetBoundedAsync(ManifestEndpoint, InstallerUpdateProtocol.MaximumManifestBytes, cancellationToken);

    public Task<byte[]> GetManifestSignatureAsync(CancellationToken cancellationToken) =>
        GetBoundedAsync(ManifestSignatureEndpoint, ReleaseManifestAuthentication.MaximumSignatureBytes, cancellationToken);

    public Task DownloadAsync(string url, string destination, long size, CancellationToken cancellationToken)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var origin) || !IsPlainHttps(origin) || origin.Host != "github.com")
            throw new InvalidDataException("Unapproved release download origin.");
        return WithTimeout(_downloadTimeout, "Release download", async token =>
        {
            using var response = await GetReleaseAsync(origin, token);
            if (response.StatusCode != HttpStatusCode.OK)
                throw new IOException($"Release download returned HTTP {(int)response.StatusCode}.");
            if (response.Content.Headers.ContentEncoding.Count != 0 ||
                (response.Content.Headers.ContentLength is long length && length != size))
                throw new InvalidDataException("Unexpected release response or byte size.");
            await using var input = await response.Content.ReadAsStreamAsync(token);
            await BoundedCopy.ToNewFileAsync(input, destination, size, token);
            return true;
        }, cancellationToken);
    }

    private async Task<HttpResponseMessage> GetReleaseAsync(Uri uri, CancellationToken token)
    {
        for (var redirects = 0; ; redirects++)
        {
            var response = await _client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, token);
            if ((int)response.StatusCode is not (301 or 302 or 303 or 307 or 308)) return response;
            using (response)
            {
                if (redirects == MaximumRedirects) throw new InvalidDataException("Too many release download redirects.");
                var location = response.Headers.Location ?? throw new InvalidDataException("Missing redirect location.");
                uri = location.IsAbsoluteUri ? location : new Uri(uri, location);
                if (!IsPlainHttps(uri) || uri.Host is not ("release-assets.githubusercontent.com" or "objects.githubusercontent.com"))
                    throw new InvalidDataException("Unapproved release download redirect.");
            }
        }
    }

    private static bool IsPlainHttps(Uri uri) =>
        uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort && uri.UserInfo.Length == 0 && uri.Fragment.Length == 0;

    private Task<byte[]> GetBoundedAsync(Uri uri, int maximum, CancellationToken cancellationToken) =>
        WithTimeout(_metadataTimeout, "Installer feed request", async token =>
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true };
            using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
            if (response.StatusCode == HttpStatusCode.NotFound)
                throw new FileNotFoundException("No installer update document is published at the approved endpoint.");
            if (response.StatusCode != HttpStatusCode.OK)
                throw new IOException($"Installer feed returned HTTP {(int)response.StatusCode}.");
            if (response.Content.Headers.ContentEncoding.Count != 0)
                throw new InvalidDataException("Installer feed response must not use content encoding.");
            await using var stream = await response.Content.ReadAsStreamAsync(token);
            return await BoundedCopy.ToArrayAsync(stream, maximum, token);
        }, cancellationToken);

    /// <summary>Bounds the whole exchange, body included; HttpClient.Timeout would stop at the headers.</summary>
    private static async Task<T> WithTimeout<T>(TimeSpan limit, string what, Func<CancellationToken, Task<T>> exchange, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(limit);
        try { return await exchange(timeout.Token); }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            throw new IOException(what + " timed out.", exception);
        }
    }

    private static HttpClient CreateClient(SocketsHttpHandler handler)
    {
        var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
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

    /// <summary>Creates the file, or leaves nothing behind: a partial download is deleted.</summary>
    public static async Task ToNewFileAsync(Stream input, string destination, long size, CancellationToken cancellationToken)
    {
        UpdateTransactionPaths.Canonical(destination);
        var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            await using (output)
            {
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
        catch
        {
            try { File.Delete(destination); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
            throw;
        }
    }
}
