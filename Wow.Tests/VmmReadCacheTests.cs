using Wow.Core.Configuration;
using Wow.Core.Diagnostics;
using Wow.Infrastructure.Config;
using Wow.Infrastructure.Vmm;
using static Wow.Infrastructure.Vmm.VmmReadCache;

namespace Wow.Tests;

internal static class VmmReadCacheTests
{
    internal static void AppliesRoadhogPeriods()
    {
        var log = new InMemoryAppLogger();
        var native = new NativeOptions();
        var cache = new VmmReadCache(native.Get, native.Set, log, "test");
        cache.Apply(new ManagerSettings().ReadCacheMs, 0);
        Check(native.Writes.SequenceEqual([(TickPeriod, 50UL), (TlbCacheTicks, 8UL),
            (ProcessCacheTicksPartial, 10UL), (ProcessCacheTicksTotal, 40UL), (ReadCacheTicks, 3UL)]),
            "150 ms uses three 50 ms ticks and preserves the other original cache durations.");
        Check(log.Entries.Single().Fields["effectiveReadCacheMs"] is 150UL, "Log the effective native period.");

        native.Writes.Clear();
        cache.Apply(150, 1000);
        Check(native.Writes.Count == 0, "An unchanged connection is not reconfigured.");
        cache.Apply(250, 2000);
        Check(native.Writes.SequenceEqual([(ReadCacheTicks, 5UL)]), "On-the-fly updates set only the data read cache.");
    }

    internal static void RetriesAndUsesNativePeriod()
    {
        var native = new NativeOptions { FailedOption = ReadCacheTicks };
        var log = new InMemoryAppLogger();
        var cache = new VmmReadCache(native.Get, native.Set, log, "test");
        cache.Apply(150, 0);
        Check(log.Entries.Single().EventName == "vmm.read_cache.configure_failed", "Native rejection is logged.");
        native.FailedOption = 0;
        native.Writes.Clear();
        cache.Apply(150, 4999);
        Check(native.Writes.Count == 0, "Failed settings use the same five-second backoff as Roadhog.");
        cache.Apply(150, 5000);
        Check(native.Writes.SequenceEqual([(ReadCacheTicks, 3UL)]), "Retry applies the setting without reopening the device.");

        native = new NativeOptions { FailedOption = TickPeriod };
        cache = new VmmReadCache(native.Get, native.Set, log, "test");
        cache.Apply(150, 0);
        Check(native.Writes.SequenceEqual([(TickPeriod, 50UL), (ReadCacheTicks, 2UL)]) &&
            log.Entries.Last().Fields["effectiveReadCacheMs"] is 200UL,
            "If tick adjustment fails, round up using the actual native tick and report the real duration.");
    }

    internal static void LoadsPublishedSettings()
    {
        var directory = Directory.CreateTempSubdirectory("wow-dma-cache-");
        var path = Path.Combine(directory.FullName, "settings.json");
        try
        {
            var store = new JsonManagerSettingsStore(path);
            var log = new InMemoryAppLogger();
            var worker = new WorkerReadCacheSettings(store, log);
            Check(worker.Read(0) == 150, "Missing settings use the Roadhog default.");
            File.WriteAllText(path, """{"closeToTray":true}""");
            Check(store.Load() is { CloseToTray: true, ReadCacheMs: 150 }, "Legacy settings retain other values and get the default.");
            store.Save(store.Load() with { ReadCacheMs = 250 });
            Check(worker.Read(999) == 150 && worker.Read(1000) == 250, "The running worker refreshes the saved setting once per second.");
            File.WriteAllText(path, """{"readCacheMs":151}""");
            Check(worker.Read(2000) == 250 && worker.Read(3000) == 250 && log.Entries.Count == 1,
                "A broken external update leaves the last good cache duration active and logs only once.");
            Check(ThrowsInvalidSetting(), "Save validates the same positive-multiple rule as the loader.");
            File.WriteAllText(path, """{"readCacheMs":100}""");
            Check(worker.Read(4000) == 100, "A repaired settings file becomes active without restarting the worker.");

            bool ThrowsInvalidSetting()
            {
                try { store.Save(new ManagerSettings { ReadCacheMs = 0 }); }
                catch (InvalidDataException) { return true; }
                return false;
            }
        }
        finally
        {
            File.Delete(path);
            directory.Delete();
        }
    }

    internal static void MonsterReadFlags()
    {
        var reads = new List<(ulong Address, uint Size, uint Flags)>();
        var memory = new WowMonsterProbe.MonsterMemory((address, size, flags) =>
        {
            reads.Add((address, size, flags));
            return address == 3 ? new byte[size - 1] : new byte[size];
        });
        _ = memory.Read(1, 8);
        _ = memory.Read(2, 16, fresh: true);
        try { _ = memory.Read(3, 8, fresh: true); }
        catch (IOException)
        {
            Check(reads.SequenceEqual([(1UL, 8U, 0U), (2UL, 16U, Vmmsharp.Vmm.FLAG_NOCACHE), (3UL, 8U, Vmmsharp.Vmm.FLAG_NOCACHE)]),
                "Capture allows cached pages, confirmation bypasses them, and short reads have no cached fallback.");
            return;
        }
        throw new InvalidOperationException("A short verification read was accepted.");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class NativeOptions
    {
        private readonly Dictionary<ulong, ulong> _options = new()
        {
            [TickPeriod] = 100, [TlbCacheTicks] = 4, [ProcessCacheTicksPartial] = 5, [ProcessCacheTicksTotal] = 20
        };

        internal readonly List<(ulong Option, ulong Value)> Writes = [];
        internal ulong FailedOption;

        internal ulong Get(ulong option) => _options.GetValueOrDefault(option);

        internal bool Set(ulong option, ulong value)
        {
            Writes.Add((option, value));
            if (option == FailedOption) return false;
            _options[option] = value;
            return true;
        }
    }
}
