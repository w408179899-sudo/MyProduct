using Wow.Core.Accounts;
using Wow.Core.Localization;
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
    private readonly Button _refreshMonsters = Button(UiText.Get("刷新当前怪物"), "refreshCurrentMonsters", primary: true);
    private readonly Button _addMonsterFilter = Button(UiText.Get("添加到过滤"), "addMonsterFilter");
    private readonly Button _addMonsterPriority = Button(UiText.Get("加入击杀优先级"), "addMonsterPriority");
    private readonly Label _monsterStatus = Caption(UiText.Get("等待刷新"));
    private readonly Label _priorityPath = Caption("");
    private readonly ListBox _excludedMonsters = MonsterList("monsterFilters", SelectionMode.MultiExtended);
    private readonly TextBox _filterKeyword = new()
    {
        Name = "monsterFilterKeyword", Width = 166, BackColor = SettingsPalette.Input,
        PlaceholderText = UiText.Get("搜索名单或输入关键字")
    };
    private readonly Button _addKeyword = Button(UiText.Get("添加关键字"), "addMonsterKeyword");
    private string[] _allMonsterFilters = [];
    private readonly ListBox _monsterPriorities = MonsterList("monsterKillPriorities", SelectionMode.One);
    private Button[] _priorityActions = [];
    private Button[] _filterActions = [];
    private SharedRoute? _priorityRoute;
    private CancellationTokenSource? _monsterRefresh;
    private int _monsterRulesVersion;
    private bool _monsterRulesLoaded;

    private void PopulateTargetsPage(TabPage page)
    {
        _monsterStatus.Name = "currentMonsterStatus";
        _priorityPath.Name = "monsterPriorityPath";
        var content = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2, Padding = new Padding(10) };
        content.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        content.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        var header = Row(Caption(UiText.Get("当前怪物")), _currentMonsters, _refreshMonsters, _addMonsterFilter, _addMonsterPriority);
        content.Controls.Add(SettingsLayout.Section(UiText.Get("查找要设置的怪物"), header, _monsterStatus), 0, 0);

        _filterActions =
        [
            MonsterButton(UiText.Get("移除"), "removeMonsterFilter", () =>
            {
                var selected = _excludedMonsters.SelectedItems.Cast<string>().ToHashSet(MonsterSelection.Names);
                return SaveFiltersAsync(_allMonsterFilters.Where(name => !selected.Contains(name)).ToArray());
            }),
            MonsterButton(UiText.Get("清空"), "clearMonsterFilters", () => SaveFiltersAsync([]))
        ];
        _priorityActions =
        [
            MonsterButton(UiText.Get("上移"), "moveMonsterPriorityUp", () => MovePriorityAsync(-1)),
            MonsterButton(UiText.Get("下移"), "moveMonsterPriorityDown", () => MovePriorityAsync(1)),
            MonsterButton(UiText.Get("移除"), "removeMonsterPriority", RemovePriorityAsync),
            MonsterButton(UiText.Get("清空"), "clearMonsterPriorities", () => SavePrioritiesAsync([]))
        ];
        var lists = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1 };
        lists.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        lists.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        var filterHeader = Row(SettingsLayout.Heading(UiText.Get("已过滤怪物（全账号共享）")), _filterKeyword, _addKeyword);
        lists.Controls.Add(MonsterListPanel(filterHeader, _excludedMonsters, _filterActions,
            Caption(UiText.Get("输入可搜索名单。添加 *科多兽* 后，名字含“科多兽”的怪物都会被过滤。"))), 0, 0);
        lists.Controls.Add(MonsterListPanel(SettingsLayout.Heading(UiText.Get("怪物击杀优先级")), _monsterPriorities, _priorityActions, _priorityPath,
            Caption(UiText.Get("越靠上越先打，名单内没有可打的怪物时再选其他怪物。"))), 1, 0);
        content.Controls.Add(lists, 0, 1);
        page.Controls.Add(content);

        _refreshMonsters.Click += async (_, _) => await RefreshCurrentMonstersAsync();
        _currentMonsters.SelectedIndexChanged += (_, _) =>
        {
            UpdateMonsterActions();
            if (_monsterRulesLoaded && _monsterRefresh is null) ShowMonsterSummary();
        };
        _excludedMonsters.SelectedIndexChanged += (_, _) => UpdateMonsterActions();
        _filterKeyword.TextChanged += (_, _) => RefreshFilterView();
        _addKeyword.Click += async (_, _) => await EditMonsterRulesAsync(async () =>
        {
            var keyword = FilterKeyword;
            if (keyword.Length == 0) return;
            var rule = $"*{keyword}*";
            var index = Array.FindIndex(_allMonsterFilters, entry => MonsterSelection.Names.Equals(entry, rule));
            if (index >= 0) RefreshFilterView(index);
            else await SaveFiltersAsync([.. _allMonsterFilters, rule], _allMonsterFilters.Length);
        });
        _monsterPriorities.SelectedIndexChanged += (_, _) => UpdateMonsterActions();
        _addMonsterFilter.Click += async (_, _) => await EditMonsterRulesAsync(() => AddMonsterAsync(_excludedMonsters, SaveFiltersAsync));
        _addMonsterPriority.Click += async (_, _) => await EditMonsterRulesAsync(() => AddMonsterAsync(_monsterPriorities, SavePrioritiesAsync));
        page.VisibleChanged += async (_, _) => { if (page.Visible) await LoadMonsterRulesAsync(); };
        UpdateMonsterActions();
    }

    private string FilterKeyword => _filterKeyword.Text.Trim().Trim('*').Trim();

    private void SetMonsterFilters(IReadOnlyList<string> items, int selected = -1)
    {
        _allMonsterFilters = items.ToArray();
        RefreshFilterView(selected);
    }

    private void RefreshFilterView(int selected = -1)
    {
        var keyword = FilterKeyword;
        var visible = keyword.Length == 0 ? _allMonsterFilters :
            _allMonsterFilters.Where(entry => entry.Contains(keyword, StringComparison.OrdinalIgnoreCase)).ToArray();
        var index = selected < 0 ? -1 :
            Array.FindIndex(visible, entry => MonsterSelection.Names.Equals(entry, _allMonsterFilters[selected]));
        FillMonsterList(_excludedMonsters, visible, index);
        UpdateMonsterActions();
    }

    private static Control MonsterListPanel(Control title, ListBox list, Button[] actions, params Label[] captions)
    {
        var panel = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 4, Margin = new Padding(0, 0, 8, 0) };
        panel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        panel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        panel.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        panel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        panel.Controls.Add(title, 0, 0);
        panel.Controls.Add(SettingsLayout.Column(Padding.Empty, captions), 0, 1);
        panel.Controls.Add(list, 0, 2);
        panel.Controls.Add(Row(actions), 0, 3);
        return DesktopTheme.Card(panel, SettingsPalette.Surface, new Padding(12, 10, 12, 8));
    }

    private async Task LoadMonsterRulesAsync()
    {
        var version = ++_monsterRulesVersion;
        var path = CurrentReviveRoute.Name;
        _monsterRulesLoaded = false;
        UpdateMonsterActions();
        try
        {
            if (_settings.PortableRules is { } portable)
            {
                _priorityRoute = null;
                SetMonsterFilters(portable.ExcludedMonsters ?? []);
                FillMonsterList(_monsterPriorities, portable.RevivePriorities ?? []);
                _priorityPath.Text = UiText.Get("保存在当前方案");
                _monsterRulesLoaded = true;
                return;
            }
            var (route, names) = await Task.Run(() => (_monsterRoutes?.Load().SingleOrDefault(item => MonsterSelection.Names.Equals(item.Name, path)),
                _monsterFilters?.Load() ?? []));
            if (IsDisposed || version != _monsterRulesVersion) return;
            _priorityRoute = route;
            SetMonsterFilters(names);
            FillMonsterList(_monsterPriorities, route?.MonsterKillPriorities ?? _settings.UnboundMonsterPriorities ?? []);
            _priorityPath.Text = route is not null ? UiText.Format("绑定复活路径 · {0}", route.Name)
                : UiText.Get("未绑定复活路径，点击「保存账号设置」保存此名单。");
            _monsterRulesLoaded = true;
            if (_currentMonsters.Items.Count != 0 && _monsterRefresh is null) ShowMonsterSummary();
        }
        catch (Exception error) when (AccountEditDialogs.IsSetupError(error))
        {
            if (!IsDisposed && version == _monsterRulesVersion) _monsterStatus.Text = UiText.Get(error.Message);
        }
        finally
        {
            if (!IsDisposed && version == _monsterRulesVersion)
            {
                UpdateMonsterActions();
            }
        }
    }

    private async Task RefreshCurrentMonstersAsync()
    {
        if (_readMonsters is null || _monsterRefresh is not null) return;
        using var request = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        _monsterRefresh = request;
        _monsterStatus.Text = UiText.Get("正在刷新当前怪物…");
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
            if (!IsDisposed && !Disposing) _monsterStatus.Text = UiText.Get("刷新等待超时，可再次刷新。");
        }
        catch (Exception error) when (AccountEditDialogs.IsSetupError(error))
        {
            if (!IsDisposed && !Disposing) _monsterStatus.Text = UiText.Get(error.Message);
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
        if (_currentMonsters.SelectedItem is string selected && priorities.Contains(selected, MonsterSelection.Names)
            && new MonsterExclusions(_allMonsterFilters).Contains(selected))
        {
            _monsterStatus.Text = UiText.Format("「{0}」已被过滤，需从左侧过滤名单移除后才会优先攻击。", selected);
            return;
        }
        var first = priorities.Length == 0 ? null
            : MonsterSelection.OrderEligible(names, _allMonsterFilters, priorities).FirstOrDefault();
        _monsterStatus.Text = first is null
            ? UiText.Format("已刷新 {0} 种怪物候选", names.Length)
            : UiText.Format("已刷新 {0} 种怪物候选 · 名单首选 {1}", names.Length, first);
    }

    private Task AddMonsterAsync(ListBox list, Func<string[], int, Task> save)
    {
        if (_currentMonsters.SelectedItem is not string name) return Task.CompletedTask;
        if (list == _excludedMonsters) _filterKeyword.Clear();
        var items = list == _excludedMonsters ? _allMonsterFilters : ListNames(list);
        var index = Array.FindIndex(items, item => MonsterSelection.Names.Equals(item, name));
        if (index >= 0) { list.SelectedIndex = index; return Task.CompletedTask; }
        return save([.. items, name], items.Length);
    }

    private async Task SaveFiltersAsync(string[] names, int selected = -1)
    {
        if (_settings.PortableRules is { } portable)
        {
            var normalized = MonsterSelection.NormalizeNames(names);
            _settings = _settings with { PortableRules = portable with { ExcludedMonsters = normalized } };
            SetMonsterFilters(normalized, selected);
            ShowMonsterSummary();
            UpdateMonsterActions();
            MarkDirty();
            return;
        }
        if (_monsterFilters is null) return;
        var previous = _allMonsterFilters;
        _monsterStatus.Text = UiText.Get("正在保存怪物过滤…");
        var persisted = await Task.Run(() => _monsterFilters.Save(previous, names));
        SetMonsterFilters(persisted, selected);
        ShowMonsterSummary();
        UpdateMonsterActions();
    }

    private async Task SavePrioritiesAsync(string[] names, int selected = -1)
    {
        if (_settings.PortableRules is not null || _priorityRoute is null)
        {
            var normalized = MonsterSelection.NormalizeNames(names);
            _settings = _settings.PortableRules is { } portable
                ? _settings with { PortableRules = portable with { RevivePriorities = normalized } }
                : _settings with { UnboundMonsterPriorities = normalized };
            FillMonsterList(_monsterPriorities, normalized, selected);
            ShowMonsterSummary();
            UpdateMonsterActions();
            MarkDirty();
            return;
        }
        if (_monsterRoutes is null) return;
        var path = _priorityRoute.Name;
        var previous = ListNames(_monsterPriorities);
        _monsterStatus.Text = UiText.Get("正在保存击杀优先级…");
        var persisted = await Task.Run(() => _monsterRoutes.SaveMonsterKillPriorities(path, previous, names));
        FillMonsterList(_monsterPriorities, persisted, selected);
        ShowMonsterSummary();
        UpdateMonsterActions();
    }

    private Task MovePriorityAsync(int direction)
    {
        var items = ListNames(_monsterPriorities);
        var from = _monsterPriorities.SelectedIndex;
        var to = from + direction;
        if (from < 0 || to < 0 || to >= items.Length) return Task.CompletedTask;
        (items[from], items[to]) = (items[to], items[from]);
        return SavePrioritiesAsync(items, to);
    }

    private Task RemovePriorityAsync()
    {
        var items = ListNames(_monsterPriorities).ToList();
        var index = _monsterPriorities.SelectedIndex;
        if (index < 0) return Task.CompletedTask;
        items.RemoveAt(index);
        return SavePrioritiesAsync(items.ToArray(), Math.Min(index, items.Count - 1));
    }

    private void UpdateMonsterActions()
    {
        _refreshMonsters.Enabled = _readMonsters is not null && _monsterRefresh is null;
        var chosen = _currentMonsters.SelectedIndex >= 0 && _monsterRefresh is null;
        var canFilter = _monsterRulesLoaded && (_monsterFilters is not null || _settings.PortableRules is not null);
        _addMonsterFilter.Enabled = chosen && canFilter;
        _addKeyword.Enabled = canFilter && FilterKeyword.Length > 0;
        _addMonsterPriority.Enabled = chosen && _monsterRulesLoaded;
        _filterActions[0].Enabled = canFilter && _excludedMonsters.SelectedItems.Count != 0;
        _filterActions[1].Enabled = canFilter && FilterKeyword.Length == 0 && _excludedMonsters.Items.Count != 0;
        var priorityIndex = _monsterPriorities.SelectedIndex;
        _priorityActions[0].Enabled = _monsterRulesLoaded && priorityIndex > 0;
        _priorityActions[1].Enabled = _monsterRulesLoaded && priorityIndex >= 0 && priorityIndex < _monsterPriorities.Items.Count - 1;
        _priorityActions[2].Enabled = _monsterRulesLoaded && priorityIndex >= 0;
        _priorityActions[3].Enabled = _monsterRulesLoaded && _monsterPriorities.Items.Count != 0;
    }

    private Button MonsterButton(string text, string name, Func<Task> action)
    {
        var button = Button(text, name);
        button.MinimumSize = new Size(45, 29);
        button.Padding = new Padding(4, 0, 4, 0);
        button.Margin = new Padding(2, 3, 3, 3);
        button.Click += async (_, _) => await EditMonsterRulesAsync(action);
        return button;
    }

    private Task EditMonsterRulesAsync(Func<Task> action) => EditSettingsAsync(async () =>
    {
        if (!_monsterRulesLoaded) return;
        try { await action(); }
        catch (Exception error) when (AccountEditDialogs.IsSetupError(error))
        {
            await LoadMonsterRulesAsync();
            _monsterStatus.Text = UiText.Get(error.Message);
        }
    });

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
