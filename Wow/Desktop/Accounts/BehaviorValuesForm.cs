using Wow.Application.Accounts;
using Wow.Core.Accounts;
using static Wow.Core.Accounts.BehaviorSocket;

namespace Wow.Desktop.Accounts;

internal sealed class BehaviorValuesForm : Form
{
    private static readonly IReadOnlyList<BehaviorDefinition> Labels = BehaviorCatalog.All;

    private readonly bool _en;
    private readonly Label _status = new() { Name = "behaviorStatus", Dock = DockStyle.Top, Height = 56, TextAlign = ContentAlignment.MiddleLeft };
    private readonly DataGridView _grid = new()
    {
        Name = "behaviorSliders", Dock = DockStyle.Fill, ReadOnly = true, AllowUserToAddRows = false,
        AllowUserToDeleteRows = false, AllowUserToResizeRows = false, RowHeadersVisible = false,
        AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill, BackgroundColor = Color.White,
        BorderStyle = BorderStyle.None, CellBorderStyle = DataGridViewCellBorderStyle.SingleHorizontal,
        GridColor = Color.FromArgb(224, 233, 240), SelectionMode = DataGridViewSelectionMode.FullRowSelect,
        MultiSelect = false, ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.AutoSize
    };

    internal BehaviorValuesForm(string account, bool en)
    {
        _en = en;
        Name = "behaviorValues";
        Text = (en ? "Behavior profile · " : "行为模型游标 · ") + account;
        StartPosition = FormStartPosition.CenterParent;
        ShowInTaskbar = false;
        AutoScaleMode = AutoScaleMode.Dpi;
        Font = new Font("Microsoft YaHei UI", 9.5f);
        ClientSize = new Size(700, 685);
        MinimumSize = new Size(600, 400);
        BackColor = Color.White;
        Padding = new Padding(14, 2, 14, 6);
        _grid.RowTemplate.Height = 24;
        _grid.AlternatingRowsDefaultCellStyle.BackColor = Color.FromArgb(245, 249, 252);
        Add("id", "#", 8);
        Add("group", en ? "Group" : "分类", 16);
        Add("slider", en ? "Parameter" : "游标", 44);
        Add("value", en ? "Value" : "当前值", 12);
        Add("level", "0 – 100", 26);
        _grid.Columns["value"]!.DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleCenter;
        foreach (var item in Labels)
            _grid.Rows.Add(((int)item.Socket).ToString("00"), item.GroupName(en), item.Name(en), "—");
        _grid.CellPainting += PaintBar;
        _grid.CellDoubleClick += ShowExplanation;
        var hint = new Label
        {
            Dock = DockStyle.Bottom, Height = 30, TextAlign = ContentAlignment.MiddleLeft,
            Text = en ? "Double-click any row for help. Values are read-only and use a 0–100 scale."
                : "双击任意一行查看说明。数值只读，范围为 0～100，含义因项目而异。"
        };
        Controls.AddRange([_grid, _status, hint]);

        void Add(string id, string title, float width) => _grid.Columns.Add(new DataGridViewTextBoxColumn
        {
            Name = id, HeaderText = title, FillWeight = width, SortMode = DataGridViewColumnSortMode.NotSortable
        });
    }

    private void ShowExplanation(object? sender, DataGridViewCellEventArgs e)
    {
        if (e.RowIndex < 0 || e.ColumnIndex < 0) return;
        var item = Labels[e.RowIndex];
        var value = _grid.Rows[e.RowIndex].Cells["value"].Value;
        var title = $"{item.Name(_en)} · {(_en ? "Current value" : "当前值")} {value}";
        MessageBox.Show(this, Explanation(item, _en), title, MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    internal static string Explanation(BehaviorDefinition item, bool en)
    {
        if (item.Group == BehaviorGroup.Combat)
        {
            var about = en
                ? "This is a base value. Each character and encounter adjusts it within 0–100. Defense keeps its usual priority.\n\n"
                : "这里显示模型基础值。角色和本次接战会在 0～100 内调整偏好。自卫仍按原规则优先处理。\n\n";
            return about + (item.Socket switch
            {
                CombatDistance => en
                    ? "Smart targeting favors closer enemies when the cost of reaching them is similar."
                    : "智能选怪时，接敌成本相近的几只怪中，值越高越偏向距离近的。",
                CombatDirection => en
                    ? "Higher values favor targets requiring less turning, such as a target just ahead."
                    : "值越高，越偏向少转身。例如相近的两只怪中优先选前方的。",
                CombatCenter => en
                    ? "Higher values favor targets near your hunting center. Has no effect without a center on this map."
                    : "值越高越偏向靠近挂机中心的怪。当前地图没有中心点时不生效。",
                CombatEngage => en
                    ? "Favor less walking before the first attack. The attack range and buffer stay unchanged."
                    : "值越高，越偏向能少走几步就出手的目标。攻击距离和缓冲保持原设置。",
                CombatOpener => en
                    ? "Above 50, a hunter can use the next shot early during a long cooldown if it is also the primary attack. Two ready openers keep their order."
                    : "实际偏好超过 50 时，猎人起手还在长冷却，下一项是已就绪的首选毒蛇钉刺或震荡射击时可提前用一次。两项都就绪时顺序不变。",
                CombatResource => en
                    ? "A rogue near a kill may spend 35 energy on a finisher instead of waiting for 45 for a builder. Actual costs come from the rogue settings."
                    : "盗贼接近斩杀时，值越高越偏向省能量。例如用 35 能量的刺骨，减少等待 45 能量的时间。实际消耗按盗贼设置计算。",
                CombatFinisher => en
                    ? "Higher values favor an earlier finisher near a kill with at least two points. Set damage per point to zero to disable early finishes."
                    : "接近斩杀且至少两星时，值越高越倾向提前终结。每星估伤设为 0 可关闭提前终结。",
                CombatSustain => en
                    ? "Higher values favor Slice and Dice. In a short fight, a rogue can favor direct damage instead. Only configured skills are used."
                    : "值越高越倾向保留切割。短战中若有可用的伤害技能，可优先输出。只使用已配置的技能。",
                CombatDuration => en
                    ? "Higher values favor longer fights. A rogue is more likely to keep Slice and Dice and save combo points until the usual threshold."
                    : "值越高越偏向长战。盗贼更倾向保留切割，并攒到设置的终结星数。",
                _ => throw new ArgumentOutOfRangeException(nameof(item))
            });
        }
        if (item.Shortcut is { } key)
            return en
                ? $"The model picks two options. A higher value gives the {key} key a better chance of being picked.\n\nFor example, 60 gives it twice the weight of a key at 30. Once picked, this value has no effect on how often it opens."
                : $"模型会抽出两项。这个值越高，{key} 键对应的面板越容易被抽中。\n\n比如，权重 60 相当于放入 60 张抽奖券，权重 30 就放 30 张。抽中后，多久看一次由“面板查看频率”决定。";

        return item.Socket switch
        {
            JumpFrequency => en
                ? "Higher values make jumps more likely on stretches of at least 32 yards. At 50, about 38 out of 100 eligible stretches get a jump plan."
                : "跑一段至少 32 码的路时，值越高，越容易安排跳跃。比如值为 50 时，平均每 100 段符合条件的路里，约有 38 段会安排跳跃。",
            RepeatJump => en
                ? "Higher values favor quick jumps in a row. At 70, about 7 in 10 groups use short gaps. A group can still have just one jump."
                : "值越高，越喜欢紧接着跳。比如值为 70 时，平均每 10 组有 7 组用短间隔。如果这组只安排了 1 跳，就不会连跳。",
            JumpCount => en
                ? "Higher values usually plan more jumps per group, from 1 to 5. A short stretch may end before all jumps happen."
                : "一次安排 1～5 跳。值越高，一组里通常跳得越多。路走完了，剩下的跳跃可能来不及做。",
            FirstJumpDistance => en
                ? "How far to run before the first jump, usually 10–16 yards. Higher values put the first jump farther along the route."
                : "开始跑这段路后，先跑多远才跳第一下。一般是 10～16 码，值越大，第一下跳得越晚。",
            JumpSpacing => en
                ? "Higher values leave more ground between ordinary jumps, about 18–45 yards. Quick jumps use a separate 7-yard gap."
                : "普通跳跃时，跳完一下还要往前跑多远才能再跳。值越大，隔得越远，范围是 18～45 码。连跳时另按 7 码算。",
            JumpInterval => en
                ? "Higher values mean a longer wait between ordinary jumps, about 2–5 seconds. The distance requirement also applies. Quick jumps use 1.1 seconds."
                : "普通跳跃时，两跳之间至少等多久。值越大，等得越久，范围是 2～5 秒。时间到了也要跑够距离。连跳时另按 1.1 秒算。",
            PanelFrequency => en
                ? "Higher values shorten the wait between panel checks. At 50, the next check is due in 1½–5 minutes. Bags are checked separately after looting."
                : "值越高，越常打开抽中的快捷键面板。比如值为 50 时，通常隔 1 分半到 5 分钟再找机会看一次。拾取后看背包另算。",
            PanelDuration => en
                ? "Higher values usually keep a panel open longer, up to 10 seconds. Bags have their own timer."
                : "打开快捷键面板后，值越大，通常看得越久，最长 10 秒。背包有单独的停留时长。",
            BagPreference => en
                ? "Higher values make bags more likely to be one of the two picks. Only then can looting trigger a bag check."
                : "模型会抽出两项，值越高，背包越容易入选。只有抽中了背包，捡完东西后才有机会打开看看。",
            AfterLootFrequency => en
                ? "If bags were picked and the wait is over, higher values make a bag check more likely after looting. At 50, the chance is 12%."
                : "抽中了背包、也等够了间隔时，值越高，捡完东西越容易打开背包。比如值为 50 时，每次有 12% 的机会查看。",
            BagDuration => en
                ? "Higher values usually keep bags open longer after looting, about 0.9–2.4 seconds."
                : "捡完东西打开背包后，值越大，通常看得越久，大约停留 0.9～2.4 秒。",
            BagCooldown => en
                ? "Higher values make you wait longer before another bag check, from 45 to 75 seconds. At 50, looting again within a minute won't reopen bags."
                : "看过背包后，至少隔多久才有机会再看。值越大，等得越久，范围是 45～75 秒。比如值为 50 时，1 分钟内再捡东西也不会重复查看。",
            RestFrequency => en
                ? "Higher values bring the next hunting break sooner. At 50, a break is due after 25–60 minutes."
                : "值越高，打怪途中越常休息。比如值为 50 时，通常隔 25～60 分钟就会找机会休息一次。",
            RestDuration => en
                ? "Higher values give longer hunting breaks. At 50, each break lasts about 1–3 minutes."
                : "打怪途中每次休息多久。值越大，休息得越久。比如值为 50 时，一次大约休息 1～3 分钟。",
            MousePreference => en
                ? "In mixed mode, 50 keeps your mouse setting. Higher values favor clicks and lower values favor Tab. For example, 75 raises 60% to 65%. Settings of 0% and 100% stay fixed."
                : "混合选怪时，50 表示沿用原设置，越高越常用鼠标，越低越常按 Tab。比如原来鼠标占 60%，游标为 75 时会变成 65%。原来设为 0% 或 100% 的保持不变。",
            _ => throw new ArgumentOutOfRangeException(nameof(item))
        };
    }

    private static void PaintBar(object? sender, DataGridViewCellPaintingEventArgs e)
    {
        if (e.RowIndex < 0 || e.ColumnIndex != 4 || e.Value is not int value || e.Graphics is null) return;
        e.PaintBackground(e.CellBounds, true);
        var bar = Rectangle.Inflate(e.CellBounds, -8, -e.CellBounds.Height / 3);
        e.Graphics.FillRectangle(Brushes.Gainsboro, bar);
        bar.Width = bar.Width * value / 100;
        e.Graphics.FillRectangle(Brushes.Teal, bar);
        e.Handled = true;
    }

    internal static string Summary(AccountWorkerView? worker, bool enabled, bool en, out Wow.Core.Diagnostics.WorkerBehavior? current)
    {
        var model = worker is { Active: true } ? worker.Activity?.Behavior : null;
        current = enabled && model is { Revision: > 0, Values: not null } &&
            Labels.All(x => model.Values.TryGetValue((int)x.Socket, out var value) && value is >= 0 and <= 100)
            ? model : null;
        if (current != null)
        {
            var next = current.Suspended ? (en ? "Updates suspended" : "更新已暂停")
                : (en ? "Next update " : "预计更新 ") + current.NextAt.ToLocalTime().ToString("MM-dd HH:mm:ss");
            return (en ? "Profile" : "模型") + $" v{current.Revision}    " + next;
        }
        return !enabled ? (en ? "Profile disabled" : "动态行为模型未启用")
            : worker is not { Active: true } ? (en ? "Worker stopped" : "账号未运行")
            : model?.Suspended == true ? (en ? "Profile unavailable · Using defaults" : "模型不可用，正在使用默认参数")
            : en ? "Waiting for the worker to report model values" : "等待挂机进程上报模型数值";
    }

    internal void Display(AccountWorkerView? worker, bool enabled)
    {
        var text = Summary(worker, enabled, _en, out var model);
        var values = model?.Values;
        if (model != null)
        {
            var second = model.Second == "Bags" && !_en ? "背包" : model.Second;
            text += "\n" + (_en ? "Selected panels " : "本次抽中 ") + $"{model.First} / {second}    " +
                (_en ? "Applied " : "生效时间 ") + model.AppliedAt.ToLocalTime().ToString("MM-dd HH:mm:ss");
        }
        _status.Text = text;
        for (int i = 0; i < Labels.Count; i++)
        {
            var value = values?[(int)Labels[i].Socket];
            var cells = _grid.Rows[i].Cells;
            if (Equals(cells["level"].Value, value)) continue;
            cells["value"].Value = value?.ToString() ?? "—";
            cells["level"].Value = value;
        }
    }
}
