using Wow.Application.Accounts;
using Wow.Core.Accounts;
using Wow.Desktop.Shared;

namespace Wow.Desktop.Accounts;

internal sealed partial class AccountSettingsForm : Form
{
    private readonly AccountProfile _account;
    private readonly AccountSetup _accounts;
    private readonly IAccountSchemeStore _schemes;
    private readonly Label _status = new() { Name = "accountSettingsStatus", Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft, AutoEllipsis = true };
    private readonly Button _save = Button("保存账号设置", "saveAccountSettings");
    private readonly TabControl _tabs = new() { Name = "accountSettingsTabs", Dock = DockStyle.Fill };
    private readonly TabControl _pathTabs = new() { Name = "pathSettingsTabs", Dock = DockStyle.Fill };
    private readonly TabPage _pathPage = Page("路径", "pathSettingsPage");
    private readonly RouteSettingsEditor _reviveRoute = new("reviveRoute", revive: true);
    private readonly RouteSettingsEditor _huntRoute = new("huntRoute", revive: false);
    private readonly ObstacleSettingsEditor _obstacle = new();
    private readonly NumericUpDown _pointSpacing = Number("pathPointSpacing", 0.3m, 100, 1);
    private readonly TextBox _targetNames = new()
    {
        Name = "targetNames", Multiline = true, Dock = DockStyle.Fill, ScrollBars = ScrollBars.Vertical,
        BackColor = SettingsPalette.Input
    };
    private readonly TextBox _name = TextField("accountName");
    private readonly TextBox _login = TextField("gameLoginAccount");
    private readonly TextBox _password = TextField("gameLoginPassword");
    private readonly CheckBox _clearPassword = Check("清除已保存密码", "clearSavedPassword");
    private readonly CheckBox _logging = Check("保存此后台的诊断日志", "enableAccountFileLogging");
    private bool _loading;
    private string _accountName;

    public bool HasSaved { get; private set; }

    public AccountSettingsForm(AccountProfile account, AccountSetup accounts, IAccountSchemeStore schemes)
    {
        _account = account;
        _accounts = accounts;
        _schemes = schemes;
        _accountName = account.Name;
        Name = "accountConfigurationDialog";
        Text = $"账号设置 - {account.Name}";
        StartPosition = FormStartPosition.CenterParent;
        ShowInTaskbar = MinimizeBox = false;
        AutoScaleMode = AutoScaleMode.Dpi;
        Font = new Font("Microsoft YaHei UI", 10);
        BackColor = SettingsPalette.Page;
        ForeColor = SettingsPalette.Text;
        ClientSize = new Size(946, 670);
        MinimumSize = new Size(770, 560);

        var root = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2, Padding = new Padding(8) };
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 42));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        var header = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, BackColor = SettingsPalette.Input };
        header.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        header.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        header.Controls.Add(_status, 0, 0);
        header.Controls.Add(_save, 1, 0);
        root.Controls.Add(header, 0, 0);
        root.Controls.Add(_tabs, 0, 1);
        Controls.Add(root);
        _tabs.TabPages.AddRange([CreateHuntPage(), CreatePathPage(), CreateIdentityPage()]);

        _loading = true;
        try
        {
            _name.Text = account.Name;
            _login.Text = account.GameLoginAccount;
            _clearPassword.Enabled = account.ProtectedGameLoginPassword.Length > 0;
            _logging.Checked = account.EnableFileLogging;
            var schemeName = account.SchemeName ?? "";
            _schemeName.Text = schemeName;
            _currentScheme.Text = SchemeCaption(schemeName);
            ApplySettings(account.Automation ?? new());
            _status.Text = $"{_accountName} · 无未保存修改";
            Attempt(() => RefreshSchemes(schemeName));
        }
        finally { _loading = false; }

        _save.Click += (_, _) => Attempt(Save);
        _reviveRoute.SettingsChanged += (_, _) => { UpdateRouteLinks(); MarkDirty(); };
        _huntRoute.SettingsChanged += (_, _) => { UpdateRouteLinks(); MarkDirty(); };
        _obstacle.SettingsChanged += (_, _) => MarkDirty();
        TrackChanges(_pointSpacing, _targetNames, _name, _login, _password, _clearPassword, _logging);
    }

    private TabPage CreateHuntPage()
    {
        var page = Page("挂机", "huntSettingsPage");
        var tabs = new TabControl { Name = "huntSettingsTabs", Dock = DockStyle.Fill };
        tabs.TabPages.AddRange([CreateBasicPage(), CreateTargetsPage()]);
        page.Controls.Add(tabs);
        return page;
    }

    private TabPage CreateTargetsPage()
    {
        var page = Page("打哪些怪", "targetSettingsPage");
        var content = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, Padding = new Padding(12) };
        content.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        content.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        content.Controls.Add(Caption("怪物名称，每行一个。留空表示不按名称筛选。"), 0, 0);
        content.Controls.Add(_targetNames, 0, 1);
        page.Controls.Add(content);
        return page;
    }

    private TabPage CreatePathPage()
    {
        _pathTabs.TabPages.AddRange([
            EditorTab("复活路径", "reviveRoutePage", _reviveRoute),
            EditorTab("打怪路径", "huntRoutePage", _huntRoute),
            EditorTab("绕障", "obstaclePage", _obstacle)
        ]);
        var obstacle = Button("绕障设置", "openObstacleSettings");
        obstacle.Click += (_, _) => _pathTabs.SelectedIndex = 2;
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, Padding = new Padding(6) };
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.Controls.Add(Row(Caption("末尾加点间距"), _pointSpacing, Caption("米"), obstacle), 0, 0);
        layout.Controls.Add(_pathTabs, 0, 1);
        _pathPage.Controls.Add(layout);
        return _pathPage;
    }

    private TabPage CreateIdentityPage()
    {
        var page = Page("账号", "identitySettingsPage");
        _name.Width = _login.Width = _password.Width = 300;
        _password.UseSystemPasswordChar = true;
        _password.PlaceholderText = "留空保留已保存的密码";
        _clearPassword.CheckedChanged += (_, _) => _password.Enabled = !_clearPassword.Checked;
        var body = Stack();
        Section(body, "账号信息",
            Row(Caption("账号名称"), _name), Row(Caption("游戏账号"), _login), Row(Caption("游戏密码"), _password),
            Row(_clearPassword), Row(_logging));
        page.Controls.Add(body);
        return page;
    }

    private void ApplySettings(AccountAutomationSettings settings)
    {
        var normalized = settings.Normalize();
        ApplyHuntSettings(normalized);
        _pointSpacing.Value = normalized.PathPointSpacing;
        _targetNames.Lines = normalized.TargetNames.ToArray();
        _reviveRoute.LoadSettings(normalized.ReviveRoute);
        _huntRoute.LoadSettings(normalized.HuntRoute);
        _obstacle.LoadSettings(normalized.Obstacle);
        UpdateRouteLinks();
    }

    private void Save()
    {
        var name = AccountScheme.NormalizeName(_schemeName.Text);
        var settings = ReadHuntSettings() with
        {
            PathPointSpacing = _pointSpacing.Value,
            TargetNames = _targetNames.Lines,
            ReviveRoute = _reviveRoute.ReadSettings(),
            HuntRoute = _huntRoute.ReadSettings(),
            Obstacle = _obstacle.ReadSettings()
        };
        var password = _clearPassword.Checked ? "" : _password.TextLength > 0 ? _password.Text : null;
        _accounts.SaveConfiguration(_account.Id, _name.Text, _login.Text, password, _logging.Checked,
            name, settings, _schemes);

        HasSaved = true;
        _loading = true;
        try
        {
            _accountName = _name.Text.Trim();
            Text = $"账号设置 - {_accountName}";
            if (password is not null)
                _clearPassword.Enabled = password.Length > 0;
            _clearPassword.Checked = false;
            _password.Clear();
            _schemeName.Text = name;
            _currentScheme.Text = SchemeCaption(name);
            _status.Text = name.Length == 0 ? "账号设置已保存。" : $"账号设置和方案「{name}」已保存。";
            RefreshSchemes(name);
        }
        finally { _loading = false; }
    }

    private void LoadScheme()
    {
        if (_savedSchemes.SelectedItem is not AccountScheme selection) return;
        var scheme = _schemes.Load().SingleOrDefault(x => AccountScheme.NameComparer.Equals(x.Name, selection.Name))
            ?? throw new InvalidOperationException("此方案已删除，请重新选择。");
        _loading = true;
        try
        {
            ApplySettings(scheme.Settings);
            _schemeName.Text = scheme.Name;
            _currentScheme.Text = SchemeCaption(scheme.Name);
        }
        finally { _loading = false; }
        _status.Text = $"已载入「{scheme.Name}」，请保存账号设置。";
    }

    private void DeleteScheme()
    {
        if (_savedSchemes.SelectedItem is not AccountScheme scheme) return;
        if (MessageBox.Show(this, $"删除共享方案「{scheme.Name}」？", "删除方案",
                MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
            return;
        _status.Text = _schemes.Delete(scheme.Name) ? $"已删除方案「{scheme.Name}」。" : "此方案已删除。";
        if (AccountScheme.NameComparer.Equals(_schemeName.Text.Trim(), scheme.Name))
        {
            _schemeName.Clear();
            _currentScheme.Text = SchemeCaption("");
            _status.Text = $"已删除方案「{scheme.Name}」。";
        }
        RefreshSchemes("");
    }

    private void RefreshSchemes(string select)
    {
        var schemes = _schemes.Load();
        _savedSchemes.Items.Clear();
        _savedSchemes.Items.AddRange(schemes.Cast<object>().ToArray());
        _savedSchemes.SelectedItem = schemes.SingleOrDefault(x => AccountScheme.NameComparer.Equals(x.Name, select));
        UpdateSchemeActions();
    }

    private void Attempt(Action action)
    {
        try { action(); }
        catch (Exception error) when (AccountEditDialogs.IsSetupError(error)) { _status.Text = error.Message; }
    }

    private void MarkDirty()
    {
        if (!_loading) _status.Text = $"{_accountName} · 有未保存修改";
    }

    private void TrackChanges(params Control[] fields)
    {
        foreach (var field in fields)
        {
            switch (field)
            {
                case CheckBox check: check.CheckedChanged += (_, _) => MarkDirty(); break;
                case NumericUpDown number: number.ValueChanged += (_, _) => MarkDirty(); break;
                case ComboBox combo: combo.SelectedIndexChanged += (_, _) => MarkDirty(); break;
                default: field.TextChanged += (_, _) => MarkDirty(); break;
            }
        }
    }

    private static TabPage EditorTab(string text, string name, Control editor)
    {
        var tab = Page(text, name);
        tab.Controls.Add(editor);
        return tab;
    }

    private static TabPage Page(string text, string name) => new(text) { Name = name, BackColor = SettingsPalette.Page };
    private static string SchemeCaption(string name) => name.Length == 0 ? "当前方案 · 未使用" : $"当前方案 · {name}";
    private static Label Caption(string text) => new() { Text = text, AutoSize = true, Margin = new Padding(3, 7, 4, 4) };
    private static TextBox TextField(string name) => new() { Name = name, BackColor = SettingsPalette.Input, Width = 226 };
    private static CheckBox Check(string text, string name) => new() { Name = name, Text = text, AutoSize = true, Margin = new Padding(3, 5, 10, 4) };
    private static NumericUpDown Number(string name, decimal min, decimal max, int decimals = 0) => new()
    {
        Name = name, Minimum = min, Maximum = max, DecimalPlaces = decimals, Increment = decimals == 0 ? 1 : 0.1m,
        Width = 82, BackColor = SettingsPalette.Input
    };

    private static Button Button(string text, string name) => new RoundedButton
    {
        Text = text, Name = name, AutoSize = true, MinimumSize = new Size(82, 29), Padding = new Padding(9, 0, 9, 0),
        BackColor = SettingsPalette.Primary, ForeColor = Color.White, BorderColor = SettingsPalette.Border
    };

    private static FlowLayoutPanel Row(params Control[] fields)
    {
        var row = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, Margin = new Padding(0, 1, 0, 2) };
        row.Controls.AddRange(fields);
        return row;
    }

    private static TableLayoutPanel Stack() => new()
    {
        Dock = DockStyle.Fill, AutoScroll = true, ColumnCount = 1, Padding = new Padding(12, 8, 12, 8)
    };

    private static void Section(TableLayoutPanel page, string title, params Control[] rows)
    {
        var heading = Caption(title);
        heading.Dock = DockStyle.Top;
        heading.Padding = new Padding(7, 3, 0, 3);
        heading.BackColor = SettingsPalette.Input;
        AddRow(heading);
        foreach (var row in rows) AddRow(row);

        void AddRow(Control control)
        {
            var index = page.RowCount++;
            page.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            page.Controls.Add(control, 0, index);
        }
    }
}
