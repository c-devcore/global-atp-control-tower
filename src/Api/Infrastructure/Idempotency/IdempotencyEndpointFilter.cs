using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using StackExchange.Redis;

namespace GlobalAtp.Api.Infrastructure.Idempotency;

public sealed partial class IdempotencyEndpointFilter(
    IConnectionMultiplexer redis,
    ILogger<IdempotencyEndpointFilter> logger) : IEndpointFilter
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private sealed record CachedHttpResponse(int StatusCode, string JsonBody, string PayloadHash);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Redis unavailable in IdempotencyEndpointFilter for key {RedisKey}; falling back to DB uniqueness guards.")]
    private partial void LogRedisFallback(Exception ex, string redisKey);

    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var httpContext = context.HttpContext;
        if (!httpContext.Request.Headers.TryGetValue("Idempotency-Key", out var keyHeader) ||
            string.IsNullOrWhiteSpace(keyHeader))
        {
            return Results.BadRequest(new
            {
                Code = "Idempotency.MissingKey",
                Message = "The 'Idempotency-Key' HTTP header is required for state-mutating operations."
            });
        }

        var payloadHash = ComputePayloadHash(context);
        var tenantId = httpContext.Request.Headers.TryGetValue("X-Tenant-Id", out var t) && !string.IsNullOrWhiteSpace(t)
            ? t.ToString().Trim()
            : Persistence.DatabaseInitializer.DefaultTenantId;

        var idempotencyKey = keyHeader.ToString().Trim();
        var redisKey = $"idem:{tenantId}:{httpContext.Request.Path}:{idempotencyKey}";
        var db = redis.GetDatabase();

        var redisAvailable = true;
        try
        {
            var existing = await db.StringGetAsync(redisKey);
            if (existing.HasValue)
            {
                for (var i = 0; i < 15 && existing.HasValue && existing.ToString() == "IN_FLIGHT"; i++)
                {
                    await Task.Delay(100, httpContext.RequestAborted);
                    existing = await db.StringGetAsync(redisKey);
                }

                if (existing.HasValue && existing.ToString() == "IN_FLIGHT")
                {
                    return Results.Conflict(new
                    {
                        Code = "Idempotency.RequestInProgress",
                        Message = "A request with this Idempotency-Key is currently being processed."
                    });
                }

                if (existing.HasValue)
                {
                    var cached = JsonSerializer.Deserialize<CachedHttpResponse>(existing.ToString(), JsonOptions);
                    if (cached is not null)
                    {
                        if (!string.Equals(cached.PayloadHash, payloadHash, StringComparison.Ordinal))
                        {
                            return Results.UnprocessableEntity(new
                            {
                                Code = "Idempotency.PayloadMismatch",
                                Message = "Idempotency-Key was already used with a different request payload."
                            });
                        }

                        httpContext.Response.Headers["X-Idempotent-Replay"] = "true";
                        return Results.Content(cached.JsonBody, "application/json", statusCode: cached.StatusCode);
                    }
                }
            }

            var claimed = await db.StringSetAsync(redisKey, "IN_FLIGHT", TimeSpan.FromSeconds(30), When.NotExists);
            if (!claimed)
            {
                return Results.Conflict(new
                {
                    Code = "Idempotency.ConcurrentDuplicate",
                    Message = "Duplicate concurrent request detected for this Idempotency-Key."
                });
            }
        }
        catch (Exception ex) when (ex is RedisException or TimeoutException)
        {
            redisAvailable = false;
            LogRedisFallback(ex, redisKey);
            httpContext.Response.Headers["X-Idempotency-Degraded"] = "true";
        }

        if (!redisAvailable)
        {
            return await next(context);
        }

        try
        {
            var result = await next(context);

            if (result is IStatusCodeHttpResult statusResult && result is IValueHttpResult valueResult)
            {
                var statusCode = statusResult.StatusCode ?? StatusCodes.Status200OK;
                if (statusCode is >= 200 and < 500 and not StatusCodes.Status409Conflict)
                {
                    var body = JsonSerializer.Serialize(valueResult.Value, JsonOptions);
                    var record = JsonSerializer.Serialize(new CachedHttpResponse(statusCode, body, payloadHash), JsonOptions);
                    await SafeRedisWriteAsync(db, redisKey, record, TimeSpan.FromHours(24));
                    return result;
                }
            }

            await SafeRedisDeleteAsync(db, redisKey);
            return result;
        }
        catch
        {
            await SafeRedisDeleteAsync(db, redisKey);
            throw;
        }
    }

    private async Task SafeRedisWriteAsync(IDatabase db, string key, string value, TimeSpan ttl)
    {
        try
        {
            await db.StringSetAsync(key, value, ttl);
        }
        catch (Exception ex) when (ex is RedisException or TimeoutException)
        {
            LogRedisFallback(ex, key);
        }
    }

    private async Task SafeRedisDeleteAsync(IDatabase db, string key)
    {
        try
        {
            await db.KeyDeleteAsync(key);
        }
        catch (Exception ex) when (ex is RedisException or TimeoutException)
        {
            LogRedisFallback(ex, key);
        }
    }

    private static string ComputePayloadHash(EndpointFilterInvocationContext context)
    {
        var req = context.HttpContext.Request;
        var bodyArg = context.Arguments.FirstOrDefault(arg =>
            arg is not null &&
            arg is not HttpContext &&
            arg is not CancellationToken &&
            arg.GetType().Namespace?.StartsWith("GlobalAtp.Api", StringComparison.Ordinal) == true &&
            !arg.GetType().Name.Contains("Handler", StringComparison.Ordinal));

        var serializedBody = bodyArg is not null
            ? JsonSerializer.Serialize(bodyArg, JsonOptions)
            : string.Empty;

        var canonical = $"{req.Method}:{req.Path}{req.QueryString}:{serializedBody}";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
    }
}
