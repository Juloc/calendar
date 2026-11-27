using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;

namespace Calendar.Fixed;

/// <summary>A failed fetch, reduced to a fixed code. The address and the text of the answer are never kept (the link is a secret of its person).</summary>
public sealed class FeedException(string code) : Exception(code)
{
    public string Code { get; } = code;
}

/// <summary>The HTTP client feeds are fetched with. <see cref="AllowLocal"/> is true only for the stand-in feeds of a Development run (a loopback address, plain http).</summary>
public sealed record FeedHttp(HttpClient Client, bool AllowLocal)
{
    /// <summary>One time limit for a whole fetch: every hop and the body.</summary>
    public static readonly TimeSpan TotalTimeout = TimeSpan.FromSeconds(15);

    /// <summary>The real client: it connects only to public addresses, decided at connect time (so a name that later points somewhere private is refused too), and follows no redirect by itself.</summary>
    /// <param name="isOwn">Says whether an address belongs to this installation itself (set by the administrator): such an address is refused even though it is public, so a link cannot reach the proxy or the app through the outside address.</param>
    public static FeedHttp Create(bool allowLocal, Func<IPAddress, CancellationToken, ValueTask<bool>>? isOwn = null)
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false, UseCookies = false, UseProxy = false, ConnectTimeout = TimeSpan.FromSeconds(5), PooledConnectionLifetime = TimeSpan.FromMinutes(1),
            ConnectCallback = async (ctx, ct) =>
            {
                var addresses = await Dns.GetHostAddressesAsync(ctx.DnsEndPoint.Host, ct);
                var allowed = addresses.Where(a => IpRules.IsPublic(a) || (allowLocal && IPAddress.IsLoopback(a))).ToList();
                if (isOwn is not null) for (var i = allowed.Count - 1; i >= 0; i--) if (!IPAddress.IsLoopback(allowed[i]) && await isOwn(allowed[i], ct)) allowed.RemoveAt(i);
                if (allowed.Count == 0) throw new HttpRequestException("address not allowed");
                var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                try { await socket.ConnectAsync(allowed.ToArray(), ctx.DnsEndPoint.Port, ct); return new NetworkStream(socket, ownsSocket: true); }
                catch { socket.Dispose(); throw; }
            },
        };
        return new(new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(30) }, allowLocal);
    }
}

public static class IpRules
{
    /// <summary>A public unicast address: not this machine, not a private, shared, link-local, multicast or reserved range (IPv4 and IPv6, also IPv4 inside IPv6).</summary>
    public static bool IsPublic(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (IPAddress.IsLoopback(ip) || IPAddress.Any.Equals(ip) || IPAddress.IPv6Any.Equals(ip)) return false;
        var b = ip.GetAddressBytes();
        if (ip.AddressFamily == AddressFamily.InterNetwork)
            return !(b[0] == 0 || b[0] == 10 || b[0] == 127 || (b[0] == 100 && b[1] is >= 64 and <= 127) || (b[0] == 169 && b[1] == 254) || (b[0] == 172 && b[1] is >= 16 and <= 31)
                || (b[0] == 192 && b[1] == 0 && b[2] == 0) || (b[0] == 192 && b[1] == 168) || (b[0] == 198 && b[1] is 18 or 19) || (b[0] == 192 && b[1] == 0 && b[2] == 2)
                || (b[0] == 198 && b[1] == 51 && b[2] == 100) || (b[0] == 203 && b[1] == 0 && b[2] == 113) || (b[0] == 192 && b[1] == 88 && b[2] == 99) || b[0] >= 224);
        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            // only global unicast 2000::/3 counts, minus what is not a real host: documentation (2001:db8::/32, 3fff::/20), Teredo (2001::/32), 6to4 (2002::/16)
            if ((b[0] & 0xe0) != 0x20) return false;
            if (b[0] == 0x20 && b[1] == 0x01 && (b[2] == 0 && b[3] == 0 || b[2] == 0x0d && b[3] == 0xb8)) return false;
            if (b[0] == 0x20 && b[1] == 0x02) return false;
            if (b[0] == 0x3f && b[1] == 0xff && (b[2] & 0xf0) == 0) return false;
            return true;
        }
        return false;
    }
}

public static class FeedUrl
{
    public const int MaxLength = 2000;

    /// <summary>https only (plain http to a loopback address only when local feeds are allowed), no user name in the address, port 443, and an address literal must be public.</summary>
    public static Uri? Check(string? url, bool allowLocal)
    {
        if (url is null || url.Length is 0 or > MaxLength || url.Any(char.IsControl)) return null;
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) || uri.UserInfo.Length > 0 || uri.Host.Length == 0) return null;
        var local = allowLocal && (uri.Host is "localhost" or "127.0.0.1");
        if (local) return uri.Scheme is "http" or "https" ? uri : null;
        if (uri.Scheme != "https" || uri.Port != 443) return null;
        if (IPAddress.TryParse(uri.Host.Trim('[', ']'), out var literal) && !IpRules.IsPublic(literal)) return null;
        if (uri.Host.EndsWith(".local", StringComparison.OrdinalIgnoreCase) || uri.Host.EndsWith(".internal", StringComparison.OrdinalIgnoreCase) || !uri.Host.Contains('.') && !uri.Host.Contains(':')) return null;
        return uri;
    }

    /// <summary>What may be shown of a link: the host only.</summary>
    public static string Host(string url) => Uri.TryCreate(url, UriKind.Absolute, out var u) ? u.Host : "";
}

/// <summary>Fetches a subscription feed within bounds (ARCHITECTURE.md 11, milestone 2): checked address at every hop, at most three redirects, one megabyte, fifteen seconds.</summary>
public sealed class FeedFetcher(FeedHttp feed, TimeSpan? total = null)
{
    public const int MaxBytes = 1 << 20, MaxRedirects = 3;

    public async Task<string> FetchAsync(string url, CancellationToken caller)
    {
        // one limit over every hop and the body: a host that sends a byte now and then cannot keep the worker for ever
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(caller);
        limit.CancelAfter(total ?? FeedHttp.TotalTimeout);
        var ct = limit.Token;
        try { return await FetchAsync(url, ct, caller); }
        catch (OperationCanceledException) when (!caller.IsCancellationRequested) { throw new FeedException("timeout"); }
    }

    private async Task<string> FetchAsync(string url, CancellationToken ct, CancellationToken caller)
    {
        var uri = FeedUrl.Check(url, feed.AllowLocal) ?? throw new FeedException("bad_url");
        for (var hop = 0; ; hop++)
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, uri);
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/calendar"));
            req.Headers.UserAgent.ParseAdd("calendar-app");
            HttpResponseMessage res;
            try { res = await feed.Client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct); }
            catch (Exception e) when (e is HttpRequestException or IOException) { throw new FeedException("unreachable"); }
            using (res)
            {
                if ((int)res.StatusCode is >= 300 and < 400)
                {
                    if (hop >= MaxRedirects) throw new FeedException("too_many_redirects");
                    var target = res.Headers.Location is { } loc ? (loc.IsAbsoluteUri ? loc : new Uri(uri, loc)) : null;
                    uri = FeedUrl.Check(target?.ToString(), feed.AllowLocal) ?? throw new FeedException("bad_redirect");   // every hop is checked like the first address
                    continue;
                }
                if (!res.IsSuccessStatusCode) throw new FeedException("fetch_failed");
                if (res.Content.Headers.ContentLength > MaxBytes) throw new FeedException("too_large");
                await using var body = await res.Content.ReadAsStreamAsync(ct);
                using var buffer = new MemoryStream();
                var chunk = new byte[16 * 1024];
                int n;
                try
                {
                    while ((n = await body.ReadAsync(chunk, ct)) > 0)
                    {
                        if (buffer.Length + n > MaxBytes) throw new FeedException("too_large");
                        buffer.Write(chunk, 0, n);
                    }
                }
                catch (Exception e) when (e is HttpRequestException or IOException) { throw new FeedException("unreachable"); }
                var text = Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
                if (!text.Contains("BEGIN:VCALENDAR", StringComparison.OrdinalIgnoreCase)) throw new FeedException("not_calendar");
                return text;
            }
        }
    }
}
