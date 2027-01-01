using GlobalAtp.Api.Domain;
using GlobalAtp.Api.Infrastructure.Persistence;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace GlobalAtp.Api.Features.Simulations;

public static class SimulateWhatIf
{
    public sealed record ShipmentShock(string AsnNumber, int AdditionalDelayDays);

    public sealed record ChannelRebalanceShock(
        Region Region,
        SalesChannel Channel,
        int NewAllocationPercentage,
        decimal? NewMinMarginThresholdPercent = null);

    public sealed record SafetyStockShock(Region Region, int NewSafetyStockBuffer);

    public sealed record HypotheticalOrderTest(
        Region DestinationRegion,
        SalesChannel Channel,
        int Quantity,
        DateOnly RequestedDeliveryDate,
        bool AllowCrossBorderSplit = true);

    public sealed record WhatIfRequest(
        string Sku,
        SalesChannel TargetChannel,
        DateOnly RequestedDeliveryDate,
        IReadOnlyList<ShipmentShock>? ShipmentDelays = null,
        IReadOnlyList<ChannelRebalanceShock>? ChannelRebalances = null,
        IReadOnlyList<SafetyStockShock>? SafetyStockOverrides = null,
        HypotheticalOrderTest? OrderStressTest = null);

    public sealed record RegionalSimulationComparison(
        string Region,
        string DistributionCenterCode,
        int BaselineChannelAtp,
        int SimulatedChannelAtp,
        int DeltaUnits);

    public sealed record OrderStressTestComparison(
        bool BaselineApproved,
        string BaselineOutcome,
        decimal BaselineNetMarginPercent,
        bool SimulatedApproved,
        string SimulatedOutcome,
        decimal SimulatedNetMarginPercent,
        decimal NetMarginDeltaPercent,
        string SimulatedRationale);

    public sealed record WhatIfResponse(
        string Sku,
        string ProductName,
        string TargetChannel,
        DateOnly RequestedDeliveryDate,
        int BaselineGlobalAtp,
        int SimulatedGlobalAtp,
        int GlobalAtpDelta,
        decimal RevenueImpactUsd,
        bool MutatedLiveDatabase,
        IReadOnlyList<RegionalSimulationComparison> RegionalBreakdown,
        OrderStressTestComparison? OrderStressTestResult);

    public static IEndpointRouteBuilder MapSimulationEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/api/simulations/what-if", async (
            [FromBody] WhatIfRequest request,
            [FromHeader(Name = "X-Tenant-Id")] string? tenantId,
            AtpDbContext db,
            CancellationToken ct) =>
        {
            var resolvedTenant = string.IsNullOrWhiteSpace(tenantId)
                ? DatabaseInitializer.DefaultTenantId
                : tenantId.Trim();

            var normalizedSku = request.Sku.Trim().ToUpperInvariant();

            // Strictly AsNoTracking so live database entities are never modified
            var livePositions = await db.InventoryPositions
                .AsNoTracking()
                .Include(x => x.ChannelAllocations)
                .Include(x => x.InboundShipments)
                .Where(x => x.TenantId == resolvedTenant && x.Sku == normalizedSku)
                .OrderBy(x => x.Region)
                .ToListAsync(ct);

            if (livePositions.Count == 0)
            {
                return Results.NotFound(new
                {
                    Code = "Simulation.SkuNotFound",
                    Message = $"SKU '{normalizedSku}' not found."
                });
            }

            // Deep-clone into isolated digital-twin domain objects
            var simulatedPositions = livePositions
                .Select(p => p.CloneForSimulation())
                .ToList();

            // 1. Apply hypothetical inbound shipment delays
            // 1. Apply hypothetical inbound shipment delays
            if (request.ShipmentDelays is not null)
            {
                foreach (var shock in request.ShipmentDelays)
                {
                    var normalizedAsn = shock.AsnNumber.Trim().ToUpperInvariant();
                    var shipment = simulatedPositions
                        .SelectMany(p => p.InboundShipments)
                        .FirstOrDefault(s => s.AsnNumber == normalizedAsn);

                    if (shipment is not null)
                    {
                        var currentDelayDays = shipment.EstimatedArrivalDate.DayNumber - shipment.OriginalArrivalDate.DayNumber;
                        shipment.ApplyDelay(currentDelayDays + shock.AdditionalDelayDays, "What-If Simulation Shock");
                    }
                }
            }

            // 2. Apply hypothetical channel ring-fence rebalances
            if (request.ChannelRebalances is not null)
            {
                foreach (var rebalance in request.ChannelRebalances)
                {
                    var pos = simulatedPositions.FirstOrDefault(p => p.Region == rebalance.Region);
                    var alloc = pos?.ChannelAllocations.FirstOrDefault(a => a.Channel == rebalance.Channel);
                    alloc?.UpdateAllocation(rebalance.NewAllocationPercentage, rebalance.NewMinMarginThresholdPercent);
                }
            }

            // 3. Apply hypothetical safety-stock overrides
            if (request.SafetyStockOverrides is not null)
            {
                foreach (var overrideShock in request.SafetyStockOverrides)
                {
                    var pos = simulatedPositions.FirstOrDefault(p => p.Region == overrideShock.Region);
                    pos?.OverrideSafetyStock(overrideShock.NewSafetyStockBuffer);
                }
            }

            var today = DateOnly.FromDateTime(DateTime.UtcNow);
            var regionalComparisons = new List<RegionalSimulationComparison>();

            foreach (var live in livePositions)
            {
                var sim = simulatedPositions.First(p => p.Id == live.Id);
                var baseAtp = live.CalculateChannelAtp(request.TargetChannel, request.RequestedDeliveryDate, today);
                var simAtp = sim.CalculateChannelAtp(request.TargetChannel, request.RequestedDeliveryDate, today);

                regionalComparisons.Add(new RegionalSimulationComparison(
                    Region: live.Region.ToString(),
                    DistributionCenterCode: live.DistributionCenterCode,
                    BaselineChannelAtp: baseAtp,
                    SimulatedChannelAtp: simAtp,
                    DeltaUnits: simAtp - baseAtp));
            }

            var baseGlobal = regionalComparisons.Sum(r => r.BaselineChannelAtp);
            var simGlobal = regionalComparisons.Sum(r => r.SimulatedChannelAtp);
            var delta = simGlobal - baseGlobal;
            var unitPrice = livePositions[0].UnitRetailPriceUsd;

            OrderStressTestComparison? stressResult = null;
            if (request.OrderStressTest is not null)
            {
                var test = request.OrderStressTest;
                var baseEval = MarginRoutingEngine.Evaluate(
                    livePositions, test.DestinationRegion, test.Channel, test.Quantity,
                    test.AllowCrossBorderSplit, test.RequestedDeliveryDate, today);

                var simEval = MarginRoutingEngine.Evaluate(
                    simulatedPositions, test.DestinationRegion, test.Channel, test.Quantity,
                    test.AllowCrossBorderSplit, test.RequestedDeliveryDate, today);

                stressResult = new OrderStressTestComparison(
                    BaselineApproved: baseEval.IsApproved,
                    BaselineOutcome: baseEval.Outcome.ToString(),
                    BaselineNetMarginPercent: baseEval.NetMarginPercent,
                    SimulatedApproved: simEval.IsApproved,
                    SimulatedOutcome: simEval.Outcome.ToString(),
                    SimulatedNetMarginPercent: simEval.NetMarginPercent,
                    NetMarginDeltaPercent: Math.Round(simEval.NetMarginPercent - baseEval.NetMarginPercent, 2),
                    SimulatedRationale: simEval.Rationale);
            }

            return Results.Ok(new WhatIfResponse(
                Sku: normalizedSku,
                ProductName: livePositions[0].ProductName,
                TargetChannel: request.TargetChannel.ToString(),
                RequestedDeliveryDate: request.RequestedDeliveryDate,
                BaselineGlobalAtp: baseGlobal,
                SimulatedGlobalAtp: simGlobal,
                GlobalAtpDelta: delta,
                RevenueImpactUsd: Math.Round(delta * unitPrice, 2),
                MutatedLiveDatabase: false,
                RegionalBreakdown: regionalComparisons,
                OrderStressTestResult: stressResult));
        })
        .WithName("SimulateWhatIfScenario")
        .WithTags("What-If Scenario Simulator")
        .Produces<WhatIfResponse>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status404NotFound);

        return app;
    }
}
