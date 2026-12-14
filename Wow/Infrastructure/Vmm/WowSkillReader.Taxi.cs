using Wow.Core.Accounts;
using Wow.Core.Hunting;
using Wow.Core.Paths;
using Wow.Core.Skills;
using static System.Buffers.Binary.BinaryPrimitives;
using static Wow.Infrastructure.Vmm.WowSkillMemory;

namespace Wow.Infrastructure.Vmm;

internal interface IWowTaxiObservationSource
{
    SkillObservation<TaxiInteraction> ObserveTaxiInteraction(SkillGameSession session, CancellationToken token);
    SkillObservation<TaxiWindow> ObserveTaxiWindow(SkillGameSession session, CancellationToken token);
}

internal sealed record TaxiInteraction(SkillGameSession Session, bool Alive, bool OnTaxi, HuntRoutePoint Position)
{
    internal bool AtStation(TaxiStation station) => Session.Map == station.MapId &&
        PathRecordingBuffer.Distance(Position, station.Master) <= 3;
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

    public SkillObservation<TaxiInteraction> ObserveTaxiInteraction(SkillGameSession session, CancellationToken token)
    {
        var hunt = HuntLayout(session);
        var layout = TaxiLayout() ?? throw new InvalidDataException("当前客户端飞行布局尚未核实。");
        return new(_units.ReadTaxiInteraction(session, hunt, layout, token), true);
    }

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
    private bool? ReadTaxiFlag(UnitRef player, WowTaxiLayout? layout)
    {
        if (layout is null) return null;
        try { return (ReadUInt32LittleEndian(memory.Read(player.Object + layout.FlightOffset, 4)) & layout.FlightMask) != 0; }
        catch (Exception error) when (IsReadIssue(error)) { return null; }
    }

    internal TaxiInteraction ReadTaxiInteraction(SkillGameSession session, WowHuntLayout hunt, WowTaxiLayout taxi,
        CancellationToken token)
    {
        var manager = Pointer(memory.Relative(memory.Layout.World.ObjectManagerRva, 8));
        var player = Resolve(ref _player, manager, 0x60, session.Player, token);
        var life = Life(player, hunt);
        var onTaxi = ReadTaxiFlag(player, taxi) ?? throw new IOException("出租飞行状态短读。");
        var position = ToPoint(Position(player));
        Require(Valid(player) && memory.UInt64(session.Module + memory.Layout.World.ObjectManagerRva) == manager &&
            ReadTaxiFlag(player, taxi) == onTaxi && Life(player, hunt) == life,
            "读取期间飞行交互发生变化。");
        return new(session, life == HuntLife.Alive, onTaxi, position);
    }
}
