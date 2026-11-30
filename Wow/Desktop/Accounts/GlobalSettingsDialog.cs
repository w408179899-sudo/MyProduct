using Wow.Core.Configuration;
using Wow.Desktop.Shared;

namespace Wow.Desktop.Accounts;

internal sealed class GlobalSettingsDialog : Form
{
    private readonly CheckBox _closeToTray = new()
    {
        Name = "closeToTray", Text = "关闭窗口时最小化到系统托盘", AutoSize = true, Margin = new Padding(0, 8, 0, 12)
    };
    private readonly Label _message = new() { AutoSize = true, ForeColor = SettingsPalette.Danger, Margin = new Padding(0, 6, 0, 0) };

    public GlobalSettingsDialog(string product, ManagerSettings settings, Action<IWin32Window> hardware, Action configDirectory,
        Action logsDirectory, Action<IWin32Window> authorization, Action<ManagerSettings> save)
    {
        Name = "globalSettingsDialog";
        Text = product + " · 全局设置";
        Font = new Font("Microsoft YaHei UI", 10);
        AutoScaleMode = AutoScaleMode.Dpi;
        StartPosition = FormStartPosition.CenterParent;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        ShowInTaskbar = MinimizeBox = MaximizeBox = false;
        ClientSize = new Size(560, 265);
        _closeToTray.Checked = settings.CloseToTray;

        var root = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill, Padding = new Padding(20, 16, 16, 16),
            FlowDirection = FlowDirection.TopDown, WrapContents = false
        };
        Controls.Add(root);
        root.Controls.Add(_closeToTray);
        var fileLogging = new CheckBox { Text = "保存诊断日志", AutoSize = true, Checked = settings.EnableFileLogging };
        root.Controls.Add(fileLogging);
        var limits = new FlowLayoutPanel { AutoSize = true, Margin = Padding.Empty, WrapContents = false };
        var retention = new NumericUpDown { Minimum = 1, Maximum = (int)TimeSpan.MaxValue.TotalHours,
            Value = settings.LogRetentionHours, Width = 90, Name = "logRetentionHours" };
        var logSize = new NumericUpDown { Minimum = 1, Maximum = int.MaxValue,
            Value = settings.LogDirectoryMiB, Width = 90, Name = "logDirectoryMiB" };
        limits.Controls.AddRange([new Label { Text = "保留小时数", AutoSize = true }, retention,
            new Label { Text = "日志上限 MiB", AutoSize = true }, logSize]);
        root.Controls.Add(limits);
        var links = new FlowLayoutPanel { AutoSize = true, Margin = Padding.Empty, WrapContents = false };
        links.Controls.AddRange([
            Button("硬件配置", "openHardware", () => hardware(this)),
            Button("配置目录", "openConfig", configDirectory),
            Button("管理日志", "openManagerLogs", logsDirectory),
            Button("授权状态", "authorizationStatus", () => authorization(this))
        ]);
        root.Controls.Add(links);
        var buttons = new FlowLayoutPanel { AutoSize = true, Margin = new Padding(0, 12, 0, 0), WrapContents = false };
        var saveButton = DesktopTheme.Button("保存设置", "saveGlobalSettings", primary: true);
        saveButton.Margin = new Padding(0, 2, 9, 2);
        var cancel = DesktopTheme.Button("取消", "cancelGlobalSettings");
        cancel.DialogResult = DialogResult.Cancel;
        buttons.Controls.AddRange([saveButton, cancel]);
        root.Controls.Add(buttons);
        root.Controls.Add(_message);
        AcceptButton = saveButton;
        CancelButton = cancel;
        DesktopTheme.Apply(this);
        AccountEditDialogs.BindSave(this, saveButton, _message, () =>
        {
            var draft = settings with { CloseToTray = _closeToTray.Checked, EnableFileLogging = fileLogging.Checked,
                LogRetentionHours = (int)retention.Value, LogDirectoryMiB = (int)logSize.Value };
            return () => save(draft);
        });
    }

    private Button Button(string text, string name, Action click, bool primary = false)
    {
        var button = DesktopTheme.Button(text, name, primary);
        button.Margin = new Padding(0, 2, 9, 2);
        button.Click += (_, _) =>
        {
            try { click(); }
            catch (Exception error) when (AccountEditDialogs.IsSetupError(error)) { _message.Text = error.Message; }
        };
        return button;
    }
}
