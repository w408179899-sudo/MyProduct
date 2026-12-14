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
        var restart = Check(UiText.Get("定时重登"), "dailyRestartEnabled");
        online.Checked = schedule.OnlineEnabled;
        restart.Checked = schedule.RestartEnabled;

        var start = TimeField("dailyWindowStart", schedule.OnlineStart, UiText.Get("每天上线"));
        var end = TimeField("dailyWindowEnd", schedule.OnlineEnd, UiText.Get("下线"));
        var slots = TextField("dailyRestartTimes");
        slots.Width = 168;
        slots.Text = string.Join(", ", schedule.RestartTimes ?? []);
        slots.AccessibleName = UiText.Get("每天时间");
        slots.PlaceholderText = UiText.Get("例如 12:00, 18:00");

        var startField = ScheduleField(UiText.Get("每天上线"), start);
        var endField = ScheduleField(UiText.Get("下线"), end);
        var slotsField = ScheduleField(UiText.Get("每天时间"), slots);
        var separator = Caption(UiText.Get("多个时间用逗号分隔"));
        var onlineOff = Caption(UiText.Get("未开启"));
        var restartOff = Caption(UiText.Get("未开启"));
        var onlineRow = Row(online, onlineOff, startField, endField);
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
                "比如填 22:00 上线、06:00 下线，账号会从当天晚上挂到第二天早上。主界面需要一直开着。",
                "定时重登会在填写的时间退出游戏再登录。比如填 23:30, 02:00，就是每天这两个时间各重登一次。若同时开启定时挂机，只在允许上线的时段内重登。",
                "默认按北京时间填写。用其他时区时，点「时区」填写它与 UTC 相差的分钟数。比如 UTC+9 填 540。"
            ], onlineRow, restartRow, Row(next), help, zoneRow);
        card.Name = "accountDailySchedule";
        onlineRow.WrapContents = restartRow.WrapContents = help.WrapContents = true;

        var zoneOpen = false;
        zone.LinkClicked += (_, _) =>
        {
            zoneOpen = !zoneOpen;
            zoneRow.Visible = zoneOpen;
        };
        online.CheckedChanged += Changed;
        restart.CheckedChanged += Changed;
        start.TextChanged += Changed;
        end.TextChanged += Changed;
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
            OnlineStart = start.Text,
            OnlineEnd = end.Text,
            RestartEnabled = restart.Checked,
            RestartTimes = AccountEditDialogs.SplitRestartTimes(slots.Text),
            UtcOffset = TimeSpan.FromMinutes(decimal.ToInt32(offset.Value))
        };

        void RefreshSchedule()
        {
            var draft = ReadSchedule();
            startField.Visible = endField.Visible = draft.OnlineEnabled;
            slotsField.Visible = separator.Visible = draft.RestartEnabled;
            onlineOff.Visible = !draft.OnlineEnabled;
            restartOff.Visible = !draft.RestartEnabled;
            next.Parent!.Visible = help.Visible = draft.Enabled;
            zoneRow.Visible = draft.Enabled && zoneOpen;
            if (!draft.Enabled) return;

            var utc = draft.UtcOffset;
            clock.Text = utc == DailySchedule.Offset ? UiText.Get("北京时间（24 小时制）") :
                UiText.Format("UTC{0}{1}（24 小时制）", utc < TimeSpan.Zero ? "−" : "+",
                    utc.Duration().ToString(@"hh\:mm", CultureInfo.InvariantCulture));
            try
            {
                var upcoming = DailySchedule.NextOccurrence(draft.Normalize(), DateTimeOffset.UtcNow);
                if (upcoming is not null)
                {
                    var action = upcoming.Action switch
                    {
                        DailyScheduleAction.Start => UiText.Get("上线"),
                        DailyScheduleAction.Exit => UiText.Get("下线"),
                        _ => UiText.Get("重登")
                    };
                    next.ForeColor = SettingsPalette.Muted;
                    next.Text = UiText.Format("下一计划时间  {0:MM-dd HH:mm} {1}", upcoming.Occurrence, action);
                }
            }
            catch (FormatException error)
            {
                next.ForeColor = SettingsPalette.Danger;
                next.Text = UiText.Get(error.Message);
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
