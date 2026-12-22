using Microsoft.AspNetCore.Http;

namespace Calendar.Pages;

/// <summary>
/// Whether the request comes from a phone, for the short date in the calendar's bar. Base has no text that changes with the width, so the server asks the browser: the client hint <c>Sec-CH-UA-Mobile</c> (Chromium sends it on every
/// request), else "Mobi" in the User-Agent (Safari and Firefox).
/// </summary>
internal static class Phone
{
    public static bool Is(IHeaderDictionary headers) =>
        headers["Sec-CH-UA-Mobile"].ToString() is { Length: > 0 } hint ? hint == "?1" : headers.UserAgent.ToString().Contains("Mobi", StringComparison.Ordinal);
}
