using System.ComponentModel;
using System.Globalization;
using Tidegate.Contracts;

namespace Tidegate.Desktop;

static class Format
{
    public static string Date(string? s) => DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var d) ? d.LocalDateTime.ToString("d") : "";
    public static string Time(string? s) => DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var d) ? d.LocalDateTime.ToString("g") : "";
    public static string Size(long n)
    {
        if (n <= 0) return "";
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double v = n; int i = 0;
        while (v >= 1024 && i < 4) { v /= 1024; i++; }
        return v.ToString(v < 10 && i > 0 ? "0.0" : "0") + " " + units[i];
    }
    public static string Cap(string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..];
}

public class UpdateItem(UpdateRow u)
{
    public string Id => u.Id;
    public string Title => u.Title;
    public string Classification => u.Classification;
    public string Severity => u.Severity ?? "";
    public string Released => Format.Date(u.Created);
    public string Size => Format.Size(u.Size);
    public string Status => Format.Cap(u.State) + (u.Superseded ? ", superseded" : "");
}

public class ComputerItem(Computer c)
{
    public string Id => c.Id;
    public string Name => c.Name;
    public string Os => c.Os ?? "Not registered yet";
    public string Group => c.GroupName;
    public int Needed => c.Needed;
    public int Installed => c.Installed;
    public int Failed => c.Failed;
    public string LastScan => c.LastError is null ? c.LastScan is null ? "Never" : Format.Time(c.LastScan) : "Failed: " + c.LastError;
}

public class RunItem(SyncRun r)
{
    public string Started => Format.Time(r.Started);
    public string Finished => Format.Time(r.Finished);
    public string Result => Format.Cap(r.Result);
    public int Added => r.Added;
    public string Message => r.Message ?? "";
}

/// <summary>A checkbox in the product tree. A family reflects and sets its products.</summary>
public class CheckNode(string title, string? id) : INotifyPropertyChanged
{
    bool? _checked = false;
    CheckNode? _parent;
    public string Title => title;
    public string? Id => id;
    public bool Expanded { get; set; }
    public List<CheckNode> Children { get; private set; } = [];
    public event PropertyChangedEventHandler? PropertyChanged;

    public bool? Checked
    {
        get => _checked;
        set
        {
            Set(value ?? false);
            foreach (var c in Children) c.Set(_checked);
            _parent?.Refresh();
        }
    }
    void Set(bool? v) { if (_checked == v) return; _checked = v; PropertyChanged?.Invoke(this, new(nameof(Checked))); }
    void Refresh() => Set(Children.All(c => c._checked == true) ? true : Children.All(c => c._checked == false) ? false : null);

    public static CheckNode Leaf(Category c) => new(c.Title, c.Id) { _checked = c.Selected };
    public static CheckNode Family(string title, IEnumerable<CheckNode> children)
    {
        var f = new CheckNode(title, null) { Children = [.. children] };
        foreach (var c in f.Children) c._parent = f;
        f.Refresh();
        f.Expanded = f._checked != false;
        return f;
    }
    /// <summary>The same nodes, limited to matching products, so choices survive a search.</summary>
    public CheckNode? Matching(string text)
    {
        if (Title.Contains(text, StringComparison.CurrentCultureIgnoreCase)) return this;
        var hits = Children.Where(c => c.Title.Contains(text, StringComparison.CurrentCultureIgnoreCase)).ToList();
        return hits.Count == 0 ? null : new CheckNode($"{Title} (matches)", null) { Children = hits, Expanded = true, _checked = hits.All(h => h._checked == true) };
    }
}

public class GroupCheck(GroupDecision g)
{
    public long Id => g.GroupId;
    public string Name => g.GroupName;
    public bool Approved { get; set; } = g.Approved;
}
public record Choice(string Value, string Text) { public override string ToString() => Text; }
