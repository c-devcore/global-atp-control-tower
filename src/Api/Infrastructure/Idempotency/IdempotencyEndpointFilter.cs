using System.Text.Json;
using StackExchange.Redis;

namespace GlobalAtp.Api.Infrastructure.Idempotency;

public sealed class IdempotencyEndpointFilter(IConnectionMultiplexer redis) : IEndpointFilter
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private sealed record CachedHttpResponse(int StatusCode, string JsonBody);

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

        var tenantId = httpContext.Request.Headers.TryGetValue("X-Tenant-Id", out var t) && !string.IsNullOrWhiteSpace(t)
            ? t.ToString().Trim()
            : "global-athletics";

        var idempotencyKey = keyHeader.ToString().Trim();
        var redisKey = $"idem:{tenantId}:{httpContext.Request.Path}:{idempotencyKey}";
        var db = redis.GetDatabase();

        var existing = await db.StringGetAsync(redisKey);
        if (existing.HasValue)
        {
            if (existing.ToString() == "IN_FLIGHT")
            {
                return Results.Conflict(new
                {
                    Code = "Idempotency.RequestInProgress",
                    Message = "A request with this Idempotency-Key is currently being processed."
                });
            }

            var cached = JsonSerializer.Deserialize<CachedHttpResponse>(existing.ToString(), JsonOptions);
            if (cached is not null)
            {
                httpContext.Response.Headers["X-Idempotent-Replay"] = "true";
                return Results.Content(cached.JsonBody, "application/json", statusCode: cached.StatusCode);
            }
        }

        // Claim the key atomically for 30s while processing
        var claimed = await db.StringSetAsync(redisKey, "IN_FLIGHT", TimeSpan.FromSeconds(30), When.NotExists);
        if (!claimed)
        {
            return Results.Conflict(new
            {
                Code = "Idempotency.ConcurrentDuplicate",
                Message = "Duplicate concurrent request detected for this Idempotency-Key."
            });
        }

        try
        {
            var result = await next(context);

            if (result is IStatusCodeHttpResult statusResult && result is IValueHttpResult valueResult)
            {
                var statusCode = statusResult.StatusCode ?? StatusCodes.Status200OK;
                // Cache definitive 2xx and 4xx business outcomes (not 5xx transient errors)
                if (statusCode is >= 200 and < 500)
                {
                    var body = JsonSerializer.Serialize(valueResult.Value, JsonOptions);
                    var record = JsonSerializer.Serialize(new CachedHttpResponse(statusCode, body), JsonOptions);
                    await db.StringSetAsync(redisKey, record, TimeSpan.FromHours(24));
                    return result;
                }
            }

            await db.KeyDeleteAsync(redisKey);
            return result;
        }
        catch
        {
            await db.KeyDeleteAsync(redisKey);
            throw;
        }
    }
}
