using System;
using System.Text.Json;
using CadenceStudio.App.Models;

namespace CadenceStudio.App.Services;

internal static class AmazonNowPlayingProvider
{
    public const string ObservationScript = """
        (() => {
            if (window.location.origin !==
                'https://music.amazon.com')
                return null;

            const metadata = navigator.mediaSession?.metadata;

            if (!metadata ||
                typeof metadata.title !== 'string' ||
                !metadata.title.trim())
                return null;

            const bounded = value =>
                typeof value === 'string'
                    ? value.slice(0, 512)
                    : '';

            const candidates = Array.from(
                document.querySelectorAll('audio, video')
            ).filter(media =>
                !media.ended &&
                media.readyState >= 2 &&
                Number.isFinite(media.duration) &&
                media.duration > 0 &&
                Number.isFinite(media.currentTime)
            );

            const unmuted = candidates.filter(
                media => !media.muted
            );

            const unmutedPlaying = unmuted.filter(
                media => !media.paused
            );

            const playing = candidates.filter(
                media => !media.paused
            );

            // Prefer the unambiguous unmuted stream so decorative muted Canvas
            // videos cannot shadow a playing or paused track. Fall back to a
            // single muted stream only when no unmuted candidate exists.
            const media = unmutedPlaying.length === 1
                ? unmutedPlaying[0]
                : unmutedPlaying.length > 1
                    ? null
                    : unmuted.length === 1
                        ? unmuted[0]
                        : unmuted.length > 1
                            ? null
                            : playing.length === 1
                                ? playing[0]
                                : playing.length === 0 &&
                                  candidates.length === 1
                                    ? candidates[0]
                                    : null;

            if (!media)
                return null;

            let artwork = null;

            for (const entry of Array.from(
                metadata.artwork ?? []
            ).slice(0, 8)) {
                try {
                    const url = new URL(
                        entry.src,
                        window.location.origin
                    );

                    if (url.protocol === 'https:' &&
                        url.hostname === 'm.media-amazon.com' &&
                        !url.port &&
                        !url.username &&
                        !url.password &&
                        !url.search &&
                        !url.hash &&
                        /\.(jpg|jpeg|png|webp)$/i.test(url.pathname) &&
                        url.href.length <= 2048) {
                        artwork = url.href;
                        break;
                    }
                } catch {}
            }

            return {
                title: bounded(metadata.title),
                artist: bounded(metadata.artist),
                album: bounded(metadata.album),
                artwork,
                isPlaying: !media.paused && !media.ended,
                isMuted: media.muted,
                positionSeconds: media.currentTime,
                durationSeconds: media.duration
            };
        })()
        """;

    public static bool IsAllowedArtworkUri(
        string? value,
        out Uri? uri)
    {
        uri = null;

        if (string.IsNullOrWhiteSpace(value) ||
            value.Length > 2048 ||
            !Uri.TryCreate(value, UriKind.Absolute,
                out var candidate))
            return false;

        if (!string.Equals(
                candidate.Scheme,
                Uri.UriSchemeHttps,
                StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(
                candidate.Host,
                "m.media-amazon.com",
                StringComparison.OrdinalIgnoreCase) ||
            candidate.Port != 443 ||
            candidate.UserInfo.Length != 0 ||
            candidate.Query.Length != 0 ||
            candidate.Fragment.Length != 0)
            return false;

        var path = candidate.AbsolutePath;

        if (!path.EndsWith(".jpg",
                StringComparison.OrdinalIgnoreCase) &&
            !path.EndsWith(".jpeg",
                StringComparison.OrdinalIgnoreCase) &&
            !path.EndsWith(".png",
                StringComparison.OrdinalIgnoreCase) &&
            !path.EndsWith(".webp",
                StringComparison.OrdinalIgnoreCase))
            return false;

        uri = candidate;
        return true;
    }

    public static AmazonNowPlayingSnapshot? Parse(
        string? json)
    {
        if (string.IsNullOrWhiteSpace(json) ||
            json.Length > 16384)
            return null;

        try
        {
            using var document = JsonDocument.Parse(
                json,
                new JsonDocumentOptions
                {
                    MaxDepth = 8
                });

            var root = document.RootElement;

            if (root.ValueKind != JsonValueKind.Object)
                return null;

            var title = ReadText(root, "title");

            if (string.IsNullOrWhiteSpace(title))
                return null;

            if (!TryReadNumber(
                    root, "positionSeconds",
                    out var position) ||
                !TryReadNumber(
                    root, "durationSeconds",
                    out var duration) ||
                duration <= 0 ||
                position < 0)
                return null;

            if (!TryReadBoolean(
                    root, "isPlaying",
                    out var playing) ||
                !TryReadBoolean(
                    root, "isMuted",
                    out var muted))
                return null;

            IsAllowedArtworkUri(
                ReadText(root, "artwork", 2048),
                out var artwork);

            return new AmazonNowPlayingSnapshot(
                title,
                ReadText(root, "artist"),
                ReadText(root, "album"),
                artwork,
                playing,
                muted,
                Math.Clamp(position, 0, duration),
                duration);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string ReadText(
        JsonElement root,
        string name,
        int maxLength = 512)
    {
        if (!root.TryGetProperty(name, out var value) ||
            value.ValueKind != JsonValueKind.String)
            return string.Empty;

        var text = value.GetString()?.Trim() ?? string.Empty;

        return text.Length <= maxLength
            ? text
            : string.Empty;
    }

    private static bool TryReadNumber(
        JsonElement root,
        string name,
        out double result)
    {
        result = 0;

        return root.TryGetProperty(name, out var value) &&
               value.ValueKind == JsonValueKind.Number &&
               value.TryGetDouble(out result) &&
               double.IsFinite(result);
    }

    private static bool TryReadBoolean(
        JsonElement root,
        string name,
        out bool result)
    {
        result = false;

        if (!root.TryGetProperty(name, out var value))
            return false;

        if (value.ValueKind == JsonValueKind.True)
        {
            result = true;
            return true;
        }

        return value.ValueKind == JsonValueKind.False;
    }
}
