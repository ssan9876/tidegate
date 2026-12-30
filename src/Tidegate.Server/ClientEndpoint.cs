using System.Diagnostics;
using Tidegate.Core;

namespace Tidegate.Server;

/// <summary>Serves update clients on a port of their own, so that the console and its API are never reachable there, and the reverse.</summary>
public static class ClientEndpoint
{
    public static Uri Parse(string url) => new(url.Replace("://*", "://0.0.0.0").Replace("://+", "://0.0.0.0"));

    /// <summary>Reads Tidegate:ClientUrl. Returns the port, or 0 when client support is off.</summary>
    public static int Configure(WebApplicationBuilder builder)
    {
        var config = builder.Configuration;
        if (config["Tidegate:ClientUrl"] is not { Length: > 0 } url) return 0;
        var settings = new Dictionary<string, string?> { ["Kestrel:Endpoints:UpdateClients:Url"] = url };
        foreach (var part in config.GetSection("Tidegate:ClientCertificate").GetChildren()) settings["Kestrel:Endpoints:UpdateClients:Certificate:" + part.Key] = part.Value;
        // Naming one endpoint turns the plain Urls setting off, so carry it over.
        if (!config.GetSection("Kestrel:Endpoints").GetChildren().Any())
            foreach (var (admin, i) in (config["Urls"] ?? "http://127.0.0.1:8750").Split(';', StringSplitOptions.RemoveEmptyEntries).Select((u, i) => (u, i)))
            {
                if (Parse(admin).Port == Parse(url).Port) throw new InvalidOperationException("Tidegate:ClientUrl needs a different port from the console.");
                settings[$"Kestrel:Endpoints:Console{i}:Url"] = admin;
            }
        config["Urls"] = null;
        config.AddInMemoryCollection(settings);
        return Parse(url).Port;
    }

    public static void UseClientEndpoint(this WebApplication app, int port)
    {
        if (port == 0) return;
        var log = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Tidegate.Clients");
        app.Use(async (c, next) =>
        {
            if (c.Connection.LocalPort != port) { await next(); return; }
            var service = c.Request.Path.Value?.ToLowerInvariant() switch
            {
                "/clientwebservice/client.asmx" => "client",
                "/simpleauthwebservice/simpleauth.asmx" => "auth",
                "/reportingwebservice/reportingwebservice.asmx" => "report",
                _ => null,
            };
            if (service is null) { log.LogDebug("404 {Method} {Path}", c.Request.Method, c.Request.Path); c.Response.StatusCode = 404; return; }
            if (!HttpMethods.IsPost(c.Request.Method)) { c.Response.StatusCode = 405; return; }
            if (c.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit) limit.MaxRequestBodySize = 16 * 1024 * 1024;
            var clock = Stopwatch.StartNew();
            using var body = new MemoryStream();
            await c.Request.Body.CopyToAsync(body, c.RequestAborted);
            body.Position = 0;
            var (xml, ok, operation) = c.RequestServices.GetRequiredService<ClientProtocol>().Handle(service, body, e => log.LogWarning("Client request failed: {Error}", e.GetType().Name + ": " + e.Message));
            c.Response.StatusCode = ok ? 200 : 500;
            c.Response.ContentType = "text/xml; charset=utf-8";
            log.LogInformation("{Address} {Operation} {Result} {Bytes} bytes in {Ms} ms", c.Connection.RemoteIpAddress, operation, ok ? "ok" : "fault", xml.Length, clock.ElapsedMilliseconds);
            await c.Response.WriteAsync(xml, c.RequestAborted);
        });
    }
}
