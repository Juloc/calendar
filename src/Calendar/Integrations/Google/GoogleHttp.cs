namespace Calendar.Google;

/// <summary>The HTTP client the Google Calendar calls go through (a test replaces it by one that reaches the in-memory stand-in). No redirect is followed, a time limit. The token calls are the base's own client (<c>OutsideHttp</c>).</summary>
public sealed record GoogleHttp(HttpClient Client)
{
    public static GoogleHttp Create() => new(new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(20) });
}
