using System.Text.Json;
using Wow.Application.Input;
using Wow.Core.Diagnostics;
using Wow.Core.Hunting;
using Wow.Core.Input;
using Wow.Core.Paths;
using Wow.Infrastructure.Accounts;
using Wow.Infrastructure.Config;
using Wow.Infrastructure.Hardware;
using Wow.Infrastructure.Input;
using Wow.Infrastructure.Vmm;
using Wow.Updater;

if (args.Length is not (2 or 6) || args.Length == 6 && args[2] != "--survey")
{
    Console.Error.WriteLine("TaxiSurvey <installRoot> <account> [--survey <pid> <playerGuid> <entry>]");
    return 1;
}
var execute = args.Length == 6;
var root = Path.GetFullPath(args[0]);
var product = ProductConfiguration.Load(root);
var paths = new WowServiceEnvironment().ResolvePaths(root, product);
var account = new JsonAccountProfileStore(paths.Accounts).Load().Single(row => row.Name == args[1]);
var hardware = new JsonHardwareProfileStore(paths.Hardware).Load().Single(row => row.Id == account.HardwareProfileId);
var guard = product.HonorRoadhogHardwareLocks ? new DeviceProbeGuard() :
    new DeviceProbeGuard(Path.Combine(paths.Root, "device-leases.json"), sharedRoadhogLocks: false);
using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(90));
var log = new InMemoryAppLogger();
try
{
    return await guard.UseDmaLeaseAsync(hardware, root, ct => execute
        ? guard.UseKmBoxExclusiveAsync(hardware.KmBox, Run, ct) : Run(ct), deadline.Token);
}
finally
{
    foreach (var e in log.Entries.Where(e => e.EventName == "skill.snapshot.taxi_map"))
        Print(new { scan = e.Fields });
}

static void Print(object row) => Console.WriteLine(JsonSerializer.Serialize(row));

async Task<int> Run(CancellationToken ct)
{
    using var vmm = new WowReadOnlyVmm(hardware.DmaReadEndpoint);
    using var snapshots = new WowSkillSnapshotProvider(new WowSkillReader(vmm), log);
    using var scope = snapshots.BeginAutomation();
    var who = await snapshots.ReadCharacterAsync(ct);
    var start = await snapshots.ReadWorldAsync(ct);
    var session = start.Session;
    var initial = await snapshots.ReadTaxiWindowAsync(ct);
    Print(new { at = DateTimeOffset.Now, account.Name, character = who.Name, session.ProcessId, session.Player,
        session.Map, start.Position.Point, start.Life, start.OnTaxi, initial.MapOpen, initial.GossipOpen,
        initial.Blocked, initial.Cursor.Bounds, layout = WowClientOffsets.Current.SourceBuild });
    if (!execute) return 0;
    if (session.ProcessId != uint.Parse(args[3]) || session.Player != Guid.Parse(args[4]) ||
        who.Session != session || !Valid(initial) || initial.MapOpen || initial.GossipOpen) return 2;
    var station = TaxiStation.Catalog.Single(s => s.EntryId == uint.Parse(args[5]) && s.MapId == session.Map);
    bool Valid(TaxiWindow ui) => ui.Session == session && !ui.Blocked &&
        ui.Cursor.Bounds == new Rectangle(0, 0, 1280, 720);
    Task<bool> Safe(HuntWorld w, CancellationToken _) => Task.FromResult(w.Session == session &&
        w.Life == HuntLife.Alive && w.OnTaxi == false && PathRecordingBuffer.Distance(w.Position.Point, station.Master) <= 3);
    if (!await Safe(start, ct)) return 3;
    var address = hardware.KmBox;
    using var input = new KmBoxNetKeyboardInput(new KmBoxNetKeyboardInputOptions
        { IpAddress = address.IpAddress, Port = address.Port, Mac = address.Mac });
    var result = await input.ConnectAsync(ct);
    if (!result.Success) throw new IOException(result.Error);
    var tap = TimeSpan.FromMilliseconds(60);
    var opened = false;
    try
    {
        var game = new DmaHuntSession(snapshots, input, input, cameraCalibration: account.Automation.CameraCalibration,
            logger: log, pointMouseMovement: account.PointMouseMovement);
        if (await game.FaceAsync(start, station.Master, Safe, ct, precise: true) != HuntMove.Arrived ||
            !await Safe(await snapshots.ReadWorldAsync(ct), ct)) return 4;
        var sent = await snapshots.DispatchTaxiInteractionAsync(async cancel =>
        {
            var pressed = await input.PressKeyAsync(HuntWorld.InteractionKey, tap, cancel);
            if (!pressed.Success) throw new IOException(pressed.Error);
        }, ct);
        opened = true;
        async Task<TaxiWindow> Next()
        {
            var ui = await snapshots.ReadTaxiWindowAfterAsync(session, sent, ct);
            if (ui == null || !Valid(ui)) throw new IOException("Window/session changed");
            return ui;
        }
        async Task Move(Rectangle bounds, Func<TaxiWindow, bool> verify)
        {
            if (!await Safe(await snapshots.ReadWorldAsync(ct), ct)) throw new IOException("Left station");
            var mover = new FeedbackMouseMover(input, async cancel =>
            {
                var ui = await snapshots.ReadTaxiWindowAsync(cancel);
                return Valid(ui) && verify(ui) ? ui.Cursor : throw new IOException("Target changed");
            }, confirmationTimeout: TimeSpan.FromSeconds(6), movementMode: account.PointMouseMovement);
            await mover.MoveIntoAsync(bounds, TimeSpan.FromSeconds(6), ct);
            sent = await snapshots.DispatchTaxiInteractionAsync(_ => Task.CompletedTask, ct);
        }
        var clickedService = false;
        var window = await Next();
        for (int i = 0; i < 60 && !window.MapOpen; ++i)
        {
            if (!clickedService && window.GossipOpen && window.Service is { } service)
            {
                bool Gossip(TaxiWindow ui) => ui.GossipOpen && !ui.MapOpen && ui.Service == service;
                await Move(service.Bounds, Gossip);
                // Only the dialogue service can receive a click. No ticket selection.
                clickedService = await snapshots.TryTaxiInputAsync(session, station,
                    ui => Valid(ui) && Gossip(ui) && service.Bounds.Contains(ui.Cursor.Position), async cancel =>
                    {
                        try
                        {
                            if (!(await input.MouseDownAsync(InputMouseButton.Left, cancel)).Success)
                                throw new IOException("Service click failed");
                            await Task.Delay(tap, cancel);
                        }
                        finally
                        {
                            using var release = new CancellationTokenSource(2000);
                            await input.MouseUpAsync(InputMouseButton.Left, release.Token);
                        }
                    }, ct);
                if (!clickedService) return 5;
            }
            await Task.Delay(90, ct);
            window = await Next();
        }
        if (!window.MapOpen) return 6;
        await Task.Delay(700, ct);
        var seen = new HashSet<TaxiButton>();
        for (int i = 0; i < 48; i++)
        {
            window = await Next();
            if (!window.MapOpen) throw new IOException("Map closed");
            var b = window.Buttons.FirstOrDefault(button => !seen.Contains(button));
            if (b is null) return seen.Count > 0 ? 0 : 7;
            seen.Add(b);
            await Move(b.HoverBounds, ui => ui.MapOpen && ui.Buttons.Contains(b));
            for (int j = 0; j < 12; j++)
            {
                await Task.Delay(100, ct);
                var ui = await Next();
                if (!ui.MapOpen || !ui.Buttons.Contains(b) || !b.Bounds.Contains(ui.Cursor.Position))
                    throw new IOException("Hover target changed");
                if (j < 2 || j < 11 && string.IsNullOrWhiteSpace(ui.Label)) continue;
                Print(new { station.EntryId, b.Slot, b.Bounds, ui.Cursor.Position, ui.Label, ui.Detail });
                break;
            }
        }
        return 8;
    }
    finally
    {
        try
        {
            using var close = new CancellationTokenSource(2500);
            if (opened) await snapshots.TryTaxiInputAsync(session, station,
                ui => Valid(ui) && (ui.MapOpen || ui.GossipOpen && ui.Service != null),
                async t => { await input.PressKeyAsync("Escape", tap, t); }, close.Token);
        }
        finally
        {
            using var release = new CancellationTokenSource(2000);
            await input.ReleaseAllAsync(release.Token);
        }
    }
}
