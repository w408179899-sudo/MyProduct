using System.Diagnostics;
using System.Threading.Channels;
using Wow.Core.Diagnostics;
using Wow.Core.Hunting;
using Wow.Core.Paths;

namespace Wow.Infrastructure.Paths;

// One consumer per worker. File locks and observations are shared by the configuration directory.
internal sealed class RadarNpcCollector : IAsyncDisposable
{
    private readonly Func<long> _ticks;
    private readonly string _file;
    private readonly IAppLogger _log;
    private readonly Channel<CampNpc> _pending = Channel.CreateBounded<CampNpc>(256);
    private readonly Task _writer;
    private Task _idleWrite = Task.CompletedTask;
    private long _nextCheck;
    private long _lastIdle;
    private long _idleSince;
    private RoutePosition? _anchor;
    private string? _skip;
    private CampNpc? _last;
    private long _lastQueued;

    internal RadarNpcCollector(string file, IAppLogger log, Func<long>? ticks = null)
    {
        _ticks = ticks ?? (() => Environment.TickCount64);
        _file = file;
        _log = log;
        _writer = DrainAsync();
    }

    internal static string IdleOption(string file) => file + ".idle";
    internal static string PassiveOff(string file) => file + ".passive-off";

    internal void Offer(CampNpc site)
    {
        var now = _ticks();
        if (site == _last && now - _lastQueued < 60000) return;
        if (_pending.Writer.TryWrite(site))
        {
            _last = site;
            _lastQueued = now;
        }
    }

    private async Task DrainAsync()
    {
        while (await _pending.Reader.WaitToReadAsync().ConfigureAwait(false))
        {
            var items = new Dictionary<(uint, Guid), CampNpc>();
            while (_pending.Reader.TryRead(out var site)) items[(site.MapId, site.ObjectId)] = site;
            try
            {
                if (!File.Exists(PassiveOff(_file))) Save(_file, items.Values.ToArray(), _log, "published");
            }
            catch (Exception error) { _log.Error("radar.npc.save_failed", error); }
        }
    }

    internal static CampNpcSaveResult Save(string file, IReadOnlyList<CampNpc> npcs, IAppLogger log, string source, string? origin = null)
    {
        var watch = Stopwatch.StartNew();
        CampNpcSaveResult result;
        try
        {
            result = new RadarNpcDatabase(file, log).Save(npcs, DateTimeOffset.UtcNow, origin, source != "published");
        }
        catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or System.Text.Json.JsonException)
        {
            log.Error("radar.npc.database_failed", ex);
            throw new IOException("共享 NPC 资料读写失败，请检查配置目录下的 camp-npcs.db。", ex);
        }
        log.Info("radar.npc.merged", new Dictionary<string, object?> {
            ["source"] = source, ["map"] = npcs.FirstOrDefault()?.MapId, ["found"] = result.Found,
            ["auction"] = npcs.Count(n => n.Services.HasFlag(CampNpcServices.Auction)),
            ["flight"] = npcs.Count(n => n.Services.HasFlag(CampNpcServices.Flight)),
            ["added"] = result.Added, ["updated"] = result.Updated,
            ["unchanged"] = result.Found - result.Added - result.Updated, ["elapsedMs"] = watch.ElapsedMilliseconds });
        return result;
    }

    internal async Task IdleAsync(HuntWorld frame, Func<CancellationToken, Task<CampNpcSurvey>> scan, CancellationToken token)
    {
        var now = _ticks();
        var position = frame.Position;
        if (frame.Life != HuntLife.Alive || frame.OnTaxi == true || frame.PlayerCastingOrChanneling ||
            frame.Target.Id != Guid.Empty || frame.LocalPets.Any(p => p.InCombat))
        {
            _anchor = null;
            return;
        }
        if (_anchor is null || _anchor.MapId != position.MapId || now - _lastIdle > 1000 ||
            PathRecordingBuffer.Distance(_anchor.Point, position.Point) > .4)
        {
            _anchor = position;
            _idleSince = now;
        }
        _lastIdle = now;
        if (now - _idleSince < 3000 || now < _nextCheck) return;
        _nextCheck = now + 10000;
        if (!_idleWrite.IsCompleted) { Skip("saving"); return; }
        if (!File.Exists(IdleOption(_file))) { Skip("disabled"); return; }
        var p = position.Point;
        var key = RadarNpcDatabase.Block(position.MapId, p);
        var directory = _file + ".observed-" + WowNavigationMaps.DataBuild.Revision;
        var watch = Stopwatch.StartNew();
        try
        {
            Directory.CreateDirectory(directory);
            var gate = Path.Combine(directory, "scan.lock");
            using var lease = new FileStream(gate, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            if (new RadarNpcDatabase(_file, _log).Observed(key)) { Skip("observed"); return; }
            if (lease.Length == 8 && DateTime.UtcNow.Ticks - ReadTicks(lease)
                < TimeSpan.TicksPerMinute) { Skip("cooldown"); return; }
            lease.Position = 0;
            lease.Write(BitConverter.GetBytes(DateTime.UtcNow.Ticks));
            lease.Flush();
            _skip = null;
            _nextCheck = now + 60000;
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
            limit.CancelAfter(1000);
            var survey = await scan(limit.Token).ConfigureAwait(false);
            if (survey.Session != frame.Session) { Skip("session_changed"); return; }
            _log.Info("radar.npc.scanned", new Dictionary<string, object?> {
                ["block"] = key, ["found"] = survey.Npcs.Length, ["elapsedMs"] = watch.ElapsedMilliseconds });
            // The shared cooldown covers the write. Never hold up the next hunt tick for the disk commit.
            _idleWrite = Task.Run(() =>
            {
                try { Save(_file, survey.Npcs, _log, "idle", key); }
                catch (Exception error) { _log.Error("radar.npc.save_failed", error); }
            });
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { Skip("timeout"); }
        catch (IOException ex) when ((ex.HResult & 0xffff) == 32) { Skip("busy"); }
        catch (Exception ex) when (ex is not OperationCanceledException) { _log.Error("radar.npc.scan_failed", ex); }

        void Skip(string reason)
        {
            if (_skip == reason) return;
            _skip = reason;
            _log.Info("radar.npc.skipped", new Dictionary<string, object?> { ["reason"] = reason, ["map"] = position.MapId });
        }
    }

    private static long ReadTicks(Stream lease)
    {
        Span<byte> bytes = stackalloc byte[8];
        lease.ReadExactly(bytes);
        return BitConverter.ToInt64(bytes);
    }

    public async ValueTask DisposeAsync()
    {
        _pending.Writer.TryComplete();
        await Task.WhenAll(_writer, _idleWrite).ConfigureAwait(false);
    }
}
