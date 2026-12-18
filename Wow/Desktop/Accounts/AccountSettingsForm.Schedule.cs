using System.Globalization;
using Wow.Application.Scheduling;
using Wow.Core.Localization;
using Wow.Desktop.Shared;

namespace Wow.Desktop.Accounts;

internal sealed partial class AccountSettingsForm
{
    private Control CreateAccountScheduleSection()
    {
        var schedule = _account.Schedule ?? new DailyScheduleSettings();
        var online = Check(UiText.Get("定时挂机"), "dailyWindowEnabled");
        var rest = Check(UiText.Get("空闲期间在线休息"), "dailyOnlineRest");
        rest.Checked = schedule.OnlineRest;
        var restart = Check(UiText.Get("定时重登"), "dailyRestartEnabled");
        online.Checked = schedule.OnlineEnabled && !rest.Checked;
        restart.Checked = schedule.RestartEnabled;

        var windows = new WindowEditor(schedule);
        var rests = new WindowEditor(schedule, rest: true);
        var restRow = Row(rest, rests.AddButton);
        var english = UiText.Language == UiText.English;
        var weekly = Button(english ? "View 7-day rest plan" : "查看 7 天休息计划", "weeklyRestPlan");
        weekly.Enabled = _workspace != null;
        weekly.Click += async (_, _) =>
        {
            if (_workspace == null) return;
            weekly.Enabled = false;
            try
            {
                var saved = _accounts.Load().Single(a => a.Id == _account.Id);
                var plan = await _workspace.RestPlans.LoadAsync(saved.Id, saved.Schedule?.UtcOffset ?? DailySchedule.Offset, default);
                if (IsDisposed || Disposing) return;
                if (plan == null)
                {
                    MessageBox.Show(this, english ? "Plan cleared. A new week will be generated when this account next starts."
                        : "计划已清除。下次启动该账号脚本时，将生成新的 7 天计划。", saved.Name);
                    return;
                }
                using var viewer = new WeeklyRestPlanForm(saved.Name, plan, english);
                if (viewer.ShowDialog(this) == DialogResult.Yes)
                {
                    await _workspace.RestPlans.ClearAsync(saved.Id, default);
                    if (!IsDisposed) MessageBox.Show(this, english ? "Cleared. A new plan will be generated at the next start."
                        : "已清除，下次启动该账号脚本时重新生成。", saved.Name);
                }
            }
            catch (Exception error) when (AccountEditDialogs.IsSetupError(error))
            {
                if (!IsDisposed) MessageBox.Show(this, error.Message, weekly.Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            finally { if (!weekly.IsDisposed) weekly.Enabled = true; }
        };
        restRow.WrapContents = true;
        var slots = TextField("dailyRestartTimes");
        slots.Width = 168;
        slots.Text = string.Join(", ", schedule.RestartTimes ?? []);
        slots.AccessibleName = UiText.Get("每天时间");
        slots.PlaceholderText = UiText.Get("例如 12:00, 18:00");

        var slotsField = ScheduleField(UiText.Get("每天时间"), slots);
        var separator = Caption(UiText.Get("多个时间用逗号分隔"));
        var onlineOff = Caption(UiText.Get("未开启"));
        var restartOff = Caption(UiText.Get("未开启"));
        var onlineRow = Row(online, onlineOff, windows.AddButton);
        var restartRow = Row(restart, restartOff, slotsField, separator);
        var next = Caption("");
        next.Name = "nextAccountSchedule";
        var clock = Caption("");
        var zone = new LinkLabel
        {
            Name = "dailyScheduleTimeZone", Text = UiText.Get("时区"), AutoSize = true,
            LinkColor = SettingsPalette.Primary, Margin = clock.Margin
        };
        var offset = Number("dailyUtcOffsetMinutes", -840, 840);
        offset.Value = Math.Clamp((decimal)schedule.UtcOffset.TotalMinutes, offset.Minimum, offset.Maximum);
        var zoneRow = Row(Caption(UiText.Get("UTC 分钟")), offset);
        var help = Row(clock, Caption(UiText.Get("定时计划需要主界面保持运行")), zone);
        var card = SectionWithHelp("定时计划 · 当前账号", "accountScheduleHelp",
            [
                "两种模式只能选一种。选「定时挂机」时，只在挂机区间内挂机，其余时间下线。选「空闲期间在线休息」时，只在休息区间内回城待机，其余时间正常挂机。例如休息设为 12:00–13:00，脱战后用炉石回城，每隔 3～5 分钟按一次空格、A 或 D，A 和 D 成对出现，中间可穿插空格，13:00 恢复挂机。",
                "可添加多个挂机区间。比如 08:00–12:00 和 12:00–16:00 会连续挂机。跨天也不能重叠。",
                "比如填 22:00 上线、06:00 下线，账号会从当天晚上挂到第二天早上。主界面需要一直开着。",
                "定时重登会在填写的时间退出游戏再登录。比如填 23:30, 02:00，就是每天这两个时间各重登一次。若同时开启定时挂机，只在允许上线的时段内重登。",
                "默认按北京时间填写。用其他时区时，点「时区」填写它与 UTC 相差的分钟数。比如 UTC+9 填 540。"
            ], onlineRow, windows, restRow, rests, Row(weekly, Caption(english ? "Preview only" : "仅预览，不执行")), restartRow, Row(next), help, zoneRow);
        card.Name = "accountDailySchedule";
        onlineRow.WrapContents = restartRow.WrapContents = help.WrapContents = true;

        var zoneOpen = false;
        zone.LinkClicked += (_, _) =>
        {
            zoneOpen = !zoneOpen;
            zoneRow.Visible = zoneOpen;
        };
        online.CheckedChanged += (_, _) =>
        {
            if (online.Checked) rest.Checked = false;
            Changed(online, EventArgs.Empty);
        };
        rest.CheckedChanged += (_, _) =>
        {
            if (rest.Checked)
            {
                online.Checked = false;
                if (rests.All.Count == 0) rests.SeedGaps(ReadSchedule());
            }
            Changed(rest, EventArgs.Empty);
        };
        rests.Changed += Changed;
        restart.CheckedChanged += Changed;
        windows.Changed += Changed;
        slots.TextChanged += Changed;
        offset.ValueChanged += Changed;
        Activated += (_, _) => RefreshSchedule();
        RefreshSchedule();
        return card;

        void Changed(object? sender, EventArgs args)
        {
            _scheduleDraft = ReadSchedule();
            MarkDirty();
            RefreshSchedule();
        }

        DailyScheduleSettings ReadSchedule() => new()
        {
            OnlineEnabled = online.Checked,
            OnlineRest = rest.Checked,
            RestWindows = rest.Checked || rests.All.Count > 0 ? rests.All : null,
            OnlineStart = windows.First.Start,
            OnlineEnd = windows.First.End,
            AdditionalWindows = windows.Additional,
            RestartEnabled = restart.Checked,
            RestartTimes = AccountEditDialogs.SplitRestartTimes(slots.Text),
            UtcOffset = TimeSpan.FromMinutes(decimal.ToInt32(offset.Value))
        };

        void RefreshSchedule()
        {
            var draft = ReadSchedule();
            rests.Visible = rests.AddButton.Visible = draft.OnlineRest;
            windows.Visible = windows.AddButton.Visible = draft.OnlineEnabled;
            slotsField.Visible = separator.Visible = draft.RestartEnabled;
            onlineOff.Visible = !draft.OnlineEnabled;
            restartOff.Visible = !draft.RestartEnabled;
            next.Parent!.Visible = help.Visible = draft.Enabled;
            zoneRow.Visible = draft.Enabled && zoneOpen;
            if (!draft.Enabled && draft.AdditionalWindows is null) return;

            var utc = draft.UtcOffset;
            clock.Text = utc == DailySchedule.Offset ? UiText.Get("北京时间（24 小时制）") :
                UiText.Format("UTC{0}{1}（24 小时制）", utc < TimeSpan.Zero ? "−" : "+",
                    utc.Duration().ToString(@"hh\:mm", CultureInfo.InvariantCulture));
            try
            {
                var upcoming = DailySchedule.NextOccurrence(draft.Normalize(), DateTimeOffset.UtcNow);
                next.ForeColor = SettingsPalette.Muted;
                next.Text = UiText.Get(draft.OnlineRest ? "全天在线休息" : "全天挂机");
                if (upcoming is not null)
                {
                    var action = upcoming.Action switch
                    {
                        DailyScheduleAction.Start => UiText.Get(draft.OnlineRest ? "恢复挂机" : "上线"),
                        DailyScheduleAction.Rest => UiText.Get("在线休息"),
                        DailyScheduleAction.Exit => UiText.Get("下线"),
                        _ => UiText.Get("重登")
                    };
                    next.ForeColor = SettingsPalette.Muted;
                    next.Text = UiText.Format("下一计划时间  {0:MM-dd HH:mm} {1}", upcoming.Occurrence, action);
                }
            }
            catch (FormatException error)
            {
                next.Parent!.Visible = true;
                next.ForeColor = SettingsPalette.Danger;
                next.Text = UiText.Get(error.Message);
            }
        }
    }

    internal sealed class WindowEditor : FlowLayoutPanel
    {
        private readonly List<(TextBox Start, TextBox End, Button Remove)> _rows = [];
        private readonly bool _rest;
        public Button AddButton { get; }
        public List<DailyWindow> All => _rows.Select(row => new DailyWindow(row.Start.Text, row.End.Text)).ToList();
        public event EventHandler? Changed;
        public DailyWindow First => new(_rows[0].Start.Text, _rows[0].End.Text);
        public List<DailyWindow>? Additional => _rows.Count == 1 ? null :
            _rows.Skip(1).Select(row => new DailyWindow(row.Start.Text, row.End.Text)).ToList();

        public WindowEditor(DailyScheduleSettings settings, bool rest = false)
        {
            _rest = rest;
            AddButton = rest
                ? AccountSettingsForm.Button(UiText.Get("＋ 添加休息区间"), "addRestWindow")
                : AccountSettingsForm.Button(UiText.Get("＋ 添加挂机区间"), "addDailyWindow");
            Dock = DockStyle.Top;
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;
            FlowDirection = FlowDirection.TopDown;
            WrapContents = false;
            if (rest)
            {
                foreach (var window in settings.RestWindows ?? []) AddWindow(window.Start, window.End);
                if (settings.OnlineRest && settings.RestWindows is null) SeedGaps(settings);
            }
            else
            {
                AddWindow(settings.OnlineStart, settings.OnlineEnd);
                foreach (var window in settings.AdditionalWindows ?? []) AddWindow(window.Start, window.End);
            }
            AddButton.Click += (_, _) =>
            {
                AddWindow("", "");
                _rows[^1].Start.Focus();
                Changed?.Invoke(this, EventArgs.Empty);
            };
        }

        public void SeedGaps(DailyScheduleSettings settings)
        {
            try
            {
                var hunt = settings.Clone();
                hunt.OnlineEnabled = true;
                hunt.OnlineRest = hunt.RestartEnabled = false;
                foreach (var gap in DailySchedule.RestDefaults(hunt.Normalize())) AddWindow(gap.Start, gap.End);
            }
            catch (FormatException) { /* Incomplete hunting times are reported by the schedule preview. */ }
        }

        private void AddWindow(string from, string until)
        {
            var start = TimeField("", from, UiText.Get(_rest ? "休息开始" : "每天上线"));
            var end = TimeField("", until, UiText.Get(_rest ? "休息结束" : "下线"));
            var remove = AccountSettingsForm.Button(UiText.Get("删除区间"), "");
            var row = Row(ScheduleField(start.AccessibleName!, start), ScheduleField(end.AccessibleName!, end), remove);
            row.Dock = DockStyle.None;
            row.WrapContents = false;
            row.AutoSizeMode = AutoSizeMode.GrowAndShrink;
            _rows.Add((start, end, remove));
            Controls.Add(row);
            UpdateRows();
            start.TextChanged += Notify;
            end.TextChanged += Notify;
            remove.Click += (_, _) =>
            {
                if (!_rest && _rows.Count == 1) return;
                _rows.Remove((start, end, remove));
                row.Dispose();
                UpdateRows();
                Changed?.Invoke(this, EventArgs.Empty);
            };

            void Notify(object? sender, EventArgs args) => Changed?.Invoke(this, args);
        }

        private void UpdateRows()
        {
            for (var i = 0; i < _rows.Count; i++)
            {
                var suffix = i == 0 ? "" : (i + 1).ToString(CultureInfo.InvariantCulture);
                var (start, end, remove) = _rows[i];
                start.Name = (_rest ? "restWindowStart" : "dailyWindowStart") + suffix;
                end.Name = (_rest ? "restWindowEnd" : "dailyWindowEnd") + suffix;
                remove.Name = (_rest ? "removeRestWindow" : "removeDailyWindow") + suffix;
                remove.Visible = _rest || _rows.Count > 1;
            }
        }
    }

    private static TextBox TimeField(string name, string value, string label) => new()
    {
        Name = name, Text = value, AccessibleName = label, Width = 68, MaxLength = 5,
        BackColor = SettingsPalette.Input, TextAlign = HorizontalAlignment.Center
    };

    private static FlowLayoutPanel ScheduleField(string label, Control field)
    {
        var group = Row(Caption(label), field);
        group.Dock = DockStyle.None;
        group.WrapContents = false;
        group.Margin = Padding.Empty;
        return group;
    }
}
