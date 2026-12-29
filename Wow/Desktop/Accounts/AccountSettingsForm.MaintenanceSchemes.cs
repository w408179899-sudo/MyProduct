using Wow.Core.Accounts;
using Wow.Core.Localization;
using Wow.Desktop.Shared;

namespace Wow.Desktop.Accounts;

internal sealed partial class AccountSettingsForm
{
    private readonly IMaintenanceSchemeStore? _maintenanceSchemes;
    private readonly CheckBox _maintenanceEnabled = Check(UiText.Get("清包、修理和补给"), "maintenanceEnabled");
    private IReadOnlyList<MaintenanceScheme> _maintenanceSchemeOptions = [];
    private MaintenanceNpcSettings? _maintenanceSchemeBaseline;
    private bool _maintenanceSchemeOptionsLoaded;
    private bool _maintenanceSchemeOptionsLoading;
    private ComboBox? _maintenanceSchemeChoices;
    private TextBox _maintenanceSchemeName = null!;
    private Button _saveNewMaintenanceScheme = null!;
    private Button _updateMaintenanceScheme = null!;

    private Control CreateMaintenanceHeading()
    {
        var heading = _maintenanceEnabled;
        heading.ForeColor = SettingsPalette.Border;
        heading.Font = new Font("Microsoft YaHei UI", 11, FontStyle.Bold);
        TrackChanges(heading);
        if (_maintenanceSchemes is null) return heading;
        heading.Margin = new Padding(3, 4, 12, 5);
        var choices = _maintenanceSchemeChoices = new ComboBox
        {
            Name = "maintenanceSchemeChoices", DropDownStyle = ComboBoxStyle.DropDownList,
            DisplayMember = nameof(MaintenanceScheme.Name), BackColor = SettingsPalette.Input,
            Width = Math.Max(132, TextRenderer.MeasureText(UiText.Get("账号自定义"), Font).Width + 42),
            AccessibleName = UiText.Get("整备方案")
        };
        _maintenanceSchemeName = TextField("maintenanceSchemeName");
        _saveNewMaintenanceScheme = Button(UiText.Get("另存整备"), "saveNewMaintenanceScheme");
        _updateMaintenanceScheme = Button(UiText.Get("更新整备"), "updateMaintenanceScheme");
        _maintenanceSchemeName.Width = 112;
        _maintenanceSchemeName.MaxLength = AccountScheme.MaximumNameLength;
        var schemeNameField = SettingsLayout.Field(_maintenanceSchemeName, UiText.Get("整备方案名"));
        choices.SelectionChangeCommitted += (_, _) =>
        {
            if (choices.SelectedIndex < 0) return;
            var selected = choices.SelectedItem as MaintenanceScheme;
            var draft = _maintenance with { SchemeId = selected?.Id };
            if (selected is not null) draft = selected.Npcs.ApplyTo(draft);
            ApplyMaintenanceNpcSettings(draft, refreshChoices: false);
            UpdateMaintenanceSchemeActions(selected);
            MarkDirty();
        };
        _saveNewMaintenanceScheme.Click += async (_, _) => await EditSettingsAsync(() => SaveMaintenanceSchemeAsync(expected: null));
        _updateMaintenanceScheme.Click += async (_, _) =>
        {
            if (choices.SelectedItem is MaintenanceScheme expected)
                await EditSettingsAsync(() => SaveMaintenanceSchemeAsync(expected));
        };
        DisplayMaintenanceSchemeSelection();
        return Row(heading, choices, schemeNameField, _saveNewMaintenanceScheme, _updateMaintenanceScheme);
    }

    private MaintenanceScheme? FindMaintenanceScheme(Guid? id) => id is { } key
        ? _maintenanceSchemeOptions.SingleOrDefault(item => item.Id == key) : null;

    private void DisplayMaintenanceSchemeSelection()
    {
        if (_maintenanceSchemeChoices is not { } choices) return;
        var selected = FindMaintenanceScheme(_maintenance.SchemeId);
        var redraw = choices.IsHandleCreated;
        if (redraw) choices.BeginUpdate();
        try
        {
            choices.Items.Clear();
            choices.Items.Add(UiText.Get(selected is null && _maintenance.SchemeId.HasValue
                ? "整备方案不可用" : "账号自定义"));
            choices.Items.AddRange(_maintenanceSchemeOptions.Cast<object>().ToArray());
            if (selected is null) choices.SelectedIndex = 0;
            else choices.SelectedItem = selected;
            UpdateMaintenanceSchemeActions(selected);
        }
        finally { if (redraw) choices.EndUpdate(); }
    }

    private void UpdateMaintenanceSchemeActions(MaintenanceScheme? selected)
    {
        _maintenanceSchemeName.Text = selected?.Name ?? "";
        _maintenanceSchemeChoices!.Enabled = _maintenanceSchemeName.Enabled = _saveNewMaintenanceScheme.Enabled =
            _maintenanceSchemeOptionsLoaded;
        _updateMaintenanceScheme.Enabled = selected is not null;
    }

    private async Task RefreshMaintenanceSchemesAsync()
    {
        if (_maintenanceSchemes is null || _maintenanceSchemeOptionsLoaded || _maintenanceSchemeOptionsLoading) return;
        _maintenanceSchemeOptionsLoading = true;
        try
        {
            var options = await Task.Run(_maintenanceSchemes.Load);
            UpdateSettingsUi(() =>
            {
                if (_maintenanceSchemeOptionsLoaded) return;
                _maintenanceSchemeOptions = options;
                _maintenanceSchemeOptionsLoaded = true;
                var draft = _maintenance;
                var wasLoading = _loading;
                _loading = true;
                try
                {
                    if (MaintenanceNpcSettings.From(draft) == _maintenanceSchemeBaseline && FindMaintenanceScheme(draft.SchemeId) is { } selected)
                        ApplyMaintenanceNpcSettings(selected.Npcs.ApplyTo(draft));
                    else
                        DisplayMaintenanceSchemeSelection();
                }
                finally { _loading = wasLoading; }
            });
        }
        catch (Exception error) when (AccountEditDialogs.IsSetupError(error))
        {
            UpdateSettingsUi(() => _status.Text = UiText.Get(error.Message));
        }
        finally { UpdateSettingsUi(() => _maintenanceSchemeOptionsLoading = false); }
    }

    private async Task SaveMaintenanceSchemeAsync(MaintenanceScheme? expected)
    {
        var name = _maintenanceSchemeName.Text;
        var draft = _maintenance;
        var settings = MaintenanceNpcSettings.From(draft);
        var saved = await Task.Run(() => _maintenanceSchemes!.Save(name, settings, expected));
        UpdateSettingsUi(() =>
        {
            _maintenanceSchemeOptions = _maintenanceSchemeOptions.Where(item => item.Id != saved.Id).Append(saved)
                .OrderBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
            ApplyMaintenanceNpcSettings(saved.Npcs.ApplyTo(draft with { SchemeId = saved.Id }));
            _status.Text = UiText.Format("整备方案「{0}」已保存。点击「保存账号设置」以保存当前选用。", saved.Name);
        });
    }
}
