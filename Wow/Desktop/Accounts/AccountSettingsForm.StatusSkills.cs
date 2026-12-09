using System.Globalization;
using Wow.Core.Accounts;
using Wow.Core.Localization;
using Wow.Core.Skills;
using Wow.Desktop.Shared;

namespace Wow.Desktop.Accounts;

internal sealed partial class AccountSettingsForm
{
    private readonly DataGridView _statusSkills = new()
    {
        Name = "statusSkillsGrid", Dock = DockStyle.Fill, RowHeadersVisible = false, MultiSelect = false,
        AllowUserToAddRows = false, AllowUserToResizeRows = false, AllowUserToDeleteRows = false,
        AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill
    };

    private Control BuildStatusSkills()
    {
        _statusSkills.Columns.Add(new DataGridViewTextBoxColumn
        {
            Name = "skill", HeaderText = UiText.Get("技能"), ReadOnly = true,
            FillWeight = 190, SortMode = DataGridViewColumnSortMode.NotSortable
        });
        _statusSkills.Columns.Add(EnumChoiceColumn("timing", "释放时机", 90, new (CareTiming, string)[]
        {
            (CareTiming.InCombat, "战斗中"), (CareTiming.AfterCombat, "战斗后"), (CareTiming.Always, "全时")
        }));
        _statusSkills.Columns.Add(new DataGridViewTextBoxColumn
        {
            Name = "aura", HeaderText = UiText.Get("光环 ID"), FillWeight = 72,
            SortMode = DataGridViewColumnSortMode.NotSortable
        });
        _statusSkills.Columns.Add(new DataGridViewButtonColumn
        {
            Name = "remove", HeaderText = "", Text = "×", UseColumnTextForButtonValue = true,
            ToolTipText = UiText.Get("删除"), AutoSizeMode = DataGridViewAutoSizeColumnMode.None, Width = 30
        });
        _statusSkills.CellContentClick += (_, args) =>
        {
            if (args.RowIndex < 0 || args.ColumnIndex != _statusSkills.Columns["remove"].Index) return;
            _statusSkills.Rows.RemoveAt(args.RowIndex);
            MarkDirty();
        };
        _statusSkills.CurrentCellDirtyStateChanged += (_, _) =>
        {
            if (_statusSkills.IsCurrentCellDirty && _statusSkills.CurrentCell is DataGridViewComboBoxCell)
                _statusSkills.CommitEdit(DataGridViewDataErrorContexts.Commit);
        };
        _statusSkills.CellValueChanged += (_, args) =>
        {
            if (args.RowIndex >= 0 && args.ColumnIndex != _statusSkills.Columns["skill"].Index) MarkDirty();
        };
        var add = Button(UiText.Get("添加"), "statusAddSkill");
        add.Click += (_, _) => AddStatusSkill();
        var editor = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3 };
        editor.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        editor.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        editor.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        editor.Controls.Add(Row(Caption(UiText.Get("光环 ID 留空时使用快捷栏技能的 ID。"))), 0, 0);
        editor.Controls.Add(_statusSkills, 0, 1);
        editor.Controls.Add(Row(add), 0, 2);
        return DesktopTheme.Card(editor, SettingsPalette.Surface, new Padding(10, 8, 10, 7));
    }

    private void AddStatusSkill()
    {
        if (_skillCandidates.SelectedNode?.Tag is not LearnedSkill { Pet: false } selected ||
            _statusSkills.Rows.Cast<DataGridViewRow>().Any(row => ((StatusSkill)row.Tag!).SpellId == selected.SpellId)) return;
        var row = AddStatusRow(new(selected.SpellId, selected.Name));
        if (_skillCatalog is { } catalog) RefreshStatusBindings(catalog);
        _statusSkills.CurrentCell = row.Cells["timing"];
        MarkDirty();
    }

    private DataGridViewRow AddStatusRow(StatusSkill skill)
    {
        var index = _statusSkills.Rows.Add(SkillDisplay(skill.Name, skill.SpellId), skill.Timing, IdText(skill.AuraId));
        var row = _statusSkills.Rows[index];
        row.Tag = skill;
        row.Cells["aura"].ToolTipText = UiText.Get("光环 ID 留空时使用快捷栏技能的 ID。");
        return row;
    }

    private StatusSkill[] ReadStatusSkills()
    {
        _statusSkills.EndEdit();
        return _statusSkills.Rows.Cast<DataGridViewRow>().Select(row => ((StatusSkill)row.Tag!) with
        {
            Timing = (CareTiming)row.Cells["timing"].Value!,
            AuraId = CellText(row, "aura") is { Length: > 0 } value
                ? uint.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id
                    : throw new InvalidOperationException(UiText.Get("光环 ID 请填写非负整数，或留空。"))
                : 0
        }).ToArray();
    }

    private void RefreshStatusBindings(SkillCatalog catalog)
    {
        if (_statusSkills.Rows.Count == 0) return;
        var bound = catalog.Slots.Where(slot => !slot.PetBar && slot.Kind == SkillBarActionKind.Spell && !slot.Keys.IsDefaultOrEmpty)
            .Select(slot => slot.Id).ToHashSet();
        var names = catalog.Learned.Where(skill => !skill.Pet && !skill.Name.StartsWith("技能 #", StringComparison.Ordinal))
            .DistinctBy(skill => skill.SpellId).ToDictionary(skill => skill.SpellId, skill => skill.Name);
        foreach (DataGridViewRow row in _statusSkills.Rows)
        {
            var skill = (StatusSkill)row.Tag!;
            var effective = skill.MatchBound(bound, names);
            row.Cells["skill"].Value = effective is { } id
                ? SkillDisplay(names.GetValueOrDefault(id) ?? skill.Name, id) + KeyText(MatchingSlots(id, false))
                : SkillDisplay(skill.Name, skill.SpellId) + UiText.Get("  [未匹配键位]");
        }
    }
}
