using Wow.Application.Accounts;
using Wow.Core.Accounts;
using Wow.Core.Localization;
using Wow.Desktop.Shared;

namespace Wow.Desktop.Accounts;

internal sealed partial class AccountSettingsForm
{
    private BehaviorValuesForm? _behaviorValues;

    private TabPage CreateRhythmPage()
    {
        var en = UiText.Language == UiText.English;
        var page = Page(en ? "Behavior" : "行为模型", "rhythmPage");
        page.AutoScroll = true;
        page.Padding = new Padding(14);
        var saved = _account.Rhythm ?? new HuntRhythm();
        var dynamicBehavior = Check(en ? "Enable a dynamic behavior profile" : "启用动态行为模型", "dynamicBehavior");
        dynamicBehavior.Checked = saved.DynamicBehavior;
        var count = BehaviorCatalog.All.Count;
        var view = Button(en ? $"View all {count} values" : $"查看全部 {count} 个游标", "viewBehaviorValues");
        var summary = Caption("");
        summary.Name = "behaviorSummary";
        AccountWorkerView? latest = _workspace?.Runtime.Get(_account.Id);
        void RefreshModel()
        {
            summary.Text = BehaviorValuesForm.Summary(latest, dynamicBehavior.Checked, en, out _);
            if (_behaviorValues is { IsDisposed: false } viewer) viewer.Display(latest, dynamicBehavior.Checked);
        }
        RefreshModel();
        view.Click += (_, _) =>
        {
            if (_behaviorValues is not { IsDisposed: false } viewer)
            {
                viewer = _behaviorValues = new BehaviorValuesForm(_account.Name, en);
                viewer.Show(this);
            }
            RefreshModel();
            if (viewer.WindowState == FormWindowState.Minimized) viewer.WindowState = FormWindowState.Normal;
            viewer.Activate();
        };
        _refreshBehavior = worker =>
        {
            latest = worker;
            RefreshModel();
        };
        var status = Caption(en ? "Changes here are saved automatically for this account." : "本页自动保存，仅对当前账号生效。");
        var debounce = new System.Windows.Forms.Timer { Interval = 300 };
        var pending = false;
        void Save()
        {
            debounce.Stop();
            if (!pending) return;
            try
            {
                _accounts.SaveRhythm(_account.Id, new() { DynamicBehavior = dynamicBehavior.Checked });
                pending = false;
                status.Text = en ? "Saved for this account. Applies without a restart." : "当前账号已保存，挂机中无需重启。";
            }
            catch (Exception error) when (AccountEditDialogs.IsSetupError(error))
            {
                status.Text = (en ? "Not saved · " : "未保存 · ") + error.Message;
            }
        }
        dynamicBehavior.CheckedChanged += (_, _) =>
        {
            RefreshModel();
            pending = true;
            status.Text = en ? "Saving…" : "正在保存…";
            debounce.Stop();
            debounce.Start();
        };
        debounce.Tick += (_, _) => Save();
        FormClosing += (_, _) => Save();
        Disposed += (_, _) => debounce.Dispose();
        var model = SettingsLayout.Section(en ? "Behavior profile" : "行为模型",
            Row(dynamicBehavior, view), Row(summary), Row(status),
            Row(Caption(en ? "Updates every 1–3 hours. Turn off to restore default timings and startup choices."
                : "每 1～3 小时更新一次。关闭后恢复默认行为参数和启动时的选择。")),
            Row(Caption(en ? "Mixed selection can shift by up to 10 percentage points. 0% and 100% stay fixed."
                : "仅混合选怪的鼠标首选概率可上下浮动 10 个百分点，0% 和 100% 保持固定。")));
        var rest = SettingsLayout.Section(en ? "Automatic rest" : "自动休息",
            Row(Caption(en ? "Rest on safe ground nearby. If a patrol approaches, find another spot."
                : "脚本自动选择附近的安全空地。巡逻怪靠近时，重新选点并绕开怪物。")),
            Row(Caption(en ? "Travel and combat pause the timer. Rest resumes once the area is safe."
                : "移动和反击期间暂停计时，周围安全后继续休息。")));
        page.Controls.Add(SettingsLayout.Column(Padding.Empty, model, rest));
        return page;
    }
}
