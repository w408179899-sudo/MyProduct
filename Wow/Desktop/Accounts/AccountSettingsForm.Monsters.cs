using Wow.Core.Accounts;
using Wow.Core.Paths;
using Wow.Desktop.Shared;

namespace Wow.Desktop.Accounts;

internal sealed partial class AccountSettingsForm
{
    private readonly ISharedRouteStore? _monsterRoutes;
    private readonly ISharedMonsterFilters? _monsterFilters;
    private readonly Func<CancellationToken, Task<NearbyMonster[]>>? _readMonsters;
    private readonly ComboBox _currentMonsters = new()
    {
        Name = "currentMonsters", Width = 224, DropDownStyle = ComboBoxStyle.DropDownList, BackColor = SettingsPalette.Input
    };
    private readonly Button _refreshMonsters = Button("刷新当前怪物", "refreshCurrentMonsters", primary: true);
    private readonly Button _addMonsterFilter = Button("添加到过滤", "addMonsterFilter");
    private readonly Button _addMonsterPriority = Button("加入击杀优先级", "addMonsterPriority");
    private readonly Label _monsterStatus = Caption("等待刷新");
    private readonly Label _priorityPath = Caption("");
    private readonly ListBox _excludedMonsters = MonsterList("monsterFilters", SelectionMode.MultiExtended);
    private readonly ListBox _monsterPriorities = MonsterList("monsterKillPriorities", SelectionMode.One);
    private Button[] _priorityActions = [];
    private Button[] _filterActions = [];
    private SharedRoute? _priorityRoute;
    private CancellationTokenSource? _monsterRefresh;

    private TabPage CreateTargetsPage()
    {
        var page = Page("打哪些怪", "targetSettingsPage");
        _monsterStatus.Name = "currentMonsterStatus";
        var content = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2, Padding = new Padding(10) };
        content.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        content.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        var header = Row(Caption("当前怪物"), _currentMonsters, _refreshMonsters, _addMonsterFilter, _addMonsterPriority);
        var top = new TableLayoutPanel { Dock = DockStyle.Top, ColumnCount = 1, RowCount = 2, AutoSize = true,
            BackColor = SettingsPalette.Input, Padding = new Padding(6) };
        top.Controls.Add(header, 0, 0);
        top.Controls.Add(_monsterStatus, 0, 1);
        var topCard = DesktopTheme.Card(top, SettingsPalette.Input, new Padding(4, 3, 4, 5));
        topCard.AutoSize = true;
        topCard.AutoSizeMode = AutoSizeMode.GrowAndShrink;
        content.Controls.Add(topCard, 0, 0);

        _filterActions =
        [
            MonsterButton("移除", "removeMonsterFilter", () =>
            {
                var selected = _excludedMonsters.SelectedItems.Cast<string>().ToHashSet(MonsterSelection.Names);
                SaveFilters(ListNames(_excludedMonsters).Where(name => !selected.Contains(name)).ToArray());
            }),
            MonsterButton("清空", "clearMonsterFilters", () => SaveFilters([]))
        ];
        _priorityActions =
        [
            MonsterButton("上移", "moveMonsterPriorityUp", () => MovePriority(-1)),
            MonsterButton("下移", "moveMonsterPriorityDown", () => MovePriority(1)),
            MonsterButton("移除", "removeMonsterPriority", RemovePriority),
            MonsterButton("清空", "clearMonsterPriorities", () => SavePriorities([]))
        ];
        var lists = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1 };
        lists.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        lists.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        lists.Controls.Add(MonsterListPanel("已过滤怪物（全账号共享）", _excludedMonsters, _filterActions,
            Caption("名单中的怪物会被排除。")), 0, 0);
        lists.Controls.Add(MonsterListPanel("怪物击杀优先级", _monsterPriorities, _priorityActions, _priorityPath,
            Caption("越靠上越先打，名单内没有可打的怪物时再选其他怪物。")), 1, 0);
        content.Controls.Add(lists, 0, 1);
        page.Controls.Add(content);

        _refreshMonsters.Click += async (_, _) => await RefreshCurrentMonstersAsync();
        _currentMonsters.SelectedIndexChanged += (_, _) => UpdateMonsterActions();
        _excludedMonsters.SelectedIndexChanged += (_, _) => UpdateMonsterActions();
        _monsterPriorities.SelectedIndexChanged += (_, _) => UpdateMonsterActions();
        _addMonsterFilter.Click += (_, _) => EditMonsterRules(() => AddMonster(_excludedMonsters, SaveFilters));
        _addMonsterPriority.Click += (_, _) => EditMonsterRules(() => AddMonster(_monsterPriorities, SavePriorities));
        page.VisibleChanged += (_, _) => { if (page.Visible) EditMonsterRules(LoadMonsterRules); };
        UpdateMonsterActions();
        return page;
    }

    private static Control MonsterListPanel(string title, ListBox list, Button[] actions, params Label[] captions)
    {
        var panel = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3 };
        panel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        panel.RowStyles.Add(new RowStyle(SizeType.Absolute, 60));
        panel.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        panel.Controls.Add(Row([Caption(title), .. actions]), 0, 0);
        var description = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = captions.Length };
        for (var i = 0; i < captions.Length; i++)
        {
            description.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            description.Controls.Add(captions[i], 0, i);
        }
        panel.Controls.Add(description, 0, 1);
        panel.Controls.Add(DesktopTheme.Card(list, SettingsPalette.Surface, new Padding(3, 3, 3, 5)), 0, 2);
        return panel;
    }

    private void LoadMonsterRules()
    {
        var path = _reviveRoute.ReadSettings().Name;
        _priorityRoute = _monsterRoutes?.Load().SingleOrDefault(route => MonsterSelection.Names.Equals(route.Name, path));
        FillMonsterList(_excludedMonsters, _monsterFilters?.Load() ?? []);
        FillMonsterList(_monsterPriorities, _priorityRoute?.MonsterKillPriorities ?? []);
        _priorityPath.Text = _priorityRoute is { } route ? $"绑定复活路径 · {route.Name}" : "请选择已保存的复活路径";
        if (_currentMonsters.Items.Count != 0 && _monsterRefresh is null) ShowMonsterSummary();
        UpdateMonsterActions();
    }

    private async Task RefreshCurrentMonstersAsync()
    {
        if (_readMonsters is null || _monsterRefresh is not null) return;
        using var request = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        _monsterRefresh = request;
        _monsterStatus.Text = "正在刷新当前怪物…";
        UpdateMonsterActions();
        try
        {
            var monsters = await _readMonsters(request.Token);
            if (IsDisposed || Disposing) return;
            var previous = _currentMonsters.SelectedItem as string;
            var names = MonsterSelection.NormalizeNames(monsters.Select(monster => monster.Name));
            Array.Sort(names, StringComparer.CurrentCulture);
            FillCurrentMonsters(names, previous);
            ShowMonsterSummary();
        }
        catch (OperationCanceledException)
        {
            if (!IsDisposed && !Disposing) _monsterStatus.Text = "刷新等待超时，可再次刷新。";
        }
        catch (Exception error) when (AccountEditDialogs.IsSetupError(error))
        {
            if (!IsDisposed && !Disposing) _monsterStatus.Text = error.Message;
        }
        finally
        {
            _monsterRefresh = null;
            if (!IsDisposed && !Disposing) UpdateMonsterActions();
        }
    }

    private void FillCurrentMonsters(string[] names, string? previous)
    {
        _currentMonsters.BeginUpdate();
        try
        {
            _currentMonsters.Items.Clear();
            _currentMonsters.Items.AddRange(names);
            var selected = Array.FindIndex(names, name => MonsterSelection.Names.Equals(name, previous));
            if (names.Length != 0) _currentMonsters.SelectedIndex = Math.Max(0, selected);
        }
        finally { _currentMonsters.EndUpdate(); }
    }

    private void ShowMonsterSummary()
    {
        var names = _currentMonsters.Items.Cast<string>().ToArray();
        var priorities = ListNames(_monsterPriorities);
        var first = priorities.Length == 0 ? null
            : MonsterSelection.OrderEligible(names, ListNames(_excludedMonsters), priorities,
                MonsterSelection.NormalizeNames(_targetNames.Lines)).FirstOrDefault();
        _monsterStatus.Text = first is null
            ? $"已刷新 {names.Length} 种怪物候选"
            : $"已刷新 {names.Length} 种怪物候选 · 名单首选 {first}";
    }

    private void AddMonster(ListBox list, Action<string[], int> save)
    {
        if (_currentMonsters.SelectedItem is not string name) return;
        var items = ListNames(list);
        var index = Array.FindIndex(items, item => MonsterSelection.Names.Equals(item, name));
        if (index >= 0) { list.SelectedIndex = index; return; }
        save([.. items, name], items.Length);
    }

    private void SaveFilters(string[] names, int selected = -1)
    {
        if (_monsterFilters is null) return;
        var persisted = _monsterFilters.Save(ListNames(_excludedMonsters), names);
        FillMonsterList(_excludedMonsters, persisted, selected);
        ShowMonsterSummary();
        UpdateMonsterActions();
    }

    private void SavePriorities(string[] names, int selected = -1)
    {
        if (_monsterRoutes is null || _priorityRoute is null) return;
        var persisted = _monsterRoutes.SaveMonsterKillPriorities(_priorityRoute.Name, ListNames(_monsterPriorities), names);
        FillMonsterList(_monsterPriorities, persisted, selected);
        ShowMonsterSummary();
        UpdateMonsterActions();
    }

    private void MovePriority(int direction)
    {
        var items = ListNames(_monsterPriorities);
        var from = _monsterPriorities.SelectedIndex;
        var to = from + direction;
        if (from < 0 || to < 0 || to >= items.Length) return;
        (items[from], items[to]) = (items[to], items[from]);
        SavePriorities(items, to);
    }

    private void RemovePriority()
    {
        var items = ListNames(_monsterPriorities).ToList();
        var index = _monsterPriorities.SelectedIndex;
        if (index < 0) return;
        items.RemoveAt(index);
        SavePriorities(items.ToArray(), Math.Min(index, items.Count - 1));
    }

    private void UpdateMonsterActions()
    {
        _refreshMonsters.Enabled = _readMonsters is not null && _monsterRefresh is null;
        var chosen = _currentMonsters.SelectedIndex >= 0 && _monsterRefresh is null;
        _addMonsterFilter.Enabled = chosen && _monsterFilters is not null;
        var hasPath = _priorityRoute is not null;
        _addMonsterPriority.Enabled = chosen && hasPath;
        _filterActions[0].Enabled = _monsterFilters is not null && _excludedMonsters.SelectedItems.Count != 0;
        _filterActions[1].Enabled = _monsterFilters is not null && _excludedMonsters.Items.Count != 0;
        var priorityIndex = _monsterPriorities.SelectedIndex;
        _priorityActions[0].Enabled = hasPath && priorityIndex > 0;
        _priorityActions[1].Enabled = hasPath && priorityIndex >= 0 && priorityIndex < _monsterPriorities.Items.Count - 1;
        _priorityActions[2].Enabled = hasPath && priorityIndex >= 0;
        _priorityActions[3].Enabled = hasPath && _monsterPriorities.Items.Count != 0;
    }

    private Button MonsterButton(string text, string name, Action action)
    {
        var button = Button(text, name);
        button.MinimumSize = new Size(45, 29);
        button.Padding = new Padding(4, 0, 4, 0);
        button.Margin = new Padding(2, 3, 3, 3);
        button.Click += (_, _) => EditMonsterRules(action);
        return button;
    }

    private void EditMonsterRules(Action action)
    {
        try { action(); }
        catch (Exception error) when (AccountEditDialogs.IsSetupError(error))
        {
            if (action != LoadMonsterRules)
            {
                try { LoadMonsterRules(); }
                catch (Exception reload) when (AccountEditDialogs.IsSetupError(reload)) { }
            }
            _monsterStatus.Text = error.Message;
        }
    }

    private static ListBox MonsterList(string name, SelectionMode selection) => new()
    {
        Name = name, SelectionMode = selection, Dock = DockStyle.Fill, IntegralHeight = false, BackColor = SettingsPalette.Input
    };

    private static string[] ListNames(ListBox list) => list.Items.Cast<string>().ToArray();

    private static void FillMonsterList(ListBox list, IReadOnlyList<string> items, int selected = -1)
    {
        list.BeginUpdate();
        try
        {
            list.Items.Clear();
            list.Items.AddRange(items.ToArray());
            list.SelectedIndex = selected;
        }
        finally { list.EndUpdate(); }
    }
}
