using System.Xml.Linq;

namespace Tidegate.Core;

public record FileEntry(string Digest, string Name, long Size);

/// <summary>The parts of an update's metadata document that the server indexes.</summary>
public record UpdateDocument(Guid Id, int Revision, string Type, string? CategoryType, string Title, string? Description,
    string? Kb, string? Severity, string? MoreInfoUrl, string Created, bool Expired,
    List<Guid> Prerequisites, List<Guid> Bundled, List<Guid> Supersedes, List<FileEntry> Files)
{
    public static UpdateDocument Parse(string xml)
    {
        var root = XDocument.Parse(xml).Root!;
        var identity = Child(root, "UpdateIdentity") ?? throw new InvalidDataException("Metadata has no identity.");
        var props = Child(root, "Properties") ?? throw new InvalidDataException("Metadata has no properties.");
        var texts = Child(root, "LocalizedPropertiesCollection")?.Elements().ToList() ?? [];
        var text = texts.FirstOrDefault(t => Child(t, "Language")?.Value == "en")
                   ?? texts.FirstOrDefault(t => Child(t, "Language")?.Value == (string?)props.Attribute("DefaultPropertiesLanguage"))
                   ?? texts.FirstOrDefault();
        var links = Child(root, "Relationships");
        var id = Guid.Parse((string)identity.Attribute("UpdateID")!);
        return new UpdateDocument(id, (int)identity.Attribute("RevisionNumber")!,
            (string?)props.Attribute("UpdateType") ?? "Software",
            (string?)root.Descendants().FirstOrDefault(e => e.Name.LocalName == "CategoryInformation")?.Attribute("CategoryType"),
            text is null ? id.ToString() : Child(text, "Title")?.Value ?? id.ToString(),
            text is null ? null : Child(text, "Description")?.Value,
            Child(props, "KBArticleID")?.Value,
            (string?)props.Attribute("MsrcSeverity"),
            Child(props, "MoreInfoUrl")?.Value ?? (text is null ? null : Child(text, "MoreInfoUrl")?.Value),
            (string?)props.Attribute("CreationDate") ?? "",
            (string?)props.Attribute("PublicationState") == "Expired",
            Ids(links, "Prerequisites"), Ids(links, "BundledUpdates"), Ids(links, "SupersededUpdates"),
            (Child(root, "Files")?.Elements() ?? []).Where(f => f.Attribute("Digest") != null).Select(f => new FileEntry(
                (string)f.Attribute("Digest")!, (string?)f.Attribute("FileName") ?? "", (long?)f.Attribute("Size") ?? 0)).ToList());
    }

    /// <summary>Prerequisites as groups: one member of every group must be installed.</summary>
    public static NodeInfo ParseNode(string xml)
    {
        var d = Parse(xml);
        var needs = Child(Child(XDocument.Parse(xml).Root!, "Relationships") ?? new XElement("none"), "Prerequisites");
        return new NodeInfo(d.Revision, d.Type, [.. (needs?.Elements() ?? []).Select(g => g.DescendantsAndSelf()
            .Where(e => e.Name.LocalName == "UpdateIdentity").Select(e => Guid.Parse((string)e.Attribute("UpdateID")!)).ToArray()).Where(g => g.Length > 0)], [.. d.Bundled]);
    }

    static XElement? Child(XElement e, string name) => e.Elements().FirstOrDefault(c => c.Name.LocalName == name);

    static List<Guid> Ids(XElement? links, string name) =>
        links is null ? [] : (Child(links, name)?.Descendants() ?? []).Where(e => e.Name.LocalName == "UpdateIdentity")
            .Select(e => Guid.Parse((string)e.Attribute("UpdateID")!)).Distinct().ToList();
}
