using System.Text.Json;
using StackExchange.Redis;

namespace GlobalAtp.Api.Infrastructure.Caching;

public interface IAtpCacheService
{
    Task<T?> GetAsync<T>(string key, CancellationToken ct = default);
    Task SetAsync<T>(string key, T value, TimeSpan ttl, CancellationToken ct = default);
    Task InvalidateSkuAsync(string tenantId, string sku, CancellationToken ct = default);
    string BuildAtpKey(string tenantId, string sku, string region, string channel, DateOnly deliveryDate, long version);
    Task<long> GetSkuVersionAsync(string tenantId, string sku, CancellationToken ct = default);
}

public sealed class RedisAtpCacheService(IConnectionMultiplexer redis) : IAtpCacheService
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly IDatabase _db = redis.GetDatabase();

    public async Task<long> GetSkuVersionAsync(string tenantId, string sku, CancellationToken ct = default)
    {
        var versionKey = $"atp:ver:{tenantId}:{sku}";
        var val = await _db.StringGetAsync(versionKey);
        if (val.HasValue && long.TryParse(val.ToString(), out var parsed))
            return parsed;

        await _db.StringSetAsync(versionKey, 1);
        return 1;
    }

    public string BuildAtpKey(string tenantId, string sku, string region, string channel, DateOnly deliveryDate, long version) =>
        $"atp:v{version}:{tenantId}:{sku}:{region}:{channel}:{deliveryDate:yyyy-MM-dd}";

    public async Task<T?> GetAsync<T>(string key, CancellationToken ct = default)
    {
        var payload = await _db.StringGetAsync(key);
        if (!payload.HasValue)
            return default;

        return JsonSerializer.Deserialize<T>(payload.ToString(), JsonOptions);
    }

    public async Task SetAsync<T>(string key, T value, TimeSpan ttl, CancellationToken ct = default)
    {
        var serialized = JsonSerializer.Serialize(value, JsonOptions);
        await _db.StringSetAsync(key, serialized, ttl);
    }

    public async Task InvalidateSkuAsync(string tenantId, string sku, CancellationToken ct = default)
    {
        // O(1) atomic version bump invalidates all regional/channel/date permutations for this SKU
        var versionKey = $"atp:ver:{tenantId}:{sku}";
        await _db.StringIncrementAsync(versionKey);
    }
}
