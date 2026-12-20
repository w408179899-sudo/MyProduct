using Wow.Application.Scheduling;

namespace Wow.Desktop.Accounts;

internal sealed class WeeklyRestPlanForm : Form
{
    internal WeeklyRestPlanForm(string account, WeeklyRestPlan plan, bool en, bool pending = false, bool draft = false)
    {
        Name = "weeklyRestViewer";
        Text = (en ? "7-day rest plan · " : "7 天休息计划 · ") + account;
        StartPosition = FormStartPosition.CenterParent;
        AutoScaleMode = AutoScaleMode.Dpi;
        Font = new Font("Microsoft YaHei UI", 9.5f);
        ClientSize = new Size(760, 530);
        MinimumSize = new Size(700, 480);
        Padding = new Padding(16);
        BackColor = Color.White;
        var zone = "UTC" + (plan.UtcOffset < TimeSpan.Zero ? "−" : "+") + plan.UtcOffset.Duration().ToString(@"hh\:mm");
        var header = new Label
        {
            Dock = DockStyle.Top, Height = 54,
            Text = zone + (en ? "    Enable the plan in account settings to follow these times.\nSelect a date for details. Hunting resumes after each break."
                : "    在账号设置中勾选「启用 7 天休息计划」并保存后生效。\n选择日期查看明细。休息期间保持在线，结束后自动恢复挂机。")
        };
        if (pending)
            header.Text = zone + (en ? "    New plan preview. Restart this account’s script to apply it."
                : "    以下为新计划，重启该账号脚本后生效。当前脚本继续执行原计划。");
        if (draft)
            header.Text = zone + (en ? "    Preview only. Choose this plan, then save account settings."
                : "    手动生成预览。点击「使用此计划」后，保存账号设置才会生效。");
        var days = new DataGridView
        {
            Name = "weeklyRestDays", Dock = DockStyle.Top, Height = 244,
            ReadOnly = true, AllowUserToAddRows = false, AllowUserToDeleteRows = false,
            AllowUserToResizeRows = false, RowHeadersVisible = false, MultiSelect = false,
            SelectionMode = DataGridViewSelectionMode.FullRowSelect, BackgroundColor = Color.White,
            BorderStyle = BorderStyle.None, AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
            ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.AutoSize
        };
        days.RowTemplate.Height = 29;
        days.AlternatingRowsDefaultCellStyle.BackColor = Color.FromArgb(245, 249, 252);
        void Column(string key, string title, int weight) => days.Columns.Add(new DataGridViewTextBoxColumn
        {
            Name = key, HeaderText = title, FillWeight = weight, SortMode = DataGridViewColumnSortMode.NotSortable
        });
        Column("date", en ? "Date" : "日期", 22);
        Column("total", en ? "Daily total" : "当日累计", 17);
        Column("carry", en ? "Carry-in" : "昨日延续", 16);
        Column("long", en ? "Long rest" : "长休息时段", 30);
        Column("count", en ? "Total rests" : "休息总次数", 19);
        static string Time(int minutes) => $"{minutes / 60:00}:{minutes % 60:00}";
        string Range(RestSlot slot) => Time(slot.Start) + " – " +
            (slot.End >= 1440 ? (en ? "+1d " : "次日 ") : "") + Time(slot.End % 1440);
        foreach (var day in plan.Days)
            days.Rows.Add(day.Date.ToString("yyyy-MM-dd"), Time(day.TargetMinutes), Time(day.CarryMinutes),
                day.ExtraLong.Length == 0 ? Range(day.LongRest) : day.LongRests.Count() + (en ? " · See details" : " 次 · 见明细"), day.RestCount);
        var detail = new TextBox
        {
            Name = "weeklyRestDetail", Multiline = true, ReadOnly = true, Dock = DockStyle.Fill,
            BorderStyle = BorderStyle.None, ScrollBars = ScrollBars.Vertical, BackColor = Color.White
        };
        void ShowDay()
        {
            var day = plan.Days[days.CurrentRow?.Index ?? 0];
            var lines = new List<string> { day.Date.ToString("yyyy-MM-dd") + (en ? "    Planned intervals" : "    计划明细") };
            if (day.CarryMinutes > 0)
                lines.Add("00:00 – " + Time(day.CarryMinutes) + (en ? "    From yesterday" : "    昨日长休息延续"));
            foreach (var slot in day.Slots)
            {
                var kind = day.LongRests.Contains(slot) ? (en ? "Long rest" : "长休息") : (en ? "Ordinary rest" : "普通休息");
                lines.Add($"{Range(slot)}    {kind}    {Time(slot.Minutes)}");
            }
            detail.Lines = lines.ToArray();
        }
        days.CurrentCellChanged += (_, _) => ShowDay();
        var clear = new Button
        {
            Name = "clearWeeklyRestPlan", AutoSize = true,
            Text = draft ? (en ? "Use this plan" : "使用此计划") : en ? "Reset plan. Restart script to apply" : "重置计划. 重启脚本生效"
        };
        clear.Click += (_, _) => DialogResult = DialogResult.Yes;
        var footer = new FlowLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, FlowDirection = FlowDirection.RightToLeft };
        footer.Controls.Add(clear);
        Controls.AddRange([detail, days, header, footer]);
        ShowDay();
    }
}
