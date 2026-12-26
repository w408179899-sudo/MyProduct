using Wow.Core.Localization;
using Wow.Core.Skills;
using Wow.Desktop.Shared;

namespace Wow.Desktop.Accounts;

internal sealed partial class AccountSettingsForm
{
    private readonly Func<CancellationToken, Task<SkillCatalog>>? _readSkills;
    private readonly ComboBox _skillMode = new()
    {
        Name = "skillSelectionMode", DropDownStyle = ComboBoxStyle.DropDownList, Width = 158
    };
    private readonly ListBox _skillDisabled = new() { Name = "disabledSkillList", Dock = DockStyle.Fill, FormattingEnabled = true };
    private readonly CheckBox _skillEnabled = Check(UiText.Get("启用技能释放"), "skillRotationEnabled");
    private readonly CheckBox _openingEnabled = Check(UiText.Get("启用起手技能"), "openingSkillsEnabled");
    private readonly CheckBox _openingAll = Check(UiText.Get("依次释放全部"), "openingReleaseAll");
    private readonly ListBox _skillPriority = new() { Name = "skillPriorityList", Dock = DockStyle.Fill, FormattingEnabled = true };
    private readonly ListBox _skillOpening = new() { Name = "skillOpeningList", Dock = DockStyle.Fill, FormattingEnabled = true };
    private readonly ListBox _skillMelee = new() { Name = "skillMeleeList", Dock = DockStyle.Fill, FormattingEnabled = true };
    private readonly TreeView _skillCandidates = new() { Name = "skillCandidates", Dock = DockStyle.Fill, HideSelection = false };
    private readonly Button _refreshSkills = Button(UiText.Get("刷新技能栏"), "refreshSkills", primary: true);
    private readonly Button _refreshConfiguredSkills = Button(UiText.Get("刷新全部已配置技能"), "refreshConfiguredSkills");
    private readonly Label _skillReadStatus = Caption(UiText.Get("刷新后可查看技能和绑定。"));
    private CancellationTokenSource? _skillRefresh;
    private SkillCatalog? _skillCatalog;

    private void PopulateSkillPage(TabPage page)
    {
        var body = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 2, Padding = new Padding(12)
        };
        body.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 44));
        body.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 56));
        body.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        body.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        _skillMode.Items.AddRange([UiText.Get("智能增强"), UiText.Get("手动模式"), UiText.Get("AI 全自动")]);
        _rogueButton.Click += (_, _) => EditRogue();
        var tools = SectionWithHelp("技能设置", "skillSettingsHelp",
            [
                "智能增强保留配置顺序并补充快捷栏技能。手动模式只用已配置技能。AI 全自动为盗贼和猎人生成支持的攻击列表。",
                "禁用技能优先于攻击、起手和状态列表。同名技能的其他等级也会排除。",
                "起手技能放每场战斗开头要用的技能。技能执行顺序放战斗中反复使用的技能，把想优先放的排在上面。",
                "比如把标记放在起手，把主要攻击技能排在执行顺序最上面。战斗中它冷却时，会检查下面还有什么能放。",
                "在游戏里换了技能或按键，可以点「刷新技能栏」查看。要用读到的新信息更新已经加进列表的技能，点「刷新全部已配置技能」。"
            ], Row(_skillEnabled, _refreshSkills, _refreshConfiguredSkills, _rogueButton),
            Row(Caption(UiText.Get("技能模式")), _skillMode, _skillReadStatus));
        body.Controls.Add(tools, 0, 0);
        body.SetColumnSpan(tools, 2);
        var candidates = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3 };
        candidates.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        candidates.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        candidates.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        candidates.Controls.Add(SettingsLayout.Heading(UiText.Get("角色与宝宝技能")), 0, 0);
        candidates.Controls.Add(Row(Caption(UiText.Get("选中技能，再点右侧列表的「添加」。"))), 0, 1);
        candidates.Controls.Add(_skillCandidates, 0, 2);
        body.Controls.Add(DesktopTheme.Card(candidates, SettingsPalette.Surface, new Padding(12, 10, 12, 8)), 0, 1);

        var editor = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3, Padding = new Padding(4) };
        editor.RowStyles.Add(new RowStyle(SizeType.Percent, 50));
        editor.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        editor.RowStyles.Add(new RowStyle(SizeType.Percent, 50));
        var priority = SkillList(UiText.Get("技能执行顺序"), _skillPriority, "priority", out var priorityHeading);
        editor.Controls.Add(priority, 0, 0);
        editor.Controls.Add(Row(_openingEnabled, _openingAll), 0, 1);
        editor.Controls.Add(SkillList(UiText.Get("起手技能"), _skillOpening, "opening", out _), 0, 2);
        var groups = new SkyTabs { Name = "skillGroups", Dock = DockStyle.Fill };
        var rangedTab = new TabPage(UiText.Get("技能执行顺序"));
        var meleeTab = new TabPage(UiText.Get("近战技能")) { Name = "hunterMeleeSkillsPage" };
        var statusTab = new TabPage(UiText.Get("状态技能")) { Name = "statusSkillsPage" };
        rangedTab.Controls.Add(editor);
        meleeTab.Controls.Add(SkillList(UiText.Get("近战技能执行顺序"), _skillMelee, "melee", out _));
        groups.TabPages.Add(rangedTab);
        groups.TabPages.Add(meleeTab);
        statusTab.Controls.Add(BuildStatusSkills());
        groups.TabPages.Add(statusTab);
        var disabledTab = new TabPage(UiText.Get("禁用技能")) { Name = "disabledSkillsPage" };
        disabledTab.Controls.Add(SkillList(UiText.Get("禁用技能"), _skillDisabled, "disabled", out _));
        groups.TabPages.Add(disabledTab);
        body.Controls.Add(groups, 1, 1);
        page.Controls.Add(body);

        _refreshSkills.Enabled = _refreshConfiguredSkills.Enabled = _readSkills is not null;
        _refreshSkills.Click += async (_, _) => await RefreshSkillCatalogAsync(updateConfigured: false);
        _refreshConfiguredSkills.Click += async (_, _) => await RefreshSkillCatalogAsync(updateConfigured: true);
        _skillCandidates.NodeMouseDoubleClick += (_, _) =>
        {
            if (groups.SelectedTab == statusTab) AddStatusSkill();
            else if (groups.SelectedTab == disabledTab) AddSkill(_skillDisabled);
            else AddSkill(groups.SelectedTab == meleeTab ? _skillMelee : _skillPriority);
        };
        _skillDisabled.Format += FormatConfiguredSkill;
        _skillPriority.Format += FormatConfiguredSkill;
        _skillOpening.Format += FormatConfiguredSkill;
        _skillMelee.Format += FormatConfiguredSkill;
        _openingEnabled.CheckedChanged += (_, _) => _openingAll.Enabled = _openingEnabled.Checked;
        TrackChanges(_skillMode, _skillEnabled, _openingEnabled, _openingAll);

    }

    private Control SkillList(string title, ListBox list, string prefix, out Label heading)
    {
        heading = SettingsLayout.Heading(title);
        var content = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3 };
        content.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        content.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        content.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        content.Controls.Add(heading, 0, 0);
        content.Controls.Add(list, 0, 1);

        Button Command(string text, string suffix, Action action)
        {
            var button = Button(text, prefix + suffix);
            button.MinimumSize = new Size(64, SettingsLayout.FieldHeight);
            button.Margin = new Padding(2, 3, 4, 3);
            button.Padding = new Padding(4, 0, 4, 0);
            button.Click += (_, _) => action();
            return button;
        }
        content.Controls.Add(Row(
            Command(UiText.Get("添加"), "AddSkill", () => AddSkill(list)),
            Command(UiText.Get("置顶"), "TopSkill", () => MoveSkill(list, 0)),
            Command(UiText.Get("上移"), "UpSkill", () => MoveSkill(list, list.SelectedIndex - 1)),
            Command(UiText.Get("下移"), "DownSkill", () => MoveSkill(list, list.SelectedIndex + 1)),
            Command(UiText.Get("置底"), "BottomSkill", () => MoveSkill(list, list.Items.Count - 1)),
            Command(UiText.Get("移除"), "RemoveSkill", () => RemoveSkill(list)),
            Command(UiText.Get("清空"), "ClearSkills", () =>
            {
                if (list.Items.Count == 0) return;
                list.Items.Clear();
                MarkDirty();
            })), 0, 2);
        return DesktopTheme.Card(content, SettingsPalette.Surface, new Padding(10, 8, 10, 7));
    }

    private void AddSkill(ListBox list)
    {
        if (_skillCandidates.SelectedNode?.Tag is not LearnedSkill { Pet: false } selected) return;
        if (list.Items.Cast<ConfiguredSkill>().Any(item => item.SpellId == selected.SpellId)) return;
        list.SelectedIndex = list.Items.Add(new ConfiguredSkill(selected.SpellId, selected.Name));
        MarkDirty();
    }

    private void MoveSkill(ListBox list, int to)
    {
        var from = list.SelectedIndex;
        if (from < 0 || to < 0 || to >= list.Items.Count || from == to) return;
        var item = list.Items[from];
        list.Items.RemoveAt(from);
        list.Items.Insert(to, item);
        list.SelectedIndex = to;
        MarkDirty();
    }

    private void RemoveSkill(ListBox list)
    {
        var index = list.SelectedIndex;
        if (index < 0) return;
        list.Items.RemoveAt(index);
        list.SelectedIndex = Math.Min(index, list.Items.Count - 1);
        MarkDirty();
    }

    private AccountSkillSettings ReadSkillSettings() => new AccountSkillSettings
    {
        Enabled = _skillEnabled.Checked,
        SelectionMode = (SkillSelectionMode)_skillMode.SelectedIndex,
        Disabled = _skillDisabled.Items.Cast<ConfiguredSkill>().ToArray(),
        Rogue = _rogue with { Enabled = false },
        OpeningEnabled = _openingEnabled.Checked,
        ReleaseAllOpening = _openingAll.Checked,
        Priority = _skillPriority.Items.Cast<ConfiguredSkill>().ToArray(),
        Opening = _skillOpening.Items.Cast<ConfiguredSkill>().ToArray(),
        Melee = _skillMelee.Items.Cast<ConfiguredSkill>().ToArray(),
        Status = ReadStatusSkills()
    }.Normalize();

    private void ApplySkillSettings(AccountSkillSettings settings)
    {
        _skillRefresh?.Cancel();
        _skillCatalog = null;
        _skillCandidates.Nodes.Clear();
        _skillReadStatus.Text = UiText.Get("刷新后可查看技能和绑定。");
        _rogue = settings.Rogue.Normalize();
        _skillEnabled.Checked = settings.Enabled;
        _skillMode.SelectedIndex = (int)settings.SelectionMode;
        SetList(_skillDisabled, settings.Disabled);
        _openingEnabled.Checked = settings.OpeningEnabled;
        _openingAll.Checked = settings.ReleaseAllOpening;
        _openingAll.Enabled = settings.OpeningEnabled;
        SetList(_skillPriority, settings.Priority);
        SetList(_skillOpening, settings.Opening);
        SetList(_skillMelee, settings.Melee);
        _statusSkills.Rows.Clear();
        foreach (var skill in settings.Status) AddStatusRow(skill);
    }

    private async Task RefreshSkillCatalogAsync(bool updateConfigured, Label? careStatus = null)
    {
        if (_readSkills is null || _skillRefresh is not null) return;
        using var refresh = new CancellationTokenSource();
        _skillRefresh = refresh;
        _refreshSkills.Enabled = _refreshConfiguredSkills.Enabled = false;
        if (_careRefreshSkills is not null) _careRefreshSkills.Enabled = false;
        var status = careStatus ?? _skillReadStatus;
        status.Text = UiText.Get("正在读取当前技能栏…");
        try
        {
            var result = await _readSkills(refresh.Token);
            if (refresh.IsCancellationRequested || IsDisposed) return;
            _skillCatalog = result;
            FillSkillCandidates(result);
            RefreshList(_skillDisabled);
            RefreshList(_skillPriority);
            RefreshList(_skillOpening);
            RefreshList(_skillMelee);
            RefreshStatusBindings(result);
            UpdateCareSkills(result);
            if (updateConfigured) MarkDirty();
            status.Text = careStatus is null
                ? UiText.Format("当前动作页 {0} · 已读 {1} 条技能 · ", result.MainPage, result.Learned.Length) +
                    (updateConfigured ? UiText.Get("配置已更新，点击保存账号设置。") : UiText.Get("启动后台时重新匹配键位。"))
                : _careSkills.Length == 0
                    ? UiText.Get("暂未读到带名称的快捷栏技能。")
                    : UiText.Format("已读 {0} 个快捷栏技能，{1} 个技能的键位已确认。", _careSkills.Length, _careSkills.Count(skill => skill.HasKey));

            void RefreshList(ListBox list)
            {
                var selected = list.SelectedIndex;
                var items = list.Items.Cast<ConfiguredSkill>();
                SetList(list, updateConfigured ? RefreshConfigured(items, result) : items);
                list.SelectedIndex = Math.Min(selected, list.Items.Count - 1);
            }
        }
        catch (OperationCanceledException) { if (!refresh.IsCancellationRequested && !IsDisposed) status.Text = UiText.Get("等待技能栏读取超时。"); }
        catch (Exception error) when (error is IOException or InvalidDataException or InvalidOperationException or TimeoutException)
        {
            if (!IsDisposed && !refresh.IsCancellationRequested) status.Text = UiText.Get(error.Message);
        }
        finally
        {
            _skillRefresh = null;
            if (!IsDisposed)
            {
                _refreshSkills.Enabled = _refreshConfiguredSkills.Enabled = true;
                if (_careRefreshSkills is not null) _careRefreshSkills.Enabled = true;
            }
        }
    }

    private void FillSkillCandidates(SkillCatalog catalog)
    {
        _skillCandidates.BeginUpdate();
        try
        {
            _skillCandidates.Nodes.Clear();
            var onBar = _skillCandidates.Nodes.Add(UiText.Get("已放入快捷栏"));
            var others = _skillCandidates.Nodes.Add(UiText.Get("其他已学技能"));
            var pets = _skillCandidates.Nodes.Add(UiText.Get("宝宝已学技能"));
            foreach (var skill in catalog.Learned.OrderBy(skill => skill.Name, StringComparer.CurrentCulture))
            {
                var slots = MatchingSlots(skill.SpellId, skill.Pet).ToArray();
                var parent = skill.Pet ? pets : slots.Length != 0 ? onBar : others;
                var node = parent.Nodes.Add($"{SkillDisplay(skill.Name, skill.SpellId)}{KeyText(slots)}");
                node.Tag = skill;
            }
            onBar.Expand();
        }
        finally { _skillCandidates.EndUpdate(); }
    }

    private IEnumerable<SkillBarEntry> MatchingSlots(uint id, bool pet) =>
        _skillCatalog?.Slots.Where(slot => slot.Id == id && slot.Kind == (pet ? SkillBarActionKind.PetSpell : SkillBarActionKind.Spell)) ?? [];

    private static string KeyText(IEnumerable<SkillBarEntry> slots)
    {
        var keys = slots.SelectMany(slot => slot.Keys).Distinct().Select(key => key.Length is 2 or > 3 &&
            key[^2] == 'D' && char.IsAsciiDigit(key[^1]) ? key.Remove(key.Length - 2, 1) : key).ToArray();
        return keys.Length == 0 ? "" : $"  [{string.Join(" / ", keys)}]";
    }

    private void FormatConfiguredSkill(object? sender, ListControlConvertEventArgs args)
    {
        if (args.ListItem is not ConfiguredSkill skill) return;
        var suffix = KeyText(MatchingSlots(skill.SpellId, false));
        args.Value = SkillDisplay(skill.Name, skill.SpellId) +
            (_skillCatalog is not null && suffix.Length == 0 ? UiText.Get("  [未匹配键位]") : suffix);
    }

    private static string SkillDisplay(string name, uint id) =>
        name == $"技能 #{id}" ? UiText.Get("未知技能") : name;

    internal static ConfiguredSkill[] RefreshConfigured(IEnumerable<ConfiguredSkill> settings, SkillCatalog catalog)
    {
        var placed = catalog.Slots.Where(slot => slot.Kind == SkillBarActionKind.Spell).Select(slot => slot.Id).ToHashSet();
        var choices = catalog.Learned.Where(skill => !skill.Pet && placed.Contains(skill.SpellId)).ToArray();
        return settings.Select(configured =>
        {
            var exact = choices.FirstOrDefault(skill => skill.SpellId == configured.SpellId);
            var sameName = choices.Where(skill => skill.Name == configured.Name).Take(2).ToArray();
            var replacement = exact ?? (sameName.Length == 1 ? sameName[0] : null);
            return replacement is not null && !replacement.Name.StartsWith("技能 #", StringComparison.Ordinal)
                ? new ConfiguredSkill(replacement.SpellId, replacement.Name) : configured;
        }).DistinctBy(skill => skill.SpellId).ToArray();
    }

    private static void SetList(ListBox target, IEnumerable<ConfiguredSkill> values)
    {
        var items = values.Cast<object>().ToArray();
        target.Items.Clear();
        target.Items.AddRange(items);
    }
}
