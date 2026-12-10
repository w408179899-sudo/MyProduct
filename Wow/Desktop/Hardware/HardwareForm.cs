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
    private readonly AccountSetup? _accounts;
    private readonly AccountProfile? _account;
    private readonly Guid? _initialProfile;
    private readonly Func<IWin32Window, CancellationToken, Task<bool>>? _prepare;
    private readonly Func<HardwareProfile, CancellationToken, Task<string>>? _readCharacter;
    private readonly ListBox _profiles = new() { Dock = DockStyle.Fill, DisplayMember = nameof(HardwareProfile.Name) };
    private readonly TextBox _profileName = new() { Dock = DockStyle.Fill };
    private readonly ComboBox _dma = new() { Dock = DockStyle.Fill, DropDownStyle = ComboBoxStyle.DropDownList, DropDownWidth = 600 };
    private readonly ComboBox _endpoint = new() { Dock = DockStyle.Fill, DropDownStyle = ComboBoxStyle.DropDown };
    private readonly TextBox _ip = new() { Dock = DockStyle.Fill };
    private readonly TextBox _port = new() { Dock = DockStyle.Fill };
    private readonly TextBox _mac = new() { Dock = DockStyle.Fill };
    private readonly Label _deviceNote = new ConnectionStatusLabel { MinimumSize = new Size(0, 26) };
    private readonly Label _dmaStatus = new ConnectionStatusLabel();
    private readonly Label _kmStatus = new ConnectionStatusLabel();
    private readonly Label _message = StatusLabel();
    private readonly Button _refresh = MakeButton(UiText.Get("刷新 DMA"), "refreshDma");
    private readonly Button _check = MakeButton(UiText.Get("联通测试"), "checkHardware");
    private readonly Button _save = MakeButton(UiText.Get("保存配置"), "saveProfile", primary: true);
    private readonly Button _new = MakeButton(UiText.Get("新建"), "newProfile");
    private readonly Button _remove = MakeButton(UiText.Get("删除"), "removeProfile");
    private readonly Button _cancel = MakeButton(UiText.Get("取消当前操作"), "cancelOperation");
    private DmaDeviceList _discovery = new([], []);
    private IReadOnlyList<HardwareProfile> _saved = [];
    private HardwareProfile? _editing;
    private DmaDeviceChoice? _selectedDevice;
    private CancellationTokenSource? _operation;
    private bool _hydrating;
    private bool _ready;
    private bool _committing;
    private bool _closeAfterCommit;
    private (HardwareProfile Hardware, string Name)? _checkedCharacter;

    public Guid? CreatedAccountId { get; private set; }

    public HardwareForm(HardwareSetup setup, Guid? initialProfile = null, AccountSetup? addAccount = null,
        Func<HardwareProfile, CancellationToken, Task<string>>? readCharacter = null)
        : this(setup, initialProfile, addAccount, null, null, readCharacter)
    {
    }

    public HardwareForm(HardwareSetup setup, AccountSetup accounts, AccountProfile account,
        Func<IWin32Window, CancellationToken, Task<bool>>? prepare = null,
        Func<HardwareProfile, CancellationToken, Task<string>>? readCharacter = null)
        : this(setup, account.HardwareProfileId, accounts, account, prepare, readCharacter)
    {
    }

    private HardwareForm(HardwareSetup setup, Guid? initialProfile, AccountSetup? accounts, AccountProfile? account,
        Func<IWin32Window, CancellationToken, Task<bool>>? prepare,
        Func<HardwareProfile, CancellationToken, Task<string>>? readCharacter)
    {
        _setup = setup;
        _accounts = accounts;
        _account = account;
        _initialProfile = initialProfile;
        _prepare = prepare;
        _readCharacter = readCharacter;
        Name = account is not null ? "deviceRoleDialog" : accounts is null ? "hardwareForm" : "addAccountHardware";
        var title = account is not null ? UiText.Get("设备/角色") : accounts is null ? UiText.Get("硬件配置") : UiText.Get("添加账号");
        Text = $"WOWwow · {title}";
        StartPosition = accounts is null ? FormStartPosition.CenterScreen : FormStartPosition.CenterParent;
        AutoScaleMode = AutoScaleMode.Dpi;
        Font = new Font("Microsoft YaHei UI", 10);
        ClientSize = accounts is null ? new Size(940, 594) : new Size(704, 605);
        MinimumSize = accounts is null ? new Size(790, 570) : new Size(620, 535);
        if (accounts is not null)
            ShowInTaskbar = MinimizeBox = false;
        BuildLayout(title);
        DesktopTheme.Apply(this, ShowAccountFields);
        _message.Text = UiText.Get("正在加载设备配置…");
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
        _remove.Click += async (_, _) => await RunAsync(RemoveProfileAsync);
        _refresh.Click += async (_, _) => await RunAsync(_ready ? RefreshAsync : InitializeAsync);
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
                if (_accounts is not null && _selectedDevice is not null)
                    UseSavedDeviceDetails(_selectedDevice);
            }
        };
        _endpoint.TextChanged += (_, _) => { if (!_hydrating) ResetCheck(_dmaStatus); };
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

    private void ShowAccountFields()
    {
        if (_account is null) return;
        _profileName.Text = _account.Name;
    }

    private async Task InitializeAsync(CancellationToken token)
    {
        _message.Text = UiText.Get("正在加载设备配置…");
        if (_prepare is not null)
        {
            if (!await _prepare(this, token))
            {
                if (!IsDisposed) Close();
                return;
            }
        }
        var profiles = await Task.Run(_setup.Load, token);
        token.ThrowIfCancellationRequested();
        if (IsDisposed) return;

        DesktopTheme.BatchLayout(this, () =>
        {
            if (_accounts is null)
                ApplyProfiles(profiles, _initialProfile);
            else
            {
                _saved = profiles;
                SetEditor(_saved.SingleOrDefault(profile => profile.Id == _initialProfile));
                ShowAccountFields();
            }
        });
        _ready = true;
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
        intro.Controls.Add(new Label
        {
            Text = UiText.Get("填好设备信息后，先点「联通测试」，通过后再保存。"),
            Dock = DockStyle.Fill, ForeColor = SettingsPalette.Muted, Margin = Padding.Empty
        }, 0, 1);
        root.Controls.Add(intro, 0, 0);

        var columns = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = _accounts is null ? 2 : 1, Margin = Padding.Empty };
        if (_accounts is null)
            columns.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 244));
        columns.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        columns.SuspendLayout();

        if (_accounts is null)
        {
            var sidebar = new TableLayoutPanel
            {
                BackColor = SettingsPalette.Surface, Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3,
                Padding = new Padding(14, 12, 14, 12), Margin = new Padding(0, 0, 14, 0)
            };
            sidebar.RowStyles.Add(new RowStyle(SizeType.Absolute, 32));
            sidebar.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            sidebar.RowStyles.Add(new RowStyle(SizeType.Absolute, 44));
            sidebar.Controls.Add(Caption(UiText.Get("已保存的配置")), 0, 0);
            _profiles.Name = "hardwareProfiles";
            _profiles.BorderStyle = BorderStyle.FixedSingle;
            sidebar.Controls.Add(_profiles, 0, 1);
            sidebar.Controls.Add(Buttons(_new, _remove), 0, 2);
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

        AddRow(_accounts is null ? UiText.Get("配置名称") : UiText.Get("账号备注"), _profileName, 38);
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
        columns.Controls.Add(DesktopTheme.Card(fieldViewport, SettingsPalette.Surface, new Padding(2, 2, 2, 4)), _accounts is null ? 1 : 0, 0);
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
                    match = OfflineDevice(key, instance, previousName ?? UiText.Get("已保存 DMA"));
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
            UnboundOption => UiText.Get("保存后，此账号不绑定硬件。"),
            DeviceOption { Online: false } => UiText.Get("已保存设备当前未发现"),
            DeviceOption { Device.CanBind: false } => UiText.Get("USB 设备绑定不唯一"),
            DeviceOption choice => choice.Device.Location,
            _ => UiText.Get("请选择 USB 设备并填写对应的读取编号")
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
            if (_accounts is null || _readCharacter is null || !result.Dma.Passed || !result.KmBox.Passed)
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
        var draft = Draft();
        var unbound = _account is not null && Equals(_dma.SelectedItem, UnboundDevice);
        _message.Text = UiText.Get("正在核对设备配置…");
        var discovery = unbound ? _discovery : await Task.Run(() => _setup.DiscoverAsync(token), token);
        token.ThrowIfCancellationRequested();
        if (IsDisposed)
            return;
        if (_accounts is not null)
        {
            var character = !unbound && _checkedCharacter is { } check && IsSameCheckedHardware(check.Hardware, draft)
                ? check.Name : null;
            CreatedAccountId = await CommitAsync<Guid?>(() =>
            {
                if (_account is null) return _accounts.Add(draft, character ?? "", discovery);
                _accounts.SaveDeviceRole(_account.Id, draft.Name, character, unbound ? null : draft, discovery);
                return null;
            });
            DialogResult = DialogResult.OK;
            return;
        }
        var updated = await CommitAsync(() => _setup.Save(draft, discovery));
        _discovery = discovery;
        var id = draft.Id == Guid.Empty ? updated[^1].Id : draft.Id;
        ApplyProfiles(updated, id);
        _message.Text = UiText.Get("硬件配置已保存。");
    }

    private async Task RemoveProfileAsync(CancellationToken token)
    {
        if (_editing is null)
            return;
        var id = _editing.Id;
        if (ThemedMessage.Show(this, UiText.Format("删除「{0}」的硬件配置？", _editing.Name), Text,
                MessageBoxButtons.OKCancel, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.OK)
            return;
        token.ThrowIfCancellationRequested();
        var updated = await CommitAsync(() => _setup.Remove(id));
        ApplyProfiles(updated, null);
        _message.Text = UiText.Get("硬件配置已删除。");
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
        var canEdit = _ready && !busy;
        _profiles.Enabled = _profileName.Enabled = _dma.Enabled = _endpoint.Enabled = canEdit;
        _ip.Enabled = _port.Enabled = _mac.Enabled = canEdit;
        _new.Enabled = _save.Enabled = _check.Enabled = canEdit;
        _refresh.Enabled = !busy;
        _remove.Enabled = canEdit && _editing is not null;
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

    private sealed record DeviceOption(DmaDeviceChoice Device, bool Online)
    {
        public override string ToString()
        {
            if (!Online)
                return UiText.Format("{0} · 未连接", Device.Name);
            return Device.Location.Length == 0 ? Device.Name : $"{Device.Name} · {Device.Location}";
        }
    }
}
