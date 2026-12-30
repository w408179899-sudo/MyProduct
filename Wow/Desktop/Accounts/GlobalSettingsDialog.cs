using Wow.Core.Configuration;
using Wow.Core.Localization;
using Wow.Desktop.Shared;

namespace Wow.Desktop.Accounts;

internal sealed class GlobalSettingsDialog : Form
{
    private static readonly LanguageOption[] Languages =
    [
        new(UiText.Chinese, "中文"),
        new(UiText.English, "English")
    ];
    private readonly CheckBox _closeToTray = new()
    {
        Name = "closeToTray", Text = UiText.Get("关闭窗口时最小化到系统托盘"), AutoSize = true, Margin = new Padding(3, 5, 3, 4)
    };
    private readonly Label _message = new() { AutoSize = true, ForeColor = SettingsPalette.Danger, Margin = new Padding(0, 6, 0, 0) };

    public GlobalSettingsDialog(string product, ManagerSettings settings, Action<IWin32Window> hardware, Action configDirectory,
        Action logsDirectory, Action<IWin32Window> authorization, Action<ManagerSettings> save,
        string navigationDirectory, Action<string> saveNavigationDirectory)
    {
        Name = "globalSettingsDialog";
        Text = product + UiText.Get(" · 全局设置");
        Font = new Font("Microsoft YaHei UI", 10);
        AutoScaleMode = AutoScaleMode.Dpi;
        StartPosition = FormStartPosition.CenterParent;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        ShowInTaskbar = MinimizeBox = MaximizeBox = false;
        ClientSize = new Size(680, 510);
        _closeToTray.Checked = settings.CloseToTray;

        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, Padding = new Padding(16, 12, 16, 12), ColumnCount = 1, RowCount = 3
        };
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        var viewport = new Panel { Dock = DockStyle.Fill, AutoScroll = true, Margin = Padding.Empty };
        var sections = new TableLayoutPanel
        {
            Dock = DockStyle.Top, ColumnCount = 1, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink
        };
        sections.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        viewport.Controls.Add(sections);
        root.Controls.Add(viewport, 0, 0);
        Controls.Add(root);
        var language = new ComboBox
        {
            Name = "uiLanguage", DropDownStyle = ComboBoxStyle.DropDownList, Width = 160,
            DisplayMember = nameof(LanguageOption.Label)
        };
        language.Items.AddRange(Languages);
        language.SelectedIndex = Array.FindIndex(Languages, option => option.Code == UiText.NormalizeLanguage(settings.UiLanguage));
        var languageRow = new FlowLayoutPanel { AutoSize = true, Margin = Padding.Empty, WrapContents = false };
        SettingsLayout.AddRowFields(languageRow, new Label
        {
            Text = UiText.Get("语言"), AutoSize = true, Anchor = AnchorStyles.Left
        }, language);
        sections.Controls.Add(SettingsLayout.Section(UiText.Get("软件偏好"), languageRow, _closeToTray), 0, 0);
        var fileLogging = new CheckBox
        {
            Name = "enableGlobalFileLogging", Text = UiText.Get("保存诊断日志"), AutoSize = true, Checked = settings.EnableFileLogging
        };
        var limits = new FlowLayoutPanel { AutoSize = true, Margin = Padding.Empty, WrapContents = false };
        var retention = new NumericUpDown { Minimum = 1, Maximum = (int)TimeSpan.MaxValue.TotalHours,
            Value = settings.LogRetentionHours, Width = 90, Name = "logRetentionHours" };
        var logSize = new NumericUpDown { Minimum = 1, Maximum = int.MaxValue,
            Value = settings.LogDirectoryMiB, Width = 90, Name = "logDirectoryMiB" };
        SettingsLayout.AddRowFields(limits, new Label { Text = UiText.Get("保留小时数"), AutoSize = true }, retention,
            new Label { Text = UiText.Get("日志上限 MiB"), AutoSize = true }, logSize);
        var dmaCache = new NumericUpDown { Minimum = ManagerSettings.DmaTickPeriodMs, Maximum = int.MaxValue,
            Increment = ManagerSettings.DmaTickPeriodMs, Value = settings.ReadCacheMs, Width = 90, Name = "readCacheMs" };
        var dmaCacheRow = new FlowLayoutPanel { AutoSize = true, Margin = new(0, 6, 0, 0), WrapContents = false };
        SettingsLayout.AddRowFields(dmaCacheRow, new Label { Text = "HC", AutoSize = true,
            Anchor = AnchorStyles.Left }, dmaCache);
        sections.Controls.Add(SettingsLayout.Section(UiText.Get("诊断日志"), fileLogging, limits), 0, 1);
        var clientDirectory = new TextBox
        {
            Name = "globalNavigationClientDirectory", Text = navigationDirectory, Width = 355,
            PlaceholderText = UiText.Get("留空自动查找"), BackColor = SettingsPalette.Input
        };
        var directoryRow = new FlowLayoutPanel { AutoSize = true, Margin = new(0, 8, 0, 0), WrapContents = false };
        SettingsLayout.AddRowFields(directoryRow, new Label { Text = UiText.Get("客户端目录"), AutoSize = true, Anchor = AnchorStyles.Left },
            clientDirectory, Button(UiText.Get("选择目录"), "browseGlobalNavigationClient", () =>
            {
                using var folder = new FolderBrowserDialog
                {
                    Description = UiText.Get("选择魔兽世界安装目录"), SelectedPath = clientDirectory.Text.Trim()
                };
                if (folder.ShowDialog(this) == DialogResult.OK) clientDirectory.Text = folder.SelectedPath;
            }));
        var preparedMap = new CheckBox
        {
            Name = "usePreparedNavigationMap", AutoSize = true, Checked = settings.UsePreparedNavigationMap,
            Text = UiText.Get("使用本地大缓存地图（关闭后按需生成，重启软件生效）")
        };
        var links = new FlowLayoutPanel { AutoSize = true, Margin = Padding.Empty, WrapContents = false };
        links.Controls.AddRange([
            Button(UiText.Get("硬件配置"), "openHardware", () => hardware(this)),
            Button(UiText.Get("配置目录"), "openConfig", configDirectory),
            Button(UiText.Get("管理日志"), "openManagerLogs", logsDirectory),
            Button(UiText.Get("授权状态"), "authorizationStatus", () => authorization(this))
        ]);
        sections.Controls.Add(SettingsLayout.Section(UiText.Get("游戏和设备"), directoryRow, preparedMap, dmaCacheRow, links), 0, 2);
        var buttons = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill, AutoSize = true, Margin = new Padding(0, 6, 0, 0), WrapContents = false,
            FlowDirection = FlowDirection.RightToLeft
        };
        var saveButton = DesktopTheme.Button(UiText.Get("保存设置"), "saveGlobalSettings", primary: true);
        saveButton.Margin = new Padding(0, 2, 9, 2);
        saveButton.MinimumSize = new Size(104, 34);
        var cancel = DesktopTheme.Button(UiText.Get("取消"), "cancelGlobalSettings");
        cancel.DialogResult = DialogResult.Cancel;
        buttons.Controls.AddRange([saveButton, cancel]);
        root.Controls.Add(_message, 0, 1);
        root.Controls.Add(buttons, 0, 2);
        AcceptButton = saveButton;
        CancelButton = cancel;
        DesktopTheme.Apply(this);
        AccountEditDialogs.BindSave(this, saveButton, _message, () =>
        {
            var draft = settings with { UiLanguage = ((LanguageOption)language.SelectedItem!).Code,
                UsePreparedNavigationMap = preparedMap.Checked, CloseToTray = _closeToTray.Checked, EnableFileLogging = fileLogging.Checked,
                LogRetentionHours = (int)retention.Value, LogDirectoryMiB = (int)logSize.Value, ReadCacheMs = (int)dmaCache.Value };
            draft.ValidateReadCache();
            var directory = clientDirectory.Text.Trim();
            return () =>
            {
                if (!string.Equals(directory, navigationDirectory, StringComparison.OrdinalIgnoreCase))
                    saveNavigationDirectory(directory);
                if (draft != settings) save(draft);
            };
        });
    }

    private Button Button(string text, string name, Action click, bool primary = false)
    {
        var button = DesktopTheme.Button(text, name, primary);
        button.Margin = new Padding(0, 2, 9, 2);
        button.Click += (_, _) =>
        {
            try { click(); }
            catch (Exception error) when (AccountEditDialogs.IsSetupError(error)) { _message.Text = UiText.Get(error.Message); }
        };
        return button;
    }

    private sealed record LanguageOption(string Code, string Label);
}
