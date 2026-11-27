using System.Net;
using System.Text.Json;
using Base.Web.Settings;

namespace Calendar.Fixed;

/// <summary>
/// The addresses and names that belong to this installation itself (its public address, its proxy), set by the administrator. A link may not lead there even though
/// the address is public (a router that answers its own public address from inside would otherwise give a link a way to the proxy or the app). Read at connect time.
/// </summary>
public sealed class OwnAddresses(SettingsStore settings, TimeProvider clock)
{
    public const string Key = "fixed.ownAddresses";
    private (DateTimeOffset At, List<IPNetwork> Nets, List<string> Names)? _cache;
    private readonly Dictionary<string, (DateTimeOffset At, IPAddress[] Ips)> _names = new();

    public static bool ItemOk(string item) => IPNetwork.TryParse(item, out _) || IPAddress.TryParse(item, out _) || System.Text.RegularExpressions.Regex.IsMatch(item, @"^[A-Za-z0-9]([A-Za-z0-9-]{0,61}[A-Za-z0-9])?(\.[A-Za-z0-9]([A-Za-z0-9-]{0,61}[A-Za-z0-9])?)+$", System.Text.RegularExpressions.RegexOptions.None, TimeSpan.FromMilliseconds(50));

    public async ValueTask<bool> IsOwnAsync(IPAddress ip, CancellationToken ct)
    {
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        var (_, nets, names) = await LoadAsync(ct);
        if (nets.Any(n => n.Contains(ip))) return true;
        foreach (var name in names)
        {
            IPAddress[] ips;
            lock (_names) { if (_names.TryGetValue(name, out var c) && clock.GetUtcNow() - c.At < TimeSpan.FromMinutes(1)) { ips = c.Ips; goto check; } }
            try { ips = await Dns.GetHostAddressesAsync(name, ct); } catch (System.Net.Sockets.SocketException) { ips = []; }
            lock (_names) _names[name] = (clock.GetUtcNow(), ips);
        check:
            if (ips.Any(a => (a.IsIPv4MappedToIPv6 ? a.MapToIPv4() : a).Equals(ip))) return true;
        }
        return false;
    }

    private async Task<(DateTimeOffset At, List<IPNetwork> Nets, List<string> Names)> LoadAsync(CancellationToken ct)
    {
        if (_cache is { } c && clock.GetUtcNow() - c.At < TimeSpan.FromMinutes(1)) return c;
        var nets = new List<IPNetwork>(); var names = new List<string>();
        var all = await settings.GetInstanceAsync(ct);
        if (all.TryGetValue(Key, out var json))
            foreach (var item in JsonDocument.Parse(json).RootElement.EnumerateArray().Select(e => e.GetString() ?? "").Where(x => x.Length > 0))
            {
                if (IPNetwork.TryParse(item, out var net)) nets.Add(net);
                else if (IPAddress.TryParse(item, out var one)) nets.Add(new IPNetwork(one, one.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork ? 32 : 128));
                else names.Add(item);
            }
        return (_cache = (clock.GetUtcNow(), nets, names)).Value;
    }
}
