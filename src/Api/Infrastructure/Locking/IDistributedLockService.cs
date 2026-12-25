using RedLockNet.SERedis;
using RedLockNet.SERedis.Configuration;
using StackExchange.Redis;

namespace GlobalAtp.Api.Infrastructure.Locking;

public interface IDistributedLockService : IAsyncDisposable
{
    Task<IAsyncDisposable?> TryAcquireAsync(
        string resourceKey,
        TimeSpan expiryTime,
        TimeSpan waitTime,
        TimeSpan retryTime,
        CancellationToken ct = default);
}

public sealed partial class RedisDistributedLockService : IDistributedLockService
{
    private readonly RedLockFactory _lockFactory;
    private readonly ILogger<RedisDistributedLockService> _logger;

    [LoggerMessage(Level = LogLevel.Warning, Message = "Redis lock acquisition failed for {ResourceKey} due to Redis connectivity error.")]
    private partial void LogLockRedisError(Exception ex, string resourceKey);

    public RedisDistributedLockService(
        IConnectionMultiplexer connectionMultiplexer,
        ILogger<RedisDistributedLockService> logger)
    {
        _logger = logger;
        var multiplexers = new List<RedLockMultiplexer>
        {
            new((ConnectionMultiplexer)connectionMultiplexer)
        };
        _lockFactory = RedLockFactory.Create(multiplexers);
    }

    public async Task<IAsyncDisposable?> TryAcquireAsync(
        string resourceKey,
        TimeSpan expiryTime,
        TimeSpan waitTime,
        TimeSpan retryTime,
        CancellationToken ct = default)
    {
        try
        {
            var redLock = await _lockFactory.CreateLockAsync(resourceKey, expiryTime, waitTime, retryTime, ct);
            if (!redLock.IsAcquired)
            {
                await redLock.DisposeAsync();
                return null;
            }

            return redLock;
        }
        catch (Exception ex) when (ex is RedisException or TimeoutException)
        {
            LogLockRedisError(ex, resourceKey);
            return null;
        }
    }

    public ValueTask DisposeAsync()
    {
        _lockFactory.Dispose();
        return ValueTask.CompletedTask;
    }
}
