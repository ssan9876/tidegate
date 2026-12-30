using System.Net;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading.RateLimiting;
using Tidegate.Contracts;
using Tidegate.Core;
using Tidegate.Server;

var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = args, ContentRootPath = AppContext.BaseDirectory });
builder.Host.UseWindowsService(o => o.ServiceName = "Tidegate").UseSystemd();
if (OperatingSystem.IsWindows()) builder.Services.Configure<Microsoft.Extensions.Logging.EventLog.EventLogSettings>(o => { if (OperatingSystem.IsWindows()) o.SourceName = "Tidegate"; });

var config = builder.Configuration.GetSection("Tidegate");
var dataDir = config["DataDir"] ?? (OperatingSystem.IsWindows()
    ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Tidegate") : "/var/lib/tidegate");
CreatePrivateDirectory(dataDir);
// Local settings live with the data, so an upgrade of the program files keeps them.
builder.Configuration.AddJsonFile(Path.Combine(Path.GetFullPath(dataDir), "settings.json"), optional: true);
// Windows installs are managed with the desktop app, Linux installs in the browser. Either can be overridden.
var webConsole = config.GetValue("WebConsole", !OperatingSystem.IsWindows());

var store = new Store(Path.Combine(dataDir, "tidegate.db"));
if (!Guid.TryParse(store.GetMeta("server.id"), out var serverId)) store.SetMeta("server.id", (serverId = Guid.NewGuid()).ToString());
var upstreamUri = new Uri(config["Upstream"] ?? "https://sws.update.microsoft.com/");

builder.Services.AddSingleton(store).AddSingleton(s => new Sessions(store, dataDir));
builder.Services.AddSingleton<IUpstream>(_ => new UpstreamClient(new HttpClient(new SocketsHttpHandler
{ AutomaticDecompression = DecompressionMethods.All, PooledConnectionLifetime = TimeSpan.FromMinutes(10) }) { Timeout = TimeSpan.FromMinutes(5) }, upstreamUri, serverId));
builder.Services.AddSingleton<SyncEngine>().AddSingleton<Scheduler>().AddHostedService(s => s.GetRequiredService<Scheduler>());
builder.Services.AddSingleton(s => new ClientProtocol(store, () => s.GetRequiredService<SyncEngine>().Status.Running));
var clientPort = ClientEndpoint.Configure(builder);
builder.Services.AddRateLimiter(o =>
{
    o.RejectionStatusCode = 429;
    o.AddPolicy("password", c => RateLimitPartition.GetFixedWindowLimiter(c.Connection.RemoteIpAddress?.ToString() ?? "",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 10, Window = TimeSpan.FromMinutes(1) }));
});
builder.WebHost.ConfigureKestrel(k => { k.AddServerHeader = false; k.Limits.MaxRequestBodySize = 2 * 1024 * 1024; });

var app = builder.Build();
app.Services.GetRequiredService<Sessions>().EnsurePassword(app.Logger);

app.UseClientEndpoint(clientPort);
app.Use(async (c, next) =>
{
    var h = c.Response.Headers;
    h.ContentSecurityPolicy = "default-src 'none'; script-src 'self'; style-src 'self'; img-src 'self'; connect-src 'self'; form-action 'self'; base-uri 'none'; frame-ancestors 'none'";
    h.XContentTypeOptions = "nosniff";
    h["Referrer-Policy"] = "no-referrer";
    h.CacheControl = "no-store";
    try { await next(); }
    catch (Exception e) when (e is ArgumentException or BadHttpRequestException && !c.Response.HasStarted)
    { c.Response.StatusCode = 400; await c.Response.WriteAsJsonAsync(new ApiError(e is ArgumentException ? e.Message : "The request could not be read.")); }
});
app.UseRateLimiter();
if (webConsole) { app.UseDefaultFiles(); app.UseStaticFiles(); }
else app.MapGet("/", () => "Tidegate is running. Manage it with the Tidegate desktop app. To use a browser instead, set Tidegate:WebConsole to true.");

const string CookieName = "tidegate";
static string? Token(HttpContext c) => c.Request.Headers.Authorization.ToString() is { } a && a.StartsWith("Bearer ", StringComparison.Ordinal) ? a[7..] : c.Request.Cookies[CookieName];

app.MapPost("/api/login", (LoginRequest r, HttpContext c, Sessions s) =>
{
    if (s.SignIn(r.Password ?? "") is not { } token) return Results.Json(new ApiError("Wrong password."), statusCode: 401);
    c.Response.Cookies.Append(CookieName, token, new CookieOptions { HttpOnly = true, SameSite = SameSiteMode.Strict, Secure = c.Request.IsHttps, Path = "/" });
    return Results.Ok(new LoginResponse(token, s.MustChange));
}).RequireRateLimiting("password");

var api = app.MapGroup("/api").AddEndpointFilter(async (ctx, next) =>
{
    var c = ctx.HttpContext;
    if (!c.RequestServices.GetRequiredService<Sessions>().Check(Token(c))) return Results.Json(new ApiError("Sign in first."), statusCode: 401);
    // A cross-site form cannot add this header, so a stray page cannot act for a signed-in administrator.
    if (!HttpMethods.IsGet(c.Request.Method) && !c.Request.Headers.ContainsKey("X-Tidegate")) return Results.Json(new ApiError("Missing X-Tidegate header."), statusCode: 400);
    return await next(ctx);
});

api.MapPost("/logout", (HttpContext c, Sessions s) => { s.SignOut(Token(c)); c.Response.Cookies.Delete(CookieName); return Results.NoContent(); });
api.MapPost("/password", (PasswordChange p, HttpContext c, Sessions s) =>
    s.Change(p.Current ?? "", p.New ?? "", Token(c)) is { } error ? Results.BadRequest(new ApiError(error)) : Results.NoContent()).RequireRateLimiting("password");
api.MapGet("/overview", (Store db, SyncEngine e, Sessions s) => db.GetOverview(e.Status, s.MustChange));
api.MapGet("/updates", (Store db, string? q, string? classification, string? product, string? state, bool? current, int? page) =>
    db.Search(q, classification, product, state, current ?? false, page ?? 1));
api.MapGet("/updates/{id}", (Store db, string id) => db.GetUpdate(id) is { } u ? Results.Ok(u) : Results.NotFound(new ApiError("No such update.")));
api.MapPost("/decisions", (Store db, DecisionRequest d) => d.Ids is null or { Count: 0 or > 1000 }
    ? Results.BadRequest(new ApiError("Choose 1 to 1000 updates.")) : Results.Ok(new Changed(db.Decide(d))));
api.MapGet("/categories", (Store db) => db.Categories());
api.MapPut("/scope", (Store db, ScopeRequest r) => new Changed(db.SetScope(r.Ids ?? [])));
api.MapGet("/groups", (Store db) => db.Groups());
api.MapPost("/groups", (Store db, NewGroup g) => { db.AddGroup(g.Name ?? ""); return Results.NoContent(); });
api.MapDelete("/groups/{id:long}", (Store db, long id) => db.DeleteGroup(id) ? Results.NoContent() : Results.BadRequest(new ApiError("That group cannot be deleted.")));
api.MapGet("/computers", (Store db) => db.Computers());
api.MapPost("/computers/move", (Store db, MoveRequest m) => m.Ids is null or { Count: 0 or > 1000 }
    ? Results.BadRequest(new ApiError("Choose 1 to 1000 computers.")) : Results.Ok(new Changed(db.MoveComputers(m))));
api.MapDelete("/computers/{id}", (Store db, string id) => db.RemoveComputer(id) ? Results.NoContent() : Results.NotFound(new ApiError("No such computer.")));
api.MapGet("/sync", (Store db, SyncEngine e, Scheduler s) => new SyncView(e.Status, db.History(30), s.Hour));
api.MapPost("/sync", (SyncEngine e, IHostApplicationLifetime life) => e.Start(life.ApplicationStopping) ? Results.Accepted() : Results.Conflict(new ApiError("A sync is already running.")));
api.MapDelete("/sync", (SyncEngine e) => { e.Cancel(); return Results.NoContent(); });
api.MapPut("/schedule", (Scheduler s, ScheduleRequest r) =>
{
    if (r.DailyHourUtc is < 0 or > 23) return Results.BadRequest(new ApiError("The hour must be 0 to 23."));
    s.Hour = r.DailyHourUtc;
    return Results.NoContent();
});

app.Lifetime.ApplicationStarted.Register(() =>
{
    foreach (var url in app.Urls)
    {
        app.Logger.LogInformation("Listening on {Url}; web console {State}; data in {Dir}", url, webConsole ? "on" : "off", dataDir);
        if (url.StartsWith("http://") && ClientEndpoint.Parse(url) is var u && !u.IsLoopback && u.Port != clientPort)
            app.Logger.LogWarning("{Url} is reachable from the network without encryption, so the password can be read in transit. Use HTTPS.", url);
    }
});
app.Run();

static void CreatePrivateDirectory(string path)
{
    if (Directory.Exists(path)) return;
    if (OperatingSystem.IsWindows()) CreatePrivateWindows(path);
    else Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
}

[SupportedOSPlatform("windows")]
static void CreatePrivateWindows(string path)
{
    var acl = new DirectorySecurity();
    acl.SetAccessRuleProtection(true, false);
    foreach (var who in new[] { WindowsIdentity.GetCurrent().User!, new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null) })
        acl.AddAccessRule(new FileSystemAccessRule(who, FileSystemRights.FullControl, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
    acl.CreateDirectory(path);
}

public partial class Program;
