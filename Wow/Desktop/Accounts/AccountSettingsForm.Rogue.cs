using Wow.Core.Localization;
using Wow.Core.Skills;
using Wow.Desktop.Shared;

namespace Wow.Desktop.Accounts;

internal sealed partial class AccountSettingsForm
{
    private RogueSettings _rogue = new();
    private readonly Button _rogueButton = Button(UiText.Get("盗贼策略"), "rogueSettings");

    private void EditRogue()
    {
        using var form = new AccountEditDialogs.EditDialog(UiText.Get("盗贼策略"), "rogueDialog", labelWidth: 145);
        form.MinimumSize = new Size(form.LogicalToDeviceUnits(575), 0);
        form.AddField("", new Label
        {
            Dock = DockStyle.Fill, Text = UiText.Get("启用技能释放后自动识别盗贼。未指定盗贼技能时，自动使用已学且已绑定的技能。")
        }, 78);
        var finish = Field("终结星数", "rogueFinish", _rogue.FinishAt, 1, 5);
        var damage = Field("每星伤害", "rogueDamage", _rogue.DamagePerPoint, 0, 100000);
        var threshold = Field("回能阈值", "rogueRecover", _rogue.RecoverBelow);
        var refund = Field("刺击返还", "rogueRefund", _rogue.Refund);
        var cost = Field("刺击消耗", "rogueShank", _rogue.ShankCost);
        var slice = Field("切割最低血量", "rogueSlice", _rogue.SliceHealth, 1, 10000000);
        var builder = Field("邪恶攻击消耗", "rogueBuilder", _rogue.BuilderCost);
        var finisher = Field("刺骨消耗", "rogueFinisher", _rogue.FinisherCost);
        form.AddField("", new Label { Dock = DockStyle.Fill, Text = UiText.Get("可斩杀时优先刺骨，其余按技能执行顺序。切割看目标剩余血量。每星伤害填 0 可关闭提前斩杀。")
            + Environment.NewLine + UiText.Get("起手技能按配置释放，之后根据能量和连击点动态选择技能。") }, 112);
        form.SetSave(() => () =>
        {
            _rogue = new()
            {
                FinishAt = (int)finish.Value, DamagePerPoint = (int)damage.Value,
                RecoverBelow = (int)threshold.Value, Refund = (int)refund.Value, ShankCost = (int)cost.Value,
                SliceHealth = (int)slice.Value, BuilderCost = (int)builder.Value, FinisherCost = (int)finisher.Value
            };
            MarkDirty();
        });
        OwnedDialogs.Show(form, this);

        NumericUpDown Field(string title, string name, int value, int min = 0, int max = 200)
        {
            var field = Number(name, min, max);
            field.Value = value;
            form.AddField(UiText.Get(title), field);
            return field;
        }
    }
}
