using Wow.Core.Paths;
using Wow.Desktop.Shared;
using Wow.Infrastructure.Shell;

namespace Wow.Desktop.Accounts;

internal sealed partial class RouteSettingsEditor
{
    private readonly Func<CancellationToken, Task<RoutePosition>>? _readPosition;
    private readonly Func<decimal> _spacing;
    private readonly ISharedRouteStore? _routes;
    private readonly string? _routesFolder;
    private readonly Button _readCurrent;
    private readonly Button _appendCurrent;
    private readonly Button _cancelRead;
    private readonly Label _status = new()
    {
        Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleRight, Margin = new Padding(3, 0, 3, 0), AutoEllipsis = true
    };
    private readonly ComboBox _library = new() { Width = 173, DropDownStyle = ComboBoxStyle.DropDownList, DisplayMember = nameof(SharedRoute.Name) };
    private Button? _saveRoute;
    private Button? _more;
    private SharedRoute? _loadedRoute;
    private SharedRoute? _savedDraft;
    private CancellationTokenSource? _positionRead;
    private bool _fillingLibrary;
    public bool IsEditingLibrary { get; private set; }
    public bool HasUnsavedDraft => _routes is not null && HasDraftChanges();
    public event EventHandler? LibraryEditFinished;

    public bool IsReading => _positionRead is not null;

    public void CancelPositionRead() => _positionRead?.Cancel();

    public void MarkDraftSaved() => _savedDraft = Draft();

    public async Task<bool> ResolveDraftAsync()
    {
        if (!HasUnsavedDraft) return true;
        var choice = ThemedMessage.Show(this, $"路径「{_routeName.Text}」有未保存修改。选择「是」保存后继续，选择「否」放弃修改。",
            "保存路径修改", MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question);
        if (choice == DialogResult.No) return true;
        if (choice != DialogResult.Yes || IsReading || IsEditingLibrary) return false;
        await EditLibraryAsync(SaveRouteAsync);
        return !HasDraftChanges();
    }

    public void RefreshLibrary()
    {
        if (_routes is null) return;
        TryEdit(() => FillLibrary(_routes.Load(), _loadedRoute?.Name));
    }

    private async Task CapturePositionAsync(bool append)
    {
        if (_readPosition is null || IsReading || IsExecuting || (!append && SelectedIndex < 0)) return;
        using var request = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        _positionRead = request;
        UpdateActionState();
        _status.Text = "正在读取当前位置…";
        try
        {
            var position = await _readPosition(request.Token);
            request.Token.ThrowIfCancellationRequested();
            if (IsDisposed || Disposing) return;
            if (!_buffer.AcceptsMap(position.MapId))
            {
                _status.Text = "当前地图与路径不一致，已停止本次录点。";
                return;
            }

            if (!append)
            {
                SetInputValue(_x, position.Point.X);
                SetInputValue(_y, position.Point.Y);
                SetInputValue(_z, position.Point.Z);
                _status.Text = "已读取当前位置，请选择替换、前插入或后插入。";
                return;
            }

            var selection = SelectedIndex;
            if (_buffer.Append(position, _spacing(), selection, out var distance) == RecordPointResult.Added)
                CommitPointEdit(_buffer.Points.Count - 1, "手动录点成功。");
            else
            {
                RefreshPoints(selection);
                _status.Text = $"与末点相距 {distance:F2} 米，低于最小录制距离，已跳过。";
            }
        }
        catch (OperationCanceledException) { if (!IsDisposed) _status.Text = "读取已取消或超时，请重试。"; }
        catch (Exception error) when (AccountEditDialogs.IsSetupError(error))
        {
            if (!IsDisposed) _status.Text = error.Message;
        }
        finally
        {
            _positionRead = null;
            if (!IsDisposed && !Disposing) UpdateActionState();
        }
    }

    private void UpdateActionState()
    {
        var idle = !IsReading && !IsExecuting && !IsEditingLibrary;
        var selected = idle && SelectedIndex >= 0;
        _grid.Enabled = _x.Enabled = _y.Enabled = _z.Enabled = _routeName.Enabled = idle;
        _loop.Enabled = _reverseAtEnd.Enabled = _stopOnDeath.Enabled = _bindStationaryRadius.Enabled = _clearThreatRadius.Enabled = idle;
        _stationaryRadius.Enabled = idle && _bindStationaryRadius.Checked;
        _replacePoint.Enabled = _insertPoint.Enabled = _insertBefore.Enabled = _deletePoint.Enabled = selected;
        _undo.Enabled = idle && _buffer.CanUndo;
        _addPoint.Enabled = idle;
        _readCurrent.Enabled = selected && _readPosition is not null;
        _appendCurrent.Enabled = idle && _readPosition is not null;
        _cancelRead.Enabled = IsReading;
        _execute.Enabled = IsExecuting ? !_execution!.IsCancellationRequested
            : idle && _runRoute is not null && _buffer.Points.Count > 0;
        _library.Enabled = idle;
        if (_saveRoute is not null) _saveRoute.Enabled = idle;
        if (_more is not null) _more.Enabled = idle;
    }

    private Control CreateLibraryRow(string prefix)
    {
        _library.Name = prefix + "SharedRoutes";
        _library.SelectedIndexChanged += async (_, _) =>
        {
            if (_fillingLibrary || IsReading || IsEditingLibrary || _library.SelectedItem is not SharedRoute route) return;
            if (await ResolveDraftAsync()) await EditLibraryAsync(() => LoadRouteAsync(route));
            else RefreshLibrary();
        };
        _saveRoute = ActionButton(prefix + "SaveRoute", "保存路径", async (_, _) => await EditLibraryAsync(SaveRouteAsync));
        _more = ActionButton(prefix + "MoreRouteActions", "更多操作 ▾", (_, _) =>
            _more!.ContextMenuStrip?.Show(_more, new Point(0, _more.Height)));
        var menu = DesktopTheme.Menu();
        _more.ContextMenuStrip = menu;
        _more.Disposed += (_, _) => menu.Dispose();
        menu.Items.Add("清空当前坐标", null, (_, _) => ClearPoints());
        menu.Items.Add("删除已保存路径", null, async (_, _) => await EditLibraryAsync(DeleteRouteAsync));
        var folder = ActionButton(prefix + "OpenRoutesFolder", "打开路径文件夹", (_, _) => TryEdit(() =>
        {
            Directory.CreateDirectory(_routesFolder!);
            var result = new WindowsFolderLauncher().Open(_routesFolder!);
            if (!result.Success) throw new InvalidOperationException(result.Error);
        }));
        folder.Visible = _routesFolder is not null;
        var label = FieldLabel("共享路径");
        label.AutoSize = false;
        label.Width = 69;
        label.TextAlign = ContentAlignment.MiddleLeft;
        return Toolbar(label, _library, _saveRoute, folder, _more);
    }

    private SharedRoute Draft() => new(_routeName.Text.Trim(), _buffer.MapId, _buffer.Points.ToArray(),
        _bindStationaryRadius.Checked ? _stationaryRadius.Value : null);

    private bool HasDraftChanges()
    {
        var current = Draft();
        return _savedDraft is { } saved
            ? current.Name != saved.Name || current.MapId != saved.MapId ||
                current.BoundStationaryRadius != saved.BoundStationaryRadius || !current.Points.SequenceEqual(saved.Points)
            : current.Points.Length > 0;
    }

    private async Task SaveRouteAsync()
    {
        if (IsReading || _routes is null) return;
        var draft = Draft();
        var loaded = _loadedRoute;
        _status.Text = "正在保存路径…";
        var saved = await Task.Run(() => _routes.Save(draft, loaded));
        _loadedRoute = saved;
        _routeName.Text = saved.Name;
        ApplyRadius(saved);
        MarkDraftSaved();
        RoutesChanged?.Invoke(this, EventArgs.Empty);
        _status.Text = $"已保存路径「{saved.Name}」。";
    }

    private async Task LoadRouteAsync(SharedRoute selection)
    {
        _status.Text = "正在加载路径…";
        var route = await Task.Run(() => _routes!.Load().SingleOrDefault(item => item.Name.Equals(selection.Name, StringComparison.OrdinalIgnoreCase)))
            ?? throw new InvalidOperationException("所选路径已删除，请重新选择。");
        _loadedRoute = route;
        _routeName.Text = route.Name;
        _buffer.Load(route.Points, route.MapId);
        ApplyRadius(route);
        MarkDraftSaved();
        CommitPointEdit(route.Points.Length == 0 ? -1 : 0, $"已加载路径「{route.Name}」。");
        RefreshLibrary();
    }

    private void ApplyRadius(SharedRoute route)
    {
        _bindStationaryRadius.Checked = route.BoundStationaryRadius.HasValue;
        if (route.BoundStationaryRadius is decimal radius) _stationaryRadius.Value = radius;
    }

    private void ClearPoints()
    {
        if (IsReading || _buffer.Points.Count == 0) return;
        if (ThemedMessage.Show(this, "清空当前路径的全部坐标？可以撤销恢复。", "清空路径",
            MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
        _buffer.Clear(SelectedIndex);
        CommitPointEdit(-1, "路径点已清空。");
    }

    private async Task DeleteRouteAsync()
    {
        var name = _loadedRoute?.Name;
        if (IsReading || _routes is null || name is null) return;
        if (ThemedMessage.Show(this, $"删除共享路径「{name}」？", "删除路径",
            MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
        _status.Text = "正在删除路径…";
        if (!await Task.Run(() => _routes.Delete(name))) throw new InvalidOperationException("路径已删除。");
        _loadedRoute = _savedDraft = null;
        RoutesChanged?.Invoke(this, EventArgs.Empty);
        _status.Text = "共享路径已删除，当前坐标仍在编辑器中。";
    }

    private void FillLibrary(IReadOnlyList<SharedRoute> routes, string? selected)
    {
        _fillingLibrary = true;
        try
        {
            _library.Items.Clear();
            _library.Items.AddRange(routes.Cast<object>().ToArray());
            _library.SelectedItem = routes.FirstOrDefault(item => string.Equals(item.Name, selected, StringComparison.OrdinalIgnoreCase));
        }
        finally { _fillingLibrary = false; }
    }

    private void TryEdit(Action edit)
    {
        try { edit(); }
        catch (Exception error) when (AccountEditDialogs.IsSetupError(error)) { _status.Text = error.Message; }
    }

    private async Task EditLibraryAsync(Func<Task> edit)
    {
        if (IsEditingLibrary || IsReading || IsExecuting) return;
        IsEditingLibrary = true;
        UpdateActionState();
        try { await edit(); }
        catch (Exception error) when (AccountEditDialogs.IsSetupError(error)) { _status.Text = error.Message; }
        finally
        {
            IsEditingLibrary = false;
            if (!IsDisposed)
            {
                UpdateActionState();
                LibraryEditFinished?.Invoke(this, EventArgs.Empty);
            }
        }
    }

    public event EventHandler? RoutesChanged;
}
