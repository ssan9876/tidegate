using System.Xml.Linq;

namespace Tidegate.Core;

/// <summary>Cuts a metadata document into the pieces that update clients ask for (MS-WUSP 3.1.1.1).
/// The results are deliberately not well-formed XML: that is the format clients expect.</summary>
public static class Fragments
{
    static readonly HashSet<string> CoreKeeps = ["UpdateType", "ExplicitlyDeployable", "AutoSelectOnWebSites", "OSUpgrade", "EulaID"];
    static readonly HashSet<string> ExtendedDrops = ["UpdateType", "ExplicitlyDeployable", "AutoSelectOnWebSites", "EulaID", "PublicationState",
        "PublisherID", "CreationDate", "IsPublic", "LegacyName", "DetectoidType", "OSUpgrade", "PerUser"];
    static readonly Dictionary<string, string> Prefixes = new()
    {
        ["http://schemas.microsoft.com/msus/2002/12/BaseApplicabilityRules"] = "b.",
        ["http://schemas.microsoft.com/msus/2002/12/MsiApplicabilityRules"] = "m.",
        ["http://schemas.microsoft.com/msus/2002/12/UpdateHandlers/WindowsDriver"] = "d.",
    };

    public static string Core(string xml)
    {
        var root = Load(xml);
        root.Element("Properties")?.Attributes().Where(a => !CoreKeeps.Contains(a.Name.LocalName)).Remove();
        return Join(root, "UpdateIdentity", "Properties", "Relationships", "ApplicabilityRules");
    }

    public static string Extended(string xml)
    {
        var root = Load(xml);
        if (root.Element("Properties") is { } p)
        {
            p.Attributes().Where(a => ExtendedDrops.Contains(a.Name.LocalName)).Remove();
            p.Name = "ExtendedProperties";
        }
        return Join(root, "ExtendedProperties", "Files", "HandlerSpecificData");
    }

    /// <summary>One fragment per requested language that exists, and always English.</summary>
    public static List<string> Localized(string xml, IEnumerable<string> locales)
    {
        var wanted = locales.Append("en").ToHashSet(StringComparer.OrdinalIgnoreCase);
        return [.. (Load(xml).Element("LocalizedPropertiesCollection")?.Elements("LocalizedProperties") ?? [])
            .Where(e => wanted.Contains((string?)e.Element("Language") ?? "")).Select(e => e.ToString(SaveOptions.DisableFormatting))];
    }

    static string Join(XElement root, params string[] names) =>
        string.Concat(names.Select(n => root.Element(n)?.ToString(SaveOptions.DisableFormatting)));

    static XElement Load(string xml) => Strip(XDocument.Parse(xml).Root!);

    static XElement Strip(XElement e) => new(Prefixes.GetValueOrDefault(e.Name.NamespaceName, "") + e.Name.LocalName,
        e.Attributes().Where(a => !a.IsNamespaceDeclaration).GroupBy(a => a.Name.LocalName).Select(g => new XAttribute(g.Key, g.First().Value)),
        e.Nodes().Select<XNode, XNode?>(n => n is XElement child ? Strip(child) : n is XText t ? new XText(t.Value) : null));
}
