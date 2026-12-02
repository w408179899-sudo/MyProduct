using Wow.Application.Accounts;
using Wow.Application.Scheduling;
using Wow.Cloud;
using Wow.Core.Accounts;
using Wow.Core.Configuration;
using Wow.Core.Localization;
using Wow.Core.Radar;
using Wow.Desktop.Shared;
using Wow.Infrastructure.Accounts;
using Wow.Infrastructure.Paths;

namespace Wow.Desktop.Accounts;

internal sealed partial class AccountSettingsForm
{
    private readonly CloudPlanClient? _cloud;
    private readonly ConsoleWorkspace? _workspace;
    private readonly Func<CloudPlanDocument, AccountSettingsForm>? _makeCloudEditor;
    private readonly INavigationRadarStore? _localRadar;
    private CloudNavigationRadarStore? _localPortableRadar;
    private readonly CloudNavigationRadarStore? _cloudRadar;
    private CloudPlanDocument? _cloudDocument;
    private CloudPlanSettings? _cloudDraft;
    private Control[] _localSections = [];
    private readonly RadioButton _localSource = new() { Name = "localConfigurationSource", Text = UiText.Get("本地"), AutoSize = true, Checked = true };
    private readonly RadioButton _cloudSource = new() { Name = "cloudConfigurationSource", Text = UiText.Get("云端"), AutoSize = true };
    private readonly ComboBox _cloudSchemes = new()
    {
        Name = "cloudAccountSchemes", DropDownStyle = ComboBoxStyle.DropDownList, Width = 250,
        DisplayMember = nameof(CloudPlanInfo.Name), BackColor = SettingsPalette.Input
    };
    private readonly Button _uploadCloud = Button(UiText.Get("上传云端"), "uploadCloudScheme");
    private readonly Button _refreshCloud = Button(UiText.Get("刷新"), "refreshCloudSchemes");
    private readonly Button _editCloud = Button(UiText.Get("编辑云端方案"), "editCloudScheme");
    private readonly Button _historyCloud = Button(UiText.Get("历史版本"), "cloudSchemeHistory");
    private readonly Button _copyCloud = Button(UiText.Get("另存到本地"), "copyCloudSchemeLocally");
    private readonly Label _cloudStatus = Caption("");
    private readonly CheckBox _applyCloudPreferences = Check(UiText.Get("应用此方案的定时、日志和全局设置"), "applyCloudPreferences");
    private Control[] _localSchemeRows = [];
    private Control[] _cloudSchemeRows = [];

    private void BuildSchemeSection(Panel body)
    {
        if (_cloudDraft is not null)
        {
            var draft = Button(UiText.Get("保存草稿到本机"), "saveCloudDraftLocally");
            draft.Click += async (_, _) => await EditSettingsAsync(SaveCloudDraftLocallyAsync);
            Section(body, UiText.Get("云端方案"), Row(_currentScheme), Row(Caption(UiText.Get("方案名称")), _schemeName, draft));
            return;
        }

        var localList = Row(Caption(UiText.Get("已保存方案")), _savedSchemes, _loadScheme, _deleteScheme, _uploadCloud);
        var localName = Row(Caption(UiText.Get("保存为")), _schemeName);
        if (_cloud is null)
        {
            _uploadCloud.Visible = false;
            Section(body, UiText.Get("方案"), Row(_currentScheme), localList, localName);
            return;
        }

        _localSchemeRows = [localList, localName];
        _cloudSchemeRows = [
            Row(Caption(UiText.Get("云端方案")), _cloudSchemes, _refreshCloud, _editCloud),
            Row(_historyCloud, _copyCloud, _applyCloudPreferences),
            Row(_cloudStatus)
        ];
        _cloudSource.Enabled = _cloud.IsConfigured || _account.CloudPlan is not null;
        var source = Row(Caption(UiText.Get("配置来源")), _localSource, _cloudSource, _currentScheme);
        if (!_cloud.IsConfigured) source.Controls.Add(Caption(UiText.Get("云端未配置")));
        Section(body, UiText.Get("方案"), [source, localList, localName, .. _cloudSchemeRows]);

        _localSource.CheckedChanged += (_, _) =>
        {
            UpdateSourceControls();
            if (_localSource.Checked) MarkDirty();
        };
        _cloudSource.CheckedChanged += async (_, _) =>
        {
            UpdateSourceControls();
            if (_loading || !_cloudSource.Checked) return;
            MarkDirty();
            await EditSettingsAsync(() => RefreshCloudPlansAsync(_account.CloudPlan?.Id));
        };
        _cloudSchemes.SelectedIndexChanged += (_, _) =>
        {
            UpdateCloudSelection();
            if (_cloudSource.Checked) MarkDirty();
        };
        _refreshCloud.Click += async (_, _) => await EditSettingsAsync(() => RefreshCloudPlansAsync(SelectedCloud?.Id));
        _uploadCloud.Click += async (_, _) => await EditSettingsAsync(UploadLocalSchemeAsync);
        _editCloud.Click += async (_, _) => await EditSettingsAsync(EditCloudSchemeAsync);
        _copyCloud.Click += async (_, _) => await EditSettingsAsync(CopyCloudSchemeLocallyAsync);
        _historyCloud.Click += async (_, _) => await EditSettingsAsync(RestoreCloudRevisionAsync);
    }

    private CloudPlanInfo? SelectedCloud => _cloudSchemes.SelectedItem as CloudPlanInfo;

    private void UpdateSourceControls()
    {
        var cloudSelected = _cloudSource.Checked;
        foreach (var row in _localSchemeRows) row.Visible = !cloudSelected;
        foreach (var row in _cloudSchemeRows) row.Visible = cloudSelected;
        foreach (var section in _localSections) section.Enabled = !cloudSelected;
        _currentScheme.Text = cloudSelected ? UiText.Get("共享配置") : SchemeCaption(_schemeName.Text);
        UpdateCloudSelection();
    }

    private void UpdateCloudSelection()
    {
        var info = SelectedCloud;
        _editCloud.Enabled = _copyCloud.Enabled = _historyCloud.Enabled = info is not null;
        _cloudStatus.Text = info is null ? UiText.Get("请选择云端方案。") :
            UiText.Format("第 {0} 版 · {1} · {2}", info.Revision, info.UpdatedAt.ToLocalTime(), info.UpdatedBy);
    }

    private async Task RefreshCloudPlansAsync(Guid? selected)
    {
        var fallback = selected is Guid id && _cloud!.IsConfigured ? _cloud.Bind(id) : _account.CloudPlan;
        var (plans, cached) = await _cloud!.ListForSelectionAsync(fallback);
        _cloudSchemes.BeginUpdate();
        try
        {
            _cloudSchemes.Items.Clear();
            _cloudSchemes.Items.AddRange(plans.Cast<object>().ToArray());
            _cloudSchemes.SelectedItem = plans.FirstOrDefault(plan => plan.Id == selected);
        }
        finally { _cloudSchemes.EndUpdate(); }
        UpdateCloudSelection();
        if (cached && SelectedCloud is { } info)
            _cloudStatus.Text = UiText.Format("离线 · 本机缓存第 {0} 版", info.Revision);
    }

    private async Task SaveCloudBindingAsync()
    {
        RequireIdleRoutes();
        if (!await ResolveRouteDraftsAsync()) return;
        var choice = SelectedCloud ?? throw new InvalidOperationException("请先选择一个云端方案。");
        var binding = _cloud!.Bind(choice.Id);
        var loaded = await _cloud.LoadAsync(binding, allowCache: true);
        var preferences = _applyCloudPreferences.Checked ? loaded.Settings : null;
        var password = _clearPassword.Checked ? "" : _password.TextLength > 0 ? _password.Text : null;
        var accountName = _name.Text;
        var login = _login.Text;
        var logging = _logging.Checked;
        await Task.Run(() => _accounts.SaveCloudPlan(_account.Id, accountName, login, password, logging, binding, preferences));
        HasSaved = true;
        if (preferences?.ManagerDefaults is { } defaults && _workspace is { } workspace)
            await Task.Run(() => workspace.SaveSettings(defaults));
        _loading = true;
        try
        {
            _accountName = accountName.Trim();
            Text = UiText.Format("账号设置 - {0}", _accountName);
            if (password is not null) _clearPassword.Enabled = password.Length > 0;
            _clearPassword.Checked = false;
            _password.Clear();
            _applyCloudPreferences.Checked = false;
        }
        finally { _loading = false; }
        _status.Text = loaded.FromCache ?
            UiText.Format("已绑定云端方案「{0}」· 缓存第 {1} 版", choice.Name, loaded.Document.Info.Revision) :
            UiText.Format("已绑定云端方案「{0}」· 第 {1} 版", choice.Name, loaded.Document.Info.Revision);
    }

    private async Task UploadLocalSchemeAsync()
    {
        if (_savedSchemes.SelectedItem is not AccountScheme selection) return;
        var name = PromptSchemeName(UiText.Get("上传云端"), selection.Name);
        if (name is null) return;
        _status.Text = UiText.Get("正在上传整套方案…");
        var content = await Task.Run(() =>
        {
            var scheme = _schemes.Load().SingleOrDefault(item => AccountScheme.NameComparer.Equals(item.Name, selection.Name))
                ?? throw new InvalidOperationException("本地方案已删除，请重新选择。");
            var local = AccountRunConfiguration.FromLocal(scheme.Settings, _monsterRoutes, _monsterFilters);
            var automation = local.Automation;
            var maps = new[] { automation.ReviveRoute.MapId, automation.HuntRoute.MapId, automation.CleanupRoute.MapId,
                automation.Maintenance.CleanupNpc?.MapId, automation.Maintenance.RepairNpc?.MapId, automation.Maintenance.ArrowNpc?.MapId }
                .OfType<uint>().Distinct();
            return new CloudPlanSettings
            {
                Automation = automation,
                ExcludedMonsters = local.ExcludedMonsters,
                RevivePriorities = local.RevivePriorities,
                Schedule = _account.Schedule,
                EnableFileLogging = _account.EnableFileLogging,
                ManagerDefaults = _workspace?.CurrentSettings,
                RadarMaps = local.RadarMaps ?? (_localRadar is null ? [] : maps.Select(_localRadar.Load)
                    .Where(map => map.Walls.Length > 0 || map.Doors.Length > 0).ToArray())
            };
        });
        var existing = (await _cloud!.ListAsync()).SingleOrDefault(item => AccountScheme.NameComparer.Equals(item.Name, name));
        var id = existing?.Id ?? Guid.NewGuid();
        if (existing is not null)
        {
            if (ThemedMessage.Show(this, UiText.Format("云端已有「{0}」第 {1} 版。用本地整套方案更新它？", existing.Name, existing.Revision),
                    UiText.Get("更新云端方案"), MessageBoxButtons.YesNo, MessageBoxIcon.Question,
                    MessageBoxDefaultButton.Button2) != DialogResult.Yes)
            {
                _status.Text = UiText.Get("已取消更新。可更换名称后再上传。");
                return;
            }
            var current = await _cloud.GetRevisionAsync(id, existing.Revision);
            _ = CloudPlanSettings.Read(current, forEditing: true);
        }
        var saved = await _cloud.SaveAsync(id, existing?.Revision ?? 0, name, content);
        _status.Text = UiText.Format("已上传「{0}」· 第 {1} 版。", saved.Info.Name, saved.Info.Revision);
    }

    private async Task EditCloudSchemeAsync()
    {
        if (SelectedCloud is not { } selected) return;
        var binding = _cloud!.Bind(selected.Id);
        var pending = await _cloud.ReadDraftAsync(binding);
        var loaded = await _cloud.LoadAsync(binding, allowCache: true);
        var resume = pending is not null && ThemedMessage.Show(this,
            UiText.Format("找到基于第 {0} 版的本机草稿。继续编辑这个草稿？", pending.Info.Revision),
            UiText.Get("云端方案草稿"), MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes;
        using var editor = _makeCloudEditor!(resume ? pending! : loaded.Document);
        if (resume) editor._savedLocalDraft = pending;
        if (resume)
            editor._status.Text = UiText.Format("已恢复本机草稿 · 基于第 {0} 版", pending!.Info.Revision);
        else if (loaded.FromCache)
            editor._status.Text = UiText.Format("离线缓存 · 第 {0} 版", loaded.Document.Info.Revision);
        OwnedDialogs.Show(editor, this);
        if (editor.HasSaved)
            await RefreshCloudPlansAsync(selected.Id);
    }

    private async Task CopyCloudSchemeLocallyAsync()
    {
        if (SelectedCloud is not { } selection) return;
        var loaded = await _cloud!.LoadAsync(_cloud.Bind(selection.Id), allowCache: true);
        _ = CloudPlanSettings.Read(loaded.Document, forEditing: true);
        var name = PromptSchemeName(UiText.Get("另存到本地"), selection.Name);
        if (name is null) return;
        var copy = new AccountScheme(name, loaded.Settings.ToLocalAutomation()) { Revision = Guid.NewGuid() };
        await Task.Run(() => _schemes.Update(schemes =>
        {
            if (schemes.Any(scheme => AccountScheme.NameComparer.Equals(scheme.Name, name)))
                throw new InvalidOperationException("本地已有同名方案，请更换名称。");
            return [.. schemes, copy];
        }));
        await RefreshSchemesAsync(name);
        _status.Text = UiText.Format("已将「{0}」另存为本地自动化方案。", name);
    }

    private async Task RestoreCloudRevisionAsync()
    {
        if (SelectedCloud is not { } current) return;
        var history = (await _cloud!.HistoryAsync(current.Id)).Where(item => item.Revision < current.Revision).ToArray();
        if (history.Length == 0)
        {
            _status.Text = UiText.Get("此方案暂无更早的版本。");
            return;
        }
        using var form = new AccountEditDialogs.EditDialog(UiText.Get("恢复云端历史版本"), "restoreCloudScheme");
        var versions = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 260 };
        versions.Format += (_, args) =>
        {
            if (args.ListItem is CloudPlanInfo info)
                args.Value = UiText.Format("第 {0} 版 · {1} · {2}", info.Revision, info.UpdatedAt.ToLocalTime(), info.UpdatedBy);
        };
        versions.Items.AddRange(history.Cast<object>().ToArray());
        versions.SelectedIndex = 0;
        form.AddField(UiText.Get("恢复为"), versions);
        CloudPlanInfo? chosen = null;
        form.SetSave(() => { chosen = versions.SelectedItem as CloudPlanInfo; return () => { }; });
        if (OwnedDialogs.Show(form, this) != DialogResult.OK || chosen is null) return;
        var previous = await _cloud.GetRevisionAsync(current.Id, chosen.Revision);
        var expected = await _cloud.GetRevisionAsync(current.Id, current.Revision);
        var restored = await _cloud.RestoreAsync(expected, previous);
        await RefreshCloudPlansAsync(current.Id);
        _status.Text = UiText.Format("已恢复内容并保存为第 {0} 版。", restored.Info.Revision);
    }

    private string? PromptSchemeName(string title, string initial)
    {
        using var form = new AccountEditDialogs.EditDialog(title, "cloudSchemeNameDialog");
        var input = TextField("cloudSchemeName");
        input.Text = initial;
        input.MaxLength = AccountScheme.MaximumNameLength;
        string? name = null;
        form.AddField(UiText.Get("方案名称"), input);
        form.SetSave(() =>
        {
            name = AccountScheme.NormalizeName(input.Text);
            if (name.Length == 0) throw new ArgumentException("请填写方案名称。");
            return () => { };
        });
        return OwnedDialogs.Show(form, this) == DialogResult.OK ? name : null;
    }

    private readonly TextBox _cloudExcluded = CloudRuleList("cloudExcludedMonsters");
    private readonly TextBox _cloudPriorities = CloudRuleList("cloudRevivePriorities");
    private readonly CheckBox _cloudAccountLogging = Check(UiText.Get("保存此后台的诊断日志"), "cloudAccountLogging");
    private readonly CheckBox _cloudGlobalLogging = Check(UiText.Get("保存诊断日志"), "cloudGlobalLogging");
    private readonly CheckBox _cloudTray = Check(UiText.Get("关闭窗口时最小化到系统托盘"), "cloudCloseToTray");
    private readonly NumericUpDown _cloudLogHours = Number("cloudLogRetentionHours", 1, (int)TimeSpan.MaxValue.TotalHours);
    private readonly NumericUpDown _cloudLogMiB = Number("cloudLogDirectoryMiB", 1, int.MaxValue);
    private bool _cloudRulesOpened;
    private CloudPlanDocument? _savedLocalDraft;

    private static TextBox CloudRuleList(string name) => new()
    {
        Name = name, Multiline = true, Height = 92, ScrollBars = ScrollBars.Vertical, BackColor = SettingsPalette.Input
    };

    private void PopulateCloudRules(TabPage page)
    {
        var draft = _cloudDraft!;
        var global = draft.ManagerDefaults ?? new ManagerSettings();
        var body = Stack();
        _cloudExcluded.Lines = draft.ExcludedMonsters;
        _cloudPriorities.Lines = draft.RevivePriorities;
        _cloudAccountLogging.Checked = draft.EnableFileLogging ?? true;
        _cloudGlobalLogging.Checked = global.EnableFileLogging;
        _cloudTray.Checked = global.CloseToTray;
        _cloudLogHours.Value = global.LogRetentionHours;
        _cloudLogMiB.Value = global.LogDirectoryMiB;
        Section(body, UiText.Get("云端怪物过滤"), _cloudExcluded);
        Section(body, UiText.Get("复活路线击杀优先级（一行一个，越靠上越优先）"), _cloudPriorities);
        var schedule = Button(UiText.Get("编辑定时计划"), "editCloudSchedule");
        var scheduleStatus = Caption("");
        SetScheduleStatus();
        schedule.Click += (_, _) => AccountEditDialogs.ShowSchedule(this, _account with { Schedule = _cloudDraft!.Schedule }, value =>
        {
            _cloudDraft = _cloudDraft! with { Schedule = value };
            SetScheduleStatus();
            MarkDirty();
        });
        Section(body, UiText.Get("定时计划"), Row(schedule, scheduleStatus));
        Section(body, UiText.Get("日志和全局设置"), Row(_cloudAccountLogging, _cloudGlobalLogging), Row(_cloudTray),
            Row(Caption(UiText.Get("保留小时数")), _cloudLogHours, Caption(UiText.Get("日志上限 MiB")), _cloudLogMiB));
        page.Controls.Add(body);
        TrackChanges(_cloudExcluded, _cloudPriorities, _cloudAccountLogging, _cloudGlobalLogging, _cloudTray, _cloudLogHours, _cloudLogMiB);
        _cloudRulesOpened = true;

        void SetScheduleStatus() => scheduleStatus.Text = _cloudDraft?.Schedule is { Enabled: true }
            ? UiText.Get("已启用") : UiText.Get("未开启");
    }

    private CloudPlanSettings CaptureCloudDraft()
    {
        var current = _cloudDraft! with { Automation = ReadAutomationSettings() };
        if (_cloudRadar is not null)
        {
            current = current with { RadarMaps = MergeRadarMaps(current.RadarMaps, _cloudRadar) };
        }
        if (!_cloudRulesOpened) return current;
        return current with
        {
            ExcludedMonsters = _cloudExcluded.Lines,
            RevivePriorities = _cloudPriorities.Lines,
            EnableFileLogging = _cloudAccountLogging.Checked,
            ManagerDefaults = (current.ManagerDefaults ?? new ManagerSettings()) with
            {
                CloseToTray = _cloudTray.Checked,
                EnableFileLogging = _cloudGlobalLogging.Checked,
                LogRetentionHours = (int)_cloudLogHours.Value,
                LogDirectoryMiB = (int)_cloudLogMiB.Value
            }
        };
    }

    private bool HasCloudDraftChanges()
    {
        var saved = _savedLocalDraft ?? _cloudDocument!;
        return !TryReadCameraCalibration(out _) || _schemeName.Text.Trim() != saved.Info.Name ||
            CaptureCloudDraft().ToJson().GetRawText() != CloudPlanSettings.Read(saved).ToJson().GetRawText();
    }

    private async Task SaveCloudDraftLocallyAsync()
    {
        RequireIdleRoutes();
        var name = AccountScheme.NormalizeName(_schemeName.Text);
        if (name.Length == 0) throw new ArgumentException("请填写云端方案名称。");
        var current = _cloudDocument!;
        var draft = new CloudPlanDocument(current.Info with { Name = name }, CaptureCloudDraft().ToJson());
        await _cloud!.SaveDraftAsync(draft);
        _savedLocalDraft = draft;
        _status.Text = UiText.Get("草稿已保存在本机，联网后可提交到云端。");
    }

    private async Task SaveCloudDraftAsync()
    {
        var current = _cloudDocument!;
        var settings = CaptureCloudDraft();
        var saved = await _cloud!.SaveAsync(current.Info.Id, current.Info.Revision, _schemeName.Text, settings);
        _cloudDocument = saved;
        _cloudDraft = settings;
        HasSaved = true;
        _schemeName.Text = saved.Info.Name;
        _currentScheme.Text = SchemeCaption(saved.Info.Name);
        foreach (var editor in _routeEditors) editor.MarkDraftSaved();
        if (_savedLocalDraft is not null)
            await _cloud.ClearDraftAsync(_savedLocalDraft);
        _savedLocalDraft = null;
        _status.Text = UiText.Format("已保存云端方案「{0}」· 第 {1} 版", saved.Info.Name, saved.Info.Revision);
    }
}
