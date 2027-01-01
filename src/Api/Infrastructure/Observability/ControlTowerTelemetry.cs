using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace GlobalAtp.Api.Infrastructure.Observability;

public static class ControlTowerTelemetry
{
    public const string ServiceName = "GlobalAtp.ControlTower";
    public const string ServiceVersion = "1.0.0";

    public static readonly ActivitySource ActivitySource = new(ServiceName, ServiceVersion);
    public static readonly Meter Meter = new(ServiceName, ServiceVersion);

    private static long _cacheHits;
    private static long _cacheMisses;
    private static long _reservationsCreated;
    private static long _ordersAllocated;
    private static long _ordersMarginBlocked;
    private static double _totalMarginSavedUsd;
    private static long _disruptionsMitigated;
    private static long _concurrencyConflicts;

    public static readonly Counter<long> AtpCacheHitsCounter =
        Meter.CreateCounter<long>("atp.cache.hits", description: "Number of Global ATP Redis cache hits");

    public static readonly Counter<long> AtpCacheMissesCounter =
        Meter.CreateCounter<long>("atp.cache.misses", description: "Number of Global ATP Redis cache misses");

    public static readonly Counter<long> ReservationsCreatedCounter =
        Meter.CreateCounter<long>("atp.reservations.created", description: "Number of stock reservations created");

    public static readonly Counter<long> OrdersAllocatedCounter =
        Meter.CreateCounter<long>("atp.orders.allocated", description: "Number of margin-approved order allocations");

    public static readonly Counter<long> MarginGuardrailBlockedCounter =
        Meter.CreateCounter<long>("atp.margin.blocked", description: "Number of orders blocked by margin guardrails");

    public static readonly Counter<double> MarginSavedUsdCounter =
        Meter.CreateCounter<double>("atp.margin.saved_usd", unit: "USD", description: "Cumulative margin erosion prevented in USD");

    public static readonly Counter<long> DisruptionsMitigatedCounter =
        Meter.CreateCounter<long>("atp.disruptions.mitigated", description: "Number of supply disruption sagas processed");

    public static readonly Counter<long> ConcurrencyConflictsCounter =
        Meter.CreateCounter<long>("atp.concurrency.conflicts", description: "Number of concurrency, lock contention, or unique constraint conflicts");

    public static void RecordConcurrencyConflict(string operation, string reason)
    {
        Interlocked.Increment(ref _concurrencyConflicts);
        ConcurrencyConflictsCounter.Add(1,
            new KeyValuePair<string, object?>("operation", operation),
            new KeyValuePair<string, object?>("reason", reason));
    }

    public static void RecordCacheHit(string sku)
    {
        Interlocked.Increment(ref _cacheHits);
        AtpCacheHitsCounter.Add(1, new KeyValuePair<string, object?>("sku", sku));
    }

    public static void RecordCacheMiss(string sku)
    {
        Interlocked.Increment(ref _cacheMisses);
        AtpCacheMissesCounter.Add(1, new KeyValuePair<string, object?>("sku", sku));
    }

    public static void RecordReservationCreated(string sku, string region, string channel, int quantity)
    {
        Interlocked.Increment(ref _reservationsCreated);
        ReservationsCreatedCounter.Add(1,
            new KeyValuePair<string, object?>("sku", sku),
            new KeyValuePair<string, object?>("region", region),
            new KeyValuePair<string, object?>("channel", channel));
    }

    public static void RecordOrderAllocated(string sku, string outcome)
    {
        Interlocked.Increment(ref _ordersAllocated);
        OrdersAllocatedCounter.Add(1,
            new KeyValuePair<string, object?>("sku", sku),
            new KeyValuePair<string, object?>("outcome", outcome));
    }

    public static void RecordMarginBlocked(string sku, decimal marginSavedUsd)
    {
        Interlocked.Increment(ref _ordersMarginBlocked);
        var saved = (double)marginSavedUsd;
        AddDouble(ref _totalMarginSavedUsd, saved);

        MarginGuardrailBlockedCounter.Add(1, new KeyValuePair<string, object?>("sku", sku));
        if (saved > 0)
            MarginSavedUsdCounter.Add(saved, new KeyValuePair<string, object?>("sku", sku));
    }

    public static void RecordDisruptionMitigated(string sku, int reallocatedCount, int breachedCount)
    {
        Interlocked.Increment(ref _disruptionsMitigated);
        DisruptionsMitigatedCounter.Add(1,
            new KeyValuePair<string, object?>("sku", sku),
            new KeyValuePair<string, object?>("has_breaches", breachedCount > 0));
    }

    public static object GetExecutiveKpiSnapshot() => new
    {
        Service = ServiceName,
        CapturedAtUtc = DateTimeOffset.UtcNow,
        Kpis = new
        {
            AtpCacheHits = Interlocked.Read(ref _cacheHits),
            AtpCacheMisses = Interlocked.Read(ref _cacheMisses),
            ReservationsCreated = Interlocked.Read(ref _reservationsCreated),
            OrdersAllocated = Interlocked.Read(ref _ordersAllocated),
            OrdersMarginBlocked = Interlocked.Read(ref _ordersMarginBlocked),
            TotalMarginSavedUsd = Math.Round(Volatile.Read(ref _totalMarginSavedUsd), 2),
            DisruptionsMitigated = Interlocked.Read(ref _disruptionsMitigated),
            ConcurrencyConflicts = Interlocked.Read(ref _concurrencyConflicts)
        }
    };

    private static void AddDouble(ref double location, double value)
    {
        double current, updated;
        do
        {
            current = Volatile.Read(ref location);
            updated = current + value;
        }
        while (Interlocked.CompareExchange(ref location, updated, current) != current);
    }
}
