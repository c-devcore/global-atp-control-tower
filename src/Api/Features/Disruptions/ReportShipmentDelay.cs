using GlobalAtp.Api.Infrastructure.Observability;
using GlobalAtp.Api.Common;
using GlobalAtp.Api.Infrastructure.Caching;
using GlobalAtp.Api.Infrastructure.Idempotency;
using GlobalAtp.Api.Infrastructure.Locking;
using GlobalAtp.Api.Infrastructure.Persistence;
using MassTransit;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace GlobalAtp.Api.Features.Disruptions;

public static class ReportShipmentDelay
{
    public sealed record ReportDelayRequest(int DelayDays, string Reason);

    public sealed record ReportDelayAcceptedResponse(
        Guid CorrelationId,
        string AsnNumber,
        int DelayDays,
        string StatusUrl);

    public sealed class Handler(
        AtpDbContext db,
        IPublishEndpoint publishEndpoint,
        IDistributedLockService lockService,
        IAtpCacheService cache)
    {
        public async Task<Result<ReportDelayAcceptedResponse>> HandleAsync(
            string tenantId,
            string asnNumber,
            ReportDelayRequest request,
            CancellationToken ct)
        {
            if (request.DelayDays <= 0)
            {
                return Result.Failure<ReportDelayAcceptedResponse>(
                    new Error("Disruption.InvalidDelayDays", "DelayDays must be at least 1."));
            }

            var normalizedAsn = asnNumber.Trim().ToUpperInvariant();
            var correlationId = Guid.NewGuid();

            // 1. Read-only lookup to resolve the owning SKU for distributed locking
            var targetMeta = await (
                from s in db.InboundShipments.AsNoTracking()
                join p in db.InventoryPositions.AsNoTracking() on s.InventoryPositionId equals p.Id
                where s.AsnNumber == normalizedAsn && p.TenantId == tenantId
                select new { ShipmentId = s.Id, p.Sku }
            ).FirstOrDefaultAsync(ct);

            // Unknown ASN: still publish to Outbox so the Saga records an audit trail cleanly
            if (targetMeta is null)
            {
                await publishEndpoint.Publish(new InboundShipmentDelayed(
                    CorrelationId: correlationId,
                    TenantId: tenantId,
                    AsnNumber: normalizedAsn,
                    DelayDays: request.DelayDays,
                    Reason: request.Reason,
                    OccurredAtUtc: DateTimeOffset.UtcNow), ct);

                await db.SaveChangesAsync(ct);

                return new ReportDelayAcceptedResponse(
                    CorrelationId: correlationId,
                    AsnNumber: normalizedAsn,
                    DelayDays: request.DelayDays,
                    StatusUrl: $"/api/disruptions/{correlationId}");
            }

            // 2. Acquire the same SKU-wide lock used by AllocateOrder, ReserveStock, and the Saga
            var lockResource = $"lock:atp:global:{tenantId}:{targetMeta.Sku}";
            await using var distributedLock = await lockService.TryAcquireAsync(
                lockResource,
                expiryTime: TimeSpan.FromSeconds(10),
                waitTime: TimeSpan.FromSeconds(3),
                retryTime: TimeSpan.FromMilliseconds(50),
                ct);

            if (distributedLock is null)
            {
                return Result.Failure<ReportDelayAcceptedResponse>(
                    new Error("Disruption.ContentionTimeout", "High contention on SKU; please retry."));
            }

            // 3. Re-load tracked shipment inside the critical section and commit delay + Outbox atomically
            var shipment = await db.InboundShipments
                .FirstAsync(s => s.Id == targetMeta.ShipmentId, ct);

            var delayResult = shipment.ApplyDelay(request.DelayDays, request.Reason);
            if (delayResult.IsFailure)
            {
                return Result.Failure<ReportDelayAcceptedResponse>(delayResult.Error);
            }

            if (delayResult.Value)
            {
                await publishEndpoint.Publish(new InboundShipmentDelayed(
                    CorrelationId: correlationId,
                    TenantId: tenantId,
                    AsnNumber: normalizedAsn,
                    DelayDays: request.DelayDays,
                    Reason: request.Reason,
                    OccurredAtUtc: DateTimeOffset.UtcNow), ct);

                try
                {
                    await db.SaveChangesAsync(ct);
                }
                catch (DbUpdateConcurrencyException)
                {
                    ControlTowerTelemetry.RecordConcurrencyConflict("ReportShipmentDelay", "OptimisticConcurrency");
                    return Result.Failure<ReportDelayAcceptedResponse>(
                        new Error("Disruption.OptimisticConcurrencyConflict", "Shipment state changed concurrently; please retry."));
                }

                // 4. Immediately invalidate Redis ATP cache so phantom in-transit units vanish synchronously
                await cache.InvalidateSkuAsync(tenantId, targetMeta.Sku, ct);
            }

            return new ReportDelayAcceptedResponse(
                CorrelationId: correlationId,
                AsnNumber: normalizedAsn,
                DelayDays: request.DelayDays,
                StatusUrl: $"/api/disruptions/{correlationId}");
        }
    }

    public static IEndpointRouteBuilder MapDisruptionEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/api/shipments/{asnNumber}/delay", async (
            [FromRoute] string asnNumber,
            [FromBody] ReportDelayRequest request,
            [FromHeader(Name = "X-Tenant-Id")] string? tenantId,
            Handler handler,
            CancellationToken ct) =>
        {
            var resolvedTenant = string.IsNullOrWhiteSpace(tenantId)
                ? DatabaseInitializer.DefaultTenantId
                : tenantId.Trim();

            var result = await handler.HandleAsync(resolvedTenant, asnNumber, request, ct);

            if (result.IsSuccess)
            {
                return Results.Accepted(
                    result.Value.StatusUrl,
                    result.Value);
            }

            return result.Error.Code switch
            {
                "Disruption.ContentionTimeout" or "Disruption.OptimisticConcurrencyConflict" =>
                    Results.Conflict(new { result.Error.Code, result.Error.Message }),
                "Shipment.InvalidStateForDelay" =>
                    Results.UnprocessableEntity(new { result.Error.Code, result.Error.Message }),
                _ =>
                    Results.BadRequest(new { result.Error.Code, result.Error.Message })
            };
        })
        .AddEndpointFilter<IdempotencyEndpointFilter>()
        .WithName("ReportShipmentDelay")
        .WithTags("Supply Disruption Saga")
        .Produces<ReportDelayAcceptedResponse>(StatusCodes.Status202Accepted)
        .Produces(StatusCodes.Status400BadRequest)
        .Produces(StatusCodes.Status409Conflict)
        .Produces(StatusCodes.Status422UnprocessableEntity);

        app.MapGet("/api/disruptions/{correlationId:guid}", async (
            [FromRoute] Guid correlationId,
            AtpDbContext db,
            CancellationToken ct) =>
        {
            var saga = await db.Set<DisruptionSagaState>()
                .AsNoTracking()
                .FirstOrDefaultAsync(x => x.CorrelationId == correlationId, ct);

            return saga is not null
                ? Results.Ok(saga)
                : Results.NotFound(new { Code = "Disruption.SagaNotFound", Message = $"No disruption saga found for ID '{correlationId}'." });
        })
        .WithName("GetDisruptionSagaStatus")
        .WithTags("Supply Disruption Saga")
        .Produces<DisruptionSagaState>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status404NotFound);

        return app;
    }
}
