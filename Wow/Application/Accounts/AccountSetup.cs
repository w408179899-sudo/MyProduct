using Wow.Core.Accounts;
using Wow.Core.Hardware;
using Wow.Application.Hardware;
using Wow.Application.Scheduling;
using Wow.Core.Input;

namespace Wow.Application.Accounts;

internal sealed class AccountSetup(IAccountProfileStore accounts, HardwareSetup hardware, ILoginPasswordProtector secrets)
{
    public IReadOnlyList<AccountProfile> Load() => accounts.Load();
    public IReadOnlyList<HardwareProfile> ListHardware() => hardware.Load();

    internal static IReadOnlyList<DmaOccupation> ReadDmaOccupancy(
        IAccountProfileStore accounts, IHardwareProfileStore hardware, IAccountRuntime runtime)
    {
        var inUse = accounts.Load().Where(account =>
        {
            var worker = runtime.Get(account.Id);
            return worker.Active || worker.ProcessId.HasValue;
        }).Select(account => account.HardwareProfileId).OfType<Guid>().ToHashSet();
        if (inUse.Count == 0) return [];
        return hardware.Load().Where(profile => inUse.Contains(profile.Id))
            .Select(profile => new DmaOccupation(profile.DmaBindingKey, profile.DmaReadEndpoint, profile.DmaInstanceId))
            .ToArray();
    }

    public Guid Add(HardwareProfile draft, string characterName, DmaDeviceList discovery,
        string loginAccount = "", string password = "")
    {
        var id = Guid.NewGuid();
        HardwareSetup.HardwareChange? change = null;
        accounts.Update(current =>
        {
            var name = ValidateName(draft.Name, current, id);
            var encrypted = secrets.Protect(password);
            var boundProfiles = current.Select(x => x.HardwareProfileId).OfType<Guid>().ToHashSet();
            change = hardware.SaveForAccount(draft with { Id = Guid.Empty, Name = name }, discovery, boundProfiles);
            return [.. current, new AccountProfile(id, name, characterName.Trim(), change.Saved.Id)
            {
                GameLoginAccount = loginAccount.Trim(),
                ProtectedGameLoginPassword = encrypted
            }];
        }, () =>
        {
            if (change is not null)
                hardware.RollBackAccountHardware(change);
        });
        return id;
    }

    public void SaveSettings(Guid id, string name, string loginAccount, string? newPassword, bool? enableFileLogging = null) =>
        Edit(id, (account, current) => ApplySettings(account, current, name, loginAccount, newPassword, enableFileLogging));

    public void SaveCloudPlan(Guid id, CloudPlanBinding binding, CloudPlanSettings? applyPreferences,
        string? characterName = null, DailyScheduleSettings? schedule = null, PointMouseMovementMode? pointMouseMovement = null)
    {
        Edit(id, (account, _) => ApplySchedule(ApplyCharacterName(account, characterName) with
        {
            CloudPlan = binding,
            PointMouseMovement = pointMouseMovement ?? account.PointMouseMovement
        },
            schedule ?? (applyPreferences is null ? null : applyPreferences.Schedule ?? new DailyScheduleSettings())));
    }

    public void SaveConfiguration(Guid id, string schemeName, AccountAutomationSettings settings, IAccountSchemeStore schemes,
        string? characterName = null, DailyScheduleSettings? schedule = null, PointMouseMovementMode? pointMouseMovement = null)
    {
        var normalizedName = AccountScheme.NormalizeName(schemeName);
        var automation = settings.Normalize();
        var candidate = normalizedName.Length == 0 ? null : new AccountScheme(normalizedName, automation)
        {
            Revision = Guid.NewGuid()
        };
        AccountScheme? previous = null;
        var schemeWritten = false;

        Edit(id, (account, _) =>
        {
            var updated = ApplySchedule(ApplyCharacterName(account, characterName), schedule) with
            {
                SchemeName = normalizedName,
                Automation = automation,
                CloudPlan = null,
                PointMouseMovement = pointMouseMovement ?? account.PointMouseMovement
            };
            if (candidate is not null)
            {
                schemes.Update(existing =>
                {
                    previous = existing.SingleOrDefault(HasCandidateName);
                    return [.. existing.Where(x => !HasCandidateName(x)), candidate];
                });
                schemeWritten = true;
            }
            return updated;
        }, () =>
        {
            if (!schemeWritten || candidate is null)
                return;
            schemes.Update(existing =>
            {
                if (existing.SingleOrDefault(HasCandidateName)?.Revision != candidate.Revision)
                    throw new InvalidOperationException("方案已有其他修改，请核对后重试。");
                var remaining = existing.Where(x => !HasCandidateName(x));
                return previous is null ? remaining.ToArray() : [.. remaining, previous];
            });
        });

        bool HasCandidateName(AccountScheme scheme) => AccountScheme.NameComparer.Equals(scheme.Name, normalizedName);
    }

    private static AccountProfile ApplyCharacterName(AccountProfile account, string? characterName) =>
        characterName is null ? account : account with { CharacterName = characterName.Trim() };

    public void SaveDeviceRole(Guid id, string name, string? characterName,
        HardwareProfile? draft, DmaDeviceList discovery)
    {
        HardwareSetup.HardwareChange? change = null;
        Edit(id, (account, current) =>
        {
            var updated = account with
            {
                Name = ValidateName(name, current, id),
                CharacterName = draft is not null && !string.IsNullOrWhiteSpace(characterName)
                    ? characterName.Trim() : account.CharacterName
            };
            if (draft is not null)
            {
                var boundProfiles = current.Where(x => x.Id != id).Select(x => x.HardwareProfileId).OfType<Guid>().ToHashSet();
                change = hardware.SaveForAccount(draft with
                {
                    Id = account.HardwareProfileId.GetValueOrDefault(),
                    Name = updated.Name
                }, discovery, boundProfiles, allowOfflineSavedDevice: true);
            }
            return updated with { HardwareProfileId = change?.Saved.Id };
        }, () =>
        {
            if (change is not null)
                hardware.RollBackAccountHardware(change);
        });
    }

    public void Bind(Guid id, Guid? hardwareId, string characterName)
    {
        if (hardwareId.HasValue && !ListHardware().Any(item => item.Id == hardwareId))
            throw new InvalidOperationException("硬件配置已不存在，请重新选择。");

        Edit(id, (account, current) =>
        {
            if (hardwareId.HasValue && current.Any(item => item.Id != id && item.HardwareProfileId == hardwareId))
                throw new InvalidOperationException("这份硬件配置已绑定到其他账号。");
            return account with { HardwareProfileId = hardwareId, CharacterName = characterName.Trim() };
        });
    }

    public void SaveSchedule(Guid id, DailyScheduleSettings settings)
    {
        Edit(id, (account, _) => ApplySchedule(account, settings));
    }

    private static AccountProfile ApplySchedule(AccountProfile account, DailyScheduleSettings? schedule)
    {
        if (schedule is null) return account;
        var normalized = schedule.Normalize();
        if (normalized.Enabled && string.IsNullOrWhiteSpace(account.CharacterName))
            throw new InvalidOperationException("启用定时计划前，请先填写游戏角色名。");
        return account with { Schedule = normalized.Enabled ? normalized : null };
    }

    public int Remove(IReadOnlySet<Guid> ids)
    {
        var removed = 0;
        accounts.Update(current =>
        {
            var retained = current.Where(x => !ids.Contains(x.Id)).ToArray();
            removed = current.Count - retained.Length;
            return retained;
        });
        return removed;
    }

    private void Edit(Guid id, Func<AccountProfile, IReadOnlyList<AccountProfile>, AccountProfile> change, Action? rollback = null) =>
        accounts.Update(current =>
        {
            var match = current.SingleOrDefault(item => item.Id == id)
                ?? throw new InvalidOperationException("账号已不存在，请重新载入列表。");
            var updated = change(match, current);
            return current.Select(item => item.Id == id ? updated : item).ToArray();
        }, rollback);

    private AccountProfile ApplySettings(AccountProfile account, IReadOnlyList<AccountProfile> current, string name,
        string loginAccount, string? newPassword, bool? enableFileLogging) => account with
    {
        Name = ValidateName(name, current, account.Id),
        GameLoginAccount = loginAccount.Trim(),
        ProtectedGameLoginPassword = newPassword is null ? account.ProtectedGameLoginPassword : secrets.Protect(newPassword),
        EnableFileLogging = enableFileLogging ?? account.EnableFileLogging
    };

    private static string ValidateName(string name, IReadOnlyList<AccountProfile> current, Guid id)
    {
        var normalized = name.Trim();
        if (normalized.Length == 0)
            throw new ArgumentException("请输入账号名称。");
        if (current.Any(item => item.Id != id && item.Name.Equals(normalized, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("已有同名账号。");
        return normalized;
    }
}
