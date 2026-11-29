using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media.Imaging;

namespace CadenceStudio.App.Services;

internal static class AmazonArtworkLoader
{
    private const int MaximumBytes = 2 * 1024 * 1024;
    private const int MaximumDimension = 2048;
    private const int MaximumCacheEntries = 16;

    private static readonly object CacheGate = new();

    private static readonly Dictionary<string, byte[]> Cache =
        new(StringComparer.Ordinal);

    private static readonly Queue<string> CacheOrder = new();

    private static readonly HttpClient Client = new(
        new HttpClientHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseDefaultCredentials = false,
            Credentials = null
        })
    {
        Timeout = TimeSpan.FromSeconds(5)
    };

    public static async Task<byte[]?> LoadAsync(
        Uri? artworkUri,
        CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested ||
            artworkUri is null ||
            !AmazonNowPlayingProvider.IsAllowedArtworkUri(
                artworkUri.OriginalString, out var safeUri) ||
            safeUri is null)
            return null;

        var key = safeUri.AbsoluteUri;

        lock (CacheGate)
        {
            if (Cache.TryGetValue(key, out var cached))
                return (byte[])cached.Clone();
        }

        try
        {
            using var timeout =
                CancellationTokenSource.CreateLinkedTokenSource(
                    cancellationToken);

            timeout.CancelAfter(TimeSpan.FromSeconds(5));

            var token = timeout.Token;

            using var request =
                new HttpRequestMessage(HttpMethod.Get, safeUri);

            using var response = await Client.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                token).ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
                return null;

            var contentType =
                response.Content.Headers.ContentType?.MediaType;

            if (contentType is not
                ("image/jpeg" or "image/png"))
                return null;

            var length = response.Content.Headers.ContentLength;

            if (length.HasValue &&
                (length.Value <= 0 ||
                 length.Value > MaximumBytes))
                return null;

            using var stream =
                await response.Content.ReadAsStreamAsync(token)
                    .ConfigureAwait(false);

            using var buffer = new MemoryStream();

            var chunk = new byte[16384];

            while (true)
            {
                var count = await stream.ReadAsync(
                    chunk.AsMemory(), token)
                    .ConfigureAwait(false);

                if (count == 0)
                    break;

                if (buffer.Length + count > MaximumBytes)
                    return null;

                buffer.Write(chunk, 0, count);
            }

            if (buffer.Length == 0)
                return null;

            token.ThrowIfCancellationRequested();

            var bytes = buffer.ToArray();

            if (!ValidateImage(bytes, contentType))
                return null;

            token.ThrowIfCancellationRequested();

            lock (CacheGate)
            {
                if (!Cache.ContainsKey(key))
                {
                    while (Cache.Count >= MaximumCacheEntries)
                    {
                        var oldest = CacheOrder.Dequeue();
                        Cache.Remove(oldest);
                    }

                    Cache.Add(key, bytes);
                    CacheOrder.Enqueue(key);
                }
            }

            return (byte[])bytes.Clone();
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine(
                $"Amazon artwork unavailable: {ex.GetType().Name}");

            return null;
        }
    }

    private static bool ValidateImage(
        byte[] bytes,
        string contentType)
    {
        if (bytes.Length < 16 ||
            bytes.Length > MaximumBytes)
            return false;

        var jpeg =
            bytes[0] == 0xFF &&
            bytes[1] == 0xD8 &&
            bytes[2] == 0xFF;

        var png =
            bytes[0] == 0x89 &&
            bytes[1] == 0x50 &&
            bytes[2] == 0x4E &&
            bytes[3] == 0x47 &&
            bytes[4] == 0x0D &&
            bytes[5] == 0x0A &&
            bytes[6] == 0x1A &&
            bytes[7] == 0x0A;

        if ((contentType == "image/jpeg" && !jpeg) ||
            (contentType == "image/png" && !png))
            return false;

        try
        {
            using var stream = new MemoryStream(
                bytes, writable: false);

            var decoder = BitmapDecoder.Create(
                stream,
                BitmapCreateOptions.DelayCreation,
                BitmapCacheOption.OnDemand);

            if (decoder.Frames.Count != 1)
                return false;

            var frame = decoder.Frames[0];

            if (frame.PixelWidth <= 0 ||
                frame.PixelHeight <= 0 ||
                frame.PixelWidth > MaximumDimension ||
                frame.PixelHeight > MaximumDimension)
                return false;

            // Force a bounded decode before accepting the image.
            var converted = new FormatConvertedBitmap(
                frame,
                System.Windows.Media.PixelFormats.Bgra32,
                null,
                0);

            var stride = checked(converted.PixelWidth * 4);

            var pixels = new byte[
                checked(stride * converted.PixelHeight)];

            converted.CopyPixels(pixels, stride, 0);

            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }
}
