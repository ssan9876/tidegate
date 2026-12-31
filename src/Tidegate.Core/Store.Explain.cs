using System.Xml.Linq;
using Tidegate.Contracts;

namespace Tidegate.Core;

/// <summary>A Windows version that an update asks for before it can be installed.</summary>
public record VersionLimit(string Comparison, Version Value)
{
    public bool Allows(Version v) => Comparison switch
    {
        "GreaterThanOrEqualTo" => v >= Value,
        "GreaterThan" => v > Value,
        "LessThan" => v < Value,
        "LessThanOrEqualTo" => v <= Value,
        "EqualTo" => v == Value,
        _ => true,
    };
    public bool IsMinimum => Comparison is "GreaterThanOrEqualTo" or "GreaterThan";

    /// <summary>The limits that must all hold. Rules inside Or and Not are left out, because they do not have to.</summary>
    public static List<VersionLimit> Read(string xml)
    {
        var rules = XDocument.Parse(xml).Root!.Elements().FirstOrDefault(e => e.Name.LocalName == "ApplicabilityRules")?.Elements().FirstOrDefault(e => e.Name.LocalName == "IsInstallable");
        var limits = new List<VersionLimit>();
        void Walk(XElement e)
        {
            if (e.Name.LocalName == "And") foreach (var child in e.Elements()) Walk(child);
            else if (e.Name.LocalName == "DeviceAttribute" && (string?)e.Attribute("Name") == "OSVersion" && Version.TryParse((string?)e.Attribute("Value"), out var v))
                limits.Add(new((string?)e.Attribute("Comparison") ?? "", v));
        }
        foreach (var e in rules?.Elements() ?? []) Walk(e);
        return limits;
    }
}

/// <summary>Why an approved update is not reaching a computer.</summary>
public partial class Store
{
    const int NamedComputers = 20;

    static List<NotOffered> Explain(Microsoft.Data.Sqlite.SqliteConnection c, string id)
    {
        // Computers it is approved for that have not said they need it or have it.
        var missing = List(c, """
            SELECT p.name, p.os_version, p.last_scan IS NOT NULL AND p.last_scan >= MIN(a.at)
            FROM computers p JOIN approvals a ON a.update_id=$id AND a.group_id IN (1, p.group_id)
            WHERE NOT EXISTS(SELECT 1 FROM computer_updates s WHERE s.computer_id=p.id AND s.update_id=$id)
            GROUP BY p.id ORDER BY p.name COLLATE NOCASE
            """, r => (Name: r.GetString(0), Version: Version.TryParse(Text(r, 1), out var v) ? v : null, Scanned: r.GetBoolean(2)), ("$id", id));
        if (missing.Count == 0) return [];

        var limits = Limits(c, id);
        var reasons = new Dictionary<Version, string?>();
        return [.. missing.Select(p => (p.Name, Reason: !p.Scanned ? "Not scanned since it was approved." : TooOld(p.Version) ?? "Does not apply, or the computer has not sent its report yet."))
            .GroupBy(p => p.Reason).OrderBy(g => g.Key.StartsWith("Needs", StringComparison.Ordinal) ? 0 : 1).ThenBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => new NotOffered(g.Key, g.Count(), [.. g.Take(NamedComputers).Select(p => p.Name)]))];

        string? TooOld(Version? has)
        {
            if (has is null) return null;
            if (reasons.TryGetValue(has, out var known)) return known;
            // Another build means another release of Windows, which this update was never meant for.
            var needs = limits.Count > 0 && limits.All(part => part.Any(l => l.IsMinimum && !l.Allows(has)))
                ? limits.Select(part => part.Where(l => l.IsMinimum).MaxBy(l => l.Value)!.Value).Min() : null;
            if (needs is null || needs.Build != has.Build) return reasons[has] = null;
            var step = SteppingStone(c, id, has);
            return reasons[has] = $"Needs Windows version {needs} or later, and has {has}. "
                + (step is null ? "Install an older cumulative update first." : $"Approve this older update first: {step}");
        }
    }

    /// <summary>The newest update that this one replaces and that the given Windows version accepts.</summary>
    static string? SteppingStone(Microsoft.Data.Sqlite.SqliteConnection c, string id, Version has) =>
        List(c, "SELECT u.id, u.title FROM supersedes s JOIN updates u ON u.id=s.target WHERE s.update_id=$id AND u.expired=0 ORDER BY u.created DESC, u.title LIMIT 100", r => (Id: r.GetString(0), Title: r.GetString(1)), ("$id", id))
            .FirstOrDefault(u => Limits(c, u.Id) is { Count: > 0 } parts && parts.Any(p => p.Count > 0 && p.All(l => l.Allows(has)))).Title;

    /// <summary>The version limits of each bundled part, or of the update itself if it has none.</summary>
    static List<List<VersionLimit>> Limits(Microsoft.Data.Sqlite.SqliteConnection c, string id)
    {
        var parts = List(c, "SELECT d.xml FROM bundles b JOIN documents d ON d.id=b.target WHERE b.update_id=$id", r => VersionLimit.Read(Unzip((byte[])r[0])), ("$id", id));
        return parts.Count > 0 ? parts : List(c, "SELECT xml FROM documents WHERE id=$id", r => VersionLimit.Read(Unzip((byte[])r[0])), ("$id", id));
    }
}
