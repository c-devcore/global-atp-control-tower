using System.Text.Json;
using StackExchange.Redis;

namespace GlobalAtp.Api.Infrastructure.Caching;

public interface IAtpCacheService
{
    Task<T?> GetAsync<T>(string key, CancellationToken ct = default);
    Task SetAsync<T>(string key, T value, TimeSpan ttl, CancellationToken ct = default);
    Task InvalidateSkuAsync(string tenantId, string sku, CancellationToken ct = default);
    string BuildAtpKey(string tenantId, string sku, string region, string channel, DateOnly deliveryDate, DateOnly asOfDate, long version);
    Task<long> GetSkuVersionAsync(string tenantId, string sku, CancellationToken ct = default);
}

public sealed partial class RedisAtpCacheService(
    IConnectionMultiplexer redis,
    ILogger<RedisAtpCacheService> logger) : IAtpCacheService
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly IDatabase _db = redis.GetDatabase();

    [LoggerMessage(Level = LogLevel.Warning, Message = "Redis unavailable reading SKU version for {TenantId}:{Sku}; bypassing cache.")]
    private partial void LogVersionReadFailed(Exception ex, string tenantId, string sku);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Redis GET failed for key {CacheKey}; falling back to database.")]
    private partial void LogCacheGetFailed(Exception ex, string cacheKey);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Redis SET failed for key {CacheKey}; continuing without caching.")]
    private partial void LogCacheSetFailed(Exception ex, string cacheKey);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Redis INCR invalidation failed for {TenantId}:{Sku}.")]
    private partial void LogInvalidationFailed(Exception ex, string tenantId, string sku);

    public async Task<long> GetSkuVersionAsync(string tenantId, string sku, CancellationToken ct = default)
    {
        var versionKey = $"atp:ver:{tenantId}:{sku}";
        try
        {
            var val = await _db.StringGetAsync(versionKey);
            if (val.HasValue && long.TryParse(val.ToString(), out var parsed))
                return parsed;

            await _db.StringSetAsync(versionKey, 1, when: When.NotExists);
            var initialized = await _db.StringGetAsync(versionKey);
            return initialized.HasValue && long.TryParse(initialized.ToString(), out var ver) ? ver : 1;
        }
        catch (Exception ex) when (ex is RedisException or TimeoutException)
        {
            LogVersionReadFailed(ex, tenantId, sku);
            return 0;
        }
    }

    public string BuildAtpKey(string tenantId, string sku, string region, string channel, DateOnly deliveryDate, DateOnly asOfDate, long version) =>
        $"atp:v{version}:{tenantId}:{sku}:{region}:{channel}:{deliveryDate:yyyy-MM-dd}:asof-{asOfDate:yyyy-MM-dd}";

    public async Task<T?> GetAsync<T>(string key, CancellationToken ct = default)
    {
        try
        {
            var payload = await _db.StringGetAsync(key);
            if (!payload.HasValue)
                return default;

            return JsonSerializer.Deserialize<T>(payload.ToString(), JsonOptions);
        }
        catch (Exception ex) when (ex is RedisException or TimeoutException)
        {
            LogCacheGetFailed(ex, key);
            return default;
        }
    }

    public async Task SetAsync<T>(string key, T value, TimeSpan ttl, CancellationToken ct = default)
    {
        try
        {
            var serialized = JsonSerializer.Serialize(value, JsonOptions);
            await _db.StringSetAsync(key, serialized, ttl);
        }
        catch (Exception ex) when (ex is RedisException or TimeoutException)
        {
            LogCacheSetFailed(ex, key);
        }
    }

    public async Task InvalidateSkuAsync(string tenantId, string sku, CancellationToken ct = default)
    {
        var versionKey = $"atp:ver:{tenantId}:{sku}";
        try
        {
            await _db.StringIncrementAsync(versionKey);
        }
        catch (Exception ex) when (ex is RedisException or TimeoutException)
        {
            LogInvalidationFailed(ex, tenantId, sku);
        }
    }
}
