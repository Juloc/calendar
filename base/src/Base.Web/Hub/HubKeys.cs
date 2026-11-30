using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Base.Accounts;
using Base.Web.Settings;

namespace Base.Web;

/// <summary>
/// Where this app reaches the hub and the app key it sends there (contract stage 2). <see cref="Url"/> is the hub's public address: the one people know,
/// the browser uses and every origin check compares with. <see cref="InnerUrl"/> is optional: the address under which this app's server reaches the same hub
/// inside its own network (a service name of the stack); server calls (the AI now, later the token and notify) go there when it is set. The key is only ever used, never shown.
/// </summary>
public sealed record HubConnection(string? Url, string? Key, string? InnerUrl = null)
{
    /// <summary>Address and key are both there: the AI can be asked.</summary>
    public bool Complete => Url is not null && Key is not null;

    /// <summary>Where the server sends its calls: the inner address when it is set, else the public one. Never for the browser or an origin check.</summary>
    public string? CallUrl => InnerUrl ?? Url;

    /// <summary>The host of the address, for a line that says where the AI is (never the key).</summary>
    public string? Host => Url is not null && Uri.TryCreate(Url, UriKind.Absolute, out var u) ? u.Host : null;
}

/// <summary>
/// The key store of the base (AI-01, contract stage 2 "by hand"): the address of the hub's API and the hub app key the hub made for this app (today it opens only
/// the AI; later the same key carries more scopes such as notify and bindings, so nothing here is named after the AI),
/// kept in <c>instance_settings</c> under keys that no generic rule knows, so the plain settings API can neither read nor write them (OPS-03). The key is encrypted
/// with the key that is not in the database (<see cref="SecretBox"/>), never sent to a browser, never logged and never read from the environment.
/// Calendar's own client kept the key as <c>ai.hub_url</c> and <c>ai.hub_key</c> with the same owner id: the base's migration <c>web/004</c> renames those rows,
/// so an app that had that client keeps its key when it switches to this one.
/// </summary>
public sealed class HubKeyStore(SettingsStore store, SecretBox box)
{
    public const string UrlKey = "hub.api_url", InnerUrlKey = "hub.inner_url", KeyKey = "hub.app_key";

    // the key is bound to this fixed owner id, so it cannot be moved to another row of the table
    private static readonly Guid KeyOwner = new("3f6c2c4a-5f0e-4f4b-9d5e-0b0a4f1c7a12");

    private static string? Text(IReadOnlyDictionary<string, string> all, string key) =>
        all.TryGetValue(key, out var json) && JsonDocument.Parse(json).RootElement is { ValueKind: JsonValueKind.String } e ? e.GetString() : null;

    public async Task<HubConnection> GetAsync(CancellationToken ct = default)
    {
        var all = await store.GetInstanceAsync(ct);
        string? key = null;
        if (Text(all, KeyKey) is { Length: > 0 } sealedKey)
        {
            try { key = box.Decrypt(Convert.FromBase64String(sealedKey), KeyOwner); }
            catch (FormatException) { /* damaged: as if not set */ }
        }
        return new HubConnection(Text(all, UrlKey), key, Text(all, InnerUrlKey));
    }

    /// <summary>
    /// Saves the public address, the optional inner address (null: none) and, when given, a new key. The addresses and the key are separate steps on purpose:
    /// the addresses come first (typed by hand), the key after them (pasted by hand today; later handed over by the hub when the administrator links the app by
    /// signing in there). A key belongs to the hub that made it: when either address changes and no new key comes with it, the stored key is forgotten, so it
    /// never travels to an address it was not given for.
    /// </summary>
    public async Task SaveAsync(string url, string? innerUrl, string? newKey, CancellationToken ct = default)
    {
        var current = await GetAsync(ct);
        await store.SetInstanceAsync(UrlKey, JsonSerializer.Serialize(url), ct);
        if (innerUrl is null) await store.DeleteInstanceAsync(InnerUrlKey, ct); else await store.SetInstanceAsync(InnerUrlKey, JsonSerializer.Serialize(innerUrl), ct);
        if (newKey is not null) await SaveKeyAsync(newKey, ct);
        else if (current.Url != url || current.InnerUrl != innerUrl) await store.DeleteInstanceAsync(KeyKey, ct);
    }

    /// <summary>Stores a new key for the address that is set (a key without an address is no connection).</summary>
    public Task SaveKeyAsync(string key, CancellationToken ct = default) =>
        store.SetInstanceAsync(KeyKey, JsonSerializer.Serialize(Convert.ToBase64String(box.Encrypt(key, KeyOwner))), ct);

    public async Task ClearAsync(CancellationToken ct = default)
    {
        await store.DeleteInstanceAsync(UrlKey, ct);
        await store.DeleteInstanceAsync(InnerUrlKey, ct);
        await store.DeleteInstanceAsync(KeyKey, ct);
    }

    /// <summary>The address as typed, without a trailing <c>/api/ai/v1</c> (the form the hub shows for its AI gateway), checked like the sign-in's (https, http only for this machine).</summary>
    public static string? NormalizeUrl(string? input)
    {
        var text = (input ?? "").Trim().TrimEnd('/');
        if (text.EndsWith("/api/ai/v1", StringComparison.OrdinalIgnoreCase)) text = text[..^"/api/ai/v1".Length];
        return HubUrl.Normalize(text);
    }

    /// <summary>
    /// The inner address: https to any host, or plain http inside the own network only, that is to this machine, to an address of a private network
    /// (10/8, 172.16/12, 192.168/16, fc00::/7) or to a name without a dot (a service of the stack, such as the hub's container). Without path, query or user.
    /// </summary>
    public static string? NormalizeInnerUrl(string? input)
    {
        var text = (input ?? "").Trim().TrimEnd('/');
        if (text.EndsWith("/api/ai/v1", StringComparison.OrdinalIgnoreCase)) text = text[..^"/api/ai/v1".Length];
        if (text.Length is 0 or > 200 || !Uri.TryCreate(text, UriKind.Absolute, out var uri)) return null;
        if (uri.UserInfo.Length > 0 || uri.Query.Length > 0 || uri.Fragment.Length > 0 || uri.AbsolutePath != "/" || uri.Host.Length == 0) return null;
        if (uri.Scheme == "https") return uri.GetLeftPart(UriPartial.Authority);
        if (uri.Scheme != "http") return null;
        var host = uri.Host.Trim('[', ']');
        var inside = HubUrl.IsLocal(uri.Host) || (IPAddress.TryParse(host, out var ip) ? Private(ip) : !host.Contains('.'));
        return inside ? uri.GetLeftPart(UriPartial.Authority) : null;
    }

    private static bool Private(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (IPAddress.IsLoopback(ip)) return true;
        var b = ip.GetAddressBytes();
        return ip.AddressFamily == AddressFamily.InterNetwork
            ? b[0] == 10 || (b[0] == 172 && b[1] is >= 16 and <= 31) || (b[0] == 192 && b[1] == 168)
            : (b[0] & 0xfe) == 0xfc;
    }

    /// <summary>A key as the hub gives it: 8 to 300 characters, no space or control character.</summary>
    public static bool KeyOk(string key) => key.Length is >= 8 and <= 300 && !key.Any(c => char.IsControl(c) || char.IsWhiteSpace(c));
}
