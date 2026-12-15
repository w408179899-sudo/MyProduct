using Wow.Application.Scheduling;
using Wow.Core.Accounts;
using Wow.Core.Localization;
using Wow.Desktop.Shared;

namespace Wow.Desktop.Accounts;

internal static class AccountEditDialogs
{
    public static bool ShowSchedule(IWin32Window owner, AccountProfile account, Action<DailyScheduleSettings> save)
    {
        var settings = account.Schedule ?? new DailyScheduleSettings();
        using var dialog = new EditDialog(UiText.Get("后台任务计划"), "accountScheduleDialog") { MinimumSize = new Size(470, 0) };
        var window = new CheckBox { Text = UiText.Get("启用每日运行窗口"), Name = "dailyWindowEnabled", Checked = settings.OnlineEnabled && !settings.OnlineRest,
            AutoSize = true };
        var windows = new AccountSettingsForm.WindowEditor(settings);
        var scroll = new Panel { Dock = DockStyle.Fill, AutoScroll = true };
        scroll.Controls.Add(windows);
        var rest = new CheckBox { Text = UiText.Get("空闲期间在线休息"), Name = "dailyOnlineRest",
            Checked = settings.OnlineRest, AutoSize = true };
        var rests = new AccountSettingsForm.WindowEditor(settings, rest: true);
        var restScroll = new Panel { Dock = DockStyle.Fill, AutoScroll = true };
        restScroll.Controls.Add(rests);
        var restRow = new FlowLayoutPanel { Dock = DockStyle.Fill };
        restRow.Controls.AddRange([rest, rests.AddButton]);
        dialog.MinimumSize = new Size(620, 0);
        var restart = new CheckBox { Text = UiText.Get("启用每日重启"), Name = "dailyRestartEnabled", Checked = settings.RestartEnabled,
            AutoSize = true };
        var slots = new TextBox { Name = "dailyRestartTimes", Text = string.Join(", ", settings.RestartTimes ?? []),
            PlaceholderText = UiText.Get("例如 12:00, 18:00"), Dock = DockStyle.Fill };
        var offset = new NumericUpDown
        {
            Name = "dailyUtcOffsetMinutes", Minimum = -840, Maximum = 840,
            Value = Math.Clamp((decimal)settings.UtcOffset.TotalMinutes, -840, 840), Width = 100
        };
        dialog.AddField("", window);
        dialog.AddField("", windows.AddButton);
        dialog.AddField("", scroll, 144);
        dialog.AddField("", restRow, 44);
        dialog.AddField("", restScroll, 144);
        dialog.AddField("", restart);
        dialog.AddField(UiText.Get("重启时间"), slots);
        dialog.AddField(UiText.Get("UTC 分钟"), offset);
        window.CheckedChanged += (_, _) =>
        {
            if (window.Checked) rest.Checked = false;
            RefreshWindows();
        };
        rest.CheckedChanged += (_, _) =>
        {
            if (rest.Checked) window.Checked = false;
            if (rest.Checked && rests.All.Count == 0)
                rests.SeedGaps(new DailyScheduleSettings { OnlineEnabled = true, OnlineStart = windows.First.Start,
                    OnlineEnd = windows.First.End, AdditionalWindows = windows.Additional });
            RefreshWindows();
        };
        void RefreshWindows()
        {
            windows.Enabled = windows.AddButton.Enabled = window.Checked;
            restScroll.Enabled = rests.AddButton.Enabled = rest.Checked;
        }
        restart.CheckedChanged += (_, _) => slots.Enabled = restart.Checked;
        RefreshWindows();
        slots.Enabled = restart.Checked;
        dialog.SetSave(() =>
        {
            var draft = new DailyScheduleSettings
            {
                OnlineEnabled = window.Checked,
                OnlineRest = rest.Checked,
                RestWindows = rest.Checked || rests.All.Count > 0 ? rests.All : null,
                OnlineStart = windows.First.Start,
                OnlineEnd = windows.First.End,
                AdditionalWindows = windows.Additional,
                RestartEnabled = restart.Checked,
                RestartTimes = SplitRestartTimes(slots.Text),
                UtcOffset = TimeSpan.FromMinutes(decimal.ToInt32(offset.Value))
            }.Normalize();
            return () => save(draft);
        });
        return OwnedDialogs.Show(dialog, owner) == DialogResult.OK;
    }

    internal static List<string> SplitRestartTimes(string text) =>
        text.Split([',', '，', ';', '；'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();

    internal static bool IsSetupError(Exception error) => error is ArgumentException or InvalidOperationException or FormatException
        or IOException or InvalidDataException or UnauthorizedAccessException or TimeoutException;

    internal static void BindSave(Form dialog, Button submit, Label status, Func<Action> capture)
    {
        var saving = false;
        var closeAfterSave = false;
        dialog.FormClosing += (_, args) =>
        {
            if (!saving) return;
            closeAfterSave = true;
            args.Cancel = true;
        };
        submit.Click += async (_, _) =>
        {
            if (saving) return;
            saving = true;
            submit.Enabled = false;
            status.Text = UiText.Get("正在保存…");
            try
            {
                var commit = capture();
                if (dialog.CancelButton is Control cancel) cancel.Enabled = false;
                await Task.Run(commit);
                saving = false;
                dialog.DialogResult = DialogResult.OK;
            }
            catch (Exception error) when (IsSetupError(error))
            {
                if (!dialog.IsDisposed) status.Text = UiText.Get(error.Message);
            }
            finally
            {
                saving = false;
                if (!dialog.IsDisposed)
                {
                    submit.Enabled = true;
                    if (dialog.CancelButton is Control cancel) cancel.Enabled = true;
                    if (closeAfterSave && dialog.DialogResult != DialogResult.OK) dialog.BeginInvoke(dialog.Close);
                }
            }
        };
    }

    internal sealed class EditDialog : Form
    {
        private readonly TableLayoutPanel _fields = new()
        {
            Dock = DockStyle.Top, AutoSize = true, ColumnCount = 2, Padding = new Padding(17, 12, 17, 12)
        };
        private readonly Button _save = DesktopTheme.Button(UiText.Get("保存"), "saveAccountEdit", primary: true);
        private readonly Label _message = new()
        {
            Dock = DockStyle.Fill, AutoSize = true, ForeColor = SettingsPalette.Danger,
            Margin = new Padding(3, 2, 3, 2)
        };

        public EditDialog(string title, string name)
        {
            Name = name;
            Text = title;
            StartPosition = FormStartPosition.CenterParent;
            ShowInTaskbar = false;
            MinimizeBox = MaximizeBox = false;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            AutoScaleMode = AutoScaleMode.Dpi;
            Font = new Font("Microsoft YaHei UI", 10);
            ClientSize = new Size(484, 130);
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;
            _fields.SuspendLayout();
            _fields.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, UiText.Language == UiText.English ? 125 : 89));
            _fields.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            Controls.Add(_fields);
        }

        public void AddField(string label, Control field, int height = 38)
        {
            var row = _fields.RowCount++;
            _fields.RowStyles.Add(new RowStyle(SizeType.Absolute, height));
            _fields.Controls.Add(new Label
            {
                Text = label, Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft, Margin = Padding.Empty
            }, 0, row);
            var editor = SettingsLayout.Field(field);
            if (editor is SettingsLayout.InputFrame) editor.Anchor = AnchorStyles.Left;
            _fields.Controls.Add(editor, 1, row);
        }

        public void SetSave(Func<Action> capture)
        {
            var row = _fields.RowCount++;
            _fields.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            _fields.Controls.Add(_message, 0, row);
            _fields.SetColumnSpan(_message, 2);
            var cancel = DesktopTheme.Button(UiText.Get("取消"), "cancelAccountEdit");
            cancel.DialogResult = DialogResult.Cancel;
            var buttons = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.RightToLeft };
            buttons.Controls.AddRange([cancel, _save]);
            AddField("", buttons);
            AcceptButton = _save;
            CancelButton = cancel;
            _fields.ResumeLayout(false);
            DesktopTheme.Apply(this);
            BindSave(this, _save, _message, capture);
        }
    }
}
