using GlobalAtp.Api.Common;
using GlobalAtp.Api.Domain;
using GlobalAtp.Api.Infrastructure.Caching;
using GlobalAtp.Api.Infrastructure.Persistence;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using GlobalAtp.Api.Infrastructure.Observability;

namespace GlobalAtp.Api.Features.Atp;

public static class GetGlobalAtp
{
    public sealed record RegionalAtpBreakdown(
        string Region,
        string DistributionCenterCode,
        int OnHandQuantity,
        int EligibleInTransitQuantity,
        int ExcludedLateInTransitQuantity,
        int SoftReservedQuantity,
        int HardReservedQuantity,
        int SafetyStockBuffer,
        int TotalNetAtp,
        int ChannelRingFencedAtp,
        int RegionalLeadTimeDays,
        decimal GrossMarginPercentage);

    public sealed record GlobalAtpResponse(
        string TenantId,
        string Sku,
        string ProductName,
        string Channel,
        DateOnly RequestedDeliveryDate,
        int GlobalSellableAtp,
        bool CacheHit,
        IReadOnlyList<RegionalAtpBreakdown> Regions);

    public sealed class Handler(AtpDbContext db, IAtpCacheService cache)
    {
        public async Task<Result<GlobalAtpResponse>> HandleAsync(
            string tenantId,
            string sku,
            Region? regionFilter,
            SalesChannel channel,
            DateOnly requestedDeliveryDate,
            CancellationToken ct)
        {
            var normalizedSku = sku.Trim().ToUpperInvariant();
            var regionKey = regionFilter?.ToString() ?? "ALL";
            var version = await cache.GetSkuVersionAsync(tenantId, normalizedSku, ct);
            var cacheKey = cache.BuildAtpKey(tenantId, normalizedSku, regionKey, channel.ToString(), requestedDeliveryDate, version);

            var cached = await cache.GetAsync<GlobalAtpResponse>(cacheKey, ct);
            if (cached is not null)
            {
                ControlTowerTelemetry.RecordCacheHit(normalizedSku);
                return cached with { CacheHit = true };
            }

            ControlTowerTelemetry.RecordCacheMiss(normalizedSku); 

            var query = db.InventoryPositions
                .AsNoTracking()
                .Include(x => x.ChannelAllocations)
                .Include(x => x.InboundShipments)
                .Where(x => x.TenantId == tenantId && x.Sku == normalizedSku);

            if (regionFilter.HasValue)
            {
                query = query.Where(x => x.Region == regionFilter.Value);
            }

            var positions = await query.OrderBy(x => x.Region).ToListAsync(ct);
            if (positions.Count == 0)
            {
                return Result.Failure<GlobalAtpResponse>(
                    new Error("Atp.SkuNotFound", $"No inventory positions found for SKU '{normalizedSku}' in tenant '{tenantId}'."));
            }

            var today = DateOnly.FromDateTime(DateTime.UtcNow);
            var breakdowns = new List<RegionalAtpBreakdown>(positions.Count);

            foreach (var pos in positions)
            {
                var eligibleInTransit = pos.InboundShipments
                    .Where(s => s.Status is ShipmentStatus.ConfirmedInTransit or ShipmentStatus.Delayed)
                    .Where(s => s.EstimatedArrivalDate.AddDays(pos.RegionalLeadTimeDays) <= requestedDeliveryDate)
                    .Sum(s => s.Quantity);

                var excludedLateInTransit = pos.InboundShipments
                    .Where(s => s.Status is ShipmentStatus.ConfirmedInTransit or ShipmentStatus.Delayed)
                    .Where(s => s.EstimatedArrivalDate.AddDays(pos.RegionalLeadTimeDays) > requestedDeliveryDate)
                    .Sum(s => s.Quantity);

                var totalNetAtp = pos.CalculateNetAtp(requestedDeliveryDate, today);
                var channelAtp = pos.CalculateChannelAtp(channel, requestedDeliveryDate, today);

                breakdowns.Add(new RegionalAtpBreakdown(
                    Region: pos.Region.ToString(),
                    DistributionCenterCode: pos.DistributionCenterCode,
                    OnHandQuantity: pos.OnHandQuantity,
                    EligibleInTransitQuantity: eligibleInTransit,
                    ExcludedLateInTransitQuantity: excludedLateInTransit,
                    SoftReservedQuantity: pos.SoftReservedQuantity,
                    HardReservedQuantity: pos.HardReservedQuantity,
                    SafetyStockBuffer: pos.SafetyStockBuffer,
                    TotalNetAtp: totalNetAtp,
                    ChannelRingFencedAtp: channelAtp,
                    RegionalLeadTimeDays: pos.RegionalLeadTimeDays,
                    GrossMarginPercentage: pos.GrossMarginPercentage));
            }

            var response = new GlobalAtpResponse(
                TenantId: tenantId,
                Sku: normalizedSku,
                ProductName: positions[0].ProductName,
                Channel: channel.ToString(),
                RequestedDeliveryDate: requestedDeliveryDate,
                GlobalSellableAtp: breakdowns.Sum(b => b.ChannelRingFencedAtp),
                CacheHit: false,
                Regions: breakdowns);

            await cache.SetAsync(cacheKey, response, TimeSpan.FromSeconds(30), ct);

            return response;
        }
    }

    public static IEndpointRouteBuilder MapAtpEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/atp/{sku}", async (
            [FromRoute] string sku,
            [FromQuery] Region? region,
            [FromQuery] SalesChannel? channel,
            [FromQuery] DateOnly? deliveryDate,
            [FromHeader(Name = "X-Tenant-Id")] string? tenantId,
            Handler handler,
            CancellationToken ct) =>
        {
            var resolvedTenant = string.IsNullOrWhiteSpace(tenantId)
                ? DatabaseInitializer.DefaultTenantId
                : tenantId.Trim();

            var resolvedChannel = channel ?? SalesChannel.DTC;
            var resolvedDeliveryDate = deliveryDate ?? DateOnly.FromDateTime(DateTime.UtcNow.AddDays(7));

            var result = await handler.HandleAsync(
                resolvedTenant, sku, region, resolvedChannel, resolvedDeliveryDate, ct);

            return result.IsSuccess
                ? Results.Ok(result.Value)
                : Results.NotFound(new { result.Error.Code, result.Error.Message });
        })
        .WithName("GetGlobalAtp")
        .WithTags("ATP Engine")
        .Produces<GlobalAtpResponse>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status404NotFound);

        return app;
    }
}
