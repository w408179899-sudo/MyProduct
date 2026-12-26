using System.Text.Json;
using Wow.Core.Hunting;
using Wow.Core.Localization;
using Wow.Desktop.Shared;
using Wow.Infrastructure.Paths;

namespace Wow.Desktop.Accounts;

internal sealed class CombatLearningForm : Form
{
    private readonly Guid _account;
    private readonly CombatLearningStore _store;
    private readonly Func<byte?, string> _className;
    private readonly Func<bool> _stopped;
    private readonly Func<Func<bool>, Task<bool>> _edit;
    private readonly ComboBox _profiles = new()
    {
        Name = "combatProfiles", DropDownStyle = ComboBoxStyle.DropDownList,
        Anchor = AnchorStyles.Left | AnchorStyles.Right, AccessibleName = T("学习档案", "Learning profile")
    };
    private readonly ComboBox _recent = new()
    {
        Name = "combatRecent", DropDownStyle = ComboBoxStyle.DropDownList,
        Anchor = AnchorStyles.Left | AnchorStyles.Right, AccessibleName = T("最近 12 场战斗", "Last 12 battles")
    };
    private readonly ComboBox _steps = new()
    {
        Name = "combatSequenceSteps", DropDownStyle = ComboBoxStyle.DropDownList,
        Anchor = AnchorStyles.Left | AnchorStyles.Right, AccessibleName = T("技能组合步骤", "Skill sequence step")
    };
    private readonly Label _summary = Line("combatSequenceSummary");
    private readonly Label _sequence = Line("combatSequence");
    private readonly Button _refresh = DesktopTheme.Button(T("刷新", "Refresh"), "combatRefresh");
    private readonly Button _freeze = DesktopTheme.Button(T("冻结学习", "Freeze"), "combatFreeze");
    private readonly Button _rollback = DesktopTheme.Button(T("回退策略", "Roll back"), "combatRollback");
    private readonly Button _reset = DesktopTheme.Button(T("重置此档案", "Reset profile"), "combatReset");
    private readonly Button _export = DesktopTheme.Button(T("导出诊断", "Export report"), "combatExport", primary: true);
    private readonly Button _training = DesktopTheme.Button(T("导出训练数据", "Export training data"), "combatTrainingExport");
    private readonly Button _hunt = DesktopTheme.Button(T("挂机数据", "Hunt data"), "huntTrainingExport");
    private readonly Label _heading = Line("combatHeading");
    private readonly Label _model = Line("combatModel");
    private readonly Label _latest = Line("combatLatest");
    private readonly Label _notice = Line("combatNotice");
    private readonly Label[] _metrics =
    [
        Line("combatRecorded"), Line("combatTrained"), Line("combatProposed"),
        Line("combatChanged"), Line("combatConfirmed"), Line("combatComparison")
    ];
    private readonly System.Windows.Forms.Timer _poll = new() { Interval = 1000 };
    private IReadOnlyList<CombatProfileStatus> _rows = [];
    private IReadOnlyList<CombatProfileBattle> _battles = [];
    private CombatSequenceTrace[] _traces = [];
    private bool _busy, _canRollback, _wasStopped;
    private int _ticks;
    private CombatProfileStatus? Selected => _profiles.SelectedIndex is var index && index >= 0 && index < _rows.Count
        ? _rows[index] : null;

    private static string T(string zh, string en) => UiText.Language == UiText.English ? en : zh;
    private static Label Line(string name) => new()
    {
        Name = name, AutoEllipsis = true, Dock = DockStyle.Fill, Margin = new Padding(4, 0, 4, 0),
        TextAlign = ContentAlignment.MiddleLeft, ForeColor = SettingsPalette.Text, UseMnemonic = false
    };

    internal CombatLearningForm(Guid account, string accountName, CombatLearningStore store,
        Func<byte?, string> className, Func<bool> stopped, Func<Func<bool>, Task<bool>> edit)
    {
        _account = account;
        _store = store;
        _className = className;
        _stopped = stopped;
        _edit = edit;
        Name = "combatLearning";
        Text = T("战斗学习", "Combat AI") + " · " + accountName;
        StartPosition = FormStartPosition.CenterParent;
        AutoScaleMode = AutoScaleMode.Dpi;
        Font = new Font("Microsoft YaHei UI", 10);
        ClientSize = new Size(932, 634);
        MinimumSize = new Size(882, 668);
        BuildLayout();
        DesktopTheme.Apply(this);
        _profiles.SelectedIndexChanged += async (_, _) => { if (!_busy) await ReloadAsync(refreshProfiles: false); };
        _recent.SelectedIndexChanged += (_, _) => { if (!_busy) ShowBattle(); };
        _steps.SelectedIndexChanged += (_, _) => ShowSequence();
        _refresh.Click += async (_, _) => await ReloadAsync();
        _freeze.Click += async (_, _) => await ChangeAsync("freeze");
        _rollback.Click += async (_, _) => await ChangeAsync("rollback");
        _reset.Click += async (_, _) => await ChangeAsync("reset");
        _export.Click += async (_, _) => await ExportAsync();
        _training.Click += async (_, _) => await ExportTrainingAsync();
        _hunt.Click += async (_, _) => await ExportHuntAsync();
        _poll.Tick += async (_, _) =>
        {
            UpdateButtons();
            if (!_busy && !_profiles.DroppedDown && !_recent.DroppedDown && !_steps.DroppedDown &&
                (_wasStopped != _stopped() || ++_ticks % 15 == 0 && !_stopped() &&
                    !_profiles.Focused && !_recent.Focused && !_steps.Focused &&
                    _recent.SelectedIndex <= 0 && _steps.SelectedIndex <= 0))
                await ReloadAsync();
        };
        Shown += async (_, _) =>
        {
            await ReloadAsync();
            if (!IsDisposed) _poll.Start();
        };
        Disposed += (_, _) => _poll.Dispose();
        UpdateButtons();
    }

    private void BuildLayout()
    {
        var root = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 9, Padding = new Padding(18) };
        foreach (var height in new[] { 44, 36, 184, 48, 42, 76, 78 })
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, height));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 44));
        var filter = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3, Margin = Padding.Empty };
        filter.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        filter.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        filter.Controls.Add(_profiles, 0, 0);
        filter.Controls.Add(_refresh, 1, 0);
        filter.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        var models=DesktopTheme.Button(T("模型管理","Models"),"combatModels");
        models.Click+=(_,_)=>{using var center=new ModelCenterForm();center.ShowDialog(this);};
        filter.Controls.Add(models,2,0);
        root.Controls.Add(filter, 0, 0);
        static TableLayoutPanel Pair(Control left, Control right)
        {
            var pair = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, Margin = Padding.Empty };
            pair.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 61));
            pair.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 39));
            pair.Controls.Add(left, 0, 0);
            pair.Controls.Add(right, 1, 0);
            return pair;
        }
        root.Controls.Add(Pair(_heading, _summary), 0, 1);
        var metrics = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3, RowCount = 2, Margin = Padding.Empty };
        for (var i = 0; i < 3; i++) metrics.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f / 3));
        for (var i = 0; i < 2; i++) metrics.RowStyles.Add(new RowStyle(SizeType.Percent, 50));
        string[] captions = [
            T("已记录战斗", "Battles recorded"), T("有效训练动作", "Training actions"),
            T("模型建议", "AI suggestions"), T("实际改变", "Changed decisions"),
            T("游戏确认", "Confirmed changes"), T("平均周期 · 原策略 / 改招", "Avg. cycle · base / changed")
        ];
        var valueFont = new Font(Font.FontFamily, 15, FontStyle.Bold);
        Disposed += (_, _) => valueFont.Dispose();
        for (var i = 0; i < _metrics.Length; i++)
        {
            var stack = new TableLayoutPanel { ColumnCount = 1, RowCount = 2, Margin = new Padding(4) };
            stack.RowStyles.Add(new RowStyle(SizeType.Absolute, 28));
            stack.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            var caption = Line(_metrics[i].Name + "Caption");
            caption.Text = captions[i];
            caption.ForeColor = SettingsPalette.Muted;
            _metrics[i].Font = valueFont;
            _metrics[i].AccessibleName = captions[i];
            stack.Controls.Add(caption, 0, 0);
            stack.Controls.Add(_metrics[i], 0, 1);
            metrics.Controls.Add(DesktopTheme.Card(stack, SettingsPalette.Surface, new Padding(10, 8, 10, 5)),
                i % 3, i / 3);
        }
        root.Controls.Add(metrics, 0, 2);
        root.Controls.Add(_model, 0, 3);
        root.Controls.Add(Pair(_recent, _steps), 0, 4);
        root.Controls.Add(_latest, 0, 5);
        _sequence.BackColor = SettingsPalette.Surface;
        _sequence.Padding = new Padding(8, 0, 8, 0);
        root.Controls.Add(_sequence, 0, 6);
        _notice.ForeColor = SettingsPalette.Muted;
        root.Controls.Add(_notice, 0, 7);
        var operations = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false, Margin = Padding.Empty };
        operations.Controls.AddRange([_freeze, _rollback, _reset, _export, _training, _hunt]);
        root.Controls.Add(operations, 0, 8);
        Controls.Add(root);
    }

    private async Task ReloadAsync(bool refreshProfiles = true)
    {
        if (_busy || IsDisposed) return;
        var restoreFocus = !refreshProfiles && _profiles.Focused;
        _busy = true;
        UpdateButtons();
        var key = Selected?.Key;
        try
        {
            if (refreshProfiles)
            {
                _rows = await Task.Run(() => _store.Profiles(_account));
                if (IsDisposed) return;
                _profiles.Items.Clear();
                foreach (var p in _rows)
                    _profiles.Items.Add($"{_className(p.ClassId)}  ·  #{p.Key[^8..]}  ·  {p.Version}  ·  {p.UpdatedAt.LocalDateTime:g}");
                if (_rows.Count > 0)
                    _profiles.SelectedIndex = Math.Max(0, _rows.ToList().FindIndex(r => r.Key == key));
            }
            _battles = Selected is { } row ? await Task.Run(() => _store.Recent(row.Key)) : [];
            if (IsDisposed) return;
            _recent.Items.Clear();
            foreach (var b in _battles)
                _recent.Items.Add($"{b.EndedAt.LocalDateTime:G}  ·  {T("怪物", "Enemy")} #{b.EntryId}  ·  {Describe(b.Outcome)}  ·  {b.DurationMs} ms");
            if (_battles.Count > 0) _recent.SelectedIndex = 0;
            _wasStopped = _stopped();
            ShowProfile();
            ShowBattle();
        }
        finally
        {
            _busy = false;
            UpdateButtons();
            if (restoreFocus && !IsDisposed && _profiles.CanFocus) _profiles.Focus();
        }
    }

    private void ShowProfile()
    {
        _canRollback = false;
        _notice.Text = "";
        _latest.Text = "";
        _model.Text = "";
        _summary.Text = "";
        foreach (var value in _metrics) value.Text = "—";
        if (Selected is not { } row)
        {
            _heading.Text = T("暂无已保存的学习记录，首次战斗结算后刷新。", "No saved records yet. Refresh after the first battle.");
            UpdateButtons();
            return;
        }
        _heading.Text = string.Join("   ·   ", row.Frozen ? T("已冻结", "Frozen") : T("已保存", "Saved"),
            T("存档", "Save") + $" #{row.Revision}", T("更新于", "Updated") + $" {row.UpdatedAt.LocalDateTime:G}",
            $"{T("击杀", "Kills")} {row.Kills:N0}");
        _metrics[0].Text = row.Battles.ToString("N0");
        try
        {
            if (row.State is not null)
            {
                var progress = CombatProgress.Read(row.State);
                var policy = CombatEvolution.Restore(progress.Policy);
                if (policy.LoadFailed) throw new InvalidDataException();
                _summary.Text = progress.Sequences is { } learned
                    ? T($"组合学习　{learned.Samples:N0} 次动作 · {learned.Patterns:N0} 种组合",
                        $"Sequences · Actions {learned.Samples:N0} · Patterns {learned.Patterns:N0}")
                    : T("暂无组合学习记录", "No sequence history yet");
                _metrics[1].Text = progress.Trained.ToString("N0");
                _metrics[2].Text = progress.Proposed.ToString("N0");
                _metrics[3].Text = progress.Changed.ToString("N0");
                _metrics[4].Text = progress.Confirmed.ToString("N0");
                static string Mean(long sum, long count) => count == 0 ? "—" : $"{sum / 1000d / count:0.0}s";
                _metrics[5].Text = Mean(progress.ControlMs, progress.ControlCount) + " / " +
                    Mean(progress.AlternativeMs, progress.AlternativeCount);
                _model.Text = T($"策略 {policy.Revision}　稳定场景 {policy.StableContexts} / {policy.Contexts}　试用 {policy.Trials}　晋升 {policy.Promotions}　回滚 {policy.Rollbacks}",
                    $"Policy {policy.Revision}    Stable contexts {policy.StableContexts} / {policy.Contexts}    Trials {policy.Trials}    Promotions {policy.Promotions}    Rollbacks {policy.Rollbacks}") +
                    Environment.NewLine + T($"周期样本 {progress.ControlCount} / {progress.AlternativeCount}，仅供观察，不能直接证明改招收益。",
                    $"Cycle counts {progress.ControlCount} / {progress.AlternativeCount}. These observations alone do not establish a benefit.");
                _canRollback = policy.StableContexts > 0 && row.Version ==
                    (row.ClassId==4 ? CombatProgress.BaselineVersion : CombatProgress.BuiltInVersion);
            }
            else _model.Text = T("当前档案没有已保存的策略参数。", "This profile has no saved policy.");
        }
        catch (Exception)
        {
            _model.Text = T("无法解析此版本的策略。可保留档案并导出诊断。", "Cannot decode this policy. You can keep the profile and export a report.");
        }
        _notice.Text = _stopped()
            ? T("回退会撤销最近晋升的策略并冻结学习。重置只影响所选档案。",
                "Rollback reverses the latest promotion and freezes learning. Reset affects only this profile.")
            : T("账号运行中，可查看或导出。停机后刷新即可管理档案。", "Running in read-only mode. Stop the worker and refresh to manage profiles.");
        UpdateButtons();
    }

    private static string Describe(string value) => UiText.Language == UiText.English
        ? value.Replace('_', ' ')
        : value switch
        {
            "kill" => "击杀", "death" => "死亡", "interrupted" => "中断",
            "target" => "选怪", "approach" => "接近", "melee" => "近战", "wait" => "等待",
            "opening" => "起手", "pursuit" => "追击", "build" => "邪恶攻击", "finish" => "刺骨",
            "throw" => "投掷", "chase" => "追近", "brief_wait" => "短等", "strike" => "攻击",
            "confirmed" => "已确认", "planned" => "计划中", "pending" => "待确认",
            "shadow" => "仅观察", "frozen" => "已冻结", "warmup" => "积累样本", "trial" => "试用",
            "reserved" => "留给技能组合比较",
            "holdout" => "保留对照", "stable" => "稳定策略", "control" => "原策略对照",
            "budget" => "试用额度限制", "quarantined" => "候选策略已隔离",
            "unsupported" => "暂不支持", "unsafe" => "安全条件未满足", "observe" => "观察中",
            "kill_pending" => "击杀时待确认", "inference_timeout" => "推理超时", "expired" => "已过期", "sequence" => "技能组合",
            "no_effect" => "无效果", "blocked" => "已拦截", "aborted" => "已中止", _ => value
        };

    private void ShowBattle()
    {
        _traces = [];
        _steps.Items.Clear();
        _steps.Enabled = false;
        _sequence.Text = T("本场没有技能组合记录。", "No skill sequence recorded for this battle.");
        var i = _recent.SelectedIndex;
        _latest.Text = T("暂无战斗明细。", "No recent battle details.");
        if (i < 0 || i >= _battles.Count || _battles[i].Timeline is not { } json) return;
        try
        {
            if (JsonSerializer.Deserialize<BattleTimeline>(json) is not { } t) return;
            var text = T($"搜索 {t.SearchMs} ms　等待 {t.WaitMs} ms　战后 {t.PostMs} ms　训练 {t.Learned} 条",
                $"Search {t.SearchMs} ms    Wait {t.WaitMs} ms    After combat {t.PostMs} ms    Training {t.Learned}") +
                "  ·  " + (t.Exclusion ?? (t.Complete ? T("周期完整", "Complete cycle") : T("周期未结束", "Incomplete cycle")));
            var actions = t.Actions?.Where(a => a?.Choice != null).ToList();
            if ((actions?.FirstOrDefault(a => a.Changed) ?? actions?.LastOrDefault()) is { } action)
            {
                var c = action.Choice;
                var expected = c.ExpectedMs is { } ms ? T($"（预估 {ms:N0} ms）", $" (est. {ms:N0} ms)") : "";
                var observed = action.ObservedMs is { } actual
                    ? T($"（实测 {actual:N0} ms）", $" (observed {actual:N0} ms)") : "";
                text += Environment.NewLine + Describe(c.Stage) + "  ·  " +
                    T($"原策略 {Describe(c.Baseline)}　模型建议 {Describe(c.Suggested)}{expected}",
                        $"Base {Describe(c.Baseline)}    Suggested {Describe(c.Suggested)}{expected}") +
                    Environment.NewLine + T($"选择 {Describe(c.Selected)}{observed}", $"Selected {Describe(c.Selected)}{observed}") +
                    "  ·  " + Describe(action.Result) + "  ·  " + Describe(c.Reason);
            }
            _latest.Text = text;
            _traces = t.Sequences?.OfType<CombatSequenceTrace>().Reverse().ToArray() ?? [];
            foreach (var trace in _traces)
            {
                var entry=T($"组合步骤 {_traces.Length - _steps.Items.Count}　·　{trace.AtMs:N0} ms",
                    $"Sequence step {_traces.Length - _steps.Items.Count}    ·    {trace.AtMs:N0} ms");
                if(trace.ActionIndex is int n && n>=0 && t.Actions is {} stages && n<stages.Count &&
                    stages[n]?.Choice is {Stage:"sequence",Guided:true} choice)
                {
                    entry+=choice.Trial ? T(" · 少攒一星试用"," · Early finisher trial") :
                        T(" · 少攒一星对照"," · Early finisher control");
                    if (stages[n].Comparison is {} result)
                    {
                        var note = result.Rejected ? T("已停用","Rejected") :
                            result.Promoted ? T("已晋升","Promoted") :
                            !result.Accepted ? T("未计入","Excluded") : "";
                        entry = T($"步骤 {_traces.Length - _steps.Items.Count} · {(choice.Trial ? "少攒一星试用" : "少攒一星对照")} · 试用 {result.TrialCount} 对照 {result.ControlCount}",
                            $"Step {_traces.Length - _steps.Items.Count} · {(choice.Trial ? "Early trial" : "Control")} · Trials {result.TrialCount} Controls {result.ControlCount}");
                        if (note.Length != 0) entry += " · " + note;
                    }
                }
                _steps.Items.Add(entry);
            }
            if (_traces.Length > 0) _steps.SelectedIndex = 0;
            _steps.Enabled = !_busy && _traces.Length > 0;
        }
        catch (Exception) { _latest.Text = T("明细不可用。", "Details unavailable."); }
    }

    private void ShowSequence()
    {
        var i = _steps.SelectedIndex;
        if (i < 0 || i >= _traces.Length) return;
        var step = _traces[i];
        var estimate = step.Estimates?.FirstOrDefault(x => x?.SpellId == step.Suggested);
        static string Spell(uint id) => id == 0 ? "—" : $"#{id}";
        string NamedSpell(uint id) => Selected?.ClassId != 4 ? Spell(id) : id switch
        {
            1752 or 1757 => T("邪恶攻击", "Sinister Strike") + " " + Spell(id),
            2098 or 6760 => T("刺骨", "Eviscerate") + " " + Spell(id),
            2764 => T("投掷", "Throw") + " " + Spell(id),
            6603 => T("自动攻击", "Auto Attack") + " " + Spell(id),
            _ => Spell(id)
        };
        var prefix = step.Prefix is { Length: > 0 } previous
            ? string.Join(" → ", previous.TakeLast(4).Select(Spell)) : T("起手", "Opener");
        var prediction = NamedSpell(step.Suggested);
        if (estimate?.Continuation is { Length: > 0 } next)
            prediction += T("　·　历史后续 ", "    ·    Past follow-up ") + string.Join(" → ", next.Take(2).Select(Spell));
        var expected = estimate?.ExpectedMs is { } ms
            ? T($"预估剩余 {ms:N0} ms · 样本 {estimate.Samples:N0}（本角色 {estimate.LocalSamples:N0}）",
                $"Est. remaining {ms:N0} ms · Samples {estimate.Samples:N0} ({estimate.LocalSamples:N0} local)")
            : T("暂无预估", "No estimate");
        var changed = step.Baseline != 0 && step.Selected != 0 && step.Selected != step.Baseline;
        var status = changed && step.Actual == step.Selected ? T("已干预", "Intervened")
            : changed ? T("未执行改招", "Change not applied")
            : step.Suggested != 0 && step.Suggested != step.Baseline ? T("仅建议", "Suggestion only")
            : T("沿用原策略", "Baseline");
        var actual = step.Actual == 0 ? T("未提交", "Not submitted") : NamedSpell(step.Actual);
        if (step is { Actual: > 0, ObservedMs: { } observed })
            actual += T($"（实测剩余 {observed:N0} ms）", $" (observed {observed:N0} ms)");
        _sequence.Text = T($"前序 {prefix}　·　预测 {prediction}", $"Prior {prefix}    ·    Predicted {prediction}") +
            Environment.NewLine +
            T($"原策略 {Spell(step.Baseline)}　·　选择 {Spell(step.Selected)}　·　实际提交 {actual}",
                $"Base {Spell(step.Baseline)}    ·    Selected {Spell(step.Selected)}    ·    Submitted {actual}") +
            Environment.NewLine + status + "  ·  " +
            (step.StateChanged ? T("状态已变，排除对照", "State changed, excluded") : Describe(step.Reason ?? "")) + "  ·  " +
            (step.TimingOnly ? T("仅计耗时，命中未知", "Time only, hit unknown") : Describe(step.Result ?? "")) + "  ·  " + expected;
    }

    private void UpdateButtons()
    {
        if (IsDisposed) return;
        _refresh.Enabled = !_busy;
        _hunt.Enabled = !_busy;
        _profiles.Enabled = _training.Enabled = _export.Enabled = !_busy && Selected is not null;
        _recent.Enabled = !_busy && _battles.Count > 0;
        _steps.Enabled = !_busy && _traces.Length > 0;
        _freeze.Text = Selected?.Frozen == true ? T("恢复学习", "Resume") : T("冻结学习", "Freeze");
        _freeze.Enabled = _reset.Enabled = _export.Enabled && _stopped();
        _rollback.Enabled = _freeze.Enabled && _canRollback;
    }

    private async Task ChangeAsync(string action)
    {
        if (_busy || !_stopped() || Selected is not { } row) return;
        _busy = true;
        UpdateButtons();
        bool changed;
        try
        {
            if (action != "freeze")
            {
                var prompt = action == "reset"
                    ? T("永久删除所选档案的经验和战斗明细？其他角色及脚本配置将保留。",
                        "Permanently remove this profile’s learning and battle records? Other characters and settings are preserved.")
                    : T("撤销最近晋升的策略并冻结学习？", "Reverse the latest promotion and freeze learning?");
                if (ThemedMessage.Show(this, prompt + Environment.NewLine + _profiles.Text, Text, MessageBoxButtons.OKCancel,
                    MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.OK) return;
            }
            changed = await _edit(() => action switch
            {
                "reset" => _store.Reset(row.Key, row.Revision),
                "rollback" => _store.Rollback(row.Key, CombatProgress.Previous, row.Revision),
                "freeze" => _store.SetFrozen(row.Key, !row.Frozen, row.Revision),
                _ => false
            });
        }
        finally { _busy = false; UpdateButtons(); }
        if (IsDisposed) return;
        await ReloadAsync();
        if (!changed && !IsDisposed)
            _notice.Text = T("档案未更改，请确认任务已停止并重新刷新。", "No changes saved. Check the worker is stopped and refresh.");
    }

    private async Task ExportHuntAsync()
    {
        if (_busy) return;
        var choice = MessageBox.Show(this, T("导出近七天的挂机轨迹、血量和怪物环境。选“是”仅导出当前账号，选“否”导出所有账号。",
            "Export up to seven days of movement, health and monster observations. Yes for this account, No for all accounts."),
            T("挂机训练数据", "Hunt training"), MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question);
        if (choice == DialogResult.Cancel) return;
        using var dialog = new SaveFileDialog
        {
            Filter = "JSON Lines + GZip (*.jsonl.gz)|*.jsonl.gz", DefaultExt = "jsonl.gz",
            FileName = $"hunt-training-{DateTime.Now:yyyyMMdd-HHmmss}.jsonl.gz"
        };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        var file = dialog.FileName;
        _busy = true;
        UpdateButtons();
        try
        {
            using var preview = await Task.Run(() => _store.PrepareHuntExport(choice == DialogResult.Yes ? _account : null, file));
            if (IsDisposed) return;
            if (preview.Count==0) { _notice.Text=T("暂无挂机数据。","No hunt data yet."); return; }
            var scope = choice==DialogResult.Yes ? T("当前账号","This account") : T("所有账号","All accounts");
            var details = $"{scope}   {preview.First:yyyy-MM-dd HH:mm} – {preview.Last:yyyy-MM-dd HH:mm}\n" +
                T($"{preview.Count:N0} 条记录，已关联 {preview.Battles:N0} 场战斗，压缩后 {preview.Bytes:N0} 字节。",
                  $"{preview.Count:N0} observations, {preview.Battles:N0} linked battles, {preview.Bytes:N0} compressed bytes.") +
                "\n\n" + T("用于离线训练和验证。包含随机安装与角色编号、版本、时间、位置、战斗和宠物状态、周围怪物、技能编号及反馈、血量变化、决策及结果。仅保存文件，不自动上传。确认导出？",
                  "For offline training and validation. Includes random installation and role identifiers, versions, timestamps, positions, combat and pet status, nearby monsters, spell IDs and feedback, health changes, decisions and outcomes. Saves a file without uploading. Export?");
            if (MessageBox.Show(this,details,T("确认挂机数据范围","Review hunt export"),MessageBoxButtons.OKCancel,
                MessageBoxIcon.Information)!=DialogResult.OK) return;
            var count = preview.Save();
            _notice.Text = T($"已导出 {count} 条挂机记录。", $"Exported {count} hunt observations.");
        }
        catch (Exception)
        {
            if (!IsDisposed) _notice.Text = T("挂机数据导出失败，请检查数据库和目标目录。", "Hunt export failed. Check database and destination.");
        }
        finally { _busy = false; if (!IsDisposed) UpdateButtons(); }
    }

    private async Task ExportTrainingAsync()
    {
        if (_busy || Selected is not {} row) return;
        _busy = true;
        UpdateButtons();
        try
        {
            using var dialog = new SaveFileDialog
            {
                Title = T("仅保存到本机 · 当前角色近 7 天的战斗时间、怪物、技能、资源和光环",
                    "Local only · 7 days of battle times, enemies, skills, resources and auras"),
                Filter = "JSON Lines + GZip (*.jsonl.gz)|*.jsonl.gz", DefaultExt = "jsonl.gz",
                FileName = $"combat-training-{DateTime.Now:yyyyMMdd-HHmmss}.jsonl.gz", OverwritePrompt = true
            };
            if (dialog.ShowDialog(this) != DialogResult.OK) return;
            var path = dialog.FileName;
            var count = await Task.Run(() => _store.ExportTraining(row.Key, path));
            if (!IsDisposed) _notice.Text = count == 0
                ? T("近 7 天没有可导出的战斗。", "No battles in the last 7 days.")
                : T($"已保存 {count} 场战斗，仅保存在本机。", $"Saved {count} battles locally. No upload.");
        }
        catch (Exception)
        {
            if (!IsDisposed) _notice.Text = T("训练数据导出失败，请检查学习库、文件扩展名和目录权限。",
                "Export failed. Check the learning database, file extension and folder permissions.");
        }
        finally { _busy = false; UpdateButtons(); }
    }

    private async Task ExportAsync()
    {
        if (_busy || Selected is not { } row) return;
        _busy = true;
        UpdateButtons();
        try
        {
            using var dialog = new SaveFileDialog { Filter = "JSON (*.json)|*.json", DefaultExt = "json",
                FileName = $"combat-report-{DateTime.Now:yyyyMMdd-HHmmss}.json", OverwritePrompt = true };
            if (dialog.ShowDialog(this) != DialogResult.OK) return;
            var report = await Task.Run(() => _store.Export(row.Key));
            if (report is null) throw new InvalidDataException();
            await File.WriteAllTextAsync(dialog.FileName, report);
            if (!IsDisposed) _notice.Text = T("已导出脱敏诊断。", "An anonymized report was exported.");
        }
        catch (Exception)
        {
            if (!IsDisposed) _notice.Text = T("未能导出，请检查目标路径和写入权限。", "Export failed. Check the path and permissions.");
        }
        finally { _busy = false; UpdateButtons(); }
    }
}
