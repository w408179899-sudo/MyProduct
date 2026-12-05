using Wow.Core.Localization;
using Wow.Core.Radar;

namespace Wow.Desktop.Accounts;

internal sealed partial class NavigationRadarForm
{
    private readonly System.Windows.Forms.Timer _sceneRefresh = new() { Interval = 220 };
    private CancellationTokenSource? _sceneLoad;
    private SceneView? _scenePending;
    private SceneView? _sceneLoaded;

    private SceneView? CurrentSceneView()
    {
        if (Disposing || IsDisposed || !CanScan || _map is not { } map || _position is null) return null;
        var view = _canvas.VisibleTerrain;
        return view.Bounds.CanScanScene ? new(map.MapId, _floor.Value, view.Bounds, map.Doors) : null;
    }

    private void QueueSceneRefresh()
    {
        if (Disposing || IsDisposed) return;
        if (CurrentSceneView() is not { } view)
        {
            StopSceneRefresh();
            _canvas.Scene = null;
            _selectedCandidate = null;
            _canvas.SelectedCandidate = null;
            _canvas.SceneStatus = CanScan && _map is not null ? UiText.Get("放大地图查看碰撞与可走区域。") : "";
        }
        else if (_canvas.Scene is null || _sceneLoaded?.Covers(view) != true)
        {
            if (_sceneLoad is { IsCancellationRequested: false } && _scenePending?.Covers(view) == true) return;
            _sceneLoad?.Cancel();
            _sceneRefresh.Start();
            _canvas.SceneStatus = UiText.Get("正在加载当前视野碰撞与可走区域…");
        }
        else
        {
            StopSceneRefresh();
            ShowSceneStatus(_canvas.Scene);
        }
        UpdateTerrainControls();
    }

    private void StopSceneRefresh()
    {
        _sceneRefresh.Stop();
        _sceneLoad?.Cancel();
    }

    private async Task LoadSceneAsync()
    {
        if (_sceneLoad is not null) return;
        _sceneRefresh.Stop();
        if (CurrentSceneView() is not { } visible || _position is not { } position ||
            _canvas.Scene is not null && _sceneLoaded?.Covers(visible) == true) return;
        var margin = visible.Bounds.WithMargin();
        var area = visible with { Bounds = margin.CanScanScene ? margin : visible.Bounds };
        using var load = new CancellationTokenSource();
        _sceneLoad = load;
        _scenePending = area;
        try
        {
            var scene = await _inspect!(_clientDirectory, position, area.Floor, null, area.Doors, area.Bounds, load.Token);
            if (load.IsCancellationRequested || scene.MapId != area.MapId || CurrentSceneView() is not { } current ||
                !area.Covers(current)) return;
            _sceneLoaded = area;
            _canvas.Scene = scene;
            ShowSceneStatus(scene);
            if (_selectedCandidate is { } selected && !scene.Candidates.Contains(selected)) _selectedCandidate = null;
        }
        catch (OperationCanceledException) when (load.IsCancellationRequested) { }
        catch (Exception error) when (AccountEditDialogs.IsSetupError(error))
        {
            if (!IsDisposed && !load.IsCancellationRequested)
                _canvas.SceneStatus = UiText.Format("读取当前视野碰撞失败：{0}", UiText.Get(error.Message));
        }
        finally
        {
            _sceneLoad = null;
            _scenePending = null;
            if (!IsDisposed) UpdateControls();
        }
    }

    private void ShowSceneStatus(RadarScene scene) => _canvas.SceneStatus = scene.Polygons.Length == 0 && scene.Collision.Length == 0
        ? UiText.Get("当前视野在所选楼层没有可走区域或碰撞。") : "";

    private readonly record struct SceneView(uint MapId, decimal Floor, RadarBounds Bounds, RadarDoor[] Doors)
    {
        internal bool Covers(SceneView view) => MapId == view.MapId && Floor == view.Floor && Bounds.Contains(view.Bounds) &&
            Doors.AsSpan().SequenceEqual(view.Doors);
    }
}
