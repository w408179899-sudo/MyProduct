using Wow.Core.Accounts;
using Wow.Core.Localization;
using Wow.Desktop.Shared;

namespace Wow.Desktop.Accounts;

internal sealed partial class AccountSettingsForm
{
    private readonly CheckBox _dangerAvoidance = Check(UiText.Get("危险怪避让"), "dangerAvoidance");
    private readonly CheckBox _lowAggressorPriority = Check(UiText.Get("主动怪优先清理（自由打怪）"), "lowAggressorPriority");
    private readonly CheckBox _groupAvoidance = Check(UiText.Get("主动怪抱团（自由打怪）"), "groupAvoidance");
    private readonly CheckBox _reviveAvoidance = Check(UiText.Get("复活落点避让"), "reviveAvoidance");
    private readonly CheckBox _combatAvoidance = Check(UiText.Get("战斗中避让"), "combatAvoidance");
    private readonly CheckBox _autoRetreat = Check(UiText.Get("自动脱战和逃跑（自由打怪）"), "autoRetreat");
    private readonly NumericUpDown _combatAvoidanceRadius = Number("combatAvoidanceRadius", 0,
        MonsterAvoidanceSettings.MaximumDistance, 1);
    private readonly NumericUpDown _monsterDangerRadius = MonsterDistance("monsterDangerRadius");
    private readonly NumericUpDown _monsterDangerLevelDifference = Number("monsterDangerLevelDifference", 1,
        MonsterAvoidanceSettings.MaximumLevelDifference);
    private readonly NumericUpDown _monsterFloorTolerance = Number("monsterFloorTolerance", MonsterAvoidanceSettings.MinimumDistance,
        MonsterAvoidanceSettings.MaximumHeight, 1);
    private readonly NumericUpDown _monsterGroupDistance = MonsterDistance("monsterGroupDistance");
    private readonly NumericUpDown _monsterGroupHeightTolerance = Number("monsterGroupHeightTolerance", 0,
        MonsterAvoidanceSettings.MaximumHeight, 1);
    private readonly NumericUpDown _monsterGroupRadius = MonsterDistance("monsterGroupRadius");
    private readonly NumericUpDown _monsterLowAggressorRadius = MonsterDistance("monsterLowAggressorRadius");
    private readonly NumericUpDown _reviveEliteRadius = MonsterDistance("reviveEliteRadius");
    private readonly NumericUpDown _reviveAggressiveRadius = MonsterDistance("reviveAggressiveRadius");

    private void PopulateMonsterAvoidancePage(TabPage page)
    {
        var danger = DiagramSection(_dangerAvoidance, "monsterDangerDiagram", MonsterAvoidanceDiagram.Danger,
            Field("精英和高等级主动怪避让半径", _monsterDangerRadius),
            Field("主动怪高于角色至少", _monsterDangerLevelDifference, "级"),
            Field("避让高差上限", _monsterFloorTolerance));
        var low = DiagramSection(_lowAggressorPriority, "monsterLowAggressorDiagram", MonsterAvoidanceDiagram.LowAggressor,
            Field("目标周围先清半径", _monsterLowAggressorRadius));
        var groups = DiagramSection(_groupAvoidance, "monsterGroupDiagram", MonsterAvoidanceDiagram.Group,
            Field("抱团水平距离", _monsterGroupDistance),
            Field("抱团高差上限", _monsterGroupHeightTolerance),
            Field("抱团成员避让半径", _monsterGroupRadius));
        var revival = DiagramSection(_reviveAvoidance, "reviveAvoidanceDiagram", MonsterAvoidanceDiagram.Revival,
            Field("距精英的安全距离", _reviveEliteRadius),
            Field("距普通主动怪的安全距离", _reviveAggressiveRadius),
            Row(Caption(UiText.Get("未识别怪按两项中较大的距离避让。"))));

        var columns = new TableLayoutPanel
        {
            ColumnCount = 2, RowCount = 1, Dock = DockStyle.Fill, AutoScroll = true, Padding = new Padding(12, 8, 12, 8)
        };
        columns.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        columns.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        columns.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        _combatAvoidanceRadius.AccessibleName = UiText.Get("战斗中避让半径");
        var combat = Row(_combatAvoidance, Caption(UiText.Get("半径")), _combatAvoidanceRadius,
            Caption(UiText.Get("码（0 沿用各项设置）")));
        columns.Controls.Add(SettingsLayout.Column(new Padding(0, 0, 7, 0), danger, low, combat, Row(_autoRetreat)), 0, 0);
        columns.Controls.Add(SettingsLayout.Column(new Padding(7, 0, 0, 0), groups, revival), 1, 0);
        page.Controls.Add(columns);
        TrackChanges(_dangerAvoidance, _groupAvoidance, _lowAggressorPriority, _reviveAvoidance,
            _combatAvoidance, _combatAvoidanceRadius, _autoRetreat, _monsterDangerRadius, _monsterDangerLevelDifference, _monsterFloorTolerance,
            _monsterGroupDistance, _monsterGroupHeightTolerance, _monsterGroupRadius, _monsterLowAggressorRadius,
            _reviveEliteRadius, _reviveAggressiveRadius);

        Control DiagramSection(CheckBox heading, string buttonName, MonsterAvoidanceDiagram kind, params Control[] rows)
        {
            var localizedTitle = heading.Text;
            var button = Button(UiText.Get("示意图"), buttonName);
            button.AccessibleName = UiText.Format("{0} · 示意图", localizedTitle);
            button.Click += (_, _) =>
            {
                using var diagram = new MonsterAvoidanceDiagramForm(localizedTitle, kind, ReadMonsterAvoidance());
                OwnedDialogs.Show(diagram, this);
            };
            var header = new TableLayoutPanel
            {
                AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, ColumnCount = 2,
                Margin = new Padding(0, 0, 0, 2)
            };
            header.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            header.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            heading.ForeColor = SettingsPalette.Border;
            heading.Font = new Font("Microsoft YaHei UI", 11, FontStyle.Bold);
            heading.Anchor = AnchorStyles.Left;
            heading.Margin = new Padding(3, 0, 3, 0);
            button.Margin = Padding.Empty;
            header.Controls.Add(heading, 0, 0);
            header.Controls.Add(button, 1, 0);
            return SettingsLayout.Section(header, rows);
        }

        static Control Field(string label, NumericUpDown value, string unit = "码")
        {
            value.AccessibleName = UiText.Get(label);
            return Row(Caption(value.AccessibleName), value, Caption(UiText.Get(unit)));
        }
    }

    private void ApplyMonsterAvoidance(MonsterAvoidanceSettings settings)
    {
        _dangerAvoidance.Checked = settings.DangerAvoidance;
        _lowAggressorPriority.Checked = settings.LowAggressorPriority;
        _groupAvoidance.Checked = settings.GroupAvoidance;
        _reviveAvoidance.Checked = settings.ReviveAvoidance;
        _combatAvoidance.Checked = settings.CombatAvoidance;
        _combatAvoidanceRadius.Value = settings.CombatAvoidanceRadius;
        _autoRetreat.Checked = settings.AutoRetreat;
        _monsterDangerRadius.Value = settings.DangerRadius;
        _monsterDangerLevelDifference.Value = settings.DangerLevelDifference;
        _monsterFloorTolerance.Value = settings.FloorTolerance;
        _monsterGroupDistance.Value = settings.GroupDistance;
        _monsterGroupHeightTolerance.Value = settings.GroupHeightTolerance;
        _monsterGroupRadius.Value = settings.GroupRadius;
        _monsterLowAggressorRadius.Value = settings.LowAggressorRadius;
        _reviveEliteRadius.Value = settings.ReviveEliteRadius;
        _reviveAggressiveRadius.Value = settings.ReviveAggressiveRadius;
    }

    private MonsterAvoidanceSettings ReadMonsterAvoidance() => new()
    {
        DangerAvoidance = _dangerAvoidance.Checked,
        LowAggressorPriority = _lowAggressorPriority.Checked,
        GroupAvoidance = _groupAvoidance.Checked,
        ReviveAvoidance = _reviveAvoidance.Checked,
        CombatAvoidance = _combatAvoidance.Checked,
        CombatAvoidanceRadius = _combatAvoidanceRadius.Value,
        AutoRetreat = _autoRetreat.Checked,
        DangerRadius = _monsterDangerRadius.Value,
        DangerLevelDifference = (int)_monsterDangerLevelDifference.Value,
        FloorTolerance = _monsterFloorTolerance.Value,
        GroupDistance = _monsterGroupDistance.Value,
        GroupHeightTolerance = _monsterGroupHeightTolerance.Value,
        GroupRadius = _monsterGroupRadius.Value,
        LowAggressorRadius = _monsterLowAggressorRadius.Value,
        ReviveEliteRadius = _reviveEliteRadius.Value,
        ReviveAggressiveRadius = _reviveAggressiveRadius.Value
    };

    private static NumericUpDown MonsterDistance(string name) => Number(name, MonsterAvoidanceSettings.MinimumDistance,
        MonsterAvoidanceSettings.MaximumDistance, 1);
}
