using Wow.Core.Skills;
using Wow.Core.Inventory;
using Wow.Core.Diagnostics;
using Wow.Core.Paths;

namespace Wow.Infrastructure.Vmm;

internal sealed partial class WowSkillSnapshotProvider
{
    // Only the provider constructs a plan. A request owns its scratch space even when
    // other readers take the gate between attempts. Nothing here is an official value.
    private sealed record ActionRead<T>(
        Func<SnapshotRound, SkillObservation<T>, SkillObservation<T>?> Assemble,
        Func<SnapshotRound, SkillGameSession, CancellationToken, SkillObservation<T>>? Observe = null,
        int WindowMs = 500) where T : class;

    private sealed class SnapshotRound(TimeProvider clock, int windowMs)
    {
        private object? _state;
        private Guid _generation;
        private long _started, _attemptStart;
        private long? _baseline;
        internal long Attempt { get; private set; }
        internal int Expired { get; private set; }
        internal int Required { get; private set; }
        internal int Ready { get; private set; }
        internal string Missing { get; private set; } = "";
        internal TimeSpan Elapsed => clock.GetElapsedTime(_started);

        internal TState State<TState>() where TState : class, new() => (TState)(_state ??= new TState());

        internal void Begin(Guid generation, long? baseline)
        {
            _attemptStart = clock.GetTimestamp();
            if (Attempt++ == 0 || _generation != generation || _baseline != baseline)
            {
                _generation = generation;
                _baseline = baseline;
                Reset();
            }
            else CheckExpiry();
        }

        // A slow last read can itself put earlier fields outside the allowed window.
        internal void CheckExpiry()
        {
            if (_state is null || Elapsed.TotalMilliseconds <= windowMs) return;
            Expired++;
            Reset();
        }

        private void Reset()
        {
            _state = null;
            _started = _attemptStart;
            Report(0, 0, "");
        }

        internal void Report(int required, int ready, string missing)
        {
            Required = required;
            Ready = ready;
            Missing = missing;
        }
    }

    private sealed class ActionRequest<T>(ActionRead<T> plan, TimeProvider clock, string channel, Guid partition,
        IAppLogger log, long? readId = null) : IDisposable where T : class
    {
        private readonly long _start = clock.GetTimestamp();
        internal ActionRead<T> Plan => plan;
        internal SnapshotRound Round { get; } = new(clock, plan.WindowMs);
        internal WowSnapshotStamp? Published { get; set; }

        public void Dispose()
        {
            if (Round.Attempt <= 1 && Published.HasValue) return;
            log.Info("skill.snapshot.round", new Dictionary<string, object?>
            {
                ["readId"] = readId, ["channel"] = channel, ["partitionId"] = partition, ["attempts"] = Round.Attempt,
                ["required"] = Round.Required, ["ready"] = Published.HasValue ? Round.Required : Round.Ready,
                ["missing"] = Published.HasValue ? "" : Round.Missing,
                ["expired"] = Round.Expired, ["elapsedMs"] = clock.GetElapsedTime(_start).TotalMilliseconds,
                ["snapshotVersion"] = Published?.Version, ["outcome"] = Published.HasValue ? "published" : "stopped"
            });
        }
    }

    private readonly record struct Field<T>(long Version, T Value)
    {
        internal bool Present => Version > 0;
    }

    private sealed class PoseFields
    {
        internal Field<RouteCamera> Camera;
        internal Field<bool> Dead;
    }

    private static readonly ActionRead<HuntPoseObservation> MovementPose = new((round, sample) =>
    {
        if (sample.Complete) return sample;
        var fields = sample.Value.Fields;
        var state = round.State<PoseFields>();
        if (fields.Camera is { } camera) state.Camera = new(round.Attempt, camera);
        if (fields.IsDead is { } dead) state.Dead = new(round.Attempt, dead);
        round.Report(3, 1 + (state.Camera.Present ? 1 : 0) + (state.Dead.Present ? 1 : 0),
            state.Camera.Present ? state.Dead.Present ? "" : "life" : state.Dead.Present ? "camera" : "camera,life");
        if (!state.Camera.Present || !state.Dead.Present) return null;
        return new(sample.Value with { Fields = new(fields.Position, state.Camera.Value, state.Dead.Value) }, true);
    }, WindowMs: 150);

    private sealed class InventoryRound
    {
        internal Dictionary<Guid, ItemFields> Entries = [];
    }

    // Never merge stack identity, location or quantity across reads.
    private sealed class ItemFields(BagItem item)
    {
        internal readonly (uint, int, int, uint) Identity = (item.EntryId, item.Bag, item.Slot, item.Quantity);
        internal Field<string> Name;
        internal Field<ItemQuality?> Quality;
        internal Field<bool> Equipment;
        internal Field<(bool? NoValue, uint? Copper)> Price;
    }

    private static readonly ActionRead<BagInventory> SaleInventory =
        new((round, sample) => AssembleInventory(round, sample, sale: true));

    private static SkillObservation<BagInventory>? AssembleInventory(SnapshotRound round,
        SkillObservation<BagInventory> sample, bool sale)
    {
        if (sample.Complete) return sample;
        var state = round.State<InventoryRound>();
        var current = new Dictionary<Guid, ItemFields>();
        var items = new BagItem[sample.Value.Items.Length];
        var ready = 0;
        string? missing = null;
        for (var i = 0; i < items.Length; i++)
        {
            var item = sample.Value.Items[i];
            if (!state.Entries.TryGetValue(item.Id, out var fields) ||
                fields.Identity != (item.EntryId, item.Bag, item.Slot, item.Quantity))
                fields = new(item);
            if (item.Id == Guid.Empty || !current.TryAdd(item.Id, fields))
            {
                state.Entries.Clear();
                return null;
            }
            if (item.Name is { } name) fields.Name = new(round.Attempt, name);
            if (!sample.UnobservedBagDetails.Contains(item.Id))
                fields.Quality = new(round.Attempt, item.Quality);
            if (item.IsEquipment is { } equipment) fields.Equipment = new(round.Attempt, equipment);
            if (!sample.UnobservedBagPrices.Contains(item.Id))
                fields.Price = new(round.Attempt, (item.HasNoVendorValue, item.VendorSellPriceCopper));
            var need = !fields.Name.Present ? "name" :
                sale && !fields.Quality.Present ? "quality" :
                sale && !fields.Price.Present ? "vendor_price" : null;
            if (need is not null)
            {
                missing ??= $"bag[{item.Bag},{item.Slot}].{need}";
                continue;
            }
            items[i] = item with
            {
                Name = fields.Name.Value, Quality = fields.Quality.Value,
                IsEquipment = fields.Equipment.Present ? fields.Equipment.Value : null,
                HasNoVendorValue = fields.Price.Value.NoValue, VendorSellPriceCopper = fields.Price.Value.Copper
            };
            ready++;
        }
        state.Entries = current;
        round.Report(items.Length, ready, missing ?? "");
        return ready == items.Length ? new(new(items), true) : null;
    }

    private sealed class Supplies
    {
        internal Field<MaintenanceBagSpace> Bags;
        internal Field<QuiverArrowStock> Arrows;
        internal Field<(bool Low, bool Broken, string? Signature)> Durability;
        internal SupplyParts ReportMissing(SnapshotRound round, SupplyParts required)
        {
            var missing = required & ((Bags.Present ? 0 : SupplyParts.Bags) | (Arrows.Present ? 0 : SupplyParts.Arrows) |
                (Durability.Present ? 0 : SupplyParts.Durability));
            var total = System.Numerics.BitOperations.PopCount((uint)required);
            round.Report(total, total - System.Numerics.BitOperations.PopCount((uint)missing), missing switch
            {
                0 => "",
                SupplyParts.Check => "Bags, Durability",
                SupplyParts.All => "Bags, Arrows, Durability",
                _ => missing.ToString()
            });
            return missing;
        }
    }

    private ActionRead<MaintenanceSupplyFields> SupplyAction(SupplyParts required = SupplyParts.All) => new(
        (round, sample) => AssembleSupplies(round, sample, required),
        Observe: (round, scope, token) => ((IWowMaintenanceSuppliesSource)reader)
            .ObserveMaintenanceSupplies(scope, round.State<Supplies>().ReportMissing(round, required), token));

    private static SkillObservation<MaintenanceSupplyFields>? AssembleSupplies(SnapshotRound round,
        SkillObservation<MaintenanceSupplyFields> sample, SupplyParts required)
    {
        var state = round.State<Supplies>();
        var value = sample.Value;
        if (value.BagSpace is { } bags) state.Bags = new(round.Attempt, bags);
        if (value.Arrows is { } arrows) state.Arrows = new(round.Attempt, arrows);
        if (value.NeedsRepair is { } low && value.HasBrokenEquipment is { } broken)
            state.Durability = new(round.Attempt, (low, broken, value.EquipmentSignature));
        if (state.ReportMissing(round, required) != 0) return null;
        return new(new(value.Session, state.Bags.Value, required.HasFlag(SupplyParts.Arrows) ? state.Arrows.Value : null, state.Durability.Value.Low,
            state.Durability.Value.Broken, state.Durability.Value.Signature), true);
    }
}
