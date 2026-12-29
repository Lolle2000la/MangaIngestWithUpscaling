namespace MangaIngestWithUpscaling.Services.Auth;

/// <summary>
/// Strict validator for post-auth redirect URLs to prevent open redirects.
/// </summary>
public static class ReturnUrlValidator
{
    public static bool IsSafeLocalReturnUrl(string? url)
    {
        if (string.IsNullOrEmpty(url) || url[0] != '/')
        {
            return false;
        }

        if (url.Length > 1 && (url[1] == '/' || url[1] == '\\'))
        {
            return false;
        }

        foreach (char c in url)
        {
            if (c < 0x20 || c == 0x7F)
            {
                return false;
            }
        }

        return true;
    }

    public static string NormalizeOrDefault(string? url, string fallback = "/") =>
        IsSafeLocalReturnUrl(url) ? url! : fallback;
}
