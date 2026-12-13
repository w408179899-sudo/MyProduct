using Wow.Core.Accounts;
using Wow.Core.Localization;
using Wow.Desktop.Shared;

namespace Wow.Desktop.Accounts;

internal sealed partial class AccountSettingsForm
{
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

    private TabPage CreateMonsterAvoidancePage()
    {
        var page = Page(UiText.Get("躲怪"), "monsterAvoidancePage");
        var danger = DiagramSection("危险怪避让", "monsterDangerDiagram", MonsterAvoidanceDiagram.Danger,
            Field("精英和高等级主动怪避让半径", _monsterDangerRadius),
            Field("主动怪高于角色至少", _monsterDangerLevelDifference, "级"),
            Field("避让高差上限", _monsterFloorTolerance));
        var low = DiagramSection("低等级主动怪（自由打怪）", "monsterLowAggressorDiagram", MonsterAvoidanceDiagram.LowAggressor,
            Field("目标周围先清半径", _monsterLowAggressorRadius));
        var groups = DiagramSection("主动怪抱团（自由打怪）", "monsterGroupDiagram", MonsterAvoidanceDiagram.Group,
            Field("抱团水平距离", _monsterGroupDistance),
            Field("抱团高差上限", _monsterGroupHeightTolerance),
            Field("抱团成员避让半径", _monsterGroupRadius));
        var revival = DiagramSection("复活落点避让", "reviveAvoidanceDiagram", MonsterAvoidanceDiagram.Revival,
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
        columns.Controls.Add(SettingsLayout.Column(new Padding(0, 0, 7, 0), danger, low), 0, 0);
        columns.Controls.Add(SettingsLayout.Column(new Padding(7, 0, 0, 0), groups, revival), 1, 0);
        page.Controls.Add(columns);
        TrackChanges(_monsterDangerRadius, _monsterDangerLevelDifference, _monsterFloorTolerance,
            _monsterGroupDistance, _monsterGroupHeightTolerance, _monsterGroupRadius, _monsterLowAggressorRadius,
            _reviveEliteRadius, _reviveAggressiveRadius);
        return page;

        Control DiagramSection(string title, string buttonName, MonsterAvoidanceDiagram kind, params Control[] rows)
        {
            var localizedTitle = UiText.Get(title);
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
            var heading = SettingsLayout.Heading(localizedTitle);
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
