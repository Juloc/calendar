using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Base.Accounts;
using Base.Core;
using Base.Data;
using Base.Service;
using Calendar.Google;
using Calendar.Sync;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Calendar.Tests;

/// <summary>An own schema per test in the test database (BASE_TEST_DB; scripts/test.sh of the base starts a throwaway PostgreSQL). Without it the database tests are skipped.</summary>
internal sealed class TestDb : IAsyncDisposable
{
    public static string? Admin => Environment.GetEnvironmentVariable("BASE_TEST_DB");
    private readonly string _schema = "t_" + Guid.NewGuid().ToString("N");
    public string ConnectionString { get; private set; } = "";
    public NpgsqlDataSource Data { get; private set; } = null!;

    public static async Task<TestDb> CreateAsync()
    {
        Assert.SkipWhen(Admin is null, "BASE_TEST_DB is not set");
        var t = new TestDb();
        await using (var admin = NpgsqlDataSource.Create(Admin!)) await admin.ExecAsync($"create schema {t._schema}", CancellationToken.None);
        t.ConnectionString = new NpgsqlConnectionStringBuilder(Admin!) { SearchPath = t._schema, MaxPoolSize = 20, ConnectionIdleLifetime = 15 }.ConnectionString;
        t.Data = NpgsqlDataSource.Create(t.ConnectionString);
        return t;
    }

    public async ValueTask DisposeAsync()
    {
        await Data.DisposeAsync();
        await using var admin = NpgsqlDataSource.Create(Admin!);
        await admin.ExecAsync($"drop schema {_schema} cascade", CancellationToken.None);
    }
}

/// <summary>Keeps every log line of the app in a list.</summary>
internal sealed class CaptureLog(List<string> lines) : ILoggerProvider
{
    public ILogger CreateLogger(string category) => new Line(lines, category);
    public void Dispose() { }
    private sealed class Line(List<string> lines, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => true;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? e, Func<TState, Exception?, string> format)
        {
            lock (lines) lines.Add(category + ": " + format(state, e) + (e is null ? "" : " " + e));
        }
    }
}

/// <summary>The app as a real server in memory, with the stand-in for Google switched on and reached in memory (no network).</summary>
internal sealed class TestApp(TestDb db) : WebApplicationFactory<Program>
{
    // the stand-in switches on from the environment only (and only in Development, which is what the test host is)
    static TestApp() => Environment.SetEnvironmentVariable("CALENDAR_GOOGLE_STANDIN", "1");

    public const string SetupCode = "TEST-CODE-0000", Password = "correct horse battery";
    public static readonly string Key = Convert.ToBase64String(Enumerable.Repeat((byte)7, 32).ToArray());
    public const string Origin = "http://localhost";

    /// <summary>The service of that class, as the app has registered it.</summary>
    public T Svc<T>() where T : class, IService => Services.GetServices<IService>().OfType<T>().Single();

    public GoogleStandIn Google => Services.GetRequiredService<GoogleStandIn>();
    public FakeGateway Gateway { get; } = new();
    public List<string> Log { get; } = [];                                                                  // every log line of the app (to search it for a text that must not be there)
    public GoogleSyncWorker Worker => Services.GetRequiredService<GoogleSyncWorker>();
    public NpgsqlDataSource Db => db.Data;

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseSetting("BASE_DB", db.ConnectionString);
        builder.UseSetting("BASE_SETUP_CODE", SetupCode);
        builder.UseSetting("BASE_SECRET_KEY", Key);
        builder.ConfigureLogging(l => l.AddProvider(new CaptureLog(Log)));
        builder.ConfigureServices(s =>
        {
            // the app talks to the stand-in through memory, not through a socket; the background worker is stopped (the tests drive it by hand)
            s.AddSingleton(new GoogleHttp(new HttpClient(new MemoryHandler(this))));
            s.RemoveAll<Microsoft.Extensions.Hosting.IHostedService>();
            s.AddSingleton<Microsoft.Extensions.Hosting.IHostedService>(sp => new Idle());
            s.AddTransient<IStartupFilter, Remote>();
            s.AddSingleton(new Calendar.Fixed.FeedHttp(new HttpClient(new MemoryHandler(this)), AllowLocal: true));      // the stand-in feeds, through memory
        });
    }

    /// <summary>The address of the caller: loopback, or what a test says in X-Test-Remote (to be a stranger from the Internet).</summary>
    private sealed class Remote : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((ctx, n) => { ctx.Connection.RemoteIpAddress = ctx.Request.Headers.TryGetValue("X-Test-Remote", out var v) ? System.Net.IPAddress.Parse(v.ToString()) : System.Net.IPAddress.Loopback; return n(ctx); });
            next(app);
        };
    }

    private sealed class Idle : Microsoft.Extensions.Hosting.IHostedService
    {
        public Task StartAsync(CancellationToken ct) => Task.CompletedTask;
        public Task StopAsync(CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class MemoryHandler(TestApp app) : HttpMessageHandler
    {
        private HttpMessageInvoker? _inner;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            (_inner ??= new HttpMessageInvoker(app.Server.CreateHandler())).SendAsync(request, ct);
    }

    protected override void Dispose(bool disposing) { base.Dispose(disposing); if (disposing) Gateway.DisposeAsync().AsTask().GetAwaiter().GetResult(); }

    /// <summary>Connects the app to the fake hub and switches the AI on for the given people (what an administrator and the people do on the settings pages: the stores of the base, as 1.x has no endpoints for it).</summary>
    public static async Task ConnectHubAsync(TestApp app, Person admin, params Person[] people)
    {
        await app.Services.GetRequiredService<Base.Web.HubKeyStore>().SaveAsync(app.Gateway.Url, null, FakeGateway.AppKey);
        var settings = app.Services.GetRequiredService<Base.Web.Settings.SettingsStore>();
        foreach (var p in people) await settings.SetAsync(p.Id, Base.Web.HubAi.EnabledKey, "true");
    }

    public HttpClient Http() => CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false, AllowAutoRedirect = false, BaseAddress = new Uri(Origin) });
}

/// <summary>A person with a session, and the calls the page makes.</summary>
internal sealed class Person(TestApp app, string name, Guid id, string cookie)
{
    public string Name { get; } = name;
    public Guid Id { get; } = id;
    public string Cookie { get; } = cookie;
    public string Email => Name + "@example.com";
    public HttpClient Http { get; } = app.Http();

    public async Task<(HttpStatusCode Status, JsonElement Body)> SendAsync(HttpMethod method, string url, object? body = null, string? extraCookie = null)
    {
        var req = new HttpRequestMessage(method, url);
        if (body is not null) req.Content = JsonContent.Create(body);
        if (method != HttpMethod.Get) { req.Headers.Add("X-Base", "1"); req.Headers.Add("Origin", TestApp.Origin); }
        req.Headers.Add("Cookie", Cookie + (extraCookie is null ? "" : "; " + extraCookie));
        var res = await Http.SendAsync(req);
        var text = await res.Content.ReadAsStringAsync();
        return (res.StatusCode, string.IsNullOrEmpty(text) ? default : JsonDocument.Parse(text).RootElement.Clone());
    }

    /// <summary>Calls a service as this person, the way a page does: through the request scope, which checks the permission, the input and the owner's session before the service runs.</summary>
    public async Task<Result<TOut>> Run<TIn, TOut>(Service<TIn, TOut> service, TIn input)
    {
        await using var scope = app.Services.CreateAsyncScope();
        var rs = scope.ServiceProvider.GetRequiredService<RequestScope>();
        rs.Enter();
        await rs.ResolveCallerAsync(Cookie[(Cookie.IndexOf('=') + 1)..], default);
        return await rs.Run(service, input, default);
    }

    public Task<(HttpStatusCode Status, JsonElement Body)> Get(string url) => SendAsync(HttpMethod.Get, url);
    public Task<(HttpStatusCode Status, JsonElement Body)> Post(string url, object? body = null) => SendAsync(HttpMethod.Post, url, body ?? new { });
    public Task<(HttpStatusCode Status, JsonElement Body)> Put(string url, object body) => SendAsync(HttpMethod.Put, url, body);
    public Task<(HttpStatusCode Status, JsonElement Body)> Delete(string url) => SendAsync(HttpMethod.Delete, url);

    /// <summary>
    /// Runs the whole sign-in at the stand-in like a browser: connect, consent page, the return to the app (no session cookie: a cross-site navigation), and the
    /// finishing POST of the page under the session. Returns "ok" or the error code.
    /// </summary>
    public async Task<string> ConnectAsync(string[]? scopes = null, string? email = null)
    {
        var started = await Post("/api/google/connect");
        Assert.Equal(HttpStatusCode.OK, started.Status);
        var q = System.Web.HttpUtility.ParseQueryString(new Uri(TestApp.Origin + started.Body.GetProperty("url").GetString()!).Query);
        var back = await ConsentAsync(q, scopes, email);
        var location = (await ReturnAsync(back, "calendar-flow=" + q["state"])).Headers.Location!.ToString();
        if (!location.Contains("google=pending")) return System.Web.HttpUtility.ParseQueryString(location[(location.IndexOf('?') + 1)..location.IndexOf('#')])["code"] ?? "denied";
        var done = await Post("/api/google/finish", new { state = q["state"] });
        return done.Status == HttpStatusCode.NoContent ? "ok" : done.Body.GetProperty("error").GetString()!;
    }

    /// <summary>The second consent (the permission to read Google Tasks, once): returns "ok" or the error code.</summary>
    public async Task<string> ConnectTasksAsync(string? email = null, string[]? scopes = null)
    {
        var started = await Post("/api/tasks/import/start");
        if (started.Status != HttpStatusCode.OK) return started.Body.GetProperty("error").GetString()!;
        var q = System.Web.HttpUtility.ParseQueryString(new Uri(TestApp.Origin + started.Body.GetProperty("url").GetString()!).Query);
        Assert.Equal(GoogleScopes.TasksRead, q["scope"]);
        Assert.Equal("true", q["include_granted_scopes"]);
        Assert.Equal(Email, q["login_hint"]);                                              // the consent opens for the connected account
        var back = await ConsentAsync(q, scopes, email);
        var location = (await ReturnAsync(back, "calendar-flow=" + q["state"])).Headers.Location!.ToString();
        if (!location.Contains("google=pending")) return "denied";
        var done = await Post("/api/google/finish", new { state = q["state"] });
        return done.Status == HttpStatusCode.NoContent ? "ok" : done.Body.GetProperty("error").GetString()!;
    }

    /// <summary>The consent page of the stand-in: returns the address of the app with code and state.</summary>
    public async Task<string> ConsentAsync(System.Collections.Specialized.NameValueCollection q, string[]? scopes = null, string? email = null)
    {
        var form = new List<KeyValuePair<string, string>> { new("client_id", q["client_id"]!), new("redirect_uri", q["redirect_uri"]!), new("state", q["state"]!), new("code_challenge", q["code_challenge"] ?? ""), new("include_granted_scopes", q["include_granted_scopes"] ?? ""), new("email", email ?? Email) };
        foreach (var s in scopes ?? q["scope"]!.Split(' ')) form.Add(new("scope", s));
        var approve = await Http.PostAsync("/standin/google/auth/approve", new FormUrlEncodedContent(form));
        Assert.Equal(HttpStatusCode.Redirect, approve.StatusCode);
        return approve.Headers.Location!.ToString().Replace(TestApp.Origin, "");
    }

    public Task<HttpResponseMessage> ReturnAsync(string back, string? cookie)
    {
        var req = new HttpRequestMessage(HttpMethod.Get, back);
        if (cookie is not null) req.Headers.Add("Cookie", cookie);                       // never the session cookie
        return Http.SendAsync(req);
    }
}

internal static class TestPeople
{
    /// <summary>The first person (administrator) through the real setup, the others as rows with a session (the account flow itself is the base's to test).</summary>
    public static async Task<Person> AdminAsync(TestApp app, string name = "anna")
    {
        var http = app.Http();
        var begin = await Req(http, "/api/setup/begin", new { code = TestApp.SetupCode, user = name, password = TestApp.Password });
        var secret = JsonDocument.Parse(await begin.Content.ReadAsStringAsync()).RootElement.GetProperty("secret").GetString()!;
        var totp = Totp.Hotp(Base32.Decode(secret), DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 30);
        var finish = await Req(http, "/api/setup/finish", new { code = TestApp.SetupCode, user = name, totp });
        Assert.Equal(HttpStatusCode.OK, finish.StatusCode);
        var cookie = finish.Headers.GetValues("Set-Cookie").First().Split(';')[0];
        var id = await app.Db.ScalarAsync<Guid>("select id from users where lower(name) = $1", CancellationToken.None, name);
        return new Person(app, name, id, cookie);
    }

    /// <summary>A person with a session and a role, made through the stores of the base (no password matches: nobody can sign in with it).</summary>
    public static async Task<Person> PersonAsync(TestApp app, string name, string role)
    {
        var user = await app.Services.GetRequiredService<UserStore>().CreateAsync(name, "!no-password-matches-this", "made-up-secret", confirmed: true, [], [role], replacePending: false);
        var token = await app.Services.GetRequiredService<SessionStore>().CreateAsync(user.Id, "192.0.2.7", "test agent");
        return new Person(app, name, user.Id, Cookies.SessionName(new AppId("calendar"), false) + "=" + token);
    }

    public static async Task<Person> MemberAsync(TestApp app, string cookieName, string name)
    {
        var id = Guid.NewGuid();
        await app.Db.ExecAsync("insert into users (id, name, password_hash, totp_secret, totp_confirmed, roles) values ($1, $2, 'x', 'x', true, '{member}')", CancellationToken.None, id, name);
        var token = await app.Services.GetRequiredService<SessionStore>().CreateAsync(id, "127.0.0.1", "test");
        return new Person(app, name, id, cookieName + "=" + token);
    }

    private static Task<HttpResponseMessage> Req(HttpClient http, string url, object body)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, url) { Content = JsonContent.Create(body) };
        req.Headers.Add("X-Base", "1"); req.Headers.Add("Origin", TestApp.Origin);
        return http.SendAsync(req);
    }
}

/// <summary>
/// The hub's AI gateway as a small server on loopback (the base's client talks to a real address, so a handler in memory does not reach it): it records what it is sent
/// and answers what a test says. <see cref="Url"/> is what the test types into the Connections card.
/// </summary>
internal sealed class FakeGateway : IAsyncDisposable
{
    public const string AppKey = "secret-key-example";
    public List<string> Received { get; } = [];
    public List<string> Addresses { get; } = [];
    public string? LastAuthorization { get; private set; }
    public string? Answer { get; set; }
    public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;
    public string? ErrorBody { get; set; }                  // the body of a failed answer (the hub's {"error":{...}})
    public bool Network { get; set; }                       // the connection fails
    public TimeSpan Delay { get; set; }
    public string Url { get; }

    private readonly WebApplication _app;

    public FakeGateway()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        _app = builder.Build();
        _app.MapPost("/api/ai/v1/chat", async (HttpContext ctx) =>
        {
            using var reader = new StreamReader(ctx.Request.Body);
            var body = await reader.ReadToEndAsync();
            lock (Received) { Addresses.Add(ctx.Request.Path.ToString()); LastAuthorization = ctx.Request.Headers.Authorization.ToString(); Received.Add(body); }
            if (Network) { ctx.Abort(); return Results.Empty; }
            if (Delay > TimeSpan.Zero) await Task.Delay(Delay, ctx.RequestAborted);
            if (Status != HttpStatusCode.OK) return Results.Text(ErrorBody ?? "", "application/json", statusCode: (int)Status);
            return Results.Json(new { id = "req_1", model = "fake/echo", text = Answer ?? "[]", usage = new { inputTokens = 1, outputTokens = 1 } });
        });
        _app.StartAsync().GetAwaiter().GetResult();
        Url = _app.Services.GetRequiredService<Microsoft.AspNetCore.Hosting.Server.IServer>().Features.Get<Microsoft.AspNetCore.Hosting.Server.Features.IServerAddressesFeature>()!.Addresses.First().TrimEnd('/');
    }

    public async ValueTask DisposeAsync() { await _app.StopAsync(); await _app.DisposeAsync(); }
}
