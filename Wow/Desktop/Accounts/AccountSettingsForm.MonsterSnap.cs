using Wow.Core.Accounts;
using Wow.Core.Localization;

namespace Wow.Desktop.Accounts;

internal sealed partial class AccountSettingsForm
{
    private readonly RadioButton _snapMelee = new() { Name = "snapMelee", Text = UiText.Get("近战"), AutoSize = true };
    private readonly RadioButton _snapRanged = new() { Name = "snapRanged", Text = UiText.Get("远程"), AutoSize = true };
    private readonly RadioButton _snapTab = new() { Name = "snapTab", Text = "Tab", AutoSize = true };
    private readonly RadioButton _snapMouse = new() { Name = "snapMouse", Text = UiText.Get("鼠标左键"), AutoSize = true };
    private readonly RadioButton _snapHybrid = new() { Name = "snapHybrid", Text = UiText.Get("混合"), AutoSize = true };
    private readonly TrackBar _snapRatio = new()
    {
        Name = "snapMousePercent", Minimum = 0, Maximum = 100, Value = 65, Width = 155,
        TickFrequency = 10, LargeChange = 5, AccessibleName = UiText.Get("鼠标首选概率")
    };
    private MonsterSnapSettings _snapSettings = new();
    private NumericUpDown? _snapHeight;
    private Control? _snapHeightRow;
    private readonly NumericUpDown _snapTolerance = Number("snapTolerance", 1, MonsterSnapSettings.MaxTolerancePixels);
    private readonly NumericUpDown _snapMaxMoves = Number("snapMaxMoves", 1, MonsterSnapSettings.MaxMovesLimit);

    private Control CreateMonsterSnapCard()
    {
        var method = Row(Caption(UiText.Get("选怪方式")), _snapTab, _snapMouse, _snapHybrid);
        var meleeHint = Row(Caption(UiText.Get("近战只用 Tab，边跑边选怪")));
        var card = SectionWithHelp("选怪吸附", "monsterSnapHelp", [
            "Tab 会先面向怪物再按键，只检查角色到怪物的视线。鼠标左键只在选怪时移到候选怪身上并单击，选完就停。纯鼠标模式下，目标出屏或未对准时不点击，也不按 Tab。",
            "混合模式每次选新目标时按比例决定先用哪种方式。鼠标点不到或未选中指定怪物时，改用 Tab。滑块只控制首次选择。",
            "两种方式都优先锁定距离内无遮挡的怪。选同一只怪时可多出 5 码，例如 45 码开始选，退到 50 码仍可选。直走到 30 码内起手，不绕路。同一目标可续打到 35 码，超过后追回 30 码。短射程技能需要再靠近。",
            "瞄准高度从脚下算起。人形怪可先用 1.15 码，矮小的怪可试 0.5 码。点击误差默认 5 像素，可设 1–20。横向和纵向偏差都在设定范围内才算对准。调小更精确，调大更容易点到旁边的怪。",
            "自然鼠标模式沿用清包的移动设置。对准后只点击一次，松开左键后继续跟随，直到游戏确认选中。点击前后共用 3 秒，鼠标总时限更短时以该时限为准。最多吸附次数限制点击前重新对准的轮数。",
            "普通鼠标模式的最多吸附次数包含首次移动。默认 20 次，首次移动后最多再修正 19 次。对准就点击一次，次数用完仍未对准时，混合模式改用 Tab。"
        ], Row(Caption(UiText.Get("战斗类型")), _snapMelee, _snapRanged));
        card.Controls.Add(method);
        card.Controls.Add(meleeHint);
        meleeHint.Visible = false;
        var ratio = Caption("");
        ratio.Name = "snapRatioLabel";
        var ratioRow = Row(_snapRatio, ratio);
        card.Controls.Add(ratioRow);
        var toleranceRow = Row(Caption(UiText.Get("点击误差（像素）")), _snapTolerance);
        var movesRow = Row(Caption(UiText.Get("最多吸附次数")), _snapMaxMoves);
        movesRow.Visible = false;
        void UpdateRatio() => ratio.Text = $"{UiText.Get("鼠标")} {_snapRatio.Value}% / Tab {100 - _snapRatio.Value}%";
        UpdateRatio();
        _snapRatio.ValueChanged += (_, _) => { UpdateRatio(); MarkDirty(); };
        _snapMelee.CheckedChanged += UpdateMode;
        _snapMouse.CheckedChanged += UpdateMode;
        _snapHybrid.CheckedChanged += UpdateMode;
        ratioRow.Visible = false;
        return card;

        void UpdateMode(object? sender, EventArgs args)
        {
            var melee = _snapMelee.Checked;
            var mouse = !melee && (_snapMouse.Checked || _snapHybrid.Checked);
            card.SuspendLayout();
            try
            {
                method.Visible = !melee;
                meleeHint.Visible = melee;
                ratioRow.Visible = !melee && _snapHybrid.Checked;
                if (mouse && _snapHeight is null)
                {
                    _snapHeight = Number("snapHeight", 0, 8, 2);
                    _snapHeight.Increment = .05m;
                    _snapHeight.Value = _snapSettings.Height;
                    _snapHeightRow = Row(Caption(UiText.Get("瞄准高度（码）")), _snapHeight);
                    card.Controls.Add(_snapHeightRow);
                    Wow.Desktop.Shared.DesktopTheme.ApplyChildren(_snapHeightRow);
                    TrackChanges(_snapHeight);
                    card.Controls.Add(toleranceRow);
                    Wow.Desktop.Shared.DesktopTheme.ApplyChildren(toleranceRow);
                    TrackChanges(_snapTolerance);
                    card.Controls.Add(movesRow);
                    Wow.Desktop.Shared.DesktopTheme.ApplyChildren(movesRow);
                    TrackChanges(_snapMaxMoves);
                }
                if (_snapHeightRow is not null) _snapHeightRow.Visible = _snapHeightRow.Enabled = mouse;
                toleranceRow.Visible = toleranceRow.Enabled = mouse;
                movesRow.Visible = movesRow.Enabled = mouse;
            }
            finally { card.ResumeLayout(true); }
            MarkDirty();
        }
    }

    private void ApplyMonsterSnap(MonsterSnapSettings settings)
    {
        _snapSettings = settings.Normalize();
        _snapMelee.Checked = _snapSettings.Melee;
        _snapRanged.Checked = !_snapSettings.Melee;
        _snapTolerance.Value = _snapSettings.TolerancePixels;
        _snapMaxMoves.Value = _snapSettings.MaxMoves;
        _snapTab.Checked = !_snapSettings.UseLeftClick;
        _snapMouse.Checked = _snapSettings.UseLeftClick && !_snapSettings.Hybrid;
        _snapHybrid.Checked = _snapSettings.Hybrid;
        _snapRatio.Value = _snapSettings.MousePercent;
        if (_snapHeight is not null) _snapHeight.Value = _snapSettings.Height;
    }

    private MonsterSnapSettings ReadMonsterSnap() =>
        _snapSettings with
        {
            Melee = _snapMelee.Checked,
            Height = _snapHeight?.Value ?? _snapSettings.Height,
            TolerancePixels = (int)_snapTolerance.Value,
            MaxMoves = (int)_snapMaxMoves.Value,
            UseLeftClick = _snapMouse.Checked || _snapHybrid.Checked,
            Hybrid = _snapHybrid.Checked, MousePercent = _snapRatio.Value
        };
}
