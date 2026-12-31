using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Tidegate.Contracts;

namespace Tidegate.Desktop;

public partial class MainWindow : Window
{
    enum Page { Overview, Updates, Computers, Products, Groups, Sync, Settings }

    ApiClient? _api;
    readonly DispatcherTimer _poll = new() { Interval = TimeSpan.FromSeconds(2) };
    readonly DispatcherTimer _search = new() { Interval = TimeSpan.FromMilliseconds(300) };
    bool _filling, _wasRunning;
    int _page = 1, _query, _detail;
    string? _shown;
    List<CheckNode> _classes = [], _families = [];

    public MainWindow()
    {
        InitializeComponent();
        _poll.Tick += async (_, _) => await PollAsync();
        _search.Tick += async (_, _) => { _search.Stop(); await Try(LoadUpdatesAsync); };
        StateBox.ItemsSource = new[] { new Choice("", "Any status"), new("undecided", "Undecided"), new("approved", "Approved"), new("declined", "Declined") };
        _filling = true; StateBox.SelectedIndex = 1; _filling = false;
        Loaded += (_, _) => PasswordBox.Focus();
        Closed += (_, _) => _api?.Dispose();
    }

    ApiClient Api => _api ?? throw new ApiException("Sign in first.", true);
    void Say(string text) => StatusText.Text = text;

    async Task Try(Func<Task> work)
    {
        try { await work(); }
        catch (ApiException e) when (e.SignedOut) { SignOut(); LoginError.Text = "Your session ended. Sign in again."; }
        catch (ApiException e) { Say(e.Message); }
    }

    // ---- sign in ----
    async void Login_Click(object s, RoutedEventArgs e)
    {
        LoginError.Text = "";
        LoginButton.IsEnabled = false;
        ApiClient? api = null;
        try
        {
            api = new ApiClient(ServerBox.Text);
            var r = await api.SignInAsync(PasswordBox.Password);
            _api = api;
            PasswordBox.Clear();
            LoginPanel.Visibility = Visibility.Collapsed;
            MainPanel.Visibility = Visibility.Visible;
            Say(r.MustChangePassword ? "You are using the generated password. Set your own under Settings." : "");
            Nav.SelectedIndex = -1;
            Nav.SelectedIndex = 0;
            _poll.Start();
        }
        catch (ApiException x) { api?.Dispose(); LoginError.Text = x.Message; }
        finally { LoginButton.IsEnabled = true; }
    }
    async void Logout_Click(object s, RoutedEventArgs e) { try { await Api.DoAsync(HttpMethod.Post, "logout"); } catch (ApiException) { } SignOut(); }
    void SignOut()
    {
        _poll.Stop();
        _api?.Dispose(); _api = null;
        MainPanel.Visibility = Visibility.Collapsed;
        LoginPanel.Visibility = Visibility.Visible;
        LoginError.Text = "";
        PasswordBox.Focus();
    }

    // ---- navigation and sync progress ----
    async void Nav_Changed(object s, SelectionChangedEventArgs e)
    {
        if (Nav.SelectedIndex < 0) return;
        Pages.SelectedIndex = Nav.SelectedIndex;
        await Try(LoadPageAsync);
    }
    Task LoadPageAsync() => (Page)Nav.SelectedIndex switch
    {
        Page.Overview => LoadOverviewAsync(), Page.Updates => LoadFiltersAsync(), Page.Computers => LoadComputersAsync(), Page.Products => LoadProductsAsync(),
        Page.Groups => LoadGroupsAsync(), Page.Sync => LoadSyncAsync(), _ => Task.CompletedTask,
    };
    async Task PollAsync()
    {
        _poll.Stop();
        await Try(async () => ShowSync((await Api.GetAsync<SyncView>("sync")).Status));
        if (_api is not null) _poll.Start();
    }
    void ShowSync(SyncStatus s)
    {
        SyncProgress.Visibility = s.Running ? Visibility.Visible : Visibility.Hidden;
        SyncProgress.IsIndeterminate = s.Total == 0;
        SyncProgress.Maximum = Math.Max(1, s.Total);
        SyncProgress.Value = s.Done;
        SyncButton.IsEnabled = !s.Running;
        StopButton.IsEnabled = s.Running;
        if (s.Running) Say(s.Total > 0 ? $"Syncing {s.Stage.ToLowerInvariant()}: {s.Done:N0} of {s.Total:N0}" : $"Syncing: {s.Stage.ToLowerInvariant()}");
        else if (_wasRunning)
        {
            Say("Sync finished.");
            if ((Page)Nav.SelectedIndex is Page.Overview or Page.Sync) _ = Try(LoadPageAsync);
        }
        _wasRunning = s.Running;
        _poll.Interval = TimeSpan.FromSeconds(s.Running ? 1.5 : 8);
    }
    async Task StartSyncAsync()
    {
        await Api.DoAsync(HttpMethod.Post, "sync");
        ShowSync(new SyncStatus(true, "Connecting", 0, 0));
        _poll.Stop(); _poll.Start();
    }

    // ---- overview ----
    async Task LoadOverviewAsync()
    {
        var o = await Api.GetAsync<Overview>("overview");
        SetupNote.Text = o.Products > 0 && o.Classifications > 0 ? "" : o.LastSync?.Result == "succeeded"
            ? "Next step: open Products and choose what to sync." : "Next step: open Sync and run a first sync to get the product list. No update files are downloaded.";
        SetupNote.Visibility = SetupNote.Text == "" ? Visibility.Collapsed : Visibility.Visible;
        FigUndecided.Text = o.Undecided.ToString("N0"); FigApproved.Text = o.Approved.ToString("N0");
        FigDeclined.Text = o.Declined.ToString("N0"); FigTotal.Text = o.Updates.ToString("N0");
        LastSync.Text = o.LastSync is { } l ? $"Last sync {l.Result}, {Format.Time(l.Finished ?? l.Started)}" : "No sync has run yet";
        ReviewGrid.ItemsSource = o.NeedsReview.Select(u => new UpdateItem(u)).ToList();
    }
    void Review_Open(object s, MouseButtonEventArgs e)
    {
        if (ReviewGrid.SelectedItem is not UpdateItem u) return;
        _shown = u.Id;
        _filling = true; SearchBox.Text = ""; StateBox.SelectedIndex = 1; ClassBox.SelectedIndex = ProductBox.SelectedIndex = 0; CurrentBox.IsChecked = true; _filling = false;
        _page = 1;
        Nav.SelectedIndex = (int)Page.Updates;
    }

    // ---- updates ----
    static string Value(ComboBox b) => (b.SelectedItem as Choice)?.Value ?? "";
    async Task LoadFiltersAsync()
    {
        var categories = await Api.GetAsync<List<Category>>("categories");
        var groups = await Api.GetAsync<List<Group>>("groups");
        _filling = true;
        Fill(ClassBox, "All classifications", categories.Where(c => c.Selected && c.Type != "Product"));
        Fill(ProductBox, "All products", categories.Where(c => c.Selected && c.Type == "Product"));
        var group = (GroupBox.SelectedItem as Group)?.Id;
        GroupBox.ItemsSource = groups;
        GroupBox.SelectedItem = groups.FirstOrDefault(g => g.Id == group) ?? groups[0];
        _filling = false;
        await LoadUpdatesAsync();
    }
    static void Fill(ComboBox box, string all, IEnumerable<Category> items)
    {
        var old = Value(box);
        List<Choice> choices = [new("", all), .. items.Select(c => new Choice(c.Id, c.Title))];
        box.ItemsSource = choices;
        box.SelectedItem = choices.FirstOrDefault(c => c.Value == old) ?? choices[0];
    }
    async Task LoadUpdatesAsync()
    {
        int mine = ++_query;
        var keep = UpdateGrid.SelectedItems.Cast<UpdateItem>().Select(u => u.Id).ToHashSet();
        if (_shown is not null) keep.Add(_shown);
        var p = await Api.GetAsync<UpdatePage>($"updates?q={Uri.EscapeDataString(SearchBox.Text)}&state={Value(StateBox)}&classification={Value(ClassBox)}&product={Value(ProductBox)}&current={(CurrentBox.IsChecked == true ? "true" : "false")}&page={_page}");
        if (mine != _query) return;
        var items = p.Items.Select(u => new UpdateItem(u)).ToList();
        UpdateGrid.ItemsSource = items;
        foreach (var i in items.Where(i => keep.Contains(i.Id))) UpdateGrid.SelectedItems.Add(i);
        int pages = Math.Max(1, (p.Total + p.PageSize - 1) / p.PageSize);
        PageText.Text = p.Total == 0 ? "No updates match" : $"{p.Total:N0} updates, page {_page} of {pages:N0}";
        PrevButton.IsEnabled = _page > 1; NextButton.IsEnabled = _page < pages;
        ShowSelection();
    }
    void Search_Changed(object s, TextChangedEventArgs e) { if (_filling || _api is null) return; _page = 1; _search.Stop(); _search.Start(); }
    async void Filter_Changed(object s, RoutedEventArgs e) { if (_filling || _api is null) return; _page = 1; await Try(LoadUpdatesAsync); }
    async void Page_Click(object s, RoutedEventArgs e) { _page += int.Parse((string)((Button)s).Tag); _shown = null; UpdateGrid.UnselectAll(); await Try(LoadUpdatesAsync); }

    void ShowSelection()
    {
        int n = UpdateGrid.SelectedItems.Count;
        SelectionText.Text = n == 0 ? "Select updates to decide on them" : $"{n} selected";
        ApproveButton.IsEnabled = DeclineButton.IsEnabled = RestoreButton.IsEnabled = n > 0;
        if (n == 0) { DetailPanel.Visibility = Visibility.Hidden; _shown = null; }
    }
    async void Update_Selected(object s, SelectionChangedEventArgs e)
    {
        ShowSelection();
        if (UpdateGrid.SelectedItem is UpdateItem u) await Try(() => LoadDetailAsync(u.Id));
    }
    async Task LoadDetailAsync(string id)
    {
        int mine = ++_detail;
        var d = await Api.GetAsync<UpdateDetail>("updates/" + Uri.EscapeDataString(id));
        if (mine != _detail) return;
        _shown = id;
        var u = d.Update;
        var facts = string.Join("  |  ", new[] { u.Kb is null ? null : "KB" + u.Kb, u.Severity, "Released " + Format.Date(u.Created), "Revision " + u.Revision }.Where(x => x is not null));
        var lines = new List<string> { u.Title, facts, "" };
        if (d.Description is not null) lines.AddRange([d.Description, ""]);
        if (d.MoreInfoUrl is not null) lines.AddRange(["More information: " + d.MoreInfoUrl, ""]);
        void Section(string title, IEnumerable<string> items) { var l = items.ToList(); if (l.Count > 0) lines.AddRange([title, .. l.Select(i => "    " + i), ""]); }
        Section("Computers", d.Computers.Select(c => $"{c.Count:N0} {c.Status switch { "needed" => "need it", "downloaded" => "downloaded it", "installed" => "installed it", "restart" => "need a restart", _ => c.Status }}"));
        foreach (var n in d.NotOffered) Section($"Approved, but not offered to {n.Count:N0} {(n.Count == 1 ? "computer" : "computers")}", [n.Reason, string.Join(", ", n.Computers) + (n.Count > n.Computers.Count ? ", ..." : "")]);
        Section("Superseded by", d.SupersededBy);
        Section("Products", d.Products);
        Section("Files", d.Files.Select(f => $"{f.Name}  {Format.Size(f.Size)}"));
        DetailText.Text = string.Join(Environment.NewLine, lines);
        DetailText.ScrollToHome();
        DetailGroups.ItemsSource = d.Groups.Select(g => new GroupCheck(g)).ToList();
        DetailPanel.Visibility = Visibility.Visible;
    }
    async void Decide_Click(object s, RoutedEventArgs e)
    {
        var action = (string)((Button)s).Tag;
        var ids = UpdateGrid.SelectedItems.Cast<UpdateItem>().Select(u => u.Id).ToList();
        if (ids.Count == 0) return;
        await Try(async () =>
        {
            var r = await Api.SendAsync<Changed>(HttpMethod.Post, "decisions", new DecisionRequest(ids, action, action == "approve" ? (GroupBox.SelectedItem as Group)?.Id : null));
            Say($"{r.Count:N0} {(r.Count == 1 ? "update" : "updates")} {action switch { "approve" => "approved", "decline" => "declined", _ => "restored" }}.");
            await LoadUpdatesAsync();
        });
    }
    async void GroupCheck_Click(object s, RoutedEventArgs e)
    {
        if (((FrameworkElement)s).DataContext is not GroupCheck g || _shown is not { } id) return;
        await Try(async () =>
        {
            await Api.DoAsync(HttpMethod.Post, "decisions", new DecisionRequest([id], g.Approved ? "approve" : "unapprove", g.Id));
            await LoadUpdatesAsync();
        });
    }

    // ---- computers ----
    async Task LoadComputersAsync()
    {
        var computers = await Api.GetAsync<List<Computer>>("computers");
        var groups = await Api.GetAsync<List<Group>>("groups");
        ComputerGrid.ItemsSource = computers.Select(c => new ComputerItem(c)).ToList();
        MoveBox.ItemsSource = groups;
        MoveBox.SelectedIndex = 0;
        ComputerNote.Text = computers.Count == 0 ? "No computer has contacted this server yet. The README explains how to point one here." : $"{computers.Count:N0} {(computers.Count == 1 ? "computer" : "computers")}";
    }
    List<string> SelectedComputers() => [.. ComputerGrid.SelectedItems.Cast<ComputerItem>().Select(c => c.Id)];
    async void MoveComputers_Click(object s, RoutedEventArgs e)
    {
        if (SelectedComputers() is not { Count: > 0 } ids || MoveBox.SelectedItem is not Group g) { Say("Select computers first."); return; }
        await Try(async () => { var r = await Api.SendAsync<Changed>(HttpMethod.Post, "computers/move", new MoveRequest(ids, g.Id)); Say($"{r.Count:N0} moved to {g.Name}."); await LoadComputersAsync(); });
    }
    async void RemoveComputers_Click(object s, RoutedEventArgs e)
    {
        if (SelectedComputers() is not { Count: > 0 } ids) { Say("Select computers first."); return; }
        await Try(async () =>
        {
            foreach (var id in ids) await Api.DoAsync(HttpMethod.Delete, "computers/" + Uri.EscapeDataString(id));
            Say("Removed. A computer that still uses this server will come back at its next scan.");
            await LoadComputersAsync();
        });
    }

    // ---- products ----
    async Task LoadProductsAsync()
    {
        var all = await Api.GetAsync<List<Category>>("categories");
        _classes = [.. all.Where(c => c.Type != "Product").Select(CheckNode.Leaf)];
        _families = [.. all.Where(c => c.Type == "Product").GroupBy(c => c.ParentTitle ?? "Other").Select(g => CheckNode.Family(g.Key, g.Select(CheckNode.Leaf)))];
        ClassList.ItemsSource = _classes;
        ScopeNote.Text = all.Count == 0 ? "Run a first sync to download the product list." : "Only what you choose here is synced. Start small: some products have tens of thousands of entries.";
        FilterProducts();
    }
    void FilterProducts() => ProductTree.ItemsSource = ProductSearch.Text.Trim() is { Length: > 0 } t ? _families.Select(f => f.Matching(t)).OfType<CheckNode>().ToList() : _families;
    void ProductSearch_Changed(object s, TextChangedEventArgs e) => FilterProducts();
    async Task SaveScopeAsync()
    {
        if (_classes.Count == 0) { Say("Run a first sync to download the product list."); return; }
        var ids = _classes.Concat(_families.SelectMany(f => f.Children)).Where(n => n.Checked == true).Select(n => n.Id!).ToList();
        await Api.DoAsync(HttpMethod.Put, "scope", new ScopeRequest(ids));
        Say("Choices saved.");
    }
    async void ScopeSave_Click(object s, RoutedEventArgs e) => await Try(SaveScopeAsync);
    async void ScopeSync_Click(object s, RoutedEventArgs e) => await Try(async () => { await SaveScopeAsync(); await StartSyncAsync(); });

    // ---- groups ----
    async Task LoadGroupsAsync() => GroupGrid.ItemsSource = await Api.GetAsync<List<Group>>("groups");
    async void AddGroup_Click(object s, RoutedEventArgs e) => await Try(async () =>
    { await Api.DoAsync(HttpMethod.Post, "groups", new NewGroup(GroupName.Text)); GroupName.Clear(); await LoadGroupsAsync(); });
    async void DeleteGroup_Click(object s, RoutedEventArgs e)
    {
        if (GroupGrid.SelectedItem is not Group g) { Say("Select a group first."); return; }
        if (g.BuiltIn) { Say("The built-in group cannot be deleted."); return; }
        if (MessageBox.Show(this, $"Delete the group \"{g.Name}\" and its {g.Approvals:N0} approvals?", "Tidegate", MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK) return;
        await Try(async () => { await Api.DoAsync(HttpMethod.Delete, "groups/" + g.Id); await LoadGroupsAsync(); });
    }

    // ---- sync ----
    async Task LoadSyncAsync()
    {
        var v = await Api.GetAsync<SyncView>("sync");
        RunGrid.ItemsSource = v.History.Select(r => new RunItem(r)).ToList();
        int offset = DateTime.Today.ToUniversalTime().Hour;
        List<Choice> hours = [new("", "Off"), .. Enumerable.Range(0, 24).Select(i => (i + offset) % 24)
            .Select(u => new Choice(u.ToString(), DateTime.SpecifyKind(DateTime.UtcNow.Date.AddHours(u), DateTimeKind.Utc).ToLocalTime().ToString("t")))];
        _filling = true;
        HourBox.ItemsSource = hours;
        HourBox.SelectedItem = hours.FirstOrDefault(h => h.Value == (v.DailyHourUtc?.ToString() ?? ""));
        _filling = false;
        ShowSync(v.Status);
    }
    async void Sync_Click(object s, RoutedEventArgs e) => await Try(async () => { await StartSyncAsync(); await LoadSyncAsync(); });
    async void Stop_Click(object s, RoutedEventArgs e) => await Try(() => Api.DoAsync(HttpMethod.Delete, "sync"));
    async void Hour_Changed(object s, SelectionChangedEventArgs e)
    {
        if (_filling || HourBox.SelectedItem is not Choice c) return;
        await Try(async () => { await Api.DoAsync(HttpMethod.Put, "schedule", new ScheduleRequest(c.Value == "" ? null : int.Parse(c.Value))); Say("Schedule saved."); });
    }

    // ---- settings ----
    async void Password_Click(object s, RoutedEventArgs e)
    {
        if (NewPassword.Password != NewPassword2.Password) { Say("The new passwords do not match."); return; }
        await Try(async () =>
        {
            await Api.DoAsync(HttpMethod.Post, "password", new PasswordChange(OldPassword.Password, NewPassword.Password));
            OldPassword.Clear(); NewPassword.Clear(); NewPassword2.Clear();
            Say("Password changed. Other sessions were signed out.");
        });
    }
}
