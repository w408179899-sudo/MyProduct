using Wow.Core.Accounts;
using Wow.Core.Localization;
using Wow.Desktop.Shared;

namespace Wow.Desktop.Accounts;

internal sealed partial class AccountSettingsForm
{
    private readonly ComboBox _savedSchemes = new()
    {
        Name = "savedAccountSchemes", DropDownStyle = ComboBoxStyle.DropDownList, Width = 265,
        DisplayMember = nameof(AccountScheme.Name), BackColor = SettingsPalette.Input
    };
    private readonly TextBox _schemeName = TextField("accountSchemeName");
    private readonly Label _currentScheme = Caption("");
    private readonly Button _loadScheme = Button(UiText.Get("加载到本账号"), "loadAccountScheme");
    private readonly Button _deleteScheme = Button(UiText.Get("删除方案"), "deleteAccountScheme");
    private readonly ComboBox _mode = new()
    {
        Name = "hangupMode", DropDownStyle = ComboBoxStyle.DropDownList, Width = 144, BackColor = SettingsPalette.Input
    };
    private readonly NumericUpDown _stationaryRadius = Number("stationaryRadius", 1, 500, 1);
    private readonly CheckBox _autoHunt = Check(UiText.Get("启用自动挂机"), "autoHuntEnabled");
    private readonly TextBox _loginCharacter = TextField("autoLoginCharacter");
    private readonly CheckBox _petLevelLimitEnabled = Check(UiText.Get("角色等级 ≤"), "petLevelLimitEnabled");
    private readonly NumericUpDown _petLevelLimit = Number("petLevelLimit", 1, AccountAutomationSettings.MaximumPetLevelLimit);
    private readonly CheckBox _hunter = Check(UiText.Get("猎人"), "hunterEnabled");
    private readonly Button _pickPetSummonKey = Button("=", "petSummonKey");
    private readonly Button _pickPetAttackKey = Button("-", "petAttackKey");
    private readonly Button _pickPetReviveKey = Button("0", "petReviveKey");
    private string _petSummonKey = AccountAutomationSettings.DefaultPetSummonKey;
    private string _petAttackKey = AccountAutomationSettings.DefaultPetAttackKey;
    private string _petReviveKey = AccountAutomationSettings.DefaultPetReviveKey;
    private readonly NumericUpDown _pathRadius = Number("pathRadius", 1, 500, 1);
    private readonly NumericUpDown _freeLevelsBelow = Number("freeLevelsBelow", 0, FreeHuntSettings.MaximumLevelDifference);
    private readonly NumericUpDown _freeLevelsAbove = Number("freeLevelsAbove", 0, FreeHuntSettings.MaximumLevelDifference);
    private readonly Label _freeStartCaption = Caption("");
    private readonly Button _pickFreeStart = Button(UiText.Get("雷达选起点"), "pickFreeHuntStart");
    private readonly Button _clearFreeStart = Button(UiText.Get("清除起点"), "clearFreeHuntStart");
    private FreeHuntStart? _freeStart;
    private readonly NumericUpDown _lockDistance = Number("targetAcquireDistance", 1, 500, 1);
    private readonly CheckBox _loot = Check(UiText.Get("拾取物品"), "enableLoot");
    private readonly RadioButton _holdRight = new() { Name = "holdRightAlways", Text = UiText.Get("始终按住"), AutoSize = true };
    private readonly RadioButton _holdRightMoving = new() { Name = "holdRightMoving", Text = UiText.Get("仅移动或转向时按住"), AutoSize = true };
    private readonly CheckBox _autoEquip = Check(UiText.Get("自动穿装（猎人）"), "autoEquipEnabled");
    private readonly NumericUpDown _autoEquipLevel = Number("autoEquipLevelLimit", 1, AutoEquipSettings.MaximumLevelLimit);
    private readonly CheckBox _contest = Check(UiText.Get("抢怪"), "contestMonster");
    private readonly CheckBox _counter = Check(UiText.Get("反击敌对种族"), "counterEnemyRace");
    private readonly CheckBox _preferAggressive = Check(UiText.Get("优先攻击主动怪"), "preferAggressiveMonster");
    private readonly CheckBox _idleReturn = Check(UiText.Get("没怪回中心"), "returnHomeWhenIdle");
    private readonly CheckBox _idleSit = Check(UiText.Get("没怪坐地板"), "sitWhenIdle");
    private readonly CheckBox _combatReturn = Check(UiText.Get("战斗结束回原点"), "returnHomeAfterCombat");
    private readonly NumericUpDown _returnDistance = Number("returnHomeDistance", 1, 500, 1);
    private readonly NumericUpDown _stalledSeconds = Number("stalledTargetExclusionSeconds", 1, 300);
    private readonly TrackBar _combatYaw = ChaseSlider("combatYawTolerance", 1, 30, AccountAutomationSettings.DefaultCombatYawTolerance * 2);
    private readonly CheckBox _deathStopEnabled = Check(UiText.Get("启用死亡停挂"), "deathStopEnabled");
    private readonly NumericUpDown _deathStopMinutes = Number("deathStopMinutes", 1, DeathStopSettings.MaxMinutes);
    private readonly NumericUpDown _deathStopCount = Number("deathStopCount", 1, DeathStopSettings.MaxCount);
    private readonly TrackBar _chaseAngle = ChaseSlider("chaseStartAngle", 0, 45, AccountAutomationSettings.DefaultChaseStartAngle);
    private readonly TrackBar _attackDistance = ChaseSlider("attackDistance", 5, 35, 30);
    private readonly TrackBar _attackBuffer = ChaseSlider("attackBuffer", 0, 10, 5);

    private static TrackBar ChaseSlider(string name, int min, int max, int value) => new()
    {
        Name = name, Minimum = min, Maximum = max, Value = value, LargeChange = 1,
        Width = 160, AutoSize = false, Height = 30, TickStyle = TickStyle.None
    };

    private readonly TrackBar _navigationReach = new()
    {
        Name = "navigationReach", Minimum = 17, Maximum = 100, TickFrequency = 10,
        LargeChange = 10, Width = 180, AutoSize = false, Height = 30, TickStyle = TickStyle.None
    };
    private readonly NumericUpDown _reachDistance = Number("pathReachDistance", 0.5m, 50, 1);
    private readonly Button _reviveLink = Button(UiText.Get("复活路径 · 未选"), "openReviveRoute");
    private readonly Button _huntLink = Button(UiText.Get("打怪路径 · 未选"), "openHuntRoute");
    private readonly Button _cleanupLink = Button(UiText.Get("清包路径 · 未选"), "openCleanupRoute");

    private TabPage CreateBasicPage()
    {
        var page = Page(UiText.Get("基本设置"), "basicHuntSettingsPage");

        _schemeName.MaxLength = AccountScheme.MaximumNameLength;
        _schemeName.PlaceholderText = UiText.Get("留空仅保存本账号");
        _savedSchemes.SelectedIndexChanged += (_, _) => UpdateSchemeActions();
        _loadScheme.Click += async (_, _) => await EditSettingsAsync(LoadSchemeAsync);
        _deleteScheme.Click += async (_, _) => await EditSettingsAsync(DeleteSchemeAsync);
        var scheme = CreateSchemeSection();

        _mode.Items.AddRange([UiText.Get("原地打怪"), UiText.Get("路径打怪"), UiText.Get("自由打怪")]);
        var stationaryRadius = SettingsLayout.Field(_stationaryRadius);
        var pathRadius = SettingsLayout.Field(_pathRadius);
        var radius = Row(Caption(UiText.Get("打怪半径")), stationaryRadius, pathRadius, Caption(UiText.Get("米")));
        _lockDistance.Width = _freeLevelsBelow.Width = _freeLevelsAbove.Width = 64;
        var levelRange = Row(Caption(UiText.Get("比角色低几级")), _freeLevelsBelow, Caption(UiText.Get("比角色高几级")), _freeLevelsAbove);
        _freeStartCaption.Name = "freeHuntStartLabel";
        _freeStartCaption.Margin = new Padding(3, 2, 4, 4);
        var start = Row(_pickFreeStart, _clearFreeStart);
        var coordinates = Row(_freeStartCaption);
        _petLevelLimit.Enabled = _petLevelLimitEnabled.Checked;
        _petLevelLimitEnabled.CheckedChanged += (_, _) => _petLevelLimit.Enabled = _petLevelLimitEnabled.Checked;
        var petSummonLabel = ConfigurePetKey(_pickPetSummonKey, UiText.Get("召唤宠物"), () => _petSummonKey, ApplyPetSummonKey);
        var petAttackLabel = ConfigurePetKey(_pickPetAttackKey, UiText.Get("宠物攻击"), () => _petAttackKey, ApplyPetAttackKey);
        var petReviveLabel = ConfigurePetKey(_pickPetReviveKey, UiText.Get("宠物复活"), () => _petReviveKey, ApplyPetReviveKey);
        var hunter = Row(_hunter, petSummonLabel, _pickPetSummonKey, petAttackLabel, _pickPetAttackKey, petReviveLabel, _pickPetReviveKey);
        var modeRow = Row(Caption(UiText.Get("打怪模式")), _mode, Caption(UiText.Get("锁怪距离")), _lockDistance, Caption(UiText.Get("米")));
        var hunt = SectionWithHelp("挂机方式", "huntModeHelp",
            [
                "原地打怪围着中心找怪，中心取同地图复活路线的最后一点。没有这条路线时，从启动位置算。",
                "路径打怪沿录好的路线走，边走边找怪。自由打怪会自己找路。",
                "打怪半径管找怪范围，锁怪距离管靠多近才尝试选中。比如半径 40 米、锁怪距离 15 米，范围内的怪离角色 30 米时，会先靠近再尝试选中。",
                "自由打怪时，角色 30 级，填低 3 级、高 2 级，平时会找 27 到 32 级的怪。没选起点时，就从当前位置开始找怪。"
            ], Row(_autoHunt, _petLevelLimitEnabled, _petLevelLimit, Caption(UiText.Get("级时跳过宠物治疗、复活和召唤"))), modeRow, radius, levelRange, start, coordinates, hunter);

        var stationary = Row(_idleReturn, _idleSit);
        var returnAfterCombat = Row(_combatReturn, Caption(UiText.Get("超过")), _returnDistance, Caption(UiText.Get("米")));
        var stalled = Row(Caption(UiText.Get("卡怪排除时长")), _stalledSeconds, Caption(UiText.Get("秒")));
        var reach = Row(Caption(UiText.Get("到点判定距离")), _reachDistance, Caption(UiText.Get("米")));
        var en = UiText.Language == UiText.English;
        _navigationReach.AccessibleName = en ? "Navigation tolerance" : "寻路精度";
        var distance = Caption("");
        void ShowReach() => distance.Text = $"{_navigationReach.Value / 20m:0.00} {(en ? "yd" : "码")}";
        ShowReach();
        _navigationReach.ValueChanged += (_, _) => { ShowReach(); MarkDirty(); };
        var precision = Row(Caption(_navigationReach.AccessibleName), _navigationReach, distance);
        var equipmentLevel = Caption(UiText.Get("低于等级"));
        _autoEquip.CheckedChanged += (_, _) => equipmentLevel.Enabled = _autoEquipLevel.Enabled = _autoEquip.Checked;
        equipmentLevel.Enabled = _autoEquipLevel.Enabled = _autoEquip.Checked;
        Control ChaseRow(TrackBar slider, string title, string unit)
        {
            slider.AccessibleName = title;
            var value = Caption("");
            void RefreshValue()
            {
                value.Text = slider == _combatYaw ? $"{slider.Value / 2m:0.#}°" : $"{slider.Value}{unit}";
                if (slider == _attackBuffer)
                    value.Text += en ? $" (to {_attackDistance.Value + slider.Value} yd)" :
                        $"（续打至 {_attackDistance.Value + slider.Value} 码）";
            }
            RefreshValue();
            slider.ValueChanged += (_, _) => { RefreshValue(); MarkDirty(); };
            if (slider == _attackBuffer) _attackDistance.ValueChanged += (_, _) => RefreshValue();
            return Row(Caption(title), slider, value);
        }
        var combat = SectionWithHelp("战斗行为", "huntCombatHelp",
            [
                "战斗朝向容差设为 5° 时，朝向误差不超过 5° 就停止修正。吸附角度设为 15° 时，远处追怪可提前按 W，近处已在射程内则只转向。",
                "直线追怪时，转向误差进入吸附角度就按 W，边走边修正。设为 0° 时按原精度起步。",
                "攻击距离 30 码、缓冲 5 码时，首次到 30 码就尝试发技能，原目标退到 35 码仍可续打。超过 35 码需重新接近到 30 码。技能本身的射程仍然有效。",
                "主动怪是靠近后可能先打你的怪。自由打怪时，勾选优先攻击，同一优先级里会先考虑它们。",
                "卡怪排除时长填 30 秒，卡住的怪被跳过后，要等 30 秒才会再考虑它。",
                "原地打怪时，找不到怪可以回原点。也可以设置打完后离原点太远就往回走。",
                "路径打怪的到点距离填 2 米，走到离路线点约 2 米就可以接着走下一点。"
            ], Row(_loot, _preferAggressive, _counter),
            Row(Caption(UiText.Get("鼠标右键")), _holdRight, _holdRightMoving),
            Row(_autoEquip, equipmentLevel, _autoEquipLevel),
            Row(_contest), stationary, returnAfterCombat, stalled, reach, precision,
            ChaseRow(_chaseAngle, en ? "Chase start angle" : "转向吸附角度", "°"),
            ChaseRow(_combatYaw, en ? "Combat tolerance" : "战斗朝向容差", "°"),
            ChaseRow(_attackDistance, en ? "Attack distance" : "攻击距离", en ? " yd" : " 码"),
            ChaseRow(_attackBuffer, en ? "Attack buffer" : "攻击缓冲", en ? " yd" : " 码"));
        _holdRight.CheckedChanged += (_, _) => MarkDirty();
        _combatReturn.CheckedChanged += (_, _) => _returnDistance.Enabled = _combatReturn.Checked;
        _returnDistance.Enabled = false;
        _mode.SelectedIndexChanged += (_, _) =>
        {
            var path = _mode.SelectedIndex == (int)HuntMode.Path;
            var free = _mode.SelectedIndex == (int)HuntMode.Free;
            radius.Visible = !free;
            stationaryRadius.Visible = stationary.Visible = returnAfterCombat.Visible = !path && !free;
            stalled.Visible = !path;
            pathRadius.Visible = reach.Visible = path;
            levelRange.Visible = free;
            start.Visible = free;
            coordinates.Visible = free;
        };
        AttachFreeHuntPointCard(hunt, modeRow, hunter, levelRange, start, coordinates);
        _mode.SelectedIndex = (int)HuntMode.Stationary;
        _clearFreeStart.Click += (_, _) => { ApplyFreeHuntStart(null); MarkDirty(); };

        _reviveLink.Click += (_, _) => OpenRoute("reviveRoutePage");
        _huntLink.Click += (_, _) => OpenRoute("huntRoutePage");
        _cleanupLink.Click += (_, _) => OpenRoute("cleanupRoutePage");
        var routeLinks = new TableLayoutPanel { ColumnCount = 2, RowCount = 2, Height = 76, Margin = Padding.Empty };
        routeLinks.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        routeLinks.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        routeLinks.RowStyles.Add(new RowStyle(SizeType.Percent, 50));
        routeLinks.RowStyles.Add(new RowStyle(SizeType.Percent, 50));
        foreach (var link in new[] { _reviveLink, _huntLink, _cleanupLink })
        {
            link.AutoSize = false;
            link.Dock = DockStyle.Fill;
        }
        routeLinks.Controls.Add(_reviveLink, 0, 0);
        routeLinks.SetColumnSpan(_reviveLink, 2);
        routeLinks.Controls.Add(_huntLink, 0, 1);
        routeLinks.Controls.Add(_cleanupLink, 1, 1);
        var snap = CreateMonsterSnapCard();
        var routes = SettingsLayout.Section(UiText.Get("当前路线"), routeLinks);
        routes.Visible = (_cloudDraft?.Automation ?? _account.Automation)?.Mode != HuntMode.Free;
        _mode.SelectedIndexChanged += (_, _) => routes.Visible = _mode.SelectedIndex != (int)HuntMode.Free;

        if (_cloudDraft is null)
        {
            _loginCharacter.Text = _account.CharacterName;
            _loginCharacter.MaxLength = 64;
            TrackChanges(_loginCharacter);
            var login = SettingsLayout.Section(UiText.Get("游戏登录"), Row(Caption(UiText.Get("角色名")), _loginCharacter));
            var timing = CreateAccountScheduleSection();
            _localSections = [hunt, combat, routes, snap];
            var columns = new TableLayoutPanel
            {
                ColumnCount = 2, RowCount = 1, Dock = DockStyle.Fill, AutoScroll = true,
                Padding = new Padding(12, 8, 12, 8)
            };
            columns.SuspendLayout();
            columns.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 54));
            columns.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 46));
            columns.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            columns.Controls.Add(SettingsLayout.Column(new Padding(0, 0, 7, 0), login, hunt, combat), 0, 0);
            columns.Controls.Add(SettingsLayout.Column(new Padding(7, 0, 0, 0), routes, snap, scheme, timing), 1, 0);
            page.Controls.Add(columns);
            columns.ResumeLayout(false);
        }
        else
        {
            var body = new Panel { Dock = DockStyle.Fill, AutoScroll = true, Padding = new Padding(12, 8, 12, 8) };
            body.Controls.Add(SettingsLayout.Column(Padding.Empty, hunt, combat, snap, routes, scheme));
            page.Controls.Add(body);
        }

        _deathStopEnabled.CheckedChanged += (_, _) =>
            _deathStopMinutes.Enabled = _deathStopCount.Enabled = _deathStopEnabled.Checked;
        TrackChanges(_deathStopEnabled, _deathStopMinutes, _deathStopCount);
        TrackChanges(_autoHunt, _petLevelLimitEnabled, _petLevelLimit, _hunter, _pickPetSummonKey, _pickPetAttackKey, _pickPetReviveKey, _mode, _stationaryRadius, _pathRadius, _lockDistance,
            _loot, _contest, _counter, _preferAggressive,
            _idleReturn, _idleSit, _combatReturn, _returnDistance, _stalledSeconds, _reachDistance, _schemeName,
            _freeLevelsBelow, _freeLevelsAbove);
        return page;
    }

    private void ApplyFreeHuntStart(FreeHuntStart? start, string? presetName = null)
    {
        _freeStart = start;
        _freeStartPresetName = start is null ? null : presetName;
        _clearFreeStart.Enabled = start is not null;
        _freeStartCaption.Text = start is null ? UiText.Get("使用启动时位置") :
            UiText.Format("地图 {0} · X {1:F1} · Y {2:F1} · Z {3:F1}", start.MapId, start.Point.X, start.Point.Y, start.Point.Z);
        _updateFreeHuntPointActions?.Invoke();
    }

    private void UpdatePathTabVisibility()
    {
        var visible = _tabs.TabPages.Contains(_pathPage);
        if (_mode.SelectedIndex == (int)HuntMode.Free)
        {
            if (visible) _tabs.TabPages.Remove(_pathPage);
        }
        else if (!visible) _tabs.TabPages.Add(_pathPage);
    }

    private void OpenRoute(string tabName)
    {
        if (!_tabs.TabPages.Contains(_pathPage)) return;
        _tabs.SelectedTab = _pathPage;
        _pathTabs.SelectTab(tabName);
    }

    private void UpdateRouteLinks()
    {
        _reviveLink.Text = RouteCaption(UiText.Get("复活路径"), CurrentReviveRoute);
        _huntLink.Text = RouteCaption(UiText.Get("打怪路径"), CurrentHuntRoute);
        _cleanupLink.Text = RouteCaption(UiText.Get("清包路径"), CurrentCleanupRoute);

        static string RouteCaption(string label, HuntRouteSettings route)
        {
            if (route.Points.Count == 0 && route.Name.Length == 0) return UiText.Format("{0} · 未选", label);
            return UiText.Format("{0} · {1}（{2} 点）", label, (route.Name.Length == 0 ? UiText.Get("未命名") : route.Name), route.Points.Count);
        }
    }

    private void UpdateSchemeActions()
    {
        _loadScheme.Enabled = _deleteScheme.Enabled = _savedSchemes.SelectedIndex >= 0;
        _uploadCloud.Enabled = _cloud?.IsConfigured == true && _savedSchemes.SelectedIndex >= 0;
    }

    private void ApplyHuntSettings(AccountAutomationSettings settings)
    {
        _autoHunt.Checked = settings.AutoHuntEnabled;
        _petLevelLimitEnabled.Checked = settings.PetLevelLimitEnabled;
        _petLevelLimit.Value = settings.PetLevelLimit;
        _hunter.Checked = settings.HunterEnabled;
        ApplyPetSummonKey(settings.PetSummonKey);
        ApplyPetAttackKey(settings.PetAttackKey);
        ApplyPetReviveKey(settings.PetReviveKey);
        _mode.SelectedIndex = (int)settings.Mode;
        _stationaryRadius.Value = settings.StationaryRadius;
        _pathRadius.Value = settings.PathRadius;
        _lockDistance.Value = settings.TargetAcquireDistance;
        _loot.Checked = settings.EnableLoot;
        ApplyMonsterSnap(settings.MonsterSnap ?? new());
        _holdRight.Checked = settings.KeepRightMouseDown;
        _holdRightMoving.Checked = !settings.KeepRightMouseDown;
        _autoEquip.Checked = settings.AutoEquip.Enabled;
        _autoEquipLevel.Value = settings.AutoEquip.LevelLimit;
        _contest.Checked = settings.ContestMonster;
        _counter.Checked = settings.CounterEnemyRace;
        _preferAggressive.Checked = settings.PreferAggressiveMonster;
        _freeLevelsBelow.Value = settings.FreeHunt.LevelsBelow;
        _freeLevelsAbove.Value = settings.FreeHunt.LevelsAbove;
        ApplyFreeHuntStart(settings.FreeHunt.Start, settings.FreeHunt.StartPresetName);
        _idleReturn.Checked = settings.ReturnHomeWhenIdle;
        _idleSit.Checked = settings.SitWhenIdle;
        _combatReturn.Checked = settings.ReturnHomeAfterCombat;
        _returnDistance.Value = settings.ReturnHomeDistance;
        _stalledSeconds.Value = settings.StalledTargetExclusionSeconds;
        _combatYaw.Value = (int)Math.Round(Math.Clamp(settings.CombatYawTolerance, .5m, 15m) * 2);
        _deathStopEnabled.Checked = settings.DeathStop.Enabled;
        _deathStopMinutes.Enabled = _deathStopCount.Enabled = settings.DeathStop.Enabled;
        _deathStopMinutes.Value = settings.DeathStop.Minutes;
        _deathStopCount.Value = settings.DeathStop.Count;
        _chaseAngle.Value = Math.Clamp(settings.ChaseStartAngle, 0, 45);
        _attackDistance.Value = Math.Clamp(settings.AttackDistance, 5, 35);
        _attackBuffer.Value = Math.Clamp(settings.AttackBuffer, 0, 10);
        _navigationReach.Value = (int)Math.Round(Math.Clamp(settings.NavigationReach, .85m, 5m) * 20);
        _reachDistance.Value = settings.PathReachDistance;
    }

    private void ApplyPetSummonKey(string key)
    {
        _petSummonKey = key;
        _pickPetSummonKey.Text = KeyboardPickerDialog.DisplayKey(key);
    }

    private void ApplyPetAttackKey(string key)
    {
        _petAttackKey = key;
        _pickPetAttackKey.Text = KeyboardPickerDialog.DisplayKey(key);
    }

    private void ApplyPetReviveKey(string key)
    {
        _petReviveKey = key;
        _pickPetReviveKey.Text = KeyboardPickerDialog.DisplayKey(key);
    }

    private Label ConfigurePetKey(Button button, string title, Func<string> currentKey, Action<string> applyKey)
    {
        var label = Caption(title);
        label.Name = button.Name + "Label";
        button.AccessibleName = title;
        button.Width = 64;
        label.Visible = button.Visible = _hunter.Checked;
        _hunter.CheckedChanged += (_, _) => label.Visible = button.Visible = _hunter.Checked;
        button.Click += (_, _) =>
        {
            using var picker = new KeyboardPickerDialog(currentKey(), title);
            if (picker.ShowDialog(this) == DialogResult.OK && picker.SelectedKey is { } key) applyKey(key);
        };
        return label;
    }

    private AccountAutomationSettings ReadHuntSettings() => new()
    {
        AutoHuntEnabled = _autoHunt.Checked,
        PetLevelLimitEnabled = _petLevelLimitEnabled.Checked,
        PetLevelLimit = (int)_petLevelLimit.Value,
        HunterEnabled = _hunter.Checked,
        PetSummonKey = _petSummonKey,
        PetAttackKey = _petAttackKey,
        PetReviveKey = _petReviveKey,
        Mode = (HuntMode)_mode.SelectedIndex,
        StationaryRadius = _stationaryRadius.Value,
        PathRadius = _pathRadius.Value,
        TargetAcquireDistance = _lockDistance.Value,
        EnableLoot = _loot.Checked,
        MonsterSnap = ReadMonsterSnap(),
        KeepRightMouseDown = _holdRight.Checked,
        AutoEquip = new() { Enabled = _autoEquip.Checked, LevelLimit = (int)_autoEquipLevel.Value },
        ContestMonster = _contest.Checked,
        CounterEnemyRace = _counter.Checked,
        PreferAggressiveMonster = _preferAggressive.Checked,
        FreeHunt = new()
        {
            LevelsBelow = (int)_freeLevelsBelow.Value,
            LevelsAbove = (int)_freeLevelsAbove.Value,
            Start = _freeStart,
            StartPresetName = _freeStartPresetName
        },
        ReturnHomeWhenIdle = _idleReturn.Checked,
        SitWhenIdle = _idleSit.Checked,
        ReturnHomeAfterCombat = _combatReturn.Checked,
        ReturnHomeDistance = _returnDistance.Value,
        StalledTargetExclusionSeconds = (int)_stalledSeconds.Value,
        CombatYawTolerance = _combatYaw.Value / 2m,
        DeathStop = new()
        {
            Enabled = _deathStopEnabled.Checked,
            Minutes = (int)_deathStopMinutes.Value,
            Count = (int)_deathStopCount.Value
        },
        ChaseStartAngle = _chaseAngle.Value,
        AttackDistance = _attackDistance.Value,
        AttackBuffer = _attackBuffer.Value,
        NavigationReach = _navigationReach.Value / 20m,
        PathReachDistance = _reachDistance.Value
    };
}
