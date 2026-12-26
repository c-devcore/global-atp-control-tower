using GlobalAtp.Api.Common;
using GlobalAtp.Api.Domain;
using GlobalAtp.Api.Infrastructure.Caching;
using GlobalAtp.Api.Infrastructure.Idempotency;
using GlobalAtp.Api.Infrastructure.Locking;
using GlobalAtp.Api.Infrastructure.Observability;
using GlobalAtp.Api.Infrastructure.Persistence;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace GlobalAtp.Api.Features.Allocation;

public static class AllocateOrder
{
    public sealed record AllocateOrderRequest(
        string OrderReference,
        string Sku,
        Region DestinationRegion,
        SalesChannel Channel,
        int Quantity,
        DateOnly RequestedDeliveryDate,
        bool AllowCrossBorderSplit = true);

    public sealed record AllocateOrderResponse(
        string OrderReference,
        string Sku,
        string DestinationRegion,
        string Channel,
        int TotalAllocatedQuantity,
        string RoutingOutcome,
        decimal TotalRevenueUsd,
        decimal TotalShippingCostUsd,
        decimal NetMarginUsd,
        decimal NetMarginPercent,
        string Rationale,
        IReadOnlyList<AllocationLeg> FulfillmentLegs);

    public sealed record MarginGuardrailBlockedResponse(
        string Code,
        string Message,
        decimal NetMarginPercent,
        decimal RequiredMinMarginPercent,
        decimal EstimatedShippingCostUsd,
        decimal MarginSavedUsd,
        IReadOnlyList<AllocationLeg> EvaluatedLegs);

    public sealed class Handler(
        AtpDbContext db,
        IDistributedLockService lockService,
        IAtpCacheService cache)
    {
        public async Task<(Result<AllocateOrderResponse> Result, MarginGuardrailBlockedResponse? BlockedDetails)> HandleAsync(
            string tenantId,
            AllocateOrderRequest request,
            CancellationToken ct)
        {
            var normalizedSku = request.Sku.Trim().ToUpperInvariant();
            var normalizedOrderRef = request.OrderReference.Trim().ToUpperInvariant();

            if (request.Quantity <= 0)
            {
                return (Result.Failure<AllocateOrderResponse>(
                    new Error("Allocation.InvalidQuantity", "Order quantity must be greater than zero.")), null);
            }

            // Acquire SKU-wide lock across regions in deterministic order to prevent multi-DC deadlocks
            var lockResource = $"lock:atp:global:{tenantId}:{normalizedSku}";
            await using var distributedLock = await lockService.TryAcquireAsync(
                lockResource,
                expiryTime: TimeSpan.FromSeconds(10),
                waitTime: TimeSpan.FromSeconds(3),
                retryTime: TimeSpan.FromMilliseconds(50),
                ct);

            if (distributedLock is null)
            {
                return (Result.Failure<AllocateOrderResponse>(
                    new Error("Allocation.ContentionTimeout", "High global contention on SKU; please retry.")), null);
            }

            // ---> NEW CHANGE 1: Reject duplicate OrderReference (exact or multi-leg prefix) <---
            var alreadyAllocated = await db.StockReservations
                .AsNoTracking()
                .AnyAsync(x => x.TenantId == tenantId &&
                    (x.OrderReference == normalizedOrderRef || x.OrderReference.StartsWith(normalizedOrderRef + "-LEG")), ct);

            if (alreadyAllocated)
            {
                return (Result.Failure<AllocateOrderResponse>(
                    new Error("Allocation.DuplicateOrderReference", $"Order '{normalizedOrderRef}' has already been allocated.")), null);
            }

            var positions = await db.InventoryPositions
                .Include(x => x.ChannelAllocations)
                .Include(x => x.InboundShipments)
                .Where(x => x.TenantId == tenantId && x.Sku == normalizedSku)
                .ToListAsync(ct);

            if (positions.Count == 0)
            {
                return (Result.Failure<AllocateOrderResponse>(
                    new Error("Allocation.SkuNotFound", $"SKU '{normalizedSku}' not found.")), null);
            }

            var today = DateOnly.FromDateTime(DateTime.UtcNow);
            var evaluation = MarginRoutingEngine.Evaluate(
                positions,
                request.DestinationRegion,
                request.Channel,
                request.Quantity,
                request.AllowCrossBorderSplit,
                request.RequestedDeliveryDate,
                today);

            // Persist audit record regardless of whether order was approved or blocked
            var auditLog = new MarginAuditLog(
                Guid.NewGuid(),
                tenantId,
                normalizedOrderRef,
                normalizedSku,
                request.DestinationRegion,
                request.Channel,
                request.Quantity,
                evaluation.Outcome,
                evaluation.GrossMarginBeforeShippingUsd,
                evaluation.TotalShippingCostUsd,
                evaluation.NetMarginPercent,
                evaluation.MarginSavedUsd,
                evaluation.Rationale);

            db.MarginAuditLogs.Add(auditLog);

            if (!evaluation.IsApproved)
            {
                await db.SaveChangesAsync(ct);
                ControlTowerTelemetry.RecordMarginBlocked(normalizedSku, evaluation.MarginSavedUsd);

                var blocked = new MarginGuardrailBlockedResponse(
                    Code: "Allocation.MarginGuardrailBlocked",
                    Message: evaluation.Rationale,
                    NetMarginPercent: evaluation.NetMarginPercent,
                    RequiredMinMarginPercent: evaluation.RequiredMinMarginPercent,
                    EstimatedShippingCostUsd: evaluation.TotalShippingCostUsd,
                    MarginSavedUsd: evaluation.MarginSavedUsd,
                    EvaluatedLegs: evaluation.Legs);

                return (Result.Failure<AllocateOrderResponse>(
                    new Error(blocked.Code, blocked.Message)), blocked);
            }

            // Commit hard reservations across all evaluated fulfillment legs atomically
            foreach (var (leg, index) in evaluation.Legs.Select((l, i) => (l, i)))
            {
                var pos = positions.First(p => p.Id == leg.InventoryPositionId);
                var reserveResult = pos.Reserve(
                    request.Channel,
                    leg.AllocatedQuantity,
                    ReservationType.Hard,
                    request.RequestedDeliveryDate,
                    today);

                if (reserveResult.IsFailure)
                {
                    return (Result.Failure<AllocateOrderResponse>(reserveResult.Error), null);
                }

                var legRef = evaluation.Legs.Count == 1
                    ? normalizedOrderRef
                    : $"{normalizedOrderRef}-LEG{index + 1}";

                var legMargin = Math.Round((pos.UnitGrossMarginUsd - leg.UnitShippingCostUsd) * leg.AllocatedQuantity, 2);

                db.StockReservations.Add(new StockReservation(
                    Guid.NewGuid(),
                    tenantId,
                    pos.Id,
                    legRef,
                    normalizedSku,
                    pos.Region,
                    request.Channel,
                    leg.AllocatedQuantity,
                    ReservationType.Hard,
                    request.RequestedDeliveryDate,
                    legMargin));
            }

            try
            {
                await db.SaveChangesAsync(ct);
            }
            catch (DbUpdateConcurrencyException)
            {
                ControlTowerTelemetry.RecordConcurrencyConflict("AllocateOrder", "OptimisticConcurrency");
                return (Result.Failure<AllocateOrderResponse>(
                    new Error("Allocation.OptimisticConcurrencyConflict", "Inventory state changed concurrently; please retry.")), null);
            }
            catch (DbUpdateException ex) when (ex.InnerException is Npgsql.PostgresException { SqlState: Npgsql.PostgresErrorCodes.UniqueViolation })
            {
                ControlTowerTelemetry.RecordConcurrencyConflict("AllocateOrder", "UniqueViolation");
                return (Result.Failure<AllocateOrderResponse>(
                    new Error("Allocation.DuplicateOrderReference", $"Order '{normalizedOrderRef}' has already been allocated.")), null);
            }

            await cache.InvalidateSkuAsync(tenantId, normalizedSku, ct);
            ControlTowerTelemetry.RecordOrderAllocated(normalizedSku, evaluation.Outcome.ToString());

            return (new AllocateOrderResponse(
                OrderReference: normalizedOrderRef,
                Sku: normalizedSku,
                DestinationRegion: request.DestinationRegion.ToString(),
                Channel: request.Channel.ToString(),
                TotalAllocatedQuantity: request.Quantity,
                RoutingOutcome: evaluation.Outcome.ToString(),
                TotalRevenueUsd: evaluation.TotalRevenueUsd,
                TotalShippingCostUsd: evaluation.TotalShippingCostUsd,
                NetMarginUsd: evaluation.NetMarginUsd,
                NetMarginPercent: evaluation.NetMarginPercent,
                Rationale: evaluation.Rationale,
                FulfillmentLegs: evaluation.Legs), null);
        }
    }

    public static IEndpointRouteBuilder MapAllocationEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/api/orders/allocate", async (
            [FromBody] AllocateOrderRequest request,
            [FromHeader(Name = "X-Tenant-Id")] string? tenantId,
            Handler handler,
            CancellationToken ct) =>
        {
            var resolvedTenant = string.IsNullOrWhiteSpace(tenantId)
                ? DatabaseInitializer.DefaultTenantId
                : tenantId.Trim();

            var (result, blockedDetails) = await handler.HandleAsync(resolvedTenant, request, ct);

            if (result.IsSuccess)
                return Results.Ok(result.Value);

            if (blockedDetails is not null)
                return Results.UnprocessableEntity(blockedDetails);

            // ---> NEW CHANGE 3: Return 409 Conflict for contention/concurrency errors <---
            return result.Error.Code switch
            {
                "Allocation.ContentionTimeout" or "Allocation.OptimisticConcurrencyConflict" =>
                    Results.Conflict(new { result.Error.Code, result.Error.Message }),
                _ => Results.BadRequest(new { result.Error.Code, result.Error.Message })
            };
        })
        .AddEndpointFilter<IdempotencyEndpointFilter>()
        .WithName("AllocateOrderWithMarginRouting")
        .WithTags("Smart Margin Routing")
        .Produces<AllocateOrderResponse>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status409Conflict)
        .Produces<MarginGuardrailBlockedResponse>(StatusCodes.Status422UnprocessableEntity);

        return app;
    }
}
