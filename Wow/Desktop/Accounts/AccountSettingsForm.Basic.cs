using Wow.Core.Accounts;
using Wow.Core.Skills;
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
    private bool _legacyHunterEnabled;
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
    private readonly RadioButton _holdMiddle = new() { Name = "holdMiddle", Text = UiText.Get("按住中键前进"), AutoSize = true };
    private readonly RadioButton _holdRightCombat = new() { Name = "holdRightCombat", Text = UiText.Get("战斗时按需按住"), AutoSize = true };
    private readonly CheckBox _autoEquip = Check(UiText.Get("自动穿装（猎人）"), "autoEquipEnabled");
    private readonly NumericUpDown _autoEquipLevel = Number("autoEquipLevelLimit", 1, AutoEquipSettings.MaximumLevelLimit);
    private readonly ComboBox _playerStrategy = new()
    {
        Name = "playerStrategy", DropDownStyle = ComboBoxStyle.DropDownList, Width = 190, BackColor = SettingsPalette.Input
    };
    private readonly Label _playerHint = Caption("");
    private readonly NumericUpDown _playerRadius = Number("playerRadius", 1, 500);
    private readonly NumericUpDown _reentry = Number("reentrySeconds", 1, 3600);
    private readonly CheckBox _contest = Check(UiText.Get("抢怪"), "contestMonster");
    private readonly CheckBox _counter = Check(UiText.Get("反击敌对种族"), "counterEnemyRace");
    private readonly RadioButton _classicTargeting = new() { Name = "classicTargeting", Text = UiText.Get("常规选怪"), AutoSize = true };
    private readonly RadioButton _smartTargeting = new() { Name = "smartTargeting", Text = UiText.Get("智能选怪"), AutoSize = true };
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
    private readonly TrackBar _meleeReach = ChaseSlider("meleeReach", 15, 50, 35);
    private readonly TrackBar _attackDistance = ChaseSlider("attackDistance", 5, 35, 30);
    private readonly TrackBar _attackBuffer = ChaseSlider("attackBuffer", 0, 10, 5);

    private static TrackBar ChaseSlider(string name, int min, int max, int value) => new()
    {
        Name = name, Minimum = min, Maximum = max, Value = value, LargeChange = 1,
        Width = 160, AutoSize = false, Height = 30, TickStyle = TickStyle.None
    };

    private readonly RadioButton _preciseNavigation = new() { Name = "preciseNavigation", Text = UiText.Get("精准移动"), AutoSize = true };
    private readonly RadioButton _smoothNavigation = new() { Name = "smoothNavigation", Text = UiText.Get("流畅移动"), AutoSize = true };
    private readonly TrackBar _navigationReach = new()
    {
        Name = "navigationReach", Minimum = 17, Maximum = 100, TickFrequency = 10,
        LargeChange = 10, Width = 180, AutoSize = false, Height = 30, TickStyle = TickStyle.None
    };
    private readonly NumericUpDown _reachDistance = Number("pathReachDistance", 0.5m, 50, 1);
    private TabPage CreateBasicPage()
    {
        var page = Page(UiText.Get("基本设置"), "basicHuntSettingsPage");

        _schemeName.MaxLength = AccountScheme.MaximumNameLength;
        _schemeName.PlaceholderText = UiText.Get("留空仅保存本账号");
        _savedSchemes.SelectedIndexChanged += (_, _) => UpdateSchemeActions();
        _loadScheme.Click += async (_, _) => await EditSettingsAsync(LoadSchemeAsync);
        _deleteScheme.Click += async (_, _) => await EditSettingsAsync(DeleteSchemeAsync);
        var scheme = CreateSchemeSection();

        _mode.Items.AddRange([UiText.Get("原地打怪"), UiText.Get("多点打怪"), UiText.Get("自由打怪")]);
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
        var professionHint = Caption(UiText.Get("职业自动识别，猎人自动启用宝宝和远近战技能。"));
        professionHint.Name = "automaticClassHint";
        var profession = Row(professionHint);
        var modeRow = Row(Caption(UiText.Get("打怪模式")), _mode, Caption(UiText.Get("锁怪距离")), _lockDistance, Caption(UiText.Get("米")));
        var targeting = Row(_classicTargeting, _smartTargeting);
        _smartTargeting.CheckedChanged += (_, _) => MarkDirty();
        var hunt = SectionWithHelp("挂机方式", "huntModeHelp",
            [
                "原地打怪只找指定半径内的怪。未选坐标点时，以启动位置为中心。",
                "多点打怪按顺序循环。当前点没怪时自动寻路去下一点，途中只自卫。",
                "打怪半径管找怪范围，锁怪距离管靠多近才尝试选中。比如半径 40 米、锁怪距离 15 米，范围内的怪离角色 30 米时，会先靠近再尝试选中。",
                "原地、多点和自由打怪共用选怪方式。智能选怪遵守当前打怪范围。同等优先级下，比较走到射程内且视线畅通还要走多远。能直接攻击时优先最近的怪。追击时可换到能立即攻击或少走至少 2 码的怪，1 秒内切回原目标需少走至少 4 码。",
                "自由打怪时，角色 30 级，填低 3 级、高 2 级，平时会找 27 到 32 级的怪。没选起点时，就从当前位置开始找怪。"
            ], Row(_autoHunt, _petLevelLimitEnabled, _petLevelLimit, Caption(UiText.Get("级时跳过宠物治疗、复活和召唤"))), modeRow, targeting, radius, _areaRows, levelRange, start, coordinates, profession);

        var stationary = Row(_idleReturn, _idleSit);
        var returnAfterCombat = Row(_combatReturn, Caption(UiText.Get("超过")), _returnDistance, Caption(UiText.Get("米")));
        var stalled = Row(Caption(UiText.Get("卡怪排除时长")), _stalledSeconds, Caption(UiText.Get("秒")));
        var en = UiText.Language == UiText.English;
        var movement = Row(Caption(UiText.Get("寻路方式")), _preciseNavigation, _smoothNavigation);
        _smoothNavigation.CheckedChanged += (_, _) => MarkDirty();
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
                value.Text = slider == _combatYaw ? $"{slider.Value / 2m:0.#}°" :
                    slider == _meleeReach ? $"{slider.Value / 10m:0.0}{unit}" : $"{slider.Value}{unit}";
                if (slider == _attackBuffer)
                    value.Text += en ? $" (to {_attackDistance.Value + slider.Value} yd)" :
                        $"（续打至 {_attackDistance.Value + slider.Value} 码）";
            }
            RefreshValue();
            slider.ValueChanged += (_, _) => { RefreshValue(); MarkDirty(); };
            if (slider == _attackBuffer) _attackDistance.ValueChanged += (_, _) => RefreshValue();
            return Row(Caption(title), slider, value);
        }
        var rightButtonRow = Row(Caption(UiText.Get("移动按键")), _holdRight, _holdRightMoving, _holdRightCombat, _holdMiddle);
        var combat = SectionWithHelp("战斗行为", "huntCombatHelp",
            [
                "精准移动按原路线逐点转向。流畅移动在空旷处尽量边走边转，窄路、门口和终点仍按原精度通过或停下。",
                "战斗朝向容差设为 5° 时，朝向误差不超过 5° 就停止修正。吸附角度设为 15° 时，远处追怪可提前起步，近处已在射程内则只转向。",
                "直线追怪时，转向误差进入吸附角度就起步，边走边修正。设为 0° 时按原精度起步。",
                "攻击距离 30 码、缓冲 5 码时，首次到 30 码就尝试发技能，原目标退到 35 码仍可续打。超过 35 码需重新接近到 30 码。技能本身的射程仍然有效。",
                "主动怪是靠近后可能先打你的怪。自由打怪时，勾选优先攻击，同一优先级里会先考虑它们。",
                "卡怪排除时长填 30 秒，卡住的怪被跳过后，要等 30 秒才会再考虑它。",
                "前三项使用右键和 W。选择中键后，按住中键前进，移动鼠标转向，松开即停。原地转向仍用右键。请先在游戏内绑定中键。",
                "选择战斗时按需按住后，平时保持右键，人物进战后只在移动或转向时按住。站着连续放技能时鼠标可自由使用。",
                "原地打怪时，找不到怪可以回原点。也可以设置打完后离原点太远就往回走。",
                "打怪半径只限制主动攻击，受到攻击时仍会自卫。"
            ], Row(_loot, _preferAggressive, _counter),
            rightButtonRow,
            Row(_autoEquip, equipmentLevel, _autoEquipLevel),
            Row(_contest), stationary, returnAfterCombat, stalled, movement, precision,
            ChaseRow(_chaseAngle, en ? "Chase start angle" : "转向吸附角度", "°"),
            ChaseRow(_combatYaw, en ? "Combat tolerance" : "战斗朝向容差", "°"),
            ChaseRow(_meleeReach, en ? "Melee distance" : "近战距离", en ? " yd" : " 码"),
            ChaseRow(_attackDistance, en ? "Attack distance" : "攻击距离", en ? " yd" : " 码"),
            ChaseRow(_attackBuffer, en ? "Attack buffer" : "攻击缓冲", en ? " yd" : " 码"));
        rightButtonRow.WrapContents = true;
        _holdMiddle.CheckedChanged += (_, _) => MarkDirty();
        _holdRight.CheckedChanged += (_, _) => MarkDirty();
        _holdRightCombat.CheckedChanged += (_, _) => MarkDirty();
        _combatReturn.CheckedChanged += (_, _) => _returnDistance.Enabled = _combatReturn.Checked;
        _returnDistance.Enabled = false;
        _mode.SelectedIndexChanged += (_, _) =>
        {
            var path = _mode.SelectedIndex == (int)HuntMode.Path;
            var free = _mode.SelectedIndex == (int)HuntMode.Free;
            _refreshRadius = () => radius.Visible = !free && (!path || _areas.Count == 0);
            ShowAreas();
            stationaryRadius.Visible = stationary.Visible = returnAfterCombat.Visible = !path && !free;
            stalled.Visible = true;
            pathRadius.Visible = path;
            levelRange.Visible = true;
            start.Visible = free;
            coordinates.Visible = free;
        };
        AttachFreeHuntPointCard(hunt, modeRow, profession, levelRange, start, coordinates);
        _clearFreeStart.Click += (_, _) => { ApplyFreeHuntStart(null); MarkDirty(); };

        var snap = CreateMonsterSnapCard();
        if (_cloudDraft is null)
        {
            _loginCharacter.Text = _account.CharacterName;
            _loginCharacter.MaxLength = 64;
            TrackChanges(_loginCharacter);
            var login = SettingsLayout.Section(UiText.Get("游戏登录"), Row(Caption(UiText.Get("角色名")), _loginCharacter));
            var timing = CreateAccountScheduleSection();
            _localSections = [hunt, combat, snap];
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
            columns.Controls.Add(SettingsLayout.Column(new Padding(7, 0, 0, 0), snap, scheme, timing), 1, 0);
            page.Controls.Add(columns);
            columns.ResumeLayout(false);
        }
        else
        {
            var body = new Panel { Dock = DockStyle.Fill, AutoScroll = true, Padding = new Padding(12, 8, 12, 8) };
            body.Controls.Add(SettingsLayout.Column(Padding.Empty, hunt, combat, snap, scheme));
            page.Controls.Add(body);
        }

        _deathStopEnabled.CheckedChanged += (_, _) =>
            _deathStopMinutes.Enabled = _deathStopCount.Enabled = _deathStopEnabled.Checked;
        _playerStrategy.Items.AddRange(en
            ? ["Off", "Avoid competition", "Log out", "Rogue stealth"]
            : ["关闭", "避免抢怪", "小退", "盗贼隐身"]);
        _playerStrategy.SelectedIndexChanged += (_, _) =>
        {
            var strategy = (NearbyPlayerStrategy)_playerStrategy.SelectedIndex;
            _reentry.Enabled = strategy == NearbyPlayerStrategy.Logout;
            _playerHint.Text = strategy switch
            {
                NearbyPlayerStrategy.AvoidCompetition => en ? "Skip monsters within this radius of other players. Self-defense stays active."
                    : "跳过其他玩家周围该半径内的怪物，保留自卫。高差上限沿用躲怪设置。",
                NearbyPlayerStrategy.Logout => en ? "Log out when a player is within range. The delay starts at character selection."
                    : "自身范围内有玩家就小退。到达选角页后开始计时，重新进游戏后仍有玩家会再次小退。",
                NearbyPlayerStrategy.RogueStealth => en ? "Press the startup Stealth key on entry and exit. Keep patrolling without pulling while players are near."
                    : "有人进入时按启动时读取的潜行键，继续巡路且不主动开怪。全部离开后按同一个键现身，恢复选怪。",
                _ => en ? "Nearby players of either faction are ignored." : "关闭后不处理周边玩家。开启后包含敌对阵营。"
            };
        };
        TrackChanges(_playerStrategy, _playerRadius, _reentry);
        TrackChanges(_deathStopEnabled, _deathStopMinutes, _deathStopCount);
        TrackChanges(_autoHunt, _petLevelLimitEnabled, _petLevelLimit, _mode, _stationaryRadius, _pathRadius, _lockDistance,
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
        _legacyHunterEnabled = settings.HunterEnabled;
        LoadAreas(settings);
        _stationaryRadius.Value = settings.StationaryRadius;
        _pathRadius.Value = settings.PathRadius;
        _lockDistance.Value = settings.TargetAcquireDistance;
        _loot.Checked = settings.EnableLoot;
        ApplyMonsterSnap(settings.MonsterSnap ?? new());
        _holdRight.Checked = settings.KeepRightMouseDown && !settings.ReleaseRightInCombat;
        _holdRightCombat.Checked = settings.KeepRightMouseDown && settings.ReleaseRightInCombat;
        _holdRightMoving.Checked = !settings.KeepRightMouseDown && !settings.UseMiddleMouse;
        _holdMiddle.Checked = settings.UseMiddleMouse;
        _autoEquip.Checked = settings.AutoEquip.Enabled;
        _autoEquipLevel.Value = settings.AutoEquip.LevelLimit;
        _playerStrategy.SelectedIndex = (int)settings.PlayerStrategy;
        _playerRadius.Value = settings.PlayerRadius;
        _reentry.Value = settings.ReentrySeconds;
        _contest.Checked = settings.ContestMonster;
        _counter.Checked = settings.CounterEnemyRace;
        _classicTargeting.Checked = !settings.SmartTargeting;
        _smartTargeting.Checked = settings.SmartTargeting;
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
        _meleeReach.Value = (int)Math.Round(HunterCombatDistance.NormalizeReach(settings.MeleeReach) * 10);
        _attackDistance.Value = Math.Clamp(settings.AttackDistance, 5, 35);
        _attackBuffer.Value = Math.Clamp(settings.AttackBuffer, 0, 10);
        _preciseNavigation.Checked = !settings.SmoothNavigation;
        _smoothNavigation.Checked = settings.SmoothNavigation;
        _navigationReach.Value = (int)Math.Round(Math.Clamp(settings.NavigationReach, .85m, 5m) * 20);
        _reachDistance.Value = settings.PathReachDistance;
    }

    private AccountAutomationSettings ReadHuntSettings() => new()
    {
        AutoHuntEnabled = _autoHunt.Checked,
        PetLevelLimitEnabled = _petLevelLimitEnabled.Checked,
        PetLevelLimit = (int)_petLevelLimit.Value,
        HunterEnabled = _legacyHunterEnabled,
        Mode = (HuntMode)_mode.SelectedIndex,
        StationaryCenter = _single.Center,
        HuntAreas = ReadAreas(),
        StationaryRadius = _stationaryRadius.Value,
        PathRadius = _pathRadius.Value,
        TargetAcquireDistance = _lockDistance.Value,
        EnableLoot = _loot.Checked,
        MonsterSnap = ReadMonsterSnap(),
        UseMiddleMouse = _holdMiddle.Checked,
        KeepRightMouseDown = _holdRight.Checked || _holdRightCombat.Checked,
        ReleaseRightInCombat = _holdRightCombat.Checked,
        AutoEquip = new() { Enabled = _autoEquip.Checked, LevelLimit = (int)_autoEquipLevel.Value },
        PlayerStrategy = (NearbyPlayerStrategy)_playerStrategy.SelectedIndex,
        PlayerRadius = (int)_playerRadius.Value,
        ReentrySeconds = (int)_reentry.Value,
        ContestMonster = _contest.Checked,
        CounterEnemyRace = _counter.Checked,
        SmartTargeting = _smartTargeting.Checked,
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
        MeleeReach = _meleeReach.Value / 10d,
        AttackDistance = _attackDistance.Value,
        AttackBuffer = _attackBuffer.Value,
        SmoothNavigation = _smoothNavigation.Checked,
        NavigationReach = _navigationReach.Value / 20m,
        PathReachDistance = _reachDistance.Value
    };
}
