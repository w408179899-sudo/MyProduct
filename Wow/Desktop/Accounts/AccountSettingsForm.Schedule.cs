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
        var rest = Check(UiText.Get("启用 7 天休息计划"), "dailyOnlineRest");
        rest.Checked = schedule.OnlineRest;
        var offline = Check(UiText.Get("离线休息"), "dailyOfflineRest");
        offline.Checked = schedule.OfflineRest;
        var restart = Check(UiText.Get("定时重登"), "dailyRestartEnabled");
        online.Checked = schedule.OnlineEnabled && !rest.Checked;
        restart.Checked = schedule.RestartEnabled;

        var windows = new WindowEditor(schedule);
        var english = UiText.Language == UiText.English;
        var editor = new RestEditor(schedule.RestRules ?? new RestRules(), english);
        var weekly = Button(english ? "View 7-day rest plan" : "查看 7 天休息计划", "weeklyRestPlan");
        weekly.Enabled = _workspace != null;
        weekly.Click += async (_, _) =>
        {
            if (_workspace == null) return;
            weekly.Enabled = false;
            try
            {
                var saved = _accounts.Load().Single(a => a.Id == _account.Id);
                var offset = saved.Schedule?.UtcOffset ?? DailySchedule.Offset;
                var rules = saved.Schedule?.RestRules;
                var pending = await _workspace.RestPlans.LoadPendingAsync(saved.Id, offset, default, rules);
                var plan = pending ?? await _workspace.RestPlans.LoadAsync(saved.Id, offset, default, rules);
                if (IsDisposed || Disposing) return;
                if (plan == null)
                {
                    MessageBox.Show(this, english ? "Plan cleared. A new week will be generated when this account next starts."
                        : "计划已清除。下次启动该账号脚本时，将生成新的 7 天计划。", saved.Name);
                    return;
                }
                using var viewer = new WeeklyRestPlanForm(saved.Name, plan, english, pending != null);
                if (viewer.ShowDialog(this) == DialogResult.Yes)
                {
                    await _workspace.RestPlans.ResetAsync(saved.Id, offset, default, rules);
                    if (!IsDisposed) MessageBox.Show(this, english ? "Plan reset. Restart this account’s script to apply it."
                        : "计划已重置，重启该账号脚本后生效。", saved.Name);
                }
            }
            catch (Exception error) when (AccountEditDialogs.IsSetupError(error))
            {
                if (!IsDisposed) MessageBox.Show(this, error.Message, weekly.Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            finally { if (!weekly.IsDisposed) weekly.Enabled = true; }
        };
        var restRow = Row(rest, offline, weekly);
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
                "定时挂机和 7 天休息计划只能选一种。定时挂机在区间外下线。启用 7 天休息计划后，账号按每天的计划脱战回城，保持在线，休息结束自动恢复挂机。休息期间跳过定时重登。",
                "勾选离线休息后，长休和短休都会退出游戏，保留战网。休息结束后自动登录原角色。请保持战网已登录、最大化并停在魔兽页面。",
                "可添加多个挂机区间。比如 08:00–12:00 和 12:00–16:00 会连续挂机。跨天也不能重叠。",
                "比如填 22:00 上线、06:00 下线，账号会从当天晚上挂到第二天早上。主界面需要一直开着。",
                "定时重登会在填写的时间退出游戏再登录。比如填 23:30, 02:00，就是每天这两个时间各重登一次。若同时开启定时挂机，只在允许上线的时段内重登。",
                "默认按北京时间填写。用其他时区时，点「时区」填写它与 UTC 相差的分钟数。比如 UTC+9 填 540。"
            ], onlineRow, windows, restRow, editor.Card, restartRow, Row(next), help, zoneRow);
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
            if (rest.Checked) online.Checked = false;
            Changed(rest, EventArgs.Empty);
        };
        offline.CheckedChanged += Changed;
        restart.CheckedChanged += Changed;
        windows.Changed += Changed;
        slots.TextChanged += Changed;
        offset.ValueChanged += (_, _) => editor.Select(null);
        editor.Changed += Changed;
        editor.Generate.Click += (_, _) =>
        {
            try
            {
                var draft = ReadSchedule();
                var today = DateOnly.FromDateTime((_workspace?.RestPlans.UtcNow ?? DateTimeOffset.UtcNow)
                    .ToOffset(draft.UtcOffset).DateTime);
                var rules = editor.Rules with { PreviewSeed = Random.Shared.Next(), PreviewStart = today };
                rules.Validate();
                var plan = Infrastructure.Config.WeeklyRestPlanStore.BuildPlan(_account.Id, draft.UtcOffset, today, null, rules);
                using var viewer = new WeeklyRestPlanForm(_account.Name, plan, english, draft: true);
                if (viewer.ShowDialog(this) == DialogResult.Yes) editor.Select(rules.PreviewSeed, today);
            }
            catch (FormatException error)
            {
                MessageBox.Show(this, error.Message, editor.Generate.Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        };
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
            OfflineRest = rest.Checked && offline.Checked,
            RestRules = editor.Rules,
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
            if (draft.OnlineRest) editor.Populate();
            offline.Visible = editor.Card.Visible = draft.OnlineRest;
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
                var normalized = draft.Normalize();
                var upcoming = draft.OnlineRest ? null : DailySchedule.NextOccurrence(normalized, DateTimeOffset.UtcNow);
                next.ForeColor = SettingsPalette.Muted;
                next.Text = draft.OnlineRest
                    ? draft.OfflineRest
                        ? (english ? "Exit the game during breaks, then log back in and resume hunting." : "休息时退出游戏，结束后自动登录并恢复挂机")
                        : (english ? "Rest online as planned, then resume hunting." : "按计划回城在线休息，结束后自动恢复挂机")
                    : UiText.Get("全天挂机");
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
        public Button AddButton { get; }
        public event EventHandler? Changed;
        public DailyWindow First => new(_rows[0].Start.Text, _rows[0].End.Text);
        public List<DailyWindow>? Additional => _rows.Count == 1 ? null :
            _rows.Skip(1).Select(row => new DailyWindow(row.Start.Text, row.End.Text)).ToList();

        public WindowEditor(DailyScheduleSettings settings)
        {
            AddButton = AccountSettingsForm.Button(UiText.Get("＋ 添加挂机区间"), "addDailyWindow");
            Dock = DockStyle.Top;
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;
            FlowDirection = FlowDirection.TopDown;
            WrapContents = false;
            AddWindow(settings.OnlineStart, settings.OnlineEnd);
            foreach (var window in settings.AdditionalWindows ?? []) AddWindow(window.Start, window.End);
            AddButton.Click += (_, _) =>
            {
                AddWindow("", "");
                _rows[^1].Start.Focus();
                Changed?.Invoke(this, EventArgs.Empty);
            };
        }

        private void AddWindow(string from, string until)
        {
            var start = TimeField("", from, UiText.Get("每天上线"));
            var end = TimeField("", until, UiText.Get("下线"));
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
                if (_rows.Count == 1) return;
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
                start.Name = "dailyWindowStart" + suffix;
                end.Name = "dailyWindowEnd" + suffix;
                remove.Name = "removeDailyWindow" + suffix;
                remove.Visible = _rows.Count > 1;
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
