using Wow.Core.Accounts;
using Wow.Core.Localization;

namespace Wow.Desktop.Accounts;

internal sealed partial class AccountSettingsForm
{
    private readonly RadioButton _snapTab = new() { Name = "snapTab", Text = "Tab", AutoSize = true };
    private readonly RadioButton _snapMouse = new() { Name = "snapMouse", Text = UiText.Get("鼠标左键"), AutoSize = true };
    private readonly RadioButton _snapHybrid = new() { Name = "snapHybrid", Text = UiText.Get("混合"), AutoSize = true };
    private readonly TrackBar _snapRatio = new()
    {
        Name = "snapMousePercent", Minimum = 0, Maximum = 100, Value = 65, Width = 155,
        TickFrequency = 10, LargeChange = 5, AccessibleName = UiText.Get("鼠标首选概率")
    };
    private MonsterSnapSettings _snapSettings = new();
    private SnapFields? _snapFields;

    private Control CreateMonsterSnapCard()
    {
        var card = SectionWithHelp("选怪吸附", "monsterSnapHelp", [
            "Tab 会先面向怪物再按键，只检查角色到怪物的视线。鼠标左键只在选怪时移到候选怪身上并单击，选完就停。纯鼠标模式下，目标出屏或未对准时不点击，也不按 Tab。",
            "混合模式每次选新目标时按比例决定先用哪种方式。鼠标点不到或未选中指定怪物时，改用 Tab。滑块只控制首次选择。",
            "两种方式都优先锁定距离内无遮挡的怪。选同一只怪时可多出 5 码，例如 45 码开始选，退到 50 码仍可选。直走到 30 码内起手，不绕路。同一目标可续打到 35 码，超过后追回 30 码。短射程技能需要再靠近。",
            "瞄准高度从脚下算起。人形怪可先用 1.15 码，矮小的怪可试 0.5 码。容差 3 表示横纵误差都不超过 3 像素才点击。",
            "移动时间越短越快。修正次数为 0 时只移动一次。边缘留白用于避开屏幕四周的按钮，不能识别遮挡。",
            "视场角建议用 0 自动读取。需要手动校准时可填 30 至 140 度，例如 70。"
        ], Row(Caption(UiText.Get("选怪方式")), _snapTab, _snapMouse, _snapHybrid));
        var ratio = Caption("");
        ratio.Name = "snapRatioLabel";
        var ratioRow = Row(_snapRatio, ratio);
        card.Controls.Add(ratioRow);
        void UpdateRatio() => ratio.Text = $"{UiText.Get("鼠标")} {_snapRatio.Value}% / Tab {100 - _snapRatio.Value}%";
        UpdateRatio();
        _snapRatio.ValueChanged += (_, _) => { UpdateRatio(); MarkDirty(); };
        _snapMouse.CheckedChanged += UpdateMode;
        _snapHybrid.CheckedChanged += UpdateMode;
        ratioRow.Visible = false;
        return card;

        void UpdateMode(object? sender, EventArgs args)
        {
            var mouse = _snapMouse.Checked || _snapHybrid.Checked;
            card.SuspendLayout();
            try
            {
                ratioRow.Visible = _snapHybrid.Checked;
                if (mouse && _snapFields is null)
                    _snapFields = new SnapFields(this, card, _snapSettings);
                _snapFields?.Show(mouse);
            }
            finally { card.ResumeLayout(true); }
            MarkDirty();
        }
    }

    private void ApplyMonsterSnap(MonsterSnapSettings settings)
    {
        _snapSettings = settings.Normalize();
        _snapTab.Checked = !_snapSettings.UseLeftClick;
        _snapMouse.Checked = _snapSettings.UseLeftClick && !_snapSettings.Hybrid;
        _snapHybrid.Checked = _snapSettings.Hybrid;
        _snapRatio.Value = _snapSettings.MousePercent;
        _snapFields?.Apply(_snapSettings);
    }

    private MonsterSnapSettings ReadMonsterSnap() =>
        (_snapFields?.Read() ?? _snapSettings) with
        {
            UseLeftClick = _snapMouse.Checked || _snapHybrid.Checked,
            Hybrid = _snapHybrid.Checked, MousePercent = _snapRatio.Value
        };

    private sealed class SnapFields
    {
        private readonly NumericUpDown _snapHeight = Number("snapHeight", 0, 8, 2);
        private readonly NumericUpDown _snapTolerance = Number("snapTolerance", 1, 20);
        private readonly NumericUpDown _snapMove = Number("snapMoveMs", 4, 200);
        private readonly NumericUpDown _snapCorrections = Number("snapCorrections", 0, 8);
        private readonly NumericUpDown _snapEdge = Number("snapEdge", 0, 200);
        private readonly NumericUpDown _snapFov = Number("snapFov", 0, 140);
        private readonly Control[] _rows;

        internal SnapFields(AccountSettingsForm form, Control card, MonsterSnapSettings initial)
        {
            _snapHeight.Increment = .05m;
            var reset = Button(UiText.Get("重置吸附参数"), "resetMonsterSnap");
            reset.Click += (_, _) => Apply(new());
            _rows = [
                Row(Caption(UiText.Get("瞄准高度（码）")), _snapHeight),
                Row(Caption(UiText.Get("落点容差（像素）")), _snapTolerance),
                Row(Caption(UiText.Get("每次移动（毫秒）")), _snapMove),
                Row(Caption(UiText.Get("最多修正次数")), _snapCorrections),
                Row(Caption(UiText.Get("屏幕边缘留白（像素）")), _snapEdge),
                Row(Caption(UiText.Get("水平视场角（0 自动）")), _snapFov),
                Row(reset)
            ];
            Apply(initial);
            foreach (var row in _rows)
            {
                if (row is FlowLayoutPanel flow) flow.WrapContents = false;
                card.Controls.Add(row);
                Wow.Desktop.Shared.DesktopTheme.ApplyChildren(row);
            }
            form.TrackChanges(_snapHeight, _snapTolerance, _snapMove, _snapCorrections, _snapEdge, _snapFov);
        }

        internal void Show(bool visible)
        {
            foreach (var row in _rows) row.Visible = row.Enabled = visible;
        }

        internal void Apply(MonsterSnapSettings value)
        {
            _snapHeight.Value = value.Height;
            _snapTolerance.Value = value.TolerancePixels;
            _snapMove.Value = value.MoveMs;
            _snapCorrections.Value = value.Corrections;
            _snapEdge.Value = value.EdgePixels;
            _snapFov.Value = value.HorizontalFov;
        }

        internal MonsterSnapSettings Read() => new MonsterSnapSettings
        {
            Height = _snapHeight.Value, TolerancePixels = (int)_snapTolerance.Value,
            MoveMs = (int)_snapMove.Value, Corrections = (int)_snapCorrections.Value,
            EdgePixels = (int)_snapEdge.Value, HorizontalFov = (int)_snapFov.Value
        }.Normalize();
    }
}
