using Wow.Core.Input;

namespace Wow.Infrastructure.Vmm;

internal sealed partial class DmaHuntSession
{
    public Task RunStepAsync(Func<CancellationToken, Task> step, CancellationToken token) =>
        stall is null || input is not ITextInput ? step(token) :
            snapshots.RunHuntStepAsync(step, (verify, cancel) => ReloadGameUiAsync(verify, cancel),
                () => stall.Progress.ReloadSent, token);

    internal Task ReloadIdleAsync(CancellationToken token) =>
        _lastActionObservation is { } current
            ? snapshots.RecoverIdleAsync(current.Value, (verify, cancel) => ReloadGameUiAsync(verify, cancel), token)
            : Task.CompletedTask;

    private async Task<bool> ReloadGameUiAsync(Func<CancellationToken, Task<bool>> verifyChat, CancellationToken token,
        Action? onSubmit = null)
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
        onSubmit?.Invoke();
        stall?.Progress.ReloadSubmitted();
        try { await input.PressKeyAsync("Enter", Tap, token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (token.IsCancellationRequested && stall is not null)
        {
            // Continue confirmation on an input deadline. A manual stop also cancels the outer wait.
        }
        return true;
    }
}
