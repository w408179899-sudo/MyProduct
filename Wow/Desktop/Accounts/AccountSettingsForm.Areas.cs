using Wow.Core.Accounts;
using Wow.Core.Localization;
using Wow.Desktop.Shared;

namespace Wow.Desktop.Accounts;

internal sealed partial class AccountSettingsForm
{
    private sealed class AreaDraft(FreeHuntStart? center, decimal radius, string? name = null)
    {
        public FreeHuntStart? Center = center;
        public decimal Radius = radius;
        public string? Name = name;
    }

    private readonly Panel _areaRows = SettingsLayout.Column(Padding.Empty);
    private readonly List<AreaDraft> _areas = [];
    private AreaDraft _single = new(null, 30);
    private Action? _refreshRadius;
    private Action<Action<FreeHuntStart>>? _pickArea;

    private void LoadAreas(AccountAutomationSettings settings)
    {
        _single = new(settings.StationaryCenter, settings.StationaryRadius);
        _areas.Clear();
        foreach (var area in settings.HuntAreas) _areas.Add(new(area.Center, area.Radius, area.Name));
        if (_mode.SelectedIndex == (int)settings.Mode) ShowAreas();
        else _mode.SelectedIndex = (int)settings.Mode;
    }

    private HuntArea[] ReadAreas()
    {
        if (_mode.SelectedIndex == (int)HuntMode.Path && _areas.Any(a => a.Center is null))
            throw new InvalidOperationException(UiText.Get("请为每一行选择坐标点，或删除空行。"));
        return _areas.Where(a => a.Center is not null).Select(a => new HuntArea(a.Center!, a.Radius, a.Name)).ToArray();
    }

    private void ShowAreas()
    {
        var multi = _mode.SelectedIndex == (int)HuntMode.Path;
        _refreshRadius?.Invoke();
        _areaRows.SuspendLayout();
        try
        {
            while (_areaRows.Controls.Count > 0) _areaRows.Controls[0].Dispose();
            _areaRows.Visible = _mode.SelectedIndex != (int)HuntMode.Free;
            if (_mode.SelectedIndex == (int)HuntMode.Free) return;
            if (!multi) AddRow(_single, 0);
            else
            {
                for (var i = 0; i < _areas.Count; i++) AddRow(_areas[i], i);
                var add = Button(UiText.Get("＋ 添加坐标点"), "addHuntArea");
                add.Click += (_, _) =>
                {
                    _areas.Add(new(null, _areas.LastOrDefault()?.Radius ?? _pathRadius.Value));
                    RefreshRows();
                };
                _areaRows.Controls.Add(Row(add, Caption(UiText.Get(_areas.Count == 0
                    ? "未添加时以启动位置为中心" : "按顺序循环，每个点单独设置半径"))));
            }
            DesktopTheme.ApplyChildren(_areaRows);
        }
        finally { _areaRows.ResumeLayout(true); }

        void RefreshRows()
        {
            MarkDirty();
            ShowAreas();
        }

        void AddRow(AreaDraft draft, int index)
        {
            var prefix = multi ? $"huntArea{index}" : "stationaryArea";
            var list = new ComboBox
            {
                Name = prefix + "Point", DropDownStyle = ComboBoxStyle.DropDownList, Width = 184,
                DropDownWidth = 320, BackColor = SettingsPalette.Input, AccessibleName = UiText.Get("挂机点")
            };
            var info = Caption("");
            void Display()
            {
                var point = draft.Center;
                list.Items.Clear();
                list.Items.Add(point is null ? UiText.Get(multi ? "选择坐标点" : "使用启动时位置") :
                    draft.Name ?? $"{point.MapId} · {point.Point.X:F1}, {point.Point.Y:F1}");
                list.SelectedIndex = 0;
                info.Text = point is null ? "" : UiText.Format("地图 {0} · X {1:F1} · Y {2:F1} · Z {3:F1}",
                    point.MapId, point.Point.X, point.Point.Y, point.Point.Z);
            }
            Display();
            IReadOnlyList<SavedFreeHuntPoint> choices = [];
            list.DropDown += (_, _) =>
            {
                try
                {
                    choices = _freeHuntPoints?.Load() ?? [];
                    while (list.Items.Count > 1) list.Items.RemoveAt(1);
                    foreach (var item in choices) list.Items.Add(item.Name);
                }
                catch (Exception error) when (AccountEditDialogs.IsSetupError(error)) { _status.Text = error.Message; }
            };
            list.SelectionChangeCommitted += (_, _) =>
            {
                if (list.SelectedIndex <= 0) return;
                var saved = choices[list.SelectedIndex - 1];
                draft.Center = saved.ToStart();
                draft.Name = saved.Name;
                Display();
                MarkDirty();
            };
            var pick = Button(UiText.Get("地图选点"), prefix + "Map");
            pick.Enabled = _pickArea is not null;
            pick.Click += (_, _) => _pickArea?.Invoke(point =>
            {
                if (multi ? !_areas.Contains(draft) : !ReferenceEquals(_single, draft)) return;
                draft.Center = point;
                draft.Name = null;
                if (list.IsDisposed) ShowAreas();
                else Display();
                MarkDirty();
            });
            var fields = new List<Control>();
            if (multi) fields.Add(Caption($"{index + 1}."));
            fields.AddRange([list, pick]);
            if (multi)
            {
                var radius = Number(prefix + "Radius", 1, 500, 1);
                radius.Width = 66;
                radius.Value = draft.Radius;
                radius.ValueChanged += (_, _) => { draft.Radius = radius.Value; MarkDirty(); };
                fields.AddRange([Caption(UiText.Get("半径")), radius, Caption(UiText.Get("米"))]);
                Move(-1);
                Move(1);
            }
            var remove = Button(UiText.Get(multi ? "删除" : "清除"), prefix + "Remove");
            remove.MinimumSize = new(48, 30);
            remove.Click += (_, _) =>
            {
                if (multi) _areas.RemoveAt(index);
                else _single.Center = null;
                RefreshRows();
            };
            fields.Add(remove);
            _areaRows.Controls.Add(Row(fields.ToArray()));
            _areaRows.Controls.Add(Row(info));

            void Move(int offset)
            {
                var other = index + offset;
                var move = Button(offset < 0 ? "↑" : "↓", prefix + (offset < 0 ? "Up" : "Down"));
                move.MinimumSize = new(30, 30);
                move.Padding = Padding.Empty;
                move.Enabled = other >= 0 && other < _areas.Count;
                move.Click += (_, _) =>
                {
                    (_areas[index], _areas[other]) = (_areas[other], _areas[index]);
                    RefreshRows();
                };
                fields.Add(move);
            }
        }
    }
}
