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

public sealed class RedisDistributedLockService : IDistributedLockService
{
    private readonly RedLockFactory _lockFactory;

    public RedisDistributedLockService(IConnectionMultiplexer connectionMultiplexer)
    {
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
        var redLock = await _lockFactory.CreateLockAsync(resourceKey, expiryTime, waitTime, retryTime, ct);
        if (!redLock.IsAcquired)
        {
            await redLock.DisposeAsync();
            return null;
        }

        return redLock;
    }

    public ValueTask DisposeAsync()
    {
        _lockFactory.Dispose();
        return ValueTask.CompletedTask;
    }
}
