using System;
using System.Text.Json;
using CadenceStudio.App.Models;

namespace CadenceStudio.App.Services;

internal enum AmazonTransportAction
{
    Previous,
    TogglePlayback,
    Next
}

internal static class AmazonTransportBridge
{
    public static string CreateScript(
        AmazonTransportAction action,
        AmazonNowPlayingSnapshot expected)
    {
        var selector = action switch
        {
            AmazonTransportAction.Previous =>
                "IconButton,MiniPlayer_PreviousButton",

            AmazonTransportAction.Next =>
                "IconButton,MiniPlayer_NextButton",

            AmazonTransportAction.TogglePlayback =>
                expected.IsPlaying
                    ? "IconButton,MiniPlayer_Pause"
                    : "IconButton,MiniPlayer_Play",

            _ => throw new ArgumentOutOfRangeException(nameof(action))
        };

        var expectedJson = JsonSerializer.Serialize(new
        {
            title = expected.Title,
            artist = expected.Artist,
            album = expected.Album,
            playing = expected.IsPlaying,
            selector
        });

        return """
            (() => {
                if (window.location.origin !==
                    'https://music.amazon.com')
                    return false;

                const expected = __EXPECTED_JSON__;

                const metadata = navigator.mediaSession?.metadata;

                if (!metadata)
                    return false;

                const clean = value =>
                    typeof value === 'string'
                        ? value.slice(0, 512).trim()
                        : '';

                if (clean(metadata.title) !== expected.title ||
                    clean(metadata.artist) !== expected.artist ||
                    clean(metadata.album) !== expected.album)
                    return false;

                const media = Array.from(
                    document.querySelectorAll('audio, video')
                ).filter(element =>
                    element.readyState >= 2 &&
                    !element.ended &&
                    Number.isFinite(element.duration) &&
                    element.duration > 0 &&
                    Number.isFinite(element.currentTime)
                );

                const unmuted = media.filter(
                    element => !element.muted
                );

                const unmutedPlaying = unmuted.filter(
                    element => !element.paused
                );

                const playing = media.filter(
                    element => !element.paused
                );

                const current = unmutedPlaying.length === 1
                    ? unmutedPlaying[0]
                    : unmutedPlaying.length > 1
                        ? null
                        : unmuted.length === 1
                            ? unmuted[0]
                            : unmuted.length > 1
                                ? null
                                : playing.length === 1
                                    ? playing[0]
                                    : playing.length === 0 && media.length === 1
                                        ? media[0]
                                        : null;

                if (!current ||
                    current.muted ||
                    (!current.paused) !== expected.playing)
                    return false;

                const candidates = Array.from(
                    document.querySelectorAll(
                        'button[data-testid="' +
                        expected.selector + '"]'
                    )
                ).filter(element =>
                    element instanceof HTMLButtonElement &&
                    element.isConnected &&
                    element.getClientRects().length > 0
                );

                if (candidates.length !== 1)
                    return false;

                const button = candidates[0];

                if (button.disabled ||
                    button.getAttribute('aria-disabled') === 'true')
                    return false;

                button.click();
                return true;
            })()
            """.Replace(
                "__EXPECTED_JSON__",
                expectedJson,
                StringComparison.Ordinal);
    }
}
