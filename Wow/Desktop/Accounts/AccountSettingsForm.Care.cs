using System.Globalization;
using Wow.Core.Accounts;
using Wow.Core.Localization;
using Wow.Desktop.Shared;

namespace Wow.Desktop.Accounts;

internal sealed partial class AccountSettingsForm
{
    private readonly TabPage _carePage = Page(UiText.Get("维护"), "careSettingsPage");
    private CheckBox _careRest = null!;
    private Button _pickCareRestKey = null!;
    private string _careRestKey = CareRestSettings.DefaultToggleKey;
    private NumericUpDown _careLowHealth = null!;
    private NumericUpDown _careLowMana = null!;
    private NumericUpDown _careLowPetHealth = null!;
    private NumericUpDown _careResumeHealth = null!;
    private NumericUpDown _careResumeMana = null!;
    private NumericUpDown _careResumePetHealth = null!;
    private DataGridView _careRules = null!;

    private void PopulateCarePage()
    {
        var body = Stack();
        _careRest = Check(UiText.Get("脱战后坐地恢复"), "careRestEnabled");
        var keyTitle = UiText.Get("坐下 / 起身按键");
        _pickCareRestKey = Button("", "careRestKey");
        _pickCareRestKey.Width = 64;
        _pickCareRestKey.AccessibleName = keyTitle;
        _pickCareRestKey.Click += (_, _) =>
        {
            using var picker = new KeyboardPickerDialog(_careRestKey, keyTitle);
            if (picker.ShowDialog(this) == DialogResult.OK && picker.SelectedKey is { } key)
                ApplyCareRestKey(key);
        };
        _careLowHealth = Number("careLowHealth", 0, 99);
        _careLowMana = Number("careLowMana", 0, 99);
        _careLowPetHealth = Number("careLowPetHealth", 0, 99);
        _careResumeHealth = Number("careResumeHealth", 1, 100);
        _careResumeMana = Number("careResumeMana", 1, 100);
        _careResumePetHealth = Number("careResumePetHealth", 1, 100);
        _careRules = CreateCareRulesGrid();
        Section(body, UiText.Get("坐地恢复"),
            Row(_careRest, Caption(keyTitle), _pickCareRestKey),
            CreateRestThresholds(),
            Caption(UiText.Get("填 0 可关闭该项坐地判断。请在游戏内绑定同一个坐下 / 起身按键。")));

        var add = Button(UiText.Get("添加规则"), "careAddRule");
        add.Click += (_, _) =>
        {
            var index = AddCareRow(new(CareSubject.PlayerHealth, CareTiming.Always, new(CareMethod.Skill)));
            _careRules.CurrentCell = _careRules.Rows[index].Cells["subject"];
            _careRules.Focus();
        };
        _careRules.CellContentClick += (_, args) =>
        {
            if (args.RowIndex >= 0 && args.ColumnIndex == _careRules.Columns["remove"].Index)
                _careRules.Rows.RemoveAt(args.RowIndex);
        };
        _careRules.CurrentCellDirtyStateChanged += (_, _) =>
        {
            if (_careRules.IsCurrentCellDirty && _careRules.CurrentCell is DataGridViewCheckBoxCell or DataGridViewComboBoxCell)
                _careRules.CommitEdit(DataGridViewDataErrorContexts.Commit);
        };
        _careRules.RowsAdded += (_, _) => MarkDirty();
        _careRules.RowsRemoved += (_, _) => MarkDirty();
        _careRules.CellValueChanged += (_, _) => MarkDirty();
        Section(body, UiText.Get("血蓝、状态与消耗品"), Row(add), _careRules,
            Caption(UiText.Get("从上到下执行。战斗后可在脱战时使用，食品只在脱战时使用。")),
            Caption(UiText.Get("填动作 ID 可匹配已绑定的快捷栏。手填按键可使用游戏内宏，例如给宝宝施法。")),
            Caption(UiText.Get("状态规则在指定光环缺失时执行。光环 ID 与使用的技能或物品 ID 可不同。")));
        TrackChanges(_careRest, _pickCareRestKey, _careLowHealth, _careLowMana, _careLowPetHealth,
            _careResumeHealth, _careResumeMana, _careResumePetHealth);
        _carePage.Controls.Add(body);
        ApplyCareSettings(_settings.Care);
    }

    private TableLayoutPanel CreateRestThresholds()
    {
        var table = new TableLayoutPanel
        {
            AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, ColumnCount = 3, RowCount = 4,
            Padding = new Padding(0, 2, 0, 3), Margin = Padding.Empty
        };
        for (var index = 0; index < table.ColumnCount; index++) table.ColumnStyles.Add(new(SizeType.AutoSize));

        var sitBelow = UiText.Get("低于此值坐下（%）");
        var standAt = UiText.Get("恢复到此值起身（%）");
        table.Controls.Add(Caption(UiText.Get("维护对象")), 0, 0);
        table.Controls.Add(Caption(sitBelow), 1, 0);
        table.Controls.Add(Caption(standAt), 2, 0);
        AddThreshold("角色血量", _careLowHealth, _careResumeHealth, 1);
        AddThreshold("角色蓝量", _careLowMana, _careResumeMana, 2);
        AddThreshold("宝宝血量", _careLowPetHealth, _careResumePetHealth, 3);
        return table;

        void AddThreshold(string caption, NumericUpDown low, NumericUpDown resume, int row)
        {
            var subject = UiText.Get(caption);
            low.AccessibleName = subject + " · " + sitBelow;
            resume.AccessibleName = subject + " · " + standAt;
            table.Controls.Add(new Label
            {
                Text = subject, AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(3, 0, 14, 0)
            }, 0, row);
            table.Controls.Add(SettingsLayout.Field(low), 1, row);
            table.Controls.Add(SettingsLayout.Field(resume), 2, row);
        }
    }

    private void ApplyCareSettings(HuntCareSettings care)
    {
        if (!_carePage.HasChildren) return;
        var rest = care.Rest;
        _careRest.Checked = rest.Enabled;
        ApplyCareRestKey(rest.ToggleKey);
        _careLowHealth.Value = rest.BelowHealth;
        _careLowMana.Value = rest.BelowMana;
        _careLowPetHealth.Value = rest.BelowPetHealth;
        _careResumeHealth.Value = rest.ResumeHealth;
        _careResumeMana.Value = rest.ResumeMana;
        _careResumePetHealth.Value = rest.ResumePetHealth;
        _careRules.Rows.Clear();
        foreach (var rule in care.Rules) AddCareRow(rule);
    }

    private void ApplyCareRestKey(string key)
    {
        _careRestKey = key;
        _pickCareRestKey.Text = KeyboardPickerDialog.DisplayKey(key);
    }

    private int AddCareRow(CareRule rule) => _careRules.Rows.Add(rule.Enabled, rule.Subject, rule.Timing,
        rule.Action.Method, rule.BelowPercent, IdText(rule.AuraId), IdText(rule.Action.ActionId), rule.Action.Key, rule.RepeatSeconds);

    private HuntCareSettings ReadCareSettings()
    {
        if (!_carePage.HasChildren) return _settings.Care;
        _careRules.EndEdit();
        var rules = _careRules.Rows.Cast<DataGridViewRow>().Select(row => new CareRule(
            (CareSubject)row.Cells["subject"].Value, (CareTiming)row.Cells["timing"].Value,
            new((CareMethod)row.Cells["method"].Value, (uint)NumberValue(row, "actionId"), CellText(row, "key")),
            NumberValue(row, "below"), (uint)NumberValue(row, "aura"), NumberValue(row, "interval"),
            row.Cells["enabled"].Value is true)).ToArray();
        return new HuntCareSettings
        {
            Rules = rules,
            Rest = new()
            {
                Enabled = _careRest.Checked, ToggleKey = _careRestKey,
                BelowHealth = (int)_careLowHealth.Value, BelowMana = (int)_careLowMana.Value,
                BelowPetHealth = (int)_careLowPetHealth.Value,
                ResumeHealth = (int)_careResumeHealth.Value, ResumeMana = (int)_careResumeMana.Value,
                ResumePetHealth = (int)_careResumePetHealth.Value
            }
        }.Normalize();
    }

    private static DataGridView CreateCareRulesGrid()
    {
        var grid = new DataGridView
        {
            Name = "careRules", Height = 174, RowHeadersVisible = false, MultiSelect = false,
            AllowUserToAddRows = false, AllowUserToResizeRows = false,
            AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill
        };
        grid.Columns.Add(new DataGridViewCheckBoxColumn { Name = "enabled", HeaderText = UiText.Get("启用"), FillWeight = 55 });
        grid.Columns.Add(EnumChoiceColumn("subject", "维护对象", 140, new (CareSubject, string)[]
        {
            (CareSubject.PlayerHealth, "角色血量"), (CareSubject.PlayerMana, "角色蓝量"),
            (CareSubject.PetHealth, "宝宝血量"), (CareSubject.PetMana, "宝宝蓝量"),
            (CareSubject.PlayerAura, "角色状态"), (CareSubject.PetAura, "宝宝状态")
        }));
        grid.Columns.Add(EnumChoiceColumn("timing", "时机", 100, new (CareTiming, string)[]
        {
            (CareTiming.InCombat, "战斗中"), (CareTiming.AfterCombat, "战斗后"), (CareTiming.Always, "全时")
        }));
        grid.Columns.Add(EnumChoiceColumn("method", "使用方式", 105, new (CareMethod, string)[]
        {
            (CareMethod.Skill, "技能"), (CareMethod.Potion, "药水"), (CareMethod.Food, "食品")
        }));
        AddText("below", "低于 %", 65);
        AddText("aura", "光环 ID", 77);
        AddText("actionId", "动作 ID", 77);
        AddText("key", "按键", 77);
        AddText("interval", "间隔秒", 67);
        grid.Columns.Add(new DataGridViewButtonColumn
        {
            Name = "remove", HeaderText = "", Text = "×", UseColumnTextForButtonValue = true,
            ToolTipText = UiText.Get("删除"), AutoSizeMode = DataGridViewAutoSizeColumnMode.None, Width = 30
        });
        return grid;

        void AddText(string name, string header, float weight) => grid.Columns.Add(new DataGridViewTextBoxColumn
            { Name = name, HeaderText = UiText.Get(header), FillWeight = weight, SortMode = DataGridViewColumnSortMode.NotSortable });
    }

    private static DataGridViewComboBoxColumn EnumChoiceColumn<T>(string name, string header, float weight, (T Value, string Label)[] options)
        where T : struct, Enum => new()
    {
        Name = name, HeaderText = UiText.Get(header), FillWeight = weight,
        DataSource = options.Select(option => new EnumChoice<T>(option.Value, UiText.Get(option.Label))).ToArray(),
        ValueMember = nameof(EnumChoice<T>.Value), DisplayMember = nameof(EnumChoice<T>.Label),
        FlatStyle = FlatStyle.Flat
    };

    private static string IdText(uint id) => id == 0 ? "" : id.ToString(CultureInfo.InvariantCulture);
    private static string CellText(DataGridViewRow row, string column) => Convert.ToString(row.Cells[column].Value,
        CultureInfo.InvariantCulture)?.Trim() ?? "";

    private static int NumberValue(DataGridViewRow row, string column) => CellText(row, column) is { Length: > 0 } value
        ? int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number :
            throw new InvalidOperationException(UiText.Get("维护规则的百分比、ID 和间隔请填写非负整数。"))
        : 0;

    private sealed record EnumChoice<T>(T Value, string Label);
}
