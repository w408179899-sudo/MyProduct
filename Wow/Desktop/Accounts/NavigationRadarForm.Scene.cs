using Wow.Core.Localization;
using Wow.Core.Radar;

namespace Wow.Desktop.Accounts;

internal sealed partial class NavigationRadarForm
{
    private readonly System.Windows.Forms.Timer _sceneRefresh = new() { Interval = 220 };
    private CancellationTokenSource? _sceneLoad;
    private RadarSceneView? _scenePending;
    private RadarSceneView? _sceneLoaded;

    private RadarSceneView? CurrentSceneView()
    {
        if (Disposing || IsDisposed || !CanScan || _map is not { } map || !_browsing && _position is null) return null;
        var bounds = _canvas.SceneBounds;
        return bounds.Width > 0 && bounds.Height > 0 ? new(map.MapId, _floor.Value, bounds, map.Doors) : null;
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
            _canvas.SceneStatus = "";
        }
        else if (_canvas.Scene is { } shown && _sceneLoaded?.Covers(view) == true)
        {
            StopSceneRefresh();
            ShowSceneStatus(shown);
        }
        else if (_viewportCache.FindScene(_radarSource, view) is { } cached)
        {
            StopSceneRefresh();
            _hits++;
            ApplyScene(cached.View, cached.Scene);
        }
        else
        {
            if (_sceneLoad is { IsCancellationRequested: false } && _scenePending?.Covers(view) == true) return;
            _sceneLoad?.Cancel();
            _sceneRefresh.Start();
            _canvas.SceneStatus = UiText.Get("正在加载当前视野碰撞与可走区域…");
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
        if (CurrentSceneView() is not { } visible ||
            _canvas.Scene is not null && _sceneLoaded?.Covers(visible) == true) return;
        var position = _position ?? new Wow.Core.Paths.RoutePosition(visible.MapId,
            new((decimal)(visible.Bounds.MinX + visible.Bounds.MaxX) / 2,
                (decimal)(visible.Bounds.MinY + visible.Bounds.MaxY) / 2, visible.Floor), DateTimeOffset.UnixEpoch);
        var margin = visible.Bounds.WithMargin();
        var area = visible with { Bounds = margin.OverviewStep == visible.Bounds.OverviewStep ? margin : visible.Bounds };
        using var load = new CancellationTokenSource();
        _sceneLoad = load;
        _scenePending = area;
        var watch = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            var scene = await _inspect!(_clientDirectory, position, area.Floor, null, area.Doors, area.Bounds, load.Token);
            if (load.IsCancellationRequested || scene.MapId != area.MapId || CurrentSceneView() is not { } current ||
                !area.Covers(current)) return;
            _viewportCache.Remember(_radarSource, area, scene);
            ApplyScene(area, scene);
            _loads++;
            _totalLoadMs += watch.ElapsedMilliseconds;
            if (_loads == 1 || watch.ElapsedMilliseconds > 1500)
                _log.Info("radar.scene.loaded", new Dictionary<string, object?> {
                    ["map"] = scene.MapId, ["floor"] = area.Floor, ["polygons"] = scene.Polygons.Length,
                    ["underground"] = scene.Polygons.Count(p => p.Underground),
                    ["transitions"] = scene.Polygons.Count(p => p.Transition),
                    ["collision"] = scene.Collision.Length, ["elapsedMs"] = watch.ElapsedMilliseconds });
        }
        catch (OperationCanceledException) when (load.IsCancellationRequested) { _canceled++; }
        catch (Exception error) when (AccountEditDialogs.IsSetupError(error))
        {
            _failures++;
            _log.Error("radar.scene.failed", error);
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

    private void ApplyScene(RadarSceneView area, RadarScene scene)
    {
        _sceneLoaded = area;
        _canvas.Scene = scene;
        if (_selectedCandidate is { } selected && !scene.Candidates.Contains(selected))
        {
            _selectedCandidate = null;
            _canvas.SelectedCandidate = null;
        }
        ShowSceneStatus(scene);
    }

    private void ShowSceneStatus(RadarScene scene) => _canvas.SceneStatus = scene.Overview is null && scene.Polygons.Length == 0 && scene.Collision.Length == 0
        ? UiText.Get("当前视野在所选楼层没有可走区域或碰撞。") : "";
}
