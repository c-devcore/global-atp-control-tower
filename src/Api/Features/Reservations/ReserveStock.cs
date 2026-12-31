using GlobalAtp.Api.Common;
using GlobalAtp.Api.Domain;
using GlobalAtp.Api.Infrastructure.Caching;
using GlobalAtp.Api.Infrastructure.Idempotency;
using GlobalAtp.Api.Infrastructure.Locking;
using GlobalAtp.Api.Infrastructure.Persistence;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using GlobalAtp.Api.Infrastructure.Observability;

namespace GlobalAtp.Api.Features.Reservations;

public static class ReserveStock
{
    public sealed record ReserveStockRequest(
        string OrderReference,
        string Sku,
        Region Region,
        SalesChannel Channel,
        int Quantity,
        ReservationType Type,
        DateOnly RequestedDeliveryDate);

    public sealed record ReserveStockResponse(
        Guid ReservationId,
        string TenantId,
        string OrderReference,
        string Sku,
        string Region,
        string DistributionCenterCode,
        string Channel,
        int ReservedQuantity,
        string ReservationType,
        int RemainingChannelAtp,
        decimal EstimatedMarginUsd);

    public sealed class Handler(
        AtpDbContext db,
        IDistributedLockService lockService,
        IAtpCacheService cache)
    {
        public async Task<Result<ReserveStockResponse>> HandleAsync(
            string tenantId,
            ReserveStockRequest request,
            CancellationToken ct)
        {
            var normalizedSku = request.Sku.Trim().ToUpperInvariant();
            var normalizedOrderRef = request.OrderReference.Trim().ToUpperInvariant();

            if (request.Quantity <= 0)
            {
                return Result.Failure<ReserveStockResponse>(
                    new Error("Reservation.InvalidQuantity", "Quantity must be at least 1 unit."));
            }

            var lockResource = $"lock:atp:global:{tenantId}:{normalizedSku}";
            await using var distributedLock = await lockService.TryAcquireAsync(
                lockResource,
                expiryTime: TimeSpan.FromSeconds(10),
                waitTime: TimeSpan.FromSeconds(3),
                retryTime: TimeSpan.FromMilliseconds(50),
                ct);

            if (distributedLock is null)
            {
                return Result.Failure<ReserveStockResponse>(
                    new Error("Reservation.ContentionTimeout", "High flash-sale contention on SKU; please retry."));
            }

            var alreadyReserved = await db.StockReservations
                .AsNoTracking()
                .AnyAsync(x => x.TenantId == tenantId && x.ParentOrderReference == normalizedOrderRef, ct);

            if (alreadyReserved)
            {
                return Result.Failure<ReserveStockResponse>(
                    new Error("Reservation.DuplicateOrderReference", $"Order '{normalizedOrderRef}' already has an active reservation."));
            }

            var position = await db.InventoryPositions
                .Include(x => x.ChannelAllocations)
                .Include(x => x.InboundShipments)
                .FirstOrDefaultAsync(x =>
                    x.TenantId == tenantId &&
                    x.Sku == normalizedSku &&
                    x.Region == request.Region, ct);

            if (position is null)
            {
                return Result.Failure<ReserveStockResponse>(
                    new Error("Reservation.InventoryNotFound", $"SKU '{normalizedSku}' is not stocked in region '{request.Region}'."));
            }

            var today = DateOnly.FromDateTime(DateTime.UtcNow);
            var reserveResult = position.Reserve(
                request.Channel,
                request.Quantity,
                request.Type,
                request.RequestedDeliveryDate,
                today);

            if (reserveResult.IsFailure)
            {
                return Result.Failure<ReserveStockResponse>(reserveResult.Error);
            }

            var estimatedMargin = Math.Round(position.UnitGrossMarginUsd * request.Quantity, 2);
            var reservation = new StockReservation(
                Guid.NewGuid(),
                tenantId,
                position.Id,
                normalizedOrderRef,
                legNumber: 1,
                normalizedSku,
                request.Region,
                request.Channel,
                request.Quantity,
                request.Type,
                request.RequestedDeliveryDate,
                estimatedMargin);

            db.StockReservations.Add(reservation);

            try
            {
                await db.SaveChangesAsync(ct);
                ControlTowerTelemetry.RecordReservationCreated(
                    normalizedSku,
                    request.Region.ToString(),
                    request.Channel.ToString(),
                    request.Quantity);
            }
            catch (DbUpdateConcurrencyException)
            {
                ControlTowerTelemetry.RecordConcurrencyConflict("ReserveStock", "OptimisticConcurrency");
                return Result.Failure<ReserveStockResponse>(
                    new Error("Reservation.OptimisticConcurrencyConflict", "Inventory state changed concurrently; please retry."));
            }
            catch (DbUpdateException ex) when (ex.InnerException is Npgsql.PostgresException { SqlState: Npgsql.PostgresErrorCodes.UniqueViolation })
            {
                ControlTowerTelemetry.RecordConcurrencyConflict("ReserveStock", "UniqueViolation");
                return Result.Failure<ReserveStockResponse>(
                    new Error("Reservation.DuplicateOrderReference", $"Order '{normalizedOrderRef}' already has an active reservation."));
            }

            // Invalidate Redis ATP read cache immediately
            await cache.InvalidateSkuAsync(tenantId, normalizedSku, ct);

            var remainingAtp = position.CalculateChannelAtp(request.Channel, request.RequestedDeliveryDate, today);

            return new ReserveStockResponse(
                ReservationId: reservation.Id,
                TenantId: tenantId,
                OrderReference: normalizedOrderRef,
                Sku: normalizedSku,
                Region: request.Region.ToString(),
                DistributionCenterCode: position.DistributionCenterCode,
                Channel: request.Channel.ToString(),
                ReservedQuantity: request.Quantity,
                ReservationType: request.Type.ToString(),
                RemainingChannelAtp: remainingAtp,
                EstimatedMarginUsd: estimatedMargin);
        }
    }

    public static IEndpointRouteBuilder MapReservationEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/api/reservations", async (
            [FromBody] ReserveStockRequest request,
            [FromHeader(Name = "X-Tenant-Id")] string? tenantId,
            Handler handler,
            CancellationToken ct) =>
        {
            var resolvedTenant = string.IsNullOrWhiteSpace(tenantId)
                ? DatabaseInitializer.DefaultTenantId
                : tenantId.Trim();

            var result = await handler.HandleAsync(resolvedTenant, request, ct);

            if (result.IsSuccess)
                return Results.Created($"/api/reservations/{result.Value.ReservationId}", result.Value);

            return result.Error.Code switch
            {
                "Reservation.InventoryNotFound" => Results.NotFound(new { result.Error.Code, result.Error.Message }),
                "Reservation.ContentionTimeout" or "Reservation.OptimisticConcurrencyConflict" =>
                    Results.Conflict(new { result.Error.Code, result.Error.Message }),
                _ => Results.UnprocessableEntity(new { result.Error.Code, result.Error.Message })
            };
        })
        .AddEndpointFilter<IdempotencyEndpointFilter>()
        .WithName("ReserveStock")
        .WithTags("Reservations")
        .Produces<ReserveStockResponse>(StatusCodes.Status201Created)
        .Produces(StatusCodes.Status400BadRequest)
        .Produces(StatusCodes.Status409Conflict)
        .Produces(StatusCodes.Status422UnprocessableEntity);

        return app;
    }
}
