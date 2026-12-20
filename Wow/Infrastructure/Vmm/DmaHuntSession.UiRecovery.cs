using Wow.Core.Input;
using Wow.Core.Skills;

namespace Wow.Infrastructure.Vmm;

internal sealed partial class DmaHuntSession
{
    public Task RunStepAsync(Func<CancellationToken, Task> step, CancellationToken token) =>
        stall is null ? step(token) : snapshots.RunHuntStepAsync(step, token,
            input is ITextInput ? ReloadGameUiAsync : null, stall.RequestRecovery, PressRecoveryKeyAsync, stall.Progress);

    private async Task<bool> PressRecoveryKeyAsync(string key, CancellationToken token)
    {
        if (!(await reset.ReleaseAllAsync(token).ConfigureAwait(false)).Success) return false;
        _cameraInput.Clear();
        return (await input.PressKeyAsync(key, Tap, token).ConfigureAwait(false)).Success;
    }

    public async Task RecoverCharacterAsync(SkillGameSession expected, CancellationToken token)
    {
        if (stall is null || stall.Progress.ReloadSent || input is not ITextInput || snapshots.HasPendingTrade()) return;
        try
        {
            await snapshots.RecoverHuntReadAsync(expected, stall.Progress.StalledRead, ReloadGameUiAsync, token).ConfigureAwait(false);
        }
        catch (Exception error) when (!token.IsCancellationRequested &&
            error is IOException or InvalidOperationException or TimeoutException)
        {
            logger?.Warn("hunt.character_recovery.failed", new Dictionary<string, object?> { ["reason"] = error.Message });
        }
    }

    private async Task<bool> ReloadGameUiAsync(Func<CancellationToken, Task<bool>> verifyChat, CancellationToken token)
    {
        if (input is not ITextInput textInput || !(await reset.ReleaseAllAsync(token).ConfigureAwait(false)).Success) return false;
        _cameraInput.Clear();

        token.ThrowIfCancellationRequested();
        await input.PressKeyAsync("Enter", Tap, token).ConfigureAwait(false);
        if (!await verifyChat(token).ConfigureAwait(false)) return false;
        var text = await textInput.TypeTextAsync("/reload", token).ConfigureAwait(false);
        if (!await verifyChat(token).ConfigureAwait(false)) return false;
        if (!text.Success)
        {
            await input.PressKeyAsync("Escape", Tap, token).ConfigureAwait(false);
            return false;
        }

        token.ThrowIfCancellationRequested();
        // An unacknowledged submit can still reload the UI. Verify the result before any further input.
        stall?.Progress.ReloadSubmitted();
        try { await input.PressKeyAsync("Enter", Tap, token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (token.IsCancellationRequested && stall is not null)
        {
            // Continue confirmation on an input deadline. A manual stop also cancels the outer wait.
        }
        return true;
    }
}
