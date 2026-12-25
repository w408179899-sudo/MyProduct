using Wow.Application.Scheduling;
using Wow.Desktop.Shared;

namespace Wow.Desktop.Accounts;

internal sealed partial class AccountSettingsForm
{
    private sealed class RestEditor
    {
        internal readonly Panel Card;
        internal readonly Button Generate;
        internal event EventHandler? Changed;
        private readonly Dictionary<string, NumericUpDown> _values = [];
        private int? _seed;
        private DateOnly? _start;
        private readonly Label _hint;
        private readonly bool _en;
        private readonly RestRules _initial;

        internal RestEditor(RestRules r, bool en)
        {
            _en = en;
            _initial = r;
            _seed = r.PreviewSeed;
            _start = r.PreviewStart;
            Generate = Button(en ? "Generate & preview" : "手动生成并预览", "generateWeeklyRest");
            _hint = Caption("");
            Card = SettingsLayout.Column(new Padding(12, 0, 0, 4));
            Card.Name = "weeklyRestRules";
        }

        internal void Populate()
        {
            if (Card.HasChildren) return;
            var r = _initial;
            var en = _en;
            var auto = Button(en ? "Use automatic plan" : "使用自动生成", "autoWeeklyRest");
            auto.Click += (_, _) => Select(null);
            UpdateHint();
            Card.Controls.AddRange([
                Row(Caption(en ? "Daily ranges · Set both values equal for a fixed number." : "每日范围 · 上下限相同表示固定值，时长单位为分钟。")),
                Pair("Daily", en ? "Daily rest (min)" : "累计休息（分钟）", r.DailyMin, r.DailyMax),
                Pair("Count", en ? "Total breaks" : "休息总次数", r.CountMin, r.CountMax),
                Pair("LongCount", en ? "Long breaks" : "长休息次数", r.LongCountMin, r.LongCountMax),
                Pair("Long", en ? "Long break (min)" : "单次长休息（分钟）", r.LongMin, r.LongMax),
                Pair("OrdinaryCount", en ? "Regular breaks" : "普通休息次数", r.OrdinaryCountMin, r.OrdinaryCountMax),
                Pair("Ordinary", en ? "Regular break (min)" : "单次普通休息（分钟）", r.OrdinaryMin, r.OrdinaryMax),
                Pair("Hunt", en ? "Hunt session (min)" : "单次打怪（分钟）", r.HuntMin, r.HuntMax),
                Row(Generate, auto), Row(_hint)]);
            if (Card.FindForm() is not null) DesktopTheme.ApplyChildren(Card);

            Label Title(string text)
            {
                var label = Caption(text);
                label.MinimumSize = new Size(170, 0);
                return label;
            }

            Control Pair(string key, string title, int low, int high) =>
                Row(Title(title), Field(key + "Min", low), Caption("–"), Field(key + "Max", high));

            NumericUpDown Field(string key, int value)
            {
                var field = Number("rest" + key, key.StartsWith("OrdinaryCount") ? 0 : 1, key.Contains("Count") ? 720 : 1439);
                field.Value = value;
                field.AccessibleName = key;
                field.ValueChanged += (_, _) => Select(null);
                _values.Add(key, field);
                return field;
            }
        }

        private void UpdateHint() => _hint.Text = _seed.HasValue
            ? (_en ? "Selected preview · Save to apply. New days fill automatically." : "已选手动计划 · 保存后应用，后续日期自动补齐。")
            : (_en ? "Automatic · Save changes to generate a rolling week." : "自动生成 · 保存新规则后生成计划，每天自动补齐 7 天。");

        internal void Select(int? seed, DateOnly? start = null)
        {
            _seed = seed;
            _start = start;
            UpdateHint();
            Changed?.Invoke(this, EventArgs.Empty);
        }

        private int Read(string key) => (int)_values[key].Value;
        internal RestRules Rules => !Card.HasChildren ? _initial with { PreviewSeed = _seed, PreviewStart = _start } : new()
        {
            DailyMin = Read("DailyMin"), DailyMax = Read("DailyMax"),
            CountMin = Read("CountMin"), CountMax = Read("CountMax"),
            LongMin = Read("LongMin"), LongMax = Read("LongMax"),
            LongCountMin = Read("LongCountMin"), LongCountMax = Read("LongCountMax"),
            OrdinaryMin = Read("OrdinaryMin"), OrdinaryMax = Read("OrdinaryMax"),
            OrdinaryCountMin = Read("OrdinaryCountMin"), OrdinaryCountMax = Read("OrdinaryCountMax"),
            HuntMin = Read("HuntMin"), HuntMax = Read("HuntMax"), PreviewSeed = _seed, PreviewStart = _start
        };
    }
}
