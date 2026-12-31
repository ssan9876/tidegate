using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;

namespace Tidegate.Core;

/// <summary>Server side of the Windows Update client protocol, written from Microsoft's MS-WUSP specification, version 38.0.</summary>
public class ClientProtocol
{
    static readonly XNamespace Soap = "http://schemas.xmlsoap.org/soap/envelope/";
    static readonly XNamespace Client = "http://www.microsoft.com/SoftwareDistribution/Server/ClientWebService";
    static readonly XNamespace Auth = "http://www.microsoft.com/SoftwareDistribution/Server/SimpleAuthWebService";
    static readonly XNamespace Report = "http://www.microsoft.com/SoftwareDistribution";
    const string PlugIn = "SimpleTargeting";
    const int MaxExtended = 50;
    // Raise this when the answer to GetConfig changes: clients then ask for it again.
    static readonly DateTime ConfigChanged = new(2026, 12, 30, 0, 0, 0, DateTimeKind.Utc);
    static readonly TimeSpan CookieLife = TimeSpan.FromHours(12);

    readonly Store _store;
    readonly Func<bool> _syncing;
    readonly byte[] _key;

    sealed record Ticket(string Kind, string Computer, long Group, long Seen, DateTime Expires);
    sealed class Fault(string code, string? message = null) : Exception(message ?? code) { public string Code { get; } = code; public string? Text { get; } = message; }

    public ClientProtocol(Store store, Func<bool> syncing)
    {
        (_store, _syncing) = (store, syncing);
        if (store.GetMeta("client.key") is not { } key) store.SetMeta("client.key", key = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));
        _key = Convert.FromBase64String(key);
    }

    /// <summary>Handles one SOAP request. The second value is false when the reply is a fault.</summary>
    public (string Xml, bool Ok, string Operation) Handle(string service, Stream body, Action<Exception>? log = null)
    {
        var name = "?";
        try
        {
            XElement call;
            try
            {
                using var reader = XmlReader.Create(body, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, MaxCharactersInDocument = 32 * 1024 * 1024 });
                call = XDocument.Load(reader).Root?.Element(Soap + "Body")?.Elements().FirstOrDefault() ?? throw new Fault("InvalidParameters", "body");
            }
            catch (XmlException) { throw new Fault("InvalidParameters", "body"); }
            name = call.Name.LocalName;
            var ns = service switch { "auth" => Auth, "report" => Report, _ => Client };
            object? result = (service, name) switch
            {
                ("client", "GetConfig" or "GetConfig2") => GetConfig(),
                ("auth", "GetAuthorizationCookie") => GetAuthorizationCookie(call),
                ("client", "GetCookie") => GetCookie(call),
                ("client", "RegisterComputer") => RegisterComputer(call),
                ("client", "SyncUpdates") => SyncUpdates(call),
                ("client", "RefreshCache") => RefreshCache(call),
                ("client", "GetExtendedUpdateInfo") => GetExtendedUpdateInfo(call),
                ("client", "GetExtendedUpdateInfo2") => GetExtendedUpdateInfo2(call),
                ("client", "GetFileLocations") => GetFileLocations(call),
                ("client", "StartCategoryScan") => StartCategoryScan(call),
                ("report", "ReportEventBatch") => ReportEventBatch(call),
                ("report", "GetRequiredInventoryType") => 0,
                ("report", "ReportInventory") => true,
                _ => throw new Fault("InvalidParameters", "Unsupported operation " + name),
            };
            // StartCategoryScan returns its fields directly; everything else is wrapped in a result element.
            var response = new XElement(ns + (name + "Response"), result is null ? null : name == "StartCategoryScan" ? result : new XElement(ns + (name + "Result"), result));
            return (Envelope(response), true, name);
        }
        catch (Exception e)
        {
            var fault = e as Fault ?? (e is FormatException or OverflowException ? new Fault("InvalidParameters") : new Fault("InternalServerError"));
            log?.Invoke(e);
            return (Envelope(new XElement(Soap + "Fault", new XElement("faultcode", fault.Code == "InternalServerError" ? "soap:Server" : "soap:Client"), new XElement("faultstring", "Fault occurred"),
                new XElement("detail", new XElement("ErrorCode", fault.Code), new XElement("Message", fault.Text), new XElement("ID", Guid.NewGuid()), new XElement("Method", name)))), false, name);
        }
    }

    static string Envelope(XElement content) => "<?xml version=\"1.0\" encoding=\"utf-8\"?>" +
        new XElement(Soap + "Envelope", new XAttribute(XNamespace.Xmlns + "soap", Soap), new XElement(Soap + "Body", content)).ToString(SaveOptions.DisableFormatting);

    // ---- sign-in ----

    // PackageServerShare is left out because there is no such share. Sending it empty makes every install fail with 0x8007000E.
    static object[] GetConfig() =>
    [
        E("LastChange", ConfigChanged), E("IsRegistrationRequired", true),
        E("AuthInfo", E("AuthPlugInInfo", E("PlugInID", PlugIn), E("ServiceUrl", "SimpleAuthWebService/SimpleAuth.asmx"), E("Parameter"))),
        E("Properties", Property("MaxExtendedUpdatesPerRequest", MaxExtended.ToString()), Property("ProtocolVersion", "3.2"),
            Property("IsInventoryRequired", "0"), Property("ClientReportingLevel", "2")),
    ];
    static XElement Property(string name, string value) => E("ConfigurationProperty", E("Name", name), E("Value", value));

    object GetAuthorizationCookie(XElement call)
    {
        var id = Limit(Value(call, "clientId"), 100) ?? throw new Fault("InvalidParameters", "clientId");
        if (!_store.TouchComputer(id, Limit(Value(call, "dnsName"), 255), Limit(Value(call, "targetGroupName"), 100))) throw new Fault("ServerBusy");
        return new object[] { new XElement(Auth + "PlugInId", PlugIn), new XElement(Auth + "CookieData", Seal(new Ticket("auth", id, 0, 0, DateTime.UtcNow + CookieLife))) };
    }

    object GetCookie(XElement call)
    {
        Ticket ticket;
        try { ticket = Open(Value(Child(call, "authCookies"), "CookieData"), "auth"); }
        catch (Fault) { throw new Fault("InvalidAuthorizationCookie"); }
        // Fractions of a second are ignored: a client may not send back exactly what it was given.
        if (Date(call, "lastChange") is { } seen && Math.Abs((seen - ConfigChanged).TotalSeconds) > 1) throw new Fault("ConfigChanged");
        long known = 0, group = 0;
        try { if (Value(Child(call, "oldCookie"), "EncryptedData") is { } old && Open(old, "cookie", true) is { } t && t.Computer == ticket.Computer) (known, group) = (t.Seen, t.Group); }
        catch (Fault) { throw new Fault("InvalidCookie"); }
        return Cookie(ticket.Computer, group, known);
    }

    static object[] CookieParts(DateTime expires, string data) => [E("Expiration", expires), E("EncryptedData", data)];
    object[] Cookie(string computer, long group, long seen)
    {
        var expires = DateTime.UtcNow + CookieLife;
        return CookieParts(expires, Seal(new Ticket("cookie", computer, group, seen, expires)));
    }

    (Ticket Ticket, long Group) Identify(XElement call)
    {
        var ticket = Open(Value(Child(call, "cookie"), "EncryptedData"), "cookie");
        // A computer that an administrator removed has to sign in again, which adds it back.
        var group = _store.GroupOf(ticket.Computer) ?? throw new Fault("InvalidCookie");
        // What was seen in another group says nothing about this one.
        return (ticket.Group == group ? ticket : ticket with { Group = group, Seen = 0 }, group);
    }

    string Seal(Ticket t)
    {
        var plain = JsonSerializer.SerializeToUtf8Bytes(t);
        var sealedBytes = new byte[12 + 16 + plain.Length];
        RandomNumberGenerator.Fill(sealedBytes.AsSpan(0, 12));
        using var aes = new AesGcm(_key, 16);
        aes.Encrypt(sealedBytes.AsSpan(0, 12), plain, sealedBytes.AsSpan(28), sealedBytes.AsSpan(12, 16));
        return Convert.ToBase64String(sealedBytes);
    }
    Ticket Open(string? data, string kind, bool allowExpired = false)
    {
        try
        {
            var b = Convert.FromBase64String(data ?? "");
            if (b.Length < 29) throw new Fault("InvalidCookie");
            var plain = new byte[b.Length - 28];
            using var aes = new AesGcm(_key, 16);
            aes.Decrypt(b.AsSpan(0, 12), b.AsSpan(28), b.AsSpan(12, 16), plain);
            var t = JsonSerializer.Deserialize<Ticket>(plain)!;
            if (t.Kind != kind) throw new Fault("InvalidCookie");
            if (t.Expires < DateTime.UtcNow && !allowExpired) throw new Fault("CookieExpired");
            return t;
        }
        catch (Exception e) when (e is FormatException or CryptographicException or JsonException) { throw new Fault("InvalidCookie"); }
    }

    object? RegisterComputer(XElement call)
    {
        var (ticket, _) = Identify(call);
        var info = Child(call, "computerInfo");
        var version = $"{Value(info, "OSMajorVersion")}.{Value(info, "OSMinorVersion")}.{Value(info, "OSBuildNumber")}";
        var name = Value(info, "OSDescription") ?? "Windows";
        // Windows 11 still calls itself Windows 10 here.
        if (int.TryParse(Value(info, "OSBuildNumber"), out var build) && build >= 22000) name = name.Replace("Windows 10", "Windows 11");
        _store.DescribeComputer(ticket.Computer, Limit($"{name} ({version}, {Value(info, "ProcessorArchitecture")})", 200),
            Limit($"{Value(info, "ComputerManufacturer")} {Value(info, "ComputerModel")}".Trim(), 200));
        return null;
    }

    // ---- scan ----

    Deployments Scope(long group) => _store.DeploymentsFor(group, _syncing());

    object SyncUpdates(XElement call)
    {
        var (ticket, group) = Identify(call);
        var p = Child(call, "parameters") ?? throw new Fault("InvalidParameters", "parameters");
        bool drivers = Value(p, "SkipSoftwareSync") is "true" or "1";
        if (!drivers && Child(p, "SystemSpec")?.HasElements == true) throw new Fault("InvalidParameters", "SystemSpec");
        // Drivers are not offered yet, so everything a driver pass could have cached is out of scope.
        if (drivers) return new object[] { Ints("OutOfScopeRevisionIDs", Ints(p, "CachedDriverIDs")), E("Truncated", false), E("NewCookie", Cookie(ticket.Computer, group, ticket.Seen)), E("DriverSyncNotNeeded", "true") };

        var scope = Scope(group);
        var (fresh, changed, gone, truncated) = scope.Next(Ints(p, "InstalledNonLeafUpdateIDs"), Ints(p, "OtherCachedUpdateIDs"), ticket.Seen);
        // Changes count as seen only once a scan has run to its end; before that, some may not have been in scope yet.
        long seen = fresh.Count == 0 ? scope.Latest : ticket.Seen;
        if (fresh.Count == 0) _store.Scanned(ticket.Computer, OsVersion(call));
        return new object[]
        {
            E("NewUpdates", fresh.Select(d => E("UpdateInfo", E("ID", d.RevisionId), Deployment(d), E("IsLeaf", d.IsLeaf), E("Xml", Fragments.Core(Document(d)))))),
            Ints("OutOfScopeRevisionIDs", gone),
            E("ChangedUpdates", changed.Select(d => E("UpdateInfo", E("ID", d.RevisionId), Deployment(d), E("IsLeaf", d.IsLeaf)))),
            E("Truncated", truncated), E("NewCookie", Cookie(ticket.Computer, group, seen)), E("DriverSyncNotNeeded", "true"),
        };
    }

    // Clients describe themselves as Name=Value;Name=Value. Only this has the full version, with the update level.
    static string? OsVersion(XElement call) =>
        call.Descendants().FirstOrDefault(e => e.Name.LocalName.Equals("deviceAttributes", StringComparison.OrdinalIgnoreCase))?.Value.Split(';')
            .FirstOrDefault(a => a.StartsWith("OSVersion=", StringComparison.Ordinal)) is { } a && Version.TryParse(a[10..], out var v) ? v.ToString() : null;

    static XElement Deployment(Deployed d) => E("Deployment", E("ID", d.RevisionId), E("Action", d.Action), E("IsAssigned", true), E("LastChangeTime", d.Date),
        E("AutoSelect", "0"), E("AutoDownload", "0"), E("SupersedenceBehavior", "0"));

    string Document(Deployed d) => _store.GetDocument(d.Id.ToString()) ?? throw new InvalidOperationException($"No metadata for {d.Id}.");

    object RefreshCache(XElement call)
    {
        var scope = Scope(Identify(call).Group);
        return (Child(call, "globalIDs")?.Elements() ?? []).Select(e => scope.Find(Guid.Parse(Value(e, "UpdateID")!), int.Parse(Value(e, "RevisionNumber")!))).OfType<Deployed>()
            .Select(d => E("RefreshCacheResult", E("RevisionID", d.RevisionId), E("GlobalID", E("UpdateID", d.Id), E("RevisionNumber", d.Revision)), E("IsLeaf", d.IsLeaf), Deployment(d))).ToArray();
    }

    static object StartCategoryScan(XElement call) => new[]
    {
        E("preferredCategoryIds"), E("requestedCategoryIdsInError"),
    };

    // ---- details and files ----

    object GetExtendedUpdateInfo(XElement call)
    {
        var scope = Scope(Identify(call).Group);
        var ids = Ints(call, "revisionIDs");
        if (ids.Count > MaxExtended) throw new Fault("InvalidParameters", "revisionIDs");
        var found = ids.Select(scope.Find).OfType<Deployed>().ToList();
        return new object[]
        {
            E("Updates", Details(found, call)), E("FileLocations", Files(found)),
            Ints("OutOfScopeRevisionIDs", ids.Where(i => scope.Find(i) is null)),
        };
    }

    object GetExtendedUpdateInfo2(XElement call)
    {
        var scope = Scope(Identify(call).Group);
        var found = (Child(call, "updateIDs")?.Elements() ?? []).Take(MaxExtended + 1)
            .Select(e => scope.Find(Guid.Parse(Value(e, "UpdateID")!), int.Parse(Value(e, "RevisionNumber")!))).OfType<Deployed>().ToList();
        if (found.Count > MaxExtended) throw new Fault("InvalidParameters", "updateIDs");
        return new object[] { E("Updates", Details(found, call)), E("FileLocations", Files(found)) };
    }

    List<XElement> Details(List<Deployed> found, XElement call)
    {
        var types = (Child(call, "infoTypes")?.Elements() ?? []).Select(e => e.Value).ToHashSet();
        var locales = (Child(call, "locales")?.Elements() ?? []).Select(e => e.Value).ToList();
        var updates = new List<XElement>();
        foreach (var d in found)
        {
            var xml = Document(d);
            void Add(string fragment) => updates.Add(E("Update", E("ID", d.RevisionId), E("Xml", fragment)));
            if (types.Contains("Core")) Add(Fragments.Core(xml));
            if (types.Contains("Extended")) Add(Fragments.Extended(xml));
            if (types.Contains("LocalizedProperties")) Fragments.Localized(xml, locales).ForEach(Add);
        }
        return updates;
    }

    IEnumerable<XElement> Files(List<Deployed> found) => _store.FileUrls(found.Select(d => d.Id)).Select(f => Location(f.Key, f.Value));
    static XElement Location(string digest, string url) => E("FileLocation", E("FileDigest", digest), E("Url", url));

    object GetFileLocations(XElement call)
    {
        var ticket = Identify(call).Ticket;
        var digests = (Child(call, "fileDigests")?.Elements() ?? []).Take(1000).Select(e => Convert.ToBase64String(Convert.FromBase64String(e.Value))).ToList();
        return new object[]
        {
            E("FileLocations", digests.Select(d => (d, Url: _store.FileUrl(d))).Where(x => x.Url is not null).Select(x => Location(x.d, x.Url!))),
            E("NewCookie", Cookie(ticket.Computer, ticket.Group, ticket.Seen)),
        };
    }

    // ---- status ----

    object ReportEventBatch(XElement call)
    {
        var (ticket, _) = Identify(call);
        foreach (var e in (Child(call, "eventBatch")?.Elements() ?? []).Take(1000)) if (Interpret(e) is { } report) _store.ReportStatus(ticket.Computer, report);
        return true;
    }

    static StatusReport? Interpret(XElement e)
    {
        var basic = Child(e, "BasicData");
        if (!int.TryParse(Value(basic, "EventID"), out var kind)) return null;
        var error = int.TryParse(Value(basic, "Win32HResult"), out var hr) && hr != 0 ? "0x" + hr.ToString("X8") : null;
        var none = new Dictionary<Guid, (string, string?)>();
        if (kind == 147) return new(none, false, true, null);
        if (kind == 148) return new(none, false, false, error ?? "Scan failed");
        if (kind == 156)
        {
            // Later tags are more specific than earlier ones.
            var tags = (Child(Child(e, "ExtendedData"), "MiscData")?.Elements() ?? []).Select(x => x.Value).Where(v => v.Length > 1 && v[1] == '=').ToLookup(v => v[0], v => v[2..]);
            foreach (var (tag, status) in new[] { ('V', "installed"), ('U', "needed"), ('h', "downloaded"), ('W', "restart"), ('g', "failed") })
                foreach (var id in tags[tag].SelectMany(v => v.Split(';', StringSplitOptions.RemoveEmptyEntries)))
                    if (Guid.TryParse(id, out var g)) none[g] = (status, null);
            return new(none, true, false, null);
        }
        var outcome = kind switch
        {
            162 or 164 => "downloaded",
            183 or 190 or 197 => "installed",
            184 or 191 or 199 => "restart",
            161 or 182 or 195 or 198 or 203 => "failed",
            _ => null,
        };
        if (outcome is null || !Guid.TryParse(Value(Child(basic, "UpdateID"), "UpdateID"), out var update) || update == Guid.Empty) return null;
        none[update] = (outcome, outcome == "failed" ? error : null);
        return new(none, false, false, null);
    }

    // ---- XML helpers. Requests are matched by local name, because clients differ in how they declare namespaces. ----

    static XElement E(string name, params object?[] content) => new(Client + name, content);
    static XElement Ints(string name, IEnumerable<int> values) => E(name, values.Select(v => E("int", v)));
    static List<int> Ints(XElement? parent, string name) => [.. (Child(parent, name)?.Elements() ?? []).Select(e => int.Parse(e.Value, CultureInfo.InvariantCulture))];
    static XElement? Child(XElement? e, string name) => e?.Elements().FirstOrDefault(c => c.Name.LocalName == name);
    static string? Value(XElement? e, string name) => e?.Descendants().FirstOrDefault(c => c.Name.LocalName == name)?.Value is { Length: > 0 } v ? v.Trim() : null;
    static string? Limit(string? s, int max) => string.IsNullOrWhiteSpace(s) ? null : s.Length > max ? s[..max] : s;
    static DateTime? Date(XElement e, string name) => DateTime.TryParse(Value(e, name), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var d) ? d : null;
}
