using Wow.Core.Accounts;
using Wow.Core.Hunting;
using Wow.Core.Paths;
using Wow.Core.Skills;
using static System.Buffers.Binary.BinaryPrimitives;
using static Wow.Infrastructure.Vmm.WowSkillMemory;

namespace Wow.Infrastructure.Vmm;

internal interface IWowTaxiObservationSource
{
    SkillObservation<TaxiInteraction> ObserveTaxiInteraction(SkillGameSession session, CancellationToken token, bool readInteractKey);
    SkillObservation<TaxiWindow> ObserveTaxiWindow(SkillGameSession session, CancellationToken token);
}

internal sealed record TaxiInteraction(SkillGameSession Session, bool Alive, bool OnTaxi, HuntRoutePoint Position,
    Guid SoftTarget, Guid Selected, uint EntryId, HuntRoutePoint? Master, string? Key)
{
    internal bool CanBoard(TaxiStation station) => Alive && !OnTaxi && Key is not null && HasNearbyMaster(station);

    internal string? MasterMismatch(Guid expected, TaxiStation station)
    {
        if (Selected != Guid.Empty) return Selected == expected ? null : "different_master_selected";
        return SoftTarget == expected && HasNearbyMaster(station) ? null : "master_unconfirmed";
    }

    private bool HasNearbyMaster(TaxiStation station) => Session.Map == station.MapId && SoftTarget != Guid.Empty &&
        EntryId == station.EntryId && Master is { } master &&
        PathRecordingBuffer.Distance(Position, master) <= 3 && PathRecordingBuffer.Distance(master, station.Master) <= 8;
}

internal sealed partial class WowSkillReader : IWowTaxiObservationSource
{
    private WowTaxiLayout? _taxiLayout;
    private DateTimeOffset _nextTaxiLayoutCheck;

    private WowTaxiLayout? TaxiLayout()
    {
        if (_taxiLayout is not null || DateTimeOffset.UtcNow < _nextTaxiLayoutCheck) return _taxiLayout;
        try { return _taxiLayout = WowTaxiLayout.Resolve(_memory.Relative); }
        catch (Exception error) when (IsReadIssue(error))
        {
            _nextTaxiLayoutCheck = DateTimeOffset.UtcNow.AddSeconds(5);
            return null;
        }
    }

    public SkillObservation<TaxiInteraction> ObserveTaxiInteraction(SkillGameSession session, CancellationToken token, bool readInteractKey)
    {
        var hunt = HuntLayout(session);
        var layout = TaxiLayout() ?? throw new InvalidDataException("当前客户端飞行布局尚未核实。");
        return new(_units.ReadTaxiInteraction(session, hunt, layout, TaxiSoftTarget, _bindings, token, readInteractKey), true);
    }

    private uint TaxiSoftTarget() => (_loot ??= WowLootLayout.Resolve(_memory.Relative)).SoftInteract;

    public SkillObservation<TaxiWindow> ObserveTaxiWindow(SkillGameSession session, CancellationToken token)
    {
        TaxiFrameRead read = default;
        try
        {
            var window = (_recoveryUi ??= new(_memory)).ReadTaxiWindow(session, token, out var scan, out var gossipScan, out read);
            return new(window, true) { TaxiButtons = scan, TaxiGossip = gossipScan, TaxiFrame = read };
        }
        catch (Exception error) when (IsReadIssue(error))
        {
            throw new TaxiWindowReadException(read, error);
        }
    }
}

internal sealed partial class WowSkillUnits
{
    private UnitRef? _flightMaster;

    private bool? ReadTaxiFlag(UnitRef player, WowTaxiLayout? layout)
    {
        if (layout is null) return null;
        try { return (ReadUInt32LittleEndian(memory.Read(player.Object + layout.FlightOffset, 4)) & layout.FlightMask) != 0; }
        catch (Exception error) when (IsReadIssue(error)) { return null; }
    }

    internal TaxiInteraction ReadTaxiInteraction(SkillGameSession session, WowHuntLayout hunt, WowTaxiLayout taxi,
        Func<uint> findSoftRva, WowActionBindings bindings, CancellationToken token, bool readInteractKey)
    {
        var manager = Pointer(memory.Relative(memory.Layout.World.ObjectManagerRva, 8));
        var player = Resolve(ref _player, manager, 0x60, session.Player, token);
        var life = Life(player, hunt);
        var alive = life == HuntLife.Alive;
        var onTaxi = ReadTaxiFlag(player, taxi) ?? throw new IOException("出租飞行状态短读。");
        var selected = memory.Relative(memory.Layout.SelectedTarget, 16);
        var selectedGuid = new Guid(selected);
        var softRva = readInteractKey || selectedGuid == Guid.Empty ? findSoftRva() : (uint?)null;
        var soft = softRva is { } address ? memory.Relative(address, 16) : null;
        var softGuid = soft is null ? Guid.Empty : new Guid(soft);
        var high = soft is null ? 0 : ReadUInt64LittleEndian(soft.AsSpan(8));
        uint entry = 0;
        HuntRoutePoint? master = null;
        if (alive && !onTaxi && softGuid != Guid.Empty && high >> 58 is 8 or 10 &&
            Find(ref _flightMaster, manager, 0x88, softGuid, token) is { } unit)
        {
            var flags = ReadUInt32LittleEndian(memory.Read(unit.Object + taxi.NpcOffset, 4));
            if ((flags & taxi.NpcMask) != 0 && Health(unit.Object).Alive)
            {
                entry = ReadUInt32LittleEndian(memory.Read(unit.Object + 0x90, 4));
                var template = Pointer(memory.Read(unit.Object + 0x120, 8));
                Require(entry == (high >> 6 & 0x7FFFFF) && entry == ReadUInt32LittleEndian(memory.Read(template + 0x2B0, 4)),
                    "飞行管理员模板与目标身份不一致。");
                master = ToPoint(Position(unit));
                Require(Valid(unit) && ReadUInt32LittleEndian(memory.Read(unit.Object + taxi.NpcOffset, 4)) == flags,
                    "读取期间飞行管理员发生变化。");
            }
        }
        var key = !readInteractKey || master is null ? CommandKeyObservation.Unbound :
            bindings.ObserveCommandKey("INTERACTTARGET", "F", token);
        var position = ToPoint(Position(player));
        Require(Valid(player) && memory.UInt64(session.Module + memory.Layout.World.ObjectManagerRva) == manager &&
            (softRva is not { } verify || memory.Relative(verify, 16).AsSpan().SequenceEqual(soft)) &&
            memory.Relative(memory.Layout.SelectedTarget, 16).AsSpan().SequenceEqual(selected) &&
            ReadTaxiFlag(player, taxi) == onTaxi && Life(player, hunt) == life,
            "读取期间飞行交互发生变化。");
        return new(session, alive, onTaxi, position, softGuid, selectedGuid, entry, master,
            key.Observed ? key.Key : null);
    }
}
