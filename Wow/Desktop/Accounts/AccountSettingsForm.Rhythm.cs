using Wow.Core.Accounts;
using Wow.Core.Localization;
using Wow.Desktop.Shared;

namespace Wow.Desktop.Accounts;

internal sealed partial class AccountSettingsForm
{
    private TabPage CreateRhythmPage()
    {
        var en = UiText.Language == UiText.English;
        var page = Page(en ? "Pace" : "挂机节奏", "rhythmPage");
        page.AutoScroll = true;
        page.Padding = new Padding(14);
        var saved = (_account.Rhythm ?? new()).Normalize();
        var slider = new TrackBar
        {
            Name = "huntPace", Minimum = 0, Maximum = 100, TickFrequency = 10, LargeChange = 5,
            Value = saved.Pace, Width = 370, AccessibleName = page.Text
        };
        var percent = Caption("");
        var preview = Caption("");
        preview.Name = "pacePreview";
        var summary = Caption("");
        var status = Caption(en ? "Changes here are saved automatically for this account." : "本页自动保存，仅对当前账号生效。");
        var reset = Button(en ? $"Reset to {HuntRhythm.DefaultPace}" : "恢复默认", "resetPace");
        var debounce = new System.Windows.Forms.Timer { Interval = 300 };
        var pending = false;
        void Save()
        {
            debounce.Stop();
            if (!pending) return;
            try
            {
                _accounts.SaveRhythm(_account.Id, new() { Pace = slider.Value });
                pending = false;
                status.Text = en ? "Saved for this account. Applies without a restart." : "当前账号已保存，挂机中无需重启。";
            }
            catch (Exception error) when (AccountEditDialogs.IsSetupError(error))
            {
                status.Text = (en ? "Not saved · " : "未保存 · ") + error.Message;
            }
        }
        void UpdatePreview()
        {
            var p = HuntTempo.At(slider.Value);
            percent.Text = $"{slider.Value}%";
            preview.Text = en
                ? $"Break every {p.BreakMin}–{p.BreakMax} min   ·   Rest {p.RestMin}–{p.RestMax} sec   ·   Jump {p.JumpPercent}%"
                : $"休息间隔 {p.BreakMin}～{p.BreakMax} 分钟   ·   休息 {p.RestMin}～{p.RestMax} 秒   ·   长直线跳跃 {p.JumpPercent}%";
            summary.Text = en
                ? $"Open a panel every {p.PanelMin}–{p.PanelMax} sec   ·   Check bags after loot {p.BagPercent}%"
                : $"查看窗口间隔 {p.PanelMin}～{p.PanelMax} 秒   ·   拾取后看背包 {p.BagPercent}%";
        }
        reset.Click += (_, _) => slider.Value = HuntRhythm.DefaultPace;
        slider.ValueChanged += (_, _) =>
        {
            UpdatePreview();
            pending = true;
            status.Text = en ? "Saving…" : "正在保存…";
            debounce.Stop();
            debounce.Start();
        };
        debounce.Tick += (_, _) => Save();
        FormClosing += (_, _) => Save();
        Disposed += (_, _) => debounce.Dispose();
        UpdatePreview();
        var pace = SettingsLayout.Section(en ? "Hunting pace" : "挂机节奏",
            Row(Caption(en ? "Relaxed" : "悠闲"), slider, Caption(en ? "Focused" : "专注"), percent, reset),
            Row(preview), Row(summary),
            Row(Caption(en ? "Only actions drawn at startup are used. Moving the slider keeps that selection."
                : "跳跃和查看窗口仅在启动时抽中后生效，拖动滑块不会重新抽选。")), Row(status));
        var rest = SettingsLayout.Section(en ? "Automatic rest" : "自动休息",
            Row(Caption(en ? "Rest on safe ground nearby. If a patrol approaches, find another spot."
                : "脚本自动选择附近的安全空地。巡逻怪靠近时，重新选点并绕开怪物。")),
            Row(Caption(en ? "Travel and combat pause the timer. Rest resumes once the area is safe."
                : "移动和反击期间暂停计时，周围安全后继续休息。")));
        page.Controls.Add(SettingsLayout.Column(Padding.Empty, pace, rest));
        return page;
    }
}
