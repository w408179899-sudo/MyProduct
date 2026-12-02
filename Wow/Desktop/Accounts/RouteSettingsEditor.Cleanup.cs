using Wow.Core.Localization;
using Wow.Core.Paths;

namespace Wow.Desktop.Accounts;

internal sealed partial class RouteSettingsEditor
{
    private readonly bool _isCleanup;
    private readonly Func<CancellationToken, Task<CleanupNpcBinding?>>? _readCleanupNpc;
    private CleanupNpcBinding? _cleanupNpc;
    private TextBox? _cleanupNpcName;
    private Button? _bindCleanupNpc;
    private Button? _clearCleanupNpc;

    private uint? RouteMap => _buffer.MapId ?? _cleanupNpc?.MapId;

    private Control CreateCleanupNpcRow(string prefix)
    {
        _cleanupNpcName = new TextBox { Name = prefix + "Npc", ReadOnly = true, Width = 210 };
        _bindCleanupNpc = ActionButton(prefix + "BindNpc", UiText.Get("绑定当前 NPC"), async (_, _) => await BindCleanupNpcAsync());
        _clearCleanupNpc = ActionButton(prefix + "ClearNpc", UiText.Get("解除绑定"), (_, _) =>
        {
            SetCleanupNpc(null);
            CommitPointEdit(SelectedIndex, UiText.Get("已解除 NPC 绑定。"));
        });
        return Toolbar(FieldLabel(UiText.Get("清包 NPC")), _cleanupNpcName, _bindCleanupNpc, _clearCleanupNpc);
    }

    private void SetCleanupNpc(CleanupNpcBinding? npc)
    {
        _cleanupNpc = _isCleanup ? npc : null;
        if (_cleanupNpcName is not null) _cleanupNpcName.Text = _cleanupNpc?.Name ?? UiText.Get("未绑定");
    }

    private async Task BindCleanupNpcAsync()
    {
        if (_readCleanupNpc is null || IsReading || IsExecuting || IsEditingLibrary) return;
        using var request = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        _positionRead = request;
        UpdateActionState();
        _status.Text = UiText.Get("正在读取游戏中选中的 NPC…");
        try
        {
            var npc = await _readCleanupNpc(request.Token);
            request.Token.ThrowIfCancellationRequested();
            if (IsDisposed || Disposing) return;
            if (npc is not { SellsGoods: true })
                _status.Text = UiText.Get("请在游戏中选中一位商人，再点绑定。");
            else if (!_buffer.AcceptsMap(npc.MapId))
                _status.Text = UiText.Get("该 NPC 与当前路径的地图不同。");
            else
            {
                SetCleanupNpc(npc);
                CommitPointEdit(SelectedIndex, UiText.Format("已绑定「{0}」，请保存路径。", npc.Name));
            }
        }
        catch (OperationCanceledException) { if (!IsDisposed) _status.Text = UiText.Get("读取已取消或超时，请重试。"); }
        catch (Exception error) when (AccountEditDialogs.IsSetupError(error))
        {
            if (!IsDisposed) _status.Text = UiText.Get(error.Message);
        }
        finally
        {
            _positionRead = null;
            if (!IsDisposed && !Disposing) UpdateActionState();
        }
    }
}
