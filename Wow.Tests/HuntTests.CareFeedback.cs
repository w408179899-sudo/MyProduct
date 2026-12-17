using Wow.Core.Accounts;
using Wow.Core.Diagnostics;
using Wow.Core.Hunting;
using Wow.Infrastructure.Vmm;

namespace Wow.Tests;

internal static partial class HuntTests
{
    internal static async Task ActionCareFieldsAsync()
    {
        var initial = CareFrame(inCombat: false);
        var reader = new FakeReader { CareRead = () => new(initial, true) { RequiredCareActionCount = 2 } };
        using var provider = new WowSkillSnapshotProvider(reader, NoOpAppLogger.Instance);
        var input = new RecordingInput();
        IHuntCareSession game = new DmaHuntSession(provider, input, input);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        var token = timeout.Token;
        await game.ReadCareAsync(token);
        var rest = new CareRestSettings { Enabled = true, BelowPetHealth = 45 };
        var reads = 0;
        reader.CareRead = () =>
        {
            var read = ++reads;
            return new(initial with
            {
                Player = initial.Player with { Mana = read == 1 ? new(78, 100) : null, Auras = null },
                Pet = initial.Pet! with { Health = read == 2 ? new(54, 100) : null, Auras = null }
            }, false);
        };
        var updated = await game.ReadCareFeedbackAsync(Scope, null, rest, token);
        Check(reads == 2 && updated?.Player.Mana?.Current == 78 && updated.Pet?.Health?.Current == 54,
            "坐地确认应跨次补齐本轮蓝量和宠物血量，不复用旧血量，不等待无关光环。");
        reader.CareRead = () => throw new IOException("普通观察短读");
        var retained = await provider.ReadCareAsync(token);
        Check(retained.Player.Mana == initial.Player.Mana && retained.Pet?.Health == initial.Pet?.Health,
            "局部动作反馈不能覆盖普通维护发布。");

        var aura = new CareRule(CareSubject.PetAura, CareTiming.Always, CareSkill, AuraId: 456);
        reads = 0;
        var other = Guid.NewGuid();
        reader.CareRead = () =>
        {
            var read = ++reads;
            return new(initial with
            {
                Player = initial.Player with { Mana = null },
                Pet = initial.Pet! with
                {
                    Id = read == 1 ? initial.Pet.Id : other,
                    Health = read == 1 ? null : new(37, 100),
                    Auras = read == 1 ? [456] : read == 2 ? null : []
                }
            }, false);
        };
        var changed = await game.ReadCareFeedbackAsync(Scope, aura, null, token);
        Check(reads == 3 && changed?.Pet?.Id == other && changed.Pet.Auras is { Count: 0 },
            "宠物替换时丢弃前一只的光环，确认空集合立即发布。");

        reader.CareRead = () => new(initial with { Pet = initial.Pet! with { Auras = null } }, false);
        using (var stop = new CancellationTokenSource(120))
            await Cancelled(() => game.ReadCareFeedbackAsync(Scope, aura, null, stop.Token));
        reader.CareRead = () => new(initial with
        {
            Player = initial.Player with { Mana = null, Auras = null },
            Pet = initial.Pet! with { Mana = null, Auras = null }
        }, false);
        var heal = new CareRule(CareSubject.PetHealth, CareTiming.Always, MendPet);
        var healed = await game.ReadCareFeedbackAsync(Scope, heal, null, token);
        Check(healed?.Pet?.Health == initial.Pet!.Health, "治疗宠物只确认本次宠物血量和引导。");
    }
}
