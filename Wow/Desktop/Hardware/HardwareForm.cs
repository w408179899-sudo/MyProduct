using Wow.Application.Accounts;
using Wow.Application.Hardware;
using Wow.Core.Accounts;
using Wow.Core.Hardware;
using Wow.Core.Localization;

using Wow.Desktop.Shared;

namespace Wow.Desktop.Hardware;

internal sealed class HardwareForm : Form
{
    private static readonly UnboundOption UnboundDevice = new();

    private readonly HardwareSetup _setup;
    private readonly AccountSetup _accounts;
    private readonly AccountProfile? _account;
    private readonly bool _showAccountList;
    private readonly Func<IWin32Window, CancellationToken, Task<bool>>? _prepare;
    private readonly Func<HardwareProfile, CancellationToken, Task<string>>? _readCharacter;
    private readonly ListBox _accountList = new() { Dock = DockStyle.Fill, DisplayMember = nameof(AccountProfile.Name) };
    private readonly TextBox _profileName = new() { Dock = DockStyle.Fill };
    private readonly ComboBox _dma = new() { Dock = DockStyle.Fill, DropDownStyle = ComboBoxStyle.DropDownList, DropDownWidth = 600 };
    private readonly ComboBox _endpoint = new() { Dock = DockStyle.Fill, DropDownStyle = ComboBoxStyle.DropDown };
    private readonly TextBox _ip = new() { Dock = DockStyle.Fill };
    private readonly TextBox _port = new() { Dock = DockStyle.Fill };
    private readonly TextBox _mac = new() { Dock = DockStyle.Fill };
    private readonly Label _deviceNote = new ConnectionStatusLabel { Name = "deviceNote", MinimumSize = new Size(0, 26) };
    private readonly Label _dmaStatus = new ConnectionStatusLabel();
    private readonly Label _kmStatus = new ConnectionStatusLabel();
    private readonly Label _message = StatusLabel();
    private readonly Label _instructions = new()
    {
        Dock = DockStyle.Fill, ForeColor = SettingsPalette.Muted, Margin = Padding.Empty
    };
    private readonly Button _refresh = MakeButton(UiText.Get("刷新 DMA"), "refreshDma");
    private readonly Button _check = MakeButton(UiText.Get("联通测试"), "checkHardware");
    private readonly Button _save = MakeButton(UiText.Get("保存配置"), "saveProfile", primary: true);
    private readonly Button _cancel = MakeButton(UiText.Get("取消当前操作"), "cancelOperation");
    private DmaDeviceList _discovery = new([], []);
    private IReadOnlyList<HardwareProfile> _saved = [];
    private IReadOnlyList<AccountProfile> _savedAccounts = [];
    private HardwareProfile? _editing;
    private DmaDeviceChoice? _selectedDevice;
    private CancellationTokenSource? _operation;
    private bool _hydrating;
    private bool _ready;
    private bool _readOnly;
    private bool _committing;
    private bool _closeAfterCommit;
    private (HardwareProfile Hardware, string Name)? _checkedCharacter;

    public Guid? CreatedAccountId { get; private set; }

    public HardwareForm(HardwareSetup setup, AccountSetup accounts, AccountProfile? account = null,
        Func<IWin32Window, CancellationToken, Task<bool>>? prepare = null,
        Func<HardwareProfile, CancellationToken, Task<string>>? readCharacter = null, bool addAccount = false)
    {
        _setup = setup;
        _accounts = accounts;
        _account = account;
        _showAccountList = account is null && !addAccount;
        _prepare = prepare;
        _readCharacter = readCharacter;
        Name = account is not null ? "deviceRoleDialog" : _showAccountList ? "hardwareForm" : "addAccountHardware";
        var title = account is not null ? UiText.Get("设备/角色") : _showAccountList ? UiText.Get("硬件配置") : UiText.Get("添加账号");
        Text = $"WOWwow · {title}";
        StartPosition = _showAccountList ? FormStartPosition.CenterScreen : FormStartPosition.CenterParent;
        AutoScaleMode = AutoScaleMode.Dpi;
        Font = new Font("Microsoft YaHei UI", 10);
        ClientSize = _showAccountList ? new Size(940, 594) : new Size(704, 605);
        MinimumSize = _showAccountList ? new Size(790, 570) : new Size(620, 535);
        if (!_showAccountList)
            ShowInTaskbar = MinimizeBox = false;
        BuildLayout(title);
        DesktopTheme.Apply(this);
        _profileName.Text = account?.Name ?? "";
        _message.Text = UiText.Get("正在加载设备配置…");
        SetBusy(false);

        _accountList.SelectedIndexChanged += (_, _) =>
        {
            if (!_hydrating)
                SetEditor(_accountList.SelectedItem as AccountProfile);
        };
        _refresh.Click += async (_, _) => await RunAsync(_ready && (!_showAccountList || _accountList.Items.Count > 0)
            ? RefreshAsync : InitializeAsync);
        _check.Click += async (_, _) => await RunAsync(CheckAsync);
        _save.Click += async (_, _) => await RunAsync(SaveProfileAsync);
        _cancel.Click += (_, _) => _operation?.Cancel();
        _dma.SelectedIndexChanged += (_, _) =>
        {
            ShowDeviceLocation();
            if (!_hydrating)
            {
                ResetCheck(_dmaStatus);
                _selectedDevice = (_dma.SelectedItem as DeviceOption)?.Device;
                if (!_showAccountList && _selectedDevice is not null)
                    UseSavedDeviceDetails(_selectedDevice);
            }
        };
        _endpoint.TextChanged += (_, _) =>
        {
            if (_hydrating) return;
            ResetCheck(_dmaStatus);
            ShowDeviceLocation();
        };
        _ip.TextChanged += (_, _) => { if (!_hydrating) ResetCheck(_kmStatus); };
        _port.TextChanged += (_, _) => { if (!_hydrating) ResetCheck(_kmStatus); };
        _mac.TextChanged += (_, _) => { if (!_hydrating) ResetCheck(_kmStatus); };
        Shown += async (_, _) => await RunAsync(InitializeAsync);
        FormClosing += (_, args) =>
        {
            if (_committing)
            {
                _closeAfterCommit = true;
                args.Cancel = true;
                return;
            }
            _operation?.Cancel();
        };
    }

    private async Task InitializeAsync(CancellationToken token)
    {
        _message.Text = UiText.Get("正在加载设备配置…");
        if (_prepare is not null)
            _readOnly = !await _prepare(this, token);
        if (_showAccountList)
            await ReloadAccountsAsync(null, token);
        else
        {
            (_savedAccounts, _saved) = await Task.Run(() => (_accounts.Load(), _setup.Load()), token);
            token.ThrowIfCancellationRequested();
            if (IsDisposed) return;
            DesktopTheme.BatchLayout(this, () => SetEditor(_account));
        }
        if (IsDisposed) return;
        _ready = true;
        if (_readOnly)
        {
            _instructions.Text = _message.Text = UiText.Get("账号运行中，设备/角色配置只读。停止任务后重新打开可编辑。");
            _dmaStatus.Text = _kmStatus.Text = UiText.Get("未测试");
            return;
        }
        await RefreshAsync(token);
    }

    private void BuildLayout(string heading)
    {
        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            Padding = new Padding(22, 16, 22, 12),
            ColumnCount = 1,
            RowCount = 4
        };
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 72));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 48));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 47));
        root.SuspendLayout();
        var intro = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2, Margin = Padding.Empty };
        intro.RowStyles.Add(new RowStyle(SizeType.Absolute, 38));
        intro.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        intro.Controls.Add(new Label
        {
            Text = heading, Font = new Font(Font.FontFamily, 19, FontStyle.Bold),
            Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft, Margin = Padding.Empty
        }, 0, 0);
        _instructions.Text = UiText.Get("填好设备信息后，先点「联通测试」，通过后再保存。");
        intro.Controls.Add(_instructions, 0, 1);
        root.Controls.Add(intro, 0, 0);

        var columns = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = _showAccountList ? 2 : 1, Margin = Padding.Empty };
        if (_showAccountList)
            columns.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 244));
        columns.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        columns.SuspendLayout();

        if (_showAccountList)
        {
            var sidebar = new TableLayoutPanel
            {
                BackColor = SettingsPalette.Surface, Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2,
                Padding = new Padding(14, 12, 14, 12), Margin = new Padding(0, 0, 14, 0)
            };
            sidebar.RowStyles.Add(new RowStyle(SizeType.Absolute, 32));
            sidebar.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            sidebar.Controls.Add(Caption(UiText.Get("账号列表")), 0, 0);
            _accountList.Name = "hardwareProfiles";
            _accountList.BorderStyle = BorderStyle.FixedSingle;
            sidebar.Controls.Add(_accountList, 0, 1);
            columns.Controls.Add(DesktopTheme.Card(sidebar, SettingsPalette.Surface, new Padding(2, 2, 2, 4)), 0, 0);
        }

        var fields = new TableLayoutPanel
        {
            BackColor = SettingsPalette.Surface, Dock = DockStyle.Top, ColumnCount = 2,
            AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Padding = new Padding(18, 12, 18, 12), Margin = Padding.Empty
        };
        fields.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 128));
        fields.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        fields.SuspendLayout();

        _profileName.Name = "profileName";
        _dma.Name = "dmaDevice";
        _endpoint.Name = "dmaReadEndpoint";
        _ip.Name = "kmBoxIp";
        _port.Name = "kmBoxPort";
        _mac.Name = "kmBoxMac";
        _dmaStatus.Name = "dmaStatus";
        _kmStatus.Name = "kmBoxStatus";
        _ip.PlaceholderText = UiText.Get("IPv4 地址");
        _port.PlaceholderText = "1–65535";
        _mac.PlaceholderText = UiText.Get("8 位十六进制");

        _profileName.ReadOnly = _showAccountList;
        AddRow(UiText.Get("账号备注"), _profileName, 38);
        AddSection(UiText.Get("DMA 设备"));
        AddRow(UiText.Get("USB 设备"), _dma, 38);
        AddRow("", _deviceNote);
        AddRow(UiText.Get("读取编号"), _endpoint, 38);
        AddRow(UiText.Get("DMA 状态"), _dmaStatus);
        AddSection("KMBox Net");
        AddRow(UiText.Get("IP 地址"), _ip, 38);
        AddRow(UiText.Get("端口"), _port, 38);
        AddRow("MAC", _mac, 38);
        AddRow(UiText.Get("KMBox 状态"), _kmStatus);
        fields.ResumeLayout(false);
        var fieldViewport = new Panel { BackColor = SettingsPalette.Surface, AutoScroll = true, Margin = Padding.Empty };
        fieldViewport.Controls.Add(fields);
        columns.Controls.Add(DesktopTheme.Card(fieldViewport, SettingsPalette.Surface, new Padding(2, 2, 2, 4)), _showAccountList ? 1 : 0, 0);
        columns.ResumeLayout(false);
        root.Controls.Add(columns, 0, 1);
        var actions = Buttons(_save, _check, _refresh);
        actions.FlowDirection = FlowDirection.RightToLeft;
        root.Controls.Add(actions, 0, 2);

        var footer = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, Margin = Padding.Empty };
        footer.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        footer.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        _message.Name = "hardwareMessage";
        footer.Controls.Add(_message, 0, 0);
        footer.Controls.Add(_cancel, 1, 0);
        root.Controls.Add(footer, 0, 3);
        root.ResumeLayout(false);
        Controls.Add(root);

        void AddRow(string label, Control field, int height = 0)
        {
            var row = fields.RowCount++;
            fields.RowStyles.Add(height > 0 ? new RowStyle(SizeType.Absolute, height) : new RowStyle(SizeType.AutoSize));
            if (label.Length > 0)
                fields.Controls.Add(Caption(label), 0, row);
            var editor = SettingsLayout.Field(field);
            if (editor is SettingsLayout.InputFrame) editor.Anchor = AnchorStyles.Left | AnchorStyles.Right;
            fields.Controls.Add(editor, 1, row);
        }

        void AddSection(string label)
        {
            var row = fields.RowCount++;
            fields.RowStyles.Add(new RowStyle(SizeType.Absolute, 29));
            var section = SettingsLayout.Heading(label);
            section.Dock = DockStyle.Fill;
            section.TextAlign = ContentAlignment.MiddleLeft;
            section.BackColor = SettingsPalette.Input;
            section.Padding = new Padding(6, 0, 0, 0);
            fields.Controls.Add(section, 0, row);
            fields.SetColumnSpan(section, 2);
        }
    }

    private static Label Caption(string text) => new()
    {
        Text = text, Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft, Margin = Padding.Empty
    };

    private static Label StatusLabel() => new()
    {
        Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft, ForeColor = SettingsPalette.Muted,
        AutoEllipsis = true, Margin = new Padding(3, 0, 3, 0)
    };

    private sealed class ConnectionStatusLabel : Label
    {
        private const TextFormatFlags Format = TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix | TextFormatFlags.TextBoxControl;

        public ConnectionStatusLabel()
        {
            AutoSize = true;
            UseMnemonic = false;
            Dock = DockStyle.Fill;
            ForeColor = SettingsPalette.Muted;
            Margin = new Padding(3, 0, 3, 0);
            Padding = new Padding(0, 4, 0, 4);
            MinimumSize = new Size(0, 42);
        }

        public override Size GetPreferredSize(Size proposedSize)
        {
            var width = proposedSize.Width > 0 ? Math.Max(1, proposedSize.Width - Padding.Horizontal) : int.MaxValue;
            var measured = TextRenderer.MeasureText(Text, Font, new Size(width, int.MaxValue), Format);
            return new(Math.Min(width, measured.Width) + Padding.Horizontal,
                Math.Max(MinimumSize.Height, measured.Height + Padding.Vertical));
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var bounds = new Rectangle(Padding.Left, Padding.Top,
                ClientSize.Width - Padding.Horizontal, ClientSize.Height - Padding.Vertical);
            if (bounds.Width > 0 && bounds.Height > 0)
                TextRenderer.DrawText(e.Graphics, Text, Font, bounds, ForeColor, Format | TextFormatFlags.VerticalCenter);
        }
    }

    private static Button MakeButton(string text, string name, bool primary = false)
    {
        var button = DesktopTheme.Button(text, name, primary);
        button.MinimumSize = new Size(76, 31);
        button.Margin = new Padding(0, 4, 8, 4);
        return button;
    }

    private static FlowLayoutPanel Buttons(params Control[] buttons)
    {
        var panel = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false, Margin = Padding.Empty };
        panel.Controls.AddRange(buttons);
        return panel;
    }

    private async Task ReloadAccountsAsync(Guid? select, CancellationToken token)
    {
        var (accounts, hardware) = await Task.Run(() => (_accounts.Load(), _setup.Load()), token);
        token.ThrowIfCancellationRequested();
        if (IsDisposed) return;
        _saved = hardware;
        _savedAccounts = accounts;
        DesktopTheme.BatchLayout(this, () => ApplyAccounts(accounts, select));
    }

    private void ApplyAccounts(IReadOnlyList<AccountProfile> accounts, Guid? select)
    {
        _hydrating = true;
        _accountList.BeginUpdate();
        try
        {
            _accountList.Items.Clear();
            _accountList.Items.AddRange(accounts.ToArray());
            _accountList.SelectedItem = accounts.FirstOrDefault(x => x.Id == select) ?? accounts.FirstOrDefault();
        }
        finally
        {
            _accountList.EndUpdate();
            _hydrating = false;
        }
        SetEditor(_accountList.SelectedItem as AccountProfile);
    }

    private void SetEditor(AccountProfile? account)
    {
        var profile = _saved.SingleOrDefault(x => x.Id == account?.HardwareProfileId);
        _editing = profile;
        _selectedDevice = profile is null ? null : OfflineDevice(profile.DmaBindingKey, profile.DmaInstanceId, profile.DmaName).Device;
        _hydrating = true;
        try
        {
            _profileName.Text = account?.Name ?? "";
            _ip.Text = profile?.KmBox.IpAddress ?? "";
            _port.Text = profile?.KmBox.Port.ToString() ?? "";
            _mac.Text = profile?.KmBox.Mac ?? "";
            FillDevices(profile?.DmaBindingKey, profile?.DmaInstanceId, profile?.DmaName, unbound: profile is null);
            FillReadEndpoints(profile?.DmaReadEndpoint ?? "");
        }
        finally
        {
            _hydrating = false;
        }
        ResetCheck(_dmaStatus);
        ResetResult(_kmStatus);
        SetBusy(_operation is not null);
    }

    private void FillDevices(string? key, string? instance, string? previousName, bool unbound)
    {
        _dma.BeginUpdate();
        try
        {
            _dma.Items.Clear();
            foreach (var device in _discovery.Devices.Where(device => !_discovery.IsDeviceOccupied(device)))
                _dma.Items.Add(new DeviceOption(device, true));
            if (_account is not null)
            {
                foreach (var saved in _saved.DistinctBy(x => (x.DmaBindingKey.ToUpperInvariant(), x.DmaInstanceId.ToUpperInvariant())))
                {
                    if (!_discovery.IsBindingOccupied(saved.DmaBindingKey, saved.DmaInstanceId) &&
                        !_discovery.Devices.Any(device => device.Matches(saved.DmaBindingKey)))
                        _dma.Items.Add(OfflineDevice(saved.DmaBindingKey, saved.DmaInstanceId, saved.DmaName) with { SavedOnly = _readOnly });
                }
                _dma.Items.Add(UnboundDevice);
                if (unbound)
                    _dma.SelectedItem = UnboundDevice;
            }
            if (!string.IsNullOrWhiteSpace(key) && !string.IsNullOrWhiteSpace(instance) &&
                !_discovery.IsBindingOccupied(key, instance))
            {
                var match = _dma.Items.OfType<DeviceOption>().FirstOrDefault(x =>
                    x.Device.Matches(key) && string.Equals(x.Device.InstanceId, instance, StringComparison.OrdinalIgnoreCase));
                if (match is null)
                {
                    match = OfflineDevice(key, instance, previousName ?? UiText.Get("已保存 DMA")) with { SavedOnly = _readOnly };
                    _dma.Items.Add(match);
                }
                _dma.SelectedItem = match;
            }
        }
        finally
        {
            _dma.EndUpdate();
        }
        ShowDeviceLocation();
    }

    private static DeviceOption OfflineDevice(string key, string instance, string name) =>
        new(new DmaDeviceChoice(key, instance, name, "", false, []), false);

    private void FillReadEndpoints(string text)
    {
        _endpoint.Items.Clear();
        var options = Enumerable.Range(0, _discovery.Devices.Count)
            .Select(index => $"fpga://devindex={index}")
            .Concat(_saved.Select(x => x.DmaReadEndpoint))
            .Where(endpoint => !_discovery.IsReadEndpointOccupied(endpoint))
            .Distinct(StringComparer.OrdinalIgnoreCase).Cast<object>().ToArray();
        _endpoint.Items.AddRange(options);
        _endpoint.Text = text;
        ShowDeviceLocation();
    }

    private void UseSavedDeviceDetails(DmaDeviceChoice selected)
    {
        var matches = _saved.Where(x => selected.Matches(x.DmaBindingKey)
            && x.DmaInstanceId.Equals(selected.InstanceId, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (matches.Length == 0) return;
        var profile = matches.FirstOrDefault(x => x.Id == _editing?.Id) ?? matches[0];
        if (profile.Id != _editing?.Id && matches.Any(x => x.DmaReadEndpoint != profile.DmaReadEndpoint || x.KmBox != profile.KmBox))
        {
            _endpoint.Text = _ip.Text = _port.Text = _mac.Text = "";
            return;
        }
        _endpoint.Text = _discovery.IsReadEndpointOccupied(profile.DmaReadEndpoint) ? "" : profile.DmaReadEndpoint;
        _ip.Text = profile.KmBox.IpAddress;
        _port.Text = profile.KmBox.Port.ToString();
        _mac.Text = profile.KmBox.Mac;
    }

    private void ShowDeviceLocation()
    {
        var location = _dma.SelectedItem switch
        {
            UnboundOption => UiText.Get("保存后，此账号不绑定硬件。"),
            DeviceOption { SavedOnly: true } => UiText.Get("已保存设备（只读）"),
            DeviceOption { Online: false } => UiText.Get("已保存设备当前未发现"),
            DeviceOption { Device.CanBind: false } => UiText.Get("USB 设备绑定不唯一"),
            DeviceOption choice => choice.Device.Location,
            _ => UiText.Get("请选择 USB 设备并填写对应的读取编号")
        };
        if (_dma.SelectedItem is DeviceOption option)
        {
            var endpoint = DmaDeviceList.CanonicalEndpoint(_endpoint.Text);
            var others = _savedAccounts.Where(x => x.HardwareProfileId != _editing?.Id)
                .Join(_saved, x => x.HardwareProfileId, profile => profile.Id, (x, profile) => (x.Name, Profile: profile)).ToArray();
            var usb = others.Where(x => option.Device.Matches(x.Profile.DmaBindingKey) ||
                option.Device.InstanceId.Equals(x.Profile.DmaInstanceId, StringComparison.OrdinalIgnoreCase));
            var index = others.Where(x => DmaDeviceList.CanonicalEndpoint(x.Profile.DmaReadEndpoint) == endpoint);
            var usbNames = string.Join("、", usb.Select(x => x.Name));
            var indexNames = string.Join("、", index.Select(x => x.Name));
            if (usbNames.Length > 0) location += UiText.Format(" · USB 已绑定「{0}」", usbNames);
            if (indexNames.Length > 0) location += UiText.Format(" · 编号已绑定「{0}」", indexNames);
        }
        _deviceNote.Text = location;
    }

    private HardwareProfile Draft()
    {
        var device = (_dma.SelectedItem as DeviceOption)?.Device;
        _ = int.TryParse(_port.Text.Trim(), out var port);
        return new HardwareProfile(_editing?.Id ?? Guid.Empty, _profileName.Text,
            device?.BindingKey ?? "", device?.InstanceId ?? "", device?.Name ?? "",
            _endpoint.Text, new KmBoxAddress(_ip.Text, port, _mac.Text));
    }

    private async Task RefreshAsync(CancellationToken token)
    {
        if (_readOnly) return;
        if (_showAccountList && _accountList.Items.Count == 0)
        {
            _message.Text = UiText.Get("请先在主界面添加账号。");
            return;
        }
        _message.Text = UiText.Get("正在读取已连接的 USB 设备…");
        var selected = _selectedDevice;
        var endpoint = _endpoint.Text;
        var unbound = Equals(_dma.SelectedItem, UnboundDevice);
        var discovered = await Task.Run(() => _setup.DiscoverAsync(token), token);
        token.ThrowIfCancellationRequested();
        if (IsDisposed)
            return;
        _discovery = discovered;
        _hydrating = true;
        try
        {
            FillDevices(selected?.BindingKey, selected?.InstanceId, selected?.Name, unbound);
            FillReadEndpoints(endpoint);
        }
        finally
        {
            _hydrating = false;
        }
        ResetCheck(_dmaStatus);
        var available = discovered.Devices.Count(device => !discovered.IsDeviceOccupied(device));
        _message.Text = available == 0 && discovered.Devices.Count > 0
            ? UiText.Get("暂无空闲 DMA 设备，请先停止占用设备的账号，再刷新。")
            : UiText.Format("发现 {0} 个 DMA 设备，可选 {1} 个。", discovered.Devices.Count, available);
        if (discovered.Diagnostics.Count > 0)
            _message.Text += string.Join(" · ", discovered.Diagnostics);
    }

    private async Task CheckAsync(CancellationToken token)
    {
        if (_readOnly) return;
        _checkedCharacter = null;
        _message.Text = UiText.Get("正在测试所选读取编号和 KMBox 地址…");
        _dmaStatus.Text = _kmStatus.Text = UiText.Get("测试中");
        _dmaStatus.ForeColor = _kmStatus.ForeColor = SettingsPalette.Muted;
        try
        {
            var draft = Draft();
            var result = await Task.Run(() => _setup.CheckAsync(draft, token), token);
            token.ThrowIfCancellationRequested();
            if (IsDisposed)
                return;
            ShowResult(_dmaStatus, result.Dma);
            ShowResult(_kmStatus, result.KmBox);
            _message.Text = UiText.Get("联通测试完成。请根据实际接线核对 USB 设备与读取编号。");
            if (_readCharacter is null || !result.Dma.Passed || !result.KmBox.Passed)
                return;
            _message.Text = UiText.Get("联通通过，正在读取当前角色…");
            var character = await _readCharacter(draft, token);
            token.ThrowIfCancellationRequested();
            if (IsDisposed || !IsSameCheckedHardware(draft, Draft()) || string.IsNullOrWhiteSpace(character)) return;
            _checkedCharacter = (draft, character);
            _message.Text = UiText.Format("已读取角色「{0}」。保存配置后更新角色列。", character);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            if (!IsDisposed)
            {
                ResetResult(_dmaStatus);
                ResetResult(_kmStatus);
            }
            throw;
        }
    }

    private async Task SaveProfileAsync(CancellationToken token)
    {
        if (_readOnly) return;
        var draft = Draft();
        var unbound = _account is not null && Equals(_dma.SelectedItem, UnboundDevice);
        _message.Text = UiText.Get("正在核对设备配置…");
        var discovery = unbound ? _discovery : await Task.Run(() => _setup.DiscoverAsync(token), token);
        token.ThrowIfCancellationRequested();
        if (IsDisposed)
            return;
        if (_showAccountList)
        {
            if (_accountList.SelectedItem is not AccountProfile selected) return;
            var accountId = await CommitAsync(() =>
            {
                _accounts.SaveHardware(selected.Id, draft, discovery);
                return selected.Id;
            });
            _discovery = discovery;
            await ReloadAccountsAsync(accountId, token);
            if (!IsDisposed) _message.Text = UiText.Get("硬件配置已保存。");
            return;
        }
        var character = !unbound && _checkedCharacter is { } check && IsSameCheckedHardware(check.Hardware, draft)
            ? check.Name : null;
        CreatedAccountId = await CommitAsync<Guid?>(() =>
        {
            if (_account is null) return _accounts.Add(draft, character ?? "", discovery);
            _accounts.SaveDeviceRole(_account.Id, draft.Name, character, unbound ? null : draft, discovery);
            return null;
        });
        DialogResult = DialogResult.OK;
    }

    private async Task<T> CommitAsync<T>(Func<T> work)
    {
        _committing = true;
        _cancel.Enabled = false;
        _message.Text = UiText.Get("正在写入配置…");
        try { return await Task.Run(work); }
        finally
        {
            _committing = false;
            if (_closeAfterCommit && !IsDisposed) BeginInvoke(Close);
        }
    }

    private async Task RunAsync(Func<CancellationToken, Task> action)
    {
        if (_operation is not null)
            return;
        using var operation = new CancellationTokenSource();
        _operation = operation;
        SetBusy(true);
        try { await action(operation.Token); }
        catch (OperationCanceledException) when (operation.IsCancellationRequested)
        {
            if (!IsDisposed)
                _message.Text = UiText.Get("操作已取消。");
        }
        catch (Exception error) when (IsExpected(error))
        {
            if (!IsDisposed)
                _message.Text = UiText.Get(error.Message);
        }
        finally
        {
            _operation = null;
            if (!IsDisposed)
                SetBusy(false);
        }
    }

    private void SetBusy(bool busy)
    {
        _accountList.Enabled = _ready && !busy;
        var canEdit = _ready && !_readOnly && !busy && (!_showAccountList || _accountList.SelectedItem is AccountProfile);
        _profileName.Enabled = _dma.Enabled = _endpoint.Enabled = canEdit;
        _ip.Enabled = _port.Enabled = _mac.Enabled = canEdit;
        _save.Enabled = _check.Enabled = canEdit;
        _refresh.Enabled = !busy && !_readOnly;
        _cancel.Enabled = busy;
    }

    private static bool IsExpected(Exception error) => error is ArgumentException or InvalidOperationException
        or IOException or InvalidDataException or UnauthorizedAccessException or TimeoutException;

    private void ResetCheck(Label status)
    {
        if (_checkedCharacter is not null)
            _message.Text = UiText.Get("设备设置已更改，重新测试可读取角色。");
        _checkedCharacter = null;
        ResetResult(status);
    }

    private static bool IsSameCheckedHardware(HardwareProfile original, HardwareProfile current) =>
        original with { Name = current.Name } == current;

    private static void ResetResult(Label status)
    {
        status.Text = UiText.Get("未测试");
        status.ForeColor = SettingsPalette.Muted;
    }

    private static void ShowResult(Label status, ConnectionCheck result)
    {
        status.Text = UiText.Get(result.Message);
        status.ForeColor = result.Passed ? SettingsPalette.Success : SettingsPalette.Danger;
    }

    private sealed class UnboundOption
    {
        public override string ToString() => UiText.Get("未绑定");
    }

    private sealed record DeviceOption(DmaDeviceChoice Device, bool Online, bool SavedOnly = false)
    {
        public override string ToString()
        {
            if (SavedOnly) return Device.Name;
            if (!Online)
                return UiText.Format("{0} · 未连接", Device.Name);
            return Device.Location.Length == 0 ? Device.Name : $"{Device.Name} · {Device.Location}";
        }
    }
}
