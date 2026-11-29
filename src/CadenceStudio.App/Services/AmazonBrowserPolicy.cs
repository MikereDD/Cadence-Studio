using System;

namespace CadenceStudio.App.Services;

internal static class AmazonBrowserPolicy
{
    private static bool TryGetSecureUri(
        string? destination, out Uri? uri)
    {
        return Uri.TryCreate(destination, UriKind.Absolute, out uri) &&
               string.Equals(uri.Scheme, Uri.UriSchemeHttps,
                   StringComparison.OrdinalIgnoreCase) &&
               uri.Port == 443 &&
               string.IsNullOrEmpty(uri.UserInfo);
    }

    public static bool IsAllowedNavigation(string? destination)
    {
        if (!TryGetSecureUri(destination, out var uri) || uri is null)
            return false;

        return string.Equals(uri.Host, "music.amazon.com",
                   StringComparison.OrdinalIgnoreCase) ||
               string.Equals(uri.Host, "www.amazon.com",
                   StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsAllowedPlaybackOrigin(string? destination)
    {
        if (!TryGetSecureUri(destination, out var uri) || uri is null)
            return false;

        return string.Equals(uri.Host, "music.amazon.com",
            StringComparison.OrdinalIgnoreCase);
    }
}
