using Wow.Core.Configuration;
using Wow.Core.Diagnostics;

namespace Wow.Infrastructure.Vmm;

internal sealed class VmmReadCache(Func<ulong, ulong> get, Func<ulong, ulong, bool> set, IAppLogger logger, string device)
{
    internal const ulong TickPeriod = 0x2000000400000000UL;
    internal const ulong ReadCacheTicks = 0x2000000500000000UL;
    internal const ulong TlbCacheTicks = 0x2000000600000000UL;
    internal const ulong ProcessCacheTicksPartial = 0x2000000700000000UL;
    internal const ulong ProcessCacheTicksTotal = 0x2000000800000000UL;
    private const int RetryDelayMs = 5000;
    private const ulong FallbackTickPeriodMs = 100;
    private int _appliedMs;
    private bool _initialized;
    private long _retryAfter = long.MinValue;

    // The owning VMM serializes cache configuration and snapshot captures.
    internal void Apply(int targetMs, long now)
    {
        if (targetMs == _appliedMs || now < _retryAfter) return;
        var initialize = !_initialized;
        _initialized = true;
        var fields = new Dictionary<string, object?>
        {
            ["device"] = device,
            ["targetReadCacheMs"] = targetMs,
            ["initialConnection"] = initialize
        };
        try
        {
            var previousPeriod = get(TickPeriod);
            if (previousPeriod == 0) previousPeriod = FallbackTickPeriodMs;
            var period = previousPeriod;
            var preserved = 0;
            var periodConfigured = false;
            if (initialize)
            {
                ulong[] options = [TlbCacheTicks, ProcessCacheTicksPartial, ProcessCacheTicksTotal];
                var previousTicks = options.Select(get).ToArray();
                periodConfigured = set(TickPeriod, ManagerSettings.DmaTickPeriodMs);
                if (periodConfigured)
                {
                    period = ManagerSettings.DmaTickPeriodMs;
                    for (var i = 0; i < options.Length; i++)
                    {
                        if (previousTicks[i] == 0 || previousPeriod == period) continue;
                        if (set(options[i], ToTicks(previousTicks[i] * previousPeriod, period))) preserved++;
                    }
                }
            }

            var ticks = ToTicks((ulong)targetMs, period);
            var configured = set(ReadCacheTicks, ticks);
            fields["previousTickPeriodMs"] = previousPeriod;
            fields["tickPeriodMs"] = period;
            fields["tickPeriodConfigured"] = periodConfigured;
            fields["readCacheTicks"] = ticks;
            fields["effectiveReadCacheMs"] = period * ticks;
            fields["preservedCacheOptions"] = preserved;
            if (configured)
            {
                _appliedMs = targetMs;
                _retryAfter = long.MinValue;
                logger.Info("vmm.read_cache.configured", fields);
                return;
            }
        }
        catch (Exception error)
        {
            fields["error"] = error.Message;
        }

        _retryAfter = now + RetryDelayMs;
        logger.Warn("vmm.read_cache.configure_failed", fields);
    }

    private static ulong ToTicks(ulong milliseconds, ulong tickPeriodMs) =>
        Math.Max(1UL, (milliseconds + tickPeriodMs - 1) / tickPeriodMs);
}
