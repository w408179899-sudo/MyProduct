using Wow.Core.Accounts;
using Wow.Infrastructure.Paths;

namespace Wow.Desktop.Accounts;

internal sealed partial class AccountManagerForm
{
    private readonly Dictionary<Guid, CombatLearningForm> _combatWindows = [];
    private readonly Dictionary<Guid, int> _pendingLaunches = [];
    private Guid? _combatEditorAccountId;

    private void TrackLaunches(IEnumerable<AccountProfile> accounts, int change)
    {
        foreach (var account in accounts)
        {
            var count = _pendingLaunches.GetValueOrDefault(account.Id) + change;
            if (count > 0) _pendingLaunches[account.Id] = count;
            else _pendingLaunches.Remove(account.Id);
        }
    }

    private void OpenCombatLearning()
    {
        if (SelectedAccount is not { } account) return;
        if (_combatWindows.TryGetValue(account.Id, out var existing))
        {
            if (existing.WindowState == FormWindowState.Minimized) existing.WindowState = FormWindowState.Normal;
            existing.Activate();
            return;
        }
        var store = new CombatLearningStore(Path.GetDirectoryName(_workspace.Paths.CampNpcs)!, _workspace.Logger);
        var form = new CombatLearningForm(account.Id, account.Name, store, CharacterClassName,
            () => _workspace.Runtime.Get(account.Id) is { Active: false, ProcessId: null },
            operation => EditCombatLearningAsync(account.Id, operation));
        _combatWindows.Add(account.Id, form);
        form.Disposed += async (_, _) =>
        {
            _combatWindows.Remove(account.Id);
            await store.DisposeAsync();
        };
        form.Show(this);
    }

    // The monitor remains read-only while the worker runs. Only the short write
    // operation reserves this account against manual and scheduled starts.
    private async Task<bool> EditCombatLearningAsync(Guid id, Func<bool> operation)
    {
        var changed = false;
        await RunConfigurationAsync(async token =>
        {
            if (_pendingLaunches.ContainsKey(id) || _workerToggles.Contains(id) ||
                !ProfilesOnScreen().Any(p => p.Id == id)) return;
            _combatEditorAccountId = id;
            try
            {
                await Task.Run(() => _workspace.Runtime.RefreshAsync(id, token), token);
                if (_workspace.Runtime.Get(id) is { Active: false, ProcessId: null } && !_closing)
                    changed = await Task.Run(operation, token);
            }
            finally { _combatEditorAccountId = null; }
        });
        return changed;
    }
}
