using Wow.Application.Accounts;
using Wow.Application.Hardware;
using Wow.Core.Accounts;
using Wow.Core.Hardware;

namespace Wow.Desktop.Hardware;

internal sealed class HardwareForm : Form
{
    private static readonly Color Accent = Color.FromArgb(15, 89, 155);
    private static readonly Color Ink = Color.FromArgb(25, 40, 55);
    private static readonly Color Muted = Color.FromArgb(77, 95, 112);
    private static readonly Color Canvas = Color.FromArgb(241, 246, 251);
    private const string UnboundDevice = "未绑定";

    private readonly HardwareSetup _setup;
    private readonly AccountSetup? _accounts;
    private readonly AccountProfile? _account;
    private readonly ListBox _profiles = new() { Dock = DockStyle.Fill, DisplayMember = nameof(HardwareProfile.Name) };
    private readonly TextBox _profileName = new() { Dock = DockStyle.Fill };
    private readonly TextBox _characterName = new() { Name = "newCharacterName", Dock = DockStyle.Fill, PlaceholderText = "可稍后填写" };
    private readonly TextBox _loginName = new() { Name = "newGameAccount", Dock = DockStyle.Fill, PlaceholderText = "可稍后填写" };
    private readonly TextBox _loginPassword = new() { Name = "newGamePassword", Dock = DockStyle.Fill, UseSystemPasswordChar = true };
    private readonly ComboBox _dma = new() { Dock = DockStyle.Fill, DropDownStyle = ComboBoxStyle.DropDownList, DropDownWidth = 600 };
    private readonly ComboBox _endpoint = new() { Dock = DockStyle.Fill, DropDownStyle = ComboBoxStyle.DropDown };
    private readonly TextBox _ip = new() { Dock = DockStyle.Fill };
    private readonly TextBox _port = new() { Dock = DockStyle.Fill };
    private readonly TextBox _mac = new() { Dock = DockStyle.Fill };
    private readonly Label _deviceNote = StatusLabel();
    private readonly Label _dmaStatus = StatusLabel();
    private readonly Label _kmStatus = StatusLabel();
    private readonly Label _message = StatusLabel();
    private readonly Button _refresh = MakeButton("刷新 DMA", "refreshDma");
    private readonly Button _check = MakeButton("联通测试", "checkHardware");
    private readonly Button _save = MakeButton("保存配置", "saveProfile", primary: true);
    private readonly Button _new = MakeButton("新建", "newProfile");
    private readonly Button _remove = MakeButton("删除", "removeProfile");
    private readonly Button _cancel = MakeButton("取消当前操作", "cancelOperation");
    private DmaDeviceList _discovery = new([], []);
    private IReadOnlyList<HardwareProfile> _saved = [];
    private HardwareProfile? _editing;
    private DmaDeviceChoice? _selectedDevice;
    private CancellationTokenSource? _operation;
    private bool _hydrating;

    public Guid? CreatedAccountId { get; private set; }

    public HardwareForm(HardwareSetup setup, Guid? initialProfile = null, AccountSetup? addAccount = null)
        : this(setup, initialProfile, addAccount, null)
    {
    }

    public HardwareForm(HardwareSetup setup, AccountSetup accounts, AccountProfile account)
        : this(setup, account.HardwareProfileId, accounts, account)
    {
    }

    private HardwareForm(HardwareSetup setup, Guid? initialProfile, AccountSetup? accounts, AccountProfile? account)
    {
        _setup = setup;
        _accounts = accounts;
        _account = account;
        Name = account is not null ? "deviceRoleDialog" : accounts is null ? "hardwareForm" : "addAccountHardware";
        var title = account is not null ? "设备/角色" : accounts is null ? "硬件配置" : "添加账号";
        Text = $"WOWwow · {title}";
        StartPosition = accounts is null ? FormStartPosition.CenterScreen : FormStartPosition.CenterParent;
        AutoScaleMode = AutoScaleMode.Dpi;
        Font = new Font("Microsoft YaHei UI", 10);
        ForeColor = Ink;
        BackColor = Canvas;
        ClientSize = accounts is null ? new Size(940, 594) : new Size(704, 710);
        MinimumSize = accounts is null ? new Size(790, 570) : new Size(620, 605);
        if (accounts is not null)
            ShowInTaskbar = MinimizeBox = false;
        BuildLayout(title);
        SetBusy(false);

        _profiles.SelectedIndexChanged += (_, _) =>
        {
            if (!_hydrating)
                SetEditor(_profiles.SelectedItem as HardwareProfile);
        };
        _new.Click += (_, _) =>
        {
            _profiles.ClearSelected();
            SetEditor(null);
            _profileName.Focus();
        };
        _remove.Click += (_, _) => RemoveProfile();
        _refresh.Click += async (_, _) => await RunAsync(RefreshAsync);
        _check.Click += async (_, _) => await RunAsync(CheckAsync);
        _save.Click += async (_, _) => await RunAsync(SaveProfileAsync);
        _cancel.Click += (_, _) => _operation?.Cancel();
        _dma.SelectedIndexChanged += (_, _) =>
        {
            ShowDeviceLocation();
            if (!_hydrating)
            {
                ResetResult(_dmaStatus);
                _selectedDevice = (_dma.SelectedItem as DeviceOption)?.Device;
                if (_accounts is not null && _selectedDevice is not null)
                    UseSavedDeviceDetails(_selectedDevice);
            }
        };
        _endpoint.TextChanged += (_, _) => { if (!_hydrating) ResetResult(_dmaStatus); };
        _ip.TextChanged += (_, _) => { if (!_hydrating) ResetResult(_kmStatus); };
        _port.TextChanged += (_, _) => { if (!_hydrating) ResetResult(_kmStatus); };
        _mac.TextChanged += (_, _) => { if (!_hydrating) ResetResult(_kmStatus); };
        Shown += async (_, _) =>
        {
            if (TryUpdate(() =>
            {
                if (_accounts is null)
                    ApplyProfiles(_setup.Load(), initialProfile);
                else
                {
                    _saved = _setup.Load();
                    SetEditor(_saved.SingleOrDefault(x => x.Id == initialProfile));
                    if (_account is not null)
                    {
                        _profileName.Text = _account.Name;
                        _characterName.Text = _account.CharacterName;
                        _loginName.Text = _account.GameLoginAccount;
                        if (_account.ProtectedGameLoginPassword.Length > 0)
                            _loginPassword.PlaceholderText = "留空保留已保存的密码";
                    }
                }
            }))
                await RunAsync(RefreshAsync);
        };
        FormClosing += (_, _) => _operation?.Cancel();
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
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 56));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 48));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 47));
        Controls.Add(root);
        var title = new Label
        {
            Text = heading, Font = new Font(Font.FontFamily, 19, FontStyle.Bold),
            Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft, Margin = Padding.Empty
        };
        root.Controls.Add(title, 0, 0);

        var columns = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = _accounts is null ? 2 : 1, Margin = Padding.Empty };
        if (_accounts is null)
            columns.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 244));
        columns.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        root.Controls.Add(columns, 0, 1);

        if (_accounts is null)
        {
            var sidebar = new TableLayoutPanel
            {
                BackColor = Color.White, Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3,
                Padding = new Padding(14, 12, 14, 12), Margin = new Padding(0, 0, 14, 0)
            };
            sidebar.RowStyles.Add(new RowStyle(SizeType.Absolute, 32));
            sidebar.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            sidebar.RowStyles.Add(new RowStyle(SizeType.Absolute, 44));
            sidebar.Controls.Add(Caption("已保存的配置"), 0, 0);
            _profiles.Name = "hardwareProfiles";
            _profiles.BorderStyle = BorderStyle.FixedSingle;
            sidebar.Controls.Add(_profiles, 0, 1);
            sidebar.Controls.Add(Buttons(_new, _remove), 0, 2);
            columns.Controls.Add(sidebar, 0, 0);
        }

        var fields = new TableLayoutPanel
        {
            BackColor = Color.White, Dock = DockStyle.Fill, ColumnCount = 2, AutoScroll = true,
            Padding = new Padding(18, 12, 18, 12), Margin = Padding.Empty
        };
        fields.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 128));
        fields.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        columns.Controls.Add(fields, _accounts is null ? 1 : 0, 0);

        _profileName.Name = "profileName";
        _dma.Name = "dmaDevice";
        _endpoint.Name = "dmaReadEndpoint";
        _ip.Name = "kmBoxIp";
        _port.Name = "kmBoxPort";
        _mac.Name = "kmBoxMac";
        _dmaStatus.Name = "dmaStatus";
        _kmStatus.Name = "kmBoxStatus";
        _ip.PlaceholderText = "IPv4 地址";
        _port.PlaceholderText = "1–65535";
        _mac.PlaceholderText = "8 位十六进制";

        AddRow(_accounts is null ? "配置名称" : "账号备注", _profileName, 38);
        if (_accounts is not null)
        {
            AddRow("角色名称", _characterName, 35);
            AddRow("游戏账号", _loginName, 35);
            AddRow("游戏密码", _loginPassword, 35);
        }
        AddSection("DMA 设备");
        AddRow("USB 设备", _dma, 36);
        AddRow("", _deviceNote, 34);
        AddRow("读取编号", _endpoint, 36);
        AddRow("DMA 状态", _dmaStatus, 42);
        AddSection("KMBox Net");
        AddRow("IP 地址", _ip, 35);
        AddRow("端口", _port, 35);
        AddRow("MAC", _mac, 35);
        AddRow("KMBox 状态", _kmStatus, 42);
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

        void AddRow(string label, Control field, int height)
        {
            var row = fields.RowCount++;
            fields.RowStyles.Add(new RowStyle(SizeType.Absolute, height));
            if (label.Length > 0)
                fields.Controls.Add(Caption(label), 0, row);
            fields.Controls.Add(field, 1, row);
        }

        void AddSection(string label)
        {
            var row = fields.RowCount++;
            fields.RowStyles.Add(new RowStyle(SizeType.Absolute, 29));
            var section = Caption(label);
            section.ForeColor = Accent;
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
        Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft, ForeColor = Muted,
        AutoEllipsis = true, Margin = new Padding(3, 0, 3, 0)
    };

    private static Button MakeButton(string text, string name, bool primary = false)
    {
        var button = new Button
        {
            Text = text, Name = name, AutoSize = true, MinimumSize = new Size(76, 31),
            Margin = new Padding(0, 4, 8, 4)
        };
        if (primary)
        {
            button.BackColor = Accent;
            button.ForeColor = Color.White;
            button.FlatStyle = FlatStyle.Flat;
            button.FlatAppearance.BorderSize = 0;
        }
        return button;
    }

    private static FlowLayoutPanel Buttons(params Control[] buttons)
    {
        var panel = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false, Margin = Padding.Empty };
        panel.Controls.AddRange(buttons);
        return panel;
    }

    private void ApplyProfiles(IReadOnlyList<HardwareProfile> profiles, Guid? select)
    {
        _saved = profiles;
        _hydrating = true;
        _profiles.BeginUpdate();
        try
        {
            _profiles.Items.Clear();
            _profiles.Items.AddRange(profiles.Cast<object>().ToArray());
            var index = select.HasValue ? profiles.ToList().FindIndex(x => x.Id == select.Value) : -1;
            _profiles.SelectedIndex = index >= 0 ? index : profiles.Count > 0 ? 0 : -1;
        }
        finally
        {
            _profiles.EndUpdate();
            _hydrating = false;
        }
        SetEditor(_profiles.SelectedItem as HardwareProfile);
    }

    private void SetEditor(HardwareProfile? profile)
    {
        _editing = profile;
        _selectedDevice = profile is null ? null : OfflineDevice(profile.DmaBindingKey, profile.DmaInstanceId, profile.DmaName).Device;
        _hydrating = true;
        try
        {
            _profileName.Text = profile?.Name ?? "";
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
        ResetResult(_dmaStatus);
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
                foreach (var saved in _saved)
                {
                    if (!_discovery.IsBindingOccupied(saved.DmaBindingKey, saved.DmaInstanceId) &&
                        !_discovery.Devices.Any(device => device.Matches(saved.DmaBindingKey)))
                        _dma.Items.Add(OfflineDevice(saved.DmaBindingKey, saved.DmaInstanceId, saved.DmaName));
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
                    match = OfflineDevice(key, instance, previousName ?? "已保存 DMA");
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
    }

    private void UseSavedDeviceDetails(DmaDeviceChoice selected)
    {
        var matches = _saved.Where(x => selected.Matches(x.DmaBindingKey)
            && x.DmaInstanceId.Equals(selected.InstanceId, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (matches.Length != 1)
            return;
        var profile = matches[0];
        _endpoint.Text = _discovery.IsReadEndpointOccupied(profile.DmaReadEndpoint) ? "" : profile.DmaReadEndpoint;
        _ip.Text = profile.KmBox.IpAddress;
        _port.Text = profile.KmBox.Port.ToString();
        _mac.Text = profile.KmBox.Mac;
    }

    private void ShowDeviceLocation()
    {
        _deviceNote.Text = _dma.SelectedItem switch
        {
            UnboundDevice => "保存后，此账号不绑定硬件。",
            DeviceOption { Online: false } => "已保存设备当前未发现",
            DeviceOption { Device.CanBind: false } => "USB 设备绑定不唯一",
            DeviceOption choice => choice.Device.Location,
            _ => "请选择 USB 设备并填写对应的读取编号"
        };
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
        _message.Text = "正在读取已连接的 USB 设备…";
        var selected = _selectedDevice;
        var endpoint = _endpoint.Text;
        var unbound = Equals(_dma.SelectedItem, UnboundDevice);
        var discovered = await _setup.DiscoverAsync(token);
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
        ResetResult(_dmaStatus);
        var available = discovered.Devices.Count(device => !discovered.IsDeviceOccupied(device));
        _message.Text = available == 0 && discovered.Devices.Count > 0
            ? "暂无空闲 DMA 设备，请先停止占用设备的账号，再刷新。"
            : $"发现 {discovered.Devices.Count} 个 DMA 设备，可选 {available} 个。";
        if (discovered.Diagnostics.Count > 0)
            _message.Text += string.Join(" · ", discovered.Diagnostics);
    }

    private async Task CheckAsync(CancellationToken token)
    {
        _message.Text = "正在测试所选读取编号和 KMBox 地址…";
        _dmaStatus.Text = _kmStatus.Text = "测试中";
        _dmaStatus.ForeColor = _kmStatus.ForeColor = Muted;
        try
        {
            var result = await _setup.CheckAsync(Draft(), token);
            token.ThrowIfCancellationRequested();
            if (IsDisposed)
                return;
            ShowResult(_dmaStatus, result.Dma);
            ShowResult(_kmStatus, result.KmBox);
            _message.Text = "联通测试完成。请根据实际接线核对 USB 设备与读取编号。";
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
        var draft = Draft();
        var unbound = _account is not null && Equals(_dma.SelectedItem, UnboundDevice);
        _message.Text = "正在核对设备配置…";
        var discovery = unbound ? _discovery : await _setup.DiscoverAsync(token);
        token.ThrowIfCancellationRequested();
        if (IsDisposed)
            return;
        if (_accounts is not null)
        {
            if (_account is null)
                CreatedAccountId = _accounts.Add(draft, _characterName.Text, discovery, _loginName.Text, _loginPassword.Text);
            else
                _accounts.SaveDeviceRole(_account.Id, draft.Name, _characterName.Text, _loginName.Text,
                    _loginPassword.TextLength > 0 ? _loginPassword.Text : null, unbound ? null : draft, discovery);
            _loginPassword.Clear();
            DialogResult = DialogResult.OK;
            return;
        }
        var updated = _setup.Save(draft, discovery);
        _discovery = discovery;
        var id = draft.Id == Guid.Empty ? updated[^1].Id : draft.Id;
        ApplyProfiles(updated, id);
        _message.Text = "硬件配置已保存。";
    }

    private void RemoveProfile()
    {
        if (_editing is null)
            return;
        var id = _editing.Id;
        if (MessageBox.Show(this, $"删除「{_editing.Name}」的硬件配置？", Text,
                MessageBoxButtons.OKCancel, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.OK)
            return;
        TryUpdate(() =>
        {
            ApplyProfiles(_setup.Remove(id), null);
            _message.Text = "硬件配置已删除。";
        });
    }

    private bool TryUpdate(Action action)
    {
        try
        {
            action();
            return true;
        }
        catch (Exception error) when (IsExpected(error))
        {
            _message.Text = error.Message;
            return false;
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
                _message.Text = "操作已取消。";
        }
        catch (Exception error) when (IsExpected(error))
        {
            if (!IsDisposed)
                _message.Text = error.Message;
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
        _profiles.Enabled = _profileName.Enabled = _characterName.Enabled = _dma.Enabled = _endpoint.Enabled = !busy;
        _loginName.Enabled = _loginPassword.Enabled = !busy;
        _ip.Enabled = _port.Enabled = _mac.Enabled = !busy;
        _new.Enabled = _save.Enabled = _check.Enabled = _refresh.Enabled = !busy;
        _remove.Enabled = !busy && _editing is not null;
        _cancel.Enabled = busy;
    }

    private static bool IsExpected(Exception error) => error is ArgumentException or InvalidOperationException
        or IOException or InvalidDataException or UnauthorizedAccessException or TimeoutException;

    private static void ResetResult(Label status)
    {
        status.Text = "未测试";
        status.ForeColor = Muted;
    }

    private static void ShowResult(Label status, ConnectionCheck result)
    {
        status.Text = result.Message;
        status.ForeColor = result.Passed ? Color.FromArgb(16, 108, 74) : Color.FromArgb(173, 36, 37);
    }

    private sealed record DeviceOption(DmaDeviceChoice Device, bool Online)
    {
        public override string ToString()
        {
            if (!Online)
                return $"{Device.Name} · 未连接";
            return Device.Location.Length == 0 ? Device.Name : $"{Device.Name} · {Device.Location}";
        }
    }
}
