using System.Text;
using System.Xml.Linq;
using Tidegate.Contracts;
using Tidegate.Core;

namespace Tidegate.Tests;

public sealed class ClientTests : IDisposable
{
    const string C = "http://www.microsoft.com/SoftwareDistribution/Server/ClientWebService", A = "http://www.microsoft.com/SoftwareDistribution/Server/SimpleAuthWebService", R = "http://www.microsoft.com/SoftwareDistribution";
    static readonly Guid Root = Guid.NewGuid(), Os = Guid.NewGuid(), OtherOs = Guid.NewGuid(), Class = Guid.NewGuid(), Bundle = Guid.NewGuid(), Part = Guid.NewGuid(), Foreign = Guid.NewGuid();
    readonly string _dir = Directory.CreateTempSubdirectory("tidegate").FullName;
    readonly Store _store;
    readonly ClientProtocol _protocol;

    public ClientTests()
    {
        _store = new Store(Path.Combine(_dir, "t.db"));
        _protocol = new ClientProtocol(_store, () => false);
        Save(Root, "Detectoid"); Save(Os, "Category", [[Root]], "Product"); Save(OtherOs, "Category", [[Root]], "Product"); Save(Class, "Category", [], "UpdateClassification");
        Save(Part, "Software", [[Os, OtherOs]]); Save(Bundle, "Software", [[Os], [Class]], bundled: Part); Save(Foreign, "Software", [[OtherOs], [Class]]);
    }
    public void Dispose() { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); Directory.Delete(_dir, true); }

    [Fact]
    public void Configuration_has_no_empty_values() // An empty PackageServerShare made every install on real Windows fail.
    {
        var values = Call("client", C, "GetConfig", "<protocolVersion>1.8</protocolVersion>").Descendants().Where(e => e.Name.LocalName == "ConfigurationProperty").ToList();
        Assert.NotEmpty(values);
        Assert.All(values, p => Assert.NotEqual("", p.Elements().Last().Value));
    }

    [Fact]
    public void Revision_numbers_are_filled_in_once_for_old_databases_and_not_on_every_start()
    {
        var path = Path.Combine(_dir, "t.db");
        using var c = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={path}");
        c.Open();
        long Sql(string sql) { using var cmd = c.CreateCommand(); cmd.CommandText = sql; return Convert.ToInt64(cmd.ExecuteScalar() ?? 0L); }
        var documents = Sql("SELECT count(*) FROM documents");

        Sql("DELETE FROM revisions");
        _ = new Store(path);
        Assert.Equal(documents, Sql("SELECT count(*) FROM revisions"));

        // A gap that stays shows that the step did not run again.
        Sql("DELETE FROM revisions WHERE rev=(SELECT min(rev) FROM revisions)");
        _ = new Store(path);
        Assert.Equal(documents - 1, Sql("SELECT count(*) FROM revisions"));
    }

    [Fact]
    public void Approved_updates_explain_why_they_are_not_offered()
    {
        static string Rule(string min, string max = "10.0.26101.0") => $"""<And><Not><u:DeviceAttribute xmlns:u="u" Name="OSVersion" Comparison="GreaterThanOrEqualTo" Value="99.0"/></Not><DeviceAttribute Name="OSVersion" Comparison="GreaterThanOrEqualTo" Value="{min}"/><DeviceAttribute Name="OSVersion" Comparison="LessThan" Value="{max}"/></And>""";
        Guid oldPart = Guid.NewGuid(), old = Guid.NewGuid(), newPart = Guid.NewGuid(), latest = Guid.NewGuid();
        Save(oldPart, "Software", [[Os]], installable: Rule("10.0.26100.1"));
        Save(old, "Software", [[Os], [Class]], bundled: oldPart, title: "September ");
        Save(newPart, "Software", [[Os]], installable: Rule("10.0.26100.4349"));
        Save(latest, "Software", [[Os], [Class]], bundled: newPart, replaces: old, title: "December ");
        List<Tidegate.Contracts.NotOffered> Reasons() => _store.GetUpdate(latest.ToString())!.NotOffered;

        var pc = Connect("old-server"); pc.Version = "10.0.26100.1742";
        Assert.Empty(Reasons()); // not approved, so there is nothing to explain
        _store.Decide(new([latest.ToString()], "approve", 1));
        Assert.Equal(("Not scanned since it was approved.", 1), (Reasons().Single().Reason, Reasons().Single().Count));

        Scan(pc, Root, Os, Class);
        var other = Connect("windows-11"); other.Version = "10.0.26300.1"; Scan(other, Root, Class);
        var current = Connect("current-server"); current.Version = "10.0.26100.5000"; Scan(current, Root, Os, Class);
        Assert.NotNull(_store.Computers()[0].LastScan); // known without waiting for a report
        var reasons = Reasons();
        Assert.Equal("Needs Windows version 10.0.26100.4349 or later, and has 10.0.26100.1742. Approve this older update first: September Software", reasons[0].Reason);
        Assert.Equal(["old-server.test"], reasons[0].Computers);
        Assert.StartsWith("Does not apply", reasons[1].Reason);
        Assert.Equal(["current-server.test", "windows-11.test"], reasons[1].Computers);

        _store.ReportStatus("current-server", new(new() { [latest] = ("needed", null) }, false, false, null));
        Assert.Equal(["windows-11.test"], Reasons()[1].Computers);
    }

    static readonly string Digest = Convert.ToBase64String(new byte[20]);
    void Save(Guid id, string type, Guid[][]? needs = null, string? category = null, Guid? bundled = null, int revision = 1, string installable = "", Guid? replaces = null, string title = "T &amp; ")
    {
        var groups = string.Concat((needs ?? []).Select(g => g.Length == 1 ? $"<u:UpdateIdentity UpdateID=\"{g[0]}\"/>" : $"<u:AtLeastOne>{string.Concat(g.Select(i => $"<u:UpdateIdentity UpdateID=\"{i}\"/>"))}</u:AtLeastOne>"));
        _store.Save(new MetadataBatch([$"""
            <u:Update xmlns:u="http://schemas.microsoft.com/msus/2002/12/Update" xmlns:b="http://schemas.microsoft.com/msus/2002/12/BaseApplicabilityRules" xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance"><u:UpdateIdentity UpdateID="{id}" RevisionNumber="{revision}"/><u:Properties UpdateType="{type}" CreationDate="2026-01-01T00:00:00Z" PublisherID="p" MaxDownloadSize="9"/><u:LocalizedPropertiesCollection><u:LocalizedProperties><u:Language>en</u:Language><u:Title>{title}{type}</u:Title></u:LocalizedProperties><u:LocalizedProperties><u:Language>de</u:Language><u:Title>D</u:Title></u:LocalizedProperties><u:LocalizedProperties><u:Language>fr</u:Language><u:Title>F</u:Title></u:LocalizedProperties></u:LocalizedPropertiesCollection><u:Relationships><u:Prerequisites>{groups}</u:Prerequisites>{(bundled is null ? "" : $"<u:BundledUpdates><u:UpdateIdentity UpdateID=\"{bundled}\" RevisionNumber=\"1\"/></u:BundledUpdates>")}{(replaces is null ? "" : $"<u:SupersededUpdates><u:UpdateIdentity UpdateID=\"{replaces}\"/></u:SupersededUpdates>")}</u:Relationships><u:ApplicabilityRules><u:IsInstalled><b:RegDword Key="K"/></u:IsInstalled><u:IsInstallable>{installable}</u:IsInstallable></u:ApplicabilityRules>{(id == Part ? $"<u:Files><u:File Digest=\"{Digest}\" FileName=\"a.cab\" Size=\"1\"/></u:Files>" : "")}<u:HandlerSpecificData xsi:type="c:X">{(category is null ? "" : $"<CategoryInformation CategoryType=\"{category}\"/>")}</u:HandlerSpecificData></u:Update>
            """], new() { [Digest] = "http://files/a.cab" }));
    }

    XElement Call(string service, string ns, string op, string body, string? fault = null)
    {
        var (xml, ok, _) = _protocol.Handle(service, new MemoryStream(Encoding.UTF8.GetBytes(
            $"<s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\" xmlns:xsi=\"http://www.w3.org/2001/XMLSchema-instance\"><s:Body><{op} xmlns=\"{ns}\">{body}</{op}></s:Body></s:Envelope>")));
        var root = XDocument.Parse(xml).Root!;
        if (fault is null) Assert.True(ok, xml); else { Assert.False(ok); Assert.Equal(fault, All(root, "ErrorCode").Single().Value); }
        return root;
    }
    static IEnumerable<XElement> All(XElement e, string name) => e.Descendants().Where(d => d.Name.LocalName == name);
    static string One(XElement e, string name) => All(e, name).First().Value;
    static string LastChange => "2026-12-30T00:00:00Z";

    sealed class Pc
    {
        public string Cookie = "", Name = "";
        public readonly Dictionary<int, (Guid Id, string Action, bool Leaf)> Cache = [];
        public readonly HashSet<int> Installed = [];
        public int Rounds;
        public string? Version;
    }
    Pc Connect(string id = "pc-1", string group = "")
    {
        var auth = Call("auth", A, "GetAuthorizationCookie", $"<clientId>{id}</clientId><targetGroupName>{group}</targetGroupName><dnsName>{id}.test</dnsName>");
        var cookie = Call("client", C, "GetCookie", $"<authCookies><AuthorizationCookie><PlugInId>SimpleTargeting</PlugInId><CookieData>{One(auth, "CookieData")}</CookieData></AuthorizationCookie></authCookies><oldCookie xsi:nil=\"1\"/><lastChange>{LastChange}</lastChange><protocolVersion>1.8</protocolVersion>");
        return new Pc { Cookie = One(cookie, "EncryptedData"), Name = id };
    }
    static string CookieXml(string data) => $"<cookie><Expiration>2030-01-01T00:00:00Z</Expiration><EncryptedData>{data}</EncryptedData></cookie>";
    static string IdList(string name, IEnumerable<int> ids) => $"<{name}>{string.Concat(ids.Select(i => $"<int>{i}</int>"))}</{name}>";

    /// <summary>The scan loop from MS-WUSP 3.1.5.7, with the given rules evaluating as installed.</summary>
    void Scan(Pc pc, params Guid[] present)
    {
        for (pc.Rounds = 1; ; pc.Rounds++)
        {
            Assert.True(pc.Rounds < 30);
            var r = Call("client", C, "SyncUpdates", CookieXml(pc.Cookie) + $"<parameters><ExpressQuery>false</ExpressQuery>{IdList("InstalledNonLeafUpdateIDs", pc.Installed)}{IdList("OtherCachedUpdateIDs", pc.Cache.Keys.Except(pc.Installed))}<SystemSpec xsi:nil=\"1\"/><SkipSoftwareSync>false</SkipSoftwareSync></parameters>{(pc.Version is null ? "" : $"<deviceAttributes>App=WU_OS;OSVersion={pc.Version};OSArchitecture=AMD64</deviceAttributes>")}");
            pc.Cookie = One(r, "EncryptedData");
            foreach (var i in All(r, "OutOfScopeRevisionIDs").Elements().Select(e => int.Parse(e.Value))) { pc.Cache.Remove(i); pc.Installed.Remove(i); }
            foreach (var u in All(r, "ChangedUpdates").Elements()) pc.Cache[int.Parse(One(u, "ID"))] = (pc.Cache[int.Parse(One(u, "ID"))].Id, One(u, "Action"), One(u, "IsLeaf") == "true");
            var fresh = All(r, "NewUpdates").Elements().ToList();
            foreach (var u in fresh)
            {
                var core = XDocument.Parse("<x>" + One(u, "Xml") + "</x>").Root!;
                var id = Guid.Parse((string)core.Element("UpdateIdentity")!.Attribute("UpdateID")!);
                int rev = int.Parse(One(u, "ID"));
                pc.Cache.Add(rev, (id, One(u, "Action"), One(u, "IsLeaf") == "true"));
                if (One(u, "IsLeaf") == "false" && present.Contains(id)) pc.Installed.Add(rev);
            }
            if (fresh.Count == 0) return;
        }
    }
    static Dictionary<Guid, string> Actions(Pc pc) => pc.Cache.Values.ToDictionary(v => v.Id, v => v.Action);
    void Decide(string action, Guid id, long? group = 1) => _store.Decide(new DecisionRequest([id.ToString()], action, group));

    [Fact]
    public void A_scan_offers_only_what_applies()
    {
        Decide("approve", Bundle); Decide("approve", Foreign);
        var pc = Connect();
        Scan(pc, Root, Os, Class);
        var seen = Actions(pc);
        Assert.Equal(("Install", "Bundle", "Evaluate"), (seen[Bundle], seen[Part], seen[Os]));
        Assert.False(seen.ContainsKey(Foreign));
        Assert.True(pc.Cache.Values.Single(v => v.Id == Bundle).Leaf);
        Assert.False(pc.Cache.Values.Single(v => v.Id == Root).Leaf);
        Scan(pc);
        Assert.Equal(1, pc.Rounds);
    }

    [Fact]
    public void Decisions_reach_a_computer_that_already_scanned()
    {
        var pc = Connect();
        Scan(pc, Root, Os, Class);
        Assert.Equal("PreDeploymentCheck", Actions(pc)[Bundle]);
        Decide("approve", Bundle);
        Scan(pc, Root, Os, Class);
        Assert.Equal("Install", Actions(pc)[Bundle]);
        Decide("decline", Bundle, null);
        Scan(pc, Root, Os, Class);
        Assert.False(Actions(pc).ContainsKey(Bundle));
        Assert.False(Actions(pc).ContainsKey(Part));
    }

    [Fact]
    public void A_new_revision_replaces_the_old_one()
    {
        Decide("approve", Bundle);
        var pc = Connect();
        Scan(pc, Root, Os, Class);
        int old = pc.Cache.Single(v => v.Value.Id == Bundle).Key;
        Save(Bundle, "Software", [[Os], [Class]], bundled: Part, revision: 2);
        Scan(pc, Root, Os, Class);
        Assert.NotEqual(old, pc.Cache.Single(v => v.Value.Id == Bundle).Key);
        Assert.Equal("Install", Actions(pc)[Bundle]);
    }

    [Fact]
    public void Groups_get_their_own_approvals_and_moving_takes_effect()
    {
        _store.AddGroup("Pilot");
        var pilot = _store.Groups().Single(g => g.Name == "Pilot").Id;
        Decide("approve", Bundle, pilot);
        var one = Connect("one"); var two = Connect("two", "Pilot");
        Scan(two, Root, Os, Class); Scan(one, Root, Os, Class);
        Assert.Equal(("PreDeploymentCheck", "Install"), (Actions(one)[Bundle], Actions(two)[Bundle]));
        _store.MoveComputers(new MoveRequest(["one"], pilot));
        Scan(one, Root, Os, Class);
        Assert.Equal("Install", Actions(one)[Bundle]);
        Assert.True(_store.DeleteGroup(pilot));
        Assert.All(_store.Computers(), c => Assert.Equal(1, c.GroupId));
        Scan(two, Root, Os, Class);
        Assert.Equal("PreDeploymentCheck", Actions(two)[Bundle]);
    }

    [Fact]
    public void Large_results_come_in_parts()
    {
        for (int i = 0; i < 450; i++) Save(Guid.NewGuid(), "Software", [[Os], [Class]]);
        var pc = Connect();
        Scan(pc, Root, Os, Class);
        Assert.Equal(450 + 6 - 0, pc.Cache.Count);
        Assert.InRange(pc.Rounds, 4, 7);
    }

    [Fact]
    public void Details_and_file_addresses()
    {
        Decide("approve", Bundle);
        var pc = Connect();
        Scan(pc, Root, Os, Class);
        int part = pc.Cache.Single(v => v.Value.Id == Part).Key;
        var r = Call("client", C, "GetExtendedUpdateInfo", CookieXml(pc.Cookie) + IdList("revisionIDs", [part, 99999]) +
            "<infoTypes><XmlUpdateFragmentType>Extended</XmlUpdateFragmentType><XmlUpdateFragmentType>LocalizedProperties</XmlUpdateFragmentType></infoTypes><locales><string>de</string></locales>");
        var xml = All(r, "Update").Select(u => One(u, "Xml")).ToList();
        Assert.Equal(3, xml.Count);
        Assert.StartsWith("<ExtendedProperties MaxDownloadSize=\"9\" /><Files>", xml[0]);
        Assert.Contains("<HandlerSpecificData type=\"c:X\"", xml[0]);
        Assert.DoesNotContain(xml, x => x.Contains("xmlns"));
        Assert.Equal("99999", One(r, "OutOfScopeRevisionIDs"));
        Assert.Equal((Digest, "http://files/a.cab"), (One(r, "FileDigest"), One(r, "Url")));
        var f = Call("client", C, "GetFileLocations", CookieXml(pc.Cookie) + $"<fileDigests><base64Binary>{Digest}</base64Binary></fileDigests>");
        Assert.Equal("http://files/a.cab", One(f, "Url"));
        var core = Fragments.Core(_store.GetDocument(Part.ToString())!);
        Assert.Contains("<Properties UpdateType=\"Software\" />", core);
        Assert.Contains("<b.RegDword Key=\"K\" />", core);
    }

    [Fact]
    public void Status_reports_are_counted()
    {
        var pc = Connect();
        string Event(int id, string misc = "", Guid? update = null, int hr = 0) => $"<ReportingEvent><BasicData><TargetID><Sid>someone-else</Sid></TargetID><EventID>{id}</EventID><UpdateID><UpdateID>{update ?? Guid.Empty}</UpdateID><RevisionNumber>1</RevisionNumber></UpdateID><Win32HResult>{hr}</Win32HResult></BasicData><ExtendedData><MiscData>{misc}</MiscData></ExtendedData></ReportingEvent>";
        void Send(string events) => Assert.Equal("true", One(Call("report", R, "ReportEventBatch", CookieXml(pc.Cookie) + $"<clientTime>2026-12-30T00:00:00</clientTime><eventBatch>{events}</eventBatch>"), "ReportEventBatchResult"));
        Call("client", C, "RegisterComputer", CookieXml(pc.Cookie) + "<computerInfo><OSMajorVersion>10</OSMajorVersion><OSMinorVersion>0</OSMinorVersion><OSBuildNumber>26100</OSBuildNumber><ProcessorArchitecture>AMD64</ProcessorArchitecture><OSDescription>Windows 10</OSDescription></computerInfo>");
        Send(Event(147) + Event(156, $"<string>U={Bundle};{Guid.NewGuid()}</string><string>V={Foreign}</string><string>Q=1</string>"));
        var c = Assert.Single(_store.Computers());
        Assert.Equal((1, 1, 0, "Windows 11 (10.0.26100, AMD64)"), (c.Needed, c.Installed, c.Failed, c.Os));
        Assert.NotNull(c.LastScan);
        Send(Event(182, update: Bundle, hr: unchecked((int)0x80070005)) + Event(148, hr: unchecked((int)0x8024401C)));
        c = Assert.Single(_store.Computers());
        Assert.Equal((0, 1, 1, "0x8024401C"), (c.Needed, c.Installed, c.Failed, c.LastError));
        Send(Event(183, update: Bundle));
        Assert.Equal(new StatusCount("installed", 1), Assert.Single(_store.GetUpdate(Bundle.ToString())!.Computers));
    }

    [Fact]
    public void Bad_requests_get_the_right_fault()
    {
        var pc = Connect();
        string Sync(string cookie) => CookieXml(cookie) + "<parameters><SkipSoftwareSync>false</SkipSoftwareSync></parameters>";
        Call("client", C, "SyncUpdates", Sync("AAAA"), "InvalidCookie");
        Call("client", C, "SyncUpdates", Sync("not base64!"), "InvalidCookie");
        Call("client", C, "SyncUpdates", Sync(pc.Cookie[..^8] + "AAAAAAA="), "InvalidCookie");
        Call("client", C, "SyncUpdates", CookieXml(pc.Cookie), "InvalidParameters");
        Call("client", C, "GetCookie", $"<authCookies><AuthorizationCookie><CookieData>{pc.Cookie}</CookieData></AuthorizationCookie></authCookies>", "InvalidAuthorizationCookie");
        Call("client", C, "Nonsense", "", "InvalidParameters");
        Call("client", C, "GetExtendedUpdateInfo", CookieXml(pc.Cookie) + IdList("revisionIDs", Enumerable.Range(1, 51)), "InvalidParameters");
        _store.RemoveComputer("pc-1");
        Call("client", C, "SyncUpdates", Sync(pc.Cookie), "InvalidCookie");
        var (xml, ok, _) = _protocol.Handle("client", new MemoryStream("<!DOCTYPE x [<!ENTITY a \"b\">]><x>&a;</x>"u8.ToArray()));
        Assert.False(ok);
        Assert.Contains("InvalidParameters", xml);
    }
}
