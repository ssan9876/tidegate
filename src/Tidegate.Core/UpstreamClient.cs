using System.Net;
using System.Text;
using System.Xml.Linq;

namespace Tidegate.Core;

public record RevisionId(Guid Id, int Revision);
public record MetadataBatch(List<string> Documents, Dictionary<string, string> FileUrls);

public class UpstreamException(string message, string? code = null, Exception? inner = null) : Exception(message, inner)
{
    public string? Code { get; } = code;
}

public interface IUpstream
{
    Task<int> GetBatchSizeAsync(CancellationToken ct);
    Task<List<RevisionId>> ListCategoriesAsync(CancellationToken ct);
    Task<List<RevisionId>> ListUpdatesAsync(IEnumerable<Guid> products, IEnumerable<Guid> classifications, CancellationToken ct);
    Task<MetadataBatch> GetMetadataAsync(IReadOnlyCollection<RevisionId> ids, CancellationToken ct);
}

/// <summary>Client side of the server-to-server sync protocol (MS-WSUSSS), written from the published specification.</summary>
public class UpstreamClient(HttpClient http, Uri root, Guid serverId) : IUpstream
{
    static readonly XNamespace Soap = "http://schemas.xmlsoap.org/soap/envelope/";
    static readonly XNamespace Ns = "http://www.microsoft.com/SoftwareDistribution";
    static readonly XNamespace AuthNs = "http://www.microsoft.com/SoftwareDistribution/Server/DssAuthWebService";
    readonly Uri _sync = new(root, "ServerSyncWebService/ServerSyncWebService.asmx");
    readonly SemaphoreSlim _gate = new(1, 1);
    (string Expiration, string Data, DateTimeOffset Until)? _cookie;

    public async Task<int> GetBatchSizeAsync(CancellationToken ct)
    {
        var r = await CallAsync("GetConfigData", _ => [], ct);
        return int.TryParse(Find(r, "MaxNumberOfUpdatesPerRequest")?.Value, out var n) ? Math.Clamp(n, 1, 100) : 50;
    }

    public Task<List<RevisionId>> ListCategoriesAsync(CancellationToken ct) => ListAsync(true, [], [], ct);

    public Task<List<RevisionId>> ListUpdatesAsync(IEnumerable<Guid> products, IEnumerable<Guid> classifications, CancellationToken ct) =>
        ListAsync(false, products, classifications, ct);

    async Task<List<RevisionId>> ListAsync(bool config, IEnumerable<Guid> products, IEnumerable<Guid> classifications, CancellationToken ct)
    {
        XElement Filter(string name, IEnumerable<Guid> ids) => new(Ns + name,
            ids.Select(i => new XElement(Ns + "IdAndDelta", new XElement(Ns + "Id", i), new XElement(Ns + "Delta", false))));
        var r = await CallAsync("GetRevisionIdList", _ => [new XElement(Ns + "filter",
            new XElement(Ns + "GetConfig", config), new XElement(Ns + "Get63LanguageOnly", false),
            config ? null : Filter("Categories", products), config ? null : Filter("Classifications", classifications))], ct);
        // Only the newest revision of each update matters.
        return All(r, "UpdateIdentity")
            .Select(e => new RevisionId(Guid.Parse(Find(e, "UpdateID")!.Value), int.Parse(Find(e, "RevisionNumber")!.Value)))
            .GroupBy(x => x.Id).Select(g => g.MaxBy(x => x.Revision)!).ToList();
    }

    public async Task<MetadataBatch> GetMetadataAsync(IReadOnlyCollection<RevisionId> ids, CancellationToken ct)
    {
        var r = await CallAsync("GetUpdateData", _ => [new XElement(Ns + "updateIds", ids.Select(i => new XElement(Ns + "UpdateIdentity",
            new XElement(Ns + "UpdateID", i.Id), new XElement(Ns + "RevisionNumber", i.Revision))))], ct);
        var docs = new List<string>();
        foreach (var u in All(r, "ServerSyncUpdateData"))
        {
            var plain = Find(u, "XmlUpdateBlob")?.Value;
            var packed = Find(u, "XmlUpdateBlobCompressed")?.Value;
            if (!string.IsNullOrEmpty(plain)) docs.Add(plain);
            else if (!string.IsNullOrEmpty(packed)) docs.Add(Decode(Cabinet.ExtractFirstFile(Convert.FromBase64String(packed))));
            else throw new UpstreamException($"The service returned no metadata for update {Find(u, "UpdateID")?.Value}.");
        }
        var urls = new Dictionary<string, string>();
        foreach (var f in All(r, "ServerSyncUrlData"))
            if (Find(f, "FileDigest")?.Value is { Length: > 0 } digest && (Find(f, "MUUrl")?.Value ?? Find(f, "UssUrl")?.Value) is { Length: > 0 } url)
                urls[digest] = url;
        return new MetadataBatch(docs, urls);
    }

    /// <summary>Compressed documents are UTF-16 without a byte order mark; accept UTF-8 as well.</summary>
    public static string Decode(byte[] b)
    {
        var s = b.Length > 1 && b[1] == 0 || b.Length > 1 && b[0] == 0xFF ? Encoding.Unicode.GetString(b) : Encoding.UTF8.GetString(b);
        return s.Trim('\uFEFF', '\0');
    }

    async Task<XElement> CallAsync(string operation, Func<int, XElement?[]> body, CancellationToken ct)
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                var cookie = await CookieAsync(ct);
                return await PostAsync(_sync, Ns, operation, ct,
                    [new XElement(Ns + "cookie", new XElement(Ns + "Expiration", cookie.Expiration), new XElement(Ns + "EncryptedData", cookie.Data)), .. body(attempt)]);
            }
            catch (Exception e) when (attempt < 4 && !ct.IsCancellationRequested && IsTransient(e))
            {
                if (e is UpstreamException) _cookie = null; // sign in again
                await Task.Delay(TimeSpan.FromSeconds(3 * attempt * attempt), ct);
            }
        }
    }

    static bool IsTransient(Exception e) => e is HttpRequestException or TaskCanceledException or IOException
        || e is UpstreamException { Code: "InvalidCookie" or "CookieExpired" or "ServerChanged" or "ConfigChanged" or "InternalServerError" or "ServerBusy" or "InvalidAuthorizationCookie" };

    async Task<(string Expiration, string Data, DateTimeOffset Until)> CookieAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (_cookie is { } c && c.Until > DateTimeOffset.UtcNow.AddMinutes(5)) return c;
            var config = await PostAsync(_sync, Ns, "GetAuthConfig", ct);
            var service = Find(config, "ServiceUrl")?.Value ?? throw new UpstreamException("The service offered no sign-in method.");
            var authUri = new Uri(root, service);
            if (authUri.Host != root.Host || authUri.Scheme != root.Scheme) throw new UpstreamException("The service pointed sign-in at another host.");
            var auth = await PostAsync(authUri, AuthNs, "GetAuthorizationCookie", ct,
                new XElement(AuthNs + "accountName", serverId), new XElement(AuthNs + "accountGuid", serverId), new XElement(AuthNs + "programKeys"));
            var reply = await PostAsync(_sync, Ns, "GetCookie", ct,
                new XElement(Ns + "authCookies", new XElement(Ns + "AuthorizationCookie",
                    new XElement(Ns + "PlugInId", Find(auth, "PlugInId")?.Value), new XElement(Ns + "CookieData", Find(auth, "CookieData")?.Value))),
                new XElement(Ns + "protocolVersion", "1.7"));
            var expires = Find(reply, "Expiration")?.Value ?? throw new UpstreamException("The service returned no access cookie.");
            var until = DateTimeOffset.TryParse(expires, null, System.Globalization.DateTimeStyles.AssumeUniversal, out var t) ? t : DateTimeOffset.UtcNow.AddMinutes(30);
            var fresh = (expires, Find(reply, "EncryptedData")!.Value, until);
            _cookie = fresh;
            return fresh;
        }
        finally { _gate.Release(); }
    }

    async Task<XElement> PostAsync(Uri uri, XNamespace ns, string operation, CancellationToken ct, params XElement?[] body)
    {
        var envelope = new XElement(Soap + "Envelope", new XElement(Soap + "Body", new XElement(ns + operation, body)));
        using var request = new HttpRequestMessage(HttpMethod.Post, uri)
        { Content = new StringContent(envelope.ToString(SaveOptions.DisableFormatting), Encoding.UTF8, "text/xml") };
        request.Headers.Add("SOAPAction", $"\"{ns}/{operation}\"");
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode && response.StatusCode != HttpStatusCode.InternalServerError)
        {
            if ((int)response.StatusCode is 429 or >= 502) throw new HttpRequestException($"The update service answered {(int)response.StatusCode}.");
            throw new UpstreamException($"The update service answered {(int)response.StatusCode} to {operation}.");
        }
        XDocument doc;
        try { doc = await XDocument.LoadAsync(await response.Content.ReadAsStreamAsync(ct), LoadOptions.None, ct); }
        catch (System.Xml.XmlException e) { throw new UpstreamException($"The update service sent an unreadable reply to {operation}.", inner: e); }
        if (doc.Descendants(Soap + "Fault").FirstOrDefault() is { } fault)
        {
            var code = Find(fault, "ErrorCode")?.Value;
            throw new UpstreamException($"The update service refused {operation}: {code ?? Find(fault, "faultstring")?.Value ?? "unknown error"}", code);
        }
        return doc.Root!;
    }

    static IEnumerable<XElement> All(XElement e, string name) => e.Descendants().Where(d => d.Name.LocalName == name);
    static XElement? Find(XElement e, string name) => All(e, name).FirstOrDefault();
}
